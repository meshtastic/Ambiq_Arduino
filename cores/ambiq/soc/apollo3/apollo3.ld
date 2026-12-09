/* Apollo3 Blue behind a 32 KB bootloader at 0xC000.
 * A change of the FS area formats the file system of every device. It covers pages where RAK's firmware keeps its
 * settings (0xF4000) and factory data (0xF6000). Do not use 0xFE000: RAK's factory bootloader erases that page before
 * every application start. */
MEMORY
{
    FLASH (rx) : ORIGIN = 0x00014000, LENGTH = 0xCC000
    FS (r) : ORIGIN = 0x000E0000, LENGTH = 0x18000
    /* RAK's bootloader rejects an initial stack pointer at the very end of RAM (0x10060000). */
    RAM (rwx) : ORIGIN = 0x10000000, LENGTH = 384K - 8
}

__fs_start__ = ORIGIN(FS);
__fs_end__ = ORIGIN(FS) + LENGTH(FS);
ASSERT(__fs_start__ >= ORIGIN(FLASH) + LENGTH(FLASH) && __fs_end__ <= 0xF8000, "FS overlaps the firmware or RAK's pages")

INCLUDE "sections.ld"
