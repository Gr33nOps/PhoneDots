using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using SoundTouch;

namespace PhoneDots;

public enum NoiseRemoval { Off, Light, Strong }

// Saved in the settings file as numbers: add new ones at the end
public enum VoiceEffect { None, Deep, High, Robot, Radio, Woman, WarmWoman, BrightWoman, Man, DeepMan, CalmMan }

/// <summary>
/// Everything that happens to the phone's audio before it reaches the cable: noise removal, voice effect,
/// boost, noise gate, volume and mute. Mute and volume live here because VB-Cable ignores the Windows ones.
/// Settings can be changed from any thread and apply from the next 10 ms frame.
/// </summary>
public sealed class VoiceProcessor : IDisposable
{
    public const int SampleRate = 48000;
    public const int FrameSize = SampleRate / 100; // 10 ms, the only size RNNoise accepts
    public const int AutoBoost = -1;

    private const int HoldFrames = 25; // keep the gate open 250 ms after speech so word endings survive
    private const float ReleaseStep = 0.1f; // then fade out over 100 ms
    private const float Knee = 0.8f;
    private const float AutoTarget = 0.1f; // -20 dB RMS, a normal speaking level on calls
    private const float AutoMaxGain = 16f; // +24 dB
    private const int SlowFrameLimit = 30;

    [DllImport("rnnoise")] private static extern IntPtr rnnoise_create(IntPtr model);
    [DllImport("rnnoise")] private static extern void rnnoise_destroy(IntPtr state);
    [DllImport("rnnoise")] private static extern float rnnoise_process_frame(IntPtr state, float[] output, float[] input);

    private readonly object _sync = new();
    private readonly float[] _mono = new float[FrameSize];
    private IntPtr _rnnoise;
    private DeepFilter? _deepFilter;
    private bool _loadingDeepFilter;
    private bool _disposed;
    private int _slowFrames, _framesSinceSlow;
    private SoundTouchProcessor? _pitch;
    private double _pitchSemitones;
    private readonly RobotEffect _robot = new();
    private readonly RadioEffect _radio = new();
    private RealVoice? _realVoice;
    private bool _loadingRealVoice;
    private int _realVoiceLoads;
    private float _gateGain = 1f, _autoGain = 1f, _noiseFloor = 0.001f, _outputGain;
    private int _hold;

    private volatile NoiseRemoval _noiseRemoval;
    private volatile VoiceEffect _effect;
    private volatile int _pitchShift;
    private volatile int _gateLevel;
    private volatile int _boostDb;
    private volatile float _volume = 1f;
    private volatile bool _muted;
    private volatile float _outputPeak;
    private volatile bool _gateOpen = true;

    /// <summary>Raised on a worker thread when DeepFilterNet can't be used and RNNoise takes over.</summary>
    public event Action<string>? StrongRemovalFailed;

    /// <summary>Receives every finished mono frame, exactly as listeners hear it. Must return quickly.</summary>
    public Action<float[]>? OutputTap { get; set; }

    public NoiseRemoval NoiseRemoval
    {
        get => _noiseRemoval;
        set
        {
            _noiseRemoval = value;
            if (value == NoiseRemoval.Strong) LoadDeepFilter();
        }
    }

    public VoiceEffect Effect
    {
        get => _effect;
        set
        {
            _effect = value;
            UseRealVoice();
        }
    }

    /// <summary>Raises or lowers the chosen real voice, in semitones.</summary>
    public int PitchShift { get => _pitchShift; set { _pitchShift = value; UseRealVoice(); } }

    /// <summary>Raised on a worker thread when real voices can't be used on this PC.</summary>
    public event Action<string>? RealVoiceFailed;

    /// <summary>Raised on a worker thread when real voices have finished loading.</summary>
    public event Action? RealVoiceReady;

    public bool LoadingRealVoice => _loadingRealVoice;

    /// <summary>For diagnostics: how the converter is keeping up.</summary>
    public string RealVoiceStats => _realVoice is { } v ? $"{v.AverageMs:F0} ms average, {v.SlowestMs:F0} ms slowest per 100 ms, {v.Underruns} gaps" : "off";

    /// <summary>0 = off, 1 = low, 2 = medium, 3 = high.</summary>
    public int GateLevel { get => _gateLevel; set => _gateLevel = value; }

    /// <summary>Fixed boost in dB, or <see cref="AutoBoost"/>.</summary>
    public int BoostDb { get => _boostDb; set => _boostDb = value; }

    /// <summary>0 to 1.</summary>
    public float Volume { get => _volume; set => _volume = Math.Clamp(value, 0f, 1f); }

    /// <summary>While true the cable receives pure silence.</summary>
    public bool Muted { get => _muted; set => _muted = value; }

    public float OutputPeak => _outputPeak;
    public bool GateOpen => _gateOpen;

    /// <summary>Turns one frame of the phones' sound into what listeners hear, as interleaved stereo.</summary>
    public void Process(ReadOnlySpan<float> mixed, Span<float> stereo)
    {
        lock (_sync)
        {
            if (_disposed) { stereo.Clear(); return; }
            mixed.CopyTo(_mono);
            bool real = VoiceCatalog.Get(_effect).IsReal;
            ApplyNoiseRemoval(real);
            if (real)
            {
                // Until the voice is ready, silence: your own voice must not slip out
                if (_realVoice != null) _realVoice.Process(_mono);
                else Array.Clear(_mono);
            }

            float level = 0f, energy = 0f;
            foreach (float x in _mono)
            {
                level = Math.Max(level, Math.Abs(x));
                energy += x * x;
            }
            float gateFrom = _gateGain, gateTo = _gateGain = NextGateGain(level);
            float boostFrom = _autoGain, boostTo = NextBoost(MathF.Sqrt(energy / FrameSize));
            float outFrom = _outputGain, outTo = _outputGain = _muted ? 0f : _volume;

            ApplyEffect();

            float peak = 0f;
            for (int i = 0; i < FrameSize; i++)
            {
                // Every gain ramps across the frame, so nothing clicks
                float t = (i + 1f) / FrameSize;
                float y = SoftLimit(_mono[i] * (boostFrom + (boostTo - boostFrom) * t))
                          * (gateFrom + (gateTo - gateFrom) * t) * (outFrom + (outTo - outFrom) * t);
                _mono[i] = stereo[2 * i] = stereo[2 * i + 1] = y;
                peak = Math.Max(peak, Math.Abs(y));
            }
            _outputPeak = peak;
            OutputTap?.Invoke(_mono);
        }
    }

    private void ApplyNoiseRemoval(bool forRealVoice)
    {
        var mode = _noiseRemoval;
        // A real voice would try to pronounce background noise, so it always gets at least the light removal
        if (mode == NoiseRemoval.Off && !forRealVoice) return;

        if (mode == NoiseRemoval.Strong && _deepFilter != null)
        {
            long start = Stopwatch.GetTimestamp();
            _deepFilter.Process(_mono);
            GuardDeepFilter(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            return;
        }

        if (_rnnoise == IntPtr.Zero) _rnnoise = rnnoise_create(IntPtr.Zero);
        for (int i = 0; i < FrameSize; i++) _mono[i] *= 32768f; // RNNoise works in 16-bit units
        rnnoise_process_frame(_rnnoise, _mono, _mono);
        for (int i = 0; i < FrameSize; i++) _mono[i] /= 32768f;
    }

    /// <summary>
    /// The plugin adds 10 ms of delay for every frame it finishes late and aborts the whole process at one second,
    /// so it is dropped long before that when the PC is too busy.
    /// </summary>
    private void GuardDeepFilter(double elapsedMs)
    {
        if (elapsedMs >= 9)
        {
            _framesSinceSlow = 0;
            if (++_slowFrames < SlowFrameLimit) return;
            var slow = _deepFilter!;
            _deepFilter = null;
            _noiseRemoval = NoiseRemoval.Light;
            Task.Run(() =>
            {
                slow.Dispose();
                StrongRemovalFailed?.Invoke("PC is too busy for strong noise removal, using light");
            });
        }
        else if (++_framesSinceSlow >= 200 && _slowFrames > 0)
        {
            _framesSinceSlow = 0;
            _slowFrames--;
        }
    }

    /// <summary>Loads in the background; RNNoise covers until it is ready.</summary>
    private void LoadDeepFilter()
    {
        lock (_sync)
        {
            if (_deepFilter != null || _loadingDeepFilter || _disposed) return;
            _loadingDeepFilter = true;
        }
        Task.Run(() =>
        {
            DeepFilter? filter = null;
            string? error = null;
            try
            {
                filter = new DeepFilter();
                var silence = new float[FrameSize];
                for (int i = 0; i < 20; i++) filter.Process(silence); // the first frames are slow
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            lock (_sync)
            {
                _loadingDeepFilter = false;
                _slowFrames = 0;
                if (_disposed || error != null) filter?.Dispose();
                else _deepFilter = filter;
                if (error != null) _noiseRemoval = NoiseRemoval.Light;
            }
            if (error != null) StrongRemovalFailed?.Invoke($"Strong noise removal unavailable, using light ({error})");
        });
    }

    private void ApplyEffect()
    {
        var effect = _effect;
        if (effect == VoiceEffect.Robot)
        {
            _robot.Process(_mono);
            return;
        }
        if (effect == VoiceEffect.Radio)
        {
            _radio.Process(_mono);
            return;
        }

        double semitones = effect switch { VoiceEffect.Deep => -5, VoiceEffect.High => 5, _ => 0 };
        if (semitones == 0)
        {
            _pitch = null;
            return;
        }
        if (_pitch == null || _pitchSemitones != semitones)
        {
            _pitch = new SoundTouchProcessor { SampleRate = SampleRate, Channels = 1, PitchSemiTones = semitones };
            _pitchSemitones = semitones;
        }
        _pitch.PutSamples(_mono, FrameSize);
        // It fills up before the first output, then hands samples back in uneven bursts
        if (_pitch.AvailableSamples >= FrameSize) _pitch.ReceiveSamples(_mono, FrameSize);
        else Array.Clear(_mono);
    }

    /// <summary>
    /// Points the converter at the chosen voice, loading it in the background the first time.
    /// It is unloaded again when no real voice is chosen, which frees the graphics memory for games.
    /// </summary>
    private void UseRealVoice()
    {
        RealVoice? unload = null;
        lock (_sync)
        {
            var choice = VoiceCatalog.Get(_effect);
            if (_disposed) return;
            if (!choice.IsReal)
            {
                (unload, _realVoice) = (_realVoice, null);
            }
            else if (_realVoice != null)
            {
                Aim(_realVoice, choice);
            }
            else if (!_loadingRealVoice)
            {
                _loadingRealVoice = true;
                Task.Run(LoadRealVoice);
            }
        }
        if (unload != null) Task.Run(unload.Dispose);
    }

    private void Aim(RealVoice voice, VoiceChoice choice) =>
        voice.Choose(choice.Speaker, choice.Pitch * MathF.Pow(2, _pitchShift / 12f));

    private void LoadRealVoice()
    {
        RealVoice? voice = null, unwanted = null;
        Exception? error = null;
        try
        {
            voice = new RealVoice();
            voice.Failed += ex => Task.Run(() => DropRealVoice(ex));
        }
        catch (Exception ex)
        {
            error = ex;
        }
        lock (_sync)
        {
            _loadingRealVoice = false;
            var choice = VoiceCatalog.Get(_effect);
            if (_disposed || !choice.IsReal) unwanted = voice; // changed while loading
            else if (voice != null)
            {
                Aim(voice, choice);
                _realVoice = voice;
            }
        }
        unwanted?.Dispose();
        if (error != null) DropRealVoice(error);
        else if (unwanted == null) RealVoiceReady?.Invoke();
    }

    /// <summary>After a graphics driver reset one new start is tried, then the voice is turned off.</summary>
    private void DropRealVoice(Exception ex)
    {
        RealVoice? broken;
        lock (_sync)
        {
            (broken, _realVoice) = (_realVoice, null);
        }
        broken?.Dispose();
        Log.Write($"Real voice stopped: {ex.Message}");
        if (broken != null && ++_realVoiceLoads <= 3)
        {
            UseRealVoice();
            return;
        }
        // Mute rather than switch to the real you in the middle of a call
        RealVoiceFailed?.Invoke(ex is NotSupportedException ? ex.Message : "Real voices couldn't start on this PC");
    }

    private float NextBoost(float rms)
    {
        int db = _boostDb;
        if (db != AutoBoost) return _autoGain = MathF.Pow(10f, db / 20f);

        // Follow the room's noise floor quickly down and slowly up, and only learn from sound well above it
        _noiseFloor = Math.Clamp(rms < _noiseFloor ? rms : _noiseFloor * 1.002f, 0.00003f, 0.01f);
        if (rms > 0.002f && rms > _noiseFloor * 4f)
        {
            float wanted = Math.Clamp(AutoTarget / rms, 0.5f, AutoMaxGain);
            _autoGain += (wanted - _autoGain) * (wanted < _autoGain ? 0.05f : 0.008f);
        }
        return _autoGain;
    }

    private float NextGateGain(float level)
    {
        float open = _gateLevel switch
        {
            1 => 0.0032f, // -50 dB: room and AC hum
            2 => 0.0079f, // -42 dB: PC fan
            3 => 0.0200f, // -34 dB: keyboard and background voices
            _ => 0f
        };
        // Once open, the gate tolerates 6 dB less so it doesn't chatter around the threshold
        if (level >= (_hold > 0 ? open * 0.5f : open)) _hold = HoldFrames;
        else if (_hold > 0) _hold--;

        _gateOpen = _hold > 0;
        return _gateOpen ? 1f : Math.Max(0f, _gateGain - ReleaseStep);
    }

    /// <summary>Rounds off peaks above -2 dB instead of clipping them.</summary>
    private static float SoftLimit(float x)
    {
        float a = Math.Abs(x);
        return a <= Knee ? x : Math.Sign(x) * (Knee + (1f - Knee) * MathF.Tanh((a - Knee) / (1f - Knee)));
    }

    public void ResetMeter() => _outputPeak = 0f;

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _deepFilter?.Dispose();
            _deepFilter = null;
            _realVoice?.Dispose();
            _realVoice = null;
            if (_rnnoise != IntPtr.Zero) rnnoise_destroy(_rnnoise);
            _rnnoise = IntPtr.Zero;
        }
    }
}
