using System.Diagnostics;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;

namespace PhoneDots;

/// <summary>What the app asks of the Linux desktop: its colours, wallpaper, notifications, folders. GNOME, Cinnamon, MATE, KDE and Xfce.</summary>
internal static class Desktop
{
    private sealed record State(Color? Accent, bool? Dark, bool Animations, string Picture, PictureFit Fit);

    private static readonly object Sync = new();
    private static readonly string Config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } own ? own
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
    // Every setting of the desktop ends up in one of these, so nothing has to be asked while they stay the same
    private static readonly string[] Stores = { "dconf/user", "kdeglobals", "plasma-org.kde.plasma.desktop-appletsrc", "xfce4/xfconf/xfce-perchannel-xml/xfce4-desktop.xml", "xfce4/xfconf/xfce-perchannel-xml/xsettings.xml" };
    private static State? _state;
    private static long _seen;
    private static bool _asking;
    private static readonly List<FileSystemWatcher> Watchers = new();
    private static readonly System.Threading.Timer Soon = new(_ => { var now = Now; });

    /// <summary>The colours, the wallpaper or the animations are different now. Can come from any thread.</summary>
    public static event Action? Changed;

    /// <summary>Lets the system tell when a settings file is written, which costs nothing in between.</summary>
    private static void Watch()
    {
        foreach (var folder in Stores.GroupBy(file => Path.GetDirectoryName(Path.Combine(Config, file))!).Where(folder => Directory.Exists(folder.Key)))
        {
            try
            {
                var watcher = new FileSystemWatcher(folder.Key) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite };
                foreach (string file in folder) watcher.Filters.Add(Path.GetFileName(file));
                watcher.Changed += (_, _) => Soon.Change(300, Timeout.Infinite); // one change often writes several times
                watcher.Created += (_, _) => Soon.Change(300, Timeout.Infinite);
                watcher.Renamed += (_, _) => Soon.Change(300, Timeout.Infinite);
                watcher.EnableRaisingEvents = true;
                Watchers.Add(watcher);
            }
            catch (Exception ex) { Log.Write($"Watching the desktop: {ex.Message}"); }
        }
    }

    public static (Color? accent, bool? dark) Colours() => (Now.Accent, Now.Dark);
    public static bool Animations => Now.Animations;

    private static State Now
    {
        get
        {
            long changed = Stores.Select(file => File.GetLastWriteTimeUtc(Path.Combine(Config, file)).Ticks).Max();
            lock (Sync)
            {
                if (_state == null)
                {
                    (_state, _seen) = (Look(), changed);
                    Watch();
                }
                else if (changed != _seen && !_asking)
                {
                    // Asking takes a moment, so the window gets the old answer now and is told when there is a new one
                    _asking = true;
                    Task.Run(() =>
                    {
                        var state = Look();
                        bool different;
                        lock (Sync)
                        {
                            different = state != _state;
                            (_state, _seen, _asking) = (state, changed, false);
                        }
                        if (different) Changed?.Invoke();
                    });
                }
                return _state;
            }
        }
    }

    private static State Look()
    {
        try
        {
            if (Session.Is("KDE")) return LookAtKde();
            if (Session.Is("XFCE")) return LookAtXfce();
            string maker = Session.Is("Cinnamon") ? "org.cinnamon.desktop" : Session.Is("MATE") ? "org.mate" : "org.gnome.desktop";
            bool mate = maker == "org.mate";
            string theme = Setting(maker + ".interface", "gtk-theme");
            string scheme = Setting(Session.Is("GNOME") || Session.Is("Unity") ? "org.gnome.desktop.interface" : "org.x.apps.portal", "color-scheme");
            bool dark = scheme == "prefer-dark" || theme.Contains("dark", StringComparison.OrdinalIgnoreCase);
            string picture = mate ? Setting("org.mate.background", "picture-filename")
                : dark && maker == "org.gnome.desktop" ? Setting("org.gnome.desktop.background", "picture-uri-dark") : "";
            if (picture.Length == 0) picture = Setting(maker + ".background", "picture-uri");
            var fit = Setting(maker + ".background", "picture-options") switch
            {
                "none" => (PictureFit?)null, "scaled" => PictureFit.Whole, "stretched" => PictureFit.Stretch, "centered" or "wallpaper" => PictureFit.Center, _ => PictureFit.Fill
            };
            string moves = Setting(mate ? "org.mate.interface" : "org.gnome.desktop.interface", "enable-animations");
            return new State(AccentOf(theme) ?? Named(maker == "org.gnome.desktop" ? Setting("org.gnome.desktop.interface", "accent-color") : ""),
                dark, moves != "false", fit == null ? "" : FileOf(picture), fit ?? PictureFit.Fill);
        }
        catch (Exception ex)
        {
            Log.Write($"Desktop: {ex.Message}");
            return new State(null, null, true, "", PictureFit.Fill);
        }
    }

    private static State LookAtKde()
    {
        var globals = Ini("kdeglobals");
        Color? Of(string key) => globals.TryGetValue(key, out string? value) && value.Split(',') is { Length: >= 3 } p && byte.TryParse(p[0], out byte r) && byte.TryParse(p[1], out byte g) && byte.TryParse(p[2], out byte b)
            ? Color.FromRgb(r, g, b) : null;
        var window = Of("[Colors:Window]BackgroundNormal");
        bool? dark = window is { } w ? w.R + w.G + w.B < 384 : null;
        string picture = Ini("plasma-org.kde.plasma.desktop-appletsrc").Where(p => p.Key.Contains("Wallpaper") && p.Key.EndsWith("]Image")).Select(p => p.Value).FirstOrDefault() ?? "";
        picture = FileOf(picture);
        if (Directory.Exists(picture)) // a package with one picture for each screen size
            picture = Directory.EnumerateFiles(Path.Combine(picture, "contents", "images")).OrderByDescending(f => new FileInfo(f).Length).FirstOrDefault() ?? "";
        return new State(Of("[General]AccentColor") ?? Of("[Colors:Selection]BackgroundNormal"), dark, globals.GetValueOrDefault("[KDE]AnimationDurationFactor") != "0", picture, PictureFit.Fill);
    }

    private static State LookAtXfce()
    {
        string theme = Ask("xfconf-query", "-c", "xsettings", "-p", "/Net/ThemeName") ?? "";
        string? property = Ask("xfconf-query", "-c", "xfce4-desktop", "-l")?.Split('\n').FirstOrDefault(p => p.EndsWith("last-image"));
        string picture = property == null ? "" : Ask("xfconf-query", "-c", "xfce4-desktop", "-p", property) ?? "";
        return new State(AccentOf(theme), theme.Contains("dark", StringComparison.OrdinalIgnoreCase), true, FileOf(picture), PictureFit.Fill);
    }

    /// <summary>Ubuntu and Mint choose their accent colour by picking a theme.</summary>
    private static Color? AccentOf(string theme)
    {
        string name = theme.ToLowerInvariant();
        string? code = null;
        if (name.StartsWith("yaru")) code = name.Replace("yaru", "").Replace("-dark", "").Trim('-') switch
        {
            "" => "#E95420", "bark" => "#787859", "sage" => "#657B69", "olive" => "#4B8501", "viridian" => "#03875B", "prussiangreen" => "#308280", "blue" => "#0073E5",
            "purple" => "#7764D8", "magenta" => "#B34CB3", "red" => "#DA3450", "wartybrown" => "#B39169", "yellow" => "#C88800", _ => null
        };
        else if (name.StartsWith("mint-")) code = name.Split('-')[^1] switch
        {
            "aqua" => "#1F9EDE", "blue" => "#0C75DE", "grey" => "#70737A", "orange" => "#FF7139", "pink" => "#E54980", "purple" => "#8C5DD9", "red" => "#E82127",
            "sand" => "#C5A07C", "teal" => "#199CA8", _ => "#35A854"
        };
        return code == null ? null : Color.Parse(code);
    }

    /// <summary>GNOME's own accent colours.</summary>
    private static Color? Named(string name) => name switch
    {
        "blue" => Color.Parse("#3584E4"), "teal" => Color.Parse("#2190A4"), "green" => Color.Parse("#3A944A"), "yellow" => Color.Parse("#C88800"), "orange" => Color.Parse("#ED5B00"),
        "red" => Color.Parse("#E62D42"), "pink" => Color.Parse("#D56199"), "purple" => Color.Parse("#9141AC"), "slate" => Color.Parse("#6F8396"), _ => null
    };

    /// <summary>A path out of a file address. Slideshows give their first picture.</summary>
    private static string FileOf(string address)
    {
        string path = address.StartsWith("file://") ? Uri.UnescapeDataString(address[7..]) : address;
        if (path.EndsWith(".xml") && File.Exists(path)) path = Regex.Match(File.ReadAllText(path), @"<(?:file|from)>\s*([^<]+?)\s*</").Groups[1].Value;
        return path;
    }

    private static Dictionary<string, string> Ini(string file)
    {
        var values = new Dictionary<string, string>();
        string path = Path.Combine(Config, file), section = "";
        if (File.Exists(path)) foreach (string line in File.ReadLines(path))
        {
            if (line.StartsWith('[')) section = line.Trim();
            else if (line.IndexOf('=') is > 0 and var at) values[section + line[..at]] = line[(at + 1)..];
        }
        return values;
    }

    private static string Setting(string schema, string key) => (Ask("gsettings", "get", schema, key) ?? "").Trim('\'', '"');

    public static string? Ask(string program, params string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            _ = process.StandardError.ReadToEndAsync();
            string answer = process.StandardOutput.ReadToEnd().Trim();
            return process.WaitForExit(3000) && process.ExitCode == 0 ? answer : null;
        }
        catch { return null; } // not installed
    }

    /// <summary>The picture behind a window, the screen it fills and how it fills it. Null for a plain colour.</summary>
    public static Wallpaper? WallpaperAt(PixelPoint point)
    {
        var state = Now;
        if (!File.Exists(state.Picture)) return null;
        var screens = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Windows.FirstOrDefault()?.Screens;
        var screen = screens?.ScreenFromPoint(point) ?? screens?.Primary;
        return new Wallpaper(state.Picture, screen?.Bounds ?? new PixelRect(0, 0, 1920, 1080), state.Fit);
    }

    public static void OpenFolder(string path) => Launch("xdg-open", path);

    public static void OpenSoundSettings()
    {
        if (Session.Is("Cinnamon")) Launch("cinnamon-settings", "sound");
        else if (Session.Is("KDE")) Launch("systemsettings", "kcm_pulseaudio");
        else if (Session.Is("MATE")) Launch("mate-volume-control");
        else if (Session.Is("GNOME") || Session.Is("Unity")) Launch("gnome-control-center", "sound");
        else Launch("pavucontrol");
    }

    public static void Notify(string message) => Launch("notify-send", "-a", "PhoneDots", "-i", "phonedots", "PhoneDots", message);

    private static void Launch(string program, params string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo(program) { UseShellExecute = false };
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
            Process.Start(start)?.Dispose();
        }
        catch (Exception ex) { Log.Write($"{program}: {ex.Message}"); }
    }
}
