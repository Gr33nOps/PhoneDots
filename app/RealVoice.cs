using System;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.ML.OnnxRuntime;

namespace PhoneDots;

/// <summary>
/// Re-speaks what you say in another person's voice, on the graphics card where there is one. One network (ContentVec) hears the words,
/// a small one (SwiftF0) hears the pitch, and RVC's voice model says the same thing as one of the speakers it was
/// trained on. Unlike a pitch shifter this changes the shape of the voice, so it sounds like a person.
///
/// Audio is converted in 100 ms blocks with 40 ms of look-ahead. Pitch phase and noise carry on from one block to the
/// next, so consecutive blocks line up and a 20 ms crossfade hides the seam.
/// </summary>
public sealed class RealVoice : IDisposable
{
    // All counts are 10 ms frames. Context and Decoded are fixed by the shape of the exported models.
    private const int Context = 200, Decoded = 36, Block = 10, Ahead = 4, Fade = 2, Margin = 3;
    private const int First = Context - Ahead - Block; // window position of the first frame a block produces
    private const int Frame16 = 160, Frame48 = 480, Features = 768, Latent = 192;
    private const int PitchWindow = 100;
    private const float ModelNoise = 0.6f, TypicalOutput = 0.1f;

    private readonly InferenceSession _content, _pitch, _speak;
    private readonly RunOptions _run = new();
    private readonly Thread _worker;
    private readonly AutoResetEvent _ready = new(false);
    private readonly object _sync = new();
    private volatile bool _stop;
    private volatile int _speaker;
    private volatile float _targetPitch = 200;

    // Written by the audio thread
    private readonly Decimator _decimator = new();
    private readonly float[] _collect = new float[Block * Frame16];
    private int _collected;

    // Shared, under _sync
    private readonly float[] _handover = new float[Block * Frame16];
    private bool _hasBlock;
    private readonly float[] _queue = new float[Frame48 * 100];
    private int _queueStart, _queued;
    private bool _playing;

    // Owned by the worker
    private readonly float[] _audio = new float[Context * Frame16 + 80];
    private readonly float[] _f0 = new float[Context];
    private readonly double[] _phase = new double[Context + 1];
    private readonly float[] _level = new float[Context];
    private readonly float[] _latentNoise = new float[Latent * Context];
    private readonly float[] _sourceNoise = new float[Decoded * Frame48];
    private readonly float[] _features = new float[Context / 2 * Features];
    private readonly float[] _source = new float[Decoded * Frame48];
    private readonly float[] _spoken = new float[Decoded * Frame48];
    private readonly long[] _coarse = new long[Context];
    private readonly long[] _speakerId = new long[1];
    private readonly float[] _tail = new float[Fade * Frame48];
    private readonly float[] _out = new float[Block * Frame48];
    private readonly OrtValue[] _contentIn, _contentOut, _speakIn, _speakOut;
    private readonly Random _random = new(1);
    private float _speechIn, _speechOut = TypicalOutput, _gate;
    private bool _wasSilent = true;
    private double _ratio;

    // How high you usually speak, kept while the app runs so switching voices starts out right
    private static readonly double[] PitchHistogram = new double[120];
    private const double PitchLow = 60, BinsPerOctave = 36;

    /// <summary>Raised on the worker thread if conversion stops working.</summary>
    public event Action<Exception>? Failed;

    /// <summary>Typical and slowest time to convert one 100 ms block, in milliseconds.</summary>
    public double AverageMs { get; private set; }
    public double SlowestMs { get; private set; }
    public int Underruns { get; private set; }

    public static string Folder => Path.Combine(AppContext.BaseDirectory, "voices");

    public RealVoice()
    {
        using var gpu = VoiceHardware.Options();
        using var cpu = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        _content = new InferenceSession(Path.Combine(Folder, "content.onnx"), gpu);
        _speak = new InferenceSession(Path.Combine(Folder, "voice.onnx"), gpu);
        _pitch = new InferenceSession(Path.Combine(Folder, "pitch.onnx"), cpu);

        _contentIn = new[] { Tensor(_audio, 1, _audio.Length) };
        _contentOut = new[] { Tensor(_features, 1, Context / 2, Features) };
        _speakIn = new[]
        {
            Tensor(_features, 1, Context / 2, Features), Tensor(_coarse, 1, Context), Tensor(_latentNoise, 1, Latent, Context),
            Tensor(_source, 1, 1, _source.Length), Tensor(_speakerId, 1)
        };
        _speakOut = new[] { Tensor(_spoken, 1, _spoken.Length) };
        for (int i = 0; i < _latentNoise.Length; i++) _latentNoise[i] = Gaussian() * ModelNoise;
        for (int i = 0; i < _sourceNoise.Length; i++) _sourceNoise[i] = Gaussian();

        // The first runs compile the models for this card; do that here, not in the middle of a sentence
        Array.Fill(_coarse, 1);
        var clock = new System.Diagnostics.Stopwatch();
        for (int i = 0; i < 3; i++)
        {
            clock.Restart();
            RunModels();
            if (i > 0 && clock.ElapsedMilliseconds > Block * 70) throw new NotSupportedException(VoiceHardware.TooSlow); // hopeless, don't keep the PC busy
        }
        clock.Restart();
        for (int i = 0; i < 4; i++) RunModels();
        AverageMs = clock.Elapsed.TotalMilliseconds / 4;
        if (AverageMs > Block * 7) Log.Write($"Real voice takes {AverageMs:F0} ms for {Block * 10} ms of sound");
        if (AverageMs > Block * 7) throw new NotSupportedException(VoiceHardware.TooSlow);

        _worker = new Thread(Work) { IsBackground = true, Name = "RealVoice", Priority = ThreadPriority.AboveNormal };
        _worker.Start();
    }

    private static OrtValue Tensor<T>(T[] data, params long[] shape) where T : unmanaged =>
        OrtValue.CreateTensorValueFromMemory(data, shape);

    /// <summary>Chooses a speaker and the pitch, in Hz, that your usual speaking pitch is moved to.</summary>
    public void Choose(int speaker, float pitch)
    {
        _speaker = speaker;
        _targetPitch = pitch;
    }

    /// <summary>Takes one 10 ms frame and replaces it with converted sound from about 0.2 s earlier.</summary>
    public void Process(float[] mono)
    {
        _decimator.Process(mono, _collect.AsSpan(_collected, Frame16));
        _collected += Frame16;
        lock (_sync)
        {
            if (_collected == _collect.Length)
            {
                _collected = 0;
                _collect.CopyTo(_handover, 0); // if the last block still waits, the card is overloaded and it is lost
                _hasBlock = true;
                _ready.Set();
            }

            if (!_playing) _playing = _queued >= Block * Frame48;
            if (_playing && _queued >= Frame48)
            {
                Dequeue(mono);
                // Late blocks leave extra delay behind; win it back during silence
                if (_queued > (Block + Margin + 4) * Frame48 && Peak(mono) < 0.0005f) Dequeue(mono);
            }
            else
            {
                if (_playing) Underruns++;
                _playing = false;
                Array.Clear(mono);
            }
        }
    }

    private void Dequeue(float[] mono)
    {
        for (int i = 0; i < Frame48; i++) mono[i] = _queue[(_queueStart + i) % _queue.Length];
        _queueStart = (_queueStart + Frame48) % _queue.Length;
        _queued -= Frame48;
    }

    private void Enqueue(float[] samples)
    {
        lock (_sync)
        {
            // After a gap, start with a little silence so the next small delay goes unheard
            if (!_playing)
            {
                Array.Clear(_queue);
                _queueStart = 0;
                _queued = Margin * Frame48;
            }
            if (_queued + samples.Length > _queue.Length) return;
            int end = _queueStart + _queued;
            for (int i = 0; i < samples.Length; i++) _queue[(end + i) % _queue.Length] = samples[i];
            _queued += samples.Length;
        }
    }

    private void Work()
    {
        try
        {
            while (true)
            {
                _ready.WaitOne();
                if (_stop) return;
                lock (_sync)
                {
                    if (!_hasBlock) continue;
                    _hasBlock = false;
                    Array.Copy(_audio, Block * Frame16, _audio, 0, _audio.Length - Block * Frame16);
                    // The last 80 samples only pad the network's input to a whole number of features
                    _handover.CopyTo(_audio, Context * Frame16 - _handover.Length);
                }
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                Convert();
                double ms = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                AverageMs += (ms - AverageMs) * 0.05;
                SlowestMs = Math.Max(SlowestMs, ms);
                Enqueue(_out);
            }
        }
        catch (Exception ex)
        {
            if (!_stop) Failed?.Invoke(ex);
        }
    }

    private void Convert()
    {
        Array.Clear(_audio, Context * Frame16, 80);
        Shift(_f0, Block);
        Shift(_level, Block);
        Array.Copy(_phase, Block, _phase, 0, _phase.Length - Block);
        Shift(_sourceNoise, Block * Frame48);
        for (int i = _sourceNoise.Length - Block * Frame48; i < _sourceNoise.Length; i++) _sourceNoise[i] = Gaussian();
        for (int c = 0; c < Latent; c++)
        {
            var row = _latentNoise.AsSpan(c * Context, Context);
            row[Block..].CopyTo(row);
            for (int i = Context - Block; i < Context; i++) row[i] = Gaussian() * ModelNoise;
        }

        for (int f = Context - Block; f < Context; f++)
        {
            float energy = 0;
            for (int i = 0; i < Frame16; i++) energy += _audio[f * Frame16 + i] * _audio[f * Frame16 + i];
            _level[f] = MathF.Sqrt(energy / Frame16);
        }
        TrackSpeechLevel();

        // The model says something even when it hears nothing, so silence is never passed to it
        float open = Math.Max(0.0004f, _speechIn * 0.025f); // -32 dB below your usual level
        bool silent = true;
        for (int f = First - 6; f < Context; f++) silent &= _level[f] < open;
        if (silent && _wasSilent)
        {
            Array.Clear(_f0, First, Block + Ahead);
            Array.Clear(_out);
            Array.Clear(_tail);
            _gate = 0;
            return;
        }
        _wasSilent = silent;

        TrackPitch();
        BuildSource();
        _speakerId[0] = _speaker;
        RunModels();

        int from = (First - (Context - Decoded)) * Frame48;
        double spokenEnergy = 0;
        int spokenCount = 0;
        for (int i = 0; i < _out.Length; i++)
        {
            float y = _spoken[from + i];
            if (i < _tail.Length)
            {
                float s = MathF.Sin(MathF.PI / 2 * (i + 0.5f) / _tail.Length);
                y = y * s * s + _tail[i] * (1 - s * s);
            }
            _out[i] = y;
        }
        Array.Copy(_spoken, from + _out.Length, _tail, 0, _tail.Length);

        for (int f = 0; f < Block; f++)
        {
            // Open 30 ms before speech and close 60 ms after it
            bool speech = false;
            for (int k = First + f - 6; k <= First + f + 3; k++) speech |= _level[k] >= open;
            float target = speech ? 1 : 0;
            float gain = _speechIn > 0 ? Math.Clamp(_speechIn / _speechOut, 0.01f, 6f) : 1f;
            for (int i = 0; i < Frame48; i++)
            {
                _gate += (target - _gate) * 0.004f;
                float y = _out[f * Frame48 + i];
                if (speech) { spokenEnergy += y * y; spokenCount++; }
                _out[f * Frame48 + i] = y * _gate * gain;
            }
        }
        if (spokenCount > 0)
        {
            float rms = MathF.Sqrt((float)(spokenEnergy / spokenCount));
            if (rms > 0.02f) _speechOut += (rms - _speechOut) * 0.05f;
        }
    }

    private void RunModels()
    {
        _content.Run(_run, new[] { "audio" }, _contentIn, new[] { "features" }, _contentOut);
        _speak.Run(_run, new[] { "features", "pitch", "noise", "source", "speaker" }, _speakIn, new[] { "audio" }, _speakOut);
    }

    /// <summary>Follows how loud you speak over a second or so. The converted voice is brought to the same level.</summary>
    private void TrackSpeechLevel()
    {
        float loudest = 0;
        for (int f = Context - Block; f < Context; f++) loudest = Math.Max(loudest, _level[f]);
        if (loudest < 0.0006f) return;
        if (_speechIn == 0) _speechIn = loudest * 0.7f;
        else if (loudest > _speechIn * 0.25f) _speechIn += (loudest * 0.7f - _speechIn) * (loudest * 0.7f > _speechIn ? 0.12f : 0.04f);
        else _speechIn *= 0.998f; // someone speaking much more quietly is let in after a while
    }

    private void TrackPitch()
    {
        const int length = PitchWindow * Frame16;
        var window = new float[length];
        Array.Copy(_audio, (Context - PitchWindow) * Frame16, window, 0, length);
        using var audio = Tensor(window, 1, length);
        using var low = Tensor(new[] { 55f });
        using var high = Tensor(new[] { 600f });
        using var results = _pitch.Run(_run, new[] { "audio", "fmin", "fmax" }, new[] { audio, low, high }, new[] { "pitch", "confidence" });
        var hz = results[0].GetTensorDataAsSpan<double>();
        var sure = results[1].GetTensorDataAsSpan<float>();

        var found = new float[Context];
        for (int f = First; f < Context; f++)
        {
            double at = (f - (Context - PitchWindow)) * Frame16 / 256.0;
            int i = Math.Clamp((int)at, 0, hz.Length - 1), j = Math.Min(i + 1, hz.Length - 1);
            float t = Math.Clamp((float)(at - i), 0, 1);
            bool vi = sure[i] > 0.5f && hz[i] > 50, vj = sure[j] > 0.5f && hz[j] > 50;
            if ((vi ? 1 - t : 0) + (vj ? t : 0) <= 0.5f) continue;
            found[f] = vi && vj ? (float)Math.Exp(Math.Log(hz[i]) * (1 - t) + Math.Log(hz[j]) * t) : (float)(vi ? hz[i] : hz[j]);
        }

        for (int f = First; f < First + Block; f++)
        {
            if (found[f] <= 0) continue;
            int bin = (int)(Math.Log2(found[f] / PitchLow) * BinsPerOctave);
            if (bin < 0 || bin >= PitchHistogram.Length) continue;
            for (int b = 0; b < PitchHistogram.Length; b++) PitchHistogram[b] *= 0.9985; // remembers about seven seconds of voice
            PitchHistogram[bin]++;
        }
        double total = PitchHistogram.Sum();
        if (total > 3)
        {
            double sum = 0;
            int bin = 0;
            while (bin < PitchHistogram.Length - 1 && (sum += PitchHistogram[bin]) < total / 2) bin++;
            double wanted = _targetPitch / (PitchLow * Math.Pow(2, (bin + 0.5) / BinsPerOctave));
            _ratio = _ratio == 0 || total < 40 ? wanted : _ratio + (wanted - _ratio) * 0.08;
        }
        float ratio = (float)(_ratio == 0 ? _targetPitch / 130 : _ratio);
        for (int f = First; f < Context; f++) _f0[f] = Math.Min(found[f] * ratio, 1000);
    }

    /// <summary>The hum the voice model shapes into speech: a sine at your pitch, or noise where there is none.</summary>
    private void BuildSource()
    {
        const double low = 77.75493, high = 1064.4080; // 50 and 1100 Hz on RVC's mel scale
        for (int f = 0; f < Context; f++)
        {
            double mel = 1127 * Math.Log(1 + _f0[f] / 700.0);
            _coarse[f] = _f0[f] > 0 ? (long)Math.Round(Math.Clamp((mel - low) * 254 / (high - low) + 1, 1, 255)) : 1;
        }
        for (int f = First; f < Context; f++) _phase[f + 1] = (_phase[f] + _f0[f] * 0.01) % 1;
        for (int d = 0; d < Decoded; d++)
        {
            int f = Context - Decoded + d;
            for (int i = 0; i < Frame48; i++)
            {
                float noise = _sourceNoise[d * Frame48 + i];
                _source[d * Frame48 + i] = _f0[f] > 0
                    ? 0.1f * (float)Math.Sin(2 * Math.PI * (_phase[f] + (i + 1) * _f0[f] / VoiceProcessor.SampleRate)) + noise * 0.003f
                    : noise * 0.1f / 3;
            }
        }
    }

    private static void Shift(float[] data, int by) => Array.Copy(data, by, data, 0, data.Length - by);

    private float Gaussian() =>
        (float)(Math.Sqrt(-2 * Math.Log(1 - _random.NextDouble())) * Math.Cos(2 * Math.PI * _random.NextDouble()));

    private static float Peak(float[] frame)
    {
        float peak = 0;
        foreach (float x in frame) peak = Math.Max(peak, Math.Abs(x));
        return peak;
    }

    public void Dispose()
    {
        _stop = true;
        _ready.Set();
        _worker.Join();
        foreach (var value in _contentIn.Concat(_contentOut).Concat(_speakIn).Concat(_speakOut)) value.Dispose();
        _content.Dispose();
        _speak.Dispose();
        _pitch.Dispose();
        _run.Dispose();
        _ready.Dispose();
    }

    /// <summary>48 kHz to 16 kHz, with everything above 7.5 kHz filtered out first.</summary>
    private sealed class Decimator
    {
        private const int Taps = 95;
        private static readonly float[] Filter = MakeFilter();
        private readonly float[] _history = new float[Taps - 1 + Frame48];

        private static float[] MakeFilter()
        {
            var h = new double[Taps];
            for (int i = 0; i < Taps; i++)
            {
                double x = i - (Taps - 1) / 2.0, cutoff = 7500.0 / 48000;
                double sinc = x == 0 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * x) / (Math.PI * x);
                h[i] = sinc * (0.42 - 0.5 * Math.Cos(2 * Math.PI * i / (Taps - 1)) + 0.08 * Math.Cos(4 * Math.PI * i / (Taps - 1)));
            }
            double sum = h.Sum();
            return h.Select(v => (float)(v / sum)).ToArray();
        }

        public void Process(float[] input, Span<float> output)
        {
            input.AsSpan(0, Frame48).CopyTo(_history.AsSpan(Taps - 1));
            for (int i = 0; i < Frame16; i++)
                output[i] = System.Numerics.Tensors.TensorPrimitives.Dot(_history.AsSpan(i * 3, Taps), Filter);
            Array.Copy(_history, Frame48, _history, 0, Taps - 1);
        }
    }
}
