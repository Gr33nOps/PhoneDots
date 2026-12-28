using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace PhoneDots;

/// <summary>Everything about the looks. It sits beside the app, so the app itself is the preview.</summary>
public sealed class LookPage : TilePage
{
    private readonly Engine _engine;
    private readonly Action<string, bool> _say;
    private readonly WrapPanel _swatches = new() { ItemSpacing = 8, LineSpacing = 8 };
    private string _swatchesOf = "?";

    public override string Title => "Look";

    public LookPage(Engine engine, Action<string, bool> say)
    {
        (_engine, _say) = (engine, say);
        Look Now() => Skin.Look;
        Grid Pick<T>(string id, string name, (T, string)[] options, Func<Look, T> get, Func<T, Look> set, string? tip = null) => Choice(id, name, options, () => get(Now()), v => Use(set(v)), tip);
        Grid Slide(string id, string name, int from, int to, Func<Look, int> get, Func<int, Look> set, string unit = "%") => Amount(id, name, from, to, () => get(Now()), v => Use(set(v)), v => v + unit);
        Grid On(string id, string name, Func<Look, bool> get, Func<bool, Look> set) => Switch(id, name, () => get(Now()), v => Use(set(v)));
        void When(Control row, Func<Look, bool> shown) => OnRefresh(() => row.IsVisible = shown(Now()));

        var presets = new Grid { ColumnDefinitions = new("*,*,*"), RowDefinitions = new("Auto,Auto"), ColumnSpacing = 8, RowSpacing = 12 };
        for (int i = 0; i < Look.Presets.Length; i++)
        {
            var preset = new PresetButton(Look.Presets[i].Name, Look.Presets[i].Look, () => Use(Now().With(Look.Presets[i % Look.Presets.Length].Look)));
            var look = Look.Presets[i].Look;
            preset.Chosen = () => Use(Now().With(look));
            OnRefresh(() => preset.IsCurrent = Now() == Now().With(look));
            Grid.SetColumn(preset, i % 3);
            Grid.SetRow(preset, i / 3);
            presets.Children.Add(preset);
        }

        var hue = new Slider { Maximum = 360, SmallChange = 1, LargeChange = 15, Classes = { "hue" }, Margin = new Thickness(0, 6), Background = Rainbow() }.Named("LookHue", "Hue");
        bool reading = false;
        hue.ValueChanged += (_, e) =>
        {
            if (reading) return;
            Oklab.TryParse(Now().Own, out var old);
            var (l, c, _) = Oklab.From(old);
            Use(Now() with { Source = LookSource.Own, Own = Oklab.Hex(Oklab.To(Math.Clamp(l, 0.55, 0.8), Math.Max(c, 0.1), e.NewValue)) });
        };
        var hex = new TextBox { Width = 150, Height = 34, MaxLength = 7 }.Named("LookHex", "Colour code");
        hex.TextChanged += (_, _) =>
        {
            if (reading || !Oklab.TryParse(hex.Text ?? "", out var typed)) return;
            string own = Oklab.Hex(typed);
            if (own != Now().Own) Use(Now() with { Source = LookSource.Own, Own = own });
        };
        OnRefresh(() =>
        {
            reading = true;
            Oklab.TryParse(Now().Own, out var own);
            var (_, c, h) = Oklab.From(own);
            if (!IsDragging(hue) && c > 0.004) hue.Value = (h % 360 + 360) % 360;
            if (!hex.IsFocused) hex.Text = Now().Own;
            reading = false;
            ShowSwatches();
        });
        var code = Row("Colour code", hex);
        When(hue, l => l.Source == LookSource.Own);
        When(code, l => l.Source == LookSource.Own);

        var picture = Ui.TextButton("LookPicture", "Choose", () => _ = ChoosePictureAsync());
        picture.Width = 150;
        picture.Height = 34;
        var pictureRow = Row("Picture", picture);
        When(pictureRow, l => l.Back == LookBack.Picture);
        var blur = Slide("LookBlur", "Blur", 0, 100, l => l.Blur, v => Now() with { Blur = v });
        When(blur, l => l.Back is LookBack.Wallpaper or LookBack.Picture);

        var copying = new Grid
        {
            ColumnDefinitions = new("*,*"), ColumnSpacing = 8, Margin = new Thickness(0, 20, 0, 8),
            Children = { Ui.TextButton("LookCopy", "Copy", () => _ = CopyAsync(), Icons.Copy).Tip("Copy this look to share it"), Ui.TextButton("LookPaste", "Paste", () => _ = PasteAsync(), Icons.Paste).Tip("Use a copied look") }
        };
        foreach (var button in copying.Children) button.HorizontalAlignment = HorizontalAlignment.Stretch;
        Grid.SetColumn(copying.Children[1], 1);
        var reset = Ui.TextButton("LookReset", "Reset look", () => Use(new Look()), Icons.Reset);
        reset.HorizontalAlignment = HorizontalAlignment.Stretch;

        var rows = new StackPanel();
        rows.Children.AddRange(new Control[]
        {
            presets,
            Heading("Colour"),
            Pick("LookMode", "Mode", new[] { (LookMode.Auto, "Like the PC"), (LookMode.Dark, "Dark"), (LookMode.Black, "Black"), (LookMode.Light, "Light") }, l => l.Mode, v => Now() with { Mode = v }),
            Pick("LookSource", "Colour from", new[] { (LookSource.PC, "PC accent"), (LookSource.Wallpaper, "Wallpaper"), (LookSource.Own, "My own") }, l => l.Source, v => Now() with { Source = v }),
            _swatches, hue, code,
            Slide("LookTint", "Tint", 0, 100, l => l.Tint, v => Now() with { Tint = v }),
            Heading("Background"),
            Pick("LookBack", "Fill", new[] { (LookBack.Solid, "Plain"), (LookBack.Shade, "Shaded"), (LookBack.Wallpaper, "Wallpaper"), (LookBack.Picture, "Picture") }, l => l.Back, v => Now() with { Back = v }),
            pictureRow, blur,
            Slide("LookClear", "See-through", 0, 40, l => l.Clear, v => Now() with { Clear = v }),
            Heading("Shape"),
            Slide("LookCorners", "Corners", 0, 36, l => l.Corners, v => Now() with { Corners = v }, ""),
            Pick("LookButtons", "Buttons", new[] { (LookButtons.Circle, "Round"), (LookButtons.Soft, "Soft"), (LookButtons.Square, "Square"), (LookButtons.Bare, "Icons only") }, l => l.Buttons, v => Now() with { Buttons = v }),
            Pick("LookLines", "Icon lines", new[] { (LookLines.Thin, "Thin"), (LookLines.Regular, "Regular"), (LookLines.Bold, "Bold") }, l => l.Lines, v => Now() with { Lines = v }),
            On("LookOutline", "Outline", l => l.Outline, v => Now() with { Outline = v }),
            On("LookShadow", "Shadow", l => l.Shadow, v => Now() with { Shadow = v }),
            Heading("Meter"),
            Pick("LookMeter", "Style", new[] { (LookMeter.Grille, "Dots"), (LookMeter.Ring, "Ring"), (LookMeter.Wave, "Wave"), (LookMeter.Bars, "Bars") }, l => l.Meter, v => Now() with { Meter = v }),
            Slide("LookMeterSize", "Size", 60, 120, l => l.MeterSize, v => Now() with { MeterSize = v }),
            Heading("Layout"),
            Pick("LookView", "Show", new[] { (LookView.One, "One side"), (LookView.Both, "Both sides") }, l => l.View, v => Now() with { View = v }),
            Pick("LookAlign", "Align", new[] { (LookAlign.Left, "Left"), (LookAlign.Center, "Centre"), (LookAlign.Right, "Right") }, l => l.Align, v => Now() with { Align = v }),
            Pick("LookControls", "Top buttons", new[] { (LookAlign.Right, "Right"), (LookAlign.Left, "Left") }, l => l.Controls, v => Now() with { Controls = v }),
            On("LookNames", "Button names", l => l.Names, v => Now() with { Names = v }),
            Pick("LookSpacing", "Spacing", new[] { (LookSpacing.Compact, "Compact"), (LookSpacing.Normal, "Normal"), (LookSpacing.Roomy, "Roomy") }, l => l.Spacing, v => Now() with { Spacing = v }),
            Pick("LookSize", "Window size", new[] { (80, "80%"), (90, "90%"), (100, "100%"), (110, "110%"), (125, "125%"), (150, "150%") }, l => l.Size, v => Now() with { Size = v }),
            Heading("Text and motion"),
            Choice("LookFont", "Font", Fonts(), () => Now().Font, v => Use(Now() with { Font = v })),
            Slide("LookText", "Text size", 90, 120, l => l.Text, v => Now() with { Text = v }),
            Pick("LookMotion", "Motion", new[] { (LookMotion.Full, "Full"), (LookMotion.Calm, "Calm"), (LookMotion.Off, "Off") }, l => l.Motion, v => Now() with { Motion = v }),
            copying, reset
        });
        Content = Scrolling(rows);
    }

    private void Use(Look look)
    {
        look = look.Checked();
        if (look == Skin.Look) return;
        _engine.Settings.Look = look;
        _engine.SaveSoon();
        Skin.Apply(look);
    }

    private static (string, string)[] Fonts() => new[] { ("", "Figtree") }
        .Concat(FontManager.Current.SystemFonts.Select(f => f.Name).Where(n => n.Length > 0 && !n.StartsWith('.')).Distinct().Order().Select(n => (n, n))).ToArray();

    private static LinearGradientBrush Rainbow()
    {
        var brush = new LinearGradientBrush { StartPoint = RelativePoint.TopLeft, EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative) };
        for (int h = 0; h <= 360; h += 30) brush.GradientStops.Add(new GradientStop(Oklab.To(0.72, 0.12, h), h / 360.0));
        return brush;
    }

    /// <summary>The wallpaper's colours, to pick from.</summary>
    private void ShowSwatches()
    {
        var look = Skin.Look;
        var colours = look.Source == LookSource.PC ? Array.Empty<Color>() : Skin.Palette;
        _swatches.IsVisible = colours.Count > 0;
        string now = string.Join(",", colours.Select(Oklab.Hex)) + look.Source + (look.Source == LookSource.Own ? look.Own : "");
        if (now == _swatchesOf) return;
        _swatchesOf = now;
        _swatches.Children.Clear();
        _swatches.Margin = new Thickness(0, 4, 0, 8);
        for (int i = 0; i < colours.Count; i++)
        {
            string own = Oklab.Hex(colours[i]);
            bool chosen = look.Source == LookSource.Wallpaper ? i == 0 : look.Own == own;
            var button = new Button { Theme = Ui.ThemeOf("PlainButton"), Width = 34, Height = 34, Background = new SolidColorBrush(colours[i]) }
                .Use(TemplatedControl.CornerRadiusProperty, "CornerSmall").Named($"Swatch{i}", $"Wallpaper colour {i + 1}");
            if (chosen) button.Content = new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), Background = Oklab.From(colours[i]).L > 0.6 ? Brushes.Black : Brushes.White };
            button.Click += (_, _) => Use(Skin.Look with { Source = LookSource.Own, Own = own });
            _swatches.Children.Add(button);
        }
    }

    private async Task ChoosePictureAsync()
    {
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Choose a picture", FileTypeFilter = new[] { FilePickerFileTypes.ImageAll } });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) Use(Skin.Look with { Back = LookBack.Picture, Picture = path });
    }

    private async Task CopyAsync()
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(Skin.Look.ToText());
        _say("Look copied", false);
    }

    private async Task PasteAsync()
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        if (Look.FromText(await clipboard.TryGetTextAsync()) is { } look) Use(look with { Picture = Skin.Look.Picture });
        else _say("There is no copied look", true);
    }
}

/// <summary>A small drawing of the app in a preset's own colours and corners.</summary>
public sealed class PresetButton : UserControl
{
    private readonly Look _look;
    private readonly Button _button;
    private readonly Border _frame;
    private readonly Sketch _sketch;
    public Action Chosen { get; set; }

    public PresetButton(string name, Look look, Action chosen)
    {
        (_look, Chosen) = (look, chosen);
        _sketch = new Sketch(look) { Height = 56 };
        _frame = new Border { Child = _sketch, Padding = new Thickness(3), BorderThickness = new Thickness(2) }.Use(Border.CornerRadiusProperty, "Corner");
        _button = new Button { Theme = Ui.ThemeOf("PlainButton"), Content = _frame, HorizontalContentAlignment = HorizontalAlignment.Stretch }.Named("Preset" + name.Replace(" ", ""), name);
        _button.Click += (_, _) => Chosen();
        var label = Ui.Label(name, "TextSmall", "Text");
        label.HorizontalAlignment = HorizontalAlignment.Center;
        Content = new StackPanel { Spacing = 2, Children = { _button, label } };
    }

    public bool IsCurrent
    {
        set
        {
            if (value) _frame.Use(Border.BorderBrushProperty, "Accent");
            else _frame.BorderBrush = Brushes.Transparent;
            _sketch.Refresh();
        }
    }

    private sealed class Sketch(Look look) : Control
    {
        private Dictionary<string, Color> _colours = Skin.Colours(look, out _);

        public void Refresh()
        {
            _colours = Skin.Colours(look, out _);
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            var colours = _colours;
            IBrush Brush(string key) => new SolidColorBrush(colours[key]);
            double corner = Math.Min(look.Corners * 0.4, 12);
            var area = new RoundedRect(new Rect(Bounds.Size).Deflate(0.5), corner);
            context.DrawRectangle(Brush(look.Back == LookBack.Wallpaper ? "Raised" : "Bottom"), new Pen(Brush("Line")), area);
            double middle = Bounds.Width / 2, y = Bounds.Height * 0.4;
            for (int i = -2; i <= 2; i++) context.DrawEllipse(Brush(i == 0 ? "Accent" : "Dim"), null, new Point(middle + i * 9, y), i == 0 ? 4 : 2, i == 0 ? 4 : 2);
            var button = new Rect(middle - 13, Bounds.Height - 18, 26, 10);
            context.DrawRectangle(Brush("Accent"), null, new RoundedRect(button, look.Buttons switch { LookButtons.Square => 2, LookButtons.Soft => 4, _ => 5 }));
        }
    }
}
