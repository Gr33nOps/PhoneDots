using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhoneDots;

public enum LookMode { Auto, Dark, Light, Black }
public enum LookSource { PC, Wallpaper, Own }
public enum LookBack { Solid, Shade, Wallpaper, Picture }
public enum LookButtons { Circle, Soft, Square, Bare }
public enum LookLines { Thin, Regular, Bold }
public enum LookMeter { Grille, Ring, Wave, Bars }
public enum LookView { One, Both }
public enum LookAlign { Left, Center, Right }
public enum LookSpacing { Compact, Normal, Roomy }
public enum LookMotion { Full, Calm, Off }

/// <summary>Everything about how the app looks. Theme turns it into colours and sizes.</summary>
public sealed record Look
{
    public LookMode Mode { get; init; }
    public LookSource Source { get; init; }
    public string Own { get; init; } = "#8EA6BA";
    public int Tint { get; init; } = 50; // how much of the colour the background takes on, 0 to 100
    public LookBack Back { get; init; } = LookBack.Shade;
    public string Picture { get; init; } = "";
    public int Blur { get; init; } = 60;
    public int Clear { get; init; } // how much of the desktop shows through, in percent
    public int Corners { get; init; } = 24;
    public LookButtons Buttons { get; init; }
    public LookLines Lines { get; init; } = LookLines.Regular;
    public bool Outline { get; init; } = true;
    public bool Shadow { get; init; }
    public LookMeter Meter { get; init; }
    public int MeterSize { get; init; } = 100;
    public LookView View { get; init; }
    public LookAlign Align { get; init; } = LookAlign.Center;
    public LookAlign Controls { get; init; } = LookAlign.Right; // where the window's own buttons are
    public bool Names { get; init; } = true;
    public LookSpacing Spacing { get; init; } = LookSpacing.Normal;
    public int Size { get; init; } = 100;
    public int Text { get; init; } = 100;
    public string Font { get; init; } = "";
    public LookMotion Motion { get; init; }

    /// <summary>Starting points. Size, text and layout are personal, so a preset leaves them alone.</summary>
    public static readonly (string Name, Look Look)[] Presets =
    {
        ("My PC", new Look()),
        ("Wallpaper", new Look { Source = LookSource.Wallpaper, Back = LookBack.Wallpaper, Meter = LookMeter.Ring, Tint = 60 }),
        ("Night", new Look { Mode = LookMode.Black, Source = LookSource.Own, Own = "#E8E8E8", Tint = 0, Back = LookBack.Solid, Corners = 14, Buttons = LookButtons.Soft, Meter = LookMeter.Bars }),
        ("Paper", new Look { Mode = LookMode.Light, Source = LookSource.Own, Own = "#2F4B8F", Tint = 20, Back = LookBack.Solid, Corners = 8, Buttons = LookButtons.Square, Meter = LookMeter.Wave }),
        ("Moss", new Look { Mode = LookMode.Dark, Source = LookSource.Own, Own = "#8DBB7A", Tint = 85, Corners = 30, Meter = LookMeter.Grille }),
        ("Coral", new Look { Mode = LookMode.Light, Source = LookSource.Own, Own = "#D9482B", Tint = 60, Corners = 28, Buttons = LookButtons.Soft, Meter = LookMeter.Bars }),
    };

    public Look With(Look preset) => preset with
    {
        Picture = Picture, View = View, Align = Align, Controls = Controls, Names = Names, Spacing = Spacing,
        Size = Size, Text = Text, Font = Font, Motion = Motion, MeterSize = MeterSize
    };

    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    public string ToText() => JsonSerializer.Serialize(this with { Picture = "" }, Json);

    /// <summary>Reads a copied look. Null if the text isn't one.</summary>
    public static Look? FromText(string? text)
    {
        if (text == null || !text.Contains("\"Corners\"")) return null;
        try { return JsonSerializer.Deserialize<Look>(text, Json)?.Checked(); }
        catch (JsonException) { return null; }
    }

    /// <summary>The same look with every number inside its range, for files edited by hand and looks from others.</summary>
    public Look Checked() => this with
    {
        Mode = Known(Mode), Source = Known(Source), Back = Known(Back), Buttons = Known(Buttons), Lines = Known(Lines),
        Meter = Known(Meter), View = Known(View), Align = Known(Align), Spacing = Known(Spacing), Motion = Known(Motion),
        Controls = Controls == LookAlign.Left ? LookAlign.Left : LookAlign.Right,
        Own = Oklab.TryParse(Own, out _) ? Own : "#8EA6BA",
        Tint = Math.Clamp(Tint, 0, 100), Blur = Math.Clamp(Blur, 0, 100), Clear = Math.Clamp(Clear, 0, 40),
        Corners = Math.Clamp(Corners, 0, 36), MeterSize = Math.Clamp(MeterSize, 60, 120),
        Size = Math.Clamp(Size, 80, 150), Text = Math.Clamp(Text, 90, 120), Font = Font ?? "", Picture = Picture ?? ""
    };

    private static T Known<T>(T value) where T : struct, Enum => Enum.IsDefined(value) ? value : default;
}
