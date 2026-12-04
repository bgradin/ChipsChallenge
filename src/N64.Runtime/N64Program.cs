using System.Buffers.Binary;
using N64.Rom;

namespace N64.Runtime;

/// <summary>Places a program after its runtime payload and produces the bootable ELF. The runtime finds the
/// program through the boot record at <see cref="N64RuntimeImage.End"/> (see Native/app.h):
/// <code>
/// u32 magic "N64B", version 1, data, dataLength, code, codeLength, end
/// u16 screenWidth, screenHeight
/// </code>
/// The program's data and code follow, 16-byte aligned; the heap runs from end to the framebuffer at the top of
/// memory.</summary>
public static class N64Program
{
    public const uint BootMagic = 0x4E363442;
    public const int BootRecordSize = 32;

    /// <summary>The 4 MiB console: the program, the heap and the framebuffer must fit below this.</summary>
    public const uint BaseMemory = 4 * 1024 * 1024;

    /// <summary>Builds the ELF: the runtime payload, then boot record, the program's data and code.
    /// <paramref name="link"/> receives a copy of <paramref name="code"/> and its load address, to resolve
    /// the code's references into the runtime.</summary>
    public static byte[] BuildElf(N64RuntimeImage runtime, byte[] data, byte[] code, int screenWidth, int screenHeight, uint minimumHeap = 1024 * 1024, Action<byte[], uint>? link = null)
    {
        uint start = runtime.End;
        uint dataAddress = Align(start + BootRecordSize, 16);
        uint codeAddress = Align(dataAddress + (uint)data.Length, 16);
        uint end = Align(codeAddress + (uint)code.Length, 16);
        uint framebuffer = (uint)(screenWidth * screenHeight * 2 + 63) & ~63u;
        uint top = 0x80000000 + BaseMemory - framebuffer;
        if (end + minimumHeap > top)
        {
            throw new InvalidDataException($"The program needs {end + minimumHeap - top} more bytes than a 4 MiB console provides.");
        }

        var program = new byte[end - start];
        var record = program.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(record, BootMagic);
        BinaryPrimitives.WriteUInt32BigEndian(record[4..], 1);
        BinaryPrimitives.WriteUInt32BigEndian(record[8..], dataAddress);
        BinaryPrimitives.WriteUInt32BigEndian(record[12..], (uint)data.Length);
        BinaryPrimitives.WriteUInt32BigEndian(record[16..], codeAddress);
        BinaryPrimitives.WriteUInt32BigEndian(record[20..], (uint)code.Length);
        BinaryPrimitives.WriteUInt32BigEndian(record[24..], end);
        BinaryPrimitives.WriteUInt16BigEndian(record[28..], checked((ushort)screenWidth));
        BinaryPrimitives.WriteUInt16BigEndian(record[30..], checked((ushort)screenHeight));
        data.CopyTo(program, dataAddress - start);
        code = (byte[])code.Clone();
        link?.Invoke(code, codeAddress);
        code.CopyTo(program, codeAddress - start);
        return Elf32Writer.Write(runtime.LoadAddress,
        [
            new(runtime.LoadAddress, runtime.Bytes, runtime.End - runtime.LoadAddress, Executable: true, Writable: true),
            new(start, program, (uint)program.Length, Executable: true, Writable: true)
        ]);
    }

    private static uint Align(uint value, uint alignment) => (value + alignment - 1) & ~(alignment - 1);
}
