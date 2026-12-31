using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;

namespace PhoneDots;

/// <summary>
/// Draws one of the icons in the colour of the text around it. All are from one set (Lucide, ISC licence) on the same
/// 24-unit grid, and the line stays equally thick at every size, so they always look related.
/// </summary>
public sealed class Icon : Control
{
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextElement.ForegroundProperty.AddOwner<Icon>();
    public static readonly StyledProperty<double> LineProperty = AvaloniaProperty.Register<Icon, double>(nameof(Line), 1.8);

    private Geometry _shape;

    static Icon() => AffectsRender<Icon>(ForegroundProperty, LineProperty);

    public Icon(Geometry shape, double size)
    {
        _shape = shape;
        Width = Height = size;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        IsHitTestVisible = false;
        this.Use(LineProperty, "IconLine");
    }

    public double Line { get => GetValue(LineProperty); set => SetValue(LineProperty, value); }

    public Geometry Shape
    {
        get => _shape;
        set
        {
            if (_shape == value) return;
            _shape = value;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context) => Draw(context, _shape, GetValue(ForegroundProperty), Line, new Rect(Bounds.Size));

    public static void Draw(DrawingContext context, Geometry shape, IBrush? colour, double line, Rect place)
    {
        double scale = place.Width / 24;
        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(place.X, place.Y)))
            context.DrawGeometry(null, new Pen(colour, line / scale, null, PenLineCap.Round, PenLineJoin.Round), shape);
    }
}

/// <summary>Generated from the SVG files of lucide-static 1.96.0.</summary>
public static class Icons
{
    public static readonly Geometry Mic = Geometry.Parse("M12 19v3 M19 10v2a7 7 0 0 1-14 0v-2 M12 2h0a3 3 0 0 1 3 3v7a3 3 0 0 1 -3 3h-0a3 3 0 0 1 -3 -3v-7a3 3 0 0 1 3 -3z");
    public static readonly Geometry MicOff = Geometry.Parse("M12 19v3 M15 9.34V5a3 3 0 0 0-5.68-1.33 M16.95 16.95A7 7 0 0 1 5 12v-2 M18.89 13.23A7 7 0 0 0 19 12v-2 M2 2l20 20 M9 9v3a3 3 0 0 0 5.12 2.12");
    public static readonly Geometry Speaker = Geometry.Parse("M11 4.702a.705.705 0 0 0-1.203-.498L6.413 7.587A1.4 1.4 0 0 1 5.416 8H3a1 1 0 0 0-1 1v6a1 1 0 0 0 1 1h2.416a1.4 1.4 0 0 1 .997.413l3.383 3.384A.705.705 0 0 0 11 19.298z M16 9a5 5 0 0 1 0 6 M19.364 18.364a9 9 0 0 0 0-12.728");
    public static readonly Geometry SpeakerOff = Geometry.Parse("M11 4.702a.7.7 0 0 0-1.203-.498L6.413 7.587A1.4 1.4 0 0 1 5.416 8H3a1 1 0 0 0-1 1v6a1 1 0 0 0 1 1h2.416a1.4 1.4 0 0 1 .997.413l3.383 3.384A.7.7 0 0 0 11 19.298z M16.5 14.5l5-5 M16.5 9.5l5 5");
    public static readonly Geometry Call = Geometry.Parse("M13.832 16.568a1 1 0 0 0 1.213-.303l.355-.465A2 2 0 0 1 17 15h3a2 2 0 0 1 2 2v3a2 2 0 0 1-2 2A18 18 0 0 1 2 4a2 2 0 0 1 2-2h3a2 2 0 0 1 2 2v3a2 2 0 0 1-.8 1.6l-.468.351a1 1 0 0 0-.292 1.233 14 14 0 0 0 6.392 6.384z");
    public static readonly Geometry Power = Geometry.Parse("M12 2v10 M18.4 6.6a9 9 0 1 1-12.77.04");
    public static readonly Geometry Unplug = Geometry.Parse("M19 5l3-3 M2 22l3-3 M6.3 20.3a2.4 2.4 0 0 0 3.4 0L12 18l-6-6-2.3 2.3a2.4 2.4 0 0 0 0 3.4Z M7.5 13.5 10 11 M10.5 16.5 13 14 M12 6l6 6 2.3-2.3a2.4 2.4 0 0 0 0-3.4l-2.6-2.6a2.4 2.4 0 0 0-3.4 0Z");
    public static readonly Geometry Listen = Geometry.Parse("M3 14h3a2 2 0 0 1 2 2v3a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-7a9 9 0 0 1 18 0v7a2 2 0 0 1-2 2h-1a2 2 0 0 1-2-2v-3a2 2 0 0 1 2-2h3");
    public static readonly Geometry Voice = Geometry.Parse("M2 10v3 M6 6v11 M10 3v18 M14 8v7 M18 5v13 M22 10v3");
    public static readonly Geometry Sound = Geometry.Parse("M21 16V3a1 1 0 0 0-1.28-.96l-10 2.917a1 1 0 0 0-.72.96V19 M15 16a3 3 0 1 0 6 0a3 3 0 1 0 -6 0z M3 19a3 3 0 1 0 6 0a3 3 0 1 0 -6 0z");
    public static readonly Geometry Settings = Geometry.Parse("M14 17H5 M19 7h-9 M14 17a3 3 0 1 0 6 0a3 3 0 1 0 -6 0z M4 7a3 3 0 1 0 6 0a3 3 0 1 0 -6 0z");
    public static readonly Geometry Look = Geometry.Parse("M12 22a1 1 0 0 1 0-20 10 9 0 0 1 10 9 5 5 0 0 1-5 5h-2.25a1.75 1.75 0 0 0-1.4 2.8l.3.4a1.75 1.75 0 0 1-1.4 2.8z M13 6.5a0.5 0.5 0 1 0 1 0a0.5 0.5 0 1 0 -1 0z M17 10.5a0.5 0.5 0 1 0 1 0a0.5 0.5 0 1 0 -1 0z M6 12.5a0.5 0.5 0 1 0 1 0a0.5 0.5 0 1 0 -1 0z M8 7.5a0.5 0.5 0 1 0 1 0a0.5 0.5 0 1 0 -1 0z");
    public static readonly Geometry Smaller = Geometry.Parse("M14 10l7-7 M20 10h-6V4 M3 21l7-7 M4 14h6v6");
    public static readonly Geometry Larger = Geometry.Parse("M15 3h6v6 M21 3l-7 7 M3 21l7-7 M9 21H3v-6");
    public static readonly Geometry Minimise = Geometry.Parse("M5 12h14");
    public static readonly Geometry Close = Geometry.Parse("M18 6 6 18 M6 6l12 12");
    public static readonly Geometry Back = Geometry.Parse("M15 18l-6-6 6-6");
    public static readonly Geometry Down = Geometry.Parse("M6 9l6 6 6-6");
    public static readonly Geometry Plus = Geometry.Parse("M5 12h14 M12 5v14");
    public static readonly Geometry Forget = Geometry.Parse("M10 11v6 M14 11v6 M19 6v14a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V6 M3 6h18 M8 6V4a2 2 0 0 1 2-2h4a2 2 0 0 1 2 2v2");
    public static readonly Geometry Search = Geometry.Parse("M21 12a9 9 0 1 1-9-9c2.52 0 4.93 1 6.74 2.74L21 8 M21 3v5h-5");
    public static readonly Geometry Test = Geometry.Parse("M10.268 21a2 2 0 0 0 3.464 0 M3.262 15.326A1 1 0 0 0 4 17h16a1 1 0 0 0 .74-1.673C19.41 13.956 18 12.499 18 8A6 6 0 0 0 6 8c0 4.499-1.411 5.956-2.738 7.326");
    public static readonly Geometry Copy = Geometry.Parse("M10 8h10a2 2 0 0 1 2 2v10a2 2 0 0 1 -2 2h-10a2 2 0 0 1 -2 -2v-10a2 2 0 0 1 2 -2z M4 16c-1.1 0-2-.9-2-2V4c0-1.1.9-2 2-2h10c1.1 0 2 .9 2 2");
    public static readonly Geometry Paste = Geometry.Parse("M12 14h8 M16 4h2a2 2 0 0 1 2 2v2.37 M17 17l3-3-3-3 M8 4H6a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2v-.37 M9 2h6a1 1 0 0 1 1 1v2a1 1 0 0 1 -1 1h-6a1 1 0 0 1 -1 -1v-2a1 1 0 0 1 1 -1z");
    public static readonly Geometry Reset = Geometry.Parse("M9 14 4 9l5-5 M4 9h10.5a5.5 5.5 0 0 1 5.5 5.5 5.5 5.5 0 0 1-5.5 5.5H11");
}
