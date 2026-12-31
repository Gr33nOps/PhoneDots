using Concentus;

namespace PhoneDots;

/// <summary>
/// Plays the sound of a phone's apps on this PC. Pieces of 20 ms arrive unevenly and now and then not at all,
/// so a little is kept waiting, and the speed is nudged to follow the phone's clock.
/// </summary>
public sealed class CallPlayer : IDisposable
{
    private const int PieceFrames = 960, Block = 480, Longest = 25; // pieces waiting at most: 500 ms

    private readonly SortedDictionary<int, byte[]> _waiting = new();
    private readonly IOpusDecoder _decoder;
    private readonly Action<float[]>? _played;
    private volatile bool _stop;
    private int _next, _target;
    private readonly int _least;
    private long _lastArrival, _emptySince;

    /// <summary>How many times it ran out while the phone was still sending.</summary>
    public int Gaps { get; private set; }

    /// <param name="played">Gets each 20 ms of stereo that is played, silence included, for removing its echo.</param>
    public CallPlayer(bool wireless, Action<float[]>? played = null)
    {
        _target = _least = wireless ? 5 : 3;
        _played = played;
        OpusCodecFactory.AttemptToUseNativeLibrary = false;
        _decoder = OpusCodecFactory.CreateDecoder(PcSound.SampleRate, 2);
        new Thread(Run) { IsBackground = true, Name = "Call sound", Priority = ThreadPriority.AboveNormal }.Start();
    }

    public void Add(int number, byte[] piece)
    {
        lock (_waiting)
        {
            if (number < _next && _next - number < 100) return; // too late, or its second copy
            if (_waiting.Count == 0 && number < _next) _next = number; // the phone started counting again
            if (!_waiting.TryAdd(number, piece)) return;
            long now = Environment.TickCount64;
            // It ran out and yet there was more to come: keep more waiting from now on
            if (_emptySince != 0 && now - _emptySince < 400 && now - _lastArrival < 600)
            {
                Gaps++;
                _target = Math.Min(Longest - 5, _target + 2);
            }
            _emptySince = 0;
            _lastArrival = now;
        }
    }

    private void Run()
    {
        var piece = new float[PieceFrames * 2];
        var ring = new List<float>(PieceFrames * 4);
        var block = new float[Block * 2];
        double position = 0, level = 0;
        bool playing = false;
        PcLine? line = null;
        long lastTry = 0, calmSince = Environment.TickCount64;
        int gaps = 0;
        try
        {
            while (!_stop)
            {
                if (line is not { IsCurrent: true })
                {
                    line?.Dispose();
                    line = null;
                    if (Environment.TickCount64 - lastTry < 500) { Thread.Sleep(20); continue; }
                    lastTry = Environment.TickCount64;
                    try { line = new PcLine("Call"); }
                    catch (Exception ex) { Log.Write($"Call sound: {ex.Message}"); continue; }
                }

                int count;
                lock (_waiting) count = _waiting.Count;
                if (!playing && count >= _target) { playing = true; level = count; }
                if (playing && count > _target + 8) // a burst after a hold-up
                {
                    lock (_waiting) while (_waiting.Count > _target) _waiting.Remove(_next = _waiting.Keys.First());
                    level = _target;
                }
                if (gaps != Gaps) { gaps = Gaps; calmSince = Environment.TickCount64; }
                else if (_target > _least && Environment.TickCount64 - calmSince > 20_000) { _target--; calmSince = Environment.TickCount64; }

                level += (count - level) * 0.01;
                double speed = 1 + Math.Clamp((level - _target) * 0.002, -0.004, 0.004);
                while (playing && ring.Count / 2 < position + Block * speed + 2) playing = Decode(piece, ring);

                Array.Clear(block);
                int frames = ring.Count / 2;
                for (int i = 0; i < Block; i++)
                {
                    int at = (int)position;
                    if (at + 1 >= frames) break;
                    float t = (float)(position - at);
                    block[i * 2] = ring[at * 2] * (1 - t) + ring[at * 2 + 2] * t;
                    block[i * 2 + 1] = ring[at * 2 + 1] * (1 - t) + ring[at * 2 + 3] * t;
                    position += speed;
                }
                int used = Math.Min((int)position, frames);
                ring.RemoveRange(0, used * 2);
                position -= used;
                if (!playing && ring.Count < 4) { ring.Clear(); position = 0; }

                try { line.Write(block); }
                catch (Exception ex)
                {
                    Log.Write($"Call sound: {ex.Message}"); // the headphones were unplugged
                    line.Dispose();
                    line = null;
                }
                _played?.Invoke(block);
            }
        }
        finally { line?.Dispose(); }
    }

    private bool Decode(float[] piece, List<float> ring)
    {
        byte[]? data;
        lock (_waiting)
        {
            if (_waiting.Count == 0)
            {
                _emptySince = Environment.TickCount64;
                return false;
            }
            int first = _waiting.Keys.First();
            if (first - _next > 5 || first < _next) _next = first;
            _waiting.Remove(_next++, out data); // one that never came is made up by Opus
        }
        _decoder.Decode(data ?? ReadOnlySpan<byte>.Empty, piece, PieceFrames, false);
        ring.AddRange(piece);
        return true;
    }

    public void Dispose() => _stop = true;
}
