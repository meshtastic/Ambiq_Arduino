// SPDX-License-Identifier: LGPL-2.1-or-later
//
// File system area in the internal flash. The functions take offsets, so no value can reach the firmware, the bootloader
// or the pages behind the area.
#include "../soc.h"
#include "Arduino.h"
#include "am_mcu_apollo.h"

// The vectors and all interrupt handlers are in flash, which cannot be read while it is busy. So nothing may interrupt the
// boot ROM functions, not even a handler above the FreeRTOS limit. The flash cache flushes itself.

// RAK's bootloader waits for an upload instead of starting the firmware when the first byte of this page is 0xAA, the
// value RAK's firmware writes for AT+BOOT. The bootloader erases the page before every application start.
void soc_enter_bootloader(void)
{
    uint32_t flag = 0xFFFFFFAA; // in RAM, like all data for the boot ROM
    __disable_irq();
    am_hal_flash_program_main(AM_HAL_FLASH_PROGRAM_KEY, &flag, (uint32_t *)0xFE000, 1);
    NVIC_SystemReset();
}

bool soc_fs_erase(uint32_t offset)
{
    uint32_t size = __fs_end__ - __fs_start__;
    configASSERT(offset < size && offset % AM_HAL_FLASH_PAGE_SIZE == 0);
    uint32_t addr = (uint32_t)__fs_start__ + offset;

    uint32_t primask = __get_PRIMASK();
    __disable_irq(); // for up to 20 ms
    int err = am_hal_flash_page_erase(AM_HAL_FLASH_PROGRAM_KEY, AM_HAL_FLASH_ADDR2INST(addr), AM_HAL_FLASH_ADDR2PAGE(addr));
    __set_PRIMASK(primask);
    return !err;
}

bool soc_fs_program(uint32_t offset, const void *data, uint32_t size)
{
    uint32_t total = __fs_end__ - __fs_start__;
    configASSERT(size <= total && offset <= total - size && (offset | size) % 16 == 0 && (uint32_t)data % 4 == 0);
    uint32_t *to = (uint32_t *)(__fs_start__ + offset);
    uint32_t *from = (uint32_t *)data;

    for (uint32_t words = size / 4, n; words; words -= n, from += n, to += n) {
        n = words < 32 ? words : 32; // about 0.5 ms, so that the FIFO of the UART does not overflow
        uint32_t primask = __get_PRIMASK();
        __disable_irq();
        int err = am_hal_flash_program_main(AM_HAL_FLASH_PROGRAM_KEY, from, to, n);
        __set_PRIMASK(primask);
        if (err)
            return false;
    }
    return true;
}
