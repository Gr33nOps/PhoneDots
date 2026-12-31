using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace PhoneDots;

public class SavedPhone
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "Android Phone";
    public string Serial { get; set; } = "";
    public string Address { get; set; } = ""; // e.g. 192.168.1.20:5555
}

public enum LinkState { Off, Connecting, On }

/// <summary>A phone in the list. The parts that change while it is shown tell the list so.</summary>
public class DiscoveredPhone : System.ComponentModel.INotifyPropertyChanged
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Target { get; set; } = ""; // serial or ip:port
    public string ConnectionType { get; set; } = "Wi-Fi"; // "Wi-Fi", "Hotspot", "USB"
    public bool IsOnline { get; set; }
    public bool IsSaved { get; set; }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    private void Set<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new(name));
    }

    private LinkState _mic, _speaker, _call;
    private bool _callOnPc;
    private string _detail = "";
    private int _micLevel = 100, _speakerVolume;
    private SpeakerPart _part;
    public bool HasProblem { get; set; }
    public LinkState Mic { get => _mic; set => Set(ref _mic, value); }
    public LinkState Speaker { get => _speaker; set => Set(ref _speaker, value); }
    public LinkState Call { get => _call; set => Set(ref _call, value); }
    public bool CallOnPc { get => _callOnPc; set => Set(ref _callOnPc, value); }
    public bool IsPc => Id == "pc";
    public string Detail { get => _detail; set => Set(ref _detail, value); }
    public int MicLevel { get => _micLevel; set => Set(ref _micLevel, value); }
    public int SpeakerVolume { get => _speakerVolume; set => Set(ref _speakerVolume, value); }
    public SpeakerPart Part { get => _part; set => Set(ref _part, value); }

    public override string ToString() => Name;
}

/// <summary>What was chosen for one phone only.</summary>
public class PhoneTuning
{
    public int MicLevel { get; set; } = 100;
    public Dictionary<string, int> MicDelay { get; set; } = new(); // what Auto had to use before, by kind of connection
    public SpeakerPart Part { get; set; }
    public bool CallOnPc { get; set; } // its calls are heard on the PC
}

public enum WindowSize { Full, Card, Bar }

/// <summary>The two halves of the app.</summary>
[Flags] public enum Sides { None = 0, Mic = 1, Speaker = 2, Both = 3 }

public class AppSettings
{
    public const int CurrentVersion = 8;

    public int Version { get; set; } // 0 in files written before versions existed
    public List<SavedPhone> Phones { get; set; } = new();
    public List<string> ForgottenSerials { get; set; } = new(); // scans must not add these back
    public string? LastPhoneTarget { get; set; }
    public List<string> MicPhones { get; set; } = new(); // ids of the phones that Connect brings back
    public List<string> SpeakerPhones { get; set; } = new();
    public Dictionary<string, PhoneTuning> Tuning { get; set; } = new(); // by phone id
    public bool FollowVoice { get; set; } = true; // with several mics, the one that hears a voice best leads
    public string VoicePreset { get; set; } = "mic-voice-communication";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? RemoveNoise { get; set; } // version 2 only, now NoiseRemoval
    public NoiseRemoval NoiseRemoval { get; set; }
    public VoiceEffect VoiceEffect { get; set; }

    /// <summary>Semitones that the chosen voice is moved by.</summary>
    public int VoicePitch { get; set; }
    public float UsualPitch { get; set; } // in Hz, learnt while a voice is on, 0 while unknown
    public bool KeepOriginal { get; set; } // recordings also save the mic before the voice is changed
    public string PcMic { get; set; } = ""; // which of the PC's own mics, or empty for the usual one
    public int Volume { get; set; } = 100;
    public int PushToTalkKey { get; set; } // Windows virtual-key code, 0=Off
    public bool MuteSound { get; set; } = true;
    public int NoiseGateLevel { get; set; } // 0=Off, 1=Low, 2=Medium, 3=High
    public int BoostDb { get; set; } // -1=Auto
    public int BufferMs { get; set; } // 0=Auto
    public bool HdRawAudio { get; set; }
    public bool KeepWifiAwake { get; set; } = true;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ConnectOnStart { get; set; } // up to version 3, now StartWith
    public Sides StartWith { get; set; } // connected as soon as the app opens
    public Sides ShownSide { get; set; } = Sides.Mic;
    public SoundMode SoundMode { get; set; }
    public bool PhoneOnly { get; set; } = true; // the PC's own speakers are silent while the phone plays
    public string SoundFrom { get; set; } = ""; // name of the only program to play, or empty for everything
    public int SpeakerDelayMs { get; set; } // 0=Auto
    public bool RemoveEcho { get; set; } = true;
    public bool VolumeKeys { get; set; } = true; // the PC's volume keys turn the phone up and down
    public List<string> MutedOutputs { get; set; } = new(); // to be unmuted again, also after a crash
    public List<string> UnmuteLater { get; set; } = new(); // were unplugged when their sound should have come back
    public bool AutoReconnect { get; set; } = true;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public WindowSize WindowSize { get; set; }
    public bool CompactOnTop { get; set; } = true;
    public int? WindowX { get; set; } // screen pixels
    public int? WindowY { get; set; }
    public Look Look { get; set; } = new();
}

public class PhoneManager
{
    private readonly string _configDir;
    private readonly string _configPath;
    public AppSettings Settings { get; private set; } = new();
    public string? ScrcpyPath { get; private set; }
    public string? AdbPath { get; private set; }

    public PhoneManager()
    {
        _configDir = Files.Data;
        Directory.CreateDirectory(_configDir);
        _configPath = Path.Combine(_configDir, "settings.json");
        (ScrcpyPath, AdbPath) = Tools.Find();
        LoadSettings();
    }

    public void LoadSettings()
    {
        try
        {
            if (File.Exists(_configPath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_configPath));
                if (loaded != null) Settings = loaded;
            }
        }
        catch { Settings = new AppSettings(); }

        // Version 2 replaced the fixed 25-80 ms buffers with Auto, which still uses 50 ms on USB and hotspot
        if (Settings.Version < 2) Settings.BufferMs = 0;
        if (Settings.RemoveNoise == true) Settings.NoiseRemoval = NoiseRemoval.Light;
        Settings.RemoveNoise = null;
        if (Settings.ConnectOnStart == true) Settings.StartWith = Sides.Mic;
        Settings.ConnectOnStart = null;
        if (Settings.Version < 8) Settings.VoicePitch = 0; // was set by ear for voices that are gone
        Settings.VoiceEffect = VoiceCatalog.Current(Settings.VoiceEffect);
        Settings.Version = AppSettings.CurrentVersion;
    }

    public void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(_configDir);
            var json = JsonSerializer.Serialize(Settings, new JsonSerializerOptions { WriteIndented = true });
            // Swap in a finished file, so a crash mid-write can't lose the saved phones
            string temp = _configPath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, _configPath, overwrite: true);
        }
        catch { }
    }

    public async Task<(int exitCode, string stdout, string stderr)> RunAdbAsync(string args, int timeoutMs = 8000)
    {
        if (string.IsNullOrEmpty(AdbPath)) return (-1, "", Tools.Missing);
        var psi = new ProcessStartInfo
        {
            FileName = AdbPath,
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi);
        if (proc == null) return (-1, "", "Failed to start adb");

        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();

        var waitTask = proc.WaitForExitAsync();
        if (await Task.WhenAny(waitTask, Task.Delay(timeoutMs)) != waitTask)
        {
            try { proc.Kill(true); } catch { }
            return (-2, "", "ADB timed out");
        }
        return (proc.ExitCode, await outTask, await errTask);
    }

    public static async Task<bool> ProbeTcpAsync(string host, int port, int timeoutMs = 650)
    {
        try
        {
            using var tcp = new TcpClient();
            var connectTask = tcp.ConnectAsync(host, port);
            return await Task.WhenAny(connectTask, Task.Delay(timeoutMs)) == connectTask && tcp.Connected;
        }
        catch { return false; }
    }

    public async Task<string> GetFriendlyPhoneNameAsync(string target)
    {
        var (_, market, _) = await RunAdbAsync($"-s {target} shell getprop ro.product.marketname", 3000);
        market = market.Trim();
        if (!string.IsNullOrWhiteSpace(market)) return market;

        var (_, brand, _) = await RunAdbAsync($"-s {target} shell getprop ro.product.brand", 3000);
        var (_, model, _) = await RunAdbAsync($"-s {target} shell getprop ro.product.model", 3000);
        string combined = $"{brand.Trim()} {model.Trim()}".Trim();
        return string.IsNullOrWhiteSpace(combined) ? target : combined;
    }

    /// <summary>
    /// Connects over TCP and confirms the phone actually answers. adb's own text can't be trusted for this:
    /// its timeout error contains "connected party", and "already connected" is reported for dead sessions.
    /// </summary>
    public async Task<(bool ok, string message)> ConnectWirelessAsync(string target)
    {
        string message = "";
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var (_, connOut, connErr) = await RunAdbAsync($"connect {target}", 5000);
            message = (connOut + connErr).Trim();
            if (message.StartsWith("connected to") || message.StartsWith("already connected to"))
            {
                var (_, state, stateErr) = await RunAdbAsync($"-s {target} get-state", 3000);
                if (state.Trim() == "device") return (true, message);
                if (stateErr.Contains("unauthorized")) return (false, "Tap Allow on the phone screen, then try again");
            }
            await RunAdbAsync($"disconnect {target}", 3000); // drop the dead session before retrying
        }
        return (false, message);
    }

    private async Task<string> GetHardwareSerialAsync(string target)
    {
        var (_, serial, _) = await RunAdbAsync($"-s {target} shell getprop ro.serialno", 3000);
        return serial.Trim();
    }

    private const string TlsService = "._adb-tls-connect";

    /// <summary>Everything adb is connected to right now.</summary>
    public async Task<List<string>> OnlineTargetsAsync()
    {
        var (_, output, _) = await RunAdbAsync("devices", 5000);
        return output.Split('\n').Skip(1).Select(l => Regex.Split(l.Trim(), @"\s+"))
            .Where(p => p.Length >= 2 && p[1] == "device").Select(p => p[0]).ToList();
    }

    private async Task<string?> GetWifiIpAsync(string target)
    {
        var (_, route, _) = await RunAdbAsync($"-s {target} shell ip route", 4000);
        var ip = Regex.Match(route, @"src\s+(\d+\.\d+\.\d+\.\d+)");
        return ip.Success ? ip.Groups[1].Value : null;
    }

    /// <summary>
    /// Wireless debugging picks a new port each time, so the phone is also asked to listen on the fixed port 5555,
    /// which is what later scans look for.
    /// </summary>
    private async Task<bool> OpenFixedPortAsync(string target, string ip)
    {
        if (!await ProbeTcpAsync(ip, 5555))
        {
            await RunAdbAsync($"-s {target} tcpip 5555", 5000);
            for (int i = 0; i < 10 && !await ProbeTcpAsync(ip, 5555, 400); i++) await Task.Delay(300);
        }
        return (await ConnectWirelessAsync($"{ip}:5555")).ok;
    }

    /// <summary>Saves a phone that has just been paired and returns it ready to use, or null if it can't be reached.</summary>
    public async Task<DiscoveredPhone?> AdoptWirelessAsync(string target, string ip)
    {
        string serial = await GetHardwareSerialAsync(target), name = DistinctName(await GetFriendlyPhoneNameAsync(target), serial);
        string address = await OpenFixedPortAsync(target, ip) ? $"{ip}:5555" : target;
        if (!address.Contains(':')) return null;

        var saved = Settings.Phones.FirstOrDefault(p =>
            (serial.Length > 0 && string.Equals(p.Serial, serial, StringComparison.OrdinalIgnoreCase)) || p.Address == address);
        if (saved == null)
        {
            saved = new SavedPhone();
            Settings.Phones.Add(saved);
        }
        saved.Name = name;
        saved.Serial = serial;
        saved.Address = address;
        Settings.ForgottenSerials.Remove(serial);
        SaveSettings();
        return new DiscoveredPhone { Id = saved.Id, Name = name, Target = address, ConnectionType = ConnectionTypeOf(address), IsOnline = true, IsSaved = true };
    }

    /// <summary>Battery percentage and whether the phone is charging, or null if it didn't answer.</summary>
    public async Task<(int percent, bool charging)?> GetBatteryAsync(string target)
    {
        var (_, text, _) = await RunAdbAsync($"-s {target} shell dumpsys battery", 4000);
        var level = Regex.Match(text, @"^\s*level: (\d+)", RegexOptions.Multiline);
        if (!level.Success) return null;
        return (int.Parse(level.Groups[1].Value), Regex.IsMatch(text, @"powered: true"));
    }

    /// <summary>The PC's own hotspot: Windows and Linux (NetworkManager) each always use the same addresses.</summary>
    private static bool IsHotspot(string address) => address.StartsWith("192.168.137.") || address.StartsWith("10.42.");

    private static string ConnectionTypeOf(string target) =>
        !target.Contains(':') ? "USB" : IsHotspot(target) ? "Hotspot" : "Wi-Fi";

    /// <summary>Every address on the PC's hotspot and home network (not virtual adapters).</summary>
    private static IEnumerable<string> GetLocalSubnetIps()
    {
        var prefixes = new HashSet<string>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            var props = nic.GetIPProperties();
            bool hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork);
            foreach (var addr in props.UnicastAddresses)
            {
                string ip = addr.Address.ToString();
                if (IsHotspot(ip) || (hasGateway && (ip.StartsWith("192.168.") || ip.StartsWith("10."))))
                    prefixes.Add(ip[..(ip.LastIndexOf('.') + 1)]);
            }
        }
        return prefixes.SelectMany(p => Enumerable.Range(2, 253).Select(n => p + n));
    }

    private static async Task<List<string>> FindOpenAsync(IEnumerable<string> targets, int timeoutMs)
    {
        var probes = targets.Select(async target =>
        {
            var hp = target.Split(':');
            int port = hp.Length > 1 && int.TryParse(hp[1], out int p) ? p : 5555;
            return (target, open: await ProbeTcpAsync(hp[0], port, timeoutMs));
        });
        return (await Task.WhenAll(probes)).Where(r => r.open).Select(r => r.target).ToList();
    }

    private Task<List<DiscoveredPhone>>? _scan;

    /// <summary>Looks for phones. Several links may ask at once while reconnecting; they share one search.</summary>
    public async Task<List<DiscoveredPhone>> ScanPhonesAsync()
    {
        var scan = _scan ??= SearchAsync();
        try { return await scan; }
        finally { if (_scan == scan) _scan = null; }
    }

    public PhoneTuning TuningOf(string id)
    {
        if (!Settings.Tuning.TryGetValue(id, out var tuning)) Settings.Tuning[id] = tuning = new PhoneTuning();
        return tuning;
    }

    /// <summary>Two phones of the same model get a number, so they can be told apart.</summary>
    private string DistinctName(string name, string serial)
    {
        var taken = Settings.Phones.Where(p => p.Serial.Length > 0 && p.Serial != serial).Select(p => p.Name).ToHashSet();
        if (!taken.Contains(name)) return name;
        for (int n = 2; ; n++) if (!taken.Contains($"{name} {n}")) return $"{name} {n}";
    }

    private async Task<List<DiscoveredPhone>> SearchAsync()
    {
        var list = new List<DiscoveredPhone>();
        var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool settingsChanged = false;

        // Phones are recognised by hardware serial, because their IP changes whenever they switch network.
        async Task AddOnlineAsync(string target, bool onlyIfSaved = false)
        {
            if (!seenTargets.Add(target)) return;
            bool isTcp = target.Contains(':');
            string serial = isTcp ? await GetHardwareSerialAsync(target) : target;
            if (isTcp && Settings.ForgottenSerials.Contains(serial))
            {
                await RunAdbAsync($"disconnect {target}", 3000);
                return;
            }

            var saved = (serial.Length > 0 ? Settings.Phones.FirstOrDefault(p => string.Equals(p.Serial, serial, StringComparison.OrdinalIgnoreCase)) : null)
                        ?? Settings.Phones.FirstOrDefault(p => p.Serial.Length == 0 && string.Equals(p.Address, target, StringComparison.OrdinalIgnoreCase));
            if (saved == null && onlyIfSaved)
            {
                await RunAdbAsync($"disconnect {target}", 3000);
                return;
            }

            string name = saved?.Name ?? DistinctName(await GetFriendlyPhoneNameAsync(target), serial);
            if (isTcp)
            {
                if (saved == null)
                {
                    saved = new SavedPhone { Name = name, Serial = serial, Address = target };
                    Settings.Phones.Add(saved);
                    settingsChanged = true;
                }
                else if (saved.Address != target || (saved.Serial.Length == 0 && serial.Length > 0))
                {
                    if (Settings.LastPhoneTarget == saved.Address) Settings.LastPhoneTarget = target;
                    saved.Address = target;
                    if (serial.Length > 0) saved.Serial = serial;
                    settingsChanged = true;
                }
            }

            list.Add(new DiscoveredPhone
            {
                Id = saved?.Id ?? target,
                Name = name,
                Target = target,
                ConnectionType = ConnectionTypeOf(target),
                IsOnline = true,
                IsSaved = saved != null
            });
        }

        // 1. Devices adb already holds (USB + live Wi-Fi). Dead wireless sessions are dropped so they can reconnect.
        var (_, devOut, _) = await RunAdbAsync("devices", 5000);
        foreach (var raw in devOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            var parts = Regex.Split(raw.Trim(), @"\s+");
            if (parts.Length < 2 || parts[0].StartsWith("emulator-")) continue;
            if (parts[1] == "device" && parts[0].Contains(TlsService))
            {
                // A phone paired by QR code that adb reconnected by itself, for example after a restart
                if (await GetWifiIpAsync(parts[0]) is { } ip && await OpenFixedPortAsync(parts[0], ip)) await AddOnlineAsync($"{ip}:5555");
            }
            else if (parts[1] == "device") await AddOnlineAsync(parts[0]);
            else if (parts[1] == "offline" && parts[0].Contains(':')) await RunAdbAsync($"disconnect {parts[0]}", 3000);
        }

        // 2. Saved addresses and devices the PC has recently talked to
        var likely = Settings.Phones.Select(p => p.Address).Where(a => !string.IsNullOrWhiteSpace(a))
            .Concat(Tools.Neighbours().Select(ip => $"{ip}:5555"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(t => !seenTargets.Contains(t)).ToList();
        foreach (var target in await FindOpenAsync(likely, 700))
        {
            if ((await ConnectWirelessAsync(target)).ok) await AddOnlineAsync(target);
        }

        // 3. A saved phone is still missing: it may have a new address, so search the hotspot and home network.
        //    Unknown devices found this way are left alone.
        bool IsOnlineWirelessly(SavedPhone p) => list.Any(d => d.Id == p.Id && d.ConnectionType != "USB");
        if (Settings.Phones.Any(p => p.Serial.Length > 0 && !IsOnlineWirelessly(p)))
        {
            var rest = GetLocalSubnetIps().Select(ip => $"{ip}:5555").Where(t => !seenTargets.Contains(t));
            foreach (var target in await FindOpenAsync(rest, 1500))
            {
                if ((await ConnectWirelessAsync(target)).ok) await AddOnlineAsync(target, onlyIfSaved: true);
            }
        }

        if (settingsChanged) SaveSettings();

        // 4. Include offline saved phones at the bottom so user can see/remove them
        foreach (var saved in Settings.Phones)
        {
            if (string.IsNullOrWhiteSpace(saved.Address) || IsOnlineWirelessly(saved)) continue;
            // An old address-only entry for a phone that is already listed is just a leftover
            if (saved.Serial.Length == 0 && Settings.Phones.Any(p => p != saved && p.Serial.Length > 0 && p.Name == saved.Name)) continue;
            list.Add(new DiscoveredPhone
            {
                Id = saved.Id,
                Name = saved.Name,
                Target = saved.Address,
                ConnectionType = ConnectionTypeOf(saved.Address),
                IsOnline = false,
                IsSaved = true
            });
        }

        return list.OrderByDescending(d => d.IsOnline)
            .ThenBy(d => d.ConnectionType switch { "Hotspot" => 0, "Wi-Fi" => 1, _ => 2 })
            .ToList();
    }

    public async Task<(bool ok, string message, DiscoveredPhone? phone)> PairUsbPhoneForWirelessAsync()
    {
        var (_, devOut, _) = await RunAdbAsync("devices", 5000);
        var usbSerial = devOut.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Skip(1)
            .Select(l => Regex.Split(l.Trim(), @"\s+"))
            .Where(p => p.Length >= 2 && p[1] == "device" && !p[0].Contains(':') && !p[0].StartsWith("emulator-"))
            .Select(p => p[0])
            .OrderBy(s => Settings.Phones.Any(p => p.Serial == s && p.Address.Length > 0)) // with several plugged in, a new one first
            .FirstOrDefault();

        if (string.IsNullOrEmpty(usbSerial))
        {
            return (false, "No phone found. Turn on USB debugging, plug it in and tap Allow", null);
        }

        string name = DistinctName(await GetFriendlyPhoneNameAsync(usbSerial), usbSerial);
        var (_, routeOut, _) = await RunAdbAsync($"-s {usbSerial} shell ip route", 4000);
        var ipMatch = Regex.Match(routeOut, @"src\s+(\d+\.\d+\.\d+\.\d+)");
        if (!ipMatch.Success)
        {
            return (false, $"Found {name} over USB, but it isn't on Wi-Fi yet", null);
        }

        string ip = ipMatch.Groups[1].Value;
        await RunAdbAsync($"-s {usbSerial} tcpip 5555", 5000);
        await Task.Delay(2500);

        string target = $"{ip}:5555";
        if (!(await ConnectWirelessAsync(target)).ok)
        {
            return (false, $"Can't reach {name}. Put it on the same Wi-Fi as this PC", null);
        }

        var existing = Settings.Phones.FirstOrDefault(p =>
            string.Equals(p.Serial, usbSerial, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.Address, target, StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            existing.Name = name;
            existing.Serial = usbSerial;
            existing.Address = target;
        }
        else
        {
            existing = new SavedPhone { Name = name, Serial = usbSerial, Address = target };
            Settings.Phones.Add(existing);
        }
        Settings.ForgottenSerials.Remove(usbSerial);
        SaveSettings();

        return (true, $"{name} is ready. You can unplug it",
            new DiscoveredPhone
            {
                Id = existing.Id,
                Name = name,
                Target = target,
                ConnectionType = IsHotspot(ip) ? "Hotspot" : "Wi-Fi",
                IsOnline = true,
                IsSaved = true
            });
    }

    public async Task<(bool ok, string message)> AddManualPhoneAsync(string address, string? customName)
    {
        address = address.Trim();
        if (!address.Contains(':')) address += ":5555";

        var (connected, message) = await ConnectWirelessAsync(address);
        if (!connected)
        {
            return (false, $"Can't reach {address}");
        }

        string serial = await GetHardwareSerialAsync(address);
        string name = string.IsNullOrWhiteSpace(customName)
            ? DistinctName(await GetFriendlyPhoneNameAsync(address), serial)
            : customName.Trim();

        var existing = Settings.Phones.FirstOrDefault(p =>
            (serial.Length > 0 && string.Equals(p.Serial, serial, StringComparison.OrdinalIgnoreCase)) ||
            string.Equals(p.Address, address, StringComparison.OrdinalIgnoreCase));
        if (existing == null)
        {
            existing = new SavedPhone();
            Settings.Phones.Add(existing);
        }
        existing.Name = name;
        existing.Serial = serial;
        existing.Address = address;
        Settings.ForgottenSerials.Remove(serial);
        SaveSettings();

        return (true, $"{name} is ready");
    }

    /// <summary>Removes a saved phone and stops scans from adding it back until it is paired or added again.</summary>
    public async Task ForgetPhoneAsync(DiscoveredPhone phone)
    {
        var saved = Settings.Phones.FirstOrDefault(p => p.Id == phone.Id);
        if (saved == null) return;

        // Old address-only entries for the same phone would otherwise resurface in its place
        Settings.Phones.RemoveAll(p => p == saved || (p.Serial.Length == 0 && p.Name == saved.Name));
        if (saved.Serial.Length > 0 && !Settings.ForgottenSerials.Contains(saved.Serial))
            Settings.ForgottenSerials.Add(saved.Serial);
        if (Settings.LastPhoneTarget == saved.Address) Settings.LastPhoneTarget = null;
        Settings.MicPhones.Remove(saved.Id);
        Settings.SpeakerPhones.Remove(saved.Id);
        Settings.Tuning.Remove(saved.Id);
        SaveSettings();
        if (saved.Address.Length > 0) await RunAdbAsync($"disconnect {saved.Address}", 3000);
    }
}
