// SPDX-License-Identifier: LGPL-2.1-or-later
#include "../soc.h"
#include "Arduino.h"
#include "am_mcu_apollo.h"

void soc_init(void)
{
    // Phase 2: 48 MHz clock, cache, low power init
}

void pinMode(uint32_t pin, uint32_t mode)
{
    switch (mode) {
    case OUTPUT:
        am_hal_gpio_pinconfig(pin, g_AM_HAL_GPIO_OUTPUT_WITH_READ);
        break;
    case INPUT_PULLUP:
        am_hal_gpio_pinconfig(pin, g_AM_HAL_GPIO_INPUT_PULLUP);
        break;
    default:
        am_hal_gpio_pinconfig(pin, g_AM_HAL_GPIO_INPUT);
    }
}

void delayMicroseconds(uint32_t us)
{
    am_hal_flash_delay(FLASH_CYCLES_US(us));
}
