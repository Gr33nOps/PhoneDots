using System;
using System.Runtime.InteropServices;

namespace PhoneDots;

/// <summary>
/// Lightweight zero-dependency audio monitor (CABLE Output -> Default Headphones)
/// so users can hear themselves when testing their mic before joining Discord.
/// </summary>
public sealed class MicMonitor : IDisposable
{
    private const int CALLBACK_FUNCTION = 0x00030000;
    private const int WIM_DATA = 0x3C0;
    private const int WAVE_FORMAT_PCM = 1;
    private const uint WAVE_MAPPER = unchecked((uint)-1);
    private const int BufferCount = 4;
    private const int BufferBytes = 3840; // ~20ms at 48kHz 16-bit stereo

    [StructLayout(LayoutKind.Sequential)]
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

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WAVEINCAPS
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public uint dwFormats;
        public ushort wChannels;
        public ushort wReserved1;
    }

    private delegate void WaveInProc(IntPtr hwi, int uMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2);

    [DllImport("winmm.dll")] private static extern uint waveInGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern int waveInGetDevCaps(uint uDeviceID, out WAVEINCAPS pwic, uint cbwic);
    [DllImport("winmm.dll")] private static extern int waveInOpen(out IntPtr phwi, uint uDeviceID, ref WAVEFORMATEX pwfx, WaveInProc dwCallback, IntPtr dwInstance, int fdwOpen);
    [DllImport("winmm.dll")] private static extern int waveInPrepareHeader(IntPtr hwi, IntPtr pwh, int cbwh);
    [DllImport("winmm.dll")] private static extern int waveInUnprepareHeader(IntPtr hwi, IntPtr pwh, int cbwh);
    [DllImport("winmm.dll")] private static extern int waveInAddBuffer(IntPtr hwi, IntPtr pwh, int cbwh);
    [DllImport("winmm.dll")] private static extern int waveInStart(IntPtr hwi);
    [DllImport("winmm.dll")] private static extern int waveInReset(IntPtr hwi);
    [DllImport("winmm.dll")] private static extern int waveInClose(IntPtr hwi);

    [DllImport("winmm.dll")] private static extern int waveOutOpen(out IntPtr phwo, uint uDeviceID, ref WAVEFORMATEX pwfx, IntPtr dwCallback, IntPtr dwInstance, int fdwOpen);
    [DllImport("winmm.dll")] private static extern int waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, int cbwh);
    [DllImport("winmm.dll")] private static extern int waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, int cbwh);
    [DllImport("winmm.dll")] private static extern int waveOutWrite(IntPtr hwo, IntPtr pwh, int cbwh);
    [DllImport("winmm.dll")] private static extern int waveOutReset(IntPtr hwo);
    [DllImport("winmm.dll")] private static extern int waveOutClose(IntPtr hwo);

    private IntPtr _hWaveIn = IntPtr.Zero;
    private IntPtr _hWaveOut = IntPtr.Zero;
    private WaveInProc? _callback;
    private readonly IntPtr[] _inHeaders = new IntPtr[BufferCount];
    private readonly IntPtr[] _inBuffers = new IntPtr[BufferCount];
    private readonly IntPtr[] _outHeaders = new IntPtr[BufferCount];
    private readonly IntPtr[] _outBuffers = new IntPtr[BufferCount];
    private int _outIndex;
    private volatile bool _running;
    private readonly object _sync = new();

    public bool IsRunning => _running;

    public (bool ok, string message) Start()
    {
        lock (_sync)
        {
            if (_running) return (true, "Monitoring active");

            // Prevent feedback loop if Windows default output is VB-Cable
            string defaultOut = AudioEngine.GetDefaultDeviceName(0);
            if (defaultOut.IndexOf("VB-Audio", StringComparison.OrdinalIgnoreCase) >= 0 ||
                defaultOut.IndexOf("CABLE", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return (false, "Switch your Windows Output to your headphones first so testing doesn't cause feedback.");
            }

            uint cableInIdx = FindWaveInDevice("CABLE Output");
            if (cableInIdx == WAVE_MAPPER)
            {
                return (false, "CABLE Output device not found for monitoring.");
            }

            var fmt = new WAVEFORMATEX
            {
                wFormatTag = WAVE_FORMAT_PCM,
                nChannels = 2,
                nSamplesPerSec = 48000,
                wBitsPerSample = 16,
                nBlockAlign = 4,
                nAvgBytesPerSec = 48000 * 4,
                cbSize = 0
            };

            _callback = OnWaveIn;
            if (waveOutOpen(out _hWaveOut, WAVE_MAPPER, ref fmt, IntPtr.Zero, IntPtr.Zero, 0) != 0)
            {
                Stop();
                return (false, "Could not open headphones for mic test.");
            }
            if (waveInOpen(out _hWaveIn, cableInIdx, ref fmt, _callback, IntPtr.Zero, CALLBACK_FUNCTION) != 0)
            {
                Stop();
                return (false, "Could not open CABLE Output for mic test.");
            }

            int hdrSize = Marshal.SizeOf<WAVEHDR>();
            for (int i = 0; i < BufferCount; i++)
            {
                _inBuffers[i] = Marshal.AllocHGlobal(BufferBytes);
                _inHeaders[i] = Marshal.AllocHGlobal(hdrSize);
                var inh = new WAVEHDR { lpData = _inBuffers[i], dwBufferLength = BufferBytes };
                Marshal.StructureToPtr(inh, _inHeaders[i], false);
                waveInPrepareHeader(_hWaveIn, _inHeaders[i], hdrSize);
                waveInAddBuffer(_hWaveIn, _inHeaders[i], hdrSize);

                _outBuffers[i] = Marshal.AllocHGlobal(BufferBytes);
                _outHeaders[i] = Marshal.AllocHGlobal(hdrSize);
                var outh = new WAVEHDR { lpData = _outBuffers[i], dwBufferLength = BufferBytes };
                Marshal.StructureToPtr(outh, _outHeaders[i], false);
                waveOutPrepareHeader(_hWaveOut, _outHeaders[i], hdrSize);
            }

            _running = true;
            waveInStart(_hWaveIn);
            return (true, $"Monitoring mic to {defaultOut}");
        }
    }

    private void OnWaveIn(IntPtr hwi, int uMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2)
    {
        if (uMsg != WIM_DATA || !_running || dwParam1 == IntPtr.Zero) return;
        try
        {
            var inHdr = Marshal.PtrToStructure<WAVEHDR>(dwParam1);
            int recorded = (int)Math.Min(inHdr.dwBytesRecorded, BufferBytes);
            if (recorded > 0 && _hWaveOut != IntPtr.Zero)
            {
                int idx = _outIndex++ % BufferCount;
                byte[] tmp = new byte[recorded];
                Marshal.Copy(inHdr.lpData, tmp, 0, recorded);
                Marshal.Copy(tmp, 0, _outBuffers[idx], recorded);

                var outHdr = Marshal.PtrToStructure<WAVEHDR>(_outHeaders[idx]);
                outHdr.dwBufferLength = (uint)recorded;
                Marshal.StructureToPtr(outHdr, _outHeaders[idx], false);
                waveOutWrite(_hWaveOut, _outHeaders[idx], Marshal.SizeOf<WAVEHDR>());
            }

            if (_running && _hWaveIn != IntPtr.Zero)
            {
                waveInAddBuffer(_hWaveIn, dwParam1, Marshal.SizeOf<WAVEHDR>());
            }
        }
        catch { }
    }

    private static uint FindWaveInDevice(string containsName)
    {
        uint count = waveInGetNumDevs();
        uint capSize = (uint)Marshal.SizeOf<WAVEINCAPS>();
        for (uint i = 0; i < count; i++)
        {
            if (waveInGetDevCaps(i, out var caps, capSize) == 0 &&
                caps.szPname.IndexOf(containsName, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return i;
            }
        }
        return WAVE_MAPPER;
    }

    public void Stop()
    {
        lock (_sync)
        {
            _running = false;
            int hdrSize = Marshal.SizeOf<WAVEHDR>();

            if (_hWaveIn != IntPtr.Zero)
            {
                waveInReset(_hWaveIn);
                for (int i = 0; i < BufferCount; i++)
                {
                    if (_inHeaders[i] != IntPtr.Zero) waveInUnprepareHeader(_hWaveIn, _inHeaders[i], hdrSize);
                }
                waveInClose(_hWaveIn);
                _hWaveIn = IntPtr.Zero;
            }

            if (_hWaveOut != IntPtr.Zero)
            {
                waveOutReset(_hWaveOut);
                for (int i = 0; i < BufferCount; i++)
                {
                    if (_outHeaders[i] != IntPtr.Zero) waveOutUnprepareHeader(_hWaveOut, _outHeaders[i], hdrSize);
                }
                waveOutClose(_hWaveOut);
                _hWaveOut = IntPtr.Zero;
            }

            for (int i = 0; i < BufferCount; i++)
            {
                if (_inHeaders[i] != IntPtr.Zero) { Marshal.FreeHGlobal(_inHeaders[i]); _inHeaders[i] = IntPtr.Zero; }
                if (_inBuffers[i] != IntPtr.Zero) { Marshal.FreeHGlobal(_inBuffers[i]); _inBuffers[i] = IntPtr.Zero; }
                if (_outHeaders[i] != IntPtr.Zero) { Marshal.FreeHGlobal(_outHeaders[i]); _outHeaders[i] = IntPtr.Zero; }
                if (_outBuffers[i] != IntPtr.Zero) { Marshal.FreeHGlobal(_outBuffers[i]); _outBuffers[i] = IntPtr.Zero; }
            }
        }
    }

    public void Dispose() => Stop();
}
