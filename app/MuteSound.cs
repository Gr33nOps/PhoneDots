using System;
using System.IO;
using System.Text;

namespace PhoneDots;

/// <summary>A short falling (muted) or rising (live) blip in the headphones, never in the mic.</summary>
public static class MuteSound
{
    private static readonly byte[] MutedSound = Create(620, 440);
    private static readonly byte[] LiveSound = Create(440, 620);

    public static void Play(bool muted)
    {
        try { Blip.Play(muted ? MutedSound : LiveSound); }
        catch { } // no output device
    }

    /// <summary>The same blip as samples, for when it has to be heard on the phone.</summary>
    public static float[] Samples(bool muted) => Notes(0.1f, 70, muted ? new double[] { 620, 440 } : new double[] { 440, 620 }, (0.7f, 0.7f), (0.7f, 0.7f));

    /// <summary>Three rising notes that wander from the left speaker to the right one.</summary>
    public static float[] Chime() => Notes(0.32f, 260, new[] { 523.25, 659.25, 783.99 }, (1f, 0.12f), (0.7f, 0.7f), (0.12f, 1f));

    private static float[] Notes(float loudness, int ms, double[] pitches, params (float left, float right)[] places)
    {
        int length = 48000 * ms / 1000;
        var stereo = new float[pitches.Length * length * 2];
        for (int n = 0; n < pitches.Length; n++)
            for (int i = 0; i < length; i++)
            {
                double t = (double)i / length, shape = Math.Min(1, i / 240.0) * Math.Pow(1 - t, 1.6);
                double wave = Math.Sin(2 * Math.PI * pitches[n] * i / 48000) + 0.25 * Math.Sin(4 * Math.PI * pitches[n] * i / 48000);
                float value = (float)(loudness * shape * wave);
                stereo[2 * (n * length + i)] = value * places[n].left;
                stereo[2 * (n * length + i) + 1] = value * places[n].right;
            }
        return stereo;
    }

    private static byte[] Create(double first, double second)
    {
        const int rate = 48000, tone = rate * 70 / 1000;
        var stream = new MemoryStream();
        using (var w = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true))
        {
            int bytes = tone * 2 * sizeof(short);
            w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVEfmt "u8); w.Write(16);
            w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
            w.Write("data"u8); w.Write(bytes);
            foreach (double hz in new[] { first, second })
                for (int i = 0; i < tone; i++)
                    w.Write((short)(3500 * Math.Sin(Math.PI * i / tone) * Math.Sin(2 * Math.PI * hz * i / rate)));
        }
        return stream.ToArray();
    }
}
