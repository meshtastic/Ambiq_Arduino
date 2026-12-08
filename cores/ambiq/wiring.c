// SPDX-License-Identifier: LGPL-2.1-or-later
#include "Arduino.h"
#include "am_mcu_apollo.h"

void digitalWrite(uint32_t pin, uint32_t value)
{
    am_hal_gpio_state_write(pin, value ? AM_HAL_GPIO_OUTPUT_SET : AM_HAL_GPIO_OUTPUT_CLEAR);
}

int digitalRead(uint32_t pin)
{
    uint32_t state = LOW;
    am_hal_gpio_state_read(pin, AM_HAL_GPIO_INPUT_READ, &state);
    return state;
}

// Busy wait until FreeRTOS is in (Phase 2).
void delay(uint32_t ms)
{
    while (ms--)
        delayMicroseconds(1000);
}
