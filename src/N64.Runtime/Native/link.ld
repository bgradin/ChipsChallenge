/* N64 runtime payload, linked at the standard program address. The program (boot record, data and code; see
   app.h) is placed by the ROM builder after __n64_payload_end. */
OUTPUT_ARCH(mips)
ENTRY(_start)
SECTIONS
{
    . = 0x80000400;
    .text : { KEEP(*(.text.entry)) *(.text .text.*) }
    .rodata : { *(.rodata .rodata.* .srodata .srodata.*) }
    .data : { *(.data .data.* .sdata .sdata.*) }
    . = ALIGN(16);
    __bss_start = .;
    .bss (NOLOAD) : { *(.bss .bss.* .sbss .sbss.* COMMON) }
    . = ALIGN(16);
    __bss_end = .;
    /* Stacks are not zeroed. The main stack is generous, for programs whose callbacks nest deeply. */
    . += 128 * 1024;
    n64_stack_top = .;
    . += 1024;
    n64_exception_stack_top = .;
    /* Interrupt handlers (audio mixing, video field changes) run on their own stack. */
    . += 8 * 1024;
    n64_interrupt_stack_top = .;
    . = ALIGN(256);
    __n64_payload_end = .;
    /DISCARD/ : { *(.MIPS.abiflags) *(.reginfo) *(.comment) *(.pdr) *(.gnu.attributes) *(.mdebug.*) }
}
