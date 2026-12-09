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

unsigned long pulseIn(uint32_t pin, uint32_t state, unsigned long timeout)
{
    uint32_t start = micros();
    while (digitalRead(pin) == (int)state) // a pulse that has already begun
        if (micros() - start > timeout)
            return 0;
    while (digitalRead(pin) != (int)state)
        if (micros() - start > timeout)
            return 0;
    uint32_t edge = micros();
    while (digitalRead(pin) == (int)state)
        if (micros() - start > timeout)
            return 0;
    return micros() - edge;
}

void tone(uint32_t pin, unsigned int frequency, unsigned long duration) {}

void noTone(uint32_t pin) {}
