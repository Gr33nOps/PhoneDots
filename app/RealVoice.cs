using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.ML.OnnxRuntime;

namespace PhoneDots;

/// <summary>
/// Re-speaks what you say in another person's voice, on the processor. MeanVC 2's three networks do the work: one hears
/// the words, one draws how the chosen person would say them, and one turns that drawing into sound.
///
/// Sound is converted in 80 ms blocks. The last network makes slightly different waves each time it runs, so every block
/// is slid by up to 7 ms to where it fits the one before best, and blended into it. That is what keeps the voice smooth.
/// </summary>
public sealed class RealVoice : IDisposable
{
    // Rows are 10 ms. The numbers belong to the shapes of the exported models.
    private const int Rows = 8, Frame16 = 160, Frame48 = 480, Block = Rows * Frame16;
    private const int HearRows = 11, Words = 256, Step = 4, Bands = 80;
    private const int Past = 16, Ahead = 3, Shown = Past + Rows + Ahead; // what the sound network sees
    private const int Pieces = 14, PieceSize = 640, PiecesBefore = 3;
    private const int Slide = 120, Blend = 160;
    private const int Position = 400; // the word model wants a place in time; standing still works as well as moving on
    private const int Delay = 23; // rows between what is heard and the same moment coming out
    private const int Warmup = 3; // earlier blocks played to the models when speech starts after silence
    private const int History = Block * (Warmup + 1) + SpeechPicture.Window;
    private const int LevelRows = 40;
    private const int SleepAfter = 25; // blocks of silence, two seconds, before the models rest
    private const int SmallestCushion = 3, LargestCushion = 12;
    private const float TypicalOutput = 0.08f;

    private readonly InferenceSession _hear, _speak, _sound;
    private readonly RunOptions _run = new();
    private readonly Thread _worker;
    private readonly AutoResetEvent _ready = new(false);
    private readonly object _sync = new();
    private volatile bool _stop;
    private volatile int _person;
    private volatile float _size = 1;

    // Written by the audio thread
    private readonly Downsampler _down = new();
    private readonly GapFiller _gaps = new();
    private readonly float[] _collect = new float[Block];
    private int _collected;

    // Shared, under _sync
    private readonly float[] _handover = new float[Block * 4];
    private int _waiting;
    private readonly float[] _queue = new float[Frame48 * 100];
    private int _queueStart, _queued, _cushion = SmallestCushion;
    private bool _playing;

    // Owned by the worker
    private readonly float[] _heard = new float[History];
    private readonly float[] _level = new float[LevelRows];
    private readonly SpeechPicture _picture = new();
    private readonly float[] _hearIn = new float[HearRows * Bands], _wordsOut = new float[2 * Words], _lastWords = new float[Words];
    private readonly long[] _position = { Position };
    private readonly float[] _attention = new float[6 * 4 * 4 * 128], _attentionOut = new float[6 * 4 * 4 * 128];
    private readonly float[] _tails = new float[6 * 256 * 8], _tailsOut = new float[6 * 256 * 8];
    private readonly float[] _wordRows = new float[(Step + Rows) * Words];
    private readonly float[] _speakWords = new float[2 * Step * Words], _noise = new float[2 * Step * Bands], _who = new float[Words];
    private readonly float[] _memory = new float[2 * 2 * 24 * 64], _memoryOut = new float[2 * 2 * 24 * 64];
    private readonly float[] _drawn = new float[Step * Bands], _shown = new float[Shown * Bands];
    private readonly float[] _pieces = new float[Pieces * PieceSize], _wave = new float[(Pieces + 3) * Frame16], _weight = new float[(Pieces + 3) * Frame16];
    private readonly float[] _tail = new float[Blend], _out16 = new float[Block], _out = new float[Block * 3];
    private readonly Upsampler _up = new();
    private readonly float[] _people;
    private readonly OrtValue[] _hearInputs, _hearOutputs, _speakInputs, _speakOutputs, _soundInputs, _soundOutputs;
    private readonly Random _random = new(1);
    private float _speechIn, _speechOut = TypicalOutput, _gate;
    private bool _asleep = true, _waking, _hasTail;
    private int _silentBlocks;

    /// <summary>Raised on the worker thread if conversion stops working.</summary>
    public event Action<Exception>? Failed;

    /// <summary>Typical and slowest time to convert one 80 ms block, in milliseconds.</summary>
    public double AverageMs { get; private set; }
    public double SlowestMs { get; private set; }
    public int Underruns { get; private set; }

    public static string Folder => Path.Combine(AppContext.BaseDirectory, "voices");

    private RealVoice(int threads)
    {
        OrtEnv.Instance().DisableTelemetryEvents(); // nothing about this app is anybody else's business
        using var options = new SessionOptions
        {
            IntraOpNumThreads = threads,
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
        };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0"); // rest between blocks instead of waiting busily
        _hear = new InferenceSession(Path.Combine(Folder, "hear.onnx"), options);
        _speak = new InferenceSession(Path.Combine(Folder, "speak.onnx"), options);
        _sound = new InferenceSession(Path.Combine(Folder, "sound.onnx"), options);
        var people = File.ReadAllBytes(Path.Combine(Folder, "people.bin"));
        _people = new float[people.Length / 4];
        Buffer.BlockCopy(people, 0, _people, 0, people.Length);

        _hearInputs = new[] { Tensor(_hearIn, 1, HearRows, Bands), Tensor(_position), Tensor(_attention, 6, 4, 4, 128), Tensor(_tails, 6, 1, 256, 8) };
        _hearOutputs = new[] { Tensor(_wordsOut, 1, 2, Words), Tensor(_attentionOut, 6, 4, 4, 128), Tensor(_tailsOut, 6, 1, 256, 8) };
        _speakInputs = new[] { Tensor(_speakWords, 1, 2 * Step, Words), Tensor(_noise, 1, 2 * Step, Bands), Tensor(_who, 1, Words), Tensor(_memory, 2, 2, 24, 64) };
        _speakOutputs = new[] { Tensor(_drawn, 1, Step, Bands), Tensor(_memoryOut, 2, 2, 24, 64) };
        _soundInputs = new[] { Tensor(_shown, 1, Shown, Bands) };
        _soundOutputs = new[] { Tensor(_pieces, Pieces, PieceSize) };

        for (int p = 0; p < Pieces; p++)
            for (int i = 0; i < PieceSize; i++)
            {
                double w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / PieceSize);
                _weight[p * Frame16 + i] += (float)(w * w);
            }

        // The first runs are slow; do them here, not in the middle of a sentence
        Reset();
        for (int i = 0; i < 4; i++) Speak(0);
        var clock = Stopwatch.StartNew();
        const int tries = 8;
        for (int i = 0; i < tries; i++) Speak(0);
        AverageMs = clock.Elapsed.TotalMilliseconds / tries;
        Reset();

        _worker = new Thread(Work) { IsBackground = true, Name = "RealVoice", Priority = ThreadPriority.AboveNormal };
    }

    /// <summary>Loads the models. A slow processor gets more threads; one thread is steadier where it is enough.</summary>
    public static RealVoice Load()
    {
        var voice = new RealVoice(1);
        int threads = Math.Min(4, Environment.ProcessorCount / 2);
        if (voice.AverageMs > 40 && threads > 1)
        {
            voice.Dispose();
            voice = new RealVoice(threads);
        }
        if (voice.AverageMs > Rows * 10 * 0.8)
        {
            Log.Write($"Real voice takes {voice.AverageMs:F0} ms for {Rows * 10} ms of sound");
            voice.Dispose();
            throw new NotSupportedException("This processor is too slow for real voices");
        }
        voice._worker.Start();
        return voice;
    }

    // A tensor without dimensions holds a single number
    private static OrtValue Tensor<T>(T[] data, params long[] shape) where T : unmanaged => OrtValue.CreateTensorValueFromMemory(data, shape);

    /// <summary>Chooses who speaks. A size above 1 makes that person smaller: a higher voice from a shorter throat.</summary>
    public void Choose(int person, float size)
    {
        _person = person;
        _size = size;
    }

    /// <summary>Takes one 10 ms frame and replaces it with converted sound from about 0.3 s earlier.</summary>
    public void Process(float[] mono)
    {
        _down.Process(mono, _collect.AsSpan(_collected, Frame16));
        _collected += Frame16;
        lock (_sync)
        {
            if (_collected == Block)
            {
                _collected = 0;
                if (_waiting < _handover.Length) // full means the PC stood still for a third of a second
                {
                    _collect.CopyTo(_handover, _waiting);
                    _waiting += Block;
                }
                _ready.Set();
            }

            if (_playing && _queued >= Frame48)
            {
                Dequeue(mono);
                // Late blocks leave extra delay behind; win it back during silence
                if (_queued > (Rows + _cushion + 3) * Frame48 && Peak(mono) < 0.0005f) Dequeue(mono);
            }
            else
            {
                if (_playing)
                {
                    Underruns++;
                    _cushion = Math.Min(_cushion + 3, LargestCushion); // this PC needs more room
                }
                _playing = false;
                Array.Clear(mono);
            }
        }
        _gaps.Process(mono);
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
                _queued = _cushion * Frame48;
                _playing = true;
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
                while (true)
                {
                    if (_stop) return;
                    lock (_sync)
                    {
                        if (_waiting == 0) break;
                        Array.Copy(_heard, Block, _heard, 0, History - Block);
                        Array.Copy(_handover, 0, _heard, History - Block, Block);
                        Array.Copy(_handover, Block, _handover, 0, _waiting -= Block);
                    }
                    long start = Stopwatch.GetTimestamp();
                    Convert();
                    if (_waking)
                    {
                        // What was just heard comes out two blocks from now; until then there is time to get going
                        Enqueue(_out);
                        Wake();
                        continue;
                    }
                    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (!_asleep) AverageMs += (ms - AverageMs) * 0.05;
                    SlowestMs = Math.Max(SlowestMs, ms);
                    Enqueue(_out);
                }
            }
        }
        catch (Exception ex)
        {
            if (!_stop) Failed?.Invoke(ex);
        }
    }

    private void Convert()
    {
        Array.Copy(_level, Rows, _level, 0, LevelRows - Rows);
        for (int r = 0; r < Rows; r++)
        {
            var row = _heard.AsSpan(History - Block + r * Frame16, Frame16);
            _level[LevelRows - Rows + r] = MathF.Sqrt(System.Numerics.Tensors.TensorPrimitives.SumOfSquares(row) / Frame16);
        }
        TrackSpeechLevel();

        // The models say something even when they hear nothing, so silence is never passed to them
        float open = Math.Max(0.0004f, _speechIn * 0.025f); // -32 dB below your usual level
        bool silent = true;
        for (int r = LevelRows - Delay - 8; r < LevelRows; r++) silent &= _level[r] < open;
        _silentBlocks = silent ? _silentBlocks + 1 : 0;
        if (_silentBlocks >= SleepAfter) _asleep = true;
        _waking = _asleep && !silent;
        if (_asleep)
        {
            _gate = 0;
            Array.Clear(_out16);
            _up.Process(_out16, _out);
            return;
        }
        Speak(0);

        float gain = _speechIn > 0 ? Math.Clamp(_speechIn / _speechOut, 0.01f, 6f) : 1f;
        double energy = 0;
        int count = 0;
        for (int r = 0; r < Rows; r++)
        {
            // Open 40 ms before speech and close 80 ms after it
            int at = LevelRows - 1 - Delay + r;
            bool speech = false;
            for (int k = at - 8; k <= at + 4; k++) speech |= _level[k] >= open;
            for (int i = r * Frame16; i < (r + 1) * Frame16; i++)
            {
                _gate += ((speech ? 1 : 0) - _gate) * 0.012f;
                if (_level[at] >= open) { energy += _out16[i] * _out16[i]; count++; }
                _out16[i] *= _gate * gain;
            }
        }
        if (count > 0)
        {
            float rms = MathF.Sqrt((float)(energy / count));
            if (rms > 0.01f) _speechOut += (rms - _speechOut) * 0.04f;
        }
        _up.Process(_out16, _out);
    }

    /// <summary>Starts the models again with the last moments they slept through.</summary>
    private void Wake()
    {
        _asleep = _waking = false;
        Reset();
        for (int back = Warmup; back >= 0; back--) Speak(back, silently: back > 0);
    }

    /// <summary>Forgets what was said before, as if this person had been silent until now.</summary>
    private void Reset()
    {
        Array.Clear(_attention);
        Array.Clear(_tails);
        Array.Clear(_memory);
        Array.Clear(_lastWords);
        Array.Clear(_wordRows);
        Array.Fill(_shown, -1f);
        for (int i = 0; i < _noise.Length; i++) _noise[i] = Gaussian();
        _hasTail = false;
    }

    /// <summary>Converts one block of what was heard, the newest or one a few blocks back, into _out16.</summary>
    private void Speak(int blocksBack, bool silently = false)
    {
        Array.Copy(_people, _person * Words, _who, 0, Words);
        int end = History - blocksBack * Block;
        for (int r = 0; r < HearRows; r++)
        {
            int start = end - SpeechPicture.Window - (HearRows - 1 - r) * SpeechPicture.Hop;
            if (start < 0) Array.Fill(_hearIn, -15.9f, r * Bands, Bands);
            else _picture.Read(_heard.AsSpan(start, SpeechPicture.Window), _hearIn.AsSpan(r * Bands, Bands));
        }
        _hear.Run(_run, HearNames, _hearInputs, HearResults, _hearOutputs);
        _attentionOut.CopyTo(_attention, 0);
        _tailsOut.CopyTo(_tails, 0);

        // Words arrive every 40 ms; the rows in between are filled in evenly
        Array.Copy(_wordRows, Rows * Words, _wordRows, 0, Step * Words);
        for (int r = 0; r < Rows; r++)
        {
            float t = r % 4 / 4f; // each step of the next network starts right on a word, as in its training
            var from = r < 4 ? _lastWords.AsSpan() : _wordsOut.AsSpan(0, Words);
            var to = _wordsOut.AsSpan(r < 4 ? 0 : Words, Words);
            var row = _wordRows.AsSpan((Step + r) * Words, Words);
            for (int i = 0; i < Words; i++) row[i] = from[i] + (to[i] - from[i]) * t;
        }
        Array.Copy(_wordsOut, Words, _lastWords, 0, Words);

        for (int half = 0; half < 2; half++)
        {
            Array.Copy(_wordRows, half * Step * Words, _speakWords, 0, _speakWords.Length);
            Array.Copy(_noise, Step * Bands, _noise, 0, Step * Bands);
            for (int i = Step * Bands; i < _noise.Length; i++) _noise[i] = Gaussian();
            _speak.Run(_run, SpeakNames, _speakInputs, SpeakResults, _speakOutputs);
            _memoryOut.CopyTo(_memory, 0);
            Array.Copy(_shown, Step * Bands, _shown, 0, _shown.Length - Step * Bands);
            for (int r = 0; r < Step; r++) Resize(_drawn.AsSpan(r * Bands, Bands), _shown.AsSpan((Shown - Step + r) * Bands, Bands));
        }

        if (silently) return;
        _sound.Run(_run, SoundNames, _soundInputs, SoundResults, _soundOutputs);
        Join();
    }

    private static readonly string[] HearNames = { "sound", "position", "memory", "tail" }, HearResults = { "words", "memory_out", "tail_out" };
    private static readonly string[] SpeakNames = { "words", "noise", "who", "memory" }, SpeakResults = { "picture", "memory_out" };
    private static readonly string[] SoundNames = { "picture" }, SoundResults = { "pieces" };

    /// <summary>Moves everything in one row of the drawing up or down in pitch by the chosen size.</summary>
    private void Resize(Span<float> from, Span<float> to)
    {
        float size = _size;
        if (Math.Abs(size - 1) < 0.001f) { from.CopyTo(to); return; }
        for (int b = 0; b < Bands; b++)
        {
            double at = Math.Clamp(Band(BandHz(b) / size), 0, Bands - 1);
            int i = Math.Min((int)at, Bands - 2);
            float t = (float)(at - i);
            to[b] = from[i] * (1 - t) + from[i + 1] * t;
        }
    }

    // The drawing's bands: evenly spaced up to 1 kHz, then in even ratios up to 8 kHz
    private static readonly double Ratio = Math.Log(6.4) / 27, BandStep = (15 + Math.Log(8) / Ratio) / (Bands + 1);
    private static double BandHz(double band)
    {
        double mel = (band + 1) * BandStep;
        return mel < 15 ? mel * 200 / 3 : 1000 * Math.Exp(Ratio * (mel - 15));
    }
    private static double Band(double hz) => (hz < 1000 ? hz * 3 / 200 : 15 + Math.Log(hz / 1000) / Ratio) / BandStep - 1;

    /// <summary>Adds the overlapping pieces up and fits the result to the end of the block before.</summary>
    private void Join()
    {
        Array.Clear(_wave);
        for (int p = 0; p < Pieces; p++)
            System.Numerics.Tensors.TensorPrimitives.Add(_wave.AsSpan(p * Frame16, PieceSize), _pieces.AsSpan(p * PieceSize, PieceSize), _wave.AsSpan(p * Frame16, PieceSize));
        int from = PiecesBefore * Frame16 + PieceSize / 2 - Slide;
        for (int i = from; i < from + 2 * Slide + Block + Blend; i++) _wave[i] /= _weight[i];

        int slide = Slide;
        if (_hasTail)
        {
            float best = float.MinValue;
            for (int d = 0; d <= 2 * Slide; d++)
            {
                var here = _wave.AsSpan(from + d, Blend);
                float fit = System.Numerics.Tensors.TensorPrimitives.Dot(here, _tail)
                            / MathF.Sqrt(System.Numerics.Tensors.TensorPrimitives.SumOfSquares(here) + 1e-5f);
                if (fit > best) (best, slide) = (fit, d);
            }
        }
        var wave = _wave.AsSpan(from + slide);
        for (int i = 0; i < Block; i++)
        {
            float y = wave[i];
            if (_hasTail && i < Blend)
            {
                float s = MathF.Sin(MathF.PI / 2 * (i + 0.5f) / Blend);
                y = y * s * s + _tail[i] * (1 - s * s);
            }
            _out16[i] = y;
        }
        wave.Slice(Block, Blend).CopyTo(_tail);
        _hasTail = true;
    }

    /// <summary>Follows how loud you speak over a second or so. The converted voice is brought to the same level.</summary>
    private void TrackSpeechLevel()
    {
        float loudest = 0;
        for (int r = LevelRows - Rows; r < LevelRows; r++) loudest = Math.Max(loudest, _level[r]);
        if (loudest < 0.0006f) return;
        if (_speechIn == 0) _speechIn = loudest * 0.7f;
        else if (loudest > _speechIn * 0.25f) _speechIn += (loudest * 0.7f - _speechIn) * (loudest * 0.7f > _speechIn ? 0.10f : 0.03f);
        else _speechIn *= 0.998f; // someone speaking much more quietly is let in after a while
    }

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
        if (_worker.IsAlive) _worker.Join();
        foreach (var value in _hearInputs.Concat(_hearOutputs).Concat(_speakInputs).Concat(_speakOutputs).Concat(_soundInputs).Concat(_soundOutputs)) value.Dispose();
        _hear.Dispose();
        _speak.Dispose();
        _sound.Dispose();
        _run.Dispose();
        _ready.Dispose();
    }

    /// <summary>A low-pass filter at 7.6 kHz for sound at 48 kHz.</summary>
    private static float[] LowPass(int taps)
    {
        var h = new double[taps];
        for (int i = 0; i < taps; i++)
        {
            double x = i - (taps - 1) / 2.0, cutoff = 7600.0 / 48000;
            double sinc = x == 0 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * x) / (Math.PI * x);
            h[i] = sinc * (0.42 - 0.5 * Math.Cos(2 * Math.PI * i / (taps - 1)) + 0.08 * Math.Cos(4 * Math.PI * i / (taps - 1)));
        }
        double sum = h.Sum();
        return h.Select(v => (float)(v / sum)).ToArray();
    }

    /// <summary>48 kHz to 16 kHz.</summary>
    private sealed class Downsampler
    {
        private const int Taps = 95;
        private static readonly float[] Filter = LowPass(Taps);
        private readonly float[] _history = new float[Taps - 1 + Frame48];

        public void Process(float[] input, Span<float> output)
        {
            input.AsSpan(0, Frame48).CopyTo(_history.AsSpan(Taps - 1));
            for (int i = 0; i < Frame16; i++)
                output[i] = System.Numerics.Tensors.TensorPrimitives.Dot(_history.AsSpan(i * 3, Taps), Filter);
            Array.Copy(_history, Frame48, _history, 0, Taps - 1);
        }
    }

    /// <summary>16 kHz to 48 kHz.</summary>
    private sealed class Upsampler
    {
        private const int Taps = 48; // for each of the three samples made from one
        private static readonly float[][] Filters = MakeFilters();
        private readonly float[] _history = new float[Taps - 1 + Block];

        private static float[][] MakeFilters()
        {
            var all = LowPass(Taps * 3 - 1);
            var filters = new float[3][];
            for (int phase = 0; phase < 3; phase++)
            {
                filters[phase] = new float[Taps];
                for (int i = 0; i < Taps; i++)
                    if (phase + 3 * i < all.Length) filters[phase][Taps - 1 - i] = all[phase + 3 * i] * 3;
            }
            return filters;
        }

        public void Process(float[] input, float[] output)
        {
            input.CopyTo(_history, Taps - 1);
            for (int i = 0; i < Block; i++)
                for (int phase = 0; phase < 3; phase++)
                    output[i * 3 + phase] = System.Numerics.Tensors.TensorPrimitives.Dot(_history.AsSpan(i, Taps), Filters[phase]);
            Array.Copy(_history, Block, _history, 0, Taps - 1);
        }
    }
}
