using System.Diagnostics;

namespace PhoneDots;

/// <summary>
/// Decides which way the PC's sound takes to the phones.
///
/// Usually it is simply overheard at the default output, and nothing on the PC changes. A silent output of this
/// app's own steps in when the phones should play instead of the PC, when only one program should be heard, or
/// when the user listens to their own mic, which must not reach the phone that is picking it up.
/// </summary>
internal static class Route
{
    private static readonly object Sync = new();
    private static readonly System.Threading.Timer Soon = new(_ => Apply());
    private static bool _phoneOnly, _listening, _capturing;
    private static string _program = "";
    private static string? _speaker, _loop, _listen, _loopTo, _listenTo; // modules, and where the two loops lead
    private static string _real = "";    // the output the user has chosen
    private static bool _tookDefault, _mutedReal;
    private static Process? _events;

    /// <summary>What to record to hear the PC. Changes while running.</summary>
    public static volatile string Source = "";

    /// <summary>The output the user hears, for this app's own sounds.</summary>
    public static string? Real
    {
        get
        {
            string now = _real.Length > 0 ? _real : Pulse.DefaultSink;
            return now.Length == 0 || now.StartsWith(Pulse.Prefix) ? null : now;
        }
    }

    public static bool Listening => _listen != null;

    public static void SetPhoneOnly(bool value) { if (_phoneOnly != value) { _phoneOnly = value; Later(); } }

    public static void SetListening(bool value)
    {
        _listening = value;
        Apply();
    }

    /// <param name="program">Its name, "" for everything, or null when nothing is recorded any more.</param>
    public static void SetCapture(string? program)
    {
        (_capturing, _program) = (program != null, program ?? "");
        Apply();
    }

    private static void Later() => Soon.Change(120, Timeout.Infinite);

    /// <summary>Puts everything back, for the end of the app.</summary>
    public static void End()
    {
        (_phoneOnly, _listening, _capturing) = (false, false, false);
        Apply();
    }

    /// <summary>Brings the sound server in line with what is wanted. Does nothing where it already is.</summary>
    private static void Apply()
    {
        lock (Sync)
        {
            try
            {
                bool own = _capturing && (_phoneOnly || _listening || _program.Length > 0);
                bool all = own && _program.Length == 0;
                Watch(_capturing || _listening);

                string now = Pulse.DefaultSink;
                if (now.Length > 0 && now != Pulse.Speaker) _real = now; // also when a headset was plugged in meanwhile

                if (own && _speaker == null)
                    _speaker = Pulse.Load("module-null-sink", $"sink_name={Pulse.Speaker}", "rate=48000", "channels=2", "sink_properties=device.description=PhoneDots");

                if (all && now != Pulse.Speaker)
                {
                    Pulse.Ask("set-default-sink", Pulse.Speaker);
                    _tookDefault = true;
                }
                else if (!all && _tookDefault)
                {
                    if (_real.Length > 0) Pulse.Ask("set-default-sink", _real);
                    _tookDefault = false;
                }

                if (_speaker != null) MoveStreams(own, all);

                // The PC keeps playing as well, unless only the phones should
                Loop(ref _loop, ref _loopTo, own && !_phoneOnly && _real.Length > 0 ? _real : null, Pulse.Speaker + ".monitor", 40);
                Loop(ref _listen, ref _listenTo, _listening && _real.Length > 0 ? _real : null, Pulse.Mic, 20);

                bool mute = own && !all && _phoneOnly;
                if (mute != _mutedReal && _real.Length > 0)
                {
                    Pulse.Ask("set-sink-mute", _real, mute ? "1" : "0");
                    _mutedReal = mute;
                }

                if (!own && _speaker != null)
                {
                    Pulse.Unload(_speaker);
                    _speaker = null;
                }
                Source = own ? Pulse.Speaker + ".monitor" : _real.Length > 0 ? _real + ".monitor" : "@DEFAULT_MONITOR@";
            }
            catch (Exception ex) { Log.Write($"Sound route: {ex.Message}"); }
        }
    }

    private static void MoveStreams(bool own, bool all)
    {
        if (Pulse.IndexOf(Pulse.Speaker) is not { } speaker) return;
        foreach (var stream in Pulse.Streams())
        {
            bool wanted = own && (all || stream.Name == _program);
            if (wanted && stream.Sink != speaker) Pulse.Ask("move-sink-input", stream.Index, Pulse.Speaker);
            else if (!wanted && stream.Sink == speaker && _real.Length > 0) Pulse.Ask("move-sink-input", stream.Index, _real);
        }
    }

    private static void Loop(ref string? module, ref string? leadsTo, string? sink, string source, int latency)
    {
        if (leadsTo == sink) return;
        Pulse.Unload(module);
        module = sink == null ? null : Pulse.Load("module-loopback", $"source={source}", $"sink={sink}", $"latency_msec={latency}",
            "source_dont_move=true", $"sink_input_properties={Pulse.OwnMark}=1", $"source_output_properties={Pulse.OwnMark}=1");
        leadsTo = module == null ? null : sink;
    }

    /// <summary>Looks again whenever a program starts to play or another output is chosen. Costs nothing in between.</summary>
    private static void Watch(bool on)
    {
        if (on == (_events != null)) return;
        if (!on)
        {
            try { _events!.Kill(); } catch { }
            _events!.Dispose();
            _events = null;
            return;
        }
        var start = new ProcessStartInfo("pactl", "subscribe") { RedirectStandardOutput = true, UseShellExecute = false };
        start.Environment["LC_ALL"] = "C.UTF-8";
        _events = Process.Start(start);
        if (_events == null) return;
        _events.OutputDataReceived += (_, e) =>
        {
            if (e.Data is { } line && (line.Contains("'new' on sink-input") || line.Contains("on server") || line.Contains("'remove' on sink "))) Later();
        };
        _events.BeginOutputReadLine();
    }
}
