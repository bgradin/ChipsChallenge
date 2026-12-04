/* Entry point (libdragon IPL3 jumps here after loading the ELF), exception vectors. */
    .set noreorder
    .set noat
    .section .text.entry, "ax"
    .global _start
_start:
    /* Interrupts off, kernel mode, 32-bit addressing; keep the coprocessor-0 usable bit. */
    mfc0    $t0, $12
    li      $t1, 0x10000000
    and     $t0, $t0, $t1
    mtc0    $t0, $12
    nop
    la      $sp, n64_stack_top
    /* Zero .bss (IPL3 clears RDRAM, but do not depend on it). */
    la      $t0, __bss_start
    la      $t1, __bss_end
1:  beq     $t0, $t1, 2f
    nop
    sw      $zero, 0($t0)
    b       1b
    addiu   $t0, $t0, 4
2:  jal     n64_install_vectors
    nop
    jal     n64_main
    nop
3:  b       3b
    nop

/* Copied to 0x80000000, 0x80000080 and 0x80000180 by n64_install_vectors. */
    .global n64_vector_stub, n64_vector_stub_end
n64_vector_stub:
    la      $k0, n64_exception_entry
    jr      $k0
    nop
n64_vector_stub_end:

/* Interrupts are handled by n64_interrupt on a private stack with every register preserved (64-bit, since
 * translated code and the runtime are MIPS III). Every other exception is fatal: save the useful
 * registers on a private stack and report them. k0/k1 are reserved for this handler. */
n64_exception_entry:
    mfc0    $k0, $13            /* Cause */
    andi    $k0, $k0, 0x7C      /* ExcCode */
    bnez    $k0, n64_fatal_exception
    nop
    la      $k0, n64_interrupt_stack_top
    addiu   $k0, $k0, -272
    sd      $sp, 16($k0)
    move    $sp, $k0
    sd      $1, 24($sp)
    sd      $2, 32($sp)
    sd      $3, 40($sp)
    sd      $4, 48($sp)
    sd      $5, 56($sp)
    sd      $6, 64($sp)
    sd      $7, 72($sp)
    sd      $8, 80($sp)
    sd      $9, 88($sp)
    sd      $10, 96($sp)
    sd      $11, 104($sp)
    sd      $12, 112($sp)
    sd      $13, 120($sp)
    sd      $14, 128($sp)
    sd      $15, 136($sp)
    sd      $16, 144($sp)
    sd      $17, 152($sp)
    sd      $18, 160($sp)
    sd      $19, 168($sp)
    sd      $20, 176($sp)
    sd      $21, 184($sp)
    sd      $22, 192($sp)
    sd      $23, 200($sp)
    sd      $24, 208($sp)
    sd      $25, 216($sp)
    sd      $28, 224($sp)
    sd      $30, 232($sp)
    sd      $31, 240($sp)
    mfhi    $k1
    sd      $k1, 248($sp)
    mflo    $k1
    sd      $k1, 256($sp)
    mfc0    $k1, $14            /* EPC */
    sw      $k1, 264($sp)
    jal     n64_interrupt
    nop
    lw      $k1, 264($sp)
    mtc0    $k1, $14
    ld      $k1, 248($sp)
    mthi    $k1
    ld      $k1, 256($sp)
    mtlo    $k1
    ld      $1, 24($sp)
    ld      $2, 32($sp)
    ld      $3, 40($sp)
    ld      $4, 48($sp)
    ld      $5, 56($sp)
    ld      $6, 64($sp)
    ld      $7, 72($sp)
    ld      $8, 80($sp)
    ld      $9, 88($sp)
    ld      $10, 96($sp)
    ld      $11, 104($sp)
    ld      $12, 112($sp)
    ld      $13, 120($sp)
    ld      $14, 128($sp)
    ld      $15, 136($sp)
    ld      $16, 144($sp)
    ld      $17, 152($sp)
    ld      $18, 160($sp)
    ld      $19, 168($sp)
    ld      $20, 176($sp)
    ld      $21, 184($sp)
    ld      $22, 192($sp)
    ld      $23, 200($sp)
    ld      $24, 208($sp)
    ld      $25, 216($sp)
    ld      $28, 224($sp)
    ld      $30, 232($sp)
    ld      $31, 240($sp)
    ld      $sp, 16($sp)
    nop
    eret
    nop

n64_fatal_exception:
    la      $k0, n64_exception_stack_top
    addiu   $k0, $k0, -32
    sw      $sp, 16($k0)
    sw      $ra, 20($k0)
    move    $sp, $k0
    mfc0    $a0, $13            /* Cause */
    mfc0    $a1, $14            /* EPC */
    mfc0    $a2, $8             /* BadVAddr */
    lw      $a3, 20($sp)        /* ra at the time of the exception */
    jal     n64_exception
    nop
4:  b       4b
    nop
