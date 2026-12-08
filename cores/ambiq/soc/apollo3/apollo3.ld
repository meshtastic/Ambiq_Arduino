/* Apollo3 Blue behind a 32 KB bootloader at 0xC000.
 * 0xE0000 to 0xF8000 is kept for the filesystem. Do not use 0xFE000: RAK's factory bootloader erases that page
 * before every application start. */
MEMORY
{
    FLASH (rx) : ORIGIN = 0x00014000, LENGTH = 0xCC000
    /* RAK's bootloader rejects an initial stack pointer at the very end of RAM (0x10060000). */
    RAM (rwx) : ORIGIN = 0x10000000, LENGTH = 384K - 8
}

INCLUDE "sections.ld"
