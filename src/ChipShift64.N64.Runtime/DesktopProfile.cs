using System.Buffers.Binary;
using N64.Rom;

namespace ChipShift64.N64.Runtime;

/// <summary>
/// How the runtime's desktop presents one program (Native/desktop/profile.c): which pad buttons
/// are which keys, which menu entries the full-screen menu leaves out, and which dialogs are never shown. Stored in
/// the ROM file system as <see cref="FileName"/>; without it the program gets no keys and its whole menu.
/// </summary>
/// <remarks>Layout, big-endian: "N64D", u32 version, u16 key per pad bit (16, bit 0 first: a virtual key, with
/// <see cref="Control"/> and <see cref="Shift"/> for a chord typed once per press), u32 flags
/// (bit 0: the analog stick acts as the d-pad), u32 count then count × u32 hidden entries (a command id, or
/// <see cref="PopupFlag"/> | position for a top-level popup), u32 count then count × (u16 length, UTF-16 caption).</remarks>
public sealed class DesktopProfile
{
    public const string FileName = "DESKTOP.N64";
    public const uint Magic = 0x4E363444; // "N64D"
    public const uint Version = 1;
    public const uint PopupFlag = 0x80000000;
    /// <summary>Modifiers held for a chord key (combined with the virtual key in <see cref="Keys"/>).</summary>
    public const ushort Control = 0x100, Shift = 0x200;
    /// <summary>The runtime's capacities (desktop.h).</summary>
    public const int MaximumHidden = 32, MaximumDialogs = 8, MaximumCaption = 47;

    /// <summary>The Windows virtual key each pad button sends, or a chord (<see cref="Control"/> and
    /// <see cref="Shift"/> added to the key).</summary>
    public Dictionary<N64Button, ushort> Keys { get; } = [];

    public bool StickAsDpad { get; set; }

    /// <summary>Menu commands the full-screen menu leaves out.</summary>
    public List<ushort> HiddenCommands { get; } = [];

    /// <summary>Top-level popups (by position in the menu bar) the full-screen menu leaves out.</summary>
    public List<int> HiddenPopups { get; } = [];

    /// <summary>Captions of dialogs never shown: the runtime creates them hidden and gives their own procedure the
    /// Cancel command, so the program decides what cancelling means.</summary>
    public List<string> SuppressedDialogs { get; } = [];

    public byte[] Encode()
    {
        int hidden = HiddenCommands.Count + HiddenPopups.Count;
        if (hidden > MaximumHidden || SuppressedDialogs.Count > MaximumDialogs)
        {
            throw new InvalidOperationException("The desktop profile has more entries than the runtime holds.");
        }

        if (SuppressedDialogs.Any(c => c.Length is 0 or > MaximumCaption) || HiddenPopups.Any(p => p is < 0 or > 0xFFFF))
        {
            throw new InvalidOperationException("The desktop profile has an invalid caption or popup position.");
        }

        if (Keys.Any(k => !Enum.IsDefined(k.Key) || (k.Value & 0xFF) == 0 || (k.Value & ~(0xFF | Control | Shift)) != 0))
        {
            throw new InvalidOperationException("The desktop profile maps a button to an invalid key.");
        }

        var output = new List<byte>();
        void Put32(uint value)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, value);
            output.AddRange(b.ToArray());
        }

        void Put16(ushort value)
        {
            output.Add((byte)(value >> 8));
            output.Add((byte)value);
        }

        Put32(Magic);
        Put32(Version);
        for (int bit = 0; bit < 16; bit++)
        {
            Put16(Keys.TryGetValue((N64Button)(1 << bit), out ushort key) ? key : (ushort)0);
        }

        Put32(StickAsDpad ? 1u : 0u);
        Put32((uint)hidden);
        foreach (ushort command in HiddenCommands)
        {
            Put32(command);
        }

        foreach (int position in HiddenPopups)
        {
            Put32(PopupFlag | (uint)position);
        }

        Put32((uint)SuppressedDialogs.Count);
        foreach (string caption in SuppressedDialogs)
        {
            Put16((ushort)caption.Length);
            foreach (char c in caption)
            {
                Put16(c);
            }
        }

        return output.ToArray();
    }
}
