using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace PhoneDots;

/// <summary>
/// Shortcuts that work in every program. X11 hands them over directly. On Wayland only the desktop can do that,
/// so GNOME gets shortcuts that start "phonedots --mute", which the running copy receives.
/// </summary>
internal sealed class Hotkeys : IDisposable
{
    private const uint Shift = 1, Lock = 2, Control = 4, Alt = 8, NumLock = 16;
    private const int KeyPress = 2;

    private readonly ConcurrentQueue<Action> _work = new();
    private readonly Dictionary<Hotkey, (int code, uint modifiers)> _taken = new();
    private readonly nint _display;
    private readonly int _wakeRead, _wakeWrite;
    private readonly Thread? _thread;
    private volatile bool _stop;

    private static X.ErrorHandler? _handler;
    private static nint _earlier, _ours;
    private static volatile bool _refused;

    /// <summary>Raised on a thread of its own.</summary>
    public event Action<Hotkey>? Pressed;

    public unsafe Hotkeys()
    {
        if (!Session.IsX11 || (_display = X.XOpenDisplay(null)) == 0) return;
        int* ends = stackalloc int[2];
        if (pipe2(ends, 0x80800) != 0) return;
        (_wakeRead, _wakeWrite) = (ends[0], ends[1]);
        _ours = _display;
        _thread = new Thread(Run) { IsBackground = true, Name = "Hotkeys" };
        _thread.Start();
    }

    /// <summary>False when another program has it.</summary>
    public bool Take(Hotkey key)
    {
        if (_thread == null) return GnomeShortcut.Set(key, true);
        var (symbol, modifiers) = key switch
        {
            Hotkey.MuteMic => (0x6Du, Control | Shift),
            Hotkey.MuteSpeaker => (0x6Du, Control | Shift | Alt),
            Hotkey.VolumeUp => (0x1008FF13u, 0u),
            Hotkey.VolumeDown => (0x1008FF11u, 0u),
            _ => (0x1008FF12u, 0u)
        };
        var taken = new TaskCompletionSource<bool>();
        Do(() =>
        {
            int code = X.XKeysymToKeycode(_display, symbol);
            _refused = code == 0;
            if (!_refused) foreach (uint locks in Locks) X.XGrabKey(_display, code, modifiers | locks, X.XDefaultRootWindow(_display), 1, 1, 1);
            X.XSync(_display, 0); // the answer arrives as an error
            if (_refused) Free(code, modifiers);
            else _taken[key] = (code, modifiers);
            taken.SetResult(!_refused);
        });
        return taken.Task.Wait(1000) && taken.Task.Result;
    }

    public void Release(Hotkey key)
    {
        if (_thread == null) GnomeShortcut.Set(key, false);
        else Do(() => { if (_taken.Remove(key, out var was)) { Free(was.code, was.modifiers); X.XSync(_display, 0); } });
    }

    // Num Lock and Caps Lock count as modifiers here
    private static readonly uint[] Locks = { 0, Lock, NumLock, Lock | NumLock };

    private void Free(int code, uint modifiers)
    {
        if (code != 0) foreach (uint locks in Locks) X.XUngrabKey(_display, code, modifiers | locks, X.XDefaultRootWindow(_display));
    }

    private unsafe void Do(Action action)
    {
        _work.Enqueue(action);
        byte one = 1;
        write(_wakeWrite, &one, 1);
    }

    private unsafe void Run()
    {
        // X11 has one error handler for the whole program and Avalonia's is in place already, so errors of others go there
        _handler = (nint display, ref X.Error error) =>
        {
            if (display == _ours) { _refused = true; return 0; }
            return _earlier == 0 ? 0 : Marshal.GetDelegateForFunctionPointer<X.ErrorHandler>(_earlier)(display, ref error);
        };
        _earlier = X.XSetErrorHandler(Marshal.GetFunctionPointerForDelegate(_handler));
        var waiting = stackalloc Poll[2];
        byte* rest = stackalloc byte[64];
        while (!_stop)
        {
            while (_work.TryDequeue(out var action)) action();
            while (X.XPending(_display) > 0)
            {
                X.KeyEvent e;
                X.XNextEvent(_display, &e);
                if (e.Type != KeyPress) continue;
                uint modifiers = e.State & (Shift | Control | Alt);
                foreach (var (key, was) in _taken) if (was.code == e.Code && was.modifiers == modifiers) { Pressed?.Invoke(key); break; }
            }
            waiting[0] = new Poll { File = X.XConnectionNumber(_display), Events = 1 };
            waiting[1] = new Poll { File = _wakeRead, Events = 1 };
            if (_work.IsEmpty) poll(waiting, 2, -1);
            read(_wakeRead, rest, 64);
        }
        X.XCloseDisplay(_display); // frees the shortcuts too
    }

    public void Dispose()
    {
        if (_thread == null)
        {
            foreach (var key in new[] { Hotkey.MuteMic, Hotkey.MuteSpeaker }) GnomeShortcut.Set(key, false);
            return;
        }
        _stop = true;
        Do(() => { });
        _thread.Join(500);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Poll { public int File; public short Events, Result; }
    [DllImport("libc")] private static extern unsafe int pipe2(int* ends, int flags);
    [DllImport("libc")] private static extern unsafe int poll(Poll* files, nuint count, int waitMs);
    [DllImport("libc")] private static extern unsafe nint read(int file, void* data, nuint bytes);
    [DllImport("libc")] private static extern unsafe nint write(int file, void* data, nuint bytes);
}

/// <summary>A shortcut in GNOME's own list, there while the app runs.</summary>
internal static class GnomeShortcut
{
    private const string Keys = "org.gnome.settings-daemon.plugins.media-keys";
    private const string Folder = "/org/gnome/settings-daemon/plugins/media-keys/custom-keybindings/phonedots-";
    private static readonly HashSet<Hotkey> Added = new();

    public static bool Set(Hotkey key, bool on)
    {
        // The volume keys change the volume of the output called PhoneDots by themselves, and the phones follow it
        if (key is not (Hotkey.MuteMic or Hotkey.MuteSpeaker)) return true;
        if (!on && !Added.Remove(key)) return true;
        string path = Folder + (key == Hotkey.MuteMic ? "mute/" : "mute-speaker/");
        if (Desktop.Ask("gsettings", "get", Keys, "custom-keybindings") is not { } list) return false;
        var paths = list.Split('\'').Where(part => part.StartsWith('/')).Where(p => p != path).ToList();
        if (on)
        {
            string binding = $"{Keys}.custom-keybinding:{path}";
            Desktop.Ask("gsettings", "set", binding, "name", key == Hotkey.MuteMic ? "Mute mic (PhoneDots)" : "Mute speaker (PhoneDots)");
            Desktop.Ask("gsettings", "set", binding, "command", // in the quotes that gsettings wants around text with quotes in it
                $"'\"{Session.Program}\" {(key == Hotkey.MuteMic ? "--mute" : "--mute-speaker")}'");
            Desktop.Ask("gsettings", "set", binding, "binding", key == Hotkey.MuteMic ? "<Control><Shift>m" : "<Control><Shift><Alt>m");
            paths.Add(path);
            Added.Add(key);
        }
        return Desktop.Ask("gsettings", "set", Keys, "custom-keybindings", "[" + string.Join(", ", paths.Select(p => $"'{p}'")) + "]") != null;
    }
}
