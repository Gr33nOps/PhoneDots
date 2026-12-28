using System.Collections.Concurrent;

namespace PhoneDots;

/// <summary>Hears what the PC is playing: everything, or one program only. <see cref="Route"/> decides where that is.</summary>
public sealed class PcSound : IDisposable
{
    public const int SampleRate = 48000;
    private const int Piece = SampleRate / 100 * 2; // 10 ms
    private static readonly ConcurrentDictionary<uint, string> Known = new();
    private readonly Thread _thread;
    private readonly string _program;
    private volatile bool _stop;

    /// <summary>Stereo samples as they come, on the capture thread. Silence arrives as zeros.</summary>
    public delegate void Heard(ReadOnlySpan<float> stereo);

    private readonly Heard _heard;
    private readonly Action<Exception> _failed;

    /// <param name="process">The only program to listen to, or 0 for all of them.</param>
    public PcSound(uint process, Heard heard, Action<Exception> failed)
    {
        _program = process == 0 ? "" : Known.GetValueOrDefault(process, "");
        _heard = heard;
        _failed = failed;
        _thread = new Thread(Run) { IsBackground = true, Name = "PC sound", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    private void Run()
    {
        var samples = new float[Piece];
        int failures = 0;
        Route.SetCapture(_program);
        while (!_stop)
        {
            try
            {
                string source = Route.Source;
                using var line = new Pulse.Line(true, source, "PC sound", 10);
                while (!_stop && source == Route.Source) // another output was chosen
                {
                    line.Read(samples);
                    failures = 0;
                    if (!_stop) _heard(samples);
                }
            }
            catch (Exception ex)
            {
                if (_stop) return;
                if (++failures < 8) { Thread.Sleep(100 * failures); continue; } // outputs come and go
                _failed(ex);
                return;
            }
        }
    }

    public void Dispose()
    {
        _stop = true;
        if (Thread.CurrentThread != _thread) _thread.Join(500);
        Route.SetCapture(null);
    }

    // ---- Programs, which are known by name: a program has many processes and streams here ----

    public static List<(uint id, string name, string label)> Programs() => Pulse.Streams().Select(s => s.Name).Distinct().Order(StringComparer.OrdinalIgnoreCase)
        .Select(name => (Id(name), name, name)).ToList();

    /// <summary>Always finds it: a program that is silent now is heard as soon as it plays.</summary>
    public static uint? FindProgram(string name) => Id(name);
    public static bool IsOpen(uint id) => true;

    private static uint Id(string name)
    {
        uint hash = 2166136261;
        foreach (char c in name) hash = (hash ^ c) * 16777619;
        hash |= 1; // 0 means everything
        Known[hash] = name;
        return hash;
    }
}
