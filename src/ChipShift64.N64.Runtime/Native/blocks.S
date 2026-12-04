/* Entry and exit for translated Win16 blocks (N64.CodeGen Win16MipsProgramGenerator). Game-agnostic.
 *
 * The runtime calls a translated entry as a C function, u16 entry(Runtime *a0, State *a1). Each entry
 * is an 8-byte stub in the translated code:
 *     j     n64_block_enter_<k>
 *     ori   a2, zero, <word index of the entry within region k>
 * Region k covers code words [k * 65536, (k + 1) * 65536) from n64_code_base. The shared enter saves
 * the C callee-saved registers, loads s0 = Runtime and s1 = State, and jumps into the block body.
 * Bodies keep s0 and s1, use s2-s7 as values that survive helper calls, call helpers with the 16-byte
 * argument area this frame provides, and leave with v0 = result through n64_block_exit. */
    .set noreorder
    .set noat
    .text

#define FRAME 56

    .macro ENTER region
    .global n64_block_enter_\region
n64_block_enter_\region:
    b       n64_block_enter_common
    lui     $t1, (\region << 2)
    .endm

    ENTER 0
    ENTER 1
    ENTER 2
    ENTER 3
    ENTER 4
    ENTER 5
    ENTER 6
    ENTER 7
    ENTER 8
    ENTER 9
    ENTER 10
    ENTER 11
    ENTER 12
    ENTER 13
    ENTER 14
    ENTER 15

n64_block_enter_common:
    addiu   $sp, $sp, -FRAME
    sw      $ra, 48($sp)
    sw      $s0, 16($sp)
    sw      $s1, 20($sp)
    sw      $s2, 24($sp)
    sw      $s3, 28($sp)
    sw      $s4, 32($sp)
    sw      $s5, 36($sp)
    sw      $s6, 40($sp)
    sw      $s7, 44($sp)
    move    $s0, $a0
    move    $s1, $a1
    lui     $t0, %hi(n64_code_base)
    lw      $t0, %lo(n64_code_base)($t0)
    sll     $a2, $a2, 2
    addu    $t0, $t0, $t1
    addu    $t0, $t0, $a2
    jr      $t0
    nop

    .global n64_block_exit
n64_block_exit:
    lw      $ra, 48($sp)
    lw      $s0, 16($sp)
    lw      $s1, 20($sp)
    lw      $s2, 24($sp)
    lw      $s3, 28($sp)
    lw      $s4, 32($sp)
    lw      $s5, 36($sp)
    lw      $s6, 40($sp)
    lw      $s7, 44($sp)
    jr      $ra
    addiu   $sp, $sp, FRAME

    .data
    .align 2
    .global n64_code_base
n64_code_base:
    .word 0
