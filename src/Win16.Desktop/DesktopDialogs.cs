using System.Runtime.InteropServices;
using System.Text;
using NativeWindowProcedure = Win16_Runtime.Win16TaskWindowHost.WindowProcedure;

namespace Win16_Desktop;

internal sealed class DialogState
{
    public nint Procedure;
    public nint Result;
    public bool Ended;
    public int BaseX = 8, BaseY = 16;
    public nint Font;
}

public sealed partial class Win32Desktop
{
    private const uint DS_SETFONT = 0x40;
    private DesktopClass _dialogClass = null!;

    private void RegisterBuiltinClasses()
    {
        _dialogClass = Register("#32770", 8, 0, DefDlgProc, 30, 0, 0x8002);
        Register("Button", 8, 0, ButtonProc, 0, 0, 0x80);
        Register("Edit", 8, 0, EditProc, 0, 0, 0x81);
        Register("Static", 0, 0, StaticProc, 0, 0, 0x82);
        Register("ListBox", 8, 0, ListBoxProc, 0, 0, 0x83);
        Register("ScrollBar", 8, 0, (w, m, wp, lp) => DefWindowProc(w, m, wp, lp), 0, 0, 0x84);
    }

    internal nint CallProcedure(nint procedure, DesktopWindow window, uint message, nint wParam, nint lParam)
    {
        if (!_procedures.TryGetValue(procedure, out var callback))
        {
            callback = Marshal.GetDelegateForFunctionPointer<NativeWindowProcedure>(procedure);
            _procedures[procedure] = callback;
        }

        return callback(window.Handle, message, (nuint)wParam, lParam);
    }

    // ---------------------------------------------------------------- default procedures

    internal nint DefWindowProc(DesktopWindow w, uint message, nint wParam, nint lParam)
    {
        switch (message)
        {
            case W.WM_NCCREATE:
                return 1;
            case W.WM_CLOSE:
                DestroyWindow(w);
                return 0;
            case W.WM_PAINT:
                {
                    nint dc = BeginPaint(w, 0);
                    ReleaseDC(dc);
                    return 0;
                }

            case W.WM_ERASEBKGND:
                EraseBackground(w, wParam, w.Class.Background);
                return w.Class.Background != 0
                    ? 1
                    : 0;
            case W.WM_SETTEXT:
                w.Text = Native.Wide(lParam) ?? "";
                if (!w.IsChild)
                {
                    Changed(w);
                }
                else
                {
                    Invalidate(w, null, true);
                }

                return 1;
            case W.WM_GETTEXT:
                return Native.CopyText(w.Text, lParam, (int)wParam);
            case W.WM_GETTEXTLENGTH:
                return w.Text.Length;
            case W.WM_SETFONT:
                w.Font = wParam;
                if (lParam != 0)
                {
                    Invalidate(w, null, true);
                }

                return 0;
            case W.WM_GETFONT:
                return w.Font;
            case W.WM_SYSKEYDOWN when wParam == 0x73 && (lParam & 1 << 29) != 0:
                Post(w.Top.Handle, W.WM_CLOSE, 0, 0);
                return 0;
            case W.WM_SYSCOMMAND when (wParam & 0xFFF0) == 0xF060:
                Post(w.Top.Handle, W.WM_CLOSE, 0, 0);
                return 0;
            case >= W.WM_CTLCOLORMSGBOX and <= W.WM_CTLCOLORSTATIC:
                {
                    var dc = Get<Dc>(wParam);
                    bool white = message is W.WM_CTLCOLOREDIT or W.WM_CTLCOLORLISTBOX;
                    if (dc is not null)
                    {
                        dc.TextColor = W.SystemColor(W.COLOR_WINDOWTEXT);
                        dc.BkColor = W.SystemColor(white
                            ? W.COLOR_WINDOW
                            : W.COLOR_BTNFACE);
                    }

                    return SystemBrush(white
                        ? W.COLOR_WINDOW
                        : W.COLOR_BTNFACE);
                }

            case W.WM_SETCURSOR:
            case W.WM_GETDLGCODE:
            default:
                return 0;
        }
    }

    private nint DefDlgProc(DesktopWindow w, uint message, nint wParam, nint lParam)
    {
        var state = w.Dialog;
        // Dialog procedures never see window creation; DefDlgProc owns it.
        nint result = state is { Procedure: not 0 } && message is not (W.WM_NCCREATE or W.WM_CREATE)
            ? CallProcedure(state.Procedure, w, message, wParam, lParam)
            : 0;
        if (message is >= W.WM_CTLCOLORMSGBOX and <= W.WM_CTLCOLORSTATIC or W.WM_INITDIALOG)
        {
            if (result != 0 || message == W.WM_INITDIALOG)
            {
                return result;
            }
        }
        else if (result != 0)
        {
            return 0;
        }

        if (w.Destroyed)
        {
            return 0;
        }

        switch (message)
        {
            case W.WM_ERASEBKGND:
                {
                    nint brush = Send(w, W.WM_CTLCOLORDLG, wParam, w.Handle);
                    EraseBackground(w, wParam, brush != 0
                        ? brush
                        : SystemBrush(W.COLOR_BTNFACE));
                    return 1;
                }

            case W.WM_CLOSE:
                {
                    var cancel = FindControl(w, W.IDCANCEL);
                    if (cancel is null || cancel.Enabled)
                    {
                        Send(w, W.WM_COMMAND, W.IDCANCEL, cancel?.Handle ?? 0);
                    }

                    return 0;
                }

            case W.WM_SETFOCUS:
                if (w.LastFocus is { Destroyed: false } last && last != w && IsWithin(last, w))
                {
                    SetFocus(last);
                }
                else if (NextTab(w, null, false) is { } first)
                {
                    SetFocus(first);
                }

                return 0;
            case W.WM_COMMAND:
            case W.WM_INITDIALOG:
                return 0;
            default:
                return DefWindowProc(w, message, wParam, lParam);
        }
    }

    internal static DesktopWindow? FindControl(DesktopWindow dialog, int id)
    {
        foreach (var c in dialog.Children)
        {
            if ((int)c.Id == id)
            {
                return c;
            }
        }

        foreach (var c in dialog.Children)
        {
            if (FindControl(c, id) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    // ---------------------------------------------------------------- modal dialogs

    private static string ReadName(nint p, ref int at, out int ordinal)
    {
        ordinal = -1;
        ushort first = Native.U16(p, at);
        if (first == 0)
        {
            at += 2;
            return "";
        }

        if (first == 0xFFFF)
        {
            ordinal = Native.U16(p, at + 2);
            at += 4;
            return "";
        }

        var text = new StringBuilder();
        while (true)
        {
            ushort ch = Native.U16(p, at);
            at += 2;
            if (ch == 0)
            {
                break;
            }

            text.Append((char)ch);
        }

        return text.ToString();
    }

    internal nint DialogBox(nint template, nint ownerHandle, nint procedure, nint param)
    {
        uint style = Native.U32(template, 0), exStyle = Native.U32(template, 4);
        int count = Native.U16(template, 8);
        int x = Native.S16(template, 10), y = Native.S16(template, 12), cx = Native.S16(template, 14), cy = Native.S16(template, 16);
        int at = 18;
        ReadName(template, ref at, out _);
        string className = ReadName(template, ref at, out _);
        string title = ReadName(template, ref at, out _);
        var state = new DialogState
        {
            Procedure = procedure
        };
        if ((style & DS_SETFONT) != 0)
        {
            int points = Native.U16(template, at);
            at += 2;
            string face = ReadName(template, ref at, out _);
            int pixels = -(int)Math.Round(points * 96 / 72.0 * 1.03);
            state.Font = points == 8 && face.Contains("Sans Serif", StringComparison.OrdinalIgnoreCase)
                ? _stock[12]
                : NewHandle(new GdiFont(GdiFont.Describe(face, pixels), Fonts));
            state.BaseX = Math.Max(1, (int)Math.Round(points * 6 / 8.0));
            state.BaseY = Math.Max(1, (int)Math.Round(points * 13 / 8.0));
        }
        else
        {
            state.Font = _stock[13];
        }

        int Px(int v) => v * state.BaseX / 4;

        int Py(int v) => v * state.BaseY / 8;

        var owner = Window(ownerHandle)?.Top;
        int width = Px(cx), height = Py(cy);
        int left = owner is not null
            ? owner.Rect.Left + (owner.Rect.Width - width) / 2
            : (ScreenWidth - width) / 2;
        int top = owner is not null
            ? owner.Rect.Top + Math.Max(0, (owner.Rect.Height - height) / 3)
            : (ScreenHeight - height) / 3;
        var cls = className.Length != 0 && _classes.TryGetValue(className, out var custom)
            ? custom
            : _dialogClass;
        var dialog = CreateWindow(exStyle, cls, title, style & ~(W.WS_VISIBLE | W.WS_CHILD) | W.WS_POPUP, left, top, width, height, owner, 0, param, state);
        if (dialog is null)
        {
            return -1;
        }

        if (cls != _dialogClass)
        {
            dialog.Builtin = DefDlgProc;
        }

        for (int i = 0; i < count; i++)
        {
            at = (at + 3) & ~3;
            uint itemStyle = Native.U32(template, at), itemEx = Native.U32(template, at + 4);
            int ix = Native.S16(template, at + 8), iy = Native.S16(template, at + 10), icx = Native.S16(template, at + 12), icy = Native.S16(template, at + 14);
            int id = Native.U16(template, at + 16);
            at += 18;
            string itemClass = ReadName(template, ref at, out int classOrdinal);
            string text = ReadName(template, ref at, out int textOrdinal);
            int extra = Native.U16(template, at);
            at += 2 + (extra > 2
                ? extra - 2
                : 0);
            var controlClass = classOrdinal switch
            {
                0x80 => _classes["Button"],
                0x81 => _classes["Edit"],
                0x82 => _classes["Static"],
                0x83 => _classes["ListBox"],
                0x84 => _classes["ScrollBar"],
                _ => _classes.GetValueOrDefault(itemClass) ?? _classes["Static"]
            };
            var control = CreateWindow(itemEx, controlClass, text, itemStyle | W.WS_CHILD, Px(ix), Py(iy), Px(icx), Py(icy), dialog, id, 0);
            if (control is not null)
            {
                if (textOrdinal >= 0 && controlClass.Name == "Static")
                {
                    control.Control ??= new StaticState();
                    ((StaticState)control.Control).IconResource = textOrdinal;
                }

                Send(control, W.WM_SETFONT, state.Font, 0);
            }
        }

        Send(dialog, W.WM_SETFONT, state.Font, 0);
        var first = NextTab(dialog, null, false);
        if (Send(dialog, W.WM_INITDIALOG, first?.Handle ?? 0, param) != 0 && first is not null && !dialog.Destroyed)
        {
            FocusControl(first);
        }

        if (!state.Ended && !dialog.Destroyed)
        {
            bool ownerWasEnabled = owner is { Enabled: true };
            if (ownerWasEnabled)
            {
                EnableWindow(owner!, false);
            }

            ShowWindow(dialog, 5);
            if (_focus is null || !IsWithin(_focus, dialog))
            {
                var target = NextTab(dialog, null, false);
                if (target is not null)
                {
                    FocusControl(target);
                }
            }

            try
            {
                while (!state.Ended && !dialog.Destroyed)
                {
                    if (!TryGetMessage(out var m, 0, 0, 0, true))
                    {
                        Idle();
                        continue;
                    }

                    if (m.Message == W.WM_QUIT)
                    {
                        PostQuit((int)m.WParam);
                        break;
                    }

                    if (IsDialogMessage(dialog, m))
                    {
                        continue;
                    }

                    Translate(m);
                    Dispatch(m);
                }
            }
            finally
            {
                if (ownerWasEnabled && owner is { Destroyed: false })
                {
                    EnableWindow(owner, true);
                }
            }
        }

        if (!dialog.Destroyed)
        {
            DestroyWindow(dialog);
        }

        if (owner is { Destroyed: false, Visible: true })
        {
            _active = null;
            Activate(owner);
        }

        return state.Ended
            ? state.Result
            : -1;
    }

    internal bool EndDialog(DesktopWindow w, nint result)
    {
        var dialog = w;
        while (dialog.Dialog is null && dialog.Parent is not null)
        {
            dialog = dialog.Parent;
        }

        if (dialog.Dialog is null)
        {
            return false;
        }

        dialog.Dialog.Result = result;
        dialog.Dialog.Ended = true;
        if (dialog.Visible)
        {
            SetVisible(dialog, false);
        }

        return true;
    }

    private void FocusControl(DesktopWindow control)
    {
        SetFocus(control);
        if (control.Class.Name == "Edit")
        {
            Send(control, 0xB1, 0, -1);
        }
    }

    private static IEnumerable<DesktopWindow> Descendants(DesktopWindow w)
    {
        foreach (var c in w.Children)
        {
            yield return c;
            foreach (var d in Descendants(c))
            {
                yield return d;
            }
        }
    }

    internal static DesktopWindow? NextTab(DesktopWindow dialog, DesktopWindow? from, bool previous)
    {
        var list = Descendants(dialog).Where(c => c.Visible && c.Enabled && (c.Style & W.WS_TABSTOP) != 0).ToList();
        if (list.Count == 0)
        {
            return null;
        }

        int index = from is null
            ? -1
            : list.IndexOf(from);
        if (index < 0)
        {
            return previous
                ? list[^1]
                : list[0];
        }

        return list[(index + (previous
            ? list.Count - 1
            : 1)) % list.Count];
    }

    internal bool IsDialogMessage(DesktopWindow dialog, in Msg m)
    {
        var target = Window(m.Window);
        if (target is null || !IsWithin(target, dialog) && target != dialog)
        {
            return false;
        }

        if (m.Message is W.WM_CHAR && (m.WParam is '\t' or '\r' or 0x1B))
        {
            return true;
        }

        if (m.Message != W.WM_KEYDOWN)
        {
            return false;
        }

        int code = target == dialog
            ? 0
            : (int)Send(target, W.WM_GETDLGCODE, m.WParam, 0);
        if ((code & 4) != 0)
        {
            return false;
        }

        switch ((int)m.WParam)
        {
            case W.VK_TAB when (code & 2) == 0:
                {
                    var next = NextTab(dialog, _focus, (_keys[W.VK_SHIFT] & 0x80) != 0);
                    if (next is not null)
                    {
                        FocusControl(next);
                    }

                    return true;
                }

            case W.VK_RETURN:
                {
                    DesktopWindow? button = _focus is not null && IsWithin(_focus, dialog) && _focus.Class.Name == "Button" && (_focus.Style & 0xF) <= 1
                        ? _focus
                        : Descendants(dialog).FirstOrDefault(c => c.Class.Name == "Button" && (c.Style & 0xF) == 1) ?? FindControl(dialog, W.IDOK);
                    int id = button is null
                        ? W.IDOK
                        : (int)button.Id;
                    if (button is not null && (!button.Enabled || !button.Visible))
                    {
                        _presenter.Beep(0);
                        return true;
                    }

                    Send(dialog, W.WM_COMMAND, id, button?.Handle ?? 0);
                    return true;
                }

            case W.VK_ESCAPE:
                {
                    var cancel = FindControl(dialog, W.IDCANCEL);
                    if (cancel is null || cancel.Enabled)
                    {
                        Send(dialog, W.WM_COMMAND, W.IDCANCEL, cancel?.Handle ?? 0);
                    }

                    return true;
                }

            case W.VK_LEFT or W.VK_UP or W.VK_RIGHT or W.VK_DOWN when (code & 1) == 0 && target != dialog:
                {
                    var next = NextTab(dialog, _focus, m.WParam is W.VK_LEFT or W.VK_UP);
                    if (next is not null)
                    {
                        FocusControl(next);
                    }

                    return true;
                }
        }

        return false;
    }
}
