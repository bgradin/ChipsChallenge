using System.Text;
using Translator.Binary;
using Xunit;

namespace Translator.Integration.Tests;

/// <summary>The Win16 menu and dialog template readers, on authored templates.</summary>
public sealed class NeTemplateTests
{
    [Fact]
    public void MenusReadAsNestedPopupsWithCommandIds()
    {
        var bytes = new List<byte> { 0, 0, 0, 0 };
        Popup(bytes, "&File", last: false);
        Item(bytes, 0x10, "&Open\tCtrl+O", last: false);
        Item(bytes, 0, "", last: false);
        Item(bytes, 0x11, "E&xit", last: true);
        Popup(bytes, "&Help", last: true);
        Item(bytes, 0x20, "&About Fish && Chips...", last: true);

        var menu = NeTemplates.Menu(bytes.ToArray());

        Assert.Equal(["File", "Help"], menu.Select(m => m.Label));
        Assert.All(menu, m => Assert.True(m.IsPopup));
        Assert.Equal([(0x10, "Open"), (0, ""), (0x11, "Exit")], menu[0].Items!.Select(i => ((int)i.Id, i.Label)));
        Assert.Equal("&Open\tCtrl+O", menu[0].Items![0].Text);
        Assert.Equal("About Fish & Chips...", menu[1].Items![0].Label);
    }

    [Fact]
    public void TruncatedMenusAreRejected()
    {
        var bytes = new List<byte> { 0, 0, 0, 0 };
        Popup(bytes, "&File", last: true);
        Item(bytes, 0x10, "&Open", last: false);
        Assert.Throws<InvalidDataException>(() => NeTemplates.Menu(bytes.ToArray()));
    }

    [Fact]
    public void AcceleratorsReadUpToTheLastFlaggedEntry()
    {
        byte[] table = [0x00, 0x0E, 0x00, 110, 0, 0x0D, 0x70, 0x00, 107, 0, 0x81, 0x72, 0x00, 116, 0, 0xFF];
        var entries = NeTemplates.Accelerators(table);
        Assert.Equal([(false, 0x0E, 110), (true, 0x70, 107), (true, 0x72, 116)], entries.Select(e => (e.VirtualKey, (int)e.Key, (int)e.Command)));
        Assert.True(entries[1].Shift && entries[1].Control && !entries[1].Alt);
        Assert.Throws<InvalidDataException>(() => NeTemplates.Accelerators(table.AsSpan(0, 10)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DialogCaptionsFollowTheMenuAndClassNames(bool ordinalMenu)
    {
        var bytes = new List<byte> { 0, 0, 0xC0, 0x80, 2, 0, 0, 0, 0, 100, 0, 50, 0 };
        bytes.AddRange(ordinalMenu ? [0xFF, 7, 0] : Text("DLGMENU"));
        bytes.AddRange(Text("DLGCLASS"));
        bytes.AddRange(Text("Password Entry"));
        Assert.Equal("Password Entry", NeTemplates.DialogCaption(bytes.ToArray()));
        Assert.Throws<InvalidDataException>(() => NeTemplates.DialogCaption(bytes.ToArray().AsSpan(0, bytes.Count - 1)));
    }

    private static void Popup(List<byte> bytes, string text, bool last)
    {
        bytes.AddRange([(byte)(0x10 | (last ? 0x80 : 0)), 0]);
        bytes.AddRange(Text(text));
    }

    private static void Item(List<byte> bytes, ushort id, string text, bool last)
    {
        bytes.AddRange([(byte)(last ? 0x80 : 0), 0, (byte)id, (byte)(id >> 8)]);
        bytes.AddRange(Text(text));
    }

    private static byte[] Text(string text) => [.. Encoding.ASCII.GetBytes(text), 0];
}
