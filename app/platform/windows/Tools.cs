using System.Net;
using System.Runtime.InteropServices;

namespace PhoneDots;

/// <summary>Finds scrcpy, adb and nearby devices.</summary>
internal static class Tools
{
    public const string Missing = "scrcpy is missing. Install PhoneDots again";

    /// <summary>The pair that belongs together, so their versions match.</summary>
    public static (string? scrcpy, string adb) Find()
    {
        string own = Path.Combine(AppContext.BaseDirectory, "scrcpy", "scrcpy.exe"); // comes with the app
        if (File.Exists(own)) return (own, Path.Combine(AppContext.BaseDirectory, "scrcpy", "adb.exe"));
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Packages");
        string? scrcpy = Directory.Exists(root) ? Directory.EnumerateDirectories(root, "*scrcpy*")
            .SelectMany(folder => Directory.EnumerateFiles(folder, "scrcpy.exe", SearchOption.AllDirectories)).FirstOrDefault() : null;
        scrcpy ??= (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(folder => Path.Combine(folder, "scrcpy.exe")).FirstOrDefault(File.Exists);
        string? adb = scrcpy == null ? null : Path.Combine(Path.GetDirectoryName(scrcpy)!, "adb.exe");
        return (scrcpy, File.Exists(adb) ? adb : "adb.exe");
    }

    public static void Prepare(IDictionary<string, string?> environment) { }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern int GetIpNetTable(IntPtr pIpNetTable, ref int pdwSize, bool bOrder);

    /// <summary>Devices on the hotspot or home network that Windows has talked to lately.</summary>
    public static List<string> Neighbours()
    {
        var results = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            int size = 0;
            GetIpNetTable(IntPtr.Zero, ref size, false);
            if (size <= 0) return results.ToList();
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                if (GetIpNetTable(buf, ref size, false) == 0)
                {
                    int count = Marshal.ReadInt32(buf);
                    IntPtr rowPtr = IntPtr.Add(buf, 4);
                    // MIB_IPNETROW is 24 bytes
                    for (int i = 0; i < count; i++)
                    {
                        uint addr = (uint)Marshal.ReadInt32(rowPtr, 16);
                        int type = Marshal.ReadInt32(rowPtr, 20); // 3=dynamic, 4=static
                        if (type == 3 || type == 4)
                        {
                            var ip = new IPAddress(addr).ToString();
                            // Prioritize Mobile Hotspot (192.168.137.x) and standard home LAN (192.168.x.x)
                            if (ip.StartsWith("192.168.137.") && !ip.EndsWith(".1") && !ip.EndsWith(".255"))
                                results.Add(ip);
                            else if (ip.StartsWith("192.168.") && !ip.EndsWith(".1") && !ip.EndsWith(".255"))
                                results.Add(ip);
                        }
                        rowPtr = IntPtr.Add(rowPtr, 24);
                    }
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { }
        return results.ToList();
    }
}
