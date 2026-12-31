using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace PhoneDots;

/// <summary>
/// One phone's microphone. scrcpy hands its decoded sound over through a pipe instead of playing it:
/// SDL always follows the default device, so it would end up in the headphones.
///
/// Pacing: SDL's "disk" driver runs with no delay of its own, so the small pipe blocks scrcpy until
/// the cable has consumed audio. The cable's clock therefore drives every phone.
/// </summary>
public sealed class MicSource : IDisposable
{
    private readonly PhonePipe? _pipe;
    private readonly System.Collections.Concurrent.ConcurrentQueue<float[]> _own = new(); // from the PC's own mic
    private const int OwnReady = 3, OwnMost = 10; // tens of milliseconds kept waiting
    private bool _ownPlaying;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _streaming = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly byte[] _chunk = new byte[CableMixer.ChunkBytes];
    private readonly SemaphoreSlim _full = new(0, 1), _empty = new(1, 1);

    /// <summary>Completes when the first audio reaches the cable; faults if routing fails before that.</summary>
    public Task Streaming => _streaming.Task;

    /// <summary>Raised (on a worker thread) if the cable stops accepting audio, e.g. the device was removed.</summary>
    public event Action<Exception>? Failed;

    /// <summary>Set while a phone plays the PC's sound, so callers don't hear themselves. Every phone hears it differently.</summary>
    public volatile EchoRemover? Echo;

    /// <summary>This phone's own loudness, 0 to 1.</summary>
    public volatile float Level = 1f;

    private readonly GapFiller _gaps = new();
    internal readonly float[] Mono = new float[CableMixer.ChunkFrames];
    internal float Power, Gain;
    internal bool Heard;

    /// <param name="ownPhone">False for a mic of this PC, whose sound comes through <see cref="Push"/>.</param>
    public MicSource(bool ownPhone = true)
    {
        // A faulted task nobody awaited (user cancelled) must not surface as an unobserved exception.
        _ = _streaming.Task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        if (!ownPhone) return;
        _pipe = new PhonePipe();
        new Thread(Read) { IsBackground = true, Name = "Mic source", Priority = ThreadPriority.Highest }.Start();
    }

    /// <summary>Points a scrcpy child process at this source.</summary>
    public void Configure(System.Collections.Generic.IDictionary<string, string?> environment)
    {
        environment["SDL_AUDIO_DRIVER"] = "disk";
        environment["SDL_AUDIO_DISK_OUTPUT_FILE"] = _pipe!.Path;
        environment["SDL_AUDIO_DISK_TIMESCALE"] = "0";
        environment["SDL_AUDIO_FORMAT"] = "F32";
        environment["SDL_AUDIO_FREQUENCY"] = CableMixer.SampleRate.ToString();
        environment["SDL_AUDIO_CHANNELS"] = CableMixer.Channels.ToString();
    }

    private void Read()
    {
        try
        {
            _pipe!.WaitForPhone(_cts.Token);
            while (true)
            {
                _empty.Wait(_cts.Token);
                for (int filled = 0; filled < _chunk.Length;)
                {
                    int n = _pipe!.Read(_chunk.AsMemory(filled), _cts.Token);
                    if (n == 0) throw new IOException("Audio stream ended before it started"); // scrcpy exited
                    filled += n;
                }
                _full.Release();
            }
        }
        catch (Exception ex) { _streaming.TrySetException(ex); }
        finally { _pipe!.Dispose(); }
    }

    /// <summary>Takes 10 ms from the PC's own mic, on its capture thread.</summary>
    internal void Push(float[] mono)
    {
        // The mic's clock and the cable's differ a little; one of the pieces waiting is dropped when there are too many
        if (_own.Count >= OwnMost) _own.TryDequeue(out _);
        _own.Enqueue((float[])mono.Clone());
    }

    private bool TakeOwn(int waitMs)
    {
        for (int waited = 0; ; waited++)
        {
            if (!_ownPlaying && _own.Count >= OwnReady) _ownPlaying = true;
            if (_ownPlaying && _own.TryDequeue(out var piece))
            {
                piece.CopyTo(Mono, 0);
                return true;
            }
            if (waited >= waitMs) return _ownPlaying = false;
            Thread.Sleep(1);
        }
    }

    /// <summary>Fetches the next 10 ms into <see cref="Mono"/>, waiting a moment if they aren't there yet.</summary>
    internal bool Take(int waitMs)
    {
        if (_pipe == null) return TakeOwn(Math.Max(1, waitMs));
        if (!_full.Wait(waitMs)) return false;
        var stereo = MemoryMarshal.Cast<byte, float>(_chunk.AsSpan());
        for (int i = 0; i < Mono.Length; i++) Mono[i] = (stereo[2 * i] + stereo[2 * i + 1]) * 0.5f;
        _gaps.Process(Mono);
        _empty.Release();
        return true;
    }

    internal void Reached() => _streaming.TrySetResult();

    internal void Fail(Exception ex)
    {
        _streaming.TrySetException(ex);
        if (!_cts.IsCancellationRequested) Failed?.Invoke(ex);
    }

    public void Dispose() => _cts.Cancel();
}

/// <summary>
/// Blends every connected phone's microphone and plays the result into the virtual cable that other programs
/// use as their mic, so the default output is never touched. A phone that stalls simply becomes silence.
/// </summary>
public sealed class CableMixer
{
    internal const int SampleRate = 48000;
    internal const int Channels = 2;
    internal const int FrameBytes = Channels * sizeof(float);
    internal const int ChunkFrames = SampleRate / 100; // 10 ms, scrcpy's default output buffer
    internal const int ChunkBytes = ChunkFrames * FrameBytes;
    private const float Hush = 1e-7f; // -70 dB: below this no phone is ahead of another

    private readonly VoiceProcessor _voice;
    private readonly object _sync = new();
    private MicSource[] _sources = Array.Empty<MicSource>();
    private bool _running;

    public CableMixer(VoiceProcessor voice) => _voice = voice;

    /// <summary>
    /// True: the phone that hears a voice best leads and the others step back, so one voice picked up by
    /// two phones doesn't sound doubled. False: every phone is equally loud.
    /// </summary>
    public volatile bool FollowVoice = true;

    /// <summary>Gets each finished 10 ms as interleaved stereo, on the mixer's thread. The array is reused.</summary>
    public Action<float[]>? Finished { get; set; }

    public void Add(MicSource source)
    {
        lock (_sync)
        {
            _sources = _sources.Append(source).ToArray();
            if (_running) return;
            _running = true;
            new Thread(Run) { IsBackground = true, Name = "Cable mixer", Priority = ThreadPriority.Highest }.Start();
        }
    }

    public void Remove(MicSource source)
    {
        lock (_sync) _sources = _sources.Where(s => s != source).ToArray();
        source.Dispose();
    }

    private void Run()
    {
        VirtualMic? cable = null;
        try
        {
            if (VirtualMic.Exists) cable = new VirtualMic(); // without one the voice only goes to other phones, and a clock sets the pace
            var clock = System.Diagnostics.Stopwatch.StartNew();
            long made = 0;
            var mix = new float[ChunkFrames];
            var stereo = new float[ChunkFrames * Channels];
            while (true)
            {
                MicSource[] sources;
                lock (_sync)
                {
                    sources = _sources;
                    if (sources.Length == 0) { _running = false; return; }
                }

                long due = clock.ElapsedMilliseconds / 10;
                if (cable == null && made < due - 10) made = due; // was held up
                if (!(cable?.HasRoom ?? made < due)) { Thread.Sleep(3); continue; }
                if (!Mix(sources, mix)) continue;
                _voice.Process(mix, stereo);

                cable?.Write(stereo);
                made++;
                Finished?.Invoke(stereo);
                foreach (var source in sources) if (source.Heard) source.Reached();
            }
        }
        catch (Exception ex)
        {
            MicSource[] sources;
            lock (_sync)
            {
                sources = _sources;
                _sources = Array.Empty<MicSource>();
                _running = false;
            }
            foreach (var source in sources) source.Fail(ex);
        }
        finally
        {
            cable?.Dispose();
            _voice.ResetMeter();
        }
    }

    /// <summary>Adds up the next 10 ms of every phone. False when none of them had any.</summary>
    private bool Mix(MicSource[] sources, float[] mix)
    {
        bool any = false;
        float strongest = 0;
        long started = Environment.TickCount64;
        foreach (var source in sources)
        {
            // Late phones may use up what the cable has in store, but no more: the others must not wait for them
            source.Heard = source.Take((int)Math.Max(0, 8 - (Environment.TickCount64 - started)));
            if (!source.Heard) { source.Gain = 0; continue; }
            any = true;
            source.Echo?.Process(source.Mono); // before anything else changes the sound it has to recognise
            float energy = 0;
            foreach (float x in source.Mono) energy += x * x;
            float level = source.Level;
            source.Power = Math.Max(energy / ChunkFrames * level * level, source.Power * 0.97f); // falls back over a third of a second
            strongest = Math.Max(strongest, source.Power);
        }
        if (!any) return false;

        Array.Clear(mix);
        foreach (var source in sources)
        {
            if (!source.Heard) continue;
            float lead = FollowVoice ? (source.Power + Hush) / (strongest + Hush) : 1f;
            float from = source.Gain, wanted = lead * source.Level;
            float to = source.Gain = wanted > from ? wanted : from + (wanted - from) * 0.2f;
            for (int i = 0; i < ChunkFrames; i++) mix[i] += source.Mono[i] * (from + (to - from) * (i + 1f) / ChunkFrames);
        }
        return true;
    }
}
