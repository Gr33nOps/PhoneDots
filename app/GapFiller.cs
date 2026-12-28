namespace PhoneDots;

/// <summary>
/// Bridges the short holes a weak Wi-Fi link leaves in the phone's sound. They arrive as pure digital silence with
/// hard edges; the last bit of voice is carried on instead, fading out, and blends into the real sound when it is back.
/// </summary>
public sealed class GapFiller
{
    private const int Rate = 48000, Blend = Rate / 200, Shortest = 48;
    private const int Hold = Rate / 50, Fade = Rate * 6 / 100; // full for 20 ms, gone 60 ms later
    private const int LongestPeriod = Rate / 60, ShortestPeriod = Rate / 400;

    private readonly float[] _past = new float[LongestPeriod * 3];
    private readonly float[] _loop = new float[LongestPeriod];
    private int _period, _made, _blend;
    private bool _filling;
    private float _step; // what it takes to start exactly where the sound broke off

    public void Process(float[] frame)
    {
        for (int i = 0; i < frame.Length;)
        {
            int silent = i;
            while (silent < frame.Length && frame[silent] == 0) silent++;
            // A run reaching the end of the frame may go on in the next one, so even a short one counts there
            bool gap = silent - i >= Shortest || (silent > i && (_filling || silent == frame.Length));
            if (gap)
            {
                if (!_filling) Begin();
                for (; i < silent; i++) Keep(frame[i] = Next());
                continue;
            }
            if (_filling) { _filling = false; _blend = Blend; }
            if (_blend > 0)
            {
                float t = _blend-- / (float)Blend;
                frame[i] = frame[i] * (1 - t) + Next() * t;
            }
            Keep(frame[i++]);
        }
    }

    private int _write;
    private void Keep(float x) { _past[_write] = x; _write = (_write + 1) % _past.Length; }
    private float Back(int samples) => _past[(_write - samples + _past.Length * 2) % _past.Length];

    /// <summary>Finds the length of one vibration of the voice, so that repeating it is not heard as a new tone.</summary>
    private void Begin()
    {
        _filling = true;
        _made = 0;
        _period = LongestPeriod;
        double best = 0.3;
        for (int lag = ShortestPeriod; lag <= LongestPeriod; lag += 2)
        {
            double same = 0, a = 1e-9, b = 1e-9;
            for (int i = 1; i <= LongestPeriod; i += 4)
            {
                float x = Back(i), y = Back(i + lag);
                same += x * y; a += x * x; b += y * y;
            }
            double score = same / Math.Sqrt(a * b);
            if (score > best + 0.02) { best = score; _period = lag; } // the shortest good one, not a multiple of it
        }
        int join = _period / 4;
        for (int i = 0; i < _period; i++)
        {
            float x = Back(_period - i);
            int left = _period - i; // the end of the loop leans towards what came before its start
            if (left <= join) x += (Back(_period + left) - x) * (1 - (left - 1f) / join);
            _loop[i] = x;
        }
        _step = Back(1) * 2 - Back(2) - _loop[0];
    }

    private float Next()
    {
        float gain = _made < Hold ? 1 : Math.Max(0, 1 - (_made - Hold) / (float)Fade);
        _step *= 0.97f;
        return (_loop[_made++ % _period] + _step) * gain;
    }
}
