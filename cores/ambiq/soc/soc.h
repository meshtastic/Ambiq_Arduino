// SPDX-License-Identifier: LGPL-2.1-or-later
#pragma once

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

// What each backend in soc/<family>/ provides, besides pinMode() and delayMicroseconds() from Arduino.h.

// Clocks, caches and power. Runs before the global constructors.
void soc_init(void);

// Sleeps until an interrupt is pending. Called and returns with PRIMASK set.
void soc_sleep(void);
// Powers all peripherals down, sleeps deep for ms (UINT32_MAX: until a reset) and then restarts the chip
void soc_power_off(uint32_t ms) __attribute__((noreturn));

// Powers the UART up at the pins, with FIFOs on. format is one of the SERIAL_8N1 values. Returns false if the baud rate
// or a pin is not possible.
bool soc_uart_open(unsigned port, uint32_t baud, uint32_t format, unsigned rxPin, unsigned txPin);
// Powers it down and disconnects the pins.
void soc_uart_close(unsigned port, unsigned rxPin, unsigned txPin);

// Interrupt of a pin: RISING, FALLING or CHANGE. Keeps the function and the pull-up of the pin. Calls pin_irq(). Called
// with interrupts masked.
bool soc_pin_irq_enable(unsigned pin, unsigned mode);
// Also works in the handler of the pin
void soc_pin_irq_disable(unsigned pin);

// ADC channel of a pin, or -1. Connects the pin to the ADC.
int soc_adc_channel(unsigned pin);
// Channel for soc_adc_read() that needs no pin
unsigned soc_adc_noise_channel(void);
// Converts count times at 14 bits. The ADC only has power during the call. The caller keeps other tasks away.
bool soc_adc_read(unsigned channel, unsigned reference, uint16_t *samples, unsigned count);
// Copies the number of this chip, which is unique but not secret
void soc_chip_id(uint32_t id[2]);

// Number of the IO master that has SPI on these pins, or -1
int soc_spi_find(unsigned misoPin, unsigned sckPin, unsigned mosiPin);
// Pins while it has no power. SCK rests at the level of the mode.
void soc_spi_idle(unsigned iom, unsigned mode);
// Powers it up in full duplex mode and connects the pins. The clock is never faster than hz, but at least 2930 Hz.
bool soc_spi_open(unsigned iom, uint32_t hz, unsigned mode, bool lsbFirst);
void soc_spi_close(unsigned iom, unsigned mode);

// The same for I2C at 100 or 400 kHz. The bus must be idle. The pins are disconnected after soc_i2c_close().
int soc_i2c_find(unsigned sdaPin, unsigned sclPin);
bool soc_i2c_open(unsigned iom, uint32_t hz);
void soc_i2c_close(unsigned iom);

// File system area, from the linker script. Offsets count from its start.
#define SOC_FS_PAGE_SIZE 8192
extern uint8_t __fs_start__[], __fs_end__[];
bool soc_fs_erase(uint32_t offset);
// Offset and size in steps of 16, data in RAM and aligned to 4. Only once after each erase.
bool soc_fs_program(uint32_t offset, const void *data, uint32_t size);

// Restarts into the serial bootloader of the board, if it has one. Called in the handler of Serial's UART.
void soc_enter_bootloader(void);

// Shared, in interrupts.c. Calls the handlers of pins first + n for each bit n.
void pin_irq(unsigned first, uint32_t pins);

// Shared, in sha256.c
void sha256(const void *data, size_t size, uint8_t hash[32]);

// Shared, in tick.c

// Starts the system timer. Needs soc_init().
void tick_init(void);

// True in a task that may wait: the scheduler runs and interrupts are not masked.
bool can_block(void);

// Sleeps with PRIMASK set until the system timer has counted this far, at most 2^30. Takes the compares of the tick,
// which goes on when interrupts are unmasked. Needs the compare interrupts enabled in the NVIC.
void tick_sleep_masked(uint32_t counts);

#ifdef __cplusplus
}
#endif
