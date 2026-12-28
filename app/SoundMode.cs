using NAudio.Dsp;

namespace PhoneDots;

/// <summary>How the PC's sound is shaped for a phone's small speakers.</summary>
public enum SoundMode { Normal, Bass, Speech, Loud, Night }

/// <summary>Filters, evens out and limits stereo sound in place. Used on one thread; the mode may change at any time.</summary>
public sealed class SoundShaper
{
    private const int Rate = PcSound.SampleRate;
    private const float Ceiling = 0.97f;
    private readonly BiQuadFilter[][] _filters = { Array.Empty<BiQuadFilter>(), Array.Empty<BiQuadFilter>() };
    private SoundMode _built = (SoundMode)(-1);
    private float _loudness, _evenGain = 1, _limit = 1;

    public volatile SoundMode Mode;

    private static BiQuadFilter[] Build(SoundMode mode) => mode switch
    {
        // Phone speakers fade out below about 200 Hz, so the lift sits where they can still move air
        SoundMode.Bass => new[] { BiQuadFilter.LowShelf(Rate, 260, 0.8f, 7), BiQuadFilter.PeakingEQ(Rate, 420, 0.8f, -2) },
        SoundMode.Speech => new[] { BiQuadFilter.HighPassFilter(Rate, 140, 0.7f), BiQuadFilter.PeakingEQ(Rate, 2800, 0.8f, 5), BiQuadFilter.PeakingEQ(Rate, 350, 0.9f, -3) },
        SoundMode.Loud => new[] { BiQuadFilter.HighPassFilter(Rate, 90, 0.7f) },
        _ => Array.Empty<BiQuadFilter>()
    };

    /// <summary>Loudness to aim for, most lift and most cut, as factors. Zero loudness means the level is left alone.</summary>
    private static (float aim, float lift, float cut) Evening(SoundMode mode) => mode switch
    {
        SoundMode.Loud => (0.32f, 4f, 1f),
        SoundMode.Night => (0.07f, 3f, 0.25f),
        SoundMode.Speech => (0.14f, 2.5f, 1f),
        _ => (0, 1, 1)
    };

    public void Process(Span<float> stereo)
    {
        var mode = Mode;
        if (mode != _built)
        {
            _filters[0] = Build(mode);
            _filters[1] = Build(mode);
            _built = mode;
        }
        var (aim, lift, cut) = Evening(mode);

        float sum = 0;
        for (int i = 0; i < stereo.Length; i++)
        {
            foreach (var filter in _filters[i & 1]) stereo[i] = filter.Transform(stereo[i]);
            sum += stereo[i] * stereo[i];
        }

        float wanted = 1;
        if (aim > 0)
        {
            float now = MathF.Sqrt(sum / stereo.Length);
            _loudness += (now - _loudness) * (now > _loudness ? 0.35f : 0.03f);
            // Near-silence is left alone, so hiss isn't lifted between words
            wanted = _loudness < 0.002f ? MathF.Min(_evenGain, 1) : Math.Clamp(aim / _loudness, cut, lift);
        }
        float step = (wanted - _evenGain) * (wanted < _evenGain ? 0.5f : 0.06f) / (stereo.Length / 2);

        for (int i = 0; i < stereo.Length; i += 2)
        {
            _evenGain += step;
            float left = stereo[i] * _evenGain, right = stereo[i + 1] * _evenGain;
            float peak = MathF.Max(MathF.Abs(left), MathF.Abs(right));
            // Falls at once on a peak and comes back over about 100 ms
            _limit = peak * _limit > Ceiling ? Ceiling / peak : MathF.Min(1, _limit + 1f / 4800);
            stereo[i] = left * _limit;
            stereo[i + 1] = right * _limit;
        }
    }
}
