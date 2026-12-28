using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace PhoneDots;

/// <summary>
/// Hears what Windows is playing: everything except this app, or one app only. It listens to the programs rather than
/// to the headphones, so it also works while the PC itself is muted, and this app's own sounds can't go round in circles.
/// </summary>
public sealed class PcSound : IDisposable
{
    public const int SampleRate = 48000;
    private readonly Thread _thread;
    private readonly uint _process;
    private volatile bool _stop;

    /// <summary>Stereo samples as they come, on the capture thread. Silence arrives as zeros.</summary>
    public delegate void Heard(ReadOnlySpan<float> stereo);

    private readonly Heard _heard;
    private readonly Action<Exception> _failed;

    /// <param name="process">The only program to listen to, or 0 for all of them.</param>
    public PcSound(uint process, Heard heard, Action<Exception> failed)
    {
        _process = process;
        _heard = heard;
        _failed = failed;
        _thread = new Thread(Run) { IsBackground = true, Name = "PC sound", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    private AudioClient Open()
    {
        var mode = _process == 0 ? ProcessLoopbackMode.ExcludeTargetProcessTree : ProcessLoopbackMode.IncludeTargetProcessTree;
        uint process = _process == 0 ? (uint)Environment.ProcessId : _process;
        for (int attempt = 1; ; attempt++)
        {
            AudioClient? client = null;
            try
            {
#pragma warning disable CA1416 // documented from build 20348, but works since Windows 10 2004
                client = AudioClient.ActivateProcessLoopbackAsync(process, mode).GetAwaiter().GetResult();
#pragma warning restore CA1416
                client.Initialize(AudioClientShareMode.Shared,
                    AudioClientStreamFlags.Loopback | AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.EventCallback,
                    200_000, 0, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2), Guid.Empty);
                return client;
            }
            catch when (attempt < 8 && !_stop) // Windows sometimes refuses right after another capture has ended
            {
                client?.Dispose();
                Thread.Sleep(60 * attempt);
            }
        }
    }

    private unsafe void Run()
    {
        try
        {
            using var client = Open();
            using var arrived = new EventWaitHandle(false, EventResetMode.AutoReset);
            client.SetEventHandle(arrived.SafeWaitHandle.DangerousGetHandle());
            var capture = client.AudioCaptureClient;
            var silence = new float[SampleRate / 10 * 2];
            client.Start();
            while (!_stop)
            {
                arrived.WaitOne(200);
                while (!_stop && capture.GetNextPacketSize() > 0)
                {
                    var data = capture.GetBuffer(out int frames, out var flags);
                    if ((flags & AudioClientBufferFlags.Silent) != 0)
                        for (int left = frames * 2; left > 0; left -= silence.Length) _heard(silence.AsSpan(0, Math.Min(left, silence.Length)));
                    else
                        _heard(new ReadOnlySpan<float>((void*)data, frames * 2));
                    capture.ReleaseBuffer(frames);
                }
            }
            client.Stop();
        }
        catch (Exception ex)
        {
            if (!_stop) _failed(ex);
        }
    }

    public void Dispose()
    {
        _stop = true;
        if (Thread.CurrentThread != _thread) _thread.Join(1000);
    }

    /// <summary>Programs that play sound right now or have done so lately, for choosing one of them.</summary>
    public static List<(uint id, string name, string label)> Programs()
    {
        var found = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var devices = new MMDeviceEnumerator();
            foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        var session = sessions[i];
                        uint id = session.GetProcessID;
                        if (id == 0 || id == Environment.ProcessId || session.IsSystemSoundsSession) continue;
                        try
                        {
                            using var process = System.Diagnostics.Process.GetProcessById((int)id);
                            found.TryAdd(process.ProcessName, id);
                        }
                        catch (Exception) { } // it has just closed
                    }
                }
            }
        }
        catch (Exception ex) { Log.Write($"Can't list programs: {ex.Message}"); }
        return found.Select(p => (Root(p.Value, p.Key), p.Key, Label(p.Value, p.Key))).OrderBy(p => p.Item3, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>False once the program that is being listened to has closed.</summary>
    public static bool IsOpen(uint id)
    {
        try { using var process = System.Diagnostics.Process.GetProcessById((int)id); return true; }
        catch (ArgumentException) { return false; }
    }

    private static string Label(uint id, string name)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)id);
            string? title = process.MainModule?.FileVersionInfo.FileDescription?.Trim();
            if (!string.IsNullOrEmpty(title) && title.Length <= 24) return title;
        }
        catch (Exception) { } // some games don't let others look
        return char.ToUpper(name[0]) + name[1..];
    }

    /// <summary>Browsers and chat apps play sound from a helper process; its topmost parent of the same name covers every tab.</summary>
    private static uint Root(uint id, string name)
    {
        var parents = Parents();
        var same = System.Diagnostics.Process.GetProcessesByName(name).Select(p => { using (p) return (uint)p.Id; }).ToHashSet();
        while (parents.TryGetValue(id, out uint parent) && same.Contains(parent)) id = parent;
        return id;
    }

    public static uint? FindProgram(string name) => Programs().Where(p => p.name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(p => (uint?)p.id).FirstOrDefault()
        ?? System.Diagnostics.Process.GetProcessesByName(name).Select(p => { using (p) return (uint?)Root((uint)p.Id, name); }).FirstOrDefault();

    private static Dictionary<uint, uint> Parents()
    {
        var parents = new Dictionary<uint, uint>();
        nint snapshot = CreateToolhelp32Snapshot(2, 0);
        try
        {
            var entry = new ProcessEntry { Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<ProcessEntry>() };
            for (bool more = Process32First(snapshot, ref entry); more; more = Process32Next(snapshot, ref entry)) parents[entry.Id] = entry.Parent;
        }
        finally { CloseHandle(snapshot); }
        return parents;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, Id;
        public nint Heap;
        public uint Module, Threads, Parent;
        public int Priority;
        public uint Flags;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 260)] public string File;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern nint CreateToolhelp32Snapshot(uint flags, uint process);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern bool Process32First(nint snapshot, ref ProcessEntry entry);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern bool Process32Next(nint snapshot, ref ProcessEntry entry);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
}
