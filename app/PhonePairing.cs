using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Zeroconf;

namespace PhoneDots;

/// <summary>What the QR code tells the phone: the name to announce itself under, and a one-time password.</summary>
public sealed record PairingCode(string Name, string Password)
{
    private const string Letters = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public static PairingCode Create() =>
        new("phonedots-" + RandomNumberGenerator.GetString(Letters, 6), RandomNumberGenerator.GetString(Letters, 12));

    /// <summary>The format Android's "Pair device with QR code" expects.</summary>
    public string QrText => $"WIFI:T:ADB;S:{Name};P:{Password};;";
}

public sealed record PairingResult(bool Ok, string Message, DiscoveredPhone? Phone = null);

/// <summary>Android 11+ wireless pairing, without a USB cable.</summary>
public sealed class PhonePairing
{
    private const string PairingService = "_adb-tls-pairing._tcp";
    private const string ConnectService = "_adb-tls-connect._tcp";

    private readonly PhoneManager _phones;

    public PhonePairing(PhoneManager phones) => _phones = phones;

    /// <summary>Waits until a phone scans the code, then pairs, connects and saves it.</summary>
    public async Task<PairingResult> PairByQrAsync(PairingCode code, IProgress<string> progress, CancellationToken cancel)
    {
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var found = (await FindServicesAsync(PairingService, cancel)).FirstOrDefault(s => s.name == code.Name);
            if (found.address != null)
            {
                progress.Report("Phone found. Pairing");
                return await PairAsync(found.address, code.Password, progress, cancel);
            }
            await Task.Delay(500, cancel);
        }
    }

    /// <summary>Pairs with the address and six-digit code shown under "Pair device with pairing code".</summary>
    public async Task<PairingResult> PairAsync(string address, string password, IProgress<string> progress, CancellationToken cancel)
    {
        var (_, output, error) = await _phones.RunAdbAsync($"pair {address} {password}", 15000);
        var paired = Regex.Match(output, @"Successfully paired to .*\[guid=(?<guid>[^\]]+)\]");
        if (!paired.Success)
        {
            string reason = (output + error).Trim();
            Log.Write($"Pairing with {address} failed: {reason}");
            return new(false, "The phone refused. Close the code on your phone, open it again and retry");
        }

        progress.Report("Paired. Connecting");
        string guid = paired.Groups["guid"].Value, ip = address[..address.LastIndexOf(':')];
        for (int attempt = 0; attempt < 12; attempt++)
        {
            cancel.ThrowIfCancellationRequested();
            // adb often connects to a newly paired phone by itself, under its service name
            string? target = (await _phones.OnlineTargetsAsync()).FirstOrDefault(t => t.StartsWith(guid));
            if (target == null)
            {
                var services = await FindServicesAsync(ConnectService, cancel);
                string? open = services.FirstOrDefault(s => s.name == guid).address ?? services.FirstOrDefault(s => s.address.StartsWith(ip + ":")).address;
                if (open != null && (await _phones.ConnectWirelessAsync(open)).ok) target = open;
            }
            if (target != null)
            {
                var phone = await _phones.AdoptWirelessAsync(target, ip);
                return phone == null
                    ? new(false, "Paired, but the phone stopped answering. Check that both are on the same Wi-Fi")
                    : new(true, $"{phone.Name} is ready", phone);
            }
            await Task.Delay(700, cancel);
        }
        return new(false, "Paired, but couldn't connect. Turn Wireless debugging off and on, then retry");
    }

    /// <summary>Asks adb and the network directly, because adb misses phones on PCs with several network adapters.</summary>
    private async Task<List<(string name, string address)>> FindServicesAsync(string service, CancellationToken cancel)
    {
        var direct = SearchNetworkAsync(service, cancel);
        var (_, output, _) = await _phones.RunAdbAsync("mdns services", 4000);
        var found = ParseAdbServices(output, service);
        found.AddRange(await direct);
        return found;
    }

    public static List<(string name, string address)> ParseAdbServices(string output, string service) =>
        output.Split('\n')
            .Select(line => Regex.Split(line.Trim(), @"\s+"))
            .Where(p => p.Length >= 3 && p[1].TrimEnd('.') == service && p[2].Contains(':'))
            .Select(p => (p[0], p[2])).ToList();

    private static async Task<List<(string name, string address)>> SearchNetworkAsync(string service, CancellationToken cancel)
    {
        var found = new List<(string, string)>();
        try
        {
            foreach (var host in await ZeroconfResolver.ResolveAsync($"{service}.local.", TimeSpan.FromSeconds(1.5), cancellationToken: cancel))
            {
                foreach (var entry in host.Services.Values)
                {
                    string name = entry.ServiceName.Split($".{service}")[0];
                    foreach (string ip in host.IPAddresses.Where(a => IPAddress.TryParse(a, out var parsed) && parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork))
                        found.Add((name, $"{ip}:{entry.Port}"));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { } // adb's own list is still used
        return found;
    }
}
