// SPDX-License-Identifier: LGPL-2.1-or-later
#include "../soc.h"
#include "Arduino.h"
#include "am_mcu_apollo.h"

void soc_init(void)
{
    // First, because the delays of the HAL assume 48 MHz
    am_hal_clkgen_control(AM_HAL_CLKGEN_CONTROL_SYSCLK_MAX, 0);
    am_hal_cachectrl_config(&am_hal_cachectrl_defaults);
    am_hal_cachectrl_enable();

    // Power settings can survive a software reset, so do not rely on the reset values
    am_hal_pwrctrl_memory_enable(AM_HAL_PWRCTRL_MEM_FLASH_MAX);
    am_hal_pwrctrl_memory_enable(AM_HAL_PWRCTRL_MEM_SRAM_MAX);
    PWRCTRL->DEVPWREN = 0;
    delayMicroseconds(20); // DEVPWRSTATUS lags, and low_power_init() skips the BLE buck if BLE still looks powered

    am_hal_tpiu_disable();                   // deep sleep turns into normal sleep while SWO is on
    VCOMP->PWDKEY = VCOMP_PWDKEY_PWDKEY_Key; // the voltage comparator is on by default

    am_hal_pwrctrl_low_power_init();
    am_hal_rtc_osc_disable();

    am_hal_pwrctrl_memory_deepsleep_powerdown(AM_HAL_PWRCTRL_MEM_CACHE);
    am_hal_pwrctrl_memory_deepsleep_powerdown(AM_HAL_PWRCTRL_MEM_FLASH_MAX);
    am_hal_pwrctrl_memory_deepsleep_retain(AM_HAL_PWRCTRL_MEM_SRAM_MAX);
}

void soc_sleep(void)
{
    // Always through the HAL, which has the workaround for ERR028 (brownout at the end of deep sleep). A powered
    // peripheral such as an open UART keeps its clock and goes on working, at a higher current.
    am_hal_sysctrl_sleep(AM_HAL_SYSCTRL_SLEEP_DEEP);
}

// Only the system timer runs, with both compares as in tick.c (ERR026). Interrupts stay masked, so the tick handler
// never runs and a pending compare only ends the sleep.
void soc_power_off(uint32_t ms)
{
    __disable_irq();
    for (unsigned i = 0; i < sizeof(NVIC->ICER) / sizeof(NVIC->ICER[0]); i++) {
        NVIC->ICER[i] = ~0u;
        NVIC->ICPR[i] = ~0u;
    }
    for (int p = AM_HAL_PWRCTRL_PERIPH_NONE + 1; p < AM_HAL_PWRCTRL_PERIPH_MAX; p++)
        am_hal_pwrctrl_periph_disable((am_hal_pwrctrl_periph_e)p);

    const uint32_t compares = AM_HAL_STIMER_INT_COMPAREA | AM_HAL_STIMER_INT_COMPAREB;
    am_hal_stimer_int_enable(compares);
    NVIC_EnableIRQ(STIMER_CMPR0_IRQn);
    NVIC_EnableIRQ(STIMER_CMPR1_IRQn);
    uint64_t left = (uint64_t)ms * 32768 / 1000;
    do {
        uint32_t step = left > (1UL << 30) ? (1UL << 30) : (uint32_t)left; // 9 hours at most
        am_hal_stimer_int_clear(compares);
        NVIC_ClearPendingIRQ(STIMER_CMPR0_IRQn);
        NVIC_ClearPendingIRQ(STIMER_CMPR1_IRQn);
        am_hal_stimer_compare_delta_set(0, step < 4 ? 4 : step);
        am_hal_stimer_compare_delta_set(1, step < 4 ? 5 : step + 1);
        while (!(am_hal_stimer_int_status_get(false) & compares))
            am_hal_sysctrl_sleep(AM_HAL_SYSCTRL_SLEEP_DEEP);
        if (ms != UINT32_MAX)
            left -= step;
    } while (left);
    NVIC_SystemReset();
}

// The pads that can be I2C pins have pull-ups from 1.5 to 24 kOhm, and "weak" selects 1.5 kOhm there.
static bool has_i2c_pullup(uint32_t pin)
{
    const uint64_t pads = 1ULL << 0 | 1ULL << 1 | 1ULL << 5 | 1ULL << 6 | 1ULL << 8 | 1ULL << 9 | 1ULL << 25 |
                          1ULL << 27 | 1ULL << 39 | 1ULL << 40 | 1ULL << 42 | 1ULL << 43 | 1ULL << 48 | 1ULL << 49;
    return pin < 50 && (pads >> pin & 1);
}

void pinMode(uint32_t pin, uint32_t mode)
{
    am_hal_gpio_pincfg_t cfg = mode == OUTPUT ? g_AM_HAL_GPIO_OUTPUT_WITH_READ : g_AM_HAL_GPIO_INPUT;
    if (mode == INPUT_PULLUP && pin != 20)
        cfg.ePullup = has_i2c_pullup(pin) ? AM_HAL_GPIO_PIN_PULLUP_24K : AM_HAL_GPIO_PIN_PULLUP_WEAK;
    else if (mode == INPUT_PULLDOWN && pin == 20) // the only pad with a pull-down
        cfg.ePullup = AM_HAL_GPIO_PIN_PULLDOWN;

    // Keep the edge of attachInterrupt()
    am_hal_gpio_pincfg_t old = {0};
    am_hal_gpio_pinconfig_get(pin, &old);
    cfg.eIntDir = old.eIntDir;
    am_hal_gpio_pinconfig(pin, cfg);
}

bool soc_pin_irq_enable(unsigned pin, unsigned mode)
{
    am_hal_gpio_pincfg_t cfg = {0}; // the HAL does not fill all fields
    if (am_hal_gpio_pinconfig_get(pin, &cfg))
        return false;
    am_hal_gpio_intdir_e edge = mode == RISING    ? AM_HAL_GPIO_PIN_INTDIR_LO2HI
                                : mode == FALLING ? AM_HAL_GPIO_PIN_INTDIR_HI2LO
                                                  : AM_HAL_GPIO_PIN_INTDIR_BOTH;
    uint32_t enabled = pin < 32 ? GPIO->INT0EN : GPIO->INT1EN;
    if ((enabled >> (pin & 31) & 1) && cfg.eGPInput == AM_HAL_GPIO_PIN_INPUT_ENABLE && cfg.eIntDir == edge)
        return true; // without losing an edge that is pending
    cfg.eGPInput = AM_HAL_GPIO_PIN_INPUT_ENABLE;
    cfg.eIntDir = edge;
    am_hal_gpio_pinconfig(pin, cfg);
    am_hal_gpio_interrupt_clear(1ULL << pin); // the new direction can look like an edge
    NVIC_SetPriority(GPIO_IRQn, configLIBRARY_MAX_SYSCALL_INTERRUPT_PRIORITY + 1);
    NVIC_EnableIRQ(GPIO_IRQn);
    am_hal_gpio_interrupt_enable(1ULL << pin);
    return true;
}

void soc_pin_irq_disable(unsigned pin)
{
    am_hal_gpio_interrupt_disable(1ULL << pin); // without changing the pin, which would read 0 with INTDIR_NONE
}

void GPIO_IRQHandler(void)
{
    uint64_t pins = 0;
    am_hal_gpio_interrupt_status_get(true, &pins);
    am_hal_gpio_interrupt_clear(pins); // before the handlers, so that an edge during a handler counts again
    pin_irq(0, pins);
    pin_irq(32, pins >> 32);
    (void)GPIO->INT0STAT; // the clear must arrive before the handler returns, or it runs again
}

volatile uint32_t *(portOutputRegister)(uint32_t port)
{
    return &GPIO->WTA + port;
}

volatile uint32_t *(portInputRegister)(uint32_t port)
{
    return &GPIO->RDA + port;
}

void soc_chip_id(uint32_t id[2])
{
    id[0] = MCUCTRL->CHIPID0;
    id[1] = MCUCTRL->CHIPID1;
}

void delayMicroseconds(uint32_t us)
{
    am_hal_flash_delay(FLASH_CYCLES_US(us));
}

typedef struct {
    uint8_t pin, func;
} pad_t;

#define PAD(pin, signal) {pin, AM_HAL_PIN_##pin##_##signal}
#define NUM_PADS 12

// Without pads 20 and 21, which are SWD
static const pad_t s_tx[2][NUM_PADS] = {
    {PAD(1, UART0TX), PAD(7, UART0TX), PAD(16, UART0TX), PAD(22, UART0TX), PAD(26, UART0TX), PAD(28, UART0TX),
     PAD(30, UART0TX), PAD(39, UART0TX), PAD(41, UART0TX), PAD(44, UART0TX), PAD(48, UART0TX)},
    {PAD(8, UART1TX), PAD(10, UART1TX), PAD(12, UART1TX), PAD(14, UART1TX), PAD(18, UART1TX), PAD(24, UART1TX),
     PAD(35, UART1TX), PAD(37, UART1TX), PAD(39, UART1TX), PAD(42, UART1TX), PAD(46, UART1TX)},
};
static const pad_t s_rx[2][NUM_PADS] = {
    {PAD(2, UART0RX), PAD(11, UART0RX), PAD(17, UART0RX), PAD(23, UART0RX), PAD(27, UART0RX), PAD(29, UART0RX),
     PAD(31, UART0RX), PAD(34, UART0RX), PAD(40, UART0RX), PAD(45, UART0RX), PAD(49, UART0RX)},
    {PAD(2, UART1RX), PAD(4, UART1RX), PAD(9, UART1RX), PAD(13, UART1RX), PAD(15, UART1RX), PAD(19, UART1RX),
     PAD(25, UART1RX), PAD(36, UART1RX), PAD(38, UART1RX), PAD(40, UART1RX), PAD(43, UART1RX), PAD(47, UART1RX)},
};

static const pad_t *find_pad(const pad_t *pads, unsigned pin)
{
    for (unsigned i = 0; i < NUM_PADS; i++)
        if (pads[i].pin == pin && pin) // pin 0 is the end of a short list
            return &pads[i];
    return NULL;
}

static void *s_uart[2];

bool soc_uart_open(unsigned port, uint32_t baud, uint32_t format, unsigned rxPin, unsigned txPin)
{
    const pad_t *rx = find_pad(s_rx[port], rxPin);
    const pad_t *tx = find_pad(s_tx[port], txPin);
    if (!rx || !tx || !baud)
        return false;

    // RX is connected before the receiver starts, so that it does not see a start bit. TX comes after the transmitter
    // drives its idle level.
    am_hal_gpio_pincfg_t rxCfg = {.uFuncSel = rx->func,
                                  .ePullup = has_i2c_pullup(rxPin) ? AM_HAL_GPIO_PIN_PULLUP_24K
                                                                   : AM_HAL_GPIO_PIN_PULLUP_WEAK};
    am_hal_gpio_pinconfig(rxPin, rxCfg);

    if (!s_uart[port])
        am_hal_uart_initialize(port, &s_uart[port]);
    am_hal_uart_power_control(s_uart[port], AM_HAL_SYSCTRL_WAKE, false);
    am_hal_uart_config_t cfg = {
        .ui32BaudRate = baud,
        .ui32DataBits = format, // all of the format, these fields go into the same register
        .ui32FifoLevels = AM_HAL_UART_TX_FIFO_1_4 | AM_HAL_UART_RX_FIFO_1_4,
    };
    if (am_hal_uart_configure(s_uart[port], &cfg) != AM_HAL_STATUS_SUCCESS) {
        soc_uart_close(port, rxPin, txPin);
        return false;
    }

    am_hal_gpio_pincfg_t txCfg = {.uFuncSel = tx->func, .eDriveStrength = AM_HAL_GPIO_PIN_DRIVESTRENGTH_2MA};
    am_hal_gpio_pinconfig(txPin, txCfg);
    return true;
}

void soc_uart_close(unsigned port, unsigned rxPin, unsigned txPin)
{
    // Pins first: a TX pin that goes low draws current from the pull-up of the USB converter
    am_hal_gpio_pinconfig(txPin, g_AM_HAL_GPIO_DISABLE);
    am_hal_gpio_pinconfig(rxPin, g_AM_HAL_GPIO_DISABLE);
    am_hal_uart_power_control(s_uart[port], AM_HAL_SYSCTRL_DEEPSLEEP, false);
}
