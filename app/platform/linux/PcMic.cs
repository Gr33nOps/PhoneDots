namespace PhoneDots;

/// <summary>Hears one of the PC's own microphones.</summary>
public sealed class PcMic : IDisposable
{
    private readonly Thread _thread;
    private volatile bool _stop;

    /// <summary>10 ms of mono at a time, on the capture thread. The array is reused.</summary>
    /// <param name="name">Which one, or empty for the usual one.</param>
    public PcMic(string name, Action<float[]> heard, Action<Exception> failed)
    {
        _thread = new Thread(() =>
        {
            try
            {
                string? source = name.Length > 0 ? name : Names().Find(n => n == Pulse.DefaultSource) ?? Names().FirstOrDefault();
                if (source == null) throw new IOException("This PC has no microphone");
                using var line = new Pulse.Line(true, source, "PC mic", 10, channels: 1);
                var chunk = new float[CableMixer.ChunkFrames];
                while (!_stop)
                {
                    line.Read(chunk);
                    if (!_stop) heard(chunk);
                }
            }
            catch (Exception ex) { if (!_stop) failed(ex); }
        }) { IsBackground = true, Name = "PC mic", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    public static List<string> Names() => (Pulse.Ask("list", "short", "sources") ?? "").Split('\n')
        .Select(l => l.Split('\t')).Where(p => p.Length > 1 && !p[1].EndsWith(".monitor") && !p[1].StartsWith(Pulse.Prefix) && p[1] != Pulse.Mic)
        .Select(p => p[1]).ToList();

    public void Dispose()
    {
        _stop = true;
        if (Thread.CurrentThread != _thread) _thread.Join(1000);
    }
}

/// <summary>Plays on the output the user hears. Writing waits until there is room.</summary>
internal sealed class PcLine(string what) : IDisposable
{
    private readonly string? _output = Route.Real;
    private readonly Pulse.Line _line = new(false, Route.Real, what, 40);
    private long _looked = Environment.TickCount64;
    private bool _current = true;

    /// <summary>False once another output has been chosen.</summary>
    public bool IsCurrent
    {
        get
        {
            if (Environment.TickCount64 - _looked < 2000) return _current;
            _looked = Environment.TickCount64;
            return _current = Route.Real == _output;
        }
    }

    public void Write(float[] stereo) => _line.Write<float>(stereo);
    public void Dispose() => _line.Dispose();
}
