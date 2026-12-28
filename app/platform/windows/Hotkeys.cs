using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace PhoneDots;

/// <summary>Takes shortcuts from Windows on a small thread of its own, so they don't depend on any window.</summary>
internal sealed class Hotkeys : IDisposable
{
    private const uint Alt = 1, Control = 2, Shift = 4, NoRepeat = 0x4000, KeyM = 0x4D;
    private const uint HotkeyMessage = 0x0312, Work = 0x8001, Quit = 0x0012;

    private readonly ConcurrentQueue<Action> _work = new();
    private readonly uint _thread;

    /// <summary>Raised on that thread.</summary>
    public event Action<Hotkey>? Pressed;

    public Hotkeys()
    {
        var ready = new TaskCompletionSource<uint>();
        new Thread(() =>
        {
            PeekMessage(out _, 0, 0, 0, 0); // creates the message queue
            ready.SetResult(GetCurrentThreadId());
            while (GetMessage(out var message, 0, 0, 0) > 0)
            {
                if (message.Id == HotkeyMessage) Pressed?.Invoke((Hotkey)message.Wide);
                else if (message.Id == Work) while (_work.TryDequeue(out var action)) action();
            }
        }) { IsBackground = true, Name = "Hotkeys" }.Start();
        _thread = ready.Task.Result;
    }

    /// <summary>False when another program has it.</summary>
    public bool Take(Hotkey key)
    {
        var (modifiers, code) = key switch
        {
            Hotkey.MuteMic => (Control | Shift | NoRepeat, KeyM),
            Hotkey.MuteSpeaker => (Control | Shift | Alt | NoRepeat, KeyM),
            Hotkey.VolumeUp => (0u, 0xAFu),
            Hotkey.VolumeDown => (0u, 0xAEu),
            _ => (0u, 0xADu)
        };
        var taken = new TaskCompletionSource<bool>();
        Do(() => taken.SetResult(RegisterHotKey(0, (int)key, modifiers, code)));
        return taken.Task.Wait(1000) && taken.Task.Result;
    }

    public void Release(Hotkey key) => Do(() => UnregisterHotKey(0, (int)key));

    private void Do(Action action)
    {
        _work.Enqueue(action);
        PostThreadMessage(_thread, Work, 0, 0);
    }

    public void Dispose() => PostThreadMessage(_thread, Quit, 0, 0); // Windows frees the shortcuts with the thread

    [StructLayout(LayoutKind.Sequential)] private struct Message { public nint Window; public uint Id; public nint Wide, Long; public uint Time; public int X, Y; }
    [DllImport("user32.dll")] private static extern int GetMessage(out Message message, nint window, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out Message message, nint window, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint id, nint wide, nint lng);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint window, int id);
}
