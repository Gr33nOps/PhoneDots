using System.Runtime.InteropServices;

namespace PhoneDots;

/// <summary>Whether a push-to-talk key is held, whichever program is in front. Only X11 tells; Wayland keeps it secret.</summary>
internal static class Keys
{
    private static readonly object Sync = new();
    private static nint _display;
    private static int _pointer, _code;

    public static bool Available { get; } = Session.IsX11;

    /// <summary>Gets ready for a key, given by Windows' number.</summary>
    public static void Watch(int key)
    {
        if (key == 0 || !Available) return;
        lock (Sync)
        {
            if (_display == 0)
            {
                _display = X.XOpenDisplay(null);
                if (_display == 0) return;
                int major = 2, minor = 0;
                X.XIQueryVersion(_display, ref major, ref minor);
                X.XIGetClientPointer(_display, 0, out _pointer);
            }
            _code = key == 0xA3 ? X.XKeysymToKeycode(_display, 0xFFE4) : 0; // right Ctrl
        }
    }

    public static unsafe bool IsDown(int key)
    {
        lock (Sync)
        {
            if (_display == 0) return false;
            if (key == 0xA3)
            {
                byte* keys = stackalloc byte[32];
                X.XQueryKeymap(_display, keys);
                return (keys[_code / 8] >> (_code % 8) & 1) != 0;
            }
            int button = key + 3; // the thumb buttons are 5 and 6 on Windows, 8 and 9 here
            X.XIQueryPointer(_display, _pointer, X.XDefaultRootWindow(_display), out _, out _, out _, out _, out _, out _, out var buttons, out _, out _);
            bool down = buttons.Length > button / 8 && (buttons.Mask[button / 8] >> (button % 8) & 1) != 0;
            if (buttons.Mask != null) X.XFree(buttons.Mask);
            return down;
        }
    }
}

/// <summary>Which kind of desktop this is.</summary>
internal static class Session
{
    public static bool IsX11 { get; } = Environment.GetEnvironmentVariable("DISPLAY") is { Length: > 0 }
        && Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") != "wayland" && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    private static readonly string Desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "";
    public static bool Is(string desktop) => Desktop.Contains(desktop, StringComparison.OrdinalIgnoreCase);

    /// <summary>What starts this app, for menus and shortcuts.</summary>
    public static string Program => Environment.GetEnvironmentVariable("APPIMAGE") is { Length: > 0 } image ? image : Environment.ProcessPath!;
}

/// <summary>The few things needed from X11, always on a connection of our own.</summary>
internal static unsafe class X
{
    [StructLayout(LayoutKind.Sequential)] public struct Buttons { public int Length; public byte* Mask; }
    [StructLayout(LayoutKind.Sequential)] public struct Modifiers { public int Base, Latched, Locked, Effective; }
    [StructLayout(LayoutKind.Sequential)] public struct KeyEvent
    {
        public int Type;
        public nuint Serial;
        public int Sent;
        public nint Display;
        public nuint Window, Root, Child, Time;
        public int X, Y, RootX, RootY;
        public uint State, Code;
        public fixed long Rest[14]; // an XEvent is 24 longs
    }
    [StructLayout(LayoutKind.Sequential)] public struct Error { public int Type; public nint Display; public nuint Resource, Serial; public byte Code, Request, Minor; }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int ErrorHandler(nint display, ref Error error);

    private const string X11 = "libX11.so.6", Xi = "libXi.so.6";
    [DllImport(X11)] public static extern nint XOpenDisplay([MarshalAs(UnmanagedType.LPUTF8Str)] string? name);
    [DllImport(X11)] public static extern int XCloseDisplay(nint display);
    [DllImport(X11)] public static extern nuint XDefaultRootWindow(nint display);
    [DllImport(X11)] public static extern byte XKeysymToKeycode(nint display, nuint key);
    [DllImport(X11)] public static extern int XQueryKeymap(nint display, byte* keys);
    [DllImport(X11)] public static extern int XGrabKey(nint display, int code, uint modifiers, nuint window, int ownerEvents, int pointer, int keyboard);
    [DllImport(X11)] public static extern int XUngrabKey(nint display, int code, uint modifiers, nuint window);
    [DllImport(X11)] public static extern int XSync(nint display, int discard);
    [DllImport(X11)] public static extern int XPending(nint display);
    [DllImport(X11)] public static extern int XNextEvent(nint display, KeyEvent* e);
    [DllImport(X11)] public static extern int XConnectionNumber(nint display);
    [DllImport(X11)] public static extern int XFree(void* data);
    [DllImport(X11)] public static extern nint XSetErrorHandler(nint handler);
    [DllImport(Xi)] public static extern int XIQueryVersion(nint display, ref int major, ref int minor);
    [DllImport(Xi)] public static extern int XIGetClientPointer(nint display, nuint window, out int device);
    [DllImport(Xi)] public static extern int XIQueryPointer(nint display, int device, nuint window, out nuint root, out nuint child,
        out double rootX, out double rootY, out double x, out double y, out Buttons buttons, out Modifiers modifiers, out Modifiers group);
}
