namespace Win16_Desktop;

/// <summary>Host-visible state of one emulated top-level window.</summary>
public sealed record DesktopWindowInfo(nint Handle, nint Owner, string Title, int X, int Y, int Width, int Height, bool Visible, bool Enabled, bool Dialog, bool Minimized);

/// <summary>A menu bar entry as the host should show it.</summary>
public sealed record DesktopMenuItem(string Text, int Id, bool Checked, bool Enabled, bool Separator, IReadOnlyList<DesktopMenuItem>? Children);

/// <summary>Native presentation of the emulated desktop. Every member is called from the game thread
/// and must marshal to the UI thread itself; <see cref="MessageBox"/> blocks until the user answers.</summary>
public interface IDesktopPresenter
{
    void WindowCreated(DesktopWindowInfo window);

    void WindowChanged(DesktopWindowInfo window);

    void WindowDestroyed(nint handle);

    void MenuChanged(nint handle, IReadOnlyList<DesktopMenuItem>? menu);

    /// <summary>Delivers a full frame of top-down BGRA pixels (ownership passes to the presenter).</summary>
    void Present(nint handle, int width, int height, uint[] pixels);

    /// <summary>Shows a Win32-style message box; returns the IDOK/IDCANCEL/IDYES/IDNO… result.</summary>
    int MessageBox(nint owner, string text, string caption, uint style);

    /// <summary>Opens help. <paramref name="path"/> is a host file; <paramref name="topic"/> an optional page inside it.</summary>
    void OpenHelp(string path, string? topic);

    void Beep(uint type);

    /// <summary>The emulated task ended; the host should close.</summary>
    void Exited(int code);
}
