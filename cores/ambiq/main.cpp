// SPDX-License-Identifier: LGPL-2.1-or-later
#include "Arduino.h"
#include "am_mcu_apollo.h"
#include <errno.h>
#include <sys/stat.h>

#ifndef LOOP_STACK_SZ
#define LOOP_STACK_SZ 2048 // words, not bytes
#endif

static StackType_t s_loopStack[LOOP_STACK_SZ];
static StaticTask_t s_loopTask;

static void loopTask(void *)
{
    setup();
    for (;;) {
        loop();
        yield();
    }
}

int main()
{
    xTaskCreateStatic(loopTask, "loop", LOOP_STACK_SZ, nullptr, 1, s_loopStack, &s_loopTask);
    vTaskStartScheduler();
}

// Prints the reason if Serial is open, then stops in the debugger or resets
[[noreturn]] static void panic(const char *what, const char *where, int line)
{
    __disable_irq();
    Serial.printf("\r\n%s: %s:%d\r\n", what, where, line);
    Serial.flush();
    if (CoreDebug->DHCSR & CoreDebug_DHCSR_C_DEBUGEN_Msk)
        __BKPT(0);
    NVIC_SystemReset();
}

// What libc and the compiler expect from the core. Only libraries refer to these functions, so link time optimization
// would drop them without "used".
#define USED __attribute__((used))

extern "C" {

extern char end[], __StackLimit[];

USED void *_sbrk(ptrdiff_t incr)
{
    static char *top = end;
    if (incr > __StackLimit - top || incr < end - top) {
        errno = ENOMEM;
        return (void *)-1;
    }
    char *prev = top;
    top += incr;
    return prev;
}

// printf() goes to Serial. All tasks share its buffer without a lock, so use Serial.printf() in more than one task.
USED int _write(int, const void *buffer, size_t size)
{
    Serial.write((const uint8_t *)buffer, size);
    return size;
}

USED int _read(int, void *, size_t)
{
    return 0;
}

USED int _close(int)
{
    return -1;
}

USED off_t _lseek(int, off_t, int)
{
    return -1;
}

USED int _getpid()
{
    return 1;
}

// libc calls this through raise() if arc4random() gets no seed. It would go on with the same numbers on every device.
USED int _kill(int, int)
{
    abort();
}

// A terminal, so that libc sends each line and does not wait for a full buffer
USED int _isatty(int)
{
    return 1;
}

USED int _fstat(int, struct stat *st)
{
    st->st_mode = S_IFCHR;
    return 0;
}

USED void __malloc_lock(struct _reent *)
{
    configASSERT(!__get_IPSR());
    if (xTaskGetSchedulerState() != taskSCHEDULER_NOT_STARTED)
        vTaskSuspendAll();
}

USED void __malloc_unlock(struct _reent *)
{
    if (xTaskGetSchedulerState() != taskSCHEDULER_NOT_STARTED)
        xTaskResumeAll();
}

// Locks of libc, which are empty there. Each is a byte that is 0 at the start. Without them arc4random() can return the
// same number in two tasks, or 0. Not with the scheduler suspended, because getentropy() runs with such a lock held.
USED void __wrap___retarget_lock_acquire(void *lock)
{
    while (__atomic_test_and_set(lock, __ATOMIC_ACQUIRE))
        vTaskDelay(1);
}

USED void __wrap___retarget_lock_release(void *lock)
{
    __atomic_clear(lock, __ATOMIC_RELEASE);
}

// Static variables in functions. Byte 0 of the guard: constructed. Byte 1: a task is at it.
USED int __cxa_guard_acquire(uint8_t *guard)
{
    while (!__atomic_load_n(&guard[0], __ATOMIC_ACQUIRE)) {
        if (!__atomic_test_and_set(&guard[1], __ATOMIC_ACQUIRE))
            return !__atomic_load_n(&guard[0], __ATOMIC_ACQUIRE);
        vTaskDelay(1);
    }
    return 0;
}

USED void __cxa_guard_release(uint8_t *guard)
{
    __atomic_store_n(&guard[0], 1, __ATOMIC_RELEASE);
}

// Global objects are never destroyed
USED void *__dso_handle = nullptr;
USED int __aeabi_atexit(void *, void (*)(void *), void *)
{
    return 0;
}

// Failed assert() and configASSERT(). Weak, because Meshtastic has its own.
USED __attribute__((weak)) void __assert_func(const char *file, int line, const char *, const char *)
{
    panic("assert", file, line);
}

// Out of memory in operator new, call of a pure virtual function, and Default_Handler(). The number is 0 in a task, 3
// in a hard fault and 16 + n in interrupt n.
USED void abort()
{
    panic("abort", xTaskGetCurrentTaskHandle() ? pcTaskGetName(nullptr) : "startup", __get_IPSR());
}

void vApplicationStackOverflowHook(TaskHandle_t, char *name)
{
    panic("stack overflow", name, 0);
}
}
