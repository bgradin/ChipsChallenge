using System.Runtime.InteropServices;
using static ChipShift64.Mac.Native.ObjC;

namespace ChipShift64.Mac.Native;

/// <summary>Receives window delegate callbacks for one NSWindow.</summary>
internal interface IWindowEvents
{
    /// <summary>The user asked to close the window (close box). Return true to let it close.</summary>
    bool ShouldClose();

    void BecameKey()
    {
    }

    void ResignedKey()
    {
    }
}

/// <summary>NSApplication setup, the menu bar, actions, window delegates and alerts.</summary>
internal static unsafe class AppKit
{
    public const nuint NSTerminateCancel = 0, NSTerminateNow = 1;

    private static Action? _launched;
    private static Func<bool>? _shouldTerminate;
    private static bool _terminateAfterLastWindow;
    private static nint _target, _windowDelegate;
    private static readonly Dictionary<nint, Action> Actions = [];
    private static readonly Dictionary<nint, IWindowEvents> Windows = [];

    public static nint App => Msg(Class("NSApplication"), "sharedApplication");

    /// <summary>Runs the application on the calling (main) thread; returns only if AppKit does.</summary>
    /// <param name="name">Shown in the application menu.</param>
    /// <param name="launched">Called once the application has finished launching.</param>
    /// <param name="shouldTerminate">Asked on Quit; return false to cancel (the app then closes itself).</param>
    /// <param name="terminateAfterLastWindow">Quit when the last window closes.</param>
    /// <param name="editMenu">Include Copy and Select All for text fields.</param>
    public static void Run(string name, Action launched, Func<bool>? shouldTerminate, bool terminateAfterLastWindow, bool editMenu)
    {
        _launched = launched;
        _shouldTerminate = shouldTerminate;
        _terminateAfterLastWindow = terminateAfterLastWindow;
        nint pool = objc_autoreleasePoolPush();
        nint app = App;
        Msg(app, "setActivationPolicy:", (nint)0);
        nint appDelegate = Msg(DefineClass("ChipShiftAppDelegate", "NSObject",
            ("applicationDidFinishLaunching:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&DidFinishLaunching, "v@:@"),
            ("applicationShouldTerminate:", (nint)(delegate* unmanaged<nint, nint, nint, nuint>)&ShouldTerminate, "Q@:@"),
            ("applicationShouldTerminateAfterLastWindowClosed:", (nint)(delegate* unmanaged<nint, nint, nint, byte>)&TerminateAfterLastWindow, "c@:@")), "new");
        Msg(app, "setDelegate:", appDelegate);
        Msg(app, "setMainMenu:", MainMenu(name, editMenu));
        objc_autoreleasePoolPop(pool);
        Msg(app, "run");
    }

    private static nint MainMenu(string name, bool editMenu)
    {
        nint bar = New("NSMenu");
        nint appMenu = Menu(name);
        Msg(appMenu, "addItem:", Item("Hide " + name, "hide:", "h"));
        nint others = Item("Hide Others", "hideOtherApplications:", "h");
        Msg(others, "setKeyEquivalentModifierMask:", (nint)((1 << 19) | (1 << 20)));
        Msg(appMenu, "addItem:", others);
        Msg(appMenu, "addItem:", Item("Show All", "unhideAllApplications:", ""));
        Msg(appMenu, "addItem:", Msg(Class("NSMenuItem"), "separatorItem"));
        Msg(appMenu, "addItem:", Item("Quit " + name, "terminate:", "q"));
        AddSubmenu(bar, name, appMenu);
        if (editMenu)
        {
            nint edit = Menu("Edit");
            Msg(edit, "addItem:", Item("Copy", "copy:", "c"));
            Msg(edit, "addItem:", Item("Select All", "selectAll:", "a"));
            AddSubmenu(bar, "Edit", edit);
        }
        return bar;
    }

    /// <summary>The application's menu bar; index 0 is the application menu.</summary>
    public static nint MenuBar => Msg(App, "mainMenu");

    public static nint Menu(string title)
    {
        nint menu = Msg(Msg(Class("NSMenu"), "alloc"), "initWithTitle:", Str(title));
        Msg(menu, "setAutoenablesItems:", false);
        return Msg(menu, "autorelease");
    }

    public static nint Item(string title, string? action, string keyEquivalent) => Msg(Msg(Msg(Class("NSMenuItem"), "alloc"), "initWithTitle:action:keyEquivalent:", Str(title), action is null
        ? 0
        : Sel(action), Str(keyEquivalent)), "autorelease");

    public static nint AddSubmenu(nint parent, string title, nint submenu)
    {
        nint item = Item(title, null, "");
        Msg(item, "setSubmenu:", submenu);
        Msg(parent, "addItem:", item);
        return item;
    }

    /// <summary>Points a control or menu item at <paramref name="action"/>.</summary>
    public static void SetAction(nint control, Action action)
    {
        if (_target == 0)
        {
            _target = Msg(DefineClass("ChipShiftTarget", "NSObject",
                ("invoke:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Invoke, "v@:@")), "new");
        }

        Actions[control] = action;
        Msg(control, "setTarget:", _target);
        Msg(control, "setAction:", Sel("invoke:"));
    }

    public static void RemoveAction(nint control) => Actions.Remove(control);

    /// <summary>Routes <paramref name="window"/>'s delegate callbacks to <paramref name="events"/>.</summary>
    public static void Observe(nint window, IWindowEvents events)
    {
        if (_windowDelegate == 0)
        {
            _windowDelegate = Msg(DefineClass("ChipShiftWindowDelegate", "NSObject",
                ("windowShouldClose:", (nint)(delegate* unmanaged<nint, nint, nint, byte>)&WindowShouldClose, "c@:@"),
                ("windowDidBecomeKey:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&WindowDidBecomeKey, "v@:@"),
                ("windowDidResignKey:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&WindowDidResignKey, "v@:@")), "new");
        }

        Windows[window] = events;
        Msg(window, "setDelegate:", _windowDelegate);
    }

    public static void Forget(nint window)
    {
        Msg(window, "setDelegate:", 0);
        Windows.Remove(window);
    }

    /// <summary>Shows an application-modal alert. <paramref name="buttons"/> are in reading order.</summary>
    public static int Alert(string caption, string text, IReadOnlyList<(string Label, int Result)> buttons, int defaultIndex, int cancelResult, bool critical)
    {
        nint alert = New("NSAlert");
        try
        {
            Msg(alert, "setMessageText:", Str(caption));
            Msg(alert, "setInformativeText:", Str(text));
            Msg(alert, "setAlertStyle:", critical
                ? (nint)2
                : 1);
            var added = new nint[buttons.Count];
            for (int i = 0; i < buttons.Count; i++)
            {
                added[i] = Msg(alert, "addButtonWithTitle:", Str(buttons[i].Label));
            }

            for (int i = 0; i < buttons.Count; i++)
            {
                Msg(added[i], "setKeyEquivalent:", Str(i == defaultIndex
                    ? "\r"
                    : buttons[i].Result == cancelResult
                        ? "\u001b"
                        : ""));
            }

            Msg(App, "activateIgnoringOtherApps:", true);
            long response = Msg(alert, "runModal");
            int index = (int)(response - 1000);
            return index >= 0 && index < buttons.Count
                ? buttons[index].Result
                : cancelResult;
        }
        finally
        {
            Release(alert);
        }
    }

    [DllImport("/System/Library/Frameworks/AppKit.framework/AppKit")]
    public static extern void NSBeep();

    [UnmanagedCallersOnly]
    private static void DidFinishLaunching(nint self, nint selector, nint notification) => Guard(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new MainThreadSynchronizationContext());
        Msg(App, "activateIgnoringOtherApps:", true);
        _launched?.Invoke();
    });

    [UnmanagedCallersOnly]
    private static nuint ShouldTerminate(nint self, nint selector, nint sender) => Guard(() => _shouldTerminate?.Invoke() != false
        ? NSTerminateNow
        : NSTerminateCancel, NSTerminateNow);

    [UnmanagedCallersOnly]
    private static byte TerminateAfterLastWindow(nint self, nint selector, nint sender) => _terminateAfterLastWindow
        ? (byte)1
        : (byte)0;

    [UnmanagedCallersOnly]
    private static void Invoke(nint self, nint selector, nint sender) => Guard(() =>
    {
        if (Actions.TryGetValue(sender, out var action))
        {
            action();
        }
    });

    [UnmanagedCallersOnly]
    private static byte WindowShouldClose(nint self, nint selector, nint window) => Guard(() => !Windows.TryGetValue(window, out var events) || events.ShouldClose(), true)
        ? (byte)1
        : (byte)0;

    [UnmanagedCallersOnly]
    private static void WindowDidBecomeKey(nint self, nint selector, nint notification) => Guard(() =>
    {
        if (Windows.TryGetValue(Msg(notification, "object"), out var events))
        {
            events.BecameKey();
        }
    });

    [UnmanagedCallersOnly]
    private static void WindowDidResignKey(nint self, nint selector, nint notification) => Guard(() =>
    {
        if (Windows.TryGetValue(Msg(notification, "object"), out var events))
        {
            events.ResignedKey();
        }
    });
}
