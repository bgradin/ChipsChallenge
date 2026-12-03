namespace Win16_Desktop;

internal sealed class DesktopMenuEntry
{
    public uint Flags;
    public nint Id;
    public string Text = "";
    public DesktopMenu? Popup;
}

internal sealed class DesktopMenu
{
    public nint Handle;
    public bool Popup;
    public readonly List<DesktopMenuEntry> Items = [];
}

public sealed partial class Win32Desktop
{
    private const uint MF_GRAYED = 1, MF_DISABLED = 2, MF_CHECKED = 8, MF_POPUP = 0x10, MF_BYPOSITION = 0x400, MF_SEPARATOR = 0x800;
    private bool _menusDirty;

    internal nint CreateMenu(bool popup)
    {
        var menu = new DesktopMenu
        {
            Popup = popup
        };
        menu.Handle = NewHandle(menu);
        return menu.Handle;
    }

    internal bool AppendMenu(nint handle, uint flags, nint item, string? text)
    {
        var menu = Get<DesktopMenu>(handle);
        if (menu is null)
        {
            return false;
        }

        var entry = new DesktopMenuEntry
        {
            Flags = flags,
            Text = text ?? ""
        };
        if ((flags & MF_POPUP) != 0)
        {
            entry.Popup = Get<DesktopMenu>(item);
        }
        else
        {
            entry.Id = item;
        }

        menu.Items.Add(entry);
        _menusDirty = true;
        return true;
    }

    internal bool DestroyMenu(nint handle)
    {
        var menu = Get<DesktopMenu>(handle);
        if (menu is null)
        {
            return false;
        }

        foreach (var item in menu.Items)
        {
            if (item.Popup is not null)
            {
                DestroyMenu(item.Popup.Handle);
            }
        }

        _objects.Remove(handle);
        return true;
    }

    private DesktopMenuEntry? FindItem(DesktopMenu menu, uint item, uint flags)
    {
        if ((flags & MF_BYPOSITION) != 0)
        {
            return item < menu.Items.Count
                ? menu.Items[(int)item]
                : null;
        }

        foreach (var entry in menu.Items)
        {
            if (entry.Popup is null && (uint)entry.Id == item && (entry.Flags & MF_SEPARATOR) == 0)
            {
                return entry;
            }

            if (entry.Popup is not null && FindItem(entry.Popup, item, flags) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    internal int CheckMenuItem(nint handle, uint item, uint flags)
    {
        var menu = Get<DesktopMenu>(handle);
        var entry = menu is null
            ? null
            : FindItem(menu, item, flags);
        if (entry is null)
        {
            return -1;
        }

        int previous = (int)(entry.Flags & MF_CHECKED);
        entry.Flags = entry.Flags & ~MF_CHECKED | flags & MF_CHECKED;
        _menusDirty |= previous != (int)(flags & MF_CHECKED);
        return previous;
    }

    internal int EnableMenuItem(nint handle, uint item, uint flags)
    {
        var menu = Get<DesktopMenu>(handle);
        var entry = menu is null
            ? null
            : FindItem(menu, item, flags);
        if (entry is null)
        {
            return -1;
        }

        int previous = (int)(entry.Flags & (MF_GRAYED | MF_DISABLED));
        entry.Flags = entry.Flags & ~(MF_GRAYED | MF_DISABLED) | flags & (MF_GRAYED | MF_DISABLED);
        _menusDirty |= previous != (int)(flags & (MF_GRAYED | MF_DISABLED));
        return previous;
    }

    internal int MenuState(nint handle, uint item, uint flags)
    {
        var menu = Get<DesktopMenu>(handle);
        var entry = menu is null
            ? null
            : FindItem(menu, item, flags);
        if (entry is null)
        {
            return -1;
        }

        return entry.Popup is not null
            ? (int)(entry.Flags & 0xFF | (uint)entry.Popup.Items.Count << 8)
            : (int)entry.Flags;
    }

    internal nint SubMenu(nint handle, int position)
    {
        var menu = Get<DesktopMenu>(handle);
        return menu is not null && position >= 0 && position < menu.Items.Count
            ? menu.Items[position].Popup?.Handle ?? 0
            : 0;
    }

    internal bool SetMenu(DesktopWindow window, nint menu)
    {
        if (window.IsChild)
        {
            return false;
        }

        window.Menu = Get<DesktopMenu>(menu);
        PublishMenu(window);
        return true;
    }

    internal void MenuChanged() => _menusDirty = true;

    private void PublishDirtyMenus()
    {
        if (!_menusDirty)
        {
            return;
        }

        _menusDirty = false;
        foreach (var top in _topLevel)
        {
            if (top.Menu is not null)
            {
                PublishMenu(top);
            }
        }
    }

    private void PublishMenu(DesktopWindow window) => _presenter.MenuChanged(window.Handle, window.Menu is null
        ? null
        : Snapshot(window.Menu, 0));

    private static IReadOnlyList<DesktopMenuItem> Snapshot(DesktopMenu menu, int depth) => menu.Items.Select(i => new DesktopMenuItem(i.Text, i.Popup is null
        ? (int)(uint)i.Id
        : 0, (i.Flags & MF_CHECKED) != 0, (i.Flags & (MF_GRAYED | MF_DISABLED)) == 0, (i.Flags & MF_SEPARATOR) != 0 || i.Popup is null && i.Text.Length == 0 && i.Id == 0, i.Popup is null || depth > 8
        ? null
        : Snapshot(i.Popup, depth + 1))).ToArray();

    // ---------------------------------------------------------------- accelerators

    internal sealed class AcceleratorTable
    {
        public readonly List<(byte Flags, ushort Key, ushort Command)> Entries = [];
    }

    internal nint CreateAcceleratorTable(nint entries, int count)
    {
        var table = new AcceleratorTable();
        for (int i = 0; i < count; i++)
        {
            nint at = entries + i * 6;
            table.Entries.Add((System.Runtime.InteropServices.Marshal.ReadByte(at), Native.U16(at, 2), Native.U16(at, 4)));
        }

        return NewHandle(table);
    }

    internal bool TranslateAccelerator(DesktopWindow window, nint tableHandle, in Msg message)
    {
        var table = Get<AcceleratorTable>(tableHandle);
        if (table is null || message.Message is not (W.WM_KEYDOWN or W.WM_SYSKEYDOWN or W.WM_CHAR or W.WM_SYSCHAR))
        {
            return false;
        }

        bool shift = (_keys[W.VK_SHIFT] & 0x80) != 0, control = (_keys[W.VK_CONTROL] & 0x80) != 0, alt = message.Message is W.WM_SYSKEYDOWN or W.WM_SYSCHAR;
        foreach (var (flags, key, command) in table.Entries)
        {
            bool virtualKey = (flags & 1) != 0;
            if (virtualKey)
            {
                if (message.Message is not (W.WM_KEYDOWN or W.WM_SYSKEYDOWN) || key != (ushort)message.WParam)
                {
                    continue;
                }

                if (((flags & 4) != 0) != shift || ((flags & 8) != 0) != control || ((flags & 0x10) != 0) != alt)
                {
                    continue;
                }
            }
            else
            {
                if (message.Message is not (W.WM_CHAR or W.WM_SYSCHAR) || key != (ushort)message.WParam || ((flags & 0x10) != 0) != alt)
                {
                    continue;
                }
            }

            if (!window.Enabled || window.Minimized)
            {
                return true;
            }

            var entry = window.Menu is null
                ? null
                : FindItem(window.Menu, command, 0);
            if (entry is not null && (entry.Flags & (MF_GRAYED | MF_DISABLED)) != 0)
            {
                return true;
            }

            Send(window, W.WM_COMMAND, (nint)(uint)(command | 1 << 16), 0);
            return true;
        }

        return false;
    }
}
