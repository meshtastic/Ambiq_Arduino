// SPDX-License-Identifier: LGPL-2.1-or-later
//
// Arduino random(): the same sequence after every start, until randomSeed(). Not for keys, see getentropy().
//
// Not based on rand() of libc, which keeps one state per task. random() and srandom() of libc are replaced, so that all
// callers share one sequence.
#include "Arduino.h"
#include "am_mcu_apollo.h"

static uint64_t s_state = 1;

long random(void)
{
    uint32_t primask = __get_PRIMASK();
    __disable_irq();
    s_state = s_state * 6364136223846793005ULL + 1;
    long value = s_state >> 33;
    __set_PRIMASK(primask);
    return value;
}

void srandom(unsigned seed)
{
    uint32_t primask = __get_PRIMASK();
    __disable_irq();
    s_state = seed;
    __set_PRIMASK(primask);
}
