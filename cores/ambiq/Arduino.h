// SPDX-License-Identifier: LGPL-2.1-or-later
#pragma once

#include <math.h>
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

#include "avr/dtostrf.h"
#include "avr/pgmspace.h"
#include "itoa.h"
#include "variant.h"

#include <FreeRTOS.h>
#include <queue.h>
#include <semphr.h>
#include <task.h>
#include <timers.h>

typedef bool boolean;
typedef uint8_t byte;
typedef uint16_t word;

#define LOW 0
#define HIGH 1

#define INPUT 0
#define OUTPUT 1
#define INPUT_PULLUP 2
#define INPUT_PULLDOWN 3 // Apollo3 has a pull-down on pad 20 only, other pads become a plain input

// For attachInterrupt(). There are no level interrupts.
#define CHANGE 2
#define FALLING 3
#define RISING 4

// For analogReference(). The range is 0 V to the reference. On purpose without the names for 2.4 and 3.0 V of the nRF
// cores: code that uses them would compute wrong voltages.
#define AR_INTERNAL_2_0 0
#define AR_INTERNAL_1_5 1
#define AR_INTERNAL AR_INTERNAL_2_0
#define AR_DEFAULT AR_INTERNAL_2_0

typedef enum { LSBFIRST = 0, MSBFIRST = 1 } BitOrder;

#define PI 3.1415926535897932384626433832795
#define HALF_PI 1.5707963267948966192313216916398
#define TWO_PI 6.283185307179586476925286766559
#define DEG_TO_RAD 0.017453292519943295769236907684886
#define RAD_TO_DEG 57.295779513082320876798154814105

#define constrain(amt, low, high) ((amt) < (low) ? (low) : ((amt) > (high) ? (high) : (amt)))
#define radians(deg) ((deg) * DEG_TO_RAD)
#define degrees(rad) ((rad) * RAD_TO_DEG)
#define sq(x) ((x) * (x))

#define lowByte(w) ((uint8_t)((w) & 0xff))
#define highByte(w) ((uint8_t)((w) >> 8))
#define bit(b) (1UL << (b))
#define bitRead(value, bit) (((value) >> (bit)) & 0x01)
#define bitSet(value, bit) ((value) |= (1UL << (bit)))
#define bitClear(value, bit) ((value) &= ~(1UL << (bit)))
#define bitWrite(value, bit, bitvalue) ((bitvalue) ? bitSet(value, bit) : bitClear(value, bit))

// Not through CMSIS, whose device headers define macros such as ADC and GPIO
#define interrupts() __asm volatile("cpsie i" ::: "memory")
#define noInterrupts() __asm volatile("cpsid i" ::: "memory")

#ifdef __cplusplus
extern "C" {
#endif

void setup(void);
void loop(void);

// Pin numbers are the pad numbers of the SoC on every variant.
void pinMode(uint32_t pin, uint32_t mode);
void digitalWrite(uint32_t pin, uint32_t value);
int digitalRead(uint32_t pin);

#define digitalPinToInterrupt(pin) (pin)
// Returns 0 if it is not possible. The handler may call FreeRTOS functions that end in FromISR, but must not wait.
int attachInterrupt(uint32_t pin, void (*handler)(void), uint32_t mode);
void detachInterrupt(uint32_t pin);

// Takes about 1 ms. Returns 0 for a pin without ADC. The source must charge 4 pF in 0.2 us, so a divider with high
// resistors needs a capacitor at the pin.
uint32_t analogRead(uint32_t pin);
void analogReadResolution(int bits); // 10 after the start, the ADC has 14
void analogReference(uint32_t reference);

// Pins as bits of 32 bit registers, for libraries that bypass digitalWrite(). They are not safe against interrupts that
// change another pin of the same register.
#define digitalPinToPort(pin) ((pin) >> 5)
#define digitalPinToBitMask(pin) (1UL << ((pin)&31))
volatile uint32_t *portOutputRegister(uint32_t port);
volatile uint32_t *portInputRegister(uint32_t port);
#define portOutputRegister(port) portOutputRegister(port) // some libraries test for the macro
#define portInputRegister(port) portInputRegister(port)

// Length of the next pulse in us, 0 if there is none in time. In steps of 30.5 us.
unsigned long pulseIn(uint32_t pin, uint32_t state, unsigned long timeout
#ifdef __cplusplus
                      = 1000000
#endif
);

// There is no sound output yet, these do nothing
void tone(uint32_t pin, unsigned int frequency, unsigned long duration
#ifdef __cplusplus
          = 0
#endif
);
void noTone(uint32_t pin);

uint32_t millis(void);
uint32_t micros(void); // in steps of 30.5 us
void delay(uint32_t ms);
void delayMicroseconds(uint32_t us);
void yield(void);

static inline long map(long x, long inMin, long inMax, long outMin, long outMax)
{
    return (x - inMin) * (outMax - outMin) / (inMax - inMin) + outMin;
}

#ifdef __cplusplus
}

#include <cmath>
#include <cstdlib>
#include <initializer_list>

#include "HardwareSerial.h"
#include "WCharacter.h"
#include "WString.h"

using std::abs;
using std::round;

// Not for keys, use getentropy() for those
static inline long random(long max)
{
    return max > 0 ? random() % max : 0;
}

static inline long random(long min, long max)
{
    return min >= max ? min : min + random(max - min);
}

static inline void randomSeed(unsigned long seed)
{
    if (seed)
        srandom(seed);
}

template <class T, class L> auto min(const T &a, const L &b) -> decltype((b < a) ? b : a)
{
    return (b < a) ? b : a;
}

template <class T, class L> auto max(const T &a, const L &b) -> decltype((b < a) ? b : a)
{
    return (a < b) ? b : a;
}
#endif
