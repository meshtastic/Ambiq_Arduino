// SPDX-License-Identifier: LGPL-2.1-or-later
//
// Time base and FreeRTOS tick on the system timer (STIMER), which counts at 32768 Hz from the crystal, also in deep
// sleep.
//
// The tick interrupt does not count itself. It compares the timer with the last tick and catches up, so late, lost,
// double and software triggered interrupts are all harmless.
#include "Arduino.h"
#include "am_mcu_apollo.h"
#include "soc/soc.h"
#include <sys/time.h>

_Static_assert(configPRIO_BITS == __NVIC_PRIO_BITS, "configPRIO_BITS does not match the part");

#define COUNTS_PER_TICK (32768 / configTICK_RATE_HZ)
#define MAX_SLEEP_TICKS ((1UL << 30) / COUNTS_PER_TICK) // 9 hours. time_now() has to run every 18 hours
#define MIN_DELTA 4                                     // shortest distance of a compare that is safe on all parts

#ifdef AM_PART_APOLLO3
// Erratum ERR026: the timer can count two at once and step over compare A. Compare B follows one count later.
#define COMPARE_ENABLE (AM_HAL_STIMER_CFG_COMPARE_A_ENABLE | AM_HAL_STIMER_CFG_COMPARE_B_ENABLE)
#define COMPARE_INTS (AM_HAL_STIMER_INT_COMPAREA | AM_HAL_STIMER_INT_COMPAREB)
#else
#define COMPARE_ENABLE AM_HAL_STIMER_CFG_COMPARE_A_ENABLE
#define COMPARE_INTS AM_HAL_STIMER_INT_COMPAREA
#endif

static uint32_t s_counter;       // last value read from the timer
static uint64_t s_now;           // counts since tick_init(), as of that read
static volatile uint32_t s_tick; // value of s_now at the last tick given to the kernel

static uint64_t time_now(void)
{
    uint32_t primask = __get_PRIMASK();
    __disable_irq();
    uint32_t counter = am_hal_stimer_counter_get();
    int32_t elapsed = counter - s_counter;
    if (elapsed > 0) { // never backwards after a bad read
        s_counter = counter;
        s_now += elapsed;
    }
    uint64_t now = s_now;
    __set_PRIMASK(primask);
    return now;
}

bool can_block(void)
{
    return !__get_IPSR() && !__get_PRIMASK() && !__get_BASEPRI() && xTaskGetSchedulerState() == taskSCHEDULER_RUNNING;
}

uint32_t millis(void)
{
    // Each read of the timer is reported to add a count now and then on Apollo3, and sketches poll millis(). The tick
    // keeps s_now fresh, so read the timer only where the tick cannot run.
    uint64_t now;
    if (can_block()) {
        __disable_irq();
        now = s_now;
        __enable_irq();
    } else {
        now = time_now();
    }
    return now * 125 >> 12;
}

uint32_t micros(void)
{
    return time_now() * 15625 >> 9;
}

// Uptime for gettimeofday() and time(), as on other boards without a calendar clock. Only libc calls it.
__attribute__((used)) int _gettimeofday(struct timeval *tv, void *tz)
{
    (void)tz;
    if (tv) {
        uint64_t now = time_now();
        tv->tv_sec = now >> 15;
        tv->tv_usec = (now & 0x7FFF) * 15625 >> 9;
    }
    return 0;
}

void delay(uint32_t ms)
{
    if (!can_block()) {
        while (ms--)
            delayMicroseconds(1000);
        return;
    }
    if (ms == 0) {
        taskYIELD();
        return;
    }
    // Wake at the first tick that is not too early. A tick between the two reads would make the difference negative.
    __disable_irq();
    uint32_t sinceTick = (uint32_t)time_now() - s_tick;
    __enable_irq();
    uint64_t counts = sinceTick + (ms * 4096ULL + 124) / 125;
    uint64_t ticks = (counts + COUNTS_PER_TICK - 1) / COUNTS_PER_TICK;
    vTaskDelay(ticks < portMAX_DELAY ? ticks : portMAX_DELAY - 1);
}

void yield(void)
{
    if (can_block())
        taskYIELD();
}

void tick_init(void)
{
    // The timer keeps its settings through a software reset
    am_hal_stimer_int_disable(0xFFFFFFFF);
    am_hal_stimer_int_clear(0xFFFFFFFF);
    am_hal_stimer_config(AM_HAL_STIMER_XTAL_32KHZ | COMPARE_ENABLE);

    // Wait for the crystal. Without it there is no tick and no sleep, so there is no point in going on.
    uint32_t counter = am_hal_stimer_counter_get();
    while (am_hal_stimer_counter_get() == counter)
        delayMicroseconds(100);
    s_counter = am_hal_stimer_counter_get();
}

static void wake_at(uint32_t target, uint32_t now)
{
    int32_t delta = target - now;
    if (delta < MIN_DELTA)
        delta = MIN_DELTA;
    am_hal_stimer_compare_delta_set(0, delta);
#ifdef AM_PART_APOLLO3
    am_hal_stimer_compare_delta_set(1, delta + 1);
#endif
}

void tick_sleep_masked(uint32_t counts)
{
    // Clear after the new compares are set: an old one can match until the HAL turns it off, and would end the sleep
    // at once. The new ones are at least MIN_DELTA away.
    wake_at(counts, 0);
    am_hal_stimer_int_clear(COMPARE_INTS);
    // The clear can still wait in the bus. If the line is up when the NVIC is cleared, the NVIC sets the interrupt
    // pending again, and with PRIMASK set nothing clears it: each sleep would end at once.
    (void)am_hal_stimer_int_status_get(false);
    NVIC_ClearPendingIRQ(STIMER_CMPR0_IRQn);
#ifdef AM_PART_APOLLO3
    NVIC_ClearPendingIRQ(STIMER_CMPR1_IRQn);
#endif
    while (!(am_hal_stimer_int_status_get(false) & COMPARE_INTS))
        soc_sleep();
}

void STIMER_CMPR0_IRQHandler(void)
{
    am_hal_stimer_int_clear(COMPARE_INTS);

    UBaseType_t mask = taskENTER_CRITICAL_FROM_ISR();
    uint32_t now = time_now();
    BaseType_t yield = pdFALSE;
    while (now - s_tick >= COUNTS_PER_TICK) {
        s_tick += COUNTS_PER_TICK;
        yield |= xTaskIncrementTick();
    }
    wake_at(s_tick + COUNTS_PER_TICK, now);
    taskEXIT_CRITICAL_FROM_ISR(mask);
    portYIELD_FROM_ISR(yield);
}

#ifdef AM_PART_APOLLO3
void STIMER_CMPR1_IRQHandler(void)
{
    STIMER_CMPR0_IRQHandler();
}
#endif

static void enable_tick_irq(IRQn_Type irq)
{
    NVIC_SetPriority(irq, configLIBRARY_LOWEST_INTERRUPT_PRIORITY);
    NVIC_EnableIRQ(irq);
}

// Called by the kernel when the scheduler starts
void vPortSetupTimerInterrupt(void)
{
    s_tick = time_now();
    enable_tick_irq(STIMER_CMPR0_IRQn);
#ifdef AM_PART_APOLLO3
    enable_tick_irq(STIMER_CMPR1_IRQn);
#endif
    am_hal_stimer_int_enable(COMPARE_INTS);
    wake_at(s_tick + COUNTS_PER_TICK, s_tick);
}

// Called by the idle task with the scheduler suspended, when nothing is due for idleTicks
void vPortSuppressTicksAndSleep(TickType_t idleTicks)
{
    // PRIMASK and not a critical section: an interrupt masked by BASEPRI does not end the sleep
    __disable_irq();
    uint32_t now = time_now();
    if (eTaskConfirmSleepModeStatus() != eAbortSleep && now - s_tick < COUNTS_PER_TICK) {
        if (idleTicks > MAX_SLEEP_TICKS)
            idleTicks = MAX_SLEEP_TICKS;
        wake_at(s_tick + idleTicks * COUNTS_PER_TICK, now);

        soc_sleep();

        // Correct the tick count before any interrupt handler runs. The tick interrupt takes care of the rest.
        uint32_t ticks = ((uint32_t)time_now() - s_tick) / COUNTS_PER_TICK;
        if (ticks > idleTicks)
            ticks = idleTicks;
        if (ticks) {
            s_tick += ticks * COUNTS_PER_TICK;
            vTaskStepTick(ticks);
        }
    }
    // Sets the compare for the next tick. Also restarts the tick if a compare was lost.
    NVIC_SetPendingIRQ(STIMER_CMPR0_IRQn);
    __enable_irq();
}
