// SPDX-License-Identifier: LGPL-2.1-or-later
#pragma once

#include <math.h>
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

#include "variant.h"

#define LOW 0
#define HIGH 1

#define INPUT 0
#define OUTPUT 1
#define INPUT_PULLUP 2

#ifdef __cplusplus
extern "C" {
#endif

void setup(void);
void loop(void);

// Pin numbers are the pad numbers of the SoC on every variant.
void pinMode(uint32_t pin, uint32_t mode);
void digitalWrite(uint32_t pin, uint32_t value);
int digitalRead(uint32_t pin);

void delay(uint32_t ms);
void delayMicroseconds(uint32_t us);

#ifdef __cplusplus
}
#endif
