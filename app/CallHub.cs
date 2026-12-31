using System.Diagnostics;

namespace PhoneDots;

/// <summary>Something that hands out sound in pieces of 20 ms to the phones that join it.</summary>
internal interface IPieces { void Add(PhoneSpeaker phone); }

/// <summary>
/// Hands the finished voice, exactly as it goes into the cable, to the phones that use it as their microphone.
/// While no mic is on they get silence, never their own microphone.
/// </summary>
public sealed class CallHub : IPieces
{
    private const int PieceFrames = 960, PieceMs = 20;
    private const int VoiceGoneMs = 200;

    private readonly object _sync = new();
    private readonly float[] _piece = new float[PieceFrames * 2];
    private volatile PhoneSpeaker[] _phones = Array.Empty<PhoneSpeaker>();
    private int _filled;
    private long _heardAt, _lastVoice = long.MinValue / 2;
    private bool _filling;

    void IPieces.Add(PhoneSpeaker phone)
    {
        lock (_sync)
        {
            _phones = _phones.Append(phone).ToArray();
            if (_filling) return;
            _filling = true;
            new Thread(FillWithSilence) { IsBackground = true, Name = "Call silence" }.Start();
        }
    }

    public void Remove(PhoneSpeaker phone)
    {
        lock (_sync) _phones = _phones.Where(p => p != phone).ToArray();
    }

    /// <summary>Takes finished voice as interleaved stereo, on the mixer's thread.</summary>
    public void Voice(float[] stereo)
    {
        if (_phones.Length == 0) return;
        lock (_sync)
        {
            _lastVoice = Environment.TickCount64;
            for (int at = 0; at < stereo.Length;)
            {
                int count = Math.Min(stereo.Length - at, _piece.Length - _filled);
                stereo.AsSpan(at, count).CopyTo(_piece.AsSpan(_filled));
                at += count;
                _filled += count;
                if (_filled == _piece.Length) Share();
            }
        }
    }

    private void FillWithSilence()
    {
        var clock = Stopwatch.StartNew();
        long made = 0;
        while (true)
        {
            Thread.Sleep(PieceMs / 2);
            lock (_sync)
            {
                if (_phones.Length == 0) { _filling = false; return; }
                long due = clock.ElapsedMilliseconds / PieceMs;
                if (Environment.TickCount64 - _lastVoice < VoiceGoneMs || due - made > 10) { made = due; continue; }
                for (; made < due; made++)
                {
                    Array.Clear(_piece, _filled, _piece.Length - _filled);
                    Share();
                }
            }
        }
    }

    private void Share()
    {
        _filled = 0;
        long now = SpeakerHub.Now, expected = _heardAt + PieceMs * 1000;
        _heardAt = Math.Abs(now - expected) > 60_000 ? now : expected + (now - expected) / 64;
        float peak = 0;
        foreach (float sample in _piece) peak = Math.Max(peak, Math.Abs(sample));
        foreach (var phone in _phones) phone.Offer(_piece, _heardAt, peak);
    }
}
