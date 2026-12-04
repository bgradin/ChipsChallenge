using System.Buffers.Binary;
using ChipShift64.N64.Runtime;
using N64.Rom;
using Xunit;

namespace ChipShift64.N64.Runtime.Tests;

/// <summary>The presentation profile file the runtime's desktop reads (desktop/profile.c).</summary>
public sealed class DesktopProfileTests
{
    [Fact]
    public void EncodesKeysHiddenEntriesAndCaptionsBigEndian()
    {
        var profile = new DesktopProfile { StickAsDpad = true };
        profile.Keys[N64Button.Up] = 0x26;
        profile.Keys[N64Button.A] = 0x0D;
        profile.HiddenCommands.Add(116);
        profile.HiddenPopups.Add(3);
        profile.SuppressedDialogs.Add("Go To");
        byte[] data = profile.Encode();
        var span = data.AsSpan();

        Assert.Equal(DesktopProfile.Magic, BinaryPrimitives.ReadUInt32BigEndian(span));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32BigEndian(span[4..]));
        Assert.Equal(0x26, BinaryPrimitives.ReadUInt16BigEndian(span[(8 + 11 * 2)..])); // Up is bit 11
        Assert.Equal(0x0D, BinaryPrimitives.ReadUInt16BigEndian(span[(8 + 15 * 2)..])); // A is bit 15
        Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(span[8..]));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32BigEndian(span[40..]));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32BigEndian(span[44..]));
        Assert.Equal(116u, BinaryPrimitives.ReadUInt32BigEndian(span[48..]));
        Assert.Equal(0x80000003u, BinaryPrimitives.ReadUInt32BigEndian(span[52..]));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32BigEndian(span[56..]));
        Assert.Equal(5, BinaryPrimitives.ReadUInt16BigEndian(span[60..]));
        Assert.Equal("Go To", System.Text.Encoding.BigEndianUnicode.GetString(span[62..]));
        Assert.Equal(72, data.Length);
    }

    [Fact]
    public void ChordKeysCarryTheirModifiers()
    {
        var profile = new DesktopProfile();
        profile.Keys[N64Button.R] = DesktopProfile.Control | 'N';
        profile.Keys[N64Button.L] = DesktopProfile.Control | DesktopProfile.Shift | 'P';
        var span = profile.Encode().AsSpan();
        Assert.Equal(0x14E, BinaryPrimitives.ReadUInt16BigEndian(span[(8 + 4 * 2)..])); // R is bit 4
        Assert.Equal(0x350, BinaryPrimitives.ReadUInt16BigEndian(span[(8 + 5 * 2)..])); // L is bit 5

        profile.Keys[N64Button.Z] = 0x400 | 'X';
        Assert.Throws<InvalidOperationException>(() => profile.Encode());
        profile.Keys[N64Button.Z] = DesktopProfile.Control;
        Assert.Throws<InvalidOperationException>(() => profile.Encode());
    }

    [Fact]
    public void ProfilesBeyondTheRuntimeCapacityAreRefused()
    {
        var hidden = new DesktopProfile();
        hidden.HiddenCommands.AddRange(Enumerable.Range(1, DesktopProfile.MaximumHidden + 1).Select(i => (ushort)i));
        Assert.Throws<InvalidOperationException>(() => hidden.Encode());

        var caption = new DesktopProfile();
        caption.SuppressedDialogs.Add(new string('x', DesktopProfile.MaximumCaption + 1));
        Assert.Throws<InvalidOperationException>(() => caption.Encode());
    }
}
