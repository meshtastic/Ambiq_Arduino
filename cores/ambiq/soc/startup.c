// SPDX-License-Identifier: LGPL-2.1-or-later
#include "am_mcu_apollo.h"
#include "soc.h"
#include <string.h>

extern void (*const g_vectors[])(void);
extern uint32_t __data_load__[], __data_start__[], __data_end__[], __bss_start__[], __bss_end__[], __StackLimit[];

extern void __libc_init_array(void);
extern int main(void);

// Called by __libc_init_array(). The image is linked without crt0 and crti.
void _init(void) {}

__attribute__((noinline, noreturn)) static void start(void)
{
    memcpy(__data_start__, __data_load__, (uintptr_t)__data_end__ - (uintptr_t)__data_start__);
    memset(__bss_start__, 0, (uintptr_t)__bss_end__ - (uintptr_t)__bss_start__);

    // A bootloader can leave interrupts enabled
    for (unsigned i = 0; i < (MAX_IRQn + 31) / 32; i++) {
        NVIC->ICER[i] = 0xFFFFFFFF;
        NVIC->ICPR[i] = 0xFFFFFFFF;
    }

    soc_init();
    tick_init();
    __libc_init_array();
    main();
    for (;;)
        ;
}

// The FPU comes first and start() stays out of line: compiler and libc may use FP or MVE registers in any function.
// Interrupts stay masked until the scheduler starts, as RAK's bootloader leaves them. Otherwise code that waits for an
// interrupt in a global constructor would work after a start with the debugger and hang after a normal one.
__attribute__((noreturn)) void Reset_Handler(void)
{
    __disable_irq();
    SCB->CPACR |= (3UL << 20) | (3UL << 22);
    __DSB();
    __ISB();
    SCB->VTOR = (uint32_t)g_vectors;
#if __ARM_ARCH >= 8
    __set_MSPLIM((uint32_t)__StackLimit);
#endif
    start();
}
