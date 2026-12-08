// SPDX-License-Identifier: LGPL-2.1-or-later
#include "../soc.h"
#include "Arduino.h"
#include "am_mcu_apollo.h"

void soc_init(void)
{
    // Phase 8: low power init, SIMO buck, caches
}

void pinMode(uint32_t pin, uint32_t mode)
{
    am_hal_gpio_pincfg_t cfg = mode == OUTPUT ? am_hal_gpio_pincfg_output_with_read : am_hal_gpio_pincfg_input;
    if (mode == INPUT_PULLUP)
        cfg.GP.cfg_b.ePullup = AM_HAL_GPIO_PIN_PULLUP_100K;
    am_hal_gpio_pinconfig(pin, cfg);
}

void delayMicroseconds(uint32_t us)
{
    am_hal_delay_us(us);
}
