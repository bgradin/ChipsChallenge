namespace N64.Rom;

/// <summary>A controller button, as the runtime reads the pad (bit 15 = A ... bit 0 = C-right).</summary>
public enum N64Button : ushort
{
    A = 0x8000, B = 0x4000, Z = 0x2000, Start = 0x1000,
    Up = 0x0800, Down = 0x0400, Left = 0x0200, Right = 0x0100,
    L = 0x0020, R = 0x0010, CUp = 0x0008, CDown = 0x0004, CLeft = 0x0002, CRight = 0x0001
}
