using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.ML.OnnxRuntime;

namespace PhoneDots;

/// <summary>
/// Re-speaks what you say in another person's voice, on the processor. Four networks do the work: one hears the words,
/// in any language, one hears the melody, one works out how the chosen person would say them, and one turns that into sound.
///
/// Sound is converted in 80 ms blocks, but every network remembers what it needs from the blocks before, so what comes
/// out is one unbroken recording. There are no joins to hide.
/// </summary>
public sealed class RealVoice : IDisposable
{
    // Rows are 10 ms. The numbers belong to the shapes of the exported models.
    private const int Rows = 8, Frame16 = 160, Frame48 = 480, Block = Rows * Frame16;
    private const int Lead = 80; // samples the word network hears again from the block before
    private const int Tokens = 4, LookAhead = 4, Again = 28, RoughTokens = 64 + Again - Tokens, WordSize = 768; // words come as four rows of numbers for each block
    private const int PastTokens = 72; // older than the ones worked out again with every block, now that what followed is known
    private const int PitchRows = 100, PitchFrom = 92 - 2 * LookAhead; // rows the melody network sees, and where the words' rows start in it
    private const int Window = 64, Ahead = 4, Drawn = 9, Bands = 192; // what the third network sees and draws
    private const int Upp = 400, SourceBefore = 2335;
    private const int Delay = 17 + 2 * LookAhead; // rows between what is heard and the same moment coming out
    private const int Warmup = 2; // earlier blocks played to the models when speech starts after silence
    private const int History = PitchRows * Frame16 + Lead + Warmup * Block;
    private const int LevelRows = 72;
    private const int OpenBefore = 6, OpenAfter = 32; // rows let through around speech, so soft word endings survive
    private const int SleepAfter = 25; // blocks of silence, two seconds, before the models rest
    private const int SmallestCushion = 3, LargestCushion = 12;
    private const int MelodyMemory = 600; // voiced rows, about ten seconds of talking
    private const int NewSpeaker = 100; // voiced rows, over a second, that decide whether somebody else is talking
    private const int PersonSize = 258; // 256 numbers that describe the voice, its usual pitch, and its rows for each block
    private const float SpeechLevel = 0.05f; // what the networks were trained on
    private const float TypicalOutput = 0.08f, LoudestOutput = 0.12f;
    private const float QuietestSpeech = 0.0001f;
    // A small person's sound is made with nine rows instead of eight and played that much faster, which shortens the throat
    private static readonly int[] NineRows = { 0, 1, 2, 3, 4, 4, 5, 6, 7 };

    private static float _usualPitch; // yours, kept when the voice is loaded again

    private readonly InferenceSession _hear, _melody, _speak;
    private readonly SoundMaker _sound;
    private readonly RunOptions _run = new();
    private readonly Thread _worker;
    private readonly AutoResetEvent _ready = new(false);
    private readonly object _sync = new();
    private volatile bool _stop;
    private volatile int _person;
    private volatile float _shift = 1;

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
    private readonly float[] _hearIn = new float[Lead + Block], _wordsOut = new float[Tokens * WordSize], _empty = new float[PastTokens + Again];
    private readonly OrtValue[][] _hearInputs, _hearOutputs; // two sets of memories, written and read in turns
    private readonly float[] _pitchIn = new float[PitchRows * Frame16], _pitchHz = new float[PitchRows + 1], _pitchSure = new float[PitchRows + 1];
    private readonly OrtValue[] _pitchInputs, _pitchOutputs;
    private readonly float[] _words = new float[Window * WordSize], _silence = new float[WordSize], _who = new float[256], _latent = new float[Bands * Drawn];
    private readonly long[] _steps = new long[Window];
    private readonly float[] _hz = new float[Window];
    private readonly OrtValue[] _speakInputs, _speakOutputs;
    private readonly float[] _source = new float[SourceBefore + Drawn * Upp];
    private readonly float[] _voiced = new float[MelodyMemory], _sorted = new float[MelodyMemory], _recent = new float[NewSpeaker];
    private readonly float[] _out = new float[Block * 3];
    private readonly Resampler _normal = new(6, 5), _small = new(16, 15);
    private readonly float[] _people;
    private readonly Random _random = new(1);
    private int _turn, _blocksHeard, _voicedCount, _speaking = -1;
    private float _lastHz, _median;
    private double _phase;
    private float _speechIn, _speechOut = TypicalOutput, _gate;
    private bool _asleep = true, _waking;
    private int _silentBlocks, _reported;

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
        _melody = new InferenceSession(Path.Combine(Folder, "melody.onnx"), options);
        _speak = new InferenceSession(Path.Combine(Folder, "speak.onnx"), options);
        _sound = new SoundMaker(new InferenceSession(Path.Combine(Folder, "sound.onnx"), options), _source, _who);
        var people = File.ReadAllBytes(Path.Combine(Folder, "people.bin"));
        _people = new float[people.Length / 4];
        Buffer.BlockCopy(people, 0, _people, 0, people.Length);

        var rough = new[] { new float[RoughTokens * WordSize], new float[RoughTokens * WordSize] };
        var past = new[] { new float[24 * 12 * PastTokens * 64], new float[24 * 12 * PastTokens * 64] };
        OrtValue Rough(int i) => Tensor(rough[i], 1, RoughTokens, WordSize);
        OrtValue Past(int i) => Tensor(past[i], 24, 12, PastTokens, 64);
        _hearInputs = new[] { 0, 1 }.Select(i => new[] { Tensor(_hearIn, 1, Lead + Block), Rough(i), Past(i), Tensor(_empty, PastTokens + Again) }).ToArray();
        _hearOutputs = new[] { 1, 0 }.Select(i => new[] { Tensor(_wordsOut, 1, Tokens, WordSize), Rough(i), Past(i) }).ToArray();
        _pitchInputs = new[] { Tensor(_pitchIn, 1, PitchRows * Frame16) };
        _pitchOutputs = new[] { Tensor(_pitchHz, 1, PitchRows + 1), Tensor(_pitchSure, 1, PitchRows + 1) };
        _speakInputs = new[] { Tensor(_words, 1, Window, WordSize), Tensor(_steps, 1, Window), Tensor(_who, 1, 256) };
        _speakOutputs = new[] { Tensor(_latent, 1, Bands, Drawn) };

        // The first runs are slow; do them here, not in the middle of a sentence. They also show what silence looks like.
        Reset();
        for (int i = 0; i < 12; i++) Speak(0);
        Array.Copy(_wordsOut, _silence, WordSize);
        for (_person = _people.Length / PersonSize - 1; ; _person--)
        {
            Reset();
            for (int i = 0; i < 3; i++) Speak(0);
            _sound.Settle(_person);
            if (_person == 0) break;
        }
        var clock = Stopwatch.StartNew();
        const int tries = 8;
        for (int i = 0; i < tries; i++) Speak(0);
        AverageMs = clock.Elapsed.TotalMilliseconds / tries;
        // Silence is ready at once but speech takes this long, so that much must be waiting when you start to talk
        _cushion = Math.Clamp((int)Math.Ceiling(AverageMs / 10) + 2, SmallestCushion, LargestCushion);
        Reset();

        _worker = new Thread(Work) { IsBackground = true, Name = "RealVoice", Priority = ThreadPriority.AboveNormal };
    }

    /// <summary>Loads the models. A slow processor gets more threads; fewer leave more for everything else.</summary>
    public static RealVoice Load()
    {
        int cores = Math.Max(1, Environment.ProcessorCount / 2);
        var voice = new RealVoice(Math.Min(2, cores));
        if (voice.AverageMs > 45 && cores > 2)
        {
            voice.Dispose();
            voice = new RealVoice(Math.Min(6, cores));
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

    /// <summary>Chooses who speaks, and how many semitones above or below their usual pitch.</summary>
    public void Choose(int person, float semitones)
    {
        _person = person;
        _shift = MathF.Pow(2, semitones / 12);
    }

    /// <summary>Takes one 10 ms frame and replaces it with converted sound from about a third of a second earlier.</summary>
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
                        // What was just heard comes out with the next block; until then there is time to get going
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
        float open = Math.Max(QuietestSpeech, _speechIn * 0.01f); // 40 dB below your usual level
        bool silent = true;
        for (int r = LevelRows - Delay - OpenAfter; r < LevelRows; r++) silent &= _level[r] < open;
        _silentBlocks = silent ? _silentBlocks + 1 : 0;
        if (_silentBlocks >= SleepAfter && !_asleep)
        {
            _asleep = true;
            if (Underruns > _reported) Log.Write($"Real voice was late {(_reported = Underruns)} times: {AverageMs:F0} ms usually, {SlowestMs:F0} ms at most, for {Rows * 10} ms of sound");
        }
        _waking = _asleep && !silent;
        if (_asleep)
        {
            _gate = 0;
            Array.Clear(_out);
            return;
        }
        Speak(0);

        float gain = _speechIn > 0 ? Math.Clamp(Math.Min(_speechIn, LoudestOutput) / _speechOut, 0.01f, 6f) : 1f;
        double energy = 0;
        int count = 0;
        for (int r = 0; r < Rows; r++)
        {
            int at = LevelRows - 1 - Delay + r;
            bool speech = false;
            for (int k = at - OpenAfter; k <= at + OpenBefore; k++) speech |= _level[k] >= open;
            for (int i = r * Frame48; i < (r + 1) * Frame48; i++)
            {
                _gate += speech ? (1 - _gate) * 0.004f : -_gate * 0.00033f; // opens at once, fades out over a tenth of a second
                if (_level[at] >= open) { energy += _out[i] * _out[i]; count++; }
                _out[i] *= _gate * gain;
            }
        }
        if (count > 0)
        {
            float rms = MathF.Sqrt((float)(energy / count));
            if (rms > 0.01f) _speechOut += (rms - _speechOut) * 0.04f;
        }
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
        _blocksHeard = 0;
        for (int r = 0; r < Window; r++) _silence.CopyTo(_words, r * WordSize);
        Array.Fill(_steps, 1L);
        Array.Clear(_hz);
        Array.Clear(_source);
        _sound.Reset(Math.Max(_speaking, 0));
    }

    /// <summary>Converts one block of what was heard, the newest or one a few blocks back, into _out.</summary>
    private void Speak(int blocksBack, bool silently = false)
    {
        int person = _person;
        int rows = (int)_people[person * PersonSize + 257];
        if (person != _speaking)
        {
            Array.Copy(_people, person * PersonSize, _who, 0, 256);
            if (rows != _sound.Rows) { _sound.Rows = rows; _normal.Reset(); _small.Reset(); _gate = 0; }
            _speaking = person;
        }

        int end = History - blocksBack * Block;
        float level = _speechIn > 0 ? Math.Clamp(SpeechLevel / _speechIn, 0.2f, 40f) : 1f;
        System.Numerics.Tensors.TensorPrimitives.Multiply(_heard.AsSpan(end - Block - Lead, Block + Lead), level, _hearIn);
        int nothing = Math.Max(0, PastTokens + Again - Tokens - Tokens * _blocksHeard++);
        Array.Clear(_empty);
        Array.Fill(_empty, -10000f, 0, nothing);
        _hear.Run(_run, HearNames, _hearInputs[_turn], HearResults, _hearOutputs[_turn]);
        _turn ^= 1;

        System.Numerics.Tensors.TensorPrimitives.Multiply(_heard.AsSpan(end - Lead - _pitchIn.Length, _pitchIn.Length), level, _pitchIn);
        _melody.Run(_run, MelodyNames, _pitchInputs, MelodyResults, _pitchOutputs);
        Span<float> melody = stackalloc float[Rows];
        for (int r = 0; r < Rows; r++)
        {
            float hz = _pitchHz[PitchFrom + r];
            if (_pitchSure[PitchFrom + r] > 0.06f && hz > 55 && hz < 900) Follow(_lastHz = hz);
            melody[r] = _lastHz > 0 ? _lastHz : 150; // breaths and hisses keep the pitch of the vowel before
        }

        // Your usual pitch becomes this person's usual pitch; the ups and downs stay yours
        float target = _people[person * PersonSize + 256] * _shift * Rows / rows;
        float ratio = target / (_median > 0 ? _median : 150);
        Array.Copy(_words, rows * WordSize, _words, 0, (Window - rows) * WordSize);
        Array.Copy(_steps, rows, _steps, 0, Window - rows);
        Array.Copy(_hz, rows, _hz, 0, Window - rows);
        for (int r = 0; r < rows; r++)
        {
            int from = rows == Rows ? r : NineRows[r], to = Window - rows + r;
            Array.Copy(_wordsOut, from / 2 * WordSize, _words, to * WordSize, WordSize);
            _hz[to] = Math.Clamp(melody[from] * ratio, 50f, 1000f);
            _steps[to] = Step(_hz[to]);
        }
        if (silently) return;

        _speak.Run(_run, SpeakNames, _speakInputs, SpeakResults, _speakOutputs);

        // The vocal cords: one pure tone that never skips, and a little breath
        Array.Copy(_source, rows * Upp, _source, 0, SourceBefore);
        for (int r = 0; r < rows; r++)
        {
            double step = _hz[Window - Ahead - rows + r] / 40000.0;
            var row = _source.AsSpan(SourceBefore + r * Upp, Upp);
            for (int i = 0; i < Upp; i++)
            {
                _phase += step;
                row[i] = 0.1f * MathF.Sin((float)(2 * Math.PI * _phase)) + 0.003f * Gaussian();
            }
            _phase -= Math.Floor(_phase);
        }
        var made = _sound.Run(_run, _latent, Drawn);
        (rows == Rows ? _normal : _small).Process(made, _out);
    }

    private static readonly string[] HearNames = { "sound", "rough", "past", "empty" }, HearResults = { "words", "rough_out", "past_out" };
    private static readonly string[] MelodyNames = { "sound" }, MelodyResults = { "hz", "sure" };
    private static readonly string[] SpeakNames = { "words", "coarse", "who" }, SpeakResults = { "latent" };

    /// <summary>The network reads pitch as one of 255 steps, evenly spaced to the ear.</summary>
    private static long Step(float hz)
    {
        double low = Mel(50), high = Mel(1100);
        return (long)Math.Round(Math.Clamp((Mel(hz) - low) * 254 / (high - low) + 1, 1, 255));
        static double Mel(double f) => 1127 * Math.Log(1 + f / 700);
    }

    /// <summary>Keeps track of the pitch you usually speak at.</summary>
    private void Follow(float hz)
    {
        _voiced[_voicedCount++ % MelodyMemory] = hz;
        if (_voicedCount % 8 != 0 && _voicedCount > 8) return;
        if (_voicedCount >= NewSpeaker && _median > 0)
        {
            for (int i = 0; i < NewSpeaker; i++) _sorted[i] = _voiced[(_voicedCount - NewSpeaker + i) % MelodyMemory];
            Array.Copy(_sorted, _recent, NewSpeaker);
            Array.Sort(_sorted, 0, NewSpeaker);
            float recent = _sorted[NewSpeaker / 2];
            if (MathF.Abs(MathF.Log2(recent / _median)) > 5 / 12f)
            {
                // Somebody else is talking: forget the pitch learnt so far
                Array.Copy(_recent, _voiced, NewSpeaker);
                _voicedCount = NewSpeaker;
                _usualPitch = 0;
                _median = recent;
            }
        }
        int count = Math.Min(_voicedCount, MelodyMemory);
        Array.Copy(_voiced, _sorted, count);
        Array.Sort(_sorted, 0, count);
        float now = _sorted[count / 2];
        if (_usualPitch > 0 && count < MelodyMemory) // lean on what is known from before until enough was heard
            now = MathF.Exp((MathF.Log(now) * count + MathF.Log(_usualPitch) * (MelodyMemory - count)) / MelodyMemory);
        _median = _median > 0 ? _median + (now - _median) * (count < 100 ? 0.3f : 0.05f) : now;
        if (count >= MelodyMemory / 2) _usualPitch = _median;
    }

    /// <summary>Follows how loud you speak over a second or so. The converted voice is brought to the same level.</summary>
    private void TrackSpeechLevel()
    {
        float loudest = 0;
        for (int r = LevelRows - Rows; r < LevelRows; r++) loudest = Math.Max(loudest, _level[r]);
        if (loudest < QuietestSpeech * 1.5f) return;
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
        foreach (var value in _hearInputs.Concat(_hearOutputs).Append(_pitchInputs).Append(_pitchOutputs).Append(_speakInputs).Append(_speakOutputs).SelectMany(v => v)) value.Dispose();
        _hear.Dispose();
        _melody.Dispose();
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

    /// <summary>Raises the sample rate by a simple fraction.</summary>
    private sealed class Resampler
    {
        private const int Taps = 48; // for each sample made
        private readonly int _up, _down;
        private readonly float[][] _filters;
        private readonly float[] _history = new float[Taps - 1 + Drawn * Upp];

        public Resampler(int up, int down)
        {
            (_up, _down) = (up, down);
            _filters = new float[up][];
            for (int phase = 0; phase < up; phase++)
            {
                var filter = new double[Taps];
                for (int i = 0; i < Taps; i++)
                {
                    double x = i - (Taps / 2 - 1) - phase / (double)up, edge = Math.Cos(Math.PI * x / Taps);
                    double sinc = x == 0 ? 0.95 : Math.Sin(Math.PI * 0.95 * x) / (Math.PI * x);
                    filter[i] = sinc * edge * edge;
                }
                double sum = filter.Sum();
                _filters[phase] = filter.Select(v => (float)(v / sum)).ToArray();
            }
        }

        public void Reset() => Array.Clear(_history);

        public void Process(float[] input, float[] output)
        {
            input.CopyTo(_history, Taps - 1);
            for (int i = 0; i < output.Length; i++)
            {
                int at = i * _down;
                output[i] = System.Numerics.Tensors.TensorPrimitives.Dot(_history.AsSpan(at / _up, Taps), _filters[at % _up]);
            }
            Array.Copy(_history, input.Length, _history, 0, Taps - 1);
        }
    }

    /// <summary>The last network. It keeps the end of every layer from one block to the next instead of making it twice.</summary>
    private sealed class SoundMaker : IDisposable
    {
        private readonly InferenceSession _session;
        private readonly float[][][] _memory = new float[2][][];
        private readonly string[] _inputs, _outputs;
        private readonly float[][] _latents, _sounds;
        private readonly OrtValue[][] _in, _results; // for eight and nine rows, each with the memories in both orders
        private readonly Dictionary<int, float[][]> _settled = new();
        private int _turn;

        public int Rows { get; set; } = RealVoice.Rows;

        public SoundMaker(InferenceSession session, float[] source, float[] who)
        {
            _session = session;
            var memories = session.InputNames.Skip(3).ToArray();
            _inputs = new[] { "latent", "source", "who" }.Concat(memories).ToArray();
            _outputs = new[] { "sound" }.Concat(memories.Select(m => m + "_out")).ToArray();
            var shapes = memories.Select(m => session.InputMetadata[m].Dimensions.Select(d => (long)d).ToArray()).ToArray();
            for (int t = 0; t < 2; t++) _memory[t] = shapes.Select(s => new float[s.Aggregate(1L, (a, b) => a * b)]).ToArray();
            _latents = new[] { new float[Bands * RealVoice.Rows], new float[Bands * Drawn] };
            _sounds = new[] { new float[RealVoice.Rows * Upp], new float[Drawn * Upp] };
            _in = new OrtValue[4][];
            _results = new OrtValue[4][];
            for (int k = 0; k < 4; k++)
            {
                int size = k / 2, turn = k % 2, rows = RealVoice.Rows + size;
                OrtValue[] Memories(int t) => shapes.Select((s, i) => Tensor(_memory[t][i], s)).ToArray();
                _in[k] = new[]
                {
                    Tensor(_latents[size], 1, Bands, rows),
                    OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, source.AsMemory(0, SourceBefore + rows * Upp), new long[] { 1, SourceBefore + rows * Upp }),
                    Tensor(who, 1, 256)
                }.Concat(Memories(turn)).ToArray();
                _results[k] = new[] { Tensor(_sounds[size], 1, rows * Upp) }.Concat(Memories(1 - turn)).ToArray();
            }
        }

        /// <summary>Remembers how the memories look after a silence, so speech can start from there without a burst.</summary>
        public void Settle(int person) => _settled[person] = _memory[_turn].Select(m => (float[])m.Clone()).ToArray();

        public void Reset(int person)
        {
            _settled.TryGetValue(person, out var settled);
            for (int i = 0; i < _memory[_turn].Length; i++)
            {
                if (settled == null) Array.Clear(_memory[_turn][i]);
                else settled[i].CopyTo(_memory[_turn][i], 0);
            }
        }

        /// <summary>Turns the last rows of the drawing into sound.</summary>
        public float[] Run(RunOptions options, float[] drawn, int width)
        {
            int size = Rows - RealVoice.Rows;
            for (int b = 0; b < Bands; b++) Array.Copy(drawn, (b + 1) * width - Rows, _latents[size], b * Rows, Rows);
            _session.Run(options, _inputs, _in[size * 2 + _turn], _outputs, _results[size * 2 + _turn]);
            _turn ^= 1;
            return _sounds[size];
        }

        public void Dispose()
        {
            foreach (var value in _in.Concat(_results).SelectMany(v => v)) value.Dispose();
            _session.Dispose();
        }
    }
}
