using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.ML.OnnxRuntime;

namespace PhoneDots;

/// <summary>Starting with the desktop, the way every Linux desktop knows it.</summary>
public static class StartupEntry
{
    public const string TrayArgument = "--tray";
    private static readonly string Entry = Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } own ? own
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"), "autostart", "phonedots.desktop");


    public static bool IsEnabled
    {
        get => File.Exists(Entry);
        set
        {
            if (!value) { File.Delete(Entry); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(Entry)!);
            File.WriteAllText(Entry, $"[Desktop Entry]\nType=Application\nName=PhoneDots\nExec=\"{Session.Program}\" {TrayArgument}\nIcon=phonedots\nX-GNOME-Autostart-enabled=true\n");
        }
    }
}

/// <summary>Finds scrcpy, adb and nearby devices.</summary>
internal static class Tools
{
    public const string Missing = "scrcpy is missing. Install PhoneDots again";
    private static readonly string Own = Path.Combine(AppContext.BaseDirectory, "tools");

    /// <summary>The pair that comes with the app, because the versions in the package sources are often too old.</summary>
    public static (string? scrcpy, string adb) Find()
    {
        string? scrcpy = Look("scrcpy");
        return (scrcpy, Look("adb") ?? "adb");
    }

    private static string? Look(string name) => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries)
        .Prepend(Own).Select(folder => Path.Combine(folder, name)).FirstOrDefault(File.Exists);

    public static void Prepare(IDictionary<string, string?> environment)
    {
        string server = Path.Combine(Own, "scrcpy-server");
        if (File.Exists(server)) environment["SCRCPY_SERVER_PATH"] = server;
        string adb = Path.Combine(Own, "adb");
        if (File.Exists(adb)) environment["ADB"] = adb;
    }

    /// <summary>Devices on the hotspot or home network that the PC has talked to lately.</summary>
    public static List<string> Neighbours()
    {
        try
        {
            return File.ReadLines("/proc/net/arp").Skip(1).Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Where(parts => parts.Length > 3 && parts[2] != "0x0").Select(parts => parts[0])
                .Where(ip => (ip.StartsWith("192.168.") || ip.StartsWith("10.42.")) && !ip.EndsWith(".1") && !ip.EndsWith(".255")).Distinct().ToList();
        }
        catch { return new(); }
    }
}

/// <summary>What the voice models run on: the graphics card through Vulkan, which NVIDIA, AMD and Intel all have. Processors are several times too slow.</summary>
internal static class VoiceHardware
{
    public const string TooSlow = "This graphics card is too slow for real voices";
    private static readonly Lazy<OrtEpDevice?> Card = new(() =>
    {
        try
        {
            setenv("ORT_DISABLE_TELEMETRY", "1", 1); // the plugin would send usage data to Microsoft; it reads this while loading
            var engine = OrtEnv.Instance();
            engine.DisableTelemetryEvents();
            engine.RegisterExecutionProviderLibrary("webgpu", Path.Combine(AppContext.BaseDirectory, "libonnxruntime_providers_webgpu.so"));
            return engine.GetEpDevices().FirstOrDefault(device => device.EpName == "WebGpuExecutionProvider");
        }
        catch (Exception ex)
        {
            Log.Write($"Graphics card: {ex.Message}");
            return null;
        }
    });

    [System.Runtime.InteropServices.DllImport("libc")]
    private static extern int setenv(string name, string value, int overwrite); // .NET's own way isn't seen by libraries

    public static SessionOptions Options()
    {
        if (Card.Value is not { } card) throw new NotSupportedException("Real voices need a graphics card with Vulkan");
        var options = new SessionOptions { LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
        options.AppendExecutionProvider(OrtEnv.Instance(), new[] { card }, new Dictionary<string, string>());
        return options;
    }
}

/// <summary>
/// Measures how fast a phone answers. .NET would start the ping program each time, so this asks directly:
/// with an ICMP socket, which Ubuntu and Mint allow, or else with a packet to a closed port, which is refused at once.
/// </summary>
internal sealed class Pinger : IDisposable
{
    private readonly Socket _socket;
    private readonly bool _icmp = true;
    private ushort _number;

    public Pinger(string host)
    {
        var address = IPAddress.TryParse(host, out var ip) ? ip : Dns.GetHostAddresses(host, AddressFamily.InterNetwork)[0];
        try { _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Icmp); }
        catch (SocketException)
        {
            _icmp = false;
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        }
        _socket.Connect(address, _icmp ? 0 : 9);
    }

    /// <summary>The time until the answer, or null if there was none.</summary>
    public async Task<long?> SendAsync(int timeoutMs)
    {
        var packet = new byte[16];
        ushort number = ++_number;
        packet[0] = 8; // echo request
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6), number);
        uint sum = 0;
        for (int i = 0; i < packet.Length; i += 2) sum += BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(i));
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)~(sum + (sum >> 16)));

        long started = Stopwatch.GetTimestamp();
        using var limit = new CancellationTokenSource(timeoutMs);
        try
        {
            await _socket.SendAsync(packet, SocketFlags.None, limit.Token);
            var answer = new byte[64];
            while (true)
            {
                int length = await _socket.ReceiveAsync(answer, SocketFlags.None, limit.Token);
                if (!_icmp || length >= 8 && answer[0] == 0 && BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(6)) == number) break;
            }
        }
        catch (OperationCanceledException) { return null; }
        catch (SocketException ex) when (!_icmp && ex.SocketErrorCode == SocketError.ConnectionRefused) { } // that is the answer
        return (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    public void Dispose() => _socket.Dispose();
}
