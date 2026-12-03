using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace ChipShift64.Mac.Native;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct CGPoint(double X, double Y);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct CGSize(double Width, double Height);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct CGRect(CGPoint Origin, CGSize Size)
{
    public CGRect(double x, double y, double width, double height) : this(new CGPoint(x, y), new CGSize(width, height))
    {
    }

    public double X => Origin.X;
    public double Y => Origin.Y;
    public double Width => Size.Width;
    public double Height => Size.Height;
}

/// <summary>Objective-C runtime access: messaging, strings and runtime-defined classes. AppKit
/// objects must only be touched on the main thread (see <see cref="MainThread"/>).</summary>
internal static unsafe class ObjC
{
    private const string Runtime = "/usr/lib/libobjc.A.dylib";

    [DllImport(Runtime)]
    private static extern nint objc_getClass(string name);

    [DllImport(Runtime)]
    private static extern nint sel_registerName(string name);

    [DllImport(Runtime)]
    private static extern nint objc_allocateClassPair(nint superclass, string name, nuint extraBytes);

    [DllImport(Runtime)]
    private static extern void objc_registerClassPair(nint cls);

    [DllImport(Runtime)]
    private static extern byte class_addMethod(nint cls, nint selector, nint implementation, string types);

    [DllImport(Runtime)]
    public static extern nint objc_autoreleasePoolPush();

    [DllImport(Runtime)]
    public static extern void objc_autoreleasePoolPop(nint pool);

    private static readonly nint Library = NativeLibrary.Load(Runtime);
    private static readonly nint Send = NativeLibrary.GetExport(Library, "objc_msgSend");
    // x86_64 returns large structures through a hidden pointer, which needs the _stret entry point.
    private static readonly nint SendStret = RuntimeInformation.ProcessArchitecture == Architecture.X64
        ? NativeLibrary.GetExport(Library, "objc_msgSend_stret")
        : Send;
    private static readonly ConcurrentDictionary<string, nint> Selectors = new();

    static ObjC()
    {
        NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit");
    }

    public static nint Class(string name) => objc_getClass(name) is var cls and not 0
        ? cls
        : throw new InvalidOperationException($"Objective-C class {name} is not available.");

    public static nint Sel(string name) => Selectors.GetOrAdd(name, sel_registerName);

    public static nint New(string className) => Msg(Msg(Class(className), "alloc"), "init");

    public static nint Msg(nint target, string selector) => ((delegate* unmanaged<nint, nint, nint>)Send)(target, Sel(selector));

    public static nint Msg(nint target, string selector, nint a) => ((delegate* unmanaged<nint, nint, nint, nint>)Send)(target, Sel(selector), a);

    public static nint Msg(nint target, string selector, nint a, nint b) => ((delegate* unmanaged<nint, nint, nint, nint, nint>)Send)(target, Sel(selector), a, b);

    public static nint Msg(nint target, string selector, nint a, nint b, nint c) => ((delegate* unmanaged<nint, nint, nint, nint, nint, nint>)Send)(target, Sel(selector), a, b, c);

    public static nint Msg(nint target, string selector, bool value) => ((delegate* unmanaged<nint, nint, byte, nint>)Send)(target, Sel(selector), value
        ? (byte)1
        : (byte)0);

    public static nint Msg(nint target, string selector, double value) => ((delegate* unmanaged<nint, nint, double, nint>)Send)(target, Sel(selector), value);

    public static nint Msg(nint target, string selector, CGRect value) => ((delegate* unmanaged<nint, nint, CGRect, nint>)Send)(target, Sel(selector), value);

    public static nint Msg(nint target, string selector, CGSize value) => ((delegate* unmanaged<nint, nint, CGSize, nint>)Send)(target, Sel(selector), value);

    public static nint Msg(nint target, string selector, CGPoint value) => ((delegate* unmanaged<nint, nint, CGPoint, nint>)Send)(target, Sel(selector), value);

    public static nint Msg(nint target, string selector, CGRect rect, nuint style, nuint backing, bool defer) => ((delegate* unmanaged<nint, nint, CGRect, nuint, nuint, byte, nint>)Send)(target, Sel(selector), rect, style, backing, defer
        ? (byte)1
        : (byte)0);

    public static bool Bool(nint target, string selector) => ((delegate* unmanaged<nint, nint, byte>)Send)(target, Sel(selector)) != 0;

    public static double Double(nint target, string selector) => ((delegate* unmanaged<nint, nint, double>)Send)(target, Sel(selector));

    public static nuint UInt(nint target, string selector) => ((delegate* unmanaged<nint, nint, nuint>)Send)(target, Sel(selector));

    public static ushort UShort(nint target, string selector) => ((delegate* unmanaged<nint, nint, ushort>)Send)(target, Sel(selector));

    public static CGPoint Point(nint target, string selector) => ((delegate* unmanaged<nint, nint, CGPoint>)Send)(target, Sel(selector));

    public static CGPoint Point(nint target, string selector, CGPoint point, nint view) => ((delegate* unmanaged<nint, nint, CGPoint, nint, CGPoint>)Send)(target, Sel(selector), point, view);

    public static CGRect Rect(nint target, string selector) => ((delegate* unmanaged<nint, nint, CGRect>)SendStret)(target, Sel(selector));

    /// <summary>An autoreleased NSString.</summary>
    public static nint Str(string text)
    {
        nint utf8 = Marshal.StringToCoTaskMemUTF8(text);
        try
        {
            return Msg(Class("NSString"), "stringWithUTF8String:", utf8);
        }
        finally
        {
            Marshal.FreeCoTaskMem(utf8);
        }
    }

    public static string? FromStr(nint value) => value == 0
        ? null
        : Marshal.PtrToStringUTF8(Msg(value, "UTF8String"));

    public static void Release(nint value)
    {
        if (value != 0)
        {
            Msg(value, "release");
        }
    }

    /// <summary>Defines (once) an Objective-C subclass whose methods are unmanaged callbacks.</summary>
    public static nint DefineClass(string name, string superclass, params (string Selector, nint Implementation, string Types)[] methods)
    {
        nint existing = objc_getClass(name);
        if (existing != 0)
        {
            return existing;
        }

        nint cls = objc_allocateClassPair(Class(superclass), name, 0);
        foreach (var (selector, implementation, types) in methods)
        {
            class_addMethod(cls, Sel(selector), implementation, types);
        }

        objc_registerClassPair(cls);
        return cls;
    }

    /// <summary>Managed exceptions must not unwind through Objective-C frames.</summary>
    public static void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
        }
    }

    public static T Guard<T>(Func<T> action, T fallback)
    {
        try
        {
            return action();
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return fallback;
        }
    }
}
