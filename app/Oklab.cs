using Avalonia.Media;

namespace PhoneDots;

/// <summary>
/// Colours by lightness, strength and hue as the eye sees them (OKLCH by Björn Ottosson). Unlike HSL, equal lightness
/// looks equally light in every hue, so one set of numbers gives a readable theme for any colour people choose.
/// </summary>
public static class Oklab
{
    public static (double L, double C, double H) From(Color color)
    {
        var (l, a, b) = Lab(color);
        return (l, Math.Sqrt(a * a + b * b), Math.Atan2(b, a) * 180 / Math.PI);
    }

    public static (double L, double A, double B) Lab(Color c)
    {
        double r = Linear(c.R), g = Linear(c.G), b = Linear(c.B);
        double l = Math.Cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
        double m = Math.Cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
        double s = Math.Cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);
        return (0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * s,
            1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s,
            0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * s);
    }

    /// <summary>The colour a screen can show with this lightness and hue; its strength gives way if it has to.</summary>
    public static Color To(double l, double c, double h)
    {
        double a = Math.Cos(h * Math.PI / 180), b = Math.Sin(h * Math.PI / 180);
        for (; c > 0.002; c *= 0.94)
            if (Rgb(l, a * c, b * c, out var color)) return color;
        Rgb(l, 0, 0, out var grey);
        return grey;
    }

    private static bool Rgb(double L, double a, double b, out Color color)
    {
        double l = Math.Pow(L + 0.3963377774 * a + 0.2158037573 * b, 3);
        double m = Math.Pow(L - 0.1055613458 * a - 0.0638541728 * b, 3);
        double s = Math.Pow(L - 0.0894841775 * a - 1.2914855480 * b, 3);
        double r = 4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s;
        double g = -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s;
        double n = -0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s;
        color = Color.FromRgb(Byte(r), Byte(g), Byte(n));
        const double e = 0.0005;
        return r is >= -e and <= 1 + e && g is >= -e and <= 1 + e && n is >= -e and <= 1 + e;
    }

    private static double Linear(byte v)
    {
        double x = v / 255.0;
        return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
    }

    private static byte Byte(double x)
    {
        x = Math.Clamp(x, 0, 1);
        return (byte)Math.Round(255 * (x <= 0.0031308 ? 12.92 * x : 1.055 * Math.Pow(x, 1 / 2.4) - 0.055));
    }

    /// <summary>The contrast ratio of the accessibility guidelines (WCAG), 1 to 21.</summary>
    public static double Contrast(Color a, Color b)
    {
        static double Light(Color c) => 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
        double x = Light(a), y = Light(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    /// <summary>Moves a colour's lightness, as little as possible, until it can be read on every one of the others.</summary>
    public static Color Readable(Color color, double ratio, bool lighter, params Color[] on)
    {
        var (l, c, h) = From(color);
        for (int i = 0; i < 100 && on.Any(o => Contrast(color, o) < ratio); i++)
        {
            l = Math.Clamp(l + (lighter ? 0.01 : -0.01), 0, 1);
            color = To(l, c, h);
        }
        return color;
    }

    public static bool TryParse(string? text, out Color color)
    {
        color = default;
        text = text?.Trim().TrimStart('#') ?? "";
        if (text.Length != 6 || !uint.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out uint rgb)) return false;
        color = Color.FromUInt32(0xFF000000 | rgb);
        return true;
    }

    public static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
}
