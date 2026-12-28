using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;

namespace PhoneDots;

/// <summary>What the app asks of the Windows desktop: its wallpaper, notifications, folders.</summary>
internal static class Desktop
{
    /// <summary>Accent colour and dark mode come from Avalonia, which gets them right on Windows.</summary>
    public static (Avalonia.Media.Color? accent, bool? dark) Colours() => (null, null);
    public static event Action? Changed { add { } remove { } } // Windows tells the window itself

    /// <summary>The picture behind a window, the screen it fills and how it fills it. Null for a plain colour.</summary>
    public static Wallpaper? WallpaperAt(PixelPoint point)
    {
        try
        {
            var desktop = (IDesktopWallpaper)new DesktopWallpaper();
            desktop.GetMonitorDevicePathCount(out uint count);
            Wallpaper? first = null;
            for (uint i = 0; i < count; i++)
            {
                if (desktop.GetMonitorDevicePathAt(i, out string monitor) != 0 || desktop.GetMonitorRECT(monitor, out var r) != 0) continue;
                if (desktop.GetWallpaper(monitor, out string path) != 0 || !File.Exists(path)) path = Shown();
                if (!File.Exists(path)) continue;
                desktop.GetPosition(out int position);
                var area = new PixelRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
                var found = new Wallpaper(path, area, position switch { 2 => PictureFit.Stretch, 3 => PictureFit.Whole, 0 or 1 => PictureFit.Center, _ => PictureFit.Fill });
                if (area.Contains(point)) return found;
                first ??= found;
            }
            return first;
        }
        catch (Exception ex)
        {
            Log.Write($"No wallpaper: {ex.Message}");
            return null;
        }
    }

    /// <summary>Slideshows and programs that change the wallpaper leave Windows' own copy here.</summary>
    private static string Shown() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Themes\TranscodedWallpaper");

    public static bool Animations => !SystemParametersInfo(0x1042, 0, out bool on, 0) || on;

    public static void OpenFolder(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    public static void OpenSoundSettings() => Process.Start(new ProcessStartInfo("ms-settings:sound") { UseShellExecute = true });

    /// <summary>
    /// A Windows notification from the app's tray icon. Avalonia owns that icon and has no way to do this,
    /// so its window is found by its class and asked directly.
    /// </summary>
    public static void Notify(string message)
    {
        uint own = (uint)Environment.ProcessId;
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out uint process);
            if (process != own) return true;
            var name = new char[80];
            int length = GetClassName(window, name, name.Length);
            if (!new string(name, 0, length).StartsWith("Avalonia")) return true;
            var data = new NotifyData { Size = (uint)Marshal.SizeOf<NotifyData>(), Window = window, Flags = 0x10, Tip = "", Info = message, Title = "PhoneDots", InfoFlags = 4 };
            for (data.Id = 0; data.Id < 8; data.Id++) if (ShellNotifyIcon(1, ref data)) return false;
            return true;
        }, 0);
    }

    private delegate bool Found(nint window, nint tag);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Found found, nint tag);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")] private static extern int GetClassName(nint window, [Out] char[] name, int size);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")] private static extern bool SystemParametersInfo(uint action, uint number, out bool value, uint flags);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "Shell_NotifyIconW")] private static extern bool ShellNotifyIcon(uint message, ref NotifyData data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Callback;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Title;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [ComImport, Guid("C2CF3110-460E-4fc1-B9D0-8A1C0C9CC4BD")] private class DesktopWallpaper { }

    [ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDesktopWallpaper
    {
        [PreserveSig] int SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitor, [MarshalAs(UnmanagedType.LPWStr)] string path);
        [PreserveSig] int GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitor, [MarshalAs(UnmanagedType.LPWStr)] out string path);
        [PreserveSig] int GetMonitorDevicePathAt(uint index, [MarshalAs(UnmanagedType.LPWStr)] out string monitor);
        [PreserveSig] int GetMonitorDevicePathCount(out uint count);
        [PreserveSig] int GetMonitorRECT([MarshalAs(UnmanagedType.LPWStr)] string monitor, out Rect rect);
        [PreserveSig] int SetBackgroundColor(uint color);
        [PreserveSig] int GetBackgroundColor(out uint color);
        [PreserveSig] int SetPosition(int position);
        [PreserveSig] int GetPosition(out int position);
    }
}
