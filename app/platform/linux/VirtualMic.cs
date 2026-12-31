using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PhoneDots;

/// <summary>The way a phone's sound gets from scrcpy into this app: a named pipe that holds about 10 ms.</summary>
internal sealed class PhonePipe : IDisposable
{
    private const int ReadOnly = 0, NonBlocking = 0x800, CloseOnExec = 0x80000, SetPipeSize = 1031;
    private const short In = 1;
    private readonly int _file;

    public string Path { get; } = System.IO.Path.Combine(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } own ? own : System.IO.Path.GetTempPath(),
        $"phonedots-{Environment.ProcessId}-{Guid.NewGuid():N}");

    public PhonePipe()
    {
        if (mkfifo(Path, 0x180) != 0) throw new IOException($"Can't make a pipe: {Marshal.GetLastPInvokeErrorMessage()}"); // for this user only
        _file = open(Path, ReadOnly | NonBlocking | CloseOnExec);
        if (_file < 0) throw new IOException($"Can't open the pipe: {Marshal.GetLastPInvokeErrorMessage()}");
        fcntl(_file, SetPipeSize, 4096); // the smallest there is, so scrcpy feels the back-pressure
    }

    public void WaitForPhone(CancellationToken cancel) => Wait(cancel);

    /// <summary>0 at the end, like any stream.</summary>
    public unsafe int Read(Memory<byte> buffer, CancellationToken cancel)
    {
        if (!Wait(cancel)) return 0;
        fixed (byte* data = buffer.Span) return (int)Math.Max(0, read(_file, data, (nuint)buffer.Length));
    }

    /// <summary>True when there is sound, false when scrcpy has gone.</summary>
    private bool Wait(CancellationToken cancel)
    {
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var file = new Poll { File = _file, Events = In };
            if (poll(ref file, 1, 100) <= 0) continue;
            return (file.Result & In) != 0;
        }
    }

    public void Dispose()
    {
        close(_file);
        try { File.Delete(Path); } catch { }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Poll { public int File; public short Events, Result; }
    [DllImport("libc", SetLastError = true)] private static extern int mkfifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);
    [DllImport("libc", SetLastError = true)] private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc")] private static extern int fcntl(int file, int command, int value);
    [DllImport("libc")] private static extern int poll(ref Poll files, nuint count, int waitMs);
    [DllImport("libc")] private static extern unsafe nint read(int file, void* data, nuint bytes);
    [DllImport("libc")] private static extern int close(int file);
}

/// <summary>
/// The microphone that other programs see. It is made in the sound server while the app runs: what goes into a
/// silent output comes out of a source called PhoneDots. No driver is needed.
/// </summary>
internal sealed class VirtualMic : IDisposable
{
    public const string Name = "PhoneDots";
    private static string? _cable, _mic; // modules, where there is no PipeWire
    private static Process? _loop;       // PipeWire's own tool, where there is
    private static string _before = "";
    private readonly Pulse.Line _line;

    /// <summary>False where the sound server can't be reached.</summary>
    public static bool Exists => Pulse.Installed && IsThere;

    public static void Start()
    {
        if (!Pulse.Installed) return;
        Pulse.CleanUp();
        _before = Pulse.DefaultSource;
        if (Pulse.IsPipeWire && StartLoop()) return;
        // PulseAudio needs a recording stream between the two, which some desktops show as a mic in use
        _cable = Pulse.Load("module-null-sink", $"sink_name={Pulse.Cable}", "rate=48000", "channels=2", "sink_properties=device.description=PhoneDots-cable");
        _mic = Pulse.Load("module-remap-source", $"source_name={Pulse.Mic}", $"master={Pulse.Cable}.monitor", "source_properties=device.description=PhoneDots");
    }

    /// <summary>One small process that is an output on one side and a microphone on the other, and rests while nobody listens.</summary>
    private static bool StartLoop()
    {
        try
        {
            var start = new ProcessStartInfo(Pulse.Loopback) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (string argument in new[]
            {
                "--name", Pulse.Prefix + "loop", "--latency", "20", "--channels", "2",
                "--capture-props", $"{{ media.class=Audio/Sink node.name={Pulse.Cable} node.description=\"PhoneDots cable\" priority.session=1 priority.driver=1 }}",
                "--playback-props", $"{{ media.class=Audio/Source node.name={Pulse.Mic} node.description=\"PhoneDots\" priority.session=1 priority.driver=1 }}"
            }) start.ArgumentList.Add(argument);
            _loop = Process.Start(start)!;
            _loop.BeginErrorReadLine();
            _loop.BeginOutputReadLine();
            for (int i = 0; i < 30 && !_loop.HasExited; i++)
            {
                if (IsThere) return true;
                Thread.Sleep(50);
            }
        }
        catch (Exception ex) { Log.Write($"PipeWire loopback: {ex.Message}"); }
        EndLoop();
        return false;
    }

    private static void EndLoop()
    {
        try { _loop?.Kill(); _loop?.WaitForExit(500); } catch { }
        _loop?.Dispose();
        _loop = null;
    }

    private static bool IsThere => Pulse.Ask("list", "short", "sources")?.Contains(Pulse.Mic) == true;

    public static void Stop()
    {
        Route.End();
        if (_before.Length > 0 && Pulse.DefaultSource == Pulse.Mic) Pulse.Ask("set-default-source", _before);
        EndLoop();
        Pulse.Unload(_mic);
        Pulse.Unload(_cable);
        (_mic, _cable) = (null, null);
    }

    /// <summary>Makes it the default microphone. Returns what went wrong, or null.</summary>
    public static Task<string?> PrepareAsync(bool makeDefault = true) => Task.Run(() =>
    {
        if (!Pulse.Installed) return "Install pulseaudio-utils first";
        if (!IsThere) Start(); // the sound server was restarted
        if (!IsThere) return "The sound server doesn't answer";
        Pulse.Ask("set-sink-volume", Pulse.Cable, "100%");
        Pulse.Ask("set-sink-mute", Pulse.Cable, "0");
        Pulse.Ask("set-source-volume", Pulse.Mic, "100%");
        Pulse.Ask("set-source-mute", Pulse.Mic, "0");
        if (makeDefault) Pulse.Ask("set-default-source", Pulse.Mic);
        return (string?)null;
    });

    /// <summary>True when the PC's sound goes into the mic, so callers hear it.</summary>
    public static bool HearsPc => Pulse.DefaultSink == Pulse.Cable;
    public static bool HearsCalls => false; // Linux has one output for everything

    public VirtualMic() => _line = new Pulse.Line(false, Pulse.Cable, "Phone", 30);

    /// <summary>Writing waits for room by itself, which is what sets the pace.</summary>
    public bool HasRoom => true;
    public void Write(float[] stereo) => _line.Write<float>(stereo);
    public void Dispose() => _line.Dispose();
}
