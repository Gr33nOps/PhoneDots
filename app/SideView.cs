using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace PhoneDots;

/// <summary>One side, the mic or the speaker: its sound, its state, its volume and its five buttons.</summary>
public sealed class SideView : UserControl
{
    private readonly Engine _engine;
    private readonly bool _speaker;
    private readonly TextBlock _state, _detail, _value;
    private readonly Slider _volume;
    private readonly DockButton _shape, _record, _main, _extra, _stop;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _reading;
    private (string text, bool problem)? _message;

    public Meter Meter { get; }

    public SideView(Engine engine, bool speaker, Action openSound)
    {
        (_engine, _speaker) = (engine, speaker);
        var look = Skin.Look;
        var align = look.Align switch { LookAlign.Left => HorizontalAlignment.Left, LookAlign.Right => HorizontalAlignment.Right, _ => HorizontalAlignment.Center };
        var text = look.Align switch { LookAlign.Left => TextAlignment.Left, LookAlign.Right => TextAlignment.Right, _ => TextAlignment.Center };
        string id = speaker ? "Speaker" : "Mic";

        Meter = new Meter(speaker, false, 1.9 * look.MeterSize) { HorizontalAlignment = align, Level = speaker ? () => engine.SpeakerPeak : () => engine.MicPeak };
        Meter.Named(id + "Meter");
        _state = Ui.Label("", "TextState", "Text", FontWeight.SemiBold).Named(id + "State");
        _state.TextAlignment = text;
        AutomationProperties.SetLiveSetting(_state, AutomationLiveSetting.Polite);
        _detail = Ui.Label("", "TextBody", "Dim").Named(id + "Detail");
        _detail.TextAlignment = text;
        _detail.TextWrapping = TextWrapping.Wrap;
        _detail.MaxLines = 2;
        _detail.VerticalAlignment = VerticalAlignment.Top;
        _detail.MinHeight = 38; // kept free, so a message doesn't push anything around

        _volume = new Slider { Maximum = 100, SmallChange = 1, LargeChange = 10, VerticalAlignment = VerticalAlignment.Center }.Named(id + "Volume", speaker ? "Phone volume" : "Mic volume");
        _volume.ValueChanged += (_, e) =>
        {
            int now = (int)Math.Round(e.NewValue);
            _value!.Text = now.ToString();
            if (_reading) return;
            if (speaker) engine.SetSpeakerVolume(now);
            else if (engine.Settings.Volume != now)
            {
                engine.Settings.Volume = now;
                engine.Voice.Volume = now / 100f;
                engine.SaveSoon();
            }
        };
        _value = Ui.Label("", "TextBody", "Dim");
        _value.HorizontalAlignment = HorizontalAlignment.Right;
        var volume = new Grid { ColumnDefinitions = new("28,*,36"), Height = 32, Children = { new Icon(speaker ? Icons.Speaker : Icons.Mic, 18) { HorizontalAlignment = HorizontalAlignment.Left }, _volume, _value } };
        volume.Use(Avalonia.Controls.Documents.TextElement.ForegroundProperty, "Dim");
        Grid.SetColumn(_volume, 1);
        Grid.SetColumn(_value, 2);

        _shape = new DockButton(id + (speaker ? "Sound" : "Voice"), speaker ? Icons.Sound : Icons.Voice, speaker ? "Sound" : "Voice", openSound);
        _record = new DockButton(id + "Record", Icons.Mic, "Record", () => _ = speaker ? engine.ToggleSpeakerRecordingAsync() : engine.ToggleRecordingAsync()) { IsRecord = true };
        _main = new DockButton(id + "Main", Icons.Power, "Connect", Main, main: true);
        _extra = speaker
            ? new DockButton("SpeakerTest", Icons.Test, "Test", engine.TestSpeaker)
            : new DockButton("MicListen", Icons.Listen, "Listen", engine.ToggleListening).Tip("Hear yourself");
        _stop = new DockButton(id + "Stop", Icons.Unplug, "Disconnect", Toggle);
        var dock = new Grid { ColumnDefinitions = new("*,*,*,*,*") };
        int column = 0;
        foreach (var button in new[] { _shape, _record, _main, _extra, _stop })
        {
            Grid.SetColumn(button, column++);
            dock.Children.Add(button);
        }

        double gap = look.Spacing switch { LookSpacing.Compact => 8, LookSpacing.Roomy => 24, _ => 16 };
        var bottom = new StackPanel { Spacing = gap, Children = { volume, dock } };
        DockPanel.SetDock(bottom, Dock.Bottom);
        var words = new StackPanel { Spacing = 2, Margin = new Thickness(0, gap, 0, 0), Children = { _state, _detail } };
        DockPanel.SetDock(words, Dock.Bottom);
        Content = new DockPanel { Margin = new Thickness(Ui.Edge, 0, Ui.Edge, Ui.Edge), Children = { bottom, words, Meter } };
        _clock.Tick += (_, _) => ShowRecording();
        Refresh();
    }

    private MarkState State => _speaker ? _engine.SpeakerState : _engine.MicState;
    private DateTime? RecordingSince => _speaker ? _engine.SpeakerRecordingSince : _engine.RecordingSince;
    private void Toggle() => _ = _speaker ? _engine.ToggleSpeakerAsync() : _engine.ToggleMicAsync();

    private void Main()
    {
        if (State is MarkState.Off or MarkState.Connecting) Toggle();
        else if (_speaker) _engine.ToggleSpeakerMute();
        else _engine.ToggleMute();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _clock.Stop();
    }

    /// <summary>The state in one or two words, for this view and the small windows.</summary>
    public static string Word(Engine engine, bool speaker) => (speaker ? engine.SpeakerState : engine.MicState) switch
    {
        MarkState.Off => "Off",
        MarkState.Connecting => "Connecting",
        MarkState.Muted => "Muted",
        MarkState.Waiting => "Hold to talk",
        _ => !speaker ? engine.VoiceStopped ? "Silent" : engine.Voice.LoadingRealVoice ? "Loading voice" : "On" : engine.Playing ? "Playing" : "Ready"
    };

    /// <summary>A short message under the state, or null for what is usually there.</summary>
    public (string text, bool problem)? Message
    {
        set
        {
            _message = value;
            Refresh();
        }
    }

    public void Refresh()
    {
        var state = State;
        bool on = state is not (MarkState.Off or MarkState.Connecting);
        Meter.State = state;
        _state.Text = Word(_engine, _speaker);
        string problem = _speaker ? _engine.SpeakerProblem : _engine.MicProblem;
        _detail.Text = _message?.text ?? problem;
        _detail.Use(TextBlock.ForegroundProperty, _message is { } m ? m.problem ? "Alert" : "Text" : problem.Length > 0 ? "Alert" : "Dim");

        _reading = true;
        if (!Page.IsDragging(_volume)) _volume.Value = _speaker ? _engine.SpeakerVolume : _engine.Settings.Volume;
        _value.Text = _speaker && !on ? "" : ((int)Math.Round(_volume.Value)).ToString();
        _reading = false;
        _volume.IsEnabled = !_speaker || on;

        bool muted = state == MarkState.Muted;
        if (state == MarkState.Off) _main.Show(Icons.Power, "Connect", "Accent", "OnAccent");
        else if (state == MarkState.Connecting) _main.Show(Icons.Close, "Cancel", "Raised", "Text");
        else if (muted) _main.Show(_speaker ? Icons.SpeakerOff : Icons.MicOff, "Unmute", "Alert", "OnAlert");
        else _main.Show(_speaker ? Icons.Speaker : Icons.Mic, "Mute", "Accent", "OnAccent");
        _main.Tip(!on ? null : _speaker ? "Ctrl+Shift+Alt+M" : "Ctrl+Shift+M");

        if (_speaker) _shape.Lit = _engine.Settings.SoundMode != SoundMode.Normal || _engine.Settings.SoundFrom.Length > 0;
        else
        {
            var voice = VoiceCatalog.Get(_engine.Settings.VoiceEffect);
            _shape.Lit = voice.Effect != VoiceEffect.None;
            _shape.Caption = _shape.Lit ? voice.Name : "Voice";
        }
        _record.Works = _stop.Works = on;
        _extra.Works = on && !(_speaker && muted);
        if (!_speaker) _extra.Lit = _engine.Listening;
        ShowRecording();
    }

    private void ShowRecording()
    {
        bool recording = RecordingSince != null;
        _clock.IsEnabled = recording && VisualRoot != null;
        _record.Recording = recording;
        _record.Caption = RecordingSince is { } since ? (DateTime.UtcNow - since).ToString(@"m\:ss") : "Record";
    }
}

/// <summary>A button of the bottom row: the shape with its icon, and its name below.</summary>
public sealed class DockButton : UserControl
{
    private readonly Button _button;
    private readonly Icon? _icon;
    private readonly TextBlock? _name;
    private readonly bool _main;
    private string _fill = "", _ink = "", _caption;
    private Control? _dot;

    public DockButton(string id, Geometry icon, string name, Action click, bool main = false)
    {
        (_main, _caption) = (main, name);
        double size = main ? 60 : 44;
        _icon = new Icon(icon, main ? 24 : 20);
        _button = new Button { Theme = Ui.ThemeOf("PlainButton"), Width = size, Height = size, Content = _icon, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            .Use(TemplatedControl.CornerRadiusProperty, "ButtonCorner").Named(id, name);
        _button.Click += (_, _) => click();
        ToolTip.SetPlacement(_button, PlacementMode.Top); ToolTip.SetVerticalOffset(_button, -6); // below it would cover the name
        var holder = new Panel { Height = 60, Children = { _button } }; // all centres on one line
        if (!Skin.Look.Names)
        {
            ToolTip.SetTip(_button, name);
            Content = holder;
        }
        else
        {
            _name = Ui.Label(name, "TextSmall", "Dim");
            _name.HorizontalAlignment = HorizontalAlignment.Center;
            Content = new StackPanel { Spacing = 4, Children = { holder, _name } };
        }
        Show(icon, name, "Raised", "Text");
    }

    public void Show(Geometry icon, string name, string fill, string ink)
    {
        if (_icon != null) _icon.Shape = icon;
        Caption = name;
        Paint(fill, ink);
    }

    private void Paint(string fill, string ink)
    {
        if (Skin.Look.Buttons == LookButtons.Bare && !_main) (fill, ink) = ("", fill switch { "Accent" => "Accent", "Alert" => "Alert", _ => ink });
        if (fill == _fill && ink == _ink) return;
        (_fill, _ink) = (fill, ink);
        if (fill.Length > 0) _button.Use(TemplatedControl.BackgroundProperty, fill);
        else _button.Background = Brushes.Transparent;
        _button.Use(TemplatedControl.ForegroundProperty, ink);
    }

    public string Caption
    {
        get => _caption;
        set
        {
            if (_caption == value) return;
            _caption = value;
            if (_name != null) _name.Text = value;
            else ToolTip.SetTip(_button, value);
            AutomationProperties.SetName(_button, value);
        }
    }

    /// <summary>In use, for buttons that stay on.</summary>
    public bool Lit { get => _fill == "Accent"; set => Paint(value ? "Accent" : "Raised", value ? "OnAccent" : "Text"); }
    public bool Works { set => _button.IsEnabled = value; }

    /// <summary>Record has the usual dot, which becomes the usual square, instead of an icon.</summary>
    public bool IsRecord
    {
        init
        {
            _dot = new Border { Width = 14, Height = 14, CornerRadius = new CornerRadius(7) }.Use(Border.BackgroundProperty, "Text");
            _button.Content = _dot;
        }
    }

    public bool Recording
    {
        set
        {
            if (_dot is not Border dot) return;
            Paint(value ? "Alert" : "Raised", value ? "OnAlert" : "Text");
            dot.CornerRadius = new CornerRadius(value ? 3 : 7);
            dot.Use(Border.BackgroundProperty, !value ? "Text" : Skin.Look.Buttons == LookButtons.Bare ? "Alert" : "OnAlert");
        }
    }

    public DockButton Tip(string? tip)
    {
        if (Skin.Look.Names) ToolTip.SetTip(_button, tip);
        return this;
    }
}
