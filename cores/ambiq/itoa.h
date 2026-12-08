// SPDX-License-Identifier: LGPL-2.1-or-later
#pragma once

// newlib has itoa() and utoa(). long is as wide as int here.
#include <stdlib.h>

static inline char *ltoa(long value, char *str, int base)
{
    return itoa(value, str, base);
}

static inline char *ultoa(unsigned long value, char *str, int base)
{
    return utoa(value, str, base);
}
