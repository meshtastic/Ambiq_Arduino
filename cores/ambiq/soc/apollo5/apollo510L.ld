/* Apollo510 Lite series. RAM is the DTCM.
 * The factory radio firmware starts at 0x594000. Never extend FLASH past it. */
MEMORY
{
    FLASH (rx) : ORIGIN = 0x00410000, LENGTH = 0x184000
    RAM (rwx) : ORIGIN = 0x20000000, LENGTH = 256K
}

INCLUDE "sections.ld"
