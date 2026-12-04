using System.Buffers.Binary;
using System.Text;

namespace Translator.Binary;

/// <summary>An item of a Win16 menu resource: a command, a separator (no id, no text) or a popup with its own items.</summary>
public sealed record NeMenuItem(string Text, ushort Id, ushort Flags, IReadOnlyList<NeMenuItem>? Items)
{
    public bool IsPopup => Items is not null;

    /// <summary>The text as a reader sees it: no mnemonic markers and no accelerator column
    /// ("&amp;Go To...\tCtrl+G" reads "Go To...").</summary>
    public string Label
    {
        get
        {
            string text = Text.Split('\t')[0];
            var label = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '&' && i + 1 < text.Length)
                {
                    i++;
                }

                label.Append(text[i]);
            }

            return label.ToString();
        }
    }
}

/// <summary>An entry of a Win16 accelerator table: a virtual key (with Shift, Ctrl and Alt as flagged) or a
/// character, and the command it sends.</summary>
public sealed record NeAccelerator(byte Flags, ushort Key, ushort Command)
{
    public bool VirtualKey => (Flags & 0x01) != 0;
    public bool Shift => (Flags & 0x04) != 0;
    public bool Control => (Flags & 0x08) != 0;
    public bool Alt => (Flags & 0x10) != 0;
}

/// <summary>Readers for the Win16 menu (RT_MENU), dialog (RT_DIALOG) and accelerator (RT_ACCELERATOR) resource
/// templates.</summary>
public static class NeTemplates
{
    private const ushort Popup = 0x10, End = 0x80;
    private const int MaximumDepth = 8;

    /// <summary>Win16 resource text is in the Windows ANSI code page.</summary>
    private static readonly Encoding Ansi = CreateAnsi();

    private static Encoding CreateAnsi()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(1252);
    }

    /// <summary>The top-level items of a menu template, popups with their items.</summary>
    public static IReadOnlyList<NeMenuItem> Menu(ReadOnlySpan<byte> data)
    {
        Need(data, 0, 4);
        int at = 4 + BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
        return MenuItems(data, ref at, 0);
    }

    /// <summary>The entries of an accelerator table (5 bytes each, the last flagged 0x80).</summary>
    public static IReadOnlyList<NeAccelerator> Accelerators(ReadOnlySpan<byte> data)
    {
        var entries = new List<NeAccelerator>();
        for (int at = 0; ; at += 5)
        {
            Need(data, at, 5);
            byte flags = data[at];
            entries.Add(new((byte)(flags & 0x7F), BinaryPrimitives.ReadUInt16LittleEndian(data[(at + 1)..]),
                BinaryPrimitives.ReadUInt16LittleEndian(data[(at + 3)..])));
            if ((flags & 0x80) != 0)
            {
                return entries;
            }
        }
    }

    /// <summary>The caption (title bar text) of a dialog template.</summary>
    public static string DialogCaption(ReadOnlySpan<byte> data)
    {
        // Style (4), item count (1), x, y, cx, cy (8), then the menu, class and caption names.
        int at = 13;
        Need(data, at, 1);
        if (data[at] == 0xFF)
        {
            at += 3;
        }
        else
        {
            String(data, ref at);
        }

        String(data, ref at);
        return String(data, ref at);
    }

    private static List<NeMenuItem> MenuItems(ReadOnlySpan<byte> data, ref int at, int depth)
    {
        if (depth >= MaximumDepth)
        {
            throw new InvalidDataException("Menu nesting exceeds its bound.");
        }

        var items = new List<NeMenuItem>();
        ushort flags;
        do
        {
            Need(data, at, 2);
            flags = BinaryPrimitives.ReadUInt16LittleEndian(data[at..]);
            at += 2;
            if ((flags & Popup) != 0)
            {
                string text = String(data, ref at);
                items.Add(new(text, 0, flags, MenuItems(data, ref at, depth + 1)));
            }
            else
            {
                Need(data, at, 2);
                ushort id = BinaryPrimitives.ReadUInt16LittleEndian(data[at..]);
                at += 2;
                items.Add(new(String(data, ref at), id, flags, null));
            }
        }
        while ((flags & End) == 0);
        return items;
    }

    private static string String(ReadOnlySpan<byte> data, ref int at)
    {
        int end = at;
        while (true)
        {
            Need(data, end, 1);
            if (data[end] == 0)
            {
                break;
            }

            end++;
        }

        string value = Ansi.GetString(data[at..end]);
        at = end + 1;
        return value;
    }

    private static void Need(ReadOnlySpan<byte> data, int at, int length)
    {
        if (at < 0 || at + length > data.Length)
        {
            throw new InvalidDataException("Resource template is truncated.");
        }
    }
}
