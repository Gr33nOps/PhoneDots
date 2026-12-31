using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace PhoneDots;

/// <summary>The way a phone's sound gets from scrcpy into this app.</summary>
internal sealed class PhonePipe : IDisposable
{
    private readonly string _name = $"PhoneDots-{Environment.ProcessId}-{Guid.NewGuid():N}";
    private readonly NamedPipeServerStream _pipe;

    public PhonePipe() => _pipe = new NamedPipeServerStream(_name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, CableMixer.ChunkBytes, 0);

    public string Path => $@"\\.\pipe\{_name}";
    public void WaitForPhone(CancellationToken cancel) => _pipe.WaitForConnectionAsync(cancel).GetAwaiter().GetResult();
    public int Read(Memory<byte> buffer, CancellationToken cancel) => _pipe.ReadAsync(buffer, cancel).AsTask().GetAwaiter().GetResult();
    public void Dispose() => _pipe.Dispose();
}

/// <summary>
/// The microphone that other programs see. On Windows that is VB-Cable: what is played into CABLE Input
/// comes out of CABLE Output, and Windows' own default output is never touched.
/// </summary>
internal sealed class VirtualMic : IDisposable
{
    private const int MaxQueuedFrames = CableMixer.ChunkFrames * 3;
    private const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
    private const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint flags, long bufferDuration, long periodicity, ref WAVEFORMATEX format, IntPtr sessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint frames, out IntPtr data);
        [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
    }

    // Windows sleeps in 15 ms steps by default, too coarse for 10 ms audio frames
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);

    private const int DeviceInUse = unchecked((int)0x8889000A);

    private static string? _deviceId;

    // The cable's 16-channel input. It leads to the same cable and still works when another program
    // (FxSound, for example) has made Windows lock the normal one.
    private static string? _spareId;

    private readonly IAudioClient _client;
    private readonly IAudioRenderClient _render;
    private bool _started;

    /// <summary>What programs call this mic.</summary>
    public const string Name = "CABLE Output";

    /// <summary>Known after <see cref="PrepareAsync"/>.</summary>
    public static bool Exists => _deviceId != null;

    public static void Start() { }
    public static void Stop() { }

    /// <summary>Finds the cable and makes it the default microphone. Returns what went wrong, or null.</summary>
    public static async Task<string?> PrepareAsync(bool makeDefault = true)
    {
        string? input = AudioEngine.FindDeviceIdByName(0, "CABLE Input (VB-Audio Virtual Cable)");
        string? output = AudioEngine.FindDeviceIdByName(1, "CABLE Output (VB-Audio Virtual Cable)");
        if (input == null || output == null) return "Install VB-Cable first (vb-audio.com/Cable)";
        _deviceId = input;
        _spareId = AudioEngine.FindDeviceIdByName(0, "CABLE In 16ch");
        AudioEngine.ResetCableLevels(input, output);
        if (_spareId != null) AudioEngine.ResetCableLevels(_spareId);
        if (makeDefault) await AudioEngine.SetDefaultMicrophoneAsync(output);
        return null;
    }

    /// <summary>True when Windows plays the PC's sound into the cable, so callers hear it.</summary>
    public static bool HearsPc => AudioEngine.PcSoundGoesIntoCable(calls: false);

    /// <summary>True when only calls are played into it: callers hear themselves.</summary>
    public static bool HearsCalls => AudioEngine.PcSoundGoesIntoCable(calls: true);

    public VirtualMic()
    {
        timeBeginPeriod(1);
        try
        {
            try { _client = OpenClient(_deviceId!, out _render); }
            catch (COMException ex) when (ex.HResult == DeviceInUse)
            {
                if (_spareId == null) throw new IOException("Another program has locked the virtual cable");
                Log.Write("CABLE Input is locked by another program, using CABLE In 16ch");
                _client = OpenClient(_spareId, out _render);
            }
        }
        catch
        {
            timeEndPeriod(1);
            throw;
        }
    }

    /// <summary>At most 30 ms wait in Windows, so the delay stays low and scrcpy feels the back-pressure.</summary>
    public bool HasRoom
    {
        get
        {
            Check(_client.GetCurrentPadding(out uint queued));
            return queued + CableMixer.ChunkFrames <= MaxQueuedFrames;
        }
    }

    public void Write(float[] stereo)
    {
        Check(_render.GetBuffer(CableMixer.ChunkFrames, out IntPtr data));
        Marshal.Copy(stereo, 0, data, stereo.Length);
        Check(_render.ReleaseBuffer(CableMixer.ChunkFrames, 0));
        if (_started) return;
        Check(_client.Start());
        _started = true;
    }

    public void Dispose()
    {
        _client.Stop();
        timeEndPeriod(1);
    }

    private static IAudioClient OpenClient(string deviceId, out IAudioRenderClient render)
    {
        var client = (IAudioClient)AudioEngine.ActivateInterface(deviceId, typeof(IAudioClient).GUID);
        var format = new WAVEFORMATEX
        {
            wFormatTag = 3, // IEEE float
            nChannels = CableMixer.Channels,
            nSamplesPerSec = CableMixer.SampleRate,
            nAvgBytesPerSec = CableMixer.SampleRate * CableMixer.FrameBytes,
            nBlockAlign = CableMixer.FrameBytes,
            wBitsPerSample = 32
        };
        // 100 ms shared-mode buffer; Windows converts if the cable is set to another rate.
        Check(client.Initialize(0, AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
            1_000_000, 0, ref format, IntPtr.Zero));
        var iid = typeof(IAudioRenderClient).GUID;
        Check(client.GetService(ref iid, out var service));
        render = (IAudioRenderClient)service;
        return client;
    }

    private static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);
}
