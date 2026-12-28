using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace PhoneDots;

/// <summary>The window in its three sizes, with the pages that replace its content and the Look panel beside it.</summary>
public sealed class MainWindow : Window
{
    private const double ShadowRoom = 18, PanelWidth = 324;

    private readonly Engine _engine;
    private readonly LayoutTransformControl _scaled = new();
    private readonly Border _shell = new();
    private readonly Backdrop _backdrop = new();
    private readonly ContentControl _front = new();
    private readonly Border _toast;
    private readonly TextBlock _toastText = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(3.4) };
    private readonly DispatcherTimer _wallpaperTimer = new() { Interval = TimeSpan.FromSeconds(60) };

    private WindowSize _size;
    private Page? _page;
    private readonly List<SideView> _sides = new();
    private readonly List<(Meter meter, Button button, TextBlock? word, bool speaker)> _discs = new();
    private Action _refresh = () => { };
    private ContentControl? _body;
    private Look _built = new();
    private bool _lookOpen;
    private LookPage? _look;
    private PhonesPage? _phones;
    private PairPage? _pair;
    private VoicePage? _voice;
    private SoundPage? _sound;
    private SettingsPage? _settings;

    /// <summary>Set once the app really ends, so closing no longer means hiding.</summary>
    public bool Quitting { get; set; }

    public MainWindow(Engine engine)
    {
        _engine = engine;
        Title = "PhoneDots";
        Icon = App.Icon;
        WindowDecorations = WindowDecorations.None;
        CanResize = false;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        Background = Brushes.Transparent;
        this.Use(FontFamilyProperty, "Font").Use(FontSizeProperty, "TextBody").Use(ForegroundProperty, "Text");

        _toastText.Use(TextBlock.FontSizeProperty, "TextBody");
        _toast = new Border { Child = _toastText, Padding = new Thickness(16, 12), Margin = new Thickness(12), VerticalAlignment = VerticalAlignment.Bottom, IsVisible = false }
            .Use(Border.CornerRadiusProperty, "Corner").Named("Toast");
        _toastTimer.Tick += (_, _) => EndMessage();
        _wallpaperTimer.Tick += (_, _) => LookAtDesktop();

        _shell.ClipToBounds = true;
        _shell.Child = new Panel { Children = { _backdrop, _front, _toast } };
        _scaled.Child = _shell;
        Content = _scaled;

        _size = engine.Settings.WindowSize;
        Build();
        Skin.Changed += LookChanged;
        engine.Changed += Refresh;
        engine.Message += Say;
        engine.PhoneNeeded += () => { SetSize(WindowSize.Full); Open(engine.Phones.Count == 0 ? Pair : Phones); };

        PointerPressed += (_, e) => { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && IsEmptySpot(e.Source)) BeginMoveDrag(e); };
        PositionChanged += (_, _) => _backdrop.Move();
        Activated += (_, _) => LookAtDesktop();
        PropertyChanged += (_, e) => { if (e.Property == WindowStateProperty || e.Property == IsVisibleProperty) WatchMeters(); };
        RestorePosition();
    }

    // ---- Look and size ----

    private void LookAtDesktop()
    {
        var middle = Position + new PixelVector((int)(Bounds.Width * RenderScaling / 2), (int)(Bounds.Height * RenderScaling / 2));
        Skin.Refresh(middle);
        _backdrop.Update(middle);
    }

    private void LookChanged()
    {
        // Colours, corners and text sizes follow by themselves. Only a different arrangement needs building again.
        static Look Arrangement(Look l) => new() { View = l.View, Align = l.Align, Controls = l.Controls, Names = l.Names, Spacing = l.Spacing, MeterSize = l.MeterSize, Buttons = l.Buttons };
        if (Arrangement(Skin.Look) != Arrangement(_built)) Build();
        else
        {
            Fit();
            foreach (var side in _sides) side.Refresh();
        }
        _look?.Refresh();
        LookAtDesktopSoon();
    }

    private void LookAtDesktopSoon() => Dispatcher.UIThread.Post(() => _backdrop.Update(Position + new PixelVector((int)(Bounds.Width * RenderScaling / 2), (int)(Bounds.Height * RenderScaling / 2))), DispatcherPriority.Background);

    /// <summary>Larger text needs a wider window, or the names no longer fit.</summary>
    private static double Room(double width) => Math.Round(width * Math.Max(1, 1 + (Skin.Look.Text - 100) / 160.0));

    private (double width, double height) Dimensions => _size switch
    {
        WindowSize.Card => (310, 92),
        WindowSize.Bar => (148, 52),
        _ => (Room(Skin.Look.View == LookView.Both ? 780 : 380) + (_lookOpen ? Room(PanelWidth) : 0), 640)
    };

    /// <summary>Gives the window the size and the frame that belong to the look.</summary>
    private void Fit()
    {
        var look = Skin.Look;
        double scale = Skin.Scale, room = look.Shadow ? ShadowRoom : 0;
        var (width, height) = Dimensions;
        _scaled.LayoutTransform = scale == 1 ? null : new ScaleTransform(scale, scale);
        _shell.Margin = new Thickness(room);
        _shell.Width = width;
        _shell.Height = height;
        // Small sizes can't have corners rounder than half their height. Without a compositor corners would be black.
        bool solid = ActualTransparencyLevel == WindowTransparencyLevel.None;
        _shell.CornerRadius = new CornerRadius(solid && IsVisible ? 0 : Math.Min(look.Corners, height / 2));
        _shell.BorderThickness = new Thickness(look.Outline ? 1 : 0);
        _shell.Use(Border.BorderBrushProperty, "Line");
        _shell.BoxShadow = look.Shadow ? new BoxShadows(new BoxShadow { Blur = 16, OffsetY = 4, Color = Color.FromArgb(120, 0, 0, 0) }) : default;
        Width = MinWidth = MaxWidth = Math.Ceiling((width + 2 * room) * scale);
        Height = MinHeight = MaxHeight = Math.Ceiling((height + 2 * room) * scale);
        Topmost = _size != WindowSize.Full && _engine.Settings.CompactOnTop;
    }

    /// <summary>
    /// Whether a press there may move the window: only on the app's own background. Dropdowns, their lists and the
    /// layer that closes a list pass a press on to the window too, and moving it then would close or empty the list.
    /// </summary>
    private bool IsEmptySpot(object? source) => source is Visual spot
        && spot.GetSelfAndVisualAncestors().TakeWhile(v => v != this).ToList() is var above
        && above.Contains(_scaled) && !above.Any(v => v is InputElement { Focusable: true });

    /// <summary>Changes the size and stays attached to the nearest corner of the screen.</summary>
    private void Resize(Action change)
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        double scaling = RenderScaling;
        PixelSize Pixels() => new((int)Math.Round(Width * scaling), (int)Math.Round(Height * scaling));
        var (old, at) = (Pixels(), Position);
        change();
        var now = Pixels();
        if (screen == null || now == old) return;
        var area = screen.WorkingArea;
        int x = at.X, y = at.Y;
        if (at.X + old.Width / 2 > area.X + area.Width / 2) x += old.Width - now.Width;
        if (at.Y + old.Height / 2 > area.Y + area.Height / 2) y += old.Height - now.Height;
        Position = new PixelPoint(Math.Clamp(x, area.X, Math.Max(area.X, area.Right - now.Width)), Math.Clamp(y, area.Y, Math.Max(area.Y, area.Bottom - now.Height)));
        SavePosition();
    }

    public void SetSize(WindowSize size)
    {
        if (size == _size) return;
        Open(null);
        Resize(() => { _size = size; _lookOpen = false; Build(); });
        _engine.Settings.WindowSize = size;
        _engine.SaveSoon();
    }

    private void ToggleLook()
    {
        Resize(() =>
        {
            _lookOpen = !_lookOpen;
            Build();
        });
    }

    private void RestorePosition()
    {
        var s = _engine.Settings;
        var (width, height) = (Width, Height);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (s.WindowX is not { } x || s.WindowY is not { } y) return;
        var middle = new PixelPoint(x + (int)width / 2, y + (int)height / 2);
        if (Screens.All.Count > 0 && !Screens.All.Any(screen => screen.Bounds.Contains(middle))) return; // that screen is gone
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = new PixelPoint(x, y);
    }

    private void SavePosition()
    {
        if (WindowState == WindowState.Minimized || !IsVisible) return;
        (_engine.Settings.WindowX, _engine.Settings.WindowY) = (Position.X, Position.Y);
        _engine.SaveSoon();
    }

    // ---- Building ----

    private void Build()
    {
        _built = Skin.Look;
        foreach (var side in _sides) side.Meter.Running = false;
        _sides.Clear();
        _discs.Clear();
        _refresh = () => { };
        if (_body != null) _body.Content = null; // pages are kept and move into the new arrangement
        _front.Content = _size switch { WindowSize.Card => Card(), WindowSize.Bar => Bar(), _ => Full() };
        Fit();
        Refresh();
    }

    private Control Full()
    {
        var look = Skin.Look;
        var phoneName = Ui.Label("", "TextTitle", "Text", FontWeight.SemiBold);
        phoneName.MaxWidth = 150;
        var phone = new Button
        {
            Theme = Ui.ThemeOf("PlainButton"), Height = 36, Padding = new Thickness(8, 0), Margin = new Thickness(-8, 0),
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { phoneName, new Icon(Icons.Down, 16) } }
        }.Named("Phones", "Phones").Tip("Phones").Use(TemplatedControl.CornerRadiusProperty, "CornerSmall");
        phone.Click += (_, _) => Open(_page == Phones ? null : Phones);

        bool left = look.Controls == LookAlign.Left;
        var buttons = new List<Button>
        {
            Ui.IconButton("Look", Icons.Look, "Look", ToggleLook),
            Ui.IconButton("Settings", Icons.Settings, "Settings", () => Open(_page == Settings ? null : Settings)),
            Ui.IconButton("Smaller", Icons.Smaller, "Smaller", () => SetSize(WindowSize.Card)),
            Ui.IconButton("Minimise", Icons.Minimise, "Minimise", () => WindowState = WindowState.Minimized),
            Ui.IconButton("Close", Icons.Close, "Close", Close)
        };
        if (left) buttons.Reverse();
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        row.Children.AddRange(buttons);
        // The icons line up with the content's edges, not the invisible squares around them
        row.Margin = new Thickness(left ? -8 : 0, 0, left ? 0 : -8, 0);
        DockPanel.SetDock(row, left ? Dock.Left : Dock.Right);
        phone.HorizontalAlignment = left ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        var title = new DockPanel { Height = 60, Margin = new Thickness(Ui.Edge, 0), Children = { row, phone } };
        DockPanel.SetDock(title, Dock.Top);

        _body = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        var app = new DockPanel { Children = { title, _body } };
        ShowBody();
        _refresh = () => phoneName.Text = _engine.PhoneLabel;
        if (!_lookOpen) return app;

        _look ??= new LookPage(_engine, Say);
        _look.Refresh();
        var panel = new Border { Width = Room(PanelWidth), BorderThickness = new Thickness(1, 0, 0, 0), Child = WithTitle(_look, ToggleLook, Icons.Close) }.Use(Border.BorderBrushProperty, "Line");
        DockPanel.SetDock(panel, Dock.Right);
        return new DockPanel { Children = { panel, app } };
    }

    /// <summary>A page under its name, with the button that leaves it.</summary>
    private static Control WithTitle(Page page, Action leave, Geometry icon)
    {
        if (page.Parent is Panel old) old.Children.Remove(page);
        bool back = icon == Icons.Back;
        var button = Ui.IconButton(back ? "Back" : "CloseLook", icon, back ? "Back" : "Close", leave);
        var name = Ui.Label(page.Title, "TextTitle", "Text", FontWeight.SemiBold);
        DockPanel.SetDock(button, back ? Dock.Left : Dock.Right);
        button.Margin = back ? new Thickness(-8, 0, 4, 0) : new Thickness(0, 0, -8, 0);
        var title = new DockPanel { Height = back ? 48 : 60, Margin = new Thickness(Ui.Edge, 0), Children = { button, name } };
        DockPanel.SetDock(title, Dock.Top);
        return new DockPanel { Children = { title, page } };
    }

    /// <summary>What is under the title: a page, or the sides.</summary>
    private void ShowBody(bool fade = false)
    {
        if (_body == null) return;
        foreach (var side in _sides) side.Meter.Running = false;
        _sides.Clear();
        if (_page != null)
        {
            _page.Refresh();
            _body.Content = WithTitle(_page, Back, Icons.Back);
        }
        else _body.Content = Sides();
        if (fade && Skin.Animate && IsVisible)
        {
            _body.Opacity = 0;
            _body.Transitions = new Transitions { new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(130) } };
            Dispatcher.UIThread.Post(() => { if (_body != null) _body.Opacity = 1; }, DispatcherPriority.Loaded);
        }
        WatchMeters();
    }

    private Control Sides()
    {
        SideView Side(bool speaker)
        {
            var side = new SideView(_engine, speaker, () => Open(speaker ? Sound : Voice));
            _sides.Add(side);
            return side;
        }
        if (Skin.Look.View == LookView.Both)
        {
            Control Named(bool speaker)
            {
                var name = Ui.Label(speaker ? "Speaker" : "Mic", "TextBody", "Dim", FontWeight.SemiBold);
                name.Margin = new Thickness(Ui.Edge, 6, Ui.Edge, 10);
                name.HorizontalAlignment = Skin.Look.Align switch { LookAlign.Left => HorizontalAlignment.Left, LookAlign.Right => HorizontalAlignment.Right, _ => HorizontalAlignment.Center };
                DockPanel.SetDock(name, Dock.Top);
                return new DockPanel { Children = { name, Side(speaker) } };
            }
            var both = new Grid { ColumnDefinitions = new("*,*"), Children = { Named(false), Named(true) } };
            Grid.SetColumn(both.Children[1], 1);
            return both;
        }
        var tabs = Page.Segments("Side", new[] { "Mic", "Speaker" }, () => _engine.Shown == PhoneDots.Sides.Speaker ? 1 : 0, i =>
        {
            _engine.Shown = i == 1 ? PhoneDots.Sides.Speaker : PhoneDots.Sides.Mic;
            Dispatcher.UIThread.Post(() => ShowBody());
        }, out _);
        tabs.Margin = new Thickness(Ui.Edge, 0, Ui.Edge, 12);
        DockPanel.SetDock(tabs, Dock.Top);
        return new DockPanel { Children = { tabs, Side(_engine.Shown == PhoneDots.Sides.Speaker) } };
    }

    /// <summary>A side as one round button: connects when off, mutes when on.</summary>
    private Button Disc(bool speaker, double size, TextBlock? word)
    {
        var meter = new Meter(speaker, true, size) { Level = speaker ? () => _engine.SpeakerPeak : () => _engine.MicPeak };
        var button = new Button { Theme = Ui.ThemeOf("PlainButton"), Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Content = meter }.Named(speaker ? "SpeakerDisc" : "MicDisc", speaker ? "Speaker" : "Mic");
        button.Click += (_, _) =>
        {
            if (speaker) { if (_engine.SpeakerOn) _engine.ToggleSpeakerMute(); else _ = _engine.ToggleSpeakerAsync(); }
            else if (_engine.MicOn) _engine.ToggleMute();
            else _ = _engine.ToggleMicAsync();
        };
        _discs.Add((meter, button, word, speaker));
        return button;
    }

    private Control Card()
    {
        Control Half(bool speaker)
        {
            var word = Ui.Label("", "TextSmall", "Dim").Named(speaker ? "SpeakerWord" : "MicWord");
            var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), Children = { Ui.Label(speaker ? "Speaker" : "Mic", "TextBody", "Text", FontWeight.SemiBold), word } };
            var disc = Disc(speaker, 52, word);
            DockPanel.SetDock(disc, Dock.Left);
            var half = new DockPanel { Children = { disc, words } };
            Grid.SetColumn(half, speaker ? 1 : 0);
            return half;
        }
        var buttons = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children =
        {
            Small(Ui.IconButton("Close", Icons.Close, "Close", Close)), Small(Ui.IconButton("Larger", Icons.Larger, "Full size", () => SetSize(WindowSize.Full))), Small(Ui.IconButton("Smaller", Icons.Smaller, "Smaller", () => SetSize(WindowSize.Bar)))
        } };
        Grid.SetColumn(buttons, 2);
        return new Grid { ColumnDefinitions = new("*,*,Auto"), Margin = new Thickness(14, 0, 8, 0), Children = { Half(false), Half(true), buttons } };
    }

    private static Button Small(Button button)
    {
        button.Width = 30;
        button.Height = 27;
        return button;
    }

    private Control Bar()
    {
        var row = new Grid { ColumnDefinitions = new("*,*,*"), Margin = new Thickness(6, 0), Children = { Disc(false, 40, null), Disc(true, 40, null), Ui.IconButton("Larger", Icons.Larger, "Full size", () => SetSize(WindowSize.Full)) } };
        for (int i = 0; i < 3; i++) { Grid.SetColumn(row.Children[i], i); row.Children[i].HorizontalAlignment = HorizontalAlignment.Center; row.Children[i].VerticalAlignment = VerticalAlignment.Center; }
        return row;
    }

    // ---- Pages ----

    private PhonesPage Phones => _phones ??= new PhonesPage(_engine, () => Open(Pair));
    private PairPage Pair => _pair ??= new PairPage(_engine, busy => Open(busy ? Phones : null));
    private VoicePage Voice => _voice ??= new VoicePage(_engine);
    private SoundPage Sound => _sound ??= new SoundPage(_engine);
    private SettingsPage Settings => _settings ??= new SettingsPage(_engine);

    private void Open(Page? page)
    {
        if (page == _page) return;
        if (_page == _pair) _pair?.Stop();
        _page = page;
        if (_size != WindowSize.Full) return;
        ShowBody(fade: true);
        if (page is PairPage pair) pair.Start();
        if (page is SoundPage sound) sound.ListPrograms();
    }

    private void Back() => Open(_page is PairPage ? Phones : null);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Escape) return;
        if (_page != null) Back();
        else if (_lookOpen) ToggleLook();
    }

    // ---- Showing what the engine does ----

    private void Refresh()
    {
        _refresh();
        foreach (var side in _sides) side.Refresh();
        _page?.Refresh();
        foreach (var (meter, button, word, speaker) in _discs)
        {
            var state = speaker ? _engine.SpeakerState : _engine.MicState;
            string text = SideView.Word(_engine, speaker), problem = speaker ? _engine.SpeakerProblem : _engine.MicProblem;
            meter.State = state;
            if (word != null)
            {
                word.Text = text;
                word.Use(TextBlock.ForegroundProperty, problem.Length > 0 ? "Alert" : "Dim");
            }
            button.Tip(problem.Length > 0 ? problem : $"{(speaker ? "Speaker" : "Mic")}: {text}");
        }
    }

    private void WatchMeters()
    {
        bool visible = IsVisible && WindowState != WindowState.Minimized;
        foreach (var side in _sides) side.Meter.Running = visible;
        foreach (var disc in _discs) disc.meter.Running = visible;
        if (_settings != null) _settings.Watching = visible && _page == _settings;
        bool watched = visible && (Skin.Look.Source == LookSource.Wallpaper || Skin.Look.Back == LookBack.Wallpaper);
        _wallpaperTimer.IsEnabled = watched;
    }

    private void Say(string message, bool problem)
    {
        if (_size == WindowSize.Bar || !IsVisible || WindowState == WindowState.Minimized)
        {
            if (problem) Desktop.Notify(message);
            return;
        }
        EndMessage();
        _toastTimer.Start();
        if (_sides.Count > 0)
        {
            _sides[0].Message = (message, problem);
            return;
        }
        _toastText.Text = message;
        _toast.VerticalAlignment = _size == WindowSize.Card ? VerticalAlignment.Stretch : VerticalAlignment.Bottom;
        _toastText.VerticalAlignment = VerticalAlignment.Center;
        _toast.Use(Border.BackgroundProperty, problem ? "Alert" : "Line");
        _toastText.Use(TextBlock.ForegroundProperty, problem ? "OnAlert" : "Text");
        _toast.IsVisible = true;
    }

    private void EndMessage()
    {
        _toastTimer.Stop();
        _toast.IsVisible = false;
        foreach (var side in _sides) side.Message = null;
    }

    // ---- Opening and closing ----

    public void ShowUp()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        WatchMeters();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Fit(); // now that it is known whether the window can be see-through
        LookAtDesktop();
        WatchMeters();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        SavePosition();
        if (!Quitting && e.CloseReason == WindowCloseReason.WindowClosing)
        {
            e.Cancel = true;
            if (_engine.Settings.MinimizeToTrayOnClose) Hide();
            else Dispatcher.UIThread.Post(App.Quit);
        }
        base.OnClosing(e);
    }
}

/// <summary>What is behind everything: a colour, a shade, or a picture softened until text is readable on it.</summary>
public sealed class Backdrop : Control
{
    private Bitmap? _picture;
    private (string, DateTime, int, bool, int) _made;
    private Wallpaper? _wallpaper;

    /// <summary>Makes the picture again if the look or the wallpaper changed.</summary>
    public void Update(PixelPoint at)
    {
        var look = Skin.Look;
        _wallpaper = look.Back switch
        {
            LookBack.Wallpaper => Desktop.WallpaperAt(at),
            LookBack.Picture when File.Exists(look.Picture) => new Wallpaper(look.Picture, default, PictureFit.Fill),
            _ => null
        };
        if (_wallpaper == null) { _picture?.Dispose(); _picture = null; _made = default; }
        else
        {
            var key = (_wallpaper.Path, File.GetLastWriteTimeUtc(_wallpaper.Path), look.Blur, Skin.Dark, look.Tint);
            if (key != _made)
            {
                try
                {
                    var made = Pictures.Backdrop(_wallpaper.Path, look.Blur, Skin.Dark, look.Tint / 100.0);
                    _picture?.Dispose();
                    _picture = made;
                    _made = key;
                }
                catch (Exception ex)
                {
                    Log.Write($"Can't show the picture: {ex.Message}");
                    _picture = null;
                }
            }
        }
        InvalidateVisual();
    }

    /// <summary>The wallpaper stays where it is on the screen while the window moves over it.</summary>
    public void Move() { if (_picture != null && Skin.Look.Back == LookBack.Wallpaper) InvalidateVisual(); }

    public override void Render(DrawingContext context)
    {
        var area = new Rect(Bounds.Size);
        using var clear = context.PushOpacity(1 - Skin.Look.Clear / 100.0);
        if (_picture is { } picture && _wallpaper is { } wallpaper)
        {
            double width = picture.Size.Width, height = picture.Size.Height;
            Rect place;
            if (wallpaper.Area.Width > 0 && TopLevel.GetTopLevel(this) is Window window)
            {
                // Where the screen is, seen from this window
                double pixels = window.RenderScaling * Skin.Scale;
                var corner = this.PointToScreen(default);
                var screen = new Rect((wallpaper.Area.X - corner.X) / pixels, (wallpaper.Area.Y - corner.Y) / pixels, wallpaper.Area.Width / pixels, wallpaper.Area.Height / pixels);
                double zoom = wallpaper.Fit == PictureFit.Whole ? Math.Min(screen.Width / width, screen.Height / height) : Math.Max(screen.Width / width, screen.Height / height);
                place = wallpaper.Fit == PictureFit.Stretch ? screen : screen.CenterRect(new Rect(0, 0, width * zoom, height * zoom));
                if (!place.Contains(area)) place = Cover(area, width, height); // beside the picture, or half on another screen
            }
            else place = Cover(area, width, height);
            context.DrawImage(picture, place);
            return;
        }
        context.FillRectangle(new LinearGradientBrush
        {
            StartPoint = RelativePoint.TopLeft, EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(Skin.Get("Top"), 0), new GradientStop(Skin.Get("Bottom"), 1) }
        }, area);
    }

    private static Rect Cover(Rect area, double width, double height)
    {
        double zoom = Math.Max(area.Width / width, area.Height / height);
        return area.CenterRect(new Rect(0, 0, width * zoom, height * zoom));
    }
}
