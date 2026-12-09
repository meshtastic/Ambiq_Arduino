// SPDX-License-Identifier: LGPL-2.1-or-later
#pragma once

// Sketches see this file through Arduino.h. Do not include am_mcu_apollo.h here: the device headers define macros
// such as ADC, GPIO and RTC.

#define configCPU_CLOCK_HZ F_CPU
#define configTICK_RATE_HZ 1024 // 32 counts of the 32768 Hz system timer, see tick.c
#define configTICK_TYPE_WIDTH_IN_BITS TICK_TYPE_WIDTH_32_BITS

// 2: tick.c has the sleep code, not the port. If tick.c is not linked, the build fails instead of using SysTick.
#define configUSE_TICKLESS_IDLE 2

#define configUSE_PREEMPTION 1
#define configMAX_PRIORITIES 16 // Meshtastic uses 10
#define configMINIMAL_STACK_SIZE 256 // words. The idle task runs the sleep code and frees deleted tasks
#define configMAX_TASK_NAME_LEN 16
#define configUSE_IDLE_HOOK 0
#define configUSE_TICK_HOOK 0
#define configCHECK_FOR_STACK_OVERFLOW 2

#define configUSE_MUTEXES 1
#define configUSE_RECURSIVE_MUTEXES 1
#define configUSE_COUNTING_SEMAPHORES 1
#define configUSE_TIMERS 1
#define configTIMER_TASK_PRIORITY 2
#define configTIMER_QUEUE_LENGTH 32
#define configTIMER_TASK_STACK_DEPTH 256

#define configSUPPORT_STATIC_ALLOCATION 1
#define configKERNEL_PROVIDED_STATIC_MEMORY 1
#define configUSE_NEWLIB_REENTRANT 1 // printf("%f") is not safe in two tasks without it

#define INCLUDE_vTaskDelay 1
#define INCLUDE_xTaskDelayUntil 1
#define INCLUDE_vTaskDelete 1
#define INCLUDE_vTaskSuspend 1
#define INCLUDE_vTaskPrioritySet 1
#define INCLUDE_uxTaskPriorityGet 1
#define INCLUDE_uxTaskGetStackHighWaterMark 1
#define INCLUDE_xTaskGetSchedulerState 1
#define INCLUDE_xTaskGetHandle 1
#define INCLUDE_eTaskGetState 1
#define INCLUDE_xTimerPendFunctionCall 1

#ifdef AM_PART_APOLLO3
#define configPRIO_BITS 3
#define vPortSVCHandler SVC_Handler
#define xPortPendSVHandler PendSV_Handler
#else
#define configPRIO_BITS 4
#define configENABLE_FPU 1
#define configENABLE_MVE 1
#define configENABLE_MPU 0
#define configENABLE_TRUSTZONE 0
#define configRUN_FREERTOS_SECURE_ONLY 1
#endif

// For NVIC_SetPriority(). Interrupts that call FreeRTOS functions must be in this range.
#define configLIBRARY_MAX_SYSCALL_INTERRUPT_PRIORITY 2
#ifndef __ASSEMBLER__
// In interrupts.c, for NimBLE-Arduino, which knows it from the kernels of the ESP32 and nRF5 cores
#ifdef __cplusplus
extern "C" unsigned long uxGetCriticalNestingDepth(void);
#else
unsigned long uxGetCriticalNestingDepth(void);
#endif
#endif

#define configLIBRARY_LOWEST_INTERRUPT_PRIORITY ((1 << configPRIO_BITS) - 1)

// The same as register values
#define configMAX_SYSCALL_INTERRUPT_PRIORITY (configLIBRARY_MAX_SYSCALL_INTERRUPT_PRIORITY << (8 - configPRIO_BITS))
#define configKERNEL_INTERRUPT_PRIORITY (configLIBRARY_LOWEST_INTERRUPT_PRIORITY << (8 - configPRIO_BITS))

#ifdef __cplusplus
extern "C"
#endif
    void __assert_func(const char *file, int line, const char *func, const char *expr) __attribute__((noreturn));
#define configASSERT(x)                                                                                                \
    do {                                                                                                               \
        if (!(x))                                                                                                      \
            __assert_func(__FILE_NAME__, __LINE__, "", "");                                                            \
    } while (0)
