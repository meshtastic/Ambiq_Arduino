/* Included by the part scripts after they define FLASH and RAM. */
ENTRY(Reset_Handler)

__StackSize = DEFINED(__StackSize) ? __StackSize : 8K;
__StackTop = ORIGIN(RAM) + LENGTH(RAM);
__StackLimit = __StackTop - __StackSize;

SECTIONS
{
    .text :
    {
        KEEP(*(.vectors))
        . = ALIGN(0x100); /* Ambiq's startup code pads the Apollo3 table the same way */
        *(.text*)
        KEEP(*(.init))
        KEEP(*(.fini))
        *(.rodata*)

        . = ALIGN(4);
        PROVIDE_HIDDEN(__preinit_array_start = .);
        KEEP(*(.preinit_array))
        PROVIDE_HIDDEN(__preinit_array_end = .);
        PROVIDE_HIDDEN(__init_array_start = .);
        KEEP(*(SORT_BY_INIT_PRIORITY(.init_array.*)))
        KEEP(*(.init_array))
        PROVIDE_HIDDEN(__init_array_end = .);
        PROVIDE_HIDDEN(__fini_array_start = .);
        KEEP(*(SORT_BY_INIT_PRIORITY(.fini_array.*)))
        KEEP(*(.fini_array))
        PROVIDE_HIDDEN(__fini_array_end = .);
    } > FLASH

    .ARM.extab : { *(.ARM.extab*) } > FLASH
    .ARM.exidx :
    {
        __exidx_start = .;
        *(.ARM.exidx*)
        __exidx_end = .;
    } > FLASH

    .data : ALIGN(8)
    {
        __data_start__ = .;
        *(.data*)
        . = ALIGN(8);
        __data_end__ = .;
    } > RAM AT> FLASH
    __data_load__ = LOADADDR(.data);

    .bss (NOLOAD) : ALIGN(8)
    {
        __bss_start__ = .;
        *(.bss*)
        *(COMMON)
        . = ALIGN(8);
        __bss_end__ = .;
    } > RAM

    .noinit (NOLOAD) : { *(.noinit*) } > RAM

    . = ALIGN(8);
    PROVIDE(end = .);
    PROVIDE(__end__ = .);
    ASSERT(end <= __StackLimit, "RAM overflow: no room for the main stack")
}
