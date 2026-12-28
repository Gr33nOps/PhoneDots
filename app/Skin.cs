using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;

namespace PhoneDots;

public enum PictureFit { Fill, Whole, Stretch, Center }

/// <summary>A desktop picture and the part of the desktop it covers, in screen pixels.</summary>
public sealed record Wallpaper(string Path, PixelRect Area, PictureFit Fit);

/// <summary>
/// Turns a <see cref="Look"/> into the app's colours, corners and text sizes. Every control takes them from the
/// resources set here, so nothing else in the app contains a colour. Text always gets enough contrast
/// (4.5:1), whatever colour or picture is chosen.
/// </summary>
public static class Skin
{
    public static Look Look { get; private set; } = new();
    public static bool Dark { get; private set; } = true;
    public static double Scale => Look.Size / 100.0;
    public static bool Animate => Look.Motion == LookMotion.Full && _pcAnimates;

    /// <summary>The colours were worked out again.</summary>
    public static event Action? Changed;

    private static bool _pcAnimates = true;
    private static PixelPoint _place;
    private static (string path, DateTime time) _paletteOf;
    private static List<Color> _palette = new();

    public static void Start(Look look)
    {
        Look = look;
        if (Application.Current!.PlatformSettings is { } settings) settings.ColorValuesChanged += (_, _) => { AskPc(); Apply(Look); };
        Desktop.Changed += () => Avalonia.Threading.Dispatcher.UIThread.Post(() => { AskPc(); Apply(Look); });
        AskPc();
        Apply(look);
    }

    public static Color Get(string key) => ((ISolidColorBrush)Application.Current!.Resources[key]!).Color;

    /// <summary>The wallpaper's main colours, strongest first.</summary>
    public static IReadOnlyList<Color> Palette
    {
        get
        {
            if (Desktop.WallpaperAt(_place) is not { } wallpaper) return Array.Empty<Color>();
            var key = (wallpaper.Path, File.GetLastWriteTimeUtc(wallpaper.Path));
            if (key == _paletteOf) return _palette;
            _paletteOf = key;
            return _palette = Pictures.Palette(wallpaper.Path);
        }
    }

    /// <summary>The PC's accent colour.</summary>
    public static Color Accent { get; private set; } = Color.Parse("#8EA6BA");

    private static bool _pcIsDark = true;

    /// <summary>Kept, because Windows must not be asked while the window is being painted: that stops all further painting.</summary>
    private static bool AskPc()
    {
        var before = (Accent, _pcIsDark);
        var (accent, dark) = Desktop.Colours();
        var values = accent == null || dark == null ? Application.Current!.PlatformSettings?.GetColorValues() : null;
        Accent = accent ?? values?.AccentColor1 ?? Accent;
        _pcIsDark = dark ?? values?.ThemeVariant != PlatformThemeVariant.Light;
        return before != (Accent, _pcIsDark);
    }

    /// <summary>Looks again at the wallpaper, for when it or the window's screen may have changed.</summary>
    public static void Refresh(PixelPoint place)
    {
        _place = place;
        bool animates = Desktop.Animations, changed = AskPc();
        if (changed || Look.Source == LookSource.Wallpaper || animates != _pcAnimates) Apply(Look);
    }

    /// <summary>The colours a look comes out as on this PC right now.</summary>
    public static Dictionary<string, Color> Colours(Look look, out bool isDark)
    {
        var colour = look.Source switch
        {
            LookSource.Own when Oklab.TryParse(look.Own, out var own) => own,
            LookSource.Wallpaper when Palette is { Count: > 0 } palette => palette[0],
            _ => Accent
        };
        bool dark = isDark = look.Mode switch { LookMode.Auto => _pcIsDark, LookMode.Light => false, _ => true };
        var (l, c, h) = Oklab.From(colour);
        double tint = Math.Min(c, 0.13) * look.Tint / 100 * (dark ? 0.42 : 0.3); // backgrounds only hint at the colour
        Color Grey(double light, double strength = 1) => Oklab.To(light, tint * strength, h);

        // Muted must never look like on: next to a red or orange accent the warning colour moves away from it
        double near = ((h - 22 + 540) % 360) - 180;
        double red = c < 0.04 || Math.Abs(near) > 42 ? 22 : near >= 0 ? 358 : 70;
        Color top, bottom, raised, hover, line, text, dim, accent, alert;
        if (!dark)
        {
            top = Grey(0.975, 0.7); bottom = Grey(0.935);
            raised = Grey(0.9); hover = Grey(0.865); line = Grey(0.81);
            text = Grey(0.22); dim = Grey(0.46);
            accent = Oklab.To(Math.Clamp(l, 0.4, 0.56), c, h);
            alert = Oklab.To(0.53, 0.19, red);
        }
        else if (look.Mode == LookMode.Black)
        {
            top = bottom = Colors.Black;
            raised = Grey(0.21); hover = Grey(0.27); line = Grey(0.33);
            text = Grey(0.95); dim = Grey(0.72);
            accent = Oklab.To(Math.Clamp(l, 0.72, 0.92), c, h);
            alert = Oklab.To(0.72, 0.16, red);
        }
        else
        {
            top = Grey(0.265); bottom = Grey(0.21);
            raised = Grey(0.32); hover = Grey(0.365); line = Grey(0.405);
            text = Grey(0.955, 0.5); dim = Grey(0.75, 0.8);
            accent = Oklab.To(Math.Clamp(l, 0.72, 0.88), c, h);
            alert = Oklab.To(0.72, 0.16, red);
        }
        if (look.Back == LookBack.Solid) top = bottom = Oklab.To((Oklab.From(top).L + Oklab.From(bottom).L) / 2, look.Mode == LookMode.Black ? 0 : tint, h);
        // A picture can be anywhere in the range that Pictures.Backdrop squeezes it into, so text and buttons
        // have to stand out from its brightest place in dark looks and from its darkest in light ones
        bool picture = look.Back is LookBack.Wallpaper or LookBack.Picture;
        if (picture) (raised, hover, line) = dark ? (Grey(0.36), Grey(0.4), Grey(0.44)) : (Grey(0.83), Grey(0.79), Grey(0.74));
        var behind = picture ? new[] { Oklab.To(dark ? Pictures.DarkHigh : Pictures.LightLow, 0, 0) } : new[] { top, bottom };
        Color Read(Color value, double ratio, params Color[] on) => Oklab.Readable(value, ratio, dark, behind.Concat(on).ToArray());
        accent = Read(accent, 4.5, raised);
        alert = Read(alert, 4.5, raised);
        var onColour = dark ? Oklab.To(0.17, tint, h) : Colors.White;
        return new()
        {
            ["Top"] = top, ["Bottom"] = bottom, ["Raised"] = raised, ["Hover"] = hover, ["Line"] = line,
            ["Text"] = Read(text, 7, hover, line), ["Dim"] = Read(dim, 4.6, raised),
            ["Accent"] = accent, ["OnAccent"] = Oklab.Readable(onColour, 4.5, !dark, accent),
            ["Alert"] = alert, ["OnAlert"] = Oklab.Readable(onColour, 4.5, !dark, alert)
        };
    }

    public static void Apply(Look look)
    {
        Look = look;
        _pcAnimates = Desktop.Animations;
        var r = Application.Current!.Resources;
        var colours = Colours(look, out bool dark);
        foreach (var (key, value) in colours) r[key] = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(value);
        Dark = dark;

        double corner = look.Corners;
        r["WindowCorner"] = new CornerRadius(corner);
        r["Corner"] = new CornerRadius(Math.Min(corner * 0.45, 14)); // buttons, fields, tiles
        r["CornerSmall"] = new CornerRadius(Math.Min(corner * 0.3, 9)); // what sits inside those
        r["CornerFull"] = new CornerRadius(corner < 6 ? corner * 0.5 : 99); // switches and slider ends
        r["ButtonCorner"] = new CornerRadius(look.Buttons switch { LookButtons.Circle => 99, LookButtons.Soft => 18, LookButtons.Square => Math.Min(corner * 0.3, 6), _ => 99 });

        double size = look.Text / 100.0;
        r["TextSmall"] = 12.5 * size;
        r["TextBody"] = 14 * size;
        r["TextTitle"] = 17 * size;
        r["TextState"] = 30 * size;
        r["RowHeight"] = look.Spacing switch { LookSpacing.Compact => 36.0, LookSpacing.Roomy => 50.0, _ => 42.0 };
        r["IconLine"] = look.Lines switch { LookLines.Thin => 1.35, LookLines.Bold => 2.4, _ => 1.8 };
        r["Font"] = look.Font.Length > 0 ? new FontFamily($"{look.Font}, {Figtree}") : new FontFamily(Figtree);
        r["Fast"] = TimeSpan.FromMilliseconds(Animate ? 120 : 0);
        Application.Current.RequestedThemeVariant = Dark ? ThemeVariant.Dark : ThemeVariant.Light;
        Changed?.Invoke();
    }

    public const string Figtree = "avares://PhoneDots/fonts#Figtree";
}

/// <summary>Reads pictures small, because a window background and a palette need no detail.</summary>
public static class Pictures
{
    public const double DarkHigh = 0.27, LightLow = 0.9;

    /// <summary>Up to six clearly different colours, those that stand out first.</summary>
    public static List<Color> Palette(string path)
    {
        try
        {
            using var small = Read(path, 64);
            var pixels = Pixels(small, out int width, out int height);
            // Sorted into hue drawers; colourful pixels count for more than grey ones
            var drawers = new (double weight, double l, double c, double x, double y)[24];
            double all = 0, greyL = 0;
            for (int i = 0; i < width * height; i++)
            {
                var (l, c, h) = Oklab.From(Color.FromRgb(pixels[4 * i + 2], pixels[4 * i + 1], pixels[4 * i]));
                greyL += l;
                double weight = c * c * (l is > 0.15 and < 0.97 ? 1 : 0.1);
                int drawer = (int)(((h % 360 + 360) % 360) / 15) % 24;
                double angle = h * Math.PI / 180;
                ref var d = ref drawers[drawer];
                d = (d.weight + weight, d.l + weight * l, d.c + weight * c, d.x + weight * Math.Cos(angle), d.y + weight * Math.Sin(angle));
                all += weight;
            }
            var found = new List<(double h, Color color)>();
            foreach (var d in drawers.OrderByDescending(d => d.weight))
            {
                if (d.weight < all * 0.03 || d.weight / (width * height) < 0.00002 || found.Count == 6) break;
                double hue = Math.Atan2(d.y, d.x) * 180 / Math.PI;
                if (found.Any(f => Math.Abs((f.h - hue + 540) % 360 - 180) < 22)) continue;
                found.Add((hue, Oklab.To(Math.Clamp(d.l / d.weight, 0.5, 0.82), Math.Max(d.c / d.weight, 0.045), hue)));
            }
            if (found.Count == 0) found.Add((0, Oklab.To(Math.Clamp(greyL / (width * height), 0.5, 0.82), 0, 0))); // black and white
            return found.Select(f => f.color).ToList();
        }
        catch (Exception ex)
        {
            Log.Write($"Can't read the wallpaper's colours: {ex.Message}");
            return new();
        }
    }

    /// <summary>
    /// The picture as a background: small, softened, and its lightness squeezed into the narrow range in which the
    /// theme's text stays readable on it.
    /// </summary>
    public static Bitmap Backdrop(string path, int blur, bool dark, double tint)
    {
        using var small = Read(path, 480);
        var pixels = Pixels(small, out int width, out int height);
        Blur(pixels, width, height, (int)Math.Round(blur / 100.0 * 40));
        double low = dark ? 0.14 : LightLow, high = dark ? DarkHigh : 0.985, strength = 0.35 + tint * 0.5;
        var table = new Dictionary<int, (byte, byte, byte)>(); // similar pixels are common after softening
        for (int i = 0; i < pixels.Length; i += 4)
        {
            int key = (pixels[i] >> 2) | (pixels[i + 1] >> 2) << 6 | (pixels[i + 2] >> 2) << 12;
            if (!table.TryGetValue(key, out var made))
            {
                var (l, c, h) = Oklab.From(Color.FromRgb(pixels[i + 2], pixels[i + 1], pixels[i]));
                var o = Oklab.To(low + (high - low) * l, Math.Min(c * strength, dark ? 0.07 : 0.045), h);
                table[key] = made = (o.B, o.G, o.R);
            }
            (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = (made.Item1, made.Item2, made.Item3, 255);
        }
        unsafe
        {
            fixed (byte* p = pixels)
                return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Opaque, (nint)p, new PixelSize(width, height), new Vector(96, 96), width * 4);
        }
    }

    private static Bitmap Read(string path, int width)
    {
        using var file = File.OpenRead(path);
        return Bitmap.DecodeToWidth(file, width, BitmapInterpolationMode.MediumQuality);
    }

    private static unsafe byte[] Pixels(Bitmap picture, out int width, out int height)
    {
        (width, height) = (picture.PixelSize.Width, picture.PixelSize.Height);
        using var plain = new RenderTargetBitmap(picture.PixelSize);
        using (var context = plain.CreateDrawingContext()) context.DrawImage(picture, new Rect(0, 0, width, height));
        var pixels = new byte[width * height * 4];
        fixed (byte* p = pixels) plain.CopyPixels(new PixelRect(0, 0, width, height), (nint)p, pixels.Length, width * 4);
        if (plain.Format == PixelFormat.Rgba8888)
            for (int i = 0; i < pixels.Length; i += 4) (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
        return pixels;
    }

    /// <summary>Three passes of a moving average, which look like a proper blur.</summary>
    private static void Blur(byte[] pixels, int width, int height, int radius)
    {
        if (radius < 1) return;
        var line = new byte[Math.Max(width, height)];
        for (int pass = 0; pass < 3; pass++)
            for (int channel = 0; channel < 3; channel++)
            {
                for (int y = 0; y < height; y++) Average(pixels, y * width * 4 + channel, 4, width, radius, line);
                for (int x = 0; x < width; x++) Average(pixels, x * 4 + channel, width * 4, height, radius, line);
            }
    }

    private static void Average(byte[] pixels, int start, int step, int count, int radius, byte[] line)
    {
        for (int i = 0; i < count; i++) line[i] = pixels[start + i * step];
        int sum = 0, span = 2 * radius + 1;
        for (int i = -radius; i <= radius; i++) sum += line[Math.Clamp(i, 0, count - 1)];
        for (int i = 0; i < count; i++)
        {
            pixels[start + i * step] = (byte)(sum / span);
            sum += line[Math.Min(i + radius + 1, count - 1)] - line[Math.Max(i - radius, 0)];
        }
    }
}
