// SPDX-License-Identifier: LGPL-2.1-or-later
#include "Arduino.h"
#include "am_mcu_apollo.h"
#include "soc/soc.h"

static void (*volatile s_handler[AM_HAL_GPIO_MAX_PADS])(void);

int attachInterrupt(uint32_t pin, void (*handler)(void), uint32_t mode)
{
    if (pin >= AM_HAL_GPIO_MAX_PADS || !handler || (mode != RISING && mode != FALLING && mode != CHANGE))
        return 0;
    // In one step, because the old handler may detach the pin
    uint32_t primask = __get_PRIMASK();
    __disable_irq();
    bool ok = soc_pin_irq_enable(pin, mode);
    s_handler[pin] = ok ? handler : NULL;
    __set_PRIMASK(primask);
    return ok;
}

// Handlers call this too, also for their own pin
void detachInterrupt(uint32_t pin)
{
    if (pin >= AM_HAL_GPIO_MAX_PADS)
        return;
    soc_pin_irq_disable(pin);
    s_handler[pin] = NULL;
}

void pin_irq(unsigned first, uint32_t pins)
{
    for (; pins; pins &= pins - 1) {
        void (*handler)(void) = s_handler[first + __builtin_ctz(pins)];
        if (handler) // another handler may have detached it
            handler();
    }
}

// 1 inside taskENTER_CRITICAL() or with interrupts masked, 0 otherwise. Not the depth: the port keeps that private.
unsigned long uxGetCriticalNestingDepth(void)
{
    return __get_BASEPRI() || __get_PRIMASK();
}
