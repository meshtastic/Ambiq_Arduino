/*
 * Licensed to the Apache Software Foundation (ASF) under one
 * or more contributor license agreements.  See the NOTICE file
 * distributed with this work for additional information
 * regarding copyright ownership.  The ASF licenses this file
 * to you under the Apache License, Version 2.0 (the
 * "License"); you may not use this file except in compliance
 * with the License.  You may obtain a copy of the License at
 *
 *  http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing,
 * software distributed under the License is distributed on an
 * "AS IS" BASIS, WITHOUT WARRANTIES OR CONDITIONS OF ANY
 * KIND, either express or implied.  See the License for the
 * specific language governing permissions and limitations
 * under the License.
 */

/*
 * HCI transport between the NimBLE host and the BLE controller inside the Apollo3 Blue, through the BLE interface of
 * the Ambiq HAL. From mynewt-nimble nimble/transport/apollo3/src/apollo3_ble_hci.c, with FreeRTOS in place of the
 * Mynewt OS calls, the radio started on the first command (NimBLE-Arduino only starts a transport together with its
 * own controller), and the device address set from the chip ID.
 */

#include "ext_nimble_config.h"
#if defined(AM_PART_APOLLO3)

#include <string.h>
#include <nimble/porting/nimble/include/syscfg/syscfg.h>
#include <nimble/porting/nimble/include/os/os_mbuf.h>
#include <nimble/nimble/include/nimble/ble.h>
#include <nimble/nimble/include/nimble/hci_common.h>
#include <nimble/nimble/transport/include/nimble/transport.h>
#include <nimble/nimble/transport/common/hci_h4/include/nimble/transport/hci_h4.h>

#include "FreeRTOS.h"
#include "queue.h"
#include "task.h"
#include "am_mcu_apollo.h"

#define HCI_CMD_HDR_LEN 3
#define MAX_PACKET 260 /* ACL 4 + 251 bytes, commands 3 + 255 */
#define TX_POWER_0_DBM 0x8

/* The four levels of the controller, from 3 dBm down */
static const struct {
    int8_t dbm;
    uint8_t code;
} s_levels[] = {{3, 0xF}, {0, 0x8}, {-5, 0x5}, {-10, 0x4}};
static int8_t s_dbm = 0;
static volatile int s_power = -1; /* a level for the HCI task to set, or -1 */

struct pkt {
    uint8_t type; /* AM_HAL_BLE_CMD or AM_HAL_BLE_ACL */
    void *data;
};

static void *s_ble;
static TaskHandle_t s_task;
static QueueHandle_t s_queue;
static struct hci_h4_sm s_h4;
static uint32_t s_rx[MAX_PACKET / 4];
static uint32_t s_tx[MAX_PACKET / 4];

void BLE_IRQHandler(void)
{
    uint32_t status = am_hal_ble_int_status(s_ble, true);
    am_hal_ble_int_clear(s_ble, status);
    am_hal_ble_int_service(s_ble, status);
    if (status & AM_HAL_BLE_INT_BLECIRQ) {
        am_hal_ble_wakeup_set(s_ble, 0);
        BaseType_t woken = pdFALSE;
        vTaskNotifyGiveFromISR(s_task, &woken);
        portYIELD_FROM_ISR(woken);
    }
}

static int frame(uint8_t type, void *data)
{
    return type == HCI_H4_ACL ? ble_transport_to_hs_acl(data) : ble_transport_to_hs_evt(data);
}

/* The address from the chip ID, with a vendor command. HCI Reset sets the controller's default again, which is the
 * same on every chip, so this follows each reset of the host. Only the HCI task calls it. */
static void set_address(void)
{
    am_hal_mcuctrl_device_t device;
    am_hal_mcuctrl_info_get(AM_HAL_MCUCTRL_INFO_DEVICEID, &device);
    uint8_t addr[6];
    memcpy(addr, &device.ui32ChipID1, 4);
    addr[4] = device.ui32ChipID0 >> 8; /* bits 8 to 23 hold the test time, so they differ between chips */
    addr[5] = device.ui32ChipID0 >> 16;

    uint32_t cmd[4];
    am_hal_ble_vs_command_build(cmd, AM_HAL_BLE_SET_BD_ADDR_OPCODE, AM_HAL_BLE_SET_BD_ADDR_LENGTH, addr);
    am_hal_ble_blocking_hci_write(s_ble, AM_HAL_BLE_RAW, cmd, AM_HAL_BLE_SET_BD_ADDR_LENGTH);
    BLEIF->BLEDBG_b.IOCLKON = 1;
    for (int i = 0; i < 500 && !BLEIF->BSTATUS_b.BLEIRQ; i++)
        vTaskDelay(pdMS_TO_TICKS(1));
    static uint32_t answer[MAX_PACKET / 4];
    uint32_t len = 0;
    am_hal_ble_blocking_hci_read(s_ble, answer, &len); /* command complete, not for the host */
}

static bool receive(void)
{
    uint32_t len = 0;
    if (am_hal_ble_blocking_hci_read(s_ble, s_rx, &len) != AM_HAL_STATUS_SUCCESS || len == 0)
        return false;
    uint8_t *buf = (uint8_t *)s_rx;
    /* The controller answers Read Local Supported Features with zeros. Claim encryption, as mynewt-nimble does. */
    if (buf[4] == 0x03 && buf[5] == 0x10 && len == 15)
        buf[11] = 0x60;
    /* Command Complete of HCI Reset: set the address before the host reads it */
    if (buf[0] == 0x04 && buf[1] == 0x0E && buf[4] == 0x03 && buf[5] == 0x0C)
        set_address();
    hci_h4_sm_rx(&s_h4, buf, len);
    return true;
}

/* Sets WAKE for a write, unless the controller is busy or has something to say */
static void wake(void)
{
    uint32_t primask = __get_PRIMASK();
    __disable_irq();
    if (BLEIF->BSTATUS_b.SPISTATUS == 0 && !BLEIF->BSTATUS_b.BLEIRQ) {
        am_hal_ble_wakeup_set(s_ble, 1);
        if (BLEIF->BSTATUS_b.BLEIRQ)
            am_hal_ble_wakeup_set(s_ble, 0);
    }
    __set_PRIMASK(primask);
}

static bool send(const struct pkt *p)
{
    uint32_t len;
    if (p->type == AM_HAL_BLE_CMD) {
        len = HCI_CMD_HDR_LEN + ((uint8_t *)p->data)[2];
        memcpy(s_tx, p->data, len);
    } else {
        len = OS_MBUF_PKTLEN((struct os_mbuf *)p->data);
        if (len > sizeof(s_tx))
            return true; /* cannot happen with MAX_PACKET, dropped */
        os_mbuf_copydata(p->data, 0, len, s_tx);
    }
    wake();
    return am_hal_ble_blocking_hci_write(s_ble, p->type, s_tx, len) == AM_HAL_STATUS_SUCCESS;
}

static void release(const struct pkt *p)
{
    if (p->type == AM_HAL_BLE_CMD)
        ble_transport_free(p->data);
    else
        os_mbuf_free_chain(p->data);
}

static void task(void *arg)
{
    (void)arg;
    for (;;) {
        ulTaskNotifyTake(pdTRUE, portMAX_DELAY);
        struct pkt p;
        while (BLEIF->BSTATUS_b.BLEIRQ || xQueuePeek(s_queue, &p, 0)) {
            if (BLEIF->BSTATUS_b.BLEIRQ) {
                if (!receive())
                    vTaskDelay(1); /* ponytail: a HAL that stays busy after a timeout (am_hal_ble.c) keeps BLE dead until reset */
            } else if (send(&p)) {
                xQueueReceive(s_queue, &p, 0);
                release(&p);
            } else {
                vTaskDelay(1); /* the controller did not take it, try again */
            }
        }
        /* Vendor commands wait for their own answer, so only this task may send them, and only while nothing else runs */
        if (s_power >= 0 && !BLEIF->BSTATUS_b.BLEIRQ && !uxQueueMessagesWaiting(s_queue)) {
            am_hal_ble_tx_power_set(s_ble, s_levels[s_power].code);
            s_power = -1;
        }
    }
}

static int start(void)
{
    am_hal_ble_config_t config = {
        .ui32SpiClkCfg = AM_HAL_BLE_HCI_CLK_DIV8, /* 6 MHz */
        .ui32ReadThreshold = 32,
        .ui32WriteThreshold = 32,
        .ui32BleClockConfig = AM_HAL_BLE_CORE_MCU_CLK,
        .ui32ClockDrift = 0,
        .ui32SleepClockDrift = 50,
        .bAgcEnabled = true,
        .bSleepEnabled = true,
        .bUseDefaultPatches = true,
    };

    hci_h4_sm_init(&s_h4, &hci_h4_allocs_from_ll, frame);
    s_queue = xQueueCreate(1 + MYNEWT_VAL(BLE_TRANSPORT_ACL_FROM_HS_COUNT), sizeof(struct pkt));
    if (!s_queue)
        return -1;

    for (int tries = 0;; tries++) {
        am_hal_ble_initialize(0, &s_ble);
        am_hal_ble_power_control(s_ble, AM_HAL_BLE_POWER_ACTIVE);
        am_hal_ble_config(s_ble, &config);
        uint32_t status = am_hal_ble_boot(s_ble);
        if (status == AM_HAL_STATUS_SUCCESS)
            break;
        am_hal_ble_power_control(s_ble, AM_HAL_BLE_POWER_OFF);
        am_hal_ble_deinitialize(s_ble);
        /* The 32 kHz crystal runs since the start of the core, but may not be stable yet after a power-up */
        if (status != AM_HAL_BLE_32K_CLOCK_UNSTABLE || tries == 3)
            return -1;
        vTaskDelay(pdMS_TO_TICKS(1000));
    }

    am_hal_ble_tx_power_set(s_ble, TX_POWER_0_DBM);

    if (xTaskCreate(task, "hci", 512, NULL, configMAX_PRIORITIES - 1, &s_task) != pdPASS)
        return -1;
    am_hal_ble_int_clear(s_ble, AM_HAL_BLE_INT_CMDCMP | AM_HAL_BLE_INT_DCMP | AM_HAL_BLE_INT_BLECIRQ);
    am_hal_ble_int_enable(s_ble, AM_HAL_BLE_INT_CMDCMP | AM_HAL_BLE_INT_DCMP | AM_HAL_BLE_INT_BLECIRQ);
    NVIC_SetPriority(BLE_IRQn, configLIBRARY_LOWEST_INTERRUPT_PRIORITY);
    NVIC_EnableIRQ(BLE_IRQn);
    return 0;
}

static int enqueue(uint8_t type, void *data)
{
    /* The first command is the reset of the host task in NimBLEDevice::init(), before other tasks can send */
    static int started = 1;
    if (started > 0)
        started = start();
    struct pkt p = {type, data};
    if (started < 0 || xQueueSend(s_queue, &p, 0) != pdPASS) {
        release(&p);
        return BLE_ERR_MEM_CAPACITY;
    }
    xTaskNotifyGive(s_task);
    return 0;
}

int ble_transport_to_ll_cmd_impl(void *buf)
{
    return enqueue(AM_HAL_BLE_CMD, buf);
}

int ble_transport_to_ll_acl_impl(struct os_mbuf *om)
{
    return enqueue(AM_HAL_BLE_ACL, om);
}

int ble_transport_to_ll_iso_impl(struct os_mbuf *om)
{
    os_mbuf_free_chain(om);
    return BLE_ERR_UNSUPPORTED;
}

void ble_transport_ll_init(void) {}

/* For NimBLEDevice::setPower(): the highest level at or below dbm, or the lowest. The HCI task sets it when idle. */
int ble_phy_tx_power_set(int dbm)
{
    unsigned i = 0;
    while (i < 3 && s_levels[i].dbm > dbm)
        i++;
    if (!s_task)
        return -1;
    s_dbm = s_levels[i].dbm;
    s_power = i;
    xTaskNotifyGive(s_task);
    return 0;
}

int ble_phy_tx_power_get(void)
{
    return s_dbm;
}

#endif /* AM_PART_APOLLO3 */
