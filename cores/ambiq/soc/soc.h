// SPDX-License-Identifier: LGPL-2.1-or-later
#pragma once

#include <stdbool.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

// What each backend in soc/<family>/ provides, besides pinMode() and delayMicroseconds() from Arduino.h.

// Clocks, caches and power. Runs before the global constructors.
void soc_init(void);

// Sleeps until an interrupt is pending. Called and returns with PRIMASK set.
void soc_sleep(void);

// Powers the UART up at the pins, with FIFOs on. format is one of the SERIAL_8N1 values. Returns false if the baud rate
// or a pin is not possible.
bool soc_uart_open(unsigned port, uint32_t baud, uint32_t format, unsigned rxPin, unsigned txPin);
// Powers it down and disconnects the pins.
void soc_uart_close(unsigned port, unsigned rxPin, unsigned txPin);

// Shared, in tick.c

// Starts the system timer. Needs soc_init().
void tick_init(void);

// True in a task that may wait: the scheduler runs and interrupts are not masked.
bool can_block(void);

#ifdef __cplusplus
}
#endif
