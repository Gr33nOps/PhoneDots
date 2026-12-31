using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace PhoneDots;

/// <summary>Hears one of the PC's own microphones.</summary>
public sealed class PcMic : IDisposable
{
    private static readonly string[] NotReal = { "VB-Audio", "CABLE" }; // leads back into this app
    private static readonly string[] Unlikely = { "Webcam", "Virtual", "DroidCam", "Stereo Mix", "NVIDIA Broadcast" };

    private readonly Thread _thread;
    private volatile bool _stop;

    /// <summary>10 ms of mono at a time, on the capture thread. The array is reused.</summary>
    /// <param name="name">Which one, or empty for the most likely one.</param>
    public PcMic(string name, Action<float[]> heard, Action<Exception> failed)
    {
        _thread = new Thread(() => Run(name, heard, failed)) { IsBackground = true, Name = "PC mic", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    public static List<string> Names()
    {
        try
        {
            using var devices = new MMDeviceEnumerator();
            var names = new List<string>();
            foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                using (device) if (IsReal(device.FriendlyName)) names.Add(device.FriendlyName);
            return names;
        }
        catch (Exception ex) { Log.Write($"Can't list microphones: {ex.Message}"); return new(); }
    }

    private static bool IsReal(string name) => !NotReal.Any(n => name.Contains(n, StringComparison.OrdinalIgnoreCase));

    private static MMDevice Find(string name)
    {
        using var devices = new MMDeviceEnumerator();
        string? usual = null;
        try { using var device = devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications); usual = device.ID; }
        catch (COMException) { } // there is none
        var all = devices.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).Where(d => IsReal(d.FriendlyName)).ToList();
        if (name.Length > 0) return all.Find(d => d.FriendlyName == name) ?? throw new IOException($"{name} isn't plugged in");
        return all.Find(d => d.ID == usual)
            ?? all.OrderBy(d => Unlikely.Any(u => d.FriendlyName.Contains(u, StringComparison.OrdinalIgnoreCase))).FirstOrDefault()
            ?? throw new IOException("This PC has no microphone");
    }

    private unsafe void Run(string name, Action<float[]> heard, Action<Exception> failed)
    {
        try
        {
            using var device = Find(name);
            using var client = device.CreateAudioClient();
            client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality | AudioClientStreamFlags.EventCallback,
                200_000, 0, WaveFormat.CreateIeeeFloatWaveFormat(CableMixer.SampleRate, 1), Guid.Empty);
            using var arrived = new EventWaitHandle(false, EventResetMode.AutoReset);
            client.SetEventHandle(arrived.SafeWaitHandle.DangerousGetHandle());
            var capture = client.AudioCaptureClient;
            var chunk = new float[CableMixer.ChunkFrames];
            int filled = 0;
            client.Start();
            while (!_stop)
            {
                arrived.WaitOne(200);
                while (!_stop && capture.GetNextPacketSize() > 0)
                {
                    var data = capture.GetBuffer(out int frames, out var flags);
                    var sound = new ReadOnlySpan<float>((void*)data, frames);
                    bool silent = (flags & AudioClientBufferFlags.Silent) != 0;
                    for (int i = 0; i < frames; i++)
                    {
                        chunk[filled++] = silent ? 0 : sound[i];
                        if (filled < chunk.Length) continue;
                        filled = 0;
                        heard(chunk);
                    }
                    capture.ReleaseBuffer(frames);
                }
            }
            client.Stop();
        }
        catch (Exception ex)
        {
            if (!_stop) failed(ex);
        }
    }

    public void Dispose()
    {
        _stop = true;
        if (Thread.CurrentThread != _thread) _thread.Join(1000);
    }
}

/// <summary>Plays on the output the user hears. Writing waits until there is room.</summary>
internal sealed class PcLine : IDisposable
{
    private readonly MMDevice _device;
    private readonly AudioClient _client;
    private readonly AudioRenderClient _render;
    private readonly int _most;
    private bool _started;
    private long _looked = Environment.TickCount64;
    private bool _current = true;

    public PcLine(string what)
    {
        using var devices = new MMDeviceEnumerator();
        _device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        if (_device.FriendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase))
        {
            _device.Dispose();
            throw new IOException("The PC's sound output is the cable"); // callers would hear themselves
        }
        _client = _device.CreateAudioClient();
        _client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality,
            1_000_000, 0, WaveFormat.CreateIeeeFloatWaveFormat(CableMixer.SampleRate, 2), Guid.Empty);
        _render = _client.AudioRenderClient;
        _most = CableMixer.SampleRate * 40 / 1000;
    }

    /// <summary>False once another output has been chosen.</summary>
    public bool IsCurrent
    {
        get
        {
            if (Environment.TickCount64 - _looked < 2000) return _current;
            _looked = Environment.TickCount64;
            return _current = AudioEngine.GetDefaultDeviceId(0, 1) is not { } now || now == _device.ID;
        }
    }

    public void Write(float[] stereo)
    {
        int frames = stereo.Length / 2;
        for (int waited = 0; _client.CurrentPadding + frames > _most; waited++)
        {
            if (waited > 200) throw new IOException("The output has stopped");
            Thread.Sleep(5);
        }
        var data = _render.GetBuffer(frames);
        Marshal.Copy(stereo, 0, data, stereo.Length);
        _render.ReleaseBuffer(frames, AudioClientBufferFlags.None);
        if (_started) return;
        _started = true;
        _client.Start();
    }

    public void Dispose()
    {
        try { _client.Stop(); } catch { }
        _client.Dispose();
        _device.Dispose();
    }
}
