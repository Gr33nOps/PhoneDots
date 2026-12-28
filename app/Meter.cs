using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace PhoneDots;

/// <summary>
/// Shows one side's state and sound. The usual form is the pattern of holes in front of a telephone's earpiece:
/// sound opens the holes from the middle outwards. In small windows it is a disc with the side's icon.
/// It draws only while something moves and the window can be seen.
/// </summary>
public sealed class Meter : Control
{
    private const int Rings = 5, Kept = 16, Reach = 7; // the sound needs this many steps from the middle to the edge
    private readonly bool _small;
    private readonly Geometry _glyph, _mutedGlyph;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Render);
    private readonly float[] _past = new float[Kept]; // the level at each step, newest at _now
    private const float Fine = 40; // smaller changes of the level can't be seen
    private int _now;
    private float _level;
    private double _phase;
    private MarkState _state;

    public Meter(bool speaker, bool small, double size)
    {
        _small = small;
        (_glyph, _mutedGlyph) = speaker ? (Icons.Speaker, Icons.SpeakerOff) : (Icons.Mic, Icons.MicOff);
        Width = Height = size;
        IsHitTestVisible = false;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        _timer.Tick += (_, _) => Step();
    }

    /// <summary>Asked for the sound's peak, 0 to 1, at every step.</summary>
    public Func<float> Level { get; set; } = () => 0;

    public MarkState State
    {
        get => _state;
        set
        {
            if (_state == value) return;
            _state = value;
            Wake();
        }
    }

    private bool _running;

    /// <summary>False while nobody can see it.</summary>
    public bool Running
    {
        get => _running;
        set
        {
            _running = value;
            Wake();
        }
    }

    private bool Moves => _running && Skin.Look.Motion != LookMotion.Off && _state is not (MarkState.Off or MarkState.Muted);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Skin.Changed += Wake;
        Wake();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Skin.Changed -= Wake;
        _timer.Stop();
    }

    private void Wake()
    {
        if (!Moves)
        {
            _timer.Stop();
            Array.Clear(_past);
            _level = 0;
        }
        else
        {
            _timer.Interval = TimeSpan.FromMilliseconds(Skin.Look.Motion == LookMotion.Calm ? 80 : 40);
            _timer.Start();
        }
        InvalidateVisual();
    }

    private void Step()
    {
        float wanted = 0;
        if (_state is MarkState.Live)
        {
            float peak = Level();
            wanted = peak < 0.0016f ? 0 : Math.Clamp((20 * MathF.Log10(peak) + 52) / 46, 0, 1); // from -52 to -6 dB
        }
        _level += (wanted - _level) * (wanted > _level ? 0.65f : 0.24f);
        if (_level < 0.01f) _level = 0;
        _now = (_now + 1) % Kept;
        _past[_now] = MathF.Round(_level * Fine) / Fine;
        _phase += _timer.Interval.TotalSeconds;
        // Drawing costs far more than looking, so it is only done when the picture changes
        bool changed = _state == MarkState.Connecting;
        for (int i = 0; i <= Reach && !changed; i++) changed = Past(i) != Past(i + 1);
        if (changed) InvalidateVisual();
    }

    private float Past(double steps) => _past[((_now - (int)steps) % Kept + Kept) % Kept];

    private static IBrush Brush(string key) => (IBrush)Application.Current!.Resources[key]!;

    public override void Render(DrawingContext context)
    {
        var middle = new Point(Bounds.Width / 2, Bounds.Height / 2);
        double radius = Math.Min(Bounds.Width, Bounds.Height) / 2;
        var colour = Brush(_state switch { MarkState.Muted => "Alert", MarkState.Off => "Line", MarkState.Waiting => "Dim", _ => "Accent" });
        if (_small)
        {
            Disc(context, middle, radius, colour);
            return;
        }
        switch (Skin.Look.Meter)
        {
            case LookMeter.Ring: Ring(context, middle, radius, colour); break;
            case LookMeter.Wave: Wave(context, middle, radius, colour); break;
            case LookMeter.Bars: Bars(context, middle, radius, colour); break;
            default: Grille(context, middle, radius, colour); break;
        }
    }

    /// <summary>How far a place, 0 in the middle and 1 at the edge, is opened by the sound or by the search for the phone.</summary>
    private double Open(double place)
    {
        if (_state != MarkState.Connecting) return Past(place * Reach);
        double wave = (_phase * 0.9 - place * 0.75) % 1;
        if (wave < 0) wave += 1;
        return wave < 0.35 ? Math.Sin(wave / 0.35 * Math.PI) * 0.6 : 0;
    }

    private void Grille(DrawingContext context, Point middle, double radius, IBrush colour)
    {
        double step = radius / (Rings + 0.5), smallest = step * (_state == MarkState.Off ? 0.13 : 0.17), most = step * 0.29;
        var holes = new StreamGeometry(); // one shape for all of them: far cheaper than 91 drawings
        using (var pen = holes.Open())
        {
            pen.SetFillRule(FillRule.NonZero);
            for (int ring = 0; ring <= Rings; ring++)
            {
                int count = ring == 0 ? 1 : ring * 6;
                double size = smallest + most * Open((double)ring / Rings) * (1 - 0.35 * ring / Rings);
                var half = new Size(size, size);
                for (int i = 0; i < count; i++)
                {
                    var (sin, cos) = Math.SinCos(2 * Math.PI * i / count - Math.PI / 2);
                    double x = middle.X + cos * ring * step, y = middle.Y + sin * ring * step;
                    pen.BeginFigure(new Point(x - size, y), true);
                    pen.ArcTo(new Point(x + size, y), half, 0, false, SweepDirection.Clockwise);
                    pen.ArcTo(new Point(x - size, y), half, 0, false, SweepDirection.Clockwise);
                    pen.EndFigure(true);
                }
            }
        }
        context.DrawGeometry(colour, null, holes);
    }

    private void Ring(DrawingContext context, Point middle, double radius, IBrush colour)
    {
        double loud = _state == MarkState.Connecting ? 0.25 + 0.2 * Math.Sin(_phase * 4) : Past(0);
        double thick = radius * (0.035 + 0.13 * loud), r = radius * 0.8;
        context.DrawEllipse(null, new Pen(Brush("Line"), radius * 0.02), middle, r, r);
        if (_state != MarkState.Off) context.DrawEllipse(null, new Pen(colour, thick), middle, r, r);
        double icon = radius * 0.5;
        Icon.Draw(context, _state == MarkState.Muted ? _mutedGlyph : _glyph, _state == MarkState.Off ? Brush("Dim") : colour,
            Math.Max(2, radius * 0.03), new Rect(middle.X - icon / 2, middle.Y - icon / 2, icon, icon));
    }

    private void Wave(DrawingContext context, Point middle, double radius, IBrush colour)
    {
        const int lines = 27;
        double step = 2 * radius / lines, wide = step * 0.42;
        for (int i = 0; i < lines; i++)
        {
            double place = Math.Abs(i - lines / 2) / (lines / 2.0), tall = wide / 2 + radius * 0.75 * Open(place) * (1 - place * place * 0.8);
            double x = middle.X + (i - lines / 2) * step;
            context.DrawRectangle(colour, null, new RoundedRect(new Rect(x - wide / 2, middle.Y - tall, wide, 2 * tall), wide / 2));
        }
    }

    private void Bars(DrawingContext context, Point middle, double radius, IBrush colour)
    {
        const int bars = 5;
        double step = radius * 0.36, wide = radius * 0.2;
        for (int i = 0; i < bars; i++)
        {
            double place = Math.Abs(i - bars / 2) / (bars / 2.0), tall = wide / 2 + radius * 0.7 * Open(place) * (1 - place * 0.45);
            double x = middle.X + (i - bars / 2) * step;
            context.DrawRectangle(colour, null, new RoundedRect(new Rect(x - wide / 2, middle.Y - tall, wide, 2 * tall), Math.Min(wide / 2, Skin.Look.Corners * 0.4)));
        }
    }

    private void Disc(DrawingContext context, Point middle, double radius, IBrush colour)
    {
        double inner = radius * 0.8, loud = _state == MarkState.Connecting ? 0.5 + 0.5 * Math.Sin(_phase * 4) : Past(0);
        if (loud > 0) context.DrawEllipse(null, new Pen(colour, 2.5), middle, inner + 0.2 * radius * loud - 1.25, inner + 0.2 * radius * loud - 1.25);
        bool lit = _state is MarkState.Live or MarkState.Muted;
        context.DrawEllipse(lit ? colour : Brush("Raised"), null, middle, inner, inner);
        double icon = radius * 0.8;
        Icon.Draw(context, _state == MarkState.Muted ? _mutedGlyph : _glyph, Brush(_state switch { MarkState.Muted => "OnAlert", MarkState.Live => "OnAccent", _ => "Dim" }),
            Skin.Look.Lines switch { LookLines.Thin => 1.35, LookLines.Bold => 2.4, _ => 1.8 }, new Rect(middle.X - icon / 2, middle.Y - icon / 2, icon, icon));
    }

    /// <summary>The disc as a picture, for the tray.</summary>
    public static Avalonia.Media.Imaging.RenderTargetBitmap Picture(MarkState state, int pixels)
    {
        var picture = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(pixels, pixels));
        using var context = picture.CreateDrawingContext();
        double middle = pixels / 2.0;
        context.DrawEllipse(Brush(state switch { MarkState.Muted => "Alert", MarkState.Live => "Accent", _ => "Raised" }), null, new Point(middle, middle), middle, middle);
        double icon = pixels * 0.66;
        Icon.Draw(context, state == MarkState.Muted ? Icons.MicOff : Icons.Mic, Brush(state switch { MarkState.Muted => "OnAlert", MarkState.Live => "OnAccent", _ => "Text" }),
            pixels / 14.0, new Rect(middle - icon / 2, middle - icon / 2, icon, icon));
        return picture;
    }
}
