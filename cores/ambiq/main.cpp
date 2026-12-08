// SPDX-License-Identifier: LGPL-2.1-or-later
#include "Arduino.h"
#include "soc/soc.h"

int main()
{
    soc_init();
    setup();
    for (;;)
        loop();
}
