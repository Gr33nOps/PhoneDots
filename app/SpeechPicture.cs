using System;

namespace PhoneDots;

/// <summary>
/// Turns 16 kHz sound into the picture the word model reads: how strong each of 80 pitch bands is, every 10 ms.
/// Follows Kaldi's "fbank" exactly, because the model was trained on that.
/// </summary>
internal sealed class SpeechPicture
{
    public const int Bands = 80, Window = 400, Hop = 160;
    private const int Size = 512;

    private readonly float[] _window = new float[Window];
    private readonly float[][] _bands = new float[Bands][];
    private readonly int[] _firstBin = new int[Bands];
    private readonly float[] _re = new float[Size], _im = new float[Size], _power = new float[Size / 2 + 1];
    private readonly float[] _cos = new float[Size / 2], _sin = new float[Size / 2];

    public SpeechPicture()
    {
        for (int i = 0; i < Window; i++) _window[i] = (float)Math.Pow(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (Window - 1)), 0.85);
        for (int i = 0; i < Size / 2; i++) (_sin[i], _cos[i]) = ((float)Math.Sin(-2 * Math.PI * i / Size), (float)Math.Cos(2 * Math.PI * i / Size));

        static double Mel(double hz) => 1127 * Math.Log(1 + hz / 700);
        double low = Mel(20), step = (Mel(8000) - low) / (Bands + 1);
        for (int b = 0; b < Bands; b++)
        {
            double left = low + b * step, centre = left + step, right = centre + step;
            var weights = new float[Size / 2];
            int first = -1, last = 0;
            for (int bin = 0; bin < Size / 2; bin++)
            {
                double mel = Mel(bin * 16000.0 / Size);
                if (mel <= left || mel >= right) continue;
                weights[bin] = (float)(mel <= centre ? (mel - left) / step : (right - mel) / step);
                if (first < 0) first = bin;
                last = bin;
            }
            _firstBin[b] = Math.Max(first, 0);
            _bands[b] = first < 0 ? Array.Empty<float>() : weights[first..(last + 1)];
        }
    }

    /// <summary>Reads 25 ms of sound (-1 to 1) and writes one row of the picture.</summary>
    public void Read(ReadOnlySpan<float> sound, Span<float> row)
    {
        float mean = 0;
        for (int i = 0; i < Window; i++) mean += sound[i];
        mean /= Window;
        Array.Clear(_re);
        Array.Clear(_im);
        for (int i = 0; i < Window; i++)
        {
            float before = sound[Math.Max(i - 1, 0)] - mean;
            _re[Reverse(i)] = (sound[i] - mean - 0.97f * before) * 32768f * _window[i];
        }
        Transform();
        for (int i = 0; i <= Size / 2; i++) _power[i] = _re[i] * _re[i] + _im[i] * _im[i];
        for (int b = 0; b < Bands; b++)
        {
            float sum = System.Numerics.Tensors.TensorPrimitives.Dot(_power.AsSpan(_firstBin[b], _bands[b].Length), _bands[b]);
            row[b] = MathF.Log(Math.Max(sum, 1.1920929e-7f));
        }
    }

    private static int Reverse(int i)
    {
        int r = 0;
        for (int bit = 1; bit < Size; bit <<= 1, i >>= 1) r = r << 1 | i & 1;
        return r;
    }

    private void Transform()
    {
        for (int half = 1, stride = Size / 2; half < Size; half <<= 1, stride >>= 1)
            for (int start = 0; start < Size; start += half * 2)
                for (int k = 0; k < half; k++)
                {
                    int a = start + k, b = a + half;
                    float c = _cos[k * stride], s = _sin[k * stride];
                    float re = _re[b] * c - _im[b] * s, im = _re[b] * s + _im[b] * c;
                    (_re[b], _im[b]) = (_re[a] - re, _im[a] - im);
                    _re[a] += re;
                    _im[a] += im;
                }
    }
}
