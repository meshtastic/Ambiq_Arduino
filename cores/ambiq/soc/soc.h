// SPDX-License-Identifier: LGPL-2.1-or-later
#pragma once

// What each backend in soc/<family>/ provides, besides pinMode() and delayMicroseconds() from Arduino.h.

#ifdef __cplusplus
extern "C" {
#endif

// Clocks, caches and power. Runs before setup().
void soc_init(void);

#ifdef __cplusplus
}
#endif
