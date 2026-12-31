using System.Diagnostics;

namespace PhoneDots;

/// <summary>
/// Hears the PC's sound once and hands it to every connected phone in pieces of 20 ms, each marked with the
/// moment the PC heard it. It also decides how far behind the PC the phones play, so that they all do so together.
/// </summary>
public sealed class SpeakerHub : IDisposable, IPieces
{
    private const int PieceFrames = 960;
    private const int ShorterAfterMs = 20_000; // calm needed before the common delay goes down

    private readonly SoundShaper _shaper = new();
    private readonly object _sync = new();
    private volatile PhoneSpeaker[] _phones = Array.Empty<PhoneSpeaker>();
    private PcSound? _sound;
    private uint _program;
    private readonly float[] _piece = new float[PieceFrames * 2];
    private int _filled;
    private long _heardAt;
    private volatile float _peak;
    private float[]? _extra; // a test sound being mixed in
    private int _extraAt;
    private long _lowerSince;

    /// <summary>The PC's clock in microseconds.</summary>
    internal static long Now => (long)(Stopwatch.GetTimestamp() * (1_000_000.0 / Stopwatch.Frequency));

    /// <summary>Raised on a worker thread when Windows stops sharing the PC's sound.</summary>
    public event Action<string>? Failed;

    /// <summary>Gets each 20 ms of stereo that is sent, on the sound thread. The array is reused.</summary>
    public Action<float[]>? Tap { get; set; }

    public volatile bool Muted;
    public SoundMode Mode { get => _shaper.Mode; set => _shaper.Mode = value; }
    public float Peak => _phones.Length == 0 ? 0 : _peak;

    /// <summary>How far behind the PC all phones play, or 0 while there is only one.</summary>
    public int TogetherMs { get; private set; }

    /// <summary>The only program to play, or 0 for everything.</summary>
    public void Listen(uint program)
    {
        lock (_sync)
        {
            if (_program == program) return;
            _program = program;
            if (_sound == null) return;
            _sound.Dispose();
            _sound = Open();
        }
    }

    private PcSound Open()
    {
        PcSound? opened = null;
        return opened = new PcSound(_program, Heard, ex =>
        {
            Log.Write($"PC sound: {ex}");
            Task.Run(() =>
            {
                lock (_sync)
                {
                    if (_sound != opened) return;
                    _sound = null; // the next phone that joins tries again
                }
                Failed?.Invoke("Lost the PC's sound");
            });
        });
    }

    void IPieces.Add(PhoneSpeaker phone)
    {
        lock (_sync)
        {
            _phones = _phones.Append(phone).ToArray();
            _sound ??= Open();
        }
    }

    public void Remove(PhoneSpeaker phone)
    {
        PcSound? unused = null;
        lock (_sync)
        {
            _phones = _phones.Where(p => p != phone).ToArray();
            if (_phones.Length == 0) (unused, _sound) = (_sound, null);
        }
        unused?.Dispose();
        KeepTogether();
    }

    /// <summary>Mixes in a short sound, so the phones can be heard without playing anything on the PC.</summary>
    public void Play(float[] stereo)
    {
        _extraAt = 0;
        _extra = stereo;
    }

    /// <summary>
    /// Every phone says how much delay it needs to play without gaps. The slowest one decides for all.
    /// Called with each report; goes up at once and down only after a calm while, because each change is audible.
    /// </summary>
    public void KeepTogether()
    {
        lock (_sync)
        {
            var phones = _phones;
            if (phones.Length < 2)
            {
                TogetherMs = 0;
                foreach (var phone in phones) phone.TogetherMs = 0;
                return;
            }
            int needed = 0;
            foreach (var phone in phones) needed = Math.Max(needed, phone.Latest?.NeedMs ?? 0);
            if (needed <= 0) return;
            int wanted = Math.Min(1500, (needed + 19) / 20 * 20);
            if (TogetherMs == 0 || wanted > TogetherMs) TogetherMs = wanted;
            else if (wanted < TogetherMs - 40)
            {
                if (_lowerSince == 0) _lowerSince = Environment.TickCount64;
                else if (Environment.TickCount64 - _lowerSince > ShorterAfterMs)
                {
                    TogetherMs = wanted + 20;
                    _lowerSince = 0;
                }
            }
            if (wanted >= TogetherMs - 40) _lowerSince = 0;
            foreach (var phone in phones) phone.TogetherMs = TogetherMs;
        }
    }

    private void Heard(ReadOnlySpan<float> stereo)
    {
        while (stereo.Length > 0)
        {
            int count = Math.Min(stereo.Length, _piece.Length - _filled);
            stereo[..count].CopyTo(_piece.AsSpan(_filled));
            _filled += count;
            stereo = stereo[count..];
            if (_filled < _piece.Length) continue;
            _filled = 0;
            Share();
        }
    }

    private void Share()
    {
        // Windows hands the sound over unevenly, but it was made at a steady pace
        long now = Now, expected = _heardAt + PieceFrames * 1_000_000L / PcSound.SampleRate;
        _heardAt = Math.Abs(now - expected) > 60_000 ? now : expected + (now - expected) / 64;

        _shaper.Process(_piece);
        if (Muted) Array.Clear(_piece);
        if (_extra is { } extra)
        {
            int count = Math.Min(_piece.Length, extra.Length - _extraAt);
            for (int i = 0; i < count; i++) _piece[i] = Math.Clamp(_piece[i] + extra[_extraAt + i], -1, 1);
            _extraAt += count;
            if (_extraAt >= extra.Length) _extra = null;
        }

        float peak = 0;
        foreach (float sample in _piece) peak = Math.Max(peak, Math.Abs(sample));
        _peak = peak;
        Tap?.Invoke(_piece);
        foreach (var phone in _phones) phone.Offer(_piece, _heardAt, peak);
    }

    public void Dispose()
    {
        PcSound? sound;
        lock (_sync)
        {
            (sound, _sound) = (_sound, null);
            _phones = Array.Empty<PhoneSpeaker>();
        }
        sound?.Dispose();
    }
}
