namespace PhoneDots;

/// <summary>
/// Makes a voice higher or lower and its mouth smaller or larger, without any AI model. It cuts the speech into single
/// beats of the vocal cords and lays them closer together or further apart (TD-PSOLA, as in Praat's "Change gender").
/// Everything else about the way you speak stays, and it costs next to nothing.
/// </summary>
public sealed class LightVoice
{
    public const int DelayMs = 75;

    private const int Rate = VoiceProcessor.SampleRate;
    private const int Delay = Rate / 1000 * DelayMs;
    private const int Size = 1 << 15, Mask = Size - 1; // 0.7 s of history
    private const int Down = 4, LowRate = Rate / Down;
    private const int Hop = LowRate / 200; // the pitch is measured every 5 ms
    private const int Shortest = LowRate / 400, Longest = LowRate / 65;
    private const int Window = LowRate / 40;
    private const int Ahead = 5; // how many measurements later the pitch is decided
    private const int Choices = 5; // four possible pitches, and none
    private const int Noise = Rate / 200; // spacing where there is no pitch

    private readonly float[] _in = new float[Size], _low = new float[Size], _out = new float[Size];
    private long _now, _lowNow; // samples received so far
    private Biquad _lowA = Biquad.LowPass(1000, Rate, 0.541f), _lowB = Biquad.LowPass(1000, Rate, 1.307f);

    // Pitch tracking: the cheapest path through the candidates of the last few measurements
    private readonly float[,] _lags = new float[64, Choices];
    private readonly int[,] _from = new int[64, Choices];
    private float[] _cost = new float[Choices], _next = new float[Choices];
    private readonly float[] _match = new float[Longest + 2];
    private readonly float[] _period = new float[256]; // decided periods in samples, 0 where there is no pitch
    private long _measured, _decided;
    private float _loudest = 0.01f;

    private readonly long[] _marks = new long[256]; // the beats
    private readonly bool[] _beat = new bool[256];
    private long _markCount, _markFrom;
    private double _place = Noise; // where the next piece goes
    private float _glide; // recent normal period, for creaky words

    private double _logUsual = Math.Log(120);
    private double _heard = 1, _strange; // seconds

    /// <summary>The pitch the result should have on average, in Hz.</summary>
    public float Target { get; set; } = 200;

    /// <summary>How much the size of the mouth follows the pitch.</summary>
    public float Mouth { get; set; } = 0.4f;

    /// <summary>The speaker's own usual pitch in Hz. It is learnt while they speak.</summary>
    public float Usual { get => (float)Math.Exp(_logUsual); set { if (value > 60) { _logUsual = Math.Log(value); _heard = 4; } } }

    /// <summary>Forgets the last words, so they aren't heard again after a break.</summary>
    public void Clear()
    {
        Array.Clear(_in);
        Array.Clear(_low);
        Array.Clear(_out);
    }

    /// <summary>Replaces one frame with the changed voice, <see cref="DelayMs"/> later.</summary>
    public void Process(float[] frame)
    {
        foreach (float x in frame)
        {
            _in[_now & Mask] = x;
            float low = _lowB.Next(_lowA.Next(x));
            if (_now++ % Down == 0) _low[_lowNow++ & Mask] = low;
        }
        while ((_measured * Hop) + (Window + Longest) / 2 + 2 < _lowNow) Measure();
        FindBeats();
        long start = _now - Delay - frame.Length;
        Lay(start + frame.Length);
        for (int i = 0; i < frame.Length; i++)
        {
            long at = start + i;
            frame[i] = at < 0 ? 0 : _out[at & Mask];
            if (at >= 0) _out[at & Mask] = 0;
        }
    }

    private float Low(long at) => at < 0 ? 0 : _low[at & Mask];
    private float In(long at) => at < 0 || at >= _now ? 0 : _in[at & Mask];
    private float PeriodAt(double sample) => _period[Math.Clamp((long)Math.Round(sample / (Hop * Down)), 0, Math.Max(0, _decided - 1)) & 255];

    /// <summary>How well the sound repeats after each possible period.</summary>
    private void Measure()
    {
        long centre = _measured * Hop;
        float energy = 0;
        for (int i = -Window / 2; i < Window / 2; i++) { float x = Low(centre + i); energy += x * x; }
        float level = MathF.Sqrt(energy / Window);
        _loudest = Math.Max(level, _loudest * 0.9995f);
        for (int lag = Shortest - 1; lag <= Longest + 1; lag++)
        {
            long a = centre - (Window + lag) / 2;
            float ab = 0, aa = 1e-9f, bb = 1e-9f;
            for (int i = 0; i < Window; i++)
            {
                float x = Low(a + i), y = Low(a + i + lag);
                ab += x * y; aa += x * x; bb += y * y;
            }
            _match[lag] = ab / MathF.Sqrt(aa * bb);
        }

        int slot = (int)(_measured & 63);
        Span<float> best = stackalloc float[Choices - 1];
        best.Fill(0.2f);
        for (int c = 0; c < Choices; c++) _lags[slot, c] = 0;
        for (int lag = Shortest; lag <= Longest; lag++)
        {
            float m = _match[lag], before = _match[lag - 1], after = _match[lag + 1];
            if (m < before || m < after) continue;
            float strength = m - 0.0012f * lag; // of two equally good ones the higher pitch is right
            int worst = 0;
            for (int c = 1; c < Choices - 1; c++) if (best[c] < best[worst]) worst = c;
            if (strength <= best[worst]) continue;
            best[worst] = strength;
            float bend = before - 2 * m + after;
            _lags[slot, worst] = lag + (bend < -1e-6f ? 0.5f * (before - after) / bend : 0);
        }

        float quiet = Math.Max(0, 1 - level / (0.03f * _loudest)); // hum in a pause also has a pitch
        int last = (int)(_measured - 1 & 63);
        for (int c = 0; c < Choices; c++)
        {
            bool voiced = c < Choices - 1;
            float lag = _lags[slot, c];
            float own = !voiced ? 0.45f : lag == 0 ? 100 : 1 - best[c] + quiet;
            float cheapest = float.MaxValue;
            for (int p = 0; p < Choices; p++)
            {
                float old = _measured == 0 ? 0 : _lags[last, p];
                bool was = p < Choices - 1 && _measured > 0;
                float step = voiced != was ? 0.12f : voiced && old > 0 && lag > 0 ? 0.6f * MathF.Abs(MathF.Log2(lag / old)) : 0;
                float sum = _cost[p] + step;
                if (sum < cheapest) (cheapest, _from[slot, c]) = (sum, p);
            }
            _next[c] = cheapest + own;
        }
        float least = _next.Min();
        for (int c = 0; c < Choices; c++) _next[c] -= least;
        (_cost, _next) = (_next, _cost);
        _measured++;

        if (_measured <= Ahead) return;
        int now = Array.IndexOf(_cost, _cost.Min());
        for (long m = _measured - 1; m > _decided; m--) now = _from[m & 63, now];
        float period = now < Choices - 1 ? _lags[_decided & 63, now] * Down : 0;
        _period[_decided++ & 255] = period;
        if (period > 0) Learn(Rate / period, level);
    }

    /// <summary>Follows the speaker's usual pitch, fast in the first seconds, then slowly, so the voice stays the same.</summary>
    private void Learn(float pitch, float level)
    {
        if (level < 0.15f * _loudest) return;
        double off = Math.Log(pitch) - _logUsual;
        if (_heard > 0.5 && Math.Abs(off) > 0.35)
        {
            // Creaks and slips, unless it goes on: then someone else is speaking
            _strange += 0.005;
            if (_strange < 2) return;
            _heard = 0;
        }
        else if (_strange > 0) _strange -= 0.005;
        if (_heard == 0) _strange = 0;
        _heard = Math.Min(_heard + 0.005, 30);
        _logUsual += off * 0.005 / Math.Max(0.3, _heard);
    }

    /// <summary>Marks each beat of the vocal cords, at the same spot of every one.</summary>
    private void FindBeats()
    {
        while (true)
        {
            long last = _markCount > 0 ? _marks[_markCount - 1 & 255] : 0;
            bool beat = _markCount > 0 && _beat[_markCount - 1 & 255];
            long known = (_decided - 1) * Hop * Down;
            float period = PeriodAt(last + (beat ? 0 : Noise));
            if (last + Math.Max(period * 1.3f, Noise) >= known) return;
            long next;
            if (period == 0) next = last + Noise;
            else if (!beat)
            {
                // The first one sits on the strongest peak
                next = last + 1;
                float top = float.MinValue;
                for (long at = last + 1; at <= last + (long)period; at += Down)
                {
                    float x = MathF.Abs(Low(at / Down));
                    if (x > top) (top, next) = (x, at);
                }
            }
            else next = Similar(last, period);
            _marks[_markCount & 255] = next;
            _beat[_markCount++ & 255] = period > 0;
        }
    }

    /// <summary>The spot about one period later whose surroundings look most like this one's.</summary>
    private long Similar(long mark, float period)
    {
        int half = (int)(period / 2 / Down);
        long from = mark / Down, best = from + (long)(period / Down);
        float top = float.MinValue;
        for (long at = from + (long)(period * 0.8f / Down); at <= from + (long)(period * 1.2f / Down); at++)
        {
            float ab = 0, bb = 1e-9f;
            for (int i = -half; i <= half; i++) { float y = Low(at + i); ab += Low(from + i) * y; bb += y * y; }
            float score = ab / MathF.Sqrt(bb);
            if (score > top) (top, best) = (score, at);
        }
        long rough = mark + (best - from) * Down, exact = rough;
        top = float.MinValue;
        half = Math.Min((int)period / 2, Rate / 400);
        for (long at = rough - Down; at <= rough + Down; at++)
        {
            float ab = 0, bb = 1e-9f;
            for (int i = -half; i <= half; i++) { float y = In(at + i); ab += In(mark + i) * y; bb += y * y; }
            float score = ab / MathF.Sqrt(bb);
            if (score > top) (top, exact) = (score, at);
        }
        return exact;
    }

    /// <summary>Lays the pieces that reach into the sound up to <paramref name="end"/>.</summary>
    private void Lay(long end)
    {
        float higher = Math.Clamp(Target / Usual, 0.5f, 2.6f), smaller = MathF.Pow(higher, Mouth);
        while (_place - Rate / 65f < end)
        {
            while (_markFrom + 1 < _markCount && Math.Abs(_marks[_markFrom + 1 & 255] - _place) <= Math.Abs(_marks[_markFrom & 255] - _place)) _markFrom++;
            long mark = _marks[_markFrom & 255];
            float period = PeriodAt(_place);
            if (period > 0 && _beat[_markFrom & 255])
            {
                // A creaky word beats at half the pitch or less. It gets the pitch from before it.
                bool creak = _glide > 0 && period > _glide * 1.55f && period > Rate / Usual * 1.4f;
                if (!creak) _glide = _glide == 0 ? period : _glide + (period - _glide) * 0.35f;
                float real = creak ? _glide : period;
                Add(mark, real, real / smaller, MathF.Sqrt(smaller / higher), smaller);
                _place += (creak ? _glide : period) / higher;
            }
            else
            {
                Add((long)_place, Noise * smaller, Noise, 1, smaller);
                _place += Noise;
            }
        }
    }

    /// <summary>One piece: read around <paramref name="mark"/>, squeezed or stretched, faded in and out.</summary>
    private void Add(long mark, float reach, float half, float gain, float speed)
    {
        long from = (long)Math.Ceiling(_place - half), to = (long)Math.Floor(_place + half);
        for (long at = from; at <= to; at++)
        {
            if (at < 0) continue;
            double off = at - _place, read = mark + off * speed;
            long i = (long)Math.Floor(read);
            float t = (float)(read - i), a = In(i - 1), b = In(i), c = In(i + 1), d = In(i + 2);
            float x = b + 0.5f * t * (c - a + t * (2 * a - 5 * b + 4 * c - d + t * (3 * (b - c) + d - a)));
            _out[at & Mask] += x * gain * (0.5f + 0.5f * MathF.Cos((float)(Math.PI * off / half)));
        }
    }

    private struct Biquad
    {
        private float _b0, _b1, _b2, _a1, _a2, _x, _y;
        public static Biquad LowPass(float hz, float rate, float q)
        {
            float w = 2 * MathF.PI * hz / rate, c = MathF.Cos(w), a = MathF.Sin(w) / (2 * q), n = 1 / (1 + a);
            return new() { _b0 = (1 - c) / 2 * n, _b1 = (1 - c) * n, _b2 = (1 - c) / 2 * n, _a1 = -2 * c * n, _a2 = (1 - a) * n };
        }
        public float Next(float x)
        {
            float y = _b0 * x + _x;
            _x = _b1 * x - _a1 * y + _y;
            _y = _b2 * x - _a2 * y;
            return y;
        }
    }
}
