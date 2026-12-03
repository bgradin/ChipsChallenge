using System.Runtime.InteropServices;
using Win16_Runtime;

namespace Win16_Desktop;

/// <summary>The <see cref="IWin16GuiBackend"/> entry point: Win32 names and Win64 argument layouts, as
/// produced by the Win16 task adapters.</summary>
public sealed partial class Win32Desktop : IWin16GuiBackend
{
    private const nint ModuleHandle = 0x400000;
    private readonly Dictionary<nint, nint> _cursors = new();
    private readonly Dictionary<nint, nint> _icons = new();
    private nint _cursor;
    private int _keyboardDelay = 1;

    /// <summary>Throw for unsupported calls (diagnostics) instead of returning a failure value.</summary>
    public bool Strict { get; set; }

    public nint Call(string module, string function, ReadOnlySpan<nint> a)
    {
        switch (function)
        {
            // ------------------------------------------------------------ kernel
            case "GetModuleHandleW":
                return ModuleHandle;
            case "GetTickCount":
                return (nint)Now;
            case "MulDiv":
                {
                    int number = (int)a[0], numerator = (int)a[1], denominator = (int)a[2];
                    if (denominator == 0)
                    {
                        return -1;
                    }

                    long product = (long)number * numerator;
                    long half = Math.Abs((long)denominator) / 2;
                    long result = (product < 0) != (denominator < 0)
                        ? (product - (product < 0
                            ? half
                            : -half)) / denominator
                        : (product + (product < 0
                            ? -half
                            : half)) / denominator;
                    return result is > int.MaxValue or < int.MinValue
                        ? -1
                        : (nint)result;
                }

            // ------------------------------------------------------------ classes and windows
            case "RegisterClassW":
                {
                    nint p = a[0];
                    string name = (nuint)Native.Ptr(p, 64) <= 0xFFFF
                        ? "#" + Native.Ptr(p, 64)
                        : Native.Wide(Native.Ptr(p, 64)) ?? "";
                    if (_classes.TryGetValue(name, out var existing) && existing.Builtin is null)
                    {
                        return 0;
                    }

                    var cls = Register(name, Native.U32(p, 0), Native.Ptr(p, 8), null, Native.I32(p, 20), Native.Ptr(p, 48));
                    cls.Instance = Native.Ptr(p, 24);
                    cls.Icon = Native.Ptr(p, 32);
                    cls.Cursor = Native.Ptr(p, 40);
                    cls.MenuName = Native.Ptr(p, 56);
                    return cls.Atom;
                }

            case "UnregisterClassW":
                {
                    var cls = FindClass(a[0]);
                    return cls is not null && cls.Builtin is null && _classes.Remove(cls.Name)
                        ? 1
                        : 0;
                }

            case "CreateWindowExW":
                {
                    var cls = FindClass(a[1]);
                    if (cls is null)
                    {
                        return 0;
                    }

                    var parent = Window(a[8]);
                    var window = CreateWindow((uint)a[0], cls, Native.Wide(a[2]) ?? "", (uint)a[3], (int)a[4], (int)a[5], (int)a[6], (int)a[7], parent, a[9], a[11]);
                    return window?.Handle ?? 0;
                }

            case "DestroyWindow":
                return Window(a[0]) is { } destroy && DestroyWindow(destroy)
                    ? 1
                    : 0;
            case "DefWindowProcW":
                return Window(a[0]) is { } def
                    ? DefWindowProc(def, (uint)a[1], a[2], a[3])
                    : 0;
            case "GetClassNameW":
                {
                    var w = Window(a[0]);
                    return w is null
                        ? 0
                        : Native.CopyText(w.Class.Name, a[1], (int)a[2]);
                }

            case "GetParent":
                {
                    var w = Window(a[0]);
                    return w is null
                        ? 0
                        : w.IsChild
                            ? w.Parent!.Handle
                            : w.Owner?.Handle ?? 0;
                }

            case "SetParent":
                {
                    var w = Window(a[0]);
                    var parent = Window(a[1]);
                    if (w is null || !w.IsChild || parent is null)
                    {
                        return 0;
                    }

                    var old = w.Parent!;
                    old.Children.Remove(w);
                    w.Parent = parent;
                    parent.Children.Add(w);
                    Invalidate(old, null, true);
                    Invalidate(w, null, true);
                    return old.Handle;
                }

            case "GetWindowLongW" or "GetWindowLongPtrW":
                return Window(a[0]) is { } gw
                    ? GetWindowLong(gw, (int)a[1])
                    : 0;
            case "SetWindowLongW" or "SetWindowLongPtrW":
                return Window(a[0]) is { } sw
                    ? SetWindowLong(sw, (int)a[1], a[2])
                    : 0;
            case "IsWindow":
                return Window(a[0]) is not null
                    ? 1
                    : 0;
            case "IsWindowVisible":
                {
                    for (var w = Window(a[0]); w is not null; w = w.Parent)
                    {
                        if (!w.Visible)
                        {
                            return 0;
                        }

                        if (!w.IsChild)
                        {
                            return 1;
                        }
                    }

                    return 0;
                }

            case "IsWindowEnabled":
                return Window(a[0]) is { Enabled: true }
                    ? 1
                    : 0;
            case "IsIconic":
                return Window(a[0]) is { Minimized: true }
                    ? 1
                    : 0;
            case "IsChild":
                {
                    var parent = Window(a[0]);
                    var child = Window(a[1]);
                    return parent is not null && child is not null && child != parent && IsWithin(child, parent)
                        ? 1
                        : 0;
                }

            case "ShowWindow":
                return Window(a[0]) is { } show && ShowWindow(show, (int)a[1])
                    ? 1
                    : 0;
            case "EnableWindow":
                {
                    var w = Window(a[0]);
                    if (w is null)
                    {
                        return 0;
                    }

                    bool wasDisabled = !w.Enabled;
                    EnableWindow(w, a[1] != 0);
                    return wasDisabled
                        ? 1
                        : 0;
                }

            case "SetWindowTextW":
                return Window(a[0]) is { } textWindow
                    ? Send(textWindow, W.WM_SETTEXT, 0, a[1])
                    : 0;
            case "GetWindowTextW":
                return Window(a[0]) is { } get
                    ? Send(get, W.WM_GETTEXT, a[2], a[1])
                    : 0;
            case "GetWindowTextLengthW":
                return Window(a[0]) is { } length
                    ? Send(length, W.WM_GETTEXTLENGTH, 0, 0)
                    : 0;
            case "GetClientRect":
                {
                    var w = Window(a[0]);
                    if (w is null || a[1] == 0)
                    {
                        return 0;
                    }

                    Native.WriteRect(a[1], w.Client);
                    return 1;
                }

            case "GetWindowRect":
                {
                    var w = Window(a[0]);
                    if (w is null || a[1] == 0)
                    {
                        return 0;
                    }

                    var top = w.Top;
                    var (ox, oy) = ClientOrigin(w);
                    Native.WriteRect(a[1], w.Client.Offset(top.Rect.Left + ox, top.Rect.Top + oy));
                    return 1;
                }

            case "AdjustWindowRect" or "AdjustWindowRectEx":
                // Captions, frames and menus belong to the host window, outside the client surface.
                return 1;
            case "SetWindowPos":
                {
                    var w = Window(a[0]);
                    if (w is null)
                    {
                        return 0;
                    }

                    uint flags = (uint)a[6];
                    MoveWindow(w, (int)a[2], (int)a[3], (int)a[4], (int)a[5], (flags & 2) == 0, (flags & 1) == 0);
                    if ((flags & 0x40) != 0)
                    {
                        ShowWindow(w, 5);
                    }
                    else if ((flags & 0x80) != 0)
                    {
                        ShowWindow(w, 0);
                    }

                    return 1;
                }

            case "MoveWindow":
                {
                    var w = Window(a[0]);
                    if (w is null)
                    {
                        return 0;
                    }

                    MoveWindow(w, (int)a[1], (int)a[2], (int)a[3], (int)a[4], true, true);
                    return 1;
                }

            case "ClientToScreen" or "ScreenToClient":
                {
                    var w = Window(a[0]);
                    if (w is null || a[1] == 0)
                    {
                        return 0;
                    }

                    var (ox, oy) = ClientOrigin(w);
                    int sign = function == "ClientToScreen"
                        ? 1
                        : -1;
                    Native.W32(a[1], 0, Native.I32(a[1], 0) + sign * (w.Top.Rect.Left + ox));
                    Native.W32(a[1], 4, Native.I32(a[1], 4) + sign * (w.Top.Rect.Top + oy));
                    return 1;
                }

            case "GetFocus":
                return _focus?.Handle ?? 0;
            case "SetFocus":
                {
                    var target = Window(a[0]);
                    if (a[0] != 0 && target is null)
                    {
                        return 0;
                    }

                    return SetFocus(target)?.Handle ?? 0;
                }

            case "GetActiveWindow":
                return _active?.Handle ?? 0;
            case "SetActiveWindow":
                {
                    var old = _active;
                    if (Window(a[0]) is { } activate)
                    {
                        Activate(activate.Top);
                    }

                    return old?.Handle ?? 0;
                }

            case "SetCapture":
                {
                    var old = _capture;
                    _capture = Window(a[0]);
                    return old?.Handle ?? 0;
                }

            case "ReleaseCapture":
                _capture = null;
                return 1;
            case "GetCapture":
                return _capture?.Handle ?? 0;

            // ------------------------------------------------------------ messages
            case "PeekMessageW":
                {
                    Present();
                    if (!TryGetMessage(out var m, a[1], (uint)a[2], (uint)a[3], (a[4] & 1) != 0))
                    {
                        Idle();
                        return 0;
                    }

                    WriteMessage(a[0], m);
                    return 1;
                }

            case "GetMessageW":
                {
                    Msg m;
                    while (!TryGetMessage(out m, a[1], (uint)a[2], (uint)a[3], true))
                    {
                        Idle();
                    }

                    WriteMessage(a[0], m);
                    return m.Message == W.WM_QUIT
                        ? 0
                        : 1;
                }

            case "WaitMessage":
                Idle();
                return 1;
            case "TranslateMessage":
                return Translate(ReadMessage(a[0]))
                    ? 1
                    : 0;
            case "DispatchMessageW":
                return Dispatch(ReadMessage(a[0]));
            case "TranslateAcceleratorW":
                {
                    var w = Window(a[0]);
                    return w is not null && TranslateAccelerator(w, a[1], ReadMessage(a[2]))
                        ? 1
                        : 0;
                }

            case "PostMessageW":
                if (a[0] != 0 && Window(a[0]) is null)
                {
                    return 0;
                }

                Post(a[0], (uint)a[1], a[2], a[3]);
                _wake.Set();
                return 1;
            case "SendMessageW":
                return Send(a[0], (uint)a[1], a[2], a[3]);
            case "PostQuitMessage":
                PostQuit((int)a[0]);
                return 0;
            case "SetTimer":
                return (nint)SetTimer(a[0], (nuint)a[1], (uint)a[2], a[3]);
            case "KillTimer":
                return KillTimer(a[0], (nuint)a[1])
                    ? 1
                    : 0;
            case "GetKeyState" or "GetAsyncKeyState":
                return KeyState((int)a[0]);
            case "GetCursorPos":
                Native.W32(a[0], 0, _cursorX);
                Native.W32(a[0], 4, _cursorY);
                return 1;

            // ------------------------------------------------------------ painting
            case "BeginPaint":
                return Window(a[0]) is { } paint
                    ? BeginPaint(paint, a[1])
                    : 0;
            case "EndPaint":
                return a[1] != 0 && ReleaseDC(Native.Ptr(a[1], 0))
                    ? 1
                    : 0;
            case "GetDC":
                if (a[0] != 0 && Window(a[0]) is null)
                {
                    return 0;
                }

                return GetDC(Window(a[0]));
            case "ReleaseDC":
                return ReleaseDC(a[1])
                    ? 1
                    : 0;
            case "InvalidateRect":
                {
                    RectI? rect = a[1] == 0
                        ? null
                        : Native.ReadRect(a[1]);
                    if (a[0] == 0)
                    {
                        foreach (var top in _topLevel)
                        {
                            Invalidate(top, null, a[2] != 0);
                        }

                        return 1;
                    }

                    if (Window(a[0]) is not { } w)
                    {
                        return 0;
                    }

                    Invalidate(w, rect, a[2] != 0);
                    return 1;
                }

            case "ValidateRect":
                {
                    if (Window(a[0]) is not { } w)
                    {
                        return 0;
                    }

                    Validate(w, a[1] == 0
                        ? null
                        : Native.ReadRect(a[1]));
                    return 1;
                }

            case "GetUpdateRect":
                {
                    if (Window(a[0]) is not { } w)
                    {
                        return 0;
                    }

                    if (a[1] != 0)
                    {
                        Native.WriteRect(a[1], w.Update.Bounds);
                    }

                    return w.Update.IsEmpty
                        ? 0
                        : 1;
                }

            case "UpdateWindow":
                if (Window(a[0]) is { } update)
                {
                    UpdateWindow(update);
                    return 1;
                }

                return 0;
            case "ScrollWindow":
                if (Window(a[0]) is { } scroll)
                {
                    ScrollWindow(scroll, (int)a[1], (int)a[2], a[3] == 0
                        ? null
                        : Native.ReadRect(a[3]), a[4] == 0
                        ? null
                        : Native.ReadRect(a[4]));
                    return 1;
                }

                return 0;

            // ------------------------------------------------------------ dialogs
            case "DialogBoxIndirectParamW":
                Present(force: true);
                return DialogBox(a[1], a[2], a[3], a[4]);
            case "EndDialog":
                return Window(a[0]) is { } end && EndDialog(end, a[1])
                    ? 1
                    : 0;
            case "GetDlgItem":
                return Window(a[0]) is { } dlg
                    ? FindControl(dlg, (int)a[1])?.Handle ?? 0
                    : 0;
            case "GetDlgCtrlID":
                return Window(a[0])?.Id ?? 0;
            case "SetDlgItemTextW":
                return Control(a[0], a[1]) is { } setText
                    ? Send(setText, W.WM_SETTEXT, 0, a[2])
                    : 0;
            case "GetDlgItemTextW":
                return Control(a[0], a[1]) is { } getText
                    ? Send(getText, W.WM_GETTEXT, a[3], a[2])
                    : 0;
            case "SetDlgItemInt":
                {
                    if (Control(a[0], a[1]) is not { } c)
                    {
                        return 0;
                    }

                    string value = a[3] != 0
                        ? ((int)a[2]).ToString()
                        : ((uint)a[2]).ToString();
                    nint buffer = Marshal.StringToHGlobalUni(value);
                    try
                    {
                        Send(c, W.WM_SETTEXT, 0, buffer);
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buffer);
                    }

                    return 1;
                }

            case "GetDlgItemInt":
                {
                    bool ok = false;
                    long value = 0;
                    if (Control(a[0], a[1]) is { } c)
                    {
                        string text = c.Text.Trim();
                        ok = long.TryParse(text, out value) && (a[3] != 0
                            ? value is >= int.MinValue and <= int.MaxValue
                            : value is >= 0 and <= uint.MaxValue);
                    }

                    if (a[2] != 0)
                    {
                        Native.W32(a[2], 0, ok
                            ? 1
                            : 0);
                    }

                    return ok
                        ? (nint)value
                        : 0;
                }

            case "SendDlgItemMessageW":
                return Control(a[0], a[1]) is { } item
                    ? Send(item, (uint)a[2], a[3], a[4])
                    : 0;
            case "CheckDlgButton":
                return Control(a[0], a[1]) is { } check
                    ? Send(check, 0xF1, a[2], 0) + 1
                    : 0;
            case "IsDlgButtonChecked":
                return Control(a[0], a[1]) is { } isChecked
                    ? Send(isChecked, 0xF0, 0, 0)
                    : 0;
            case "CheckRadioButton":
                {
                    if (Window(a[0]) is not { } dialog)
                    {
                        return 0;
                    }

                    for (int id = (int)a[1]; id <= (int)a[2]; id++)
                    {
                        if (FindControl(dialog, id) is { } radio)
                        {
                            Send(radio, 0xF1, id == (int)a[3]
                                ? 1
                                : 0, 0);
                        }
                    }

                    return 1;
                }

            case "MessageBoxW":
                {
                    Present(force: true);
                    _keys.AsSpan().Clear();
                    int result = _presenter.MessageBox(a[0], Native.Wide(a[1]) ?? "", Native.Wide(a[2]) ?? "Error", (uint)a[3]);
                    return result;
                }

            case "MessageBeep":
                _presenter.Beep((uint)a[0]);
                return 1;

            // ------------------------------------------------------------ menus and accelerators
            case "CreateMenu":
                return CreateMenu(false);
            case "CreatePopupMenu":
                return CreateMenu(true);
            case "AppendMenuW":
                return AppendMenu(a[0], (uint)a[1], a[2], ((uint)a[1] & (MF_SEPARATOR | 0x100 | 4)) != 0
                    ? null
                    : Native.Wide(a[3]))
                    ? 1
                    : 0;
            case "DestroyMenu":
                return DestroyMenu(a[0])
                    ? 1
                    : 0;
            case "CheckMenuItem":
                return CheckMenuItem(a[0], (uint)a[1], (uint)a[2]);
            case "EnableMenuItem":
                return EnableMenuItem(a[0], (uint)a[1], (uint)a[2]);
            case "GetMenuState":
                return MenuState(a[0], (uint)a[1], (uint)a[2]);
            case "GetSubMenu":
                return SubMenu(a[0], (int)a[1]);
            case "GetMenu":
                return Window(a[0])?.Menu?.Handle ?? 0;
            case "SetMenu":
                return Window(a[0]) is { } menuWindow && SetMenu(menuWindow, a[1])
                    ? 1
                    : 0;
            case "DrawMenuBar":
                MenuChanged();
                return 1;
            case "GetMenuItemCount":
                return Get<DesktopMenu>(a[0])?.Items.Count ?? -1;
            case "GetMenuItemID":
                {
                    var menu = Get<DesktopMenu>(a[0]);
                    int position = (int)a[1];
                    return menu is not null && position >= 0 && position < menu.Items.Count && menu.Items[position].Popup is null
                        ? menu.Items[position].Id
                        : -1;
                }

            case "CreateAcceleratorTableW":
                return CreateAcceleratorTable(a[0], (int)a[1]);
            case "DestroyAcceleratorTable":
                return _objects.Remove(a[0])
                    ? 1
                    : 0;

            // ------------------------------------------------------------ resources
            case "LoadCursorW":
                {
                    if (!_cursors.TryGetValue(a[1], out nint cursor))
                    {
                        cursor = NewHandle(new GdiCursor
                        {
                            Stock = true
                        });
                        _cursors[a[1]] = cursor;
                    }

                    return cursor;
                }

            case "LoadIconW":
                {
                    if (!_icons.TryGetValue(a[1], out nint icon))
                    {
                        icon = NewHandle(new GdiIcon(new Surface(32, 32, 0))
                        {
                            Stock = true
                        });
                        _icons[a[1]] = icon;
                    }

                    return icon;
                }

            case "CreateIconFromResourceEx" or "CreateIconFromResource":
                return CreateIcon(a[0], (int)a[1]);
            case "DestroyIcon" or "DestroyCursor":
                {
                    if (Get<GdiObject>(a[0]) is { Stock: false })
                    {
                        _objects.Remove(a[0]);
                    }

                    return 1;
                }

            case "SetCursor":
                {
                    nint old = _cursor;
                    _cursor = a[0];
                    return old;
                }

            case "DrawIcon":
                if (Get<GdiIcon>(a[3]) is { } drawIcon)
                {
                    DrawIcon(a[0], (int)a[1], (int)a[2], drawIcon);
                    return 1;
                }

                return 0;

            // ------------------------------------------------------------ system
            case "GetSystemMetrics":
                return SystemMetric((int)a[0]);
            case "GetSysColor":
                return (nint)W.SystemColor((int)a[0]);
            case "GetSysColorBrush":
                return SystemBrush((int)a[0]);
            case "SystemParametersInfoW":
                {
                    uint action = (uint)a[0];
                    if (action == 0x16)
                    {
                        if (a[2] != 0)
                        {
                            Native.W32(a[2], 0, _keyboardDelay);
                        }

                        return 1;
                    }

                    if (action == 0x17)
                    {
                        _keyboardDelay = Math.Clamp((int)a[1], 0, 3);
                        return 1;
                    }

                    if (action == 0x0A && a[2] != 0)
                    {
                        Native.W32(a[2], 0, 31);
                        return 1;
                    }

                    return 0;
                }

            case "WinHelpW":
                {
                    uint command = (uint)a[2];
                    if (command is 2 or 0x0E)
                    {
                        return 1;
                    }

                    OpenHelp(Native.Wide(a[1]), null);
                    return 1;
                }

            case "HtmlHelpW":
                {
                    if (a[2] == 0x12 || a[1] == 0)
                    {
                        return 1;
                    }

                    string target = Native.Wide(a[1]) ?? "";
                    int split = target.IndexOf("::", StringComparison.Ordinal);
                    OpenHelp(split < 0
                        ? target
                        : target[..split], split < 0
                        ? null
                        : target[(split + 2)..].TrimStart('/'));
                    return 1;
                }

            // ------------------------------------------------------------ USER drawing
            case "FillRect":
                {
                    var brush = Brush(a[2]);
                    if (brush is null || a[1] == 0)
                    {
                        return 0;
                    }

                    FillRect(a[0], Native.ReadRect(a[1]), brush);
                    return 1;
                }

            case "FrameRect":
                {
                    var brush = Brush(a[2]);
                    if (brush is null || a[1] == 0)
                    {
                        return 0;
                    }

                    FrameRect(a[0], Native.ReadRect(a[1]), brush);
                    return 1;
                }

            case "InvertRect":
                InvertRect(a[0], Native.ReadRect(a[1]));
                return 1;
            case "DrawFocusRect":
                FocusRect(a[0], Native.ReadRect(a[1]));
                return 1;
            case "DrawTextW":
                {
                    int count = (int)a[2];
                    string text = a[1] == 0
                        ? ""
                        : count < 0
                            ? Native.Wide(a[1]) ?? ""
                            : Marshal.PtrToStringUni(a[1], count);
                    var rect = Native.ReadRect(a[3]);
                    int height = DrawText(a[0], text, ref rect, (uint)a[4]);
                    if (((uint)a[4] & 0x400) != 0)
                    {
                        Native.WriteRect(a[3], rect);
                    }

                    return height;
                }
        }

        return CallGdi(function, a);
    }

    private nint CallGdi(string function, ReadOnlySpan<nint> a)
    {
        switch (function)
        {
            case "GetStockObject":
                return a[0] is >= 0 and < 18
                    ? _stock[(int)a[0]]
                    : 0;
            case "SelectObject":
                return SelectObject(a[0], a[1]);
            case "DeleteObject":
                return DeleteObject(a[0])
                    ? 1
                    : 0;
            case "GetObjectType":
                return ObjectType(a[0]);
            case "GetObjectW":
                return GetObject(a[0], (int)a[1], a[2]);
            case "CreateCompatibleDC":
                return NewDc(DcKind.Memory).Handle;
            case "DeleteDC":
                return DeleteDC(a[0])
                    ? 1
                    : 0;
            case "CreateCompatibleBitmap":
                return CreateCompatibleBitmap(a[0], (int)a[1], (int)a[2]);
            case "CreateBitmap":
                return CreateBitmap((int)a[0], (int)a[1], (int)a[2], (int)a[3], a[4]);
            case "CreateDIBitmap":
                return CreateDIBitmap(a[1], (uint)a[2], a[3], a[4], (uint)a[5]);
            case "SetDIBitsToDevice":
                return SetDIBitsToDevice(a[0], (int)a[1], (int)a[2], (int)a[3], (int)a[4], (int)a[5], (int)a[6], (int)a[7], (int)a[8], a[9], a[10], (int)a[11]);
            case "BitBlt":
                return StretchBlt(a[0], (int)a[1], (int)a[2], (int)a[3], (int)a[4], a[5], (int)a[6], (int)a[7], (int)a[3], (int)a[4], (int)a[8])
                    ? 1
                    : 0;
            case "StretchBlt":
                return StretchBlt(a[0], (int)a[1], (int)a[2], (int)a[3], (int)a[4], a[5], (int)a[6], (int)a[7], (int)a[8], (int)a[9], (int)a[10])
                    ? 1
                    : 0;
            case "PatBlt":
                return PatBlt(a[0], (int)a[1], (int)a[2], (int)a[3], (int)a[4], (int)a[5])
                    ? 1
                    : 0;
            case "CreateSolidBrush":
                return NewHandle(new GdiBrush((uint)a[0] & 0xFFFFFF));
            case "CreateBrushIndirect":
                return NewHandle(new GdiBrush(Native.U32(a[0], 4) & 0xFFFFFF, Native.U32(a[0], 0) == 1));
            case "CreateHatchBrush":
                return NewHandle(new GdiBrush((uint)a[1] & 0xFFFFFF));
            case "CreatePatternBrush":
                {
                    // Approximate a pattern by its average color.
                    var bitmap = Get<GdiBitmap>(a[0]);
                    uint color = 0x808080;
                    if (bitmap is not null)
                    {
                        long r = 0, g = 0, b = 0;
                        int n = bitmap.Surface.Width * bitmap.Surface.Height;
                        unsafe
                        {
                            for (int y = 0; y < bitmap.Surface.Height; y++)
                            {
                                for (int x = 0; x < bitmap.Surface.Width; x++)
                                {
                                    uint p = bitmap.Surface.Pixels[y * bitmap.Surface.Stride + x];
                                    r += p >> 16 & 0xFF;
                                    g += p >> 8 & 0xFF;
                                    b += p & 0xFF;
                                }
                            }
                        }

                        color = Raster.ColorRef(0xFF000000u | (uint)(r / n) << 16 | (uint)(g / n) << 8 | (uint)(b / n));
                    }

                    return NewHandle(new GdiBrush(color));
                }

            case "CreatePen":
                return NewHandle(new GdiPen((uint)a[2] & 0xFFFFFF, a[0] == 5));
            case "CreatePenIndirect":
                return NewHandle(new GdiPen(Native.U32(a[0], 12) & 0xFFFFFF, Native.U32(a[0], 0) == 5));
            case "CreateFontIndirectW":
                {
                    var data = new byte[92];
                    Marshal.Copy(a[0], data, 0, 92);
                    return NewHandle(new GdiFont(data, Fonts));
                }

            case "GetTextMetricsA":
                return TextMetrics(a[0], a[1], false)
                    ? 1
                    : 0;
            case "GetTextMetricsW":
                return TextMetrics(a[0], a[1], true)
                    ? 1
                    : 0;
            case "GetTextExtentPoint32W" or "GetTextExtentPointW":
                {
                    string text = Marshal.PtrToStringUni(a[1], (int)a[2]);
                    var (width, height) = TextExtent(a[0], text);
                    Native.W32(a[3], 0, width);
                    Native.W32(a[3], 4, height);
                    return 1;
                }

            case "TextOutW":
                return TextOut(a[0], (int)a[1], (int)a[2], Marshal.PtrToStringUni(a[3], (int)a[4]))
                    ? 1
                    : 0;
            case "SetBkColor" or "SetTextColor" or "SetBkMode" or "SetTextAlign" or "GetBkColor" or "GetTextColor" or "GetBkMode":
                {
                    var dc = Get<Dc>(a[0]);
                    if (dc is null)
                    {
                        return function.StartsWith("Set", StringComparison.Ordinal) && function.EndsWith("Color", StringComparison.Ordinal)
                            ? unchecked((nint)0xFFFFFFFF)
                            : 0;
                    }

                    switch (function)
                    {
                        case "SetBkColor":
                            {
                                uint old = dc.BkColor;
                                dc.BkColor = (uint)a[1] & 0xFFFFFF;
                                return (nint)old;
                            }

                        case "SetTextColor":
                            {
                                uint old = dc.TextColor;
                                dc.TextColor = (uint)a[1] & 0xFFFFFF;
                                return (nint)old;
                            }

                        case "SetBkMode":
                            {
                                int old = dc.BkMode;
                                dc.BkMode = (int)a[1];
                                return old;
                            }

                        case "SetTextAlign":
                            {
                                uint old = dc.TextAlign;
                                dc.TextAlign = (uint)a[1];
                                return (nint)old;
                            }

                        case "GetBkColor":
                            return (nint)dc.BkColor;
                        case "GetTextColor":
                            return (nint)dc.TextColor;
                        default:
                            return dc.BkMode;
                    }
                }

            case "GetDeviceCaps":
                return DeviceCaps((int)a[1]);
            case "Rectangle":
                Rectangle(a[0], (int)a[1], (int)a[2], (int)a[3], (int)a[4]);
                return 1;
            case "MoveToEx":
                {
                    var dc = Get<Dc>(a[0]);
                    if (dc is null)
                    {
                        return 0;
                    }

                    if (a[3] != 0)
                    {
                        Native.W32(a[3], 0, dc.PenX);
                        Native.W32(a[3], 4, dc.PenY);
                    }

                    dc.PenX = (int)a[1];
                    dc.PenY = (int)a[2];
                    return 1;
                }

            case "LineTo":
                {
                    var dc = Get<Dc>(a[0]);
                    if (dc is null)
                    {
                        return 0;
                    }

                    Line(a[0], dc.PenX, dc.PenY, (int)a[1], (int)a[2]);
                    dc.PenX = (int)a[1];
                    dc.PenY = (int)a[2];
                    return 1;
                }

            case "IntersectClipRect":
                {
                    var dc = Get<Dc>(a[0]);
                    if (dc is null)
                    {
                        return 0;
                    }

                    var r = new RectI((int)a[1], (int)a[2], (int)a[3], (int)a[4]);
                    dc.ClipRect = dc.ClipRect is { } existing
                        ? existing.Intersect(r)
                        : r;
                    return dc.ClipRect.Value.IsEmpty
                        ? 1
                        : 2;
                }

            case "SelectClipRgn":
                {
                    var dc = Get<Dc>(a[0]);
                    if (dc is null)
                    {
                        return 0;
                    }

                    dc.ClipRect = null;
                    return 2;
                }

            case "SetStretchBltMode" or "SetROP2" or "SetMapMode" or "SetPolyFillMode":
                return 1;
            case "SelectPalette":
                return _stock[15];
            case "RealizePalette":
                return 0;
            case "GetPixel":
                {
                    var dc = Get<Dc>(a[0]);
                    if (dc is null || !Target(dc, out var surface, out _, out int ox, out int oy))
                    {
                        return unchecked((nint)0xFFFFFFFF);
                    }

                    int x = (int)a[1] + ox, y = (int)a[2] + oy;
                    if (!surface.Bounds.Contains(x, y))
                    {
                        return unchecked((nint)0xFFFFFFFF);
                    }

                    unsafe
                    {
                        return (nint)Raster.ColorRef(surface.Pixels[y * surface.Stride + x]);
                    }
                }

            case "SetPixel":
                {
                    var dc = Get<Dc>(a[0]);
                    if (dc is null)
                    {
                        return -1;
                    }

                    FillRect(a[0], RectI.FromSize((int)a[1], (int)a[2], 1, 1), new GdiBrush((uint)a[3] & 0xFFFFFF));
                    return a[3];
                }
        }

        Trace?.Invoke("Unsupported desktop call " + function);
        if (Strict)
        {
            throw new NotSupportedException("Unsupported desktop call " + function + ".");
        }

        return 0;
    }

    private DesktopWindow? Control(nint dialog, nint id) => Window(dialog) is { } d
        ? FindControl(d, (int)id)
        : null;

    private nint GetWindowLong(DesktopWindow w, int index)
    {
        switch (index)
        {
            case -4:
                return w.Procedure;
            case -6:
                return ModuleHandle;
            case -8:
                return w.IsChild
                    ? w.Parent!.Handle
                    : w.Owner?.Handle ?? 0;
            case -12:
                return w.Id;
            case -16:
                return (nint)w.Style;
            case -20:
                return (nint)w.ExStyle;
            case -21:
                return w.UserData;
        }

        if (index >= 0 && index + 4 <= w.Extra.Length)
        {
            return BitConverter.ToInt32(w.Extra, index);
        }

        return 0;
    }

    private nint SetWindowLong(DesktopWindow w, int index, nint value)
    {
        nint old = GetWindowLong(w, index);
        switch (index)
        {
            case -4:
                w.Procedure = value;
                w.Builtin = null;
                break;
            case -12:
                w.Id = value;
                break;
            case -16:
                w.Style = (uint)value;
                Changed(w);
                break;
            case -20:
                w.ExStyle = (uint)value;
                break;
            case -21:
                w.UserData = value;
                break;
            default:
                if (index >= 0 && index + 4 <= w.Extra.Length)
                {
                    BitConverter.TryWriteBytes(w.Extra.AsSpan(index), (int)value);
                }
                else
                {
                    return 0;
                }

                break;
        }

        return old;
    }

    private void UpdateWindow(DesktopWindow w)
    {
        if (!w.Update.IsEmpty && w.Visible)
        {
            Send(w, W.WM_PAINT, 0, 0);
            if (!w.Destroyed && w.Procedure == 0 && w.Builtin is null)
            {
                w.Update.Clear();
            }
        }

        foreach (var c in w.Children.ToArray())
        {
            if (!c.Destroyed)
            {
                UpdateWindow(c);
            }
        }
    }

    private nint SystemMetric(int index) => index switch
    {
        0 or 16 => ScreenWidth,
        1 or 17 => ScreenHeight,
        2 or 3 or 9 or 10 or 20 or 21 => 16,
        11 or 12 or 13 or 14 => 32,
        19 => 1,
        30 or 31 => 18,
        36 or 37 => 4,
        43 => 2,
        _ => 0
    };

    private void OpenHelp(string? file, string? topic)
    {
        if (string.IsNullOrEmpty(file))
        {
            return;
        }

        string path = file;
        if (HelpDirectory is not null)
        {
            string name = Path.GetFileName(file.Replace('\\', '/'));
            path = Path.Combine(HelpDirectory, name);
        }

        _presenter.OpenHelp(path, topic);
    }

    private static Msg ReadMessage(nint p) => new(Native.Ptr(p, 0), Native.U32(p, 8), Native.Ptr(p, 16), Native.Ptr(p, 24), Native.U32(p, 32), Native.I32(p, 36), Native.I32(p, 40));

    private static void WriteMessage(nint p, in Msg m)
    {
        Native.WP(p, 0, m.Window);
        Native.W32(p, 8, (int)m.Message);
        Native.W32(p, 12, 0);
        Native.WP(p, 16, m.WParam);
        Native.WP(p, 24, m.LParam);
        Native.W32(p, 32, (int)m.Time);
        Native.W32(p, 36, m.X);
        Native.W32(p, 40, m.Y);
        Native.W32(p, 44, 0);
    }
}
