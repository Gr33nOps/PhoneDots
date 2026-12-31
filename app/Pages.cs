using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace PhoneDots;

/// <summary>The phones, and what each one is used for.</summary>
public sealed class PhonesPage : Page
{
    private readonly Engine _engine;
    private readonly StackPanel _list = new() { Spacing = 20 };
    private readonly DispatcherTimer _forgetTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly List<Action> _rows = new();
    private string _shown = "?";
    private string? _forgetting; // waits for its second click
    private bool _filling;

    public override string Title => "Phones";

    public PhonesPage(Engine engine, Action add)
    {
        _engine = engine;
        _forgetTimer.Tick += (_, _) => { _forgetTimer.Stop(); _forgetting = null; Refresh(); };
        var buttons = new Grid
        {
            ColumnDefinitions = new("*,*"), ColumnSpacing = 8, Margin = new Thickness(Ui.Edge, 12, Ui.Edge, Ui.Edge),
            Children = { Ui.TextButton("AddPhone", "Add a phone", add, Icons.Plus, main: true), Ui.TextButton("SearchPhones", "Search again", () => _ = engine.SearchAsync(), Icons.Search) }
        };
        foreach (var button in buttons.Children) button.HorizontalAlignment = HorizontalAlignment.Stretch;
        Grid.SetColumn(buttons.Children[1], 1);
        OnRefresh(() => buttons.Children[1].IsEnabled = !engine.Searching);
        DockPanel.SetDock(buttons, Dock.Bottom);
        Content = new DockPanel { Children = { buttons, Scrolling(_list) } };
    }

    public override void Refresh()
    {
        base.Refresh();
        string now = string.Join("|", _engine.Phones.Select(p => $"{p.Id} {p.Target} {p.Name} {p.Mic} {p.Speaker} {p.Call} {p.IsOnline}")) + _engine.Pc.Mic + _forgetting + (_engine.Phones.Count == 0 && _engine.Searching);
        _filling = true;
        if (now != _shown)
        {
            _shown = now;
            _rows.Clear();
            _list.Children.Clear();
            foreach (var phone in _engine.Phones) _list.Children.Add(Entry(phone));
            if (_engine.Phones.Count == 0) _list.Children.Add(Ui.Label(_engine.Searching ? "Searching" : "No phones yet", "TextBody", "Dim"));
            _list.Children.Add(Entry(_engine.Pc));
        }
        foreach (var row in _rows) row();
        _filling = false;
    }

    private Control Entry(DiscoveredPhone phone)
    {
        var name = Ui.Label(phone.Name, "TextBody", "Text", FontWeight.SemiBold);
        var detail = Ui.Label("", "TextSmall", "Dim");
        detail.TextWrapping = TextWrapping.Wrap;
        _rows.Add(() =>
        {
            detail.Text = phone.Detail;
            detail.IsVisible = phone.Detail.Length > 0;
            detail.Use(TextBlock.ForegroundProperty, phone.HasProblem ? "Alert" : "Dim");
        });
        bool forgetting = _forgetting == phone.Id;
        Button forget;
        if (forgetting)
        {
            forget = Ui.TextButton("Forget" + phone.Id, "Forget", () => Forget(phone));
            forget.Use(TemplatedControl.BackgroundProperty, "Alert").Use(TemplatedControl.ForegroundProperty, "OnAlert");
        }
        else
        {
            forget = Ui.IconButton("Forget" + phone.Id, Icons.Forget, "Forget this phone", () => Forget(phone));
            forget.Height = forget.Width = 38;
        }
        var use = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(8, 0, 0, 0), Children =
        {
            Use("Mic" + phone.Id, Icons.Mic, "Use as mic", phone.Mic, phone, () => _engine.SwitchMicAsync(phone))
        } };
        if (!phone.IsPc)
        {
            use.Children.Insert(0, forget);
            use.Children.Add(Use("Speaker" + phone.Id, Icons.Speaker, "Use as speaker", phone.Speaker, phone, () => _engine.SwitchSpeakerAsync(phone)));
            use.Children.Add(Use("Call" + phone.Id, Icons.Call, "Use for calls", phone.Call, phone, () => _engine.SwitchCallAsync(phone)));
        }
        else use.Margin = new Thickness(8, 0, 88, 0); // in line with the mics of the phones above
        Grid.SetColumn(use, 1);
        var words = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { name, detail } };
        var entry = new StackPanel { Spacing = 6, Children = { new Grid { ColumnDefinitions = new("*,Auto"), Children = { words, use } } } };

        if (phone.Mic == LinkState.On) entry.Children.Add(Level("MicLevel" + phone.Id, "Mic level", () => phone.MicLevel, v => _engine.SetMicLevel(phone, v)));
        if (phone.Speaker == LinkState.On)
        {
            entry.Children.Add(Level("PhoneVolume" + phone.Id, "Volume", () => phone.SpeakerVolume, v => _engine.SetSpeakerVolume(phone, v)));
            var parts = Segments("Part" + phone.Id, new[] { "Both", "Left", "Right" }, () => (int)phone.Part, i => { if (!_filling) _engine.SetPart(phone, (SpeakerPart)i); }, out var show);
            parts.Width = 190;
            _rows.Add(show);
            entry.Children.Add(Row("Plays", parts));
        }
        if (phone.Call == LinkState.On)
        {
            var places = Segments("CallSound" + phone.Id, new[] { "Phone", "PC" }, () => phone.CallOnPc ? 1 : 0, i => { if (!_filling) _engine.SetCallOnPc(phone, i == 1); }, out var show);
            places.Width = 190;
            _rows.Add(show);
            entry.Children.Add(Row("Call sound", places));
        }
        return entry;
    }

    private Control Level(string id, string name, Func<int> get, Action<int> set)
    {
        var slider = new Slider { Maximum = 100, SmallChange = 1, LargeChange = 10, Width = 190 }.Named(id, name);
        slider.ValueChanged += (_, e) => { if (!_filling) set((int)Math.Round(e.NewValue)); };
        _rows.Add(() => { if (!IsDragging(slider)) slider.Value = get(); });
        return Row(name, slider);
    }

    private static Button Use(string id, Geometry icon, string name, LinkState state, DiscoveredPhone phone, Func<Task> click)
    {
        var button = new Button { Width = 38, Padding = default, Content = new Icon(icon, 18), IsEnabled = phone.IsOnline || state != LinkState.Off }.Named(id, name).Tip(state == LinkState.Off ? name : "Stop");
        if (state != LinkState.Off) button.Use(TemplatedControl.BackgroundProperty, "Accent").Use(TemplatedControl.ForegroundProperty, "OnAccent");
        button.Click += (_, _) => _ = click();
        return button;
    }

    private void Forget(DiscoveredPhone phone)
    {
        _forgetTimer.Stop();
        if (_forgetting != phone.Id)
        {
            _forgetting = phone.Id;
            _forgetTimer.Start();
            Refresh();
            return;
        }
        _forgetting = null;
        _ = _engine.ForgetAsync(phone);
    }
}

/// <summary>Adding a phone: by QR code, by pairing code, over USB or by its address.</summary>
public sealed class PairPage : Page
{
    private readonly Engine _engine;
    private readonly Action<bool> _done;
    private readonly QrView _qr = new() { Width = 236, Height = 236 };
    private readonly TextBlock _status = Ui.Label("", "TextBody", "Accent").Named("PairStatus");
    private readonly Control[] _ways;
    private CancellationTokenSource? _pairing;
    private int _way;

    public override string Title => "Add a phone";

    /// <param name="done">Called when a phone was added, with whether it should be shown in the list.</param>
    public PairPage(Engine engine, Action<bool> done)
    {
        (_engine, _done) = (engine, done);
        _status.TextWrapping = TextWrapping.Wrap;
        _status.MinHeight = 40;
        _status.VerticalAlignment = VerticalAlignment.Top;

        var address = new TextBox { PlaceholderText = "192.168.1.20:37123" }.Named("PairAddress", "Address and port");
        var code = new TextBox { PlaceholderText = "123456", MaxLength = 6 }.Named("PairCode", "Pairing code");
        var known = new TextBox { PlaceholderText = "192.168.1.20" }.Named("PhoneAddress", "Phone address");
        _ways = new Control[]
        {
            Way(Path("Wireless debugging", "Pair device with QR code"), _qr),
            Way(Path("Wireless debugging", "Pair with pairing code"), address, code, Go("PairWithCode", "Pair", () => PairWithCodeAsync(address, code))),
            Way(Path("USB debugging", "Plug the phone in"), Go("PairUsb", "Set up", PairOverUsbAsync)),
            Way(null, known, Go("AddAddress", "Add", () => AddAsync(known)))
        };
        var tabs = Segments("Way", new[] { "QR", "Code", "USB", "Address" }, () => _way, i => { _way = i; ShowWay(); }, out _);
        var all = new StackPanel { Spacing = 16, Children = { tabs } };
        foreach (var way in _ways) all.Children.Add(way);
        all.Children.Add(_status);
        Content = Scrolling(all);
        ShowWay();
    }

    /// <summary>Where to tap on the phone.</summary>
    private static Control Path(params string[] taps)
    {
        var path = Ui.Label(string.Join(" \u203A ", taps.Prepend("Developer options")));
        path.TextWrapping = TextWrapping.Wrap;
        return path.Tip("No Developer options on the phone? In About phone, tap Build number seven times.");
    }

    private static StackPanel Way(params Control?[] parts)
    {
        var way = new StackPanel { Spacing = 12 };
        foreach (var part in parts) if (part != null) way.Children.Add(part);
        return way;
    }

    private Button Go(string id, string name, Func<Task> run)
    {
        Button button = null!;
        button = Ui.TextButton(id, name, async () =>
        {
            button.IsEnabled = false;
            try { await run(); }
            catch (Exception ex) { Status(ex.Message, true); }
            finally { button.IsEnabled = true; }
        }, main: true);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        return button;
    }

    private void ShowWay()
    {
        for (int i = 0; i < _ways.Length; i++) _ways[i].IsVisible = i == _way;
        Status("");
        if (_pairing != null) Start();
    }

    private void Status(string text, bool failed = false)
    {
        _status.Text = text;
        _status.Use(TextBlock.ForegroundProperty, failed ? "Alert" : "Accent");
    }

    public void Stop()
    {
        _pairing?.Cancel();
        _pairing = null;
    }

    /// <summary>Shows a code and waits for a phone to scan it, for as long as the page is open.</summary>
    public async void Start()
    {
        _pairing?.Cancel();
        var pairing = _pairing = new CancellationTokenSource();
        if (_way != 0) return;
        try
        {
            while (true)
            {
                var code = PairingCode.Create();
                _qr.Show(code.QrText);
                Status("Waiting for your phone");
                var search = _engine.Pairer.PairByQrAsync(code, new Progress<string>(text => { if (!pairing.IsCancellationRequested) Status(text); }), pairing.Token);
                if (await Task.WhenAny(search, Task.Delay(TimeSpan.FromSeconds(45), pairing.Token)) != search && !pairing.IsCancellationRequested)
                    Status("Still waiting. Is the phone on the same Wi-Fi?");
                if (await FinishAsync(await search)) return;
                await Task.Delay(3000, pairing.Token); // long enough to read what went wrong
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Write($"Pairing stopped: {ex.Message}");
            Status(ex.Message, true);
        }
    }

    private async Task<bool> FinishAsync(PairingResult result)
    {
        Status(result.Message, !result.Ok);
        if (!result.Ok || result.Phone is not { } phone) return false;
        bool busy = _engine.Shown == Sides.Speaker ? _engine.SpeakerState != MarkState.Off : _engine.MicCount > 0;
        _done(busy); // never joins a running call by itself; the list lets the person add it
        await _engine.UseNewAsync(phone);
        return true;
    }

    private async Task PairWithCodeAsync(TextBox addressBox, TextBox codeBox)
    {
        string address = addressBox.Text?.Trim() ?? "", code = codeBox.Text?.Trim() ?? "";
        if (!Regex.IsMatch(address, @"^\d{1,3}(\.\d{1,3}){3}:\d{2,5}$")) Status("Enter the address with its port, like 192.168.1.20:37123", true);
        else if (!Regex.IsMatch(code, @"^\d{6}$")) Status("The code has six digits", true);
        else
        {
            Status("Pairing");
            await FinishAsync(await _engine.Pairer.PairAsync(address, code, new Progress<string>(text => Status(text)), CancellationToken.None));
        }
    }

    private async Task PairOverUsbAsync()
    {
        Status("Setting up");
        var (ok, message, phone) = await _engine.Manager.PairUsbPhoneForWirelessAsync();
        Status(message, !ok);
        if (!ok || phone == null) return;
        _done(true);
        await _engine.SearchAsync(phone.Target);
    }

    private async Task AddAsync(TextBox box)
    {
        string address = box.Text?.Trim() ?? "";
        if (address.Length == 0) return;
        Status("Connecting");
        var (ok, message) = await _engine.Manager.AddManualPhoneAsync(address, null);
        Status(message, !ok);
        if (!ok) return;
        box.Text = "";
        _done(true);
        await _engine.SearchAsync(address.Contains(':') ? address : $"{address}:5555");
    }
}

/// <summary>Tiles in two columns; the first may take the whole row.</summary>
public abstract class TilePage : Page
{
    protected static Grid Tiles() => new() { ColumnDefinitions = new("*,*"), ColumnSpacing = 8, RowSpacing = 8 };

    protected static RadioButton Tile(Grid grid, string group, string id, string name, Action pick, bool wide = false)
    {
        var tile = new RadioButton { Theme = Ui.ThemeOf("Tile"), GroupName = group, Content = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis } }.Named(id, name);
        int taken = grid.Children.Sum(c => Grid.GetColumnSpan(c));
        if (wide && taken % 2 == 1) taken++;
        while (grid.RowDefinitions.Count <= taken / 2) grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        Grid.SetRow(tile, taken / 2);
        Grid.SetColumn(tile, taken % 2);
        if (wide) Grid.SetColumnSpan(tile, 2);
        tile.Click += (_, _) => pick();
        grid.Children.Add(tile);
        return tile;
    }
}

/// <summary>How you sound to others.</summary>
public sealed class VoicePage : TilePage
{
    public override string Title => "Voice";

    public VoicePage(Engine engine)
    {
        var s = engine.Settings;
        var all = new StackPanel();
        foreach (var group in VoiceCatalog.All.GroupBy(v => v.Group))
        {
            if (group.Key.Length > 0) all.Children.Add(Heading(group.Key));
            var grid = Tiles();
            all.Children.Add(grid);
            foreach (var voice in group)
            {
                var tile = Tile(grid, "Voice", "Voice" + voice.Effect, voice.Name, () =>
                {
                    s.VoiceEffect = voice.Effect;
                    engine.SettingsChanged();
                }, wide: voice.Effect == VoiceEffect.None).Tip(voice.Description);
                OnRefresh(() => tile.IsChecked = s.VoiceEffect == voice.Effect);
            }
            if (group.Any(v => v.IsPerson))
            {
                var pitch = Amount("VoicePitch", "Pitch", -3, 3, () => s.VoicePitch, v => { s.VoicePitch = v; engine.Voice.PitchShift = v; engine.SaveSoon(); }, v => v > 0 ? $"+{v}" : v.ToString());
                OnRefresh(() => pitch.IsVisible = VoiceCatalog.Get(s.VoiceEffect).IsPerson);
                all.Children.Add(pitch);
            }
        }
        Content = Scrolling(all);
    }
}

/// <summary>How the PC's sound is shaped for the phone, and which program it comes from.</summary>
public sealed class SoundPage : TilePage
{
    private static readonly (SoundMode mode, string name, string about)[] Modes =
    {
        (SoundMode.Normal, "Normal", "As it is"), (SoundMode.Bass, "Bass", "Fuller and warmer"), (SoundMode.Speech, "Clear speech", "Films and calls"),
        (SoundMode.Loud, "Loud", "Louder in a noisy room"), (SoundMode.Night, "Night", "No sudden loud parts")
    };

    private readonly Engine _engine;
    private readonly StackPanel _from = new();
    public override string Title => "Sound";

    public SoundPage(Engine engine)
    {
        _engine = engine;
        var grid = Tiles();
        foreach (var (mode, name, about) in Modes)
        {
            var tile = Tile(grid, "SoundMode", "Mode" + mode, name, () => { engine.Settings.SoundMode = mode; engine.SettingsChanged(); }, wide: mode == SoundMode.Normal).Tip(about);
            OnRefresh(() => tile.IsChecked = engine.Settings.SoundMode == mode);
        }
        Content = Scrolling(new StackPanel { Children = { grid, Heading("What to play"), _from } });
    }

    /// <summary>Asks again which programs are playing.</summary>
    public async void ListPrograms()
    {
        var programs = await Task.Run(PcSound.Programs);
        string chosen = _engine.Settings.SoundFrom;
        var grid = Tiles();
        void Add(string name, string label, bool wide = false)
        {
            var tile = Tile(grid, "SoundFrom", "From" + name, label, () => _ = _engine.PlayFromAsync(name), wide);
            tile.IsChecked = name.Equals(chosen, StringComparison.OrdinalIgnoreCase);
        }
        Add("", "Everything", wide: true);
        foreach (var (_, name, label) in programs) Add(name, label);
        if (chosen.Length > 0 && programs.All(p => !p.name.Equals(chosen, StringComparison.OrdinalIgnoreCase))) Add(chosen, $"{chosen} (closed)");
        _from.Children.Clear();
        _from.Children.Add(grid);
    }
}

/// <summary>Everything that is set once. What a setting does beyond its name is in its tooltip.</summary>
public sealed class SettingsPage : Page
{
    private readonly DispatcherTimer _gate = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly Control[] _tabs;
    private int _tab;

    public override string Title => "Settings";
    public bool Watching { set => _gate.IsEnabled = value; }

    public SettingsPage(Engine engine)
    {
        var s = engine.Settings;
        Action<T> Set<T>(Action<T> change) => value => { change(value); engine.SettingsChanged(); };
        Grid On(string id, string name, Func<bool> get, Action<bool> set, string? tip = null) => Switch(id, name, get, Set(set), tip);
        Grid Pick<T>(string id, string name, (T, string)[] options, Func<T> get, Action<T> set, string? tip = null) => Choice(id, name, options, get, Set(set), tip);

        var gate = Pick("Gate", "Noise gate", new[] { (0, "Off"), (1, "Low"), (2, "Medium"), (3, "High") }, () => s.NoiseGateLevel, v => s.NoiseGateLevel = v, "Silences the mic while nobody speaks");
        var gateName = (TextBlock)gate.Children[0];
        gateName.Named("GateState");
        _gate.Tick += (_, _) => gateName.Text = !engine.MicOn || engine.Voice.Muted || s.NoiseGateLevel == 0 ? "Noise gate" : engine.Voice.GateOpen ? "Noise gate: open" : "Noise gate: closed";

        var push = Pick("PushToTalk", "Push to talk", new[] { (0, "Off"), (0xA3, "Right Ctrl"), (5, "Mouse 4"), (6, "Mouse 5") }, () => s.PushToTalkKey, v => s.PushToTalkKey = v,
            Keys.Available ? "Heard only while the key is held" : "Wayland doesn't let apps see keys. Log in with X11 to use this.");
        push.Children[1].IsEnabled = Keys.Available;

        var starts = new[] { (Sides.None, "Off"), (Sides.Mic, "Mic"), (Sides.Speaker, "Speaker"), (Sides.Both, "Both") };
        var pcMics = PcMic.Names().Union(s.PcMic.Length > 0 ? new[] { s.PcMic } : Array.Empty<string>()).Select(n => (n, Short(n))).Prepend(("", "Auto")).ToArray();
        static string Short(string mic) => mic.IndexOf(" (") is > 0 and var at && mic.EndsWith(')') ? mic[(at + 2)..^1] : mic; // the device alone, without "Microphone"
        _tabs = new Control[]
        {
            Rows(
                Pick("MicMode", "Mode", new[] { ("mic-voice-communication", "Voice"), ("mic", "Standard"), ("mic-unprocessed", "Raw"), ("mic-camcorder", "Video") }, () => s.VoicePreset, v => s.VoicePreset = v, "How the phone prepares its mic's sound"),
                Pick("Noise", "Noise removal", new[] { (NoiseRemoval.Off, "Off"), (NoiseRemoval.Light, "Light"), (NoiseRemoval.Strong, "Strong") }, () => s.NoiseRemoval, v => s.NoiseRemoval = v),
                gate,
                Pick("Boost", "Boost", new[] { (0, "Off"), (VoiceProcessor.AutoBoost, "Auto"), (6, "+6 dB"), (12, "+12 dB"), (18, "+18 dB") }, () => s.BoostDb, v => s.BoostDb = v),
                push,
                Pick("PcMic", "PC mic", pcMics, () => s.PcMic, v => s.PcMic = v),
                Pick("SeveralMics", "Several mics", new[] { (true, "Nearest leads"), (false, "All equal") }, () => s.FollowVoice, v => s.FollowVoice = v),
                On("MuteSound", "Mute sound", () => s.MuteSound, v => s.MuteSound = v, "Two short notes that only you hear")),
            Rows(
                Pick("PlayOn", "Play on", new[] { (true, "Phone only"), (false, "Phone and PC") }, () => s.PhoneOnly, v => s.PhoneOnly = v),
                Pick("SpeakerDelay", "Delay", new[] { (0, "Auto"), (60, "60 ms"), (120, "120 ms"), (250, "250 ms"), (500, "500 ms") }, () => s.SpeakerDelayMs, v => s.SpeakerDelayMs = v, "Longer is steadier"),
                On("Echo", "Remove echo", () => s.RemoveEcho, v => s.RemoveEcho = v, "Keeps the phone's sound out of your mic"),
                On("VolumeKeys", "Volume keys", () => s.VolumeKeys, v => s.VolumeKeys = v, "The PC's volume keys turn the phone up and down")),
            Rows(
                Pick("ConnectAtStart", "Connect at start", starts, () => s.StartWith, v => s.StartWith = v),
                On("Reconnect", "Reconnect", () => s.AutoReconnect, v => s.AutoReconnect = v, "Keeps trying for a minute when a phone drops out"),
                Pick("MicDelay", "Mic delay", new[] { (0, "Auto"), (50, "50 ms"), (150, "150 ms"), (300, "300 ms"), (500, "500 ms") }, () => s.BufferMs, v => s.BufferMs = v, "Longer is steadier"),
                On("Uncompressed", "Uncompressed mic", () => s.HdRawAudio, v => s.HdRawAudio = v, "Best over USB"),
                On("KeepAwake", "Keep Wi-Fi awake", () => s.KeepWifiAwake, v => s.KeepWifiAwake = v, "Fewer dropouts, a little more phone battery")),
            Rows(
                Switch("Autostart", OperatingSystem.IsWindows() ? "Start with Windows" : "Start at login", () => StartupEntry.IsEnabled, v => { try { StartupEntry.IsEnabled = v; } catch (Exception ex) { Log.Write(ex.Message); } }),
                On("KeepRunning", "Keep running when closed", () => s.MinimizeToTrayOnClose, v => s.MinimizeToTrayOnClose = v),
                On("OnTop", "Small sizes on top", () => s.CompactOnTop, v => s.CompactOnTop = v),
                On("KeepOriginal", "Keep original", () => s.KeepOriginal, v => s.KeepOriginal = v, "Recordings also save your own voice"),
                Wide("Recordings", "Recordings", () => { Directory.CreateDirectory(MicRecorder.Folder); Desktop.OpenFolder(MicRecorder.Folder); }, 16),
                Wide("SoundSettings", "Sound settings", Desktop.OpenSoundSettings, 8),
                Wide("ResetSettings", "Reset settings", engine.ResetSettings, 8))
        };
        var tabs = Segments("Tab", new[] { "Mic", "Speaker", "Link", "App" }, () => _tab, i => { _tab = i; ShowTab(); }, out _);
        tabs.Margin = new Thickness(Ui.Edge, 0, Ui.Edge, 12);
        DockPanel.SetDock(tabs, Dock.Top);
        var body = new Panel();
        foreach (var tab in _tabs) body.Children.Add(tab);
        Content = new DockPanel { Children = { tabs, Scrolling(body) } };
        ShowTab();
    }

    private void ShowTab() { for (int i = 0; i < _tabs.Length; i++) _tabs[i].IsVisible = i == _tab; }

    private static StackPanel Rows(params Control[] rows)
    {
        var all = new StackPanel();
        all.Children.AddRange(rows);
        return all;
    }

    private static Button Wide(string id, string name, Action click, double above)
    {
        var button = Ui.TextButton(id, name, () => { try { click(); } catch (Exception ex) { Log.Write(ex.Message); } });
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.Margin = new Thickness(0, above, 0, 0);
        return button;
    }
}
