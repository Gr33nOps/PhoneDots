using System.Runtime.InteropServices;
using NAudio.Dsp;

namespace PhoneDots;

/// <summary>
/// Takes the PC's sound back out of the mic when the same phone is playing it, so callers don't hear themselves.
/// WebRTC's echo canceller does the removing. It only looks for echoes a fraction of a second old, and here the way
/// through the phone and back takes longer, so this class first finds that delay and hands the two over nearly in step.
/// </summary>
public sealed class EchoRemover : IDisposable
{
    private const int Rate = 48000, Frame = 480;
    private const int History = 1 << 18; // 5.4 s of PC sound
    private const int Low = 6;           // the search runs at 8 kHz
    private const int Window = 1 << 15;  // 4 s at 8 kHz
    private const int MostDelay = 12000; // 1.5 s at 8 kHz
    private const int Lead = Rate * 60 / 1000; // the canceller gets the PC sound this much before its echo
    private const float Audible = 0.0006f;

    private const string Library = "webrtc-apm";
    [DllImport(Library)] private static extern nint webrtc_apm_create();
    [DllImport(Library)] private static extern void webrtc_apm_destroy(nint apm);
    [DllImport(Library)] private static extern nint webrtc_apm_config_create();
    [DllImport(Library)] private static extern void webrtc_apm_config_destroy(nint config);
    [DllImport(Library)] private static extern void webrtc_apm_config_set_echo_canceller(nint config, int enabled, int mobile);
    [DllImport(Library)] private static extern int webrtc_apm_apply_config(nint apm, nint config);
    [DllImport(Library)] private static extern nint webrtc_apm_stream_config_create(int rate, nuint channels);
    [DllImport(Library)] private static extern void webrtc_apm_stream_config_destroy(nint config);
    [DllImport(Library)] private static extern int webrtc_apm_initialize(nint apm);
    [DllImport(Library)] private static extern unsafe int webrtc_apm_process_stream(nint apm, float** source, nint input, nint output, float** result);
    [DllImport(Library)] private static extern unsafe int webrtc_apm_analyze_reverse_stream(nint apm, float** data, nint config);
    [DllImport(Library)] private static extern void webrtc_apm_set_stream_delay_ms(nint apm, int delay);

    private readonly nint _apm, _stream;
    private readonly object _sync = new(); // the canceller, against being freed in use
    private bool _disposed;

    // Both kept as endless streams counted in samples. Their clocks and starting points differ;
    // "offset" is how far to look back in the PC's sound for what the mic hears now.
    private readonly float[] _far = new float[History];
    private long _farCount, _nearCount;
    private readonly float[] _nearLow = new float[Window];
    private long _nearLowCount;
    private float _lowSum;
    private int _lowFill;
    private long _offset;
    private volatile bool _found;
    private long _lastSearch;
    private bool _searching;
    private readonly double[] _evidence = new double[MostDelay];
    private long _evidenceBase; // offset that the first entry stands for
    private int _agreeing;
    private readonly float[] _reference = new float[Frame];

    /// <summary>How long the PC's sound takes through the phone and back, once it has been heard.</summary>
    public int? DelayMs { get; private set; }

    public EchoRemover()
    {
        _apm = webrtc_apm_create();
        nint config = webrtc_apm_config_create();
        webrtc_apm_config_set_echo_canceller(config, 1, 0);
        int error = webrtc_apm_apply_config(_apm, config);
        webrtc_apm_config_destroy(config);
        if (error == 0) error = webrtc_apm_initialize(_apm);
        if (error != 0) throw new InvalidOperationException($"Echo canceller error {error}");
        _stream = webrtc_apm_stream_config_create(Rate, 1);
    }

    /// <summary>The PC's sound as it leaves for the phone, silence included.</summary>
    public void Played(ReadOnlySpan<float> stereo)
    {
        lock (_far)
        {
            for (int i = 0; i + 1 < stereo.Length; i += 2) _far[_farCount++ & (History - 1)] = (stereo[i] + stereo[i + 1]) * 0.5f;
        }
    }

    /// <summary>Removes the echo from 10 ms of mic sound.</summary>
    public unsafe void Process(Span<float> mono)
    {
        lock (_sync)
        {
            if (_disposed) return;
            foreach (float x in mono)
            {
                _lowSum += x;
                if (++_lowFill < Low) continue;
                lock (_nearLow) _nearLow[_nearLowCount++ & (Window - 1)] = _lowSum / Low;
                _lowSum = 0;
                _lowFill = 0;
            }

            lock (_far)
            {
                long from = _nearCount - _offset + (_found ? Lead : 0);
                for (int i = 0; i < Frame; i++)
                {
                    long at = from + i;
                    _reference[i] = _found && at >= 0 && at < _farCount && at > _farCount - History ? _far[at & (History - 1)] : 0;
                }
            }
            _nearCount += Frame;

            fixed (float* near = mono, far = _reference)
            {
                float* n = near, f = far;
                webrtc_apm_analyze_reverse_stream(_apm, &f, _stream);
                webrtc_apm_set_stream_delay_ms(_apm, Lead * 1000 / Rate);
                webrtc_apm_process_stream(_apm, &n, _stream, _stream, &n);
            }

            if (!_searching && _nearCount - _lastSearch > (_found ? 3 : 1) * Rate && _nearLowCount > Window / 2)
            {
                _lastSearch = _nearCount;
                _searching = true;
                Task.Run(Search);
            }
        }
    }

    /// <summary>Compares the last four seconds of the mic with the PC's sound at every possible delay.</summary>
    private void Search()
    {
        try
        {
            var near = new Complex[Window * 2];
            var far = new Complex[Window * 2];
            long nearEnd, farEnd;
            lock (_nearLow)
            {
                nearEnd = _nearLowCount;
                for (int i = 0; i < Window; i++)
                {
                    long at = nearEnd - Window + i;
                    if (at >= 0) near[i].X = _nearLow[at & (Window - 1)];
                }
            }
            float loudest = 0;
            lock (_far)
            {
                farEnd = _farCount / Low;
                int kept = Math.Min(Window + MostDelay / 4, History / Low - 1000);
                for (int i = 0; i < kept; i++)
                {
                    long at = (farEnd - kept + i) * Low;
                    if (at < 0 || at < _farCount - History + Low) continue;
                    float sum = 0;
                    for (int k = 0; k < Low; k++) sum += _far[(at + k) & (History - 1)];
                    far[i].X = sum / Low;
                    loudest = Math.Max(loudest, Math.Abs(far[i].X));
                }
                // Position i in "far" is sample farEnd - kept + i; in "near" it is nearEnd - Window + i
                farEnd -= kept;
            }
            nearEnd -= Window;
            if (loudest < Audible) return;

            int log = (int)Math.Log2(near.Length);
            FastFourierTransform.FFT(true, log, near);
            FastFourierTransform.FFT(true, log, far);
            int size = near.Length;
            for (int i = 0; i < size; i++)
            {
                float hz = (i <= size / 2 ? i : size - i) * 8000f / size;
                float x = near[i].X * far[i].X + near[i].Y * far[i].Y, y = near[i].Y * far[i].X - near[i].X * far[i].Y;
                float weight = hz is < 250 or > 3500 ? 0 : 1 / (MathF.Sqrt(x * x + y * y) + 1e-12f);
                near[i].X = x * weight;
                near[i].Y = y * weight;
            }
            FastFourierTransform.FFT(false, log, near);

            // Lag k: the mic at i matches the PC at i - k. As stream offset: (nearEnd + i) - (farEnd + i - k)
            long shift = nearEnd - farEnd;
            long newestFar = Interlocked.Read(ref _farCount) / Low, newestNear = nearEnd + Window;
            long smallest = newestNear - newestFar; // an echo can't come before its sound
            double spread = 0;
            for (int i = 0; i < size; i++) spread += near[i].X * near[i].X;
            spread = Math.Sqrt(spread / size) + 1e-12;

            long moved = smallest - _evidenceBase;
            var before = (double[])_evidence.Clone();
            double best = 0;
            int bestAt = 0;
            for (int d = 0; d < MostDelay; d++)
            {
                long lag = smallest + d - shift;
                double now = Math.Abs(lag) < size / 2 ? Math.Abs(near[(int)((lag + size) % size)].X) / spread : 0;
                long old = d + moved;
                // Seen a few samples to either side last time counts too, as the clocks drift
                double past = 0;
                for (long o = old - 3; o <= old + 3; o++) if (o >= 0 && o < MostDelay) past = Math.Max(past, before[o]);
                _evidence[d] = past * 0.55 + (now > 4 ? now : 0);
                if (_evidence[d] > best) { best = _evidence[d]; bestAt = d; }
            }
            _evidenceBase = smallest;
            Best = best;
            if (best < 17) return; // chance alone reaches about 11

            long offset = (smallest + bestAt) * Low;
            if (_found && Math.Abs(offset - _offset) < Rate * 25 / 1000) { _agreeing = 0; return; }
            if (_found && ++_agreeing < 2) return; // one odd result must not disturb what works
            _agreeing = 0;
            _offset = offset;
            _found = true;
            DelayMs = bestAt / 8;
            Log.Write($"The phone hears itself after {DelayMs} ms, removing that echo");
        }
        catch (Exception ex) { Log.Write($"Echo search: {ex.Message}"); }
        finally { _searching = false; }
    }

    internal double Best { get; private set; }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            webrtc_apm_stream_config_destroy(_stream);
            webrtc_apm_destroy(_apm);
        }
    }
}
