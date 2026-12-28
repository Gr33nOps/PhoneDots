using System;

namespace PhoneDots;

/// <summary>
/// Keeps the sound of every 10 ms but restarts its wave from the same point each time. Speech then hums on one flat
/// 100 Hz note, the classic film robot, while every word stays clear. A short comb adds the metal.
/// </summary>
public sealed class RobotEffect
{
    private const int Size = 1024, Hop = VoiceProcessor.FrameSize;
    private readonly float[] _in = new float[Size], _out = new float[Size], _window = new float[Size];
    private readonly double[] _re = new double[Size], _im = new double[Size];
    private readonly float[] _comb = new float[263]; // 5.5 ms
    private int _at;

    public RobotEffect()
    {
        for (int i = 0; i < Size; i++) _window[i] = 0.5f - 0.5f * MathF.Cos(2 * MathF.PI * i / Size);
    }

    public void Process(float[] mono)
    {
        Array.Copy(_in, Hop, _in, 0, Size - Hop);
        mono.AsSpan(0, Hop).CopyTo(_in.AsSpan(Size - Hop));
        for (int i = 0; i < Size; i++)
        {
            _re[i] = _in[i] * _window[i];
            _im[i] = 0;
        }
        Transform(_re, _im);
        for (int i = 0; i < Size; i++)
        {
            _re[i] = Math.Sqrt(_re[i] * _re[i] + _im[i] * _im[i]);
            _im[i] = 0;
        }
        Transform(_re, _im); // a forward transform equals the inverse here, because the spectrum is symmetric

        Array.Copy(_out, Hop, _out, 0, Size - Hop);
        Array.Clear(_out, Size - Hop, Hop);
        for (int i = 0; i < Size; i++) _out[i] += (float)(_re[(i + Size / 2) % Size] / Size) * _window[i];
        for (int i = 0; i < Hop; i++)
        {
            float y = _out[i] * 0.8f + _comb[_at] * 0.45f;
            _comb[_at] = y;
            _at = (_at + 1) % _comb.Length;
            mono[i] = y * 0.8f;
        }
    }

    private static void Transform(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (re[i], re[j], im[i], im[j]) = (re[j], re[i], im[j], im[i]);
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double angle = -2 * Math.PI / len, wr = Math.Cos(angle), wi = Math.Sin(angle);
            for (int i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    int a = i + k, b = a + len / 2;
                    double tr = re[b] * cr - im[b] * ci, ti = re[b] * ci + im[b] * cr;
                    (re[b], im[b]) = (re[a] - tr, im[a] - ti);
                    re[a] += tr;
                    im[a] += ti;
                    (cr, ci) = (cr * wr - ci * wi, cr * wi + ci * wr);
                }
            }
        }
    }
}

/// <summary>A small two-way radio: narrow, a little overdriven.</summary>
public sealed class RadioEffect
{
    private readonly Band _a = new(1100, 0.55), _b = new(1300, 0.6);

    public void Process(float[] mono)
    {
        for (int i = 0; i < mono.Length; i++) mono[i] = 0.35f * MathF.Tanh(_b.Next(_a.Next(mono[i])) * 9f);
    }
}

/// <summary>Band-pass filter with unity gain at its centre.</summary>
internal sealed class Band
{
    private readonly float _b0, _a1, _a2;
    private float _x1, _x2, _y1, _y2;

    public Band(double hz, double q)
    {
        double w = 2 * Math.PI * hz / VoiceProcessor.SampleRate, alpha = Math.Sin(w) / (2 * q), a0 = 1 + alpha;
        _b0 = (float)(alpha / a0);
        _a1 = (float)(-2 * Math.Cos(w) / a0);
        _a2 = (float)((1 - alpha) / a0);
    }

    public float Next(float x)
    {
        float y = _b0 * (x - _x2) - _a1 * _y1 - _a2 * _y2;
        if (Math.Abs(y) < 1e-20f) y = 0; // denormals are very slow
        (_x2, _x1, _y2, _y1) = (_x1, x, _y1, y);
        return y;
    }
}
