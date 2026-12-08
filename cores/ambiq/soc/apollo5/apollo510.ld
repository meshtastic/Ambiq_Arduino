/* Apollo510. RAM is the DTCM. */
MEMORY
{
    FLASH (rx) : ORIGIN = 0x00410000, LENGTH = 0x3F0000
    RAM (rwx) : ORIGIN = 0x20000000, LENGTH = 512K
}

INCLUDE "sections.ld"
