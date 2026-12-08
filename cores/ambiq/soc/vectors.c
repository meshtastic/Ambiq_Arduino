// SPDX-License-Identifier: LGPL-2.1-or-later
#include "am_mcu_apollo.h"
#include <stdlib.h>

#if defined(AM_PART_APOLLO3)
#define IRQ_LIST "apollo3/irqs_apollo3.h"
#elif defined(AM_PART_APOLLO510)
#define IRQ_LIST "apollo5/irqs_apollo510.h"
#elif defined(AM_PART_APOLLO510L)
#define IRQ_LIST "apollo5/irqs_apollo510L.h"
#else
#error "No interrupt list for this part"
#endif

typedef void (*vector_t)(void);

extern uint32_t __StackTop[];
void Reset_Handler(void);

// Faults and interrupts without a handler. abort() prints the number of the exception and resets.
void Default_Handler(void)
{
    abort();
}

#define WEAK_HANDLER(name) void name(void) __attribute__((weak, alias("Default_Handler")));

WEAK_HANDLER(NMI_Handler)
WEAK_HANDLER(HardFault_Handler)
WEAK_HANDLER(MemManage_Handler)
WEAK_HANDLER(BusFault_Handler)
WEAK_HANDLER(UsageFault_Handler)
WEAK_HANDLER(SecureFault_Handler)
WEAK_HANDLER(SVC_Handler)
WEAK_HANDLER(DebugMon_Handler)
WEAK_HANDLER(PendSV_Handler)
WEAK_HANDLER(SysTick_Handler)

#define IRQ(name) WEAK_HANDLER(name##_IRQHandler)
#include IRQ_LIST
#undef IRQ

__attribute__((section(".vectors"), used)) const vector_t g_vectors[16 + MAX_IRQn] = {
    [0] = (vector_t)__StackTop,
    [1] = Reset_Handler,
    [2] = NMI_Handler,
    [3] = HardFault_Handler,
    [4] = MemManage_Handler,
    [5] = BusFault_Handler,
    [6] = UsageFault_Handler,
    [7] = SecureFault_Handler, // reserved on Cortex-M4
    [11] = SVC_Handler,
    [12] = DebugMon_Handler,
    [14] = PendSV_Handler,
    [15] = SysTick_Handler,
#define IRQ(name) [16 + name##_IRQn] = name##_IRQHandler,
#include IRQ_LIST
#undef IRQ
};
