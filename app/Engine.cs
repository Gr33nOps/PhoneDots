using System.Diagnostics;
using System.Text.RegularExpressions;
using Avalonia.Threading;

namespace PhoneDots;

public enum MarkState { Off, Connecting, Live, Muted, Waiting }

/// <summary>
/// Everything the app does apart from showing itself: which phones are used, connecting and reconnecting them,
/// muting, recording and the settings. Belongs to the interface thread; the windows only read from it and call it.
/// </summary>
public sealed partial class Engine
{
    public readonly PhoneManager Manager = new();
    public readonly VoiceProcessor Voice = new();
    public readonly TalkControl Talk;
    public AppSettings Settings => Manager.Settings;

    private readonly MicMonitor _monitor = new();
    private readonly List<MicLink> _mics = new();
    private readonly CableMixer _mixer;
    private readonly Hotkeys _hotkeys = new();
    private readonly Dictionary<string, WifiKeepAwake> _keepAwake = new(); // by address
    private readonly Dictionary<string, (int percent, bool charging, long askedAt, bool warned)> _batteries = new(); // by phone id
    private MicRecorder? _recorder, _originalRecorder;
    private bool _cableWarned, _closed;

    private static readonly int[] AutoDelays = { 50, 150, 300, 500 };
    private const int GapLimitMs = 300; // missing audio per check that makes Auto choose a longer delay
    private const int HealthSeconds = 5;

    private readonly DispatcherTimer _healthTimer = new() { Interval = TimeSpan.FromSeconds(HealthSeconds) };
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) }; // once a slider has settled
    private readonly DispatcherTimer _applyTimer = new() { Interval = TimeSpan.FromMilliseconds(600) }; // groups quick changes into one stream restart

    /// <summary>Something that is shown may have changed.</summary>
    public event Action? Changed;

    /// <summary>A short message, and whether it is a problem.</summary>
    public event Action<string, bool>? Message;

    /// <summary>Connecting needs a phone and there is none.</summary>
    public event Action? PhoneNeeded;

    public Engine()
    {
        Talk = new TalkControl(Voice);
        _mixer = new CableMixer(Voice);
        _pcOutput = new PcOutput(Manager);
        _pcOutput.Restore(); // in case the app was ended while the PC was silent
        Pairer = new PhonePairing(Manager);
        _mixer.Finished = _callHub.Voice;

        Talk.Changed += () => Post(Update);
        _applyTimer.Tick += ApplyTimer_Tick;
        _healthTimer.Tick += HealthTimer_Tick;
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); Manager.SaveSettings(); };
        Voice.StrongRemovalFailed += message => Post(() => { Log.Write(message); Say(message, true); });
        _hub.Failed += reason => Post(() => { foreach (var link in _speakers.ToList()) SpeakerLost(link, link.Speaker, reason); });
        _hotkeys.Pressed += key => Post(() => HandleHotkey(key));
        Voice.UsualPitch = Settings.UsualPitch;
        ApplySettings();
    }

    private static void Post(Action action) => Dispatcher.UIThread.Post(action);
    private void Say(string message, bool problem = false) => Message?.Invoke(message, problem);

    private void Update()
    {
        if (_closed) return;
        UpdatePhoneRows();
        Changed?.Invoke();
    }

    /// <summary>Called once the window is there: takes the shortcuts, looks for phones and connects those that should be.</summary>
    public async Task StartAsync()
    {
        await Task.Run(VirtualMic.Start);
        if (_hotkeys.Take(Hotkey.MuteMic) == false) Say("Ctrl+Shift+M is taken by another program", true);
        if (_hotkeys.Take(Hotkey.MuteSpeaker) == false) Log.Write("Ctrl+Shift+Alt+M is taken by another program");
        await SearchAsync();
        var online = Phones.Where(p => p.IsOnline).ToList();
        if (Settings.StartWith.HasFlag(Sides.Mic) && _mics.Count == 0)
            await Task.WhenAll(Remembered(Sides.Mic).Where(online.Contains).Select(ConnectMicAsync));
        if (Settings.StartWith.HasFlag(Sides.Speaker) && _speakers.Count == 0 && !_closed)
            await Task.WhenAll(Remembered(Sides.Speaker).Where(online.Contains).Select(ConnectSpeakerAsync));
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        Manager.SaveSettings();
        _applyTimer.Stop();
        _healthTimer.Stop();
        _saveTimer.Stop();
        _monitor.Dispose();
        var speakers = _speakers.Select(l => l.Speaker).OfType<PhoneSpeaker>().ToList();
        _speakers.Clear();
        foreach (var link in _calls)
        {
            link.Player?.Dispose();
            if (link.Speaker is not { } calls) continue;
            calls.Goodbye();
            speakers.Add(calls);
        }
        _calls.Clear();
        ApplyPhoneOnly(); // gives the PC its sound and volume keys back
        foreach (var link in _mics.ToList()) RemoveMic(link);
        UpdateEcho();
        UpdateKeepAwake();
        _hub.Dispose();
        Task.WhenAll(speakers.Select(s => Task.Run(s.Dispose))).Wait(3000);
        _speakerRecorder?.Stop();
        Voice.OutputTap = null;
        Voice.InputTap = null;
        _originalRecorder?.Stop();
        _recorder?.Stop(); // leaves a finished WAV; converting could hold up the exit
        Talk.Dispose();
        Voice.Dispose();
        _hotkeys.Dispose();
        VirtualMic.Stop();
    }

    /// <summary>A crash or signing out must not leave the PC silent.</summary>
    public void Rescue()
    {
        _pcOutput.Restore();
#if LINUX
        VirtualMic.Stop(); // leaves the sound server as it was
#endif
    }

    // ---- Which phones ----

    public readonly PhonePairing Pairer;
    public List<DiscoveredPhone> Phones { get; private set; } = new();
    public DiscoveredPhone? Selected { get; private set; }
    public bool Searching { get; private set; }

    public Sides Shown
    {
        get => Settings.ShownSide == Sides.Speaker ? Sides.Speaker : Sides.Mic;
        set
        {
            if (Shown == value) return;
            Settings.ShownSide = value;
            SaveSoon();
            Update();
        }
    }

    /// <summary>What the phone button says: the phones in use, or those that Connect would use.</summary>
    public string PhoneLabel
    {
        get
        {
            var inUse = Shown == Sides.Speaker
                ? _speakers.Where(l => l.State == LinkState.On).Select(l => l.Phone).ToList()
                : _mics.Where(l => l.State == LinkState.On).Select(l => l.Phone).ToList();
            if (inUse.Count == 0) inUse = Remembered(Shown);
            return inUse.Count switch { 0 => Searching ? "Searching" : "Add a phone", 1 => inUse[0].Name, _ => $"{inUse.Count} {(inUse.Any(p => p.IsPc) ? "mics" : "phones")}" };
        }
    }

    /// <summary>The phones that Connect uses for a side: those used last time, or the one picked in the list.</summary>
    private List<DiscoveredPhone> Remembered(Sides side)
    {
        var ids = side == Sides.Mic ? Settings.MicPhones : Settings.SpeakerPhones;
        // A phone can be listed twice, over Wi-Fi and USB. The list has the preferred one first.
        var found = (side == Sides.Mic ? Phones.Append(Pc) : Phones).Where(p => ids.Contains(p.Id)).DistinctBy(p => p.Id).ToList();
        if (found.Any(p => p.IsOnline)) found.RemoveAll(p => !p.IsOnline);
        if (found.Count == 0 && Selected != null) found.Add(Selected);
        return found;
    }

    private List<DiscoveredPhone>? RememberedOrAsk(Sides side)
    {
        var phones = Remembered(side);
        if (phones.Count > 0) return phones;
        PhoneNeeded?.Invoke();
        return null;
    }

    public async Task SearchAsync(string? select = null)
    {
        Searching = true;
        Update();
        try { ShowPhones(await Manager.ScanPhonesAsync(), select); }
        catch (Exception ex) { Say(ex.Message, true); }
        Searching = false;
        Update();
    }

    public void Select(DiscoveredPhone? phone)
    {
        Selected = phone;
        Update();
    }

    /// <summary>Takes over a new search result, keeping the chosen phone chosen.</summary>
    private void ShowPhones(List<DiscoveredPhone> phones, string? target = null)
    {
        // Fall back to the last wireless phone; a USB phone is only picked when nothing else is online
        string? lastWireless = Settings.LastPhoneTarget is string last && last.Contains(':') ? last : null;
        target ??= Selected?.Target ?? lastWireless;
        Phones = phones;
        Selected = phones.FirstOrDefault(p => string.Equals(p.Target, target, StringComparison.OrdinalIgnoreCase)) ?? phones.FirstOrDefault();
        UpdatePhoneRows();
    }

    /// <summary>Starting afresh with one phone replaces last time's set; adding one to a running side extends it.</summary>
    private void RememberPhone(Sides side, DiscoveredPhone phone)
    {
        var inUse = side == Sides.Mic ? _mics.Select(l => l.Phone.Id) : _speakers.Select(l => l.Phone.Id);
        var ids = inUse.Append(phone.Id).Distinct().ToList();
        if (side == Sides.Mic) Settings.MicPhones = ids; else Settings.SpeakerPhones = ids;
        Manager.SaveSettings();
    }

    private void RememberTarget(DiscoveredPhone phone)
    {
        if (!phone.Target.Contains(':')) return; // plugging in another phone must not replace the wireless one
        Settings.LastPhoneTarget = phone.Target;
        Manager.SaveSettings();
    }

    private void UpdatePhoneRows()
    {
        foreach (var phone in Phones.Append(Pc))
        {
            var mic = _mics.Find(l => l.Phone.Id == phone.Id && l.Phone.Target == phone.Target);
            var speaker = _speakers.Find(l => l.Phone.Id == phone.Id && l.Phone.Target == phone.Target);
            phone.Mic = mic?.State ?? LinkState.Off;
            phone.Speaker = speaker?.State ?? LinkState.Off;
            var call = _calls.Find(l => l.Phone.Id == phone.Id && l.Phone.Target == phone.Target);
            phone.Call = call?.State ?? LinkState.Off;
            if (speaker != null && Environment.TickCount64 - speaker.VolumeSetAt > 1500) phone.SpeakerVolume = speaker.Volume;
            var tuning = Settings.Tuning.GetValueOrDefault(phone.Id);
            phone.MicLevel = tuning?.MicLevel ?? 100;
            phone.Part = tuning?.Part ?? SpeakerPart.Both;
            phone.CallOnPc = tuning?.CallOnPc ?? false;
            string problem = mic?.Problem is { Length: > 0 } a ? a : speaker?.Problem is { Length: > 0 } b ? b : call?.Problem ?? "";
            if (problem.Length == 0 && phone.Call == LinkState.On && !MicOn) problem = "No mic is on";
            phone.HasProblem = problem.Length > 0;
            phone.Detail = problem.Length > 0 ? problem
                : phone.IsPc ? ""
                : mic == null && speaker == null && call == null ? phone.IsOnline ? phone.ConnectionType : "Not found"
                : phone.Mic == LinkState.Connecting || phone.Speaker == LinkState.Connecting || phone.Call == LinkState.Connecting ? "Connecting"
                : Summary(phone, speaker?.Speaker ?? call?.Speaker);
        }
    }

    /// <summary>"Strong Wi-Fi, 80%, 0.3 s behind"</summary>
    private string Summary(DiscoveredPhone phone, PhoneSpeaker? speaker)
    {
        string text = LinkQuality(phone);
        if (_batteries.TryGetValue(phone.Id, out var b) && b.percent > 0) text += $", {b.percent}%";
        if (speaker?.Latest is { } report)
        {
            if (report.TotalMs > 0) text += $", {report.TotalMs / 1000.0:0.0} s behind";
            if (report.OutputName.Length > 0) text += $", {report.OutputName}";
        }
        return text;
    }

    public async Task SwitchMicAsync(DiscoveredPhone phone)
    {
        if (!phone.IsPc) Selected = phone;
        if (_mics.Find(l => l.Phone.Target == phone.Target) is { } link)
        {
            DisconnectMic(link);
            Unremember(Settings.MicPhones, phone);
            return;
        }
        RememberPhone(Sides.Mic, phone);
        await ConnectMicAsync(phone);
    }

    public async Task SwitchSpeakerAsync(DiscoveredPhone phone)
    {
        Selected = phone;
        if (_speakers.Find(l => l.Phone.Target == phone.Target) is { } link)
        {
            DisconnectSpeaker(link);
            Unremember(Settings.SpeakerPhones, phone);
            return;
        }
        if (_calls.Any(l => l.Phone.Id == phone.Id)) SetCallOnPc(phone, false); // see ApplyCallSound
        RememberPhone(Sides.Speaker, phone);
        await ConnectSpeakerAsync(phone);
    }

    /// <summary>Turned off by itself, so Connect shouldn't bring it back while others remain.</summary>
    private void Unremember(List<string> remembered, DiscoveredPhone phone)
    {
        if (remembered.Count < 2) return;
        remembered.Remove(phone.Id);
        Manager.SaveSettings();
        Update();
    }

    public void SetMicLevel(DiscoveredPhone phone, int level)
    {
        if (Manager.TuningOf(phone.Id).MicLevel == level) return;
        Manager.TuningOf(phone.Id).MicLevel = phone.MicLevel = level;
        if (_mics.Find(l => l.Phone.Id == phone.Id)?.Source is { } source) source.Level = level / 100f;
        SaveSoon();
    }

    public async Task ForgetAsync(DiscoveredPhone phone)
    {
        if (_mics.Find(l => l.Phone.Id == phone.Id) is { } mic) DisconnectMic(mic);
        if (_speakers.Find(l => l.Phone.Id == phone.Id) is { } speaker) DisconnectSpeaker(speaker);
        if (_calls.Find(l => l.Phone.Id == phone.Id) is { } call) DisconnectCall(call);
        await Manager.ForgetPhoneAsync(phone);
        await SearchAsync();
    }

    /// <summary>A phone has just been paired: use it, unless that would make it join a running call.</summary>
    public async Task UseNewAsync(DiscoveredPhone phone)
    {
        await SearchAsync(phone.Target);
        phone = Phones.FirstOrDefault(p => p.Target == phone.Target) ?? phone;
        if (Shown == Sides.Speaker ? _speakers.Count > 0 : _mics.Count > 0) return;
        RememberPhone(Shown, phone);
        await (Shown == Sides.Speaker ? ConnectSpeakerAsync(phone) : ConnectMicAsync(phone));
    }

    // ---- The mic side ----

    public bool MicOn => _mics.Any(m => m.State == LinkState.On);
    public bool MicConnecting => !MicOn && _mics.Count > 0;
    public int MicCount => _mics.Count;

    public MarkState MicState => MicConnecting ? MarkState.Connecting : !MicOn ? MarkState.Off
        : Talk.Muted ? MarkState.Muted : Talk.WaitingForKey ? MarkState.Waiting : MarkState.Live;

    /// <summary>What is wrong right now, or empty.</summary>
    public string MicProblem => _micProblem;
    private string _micProblem = "";
    public float MicPeak => MicOn && !Voice.Muted ? Voice.OutputPeak : 0;

    public async Task ToggleMicAsync()
    {
        if (_mics.Count > 0) foreach (var link in _mics.ToList()) DisconnectMic(link);
        else if (RememberedOrAsk(Sides.Mic) is { } phones) await Task.WhenAll(phones.Select(ConnectMicAsync));
    }

    /// <summary>Adds a phone to the mics, or moves it to this connection if it is one already.</summary>
    private Task ConnectMicAsync(DiscoveredPhone phone)
    {
        if (_mics.Find(l => l.Phone.Id == phone.Id) is { } old)
        {
            if (old.Phone.Target == phone.Target) return Task.CompletedTask;
            RemoveMic(old);
        }
        var link = new MicLink(phone);
        _mics.Add(link);
        return RunMicAsync(link);
    }

    /// <summary>
    /// Starts a phone's stream, replacing its running one. When reconnecting it keeps trying for about a minute
    /// and searches the network again, because a phone that changed network has a new address.
    /// </summary>
    private async Task RunMicAsync(MicLink link, bool reconnecting = false)
    {
        int id = ++link.Attempt;
        bool Replaced() => id != link.Attempt || !_mics.Contains(link);
        link.State = LinkState.Connecting;
        link.Problem = "";
        StopStream(link);
        Update();

        string? error = null;
        int[] retryDelays = reconnecting ? new[] { 2, 3, 5, 10, 15, 20 } : new[] { 0 };
        for (int attempt = 0; attempt < retryDelays.Length; attempt++)
        {
            if (reconnecting)
            {
                await Task.Delay(TimeSpan.FromSeconds(retryDelays[attempt]));
                if (Replaced()) return;
                if (!Settings.AutoReconnect) break;
            }
            try
            {
                if (attempt > 0 && link.Phone.Target.Contains(':'))
                {
                    var phones = await Manager.ScanPhonesAsync();
                    if (Replaced()) return;
                    link.Phone = phones.FirstOrDefault(p => p.Id == link.Phone.Id && p.IsOnline && p.ConnectionType != "USB") ?? link.Phone;
                    ShowPhones(phones);
                }
                error = await StartStreamAsync(link, Replaced);
            }
            catch (Exception ex)
            {
                Log.Write($"Mic: {ex}");
                error = ex.Message;
            }
            if (Replaced()) return; // cancelled or replaced, and already cleaned up by whoever did it
            if (error == null) break;
            StopStream(link);
        }

        var phone = link.Phone;
        if (error == null && (link.Stream != null || link.PcMic != null))
        {
            link.State = LinkState.On;
            link.Checks = 0;
            RememberTarget(phone);
            UpdateKeepAwake();
            _micProblem = "";
            _healthTimer.Start();
            Log.Write($"Connected to {phone.Name} ({phone.ConnectionType}) {link.Options}");
        }
        else
        {
            RemoveMic(link);
            AfterMicsChanged();
            Log.Write($"Not connected: {error}");
            Say(error ?? "Phone disconnected", true);
        }
        Update();
    }

    /// <summary>Starts streaming and waits for the first audio. Returns what went wrong, or null.</summary>
    private async Task<string?> StartStreamAsync(MicLink link, Func<bool> replaced)
    {
        var phone = link.Phone;
        if (phone.IsPc) return await StartPcMicAsync(link, replaced);
        if (Manager.ScrcpyPath is not { } scrcpy || !File.Exists(scrcpy)) return Tools.Missing;
        if (phone.Target.Contains(':') && !(await Manager.ConnectWirelessAsync(phone.Target)).ok) return $"Can't reach {phone.Name}";
        if (replaced()) return null;
        if (await VirtualMic.PrepareAsync() is { } missing && _calls.Count == 0) return missing; // the voice has another way out
        if (replaced()) return null; // cancelled before the stream was launched
        StopStrayStreams();

        string options = StreamOptionsFor(link);
        var start = new ProcessStartInfo
        {
            FileName = scrcpy,
            Arguments = $"-s {phone.Target} --no-video --no-window --verbosity=verbose {options}",
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        Tools.Prepare(start.Environment);

        var source = new MicSource { Level = Manager.TuningOf(phone.Id).MicLevel / 100f };
        link.Source = source;
        source.Configure(start.Environment);
        UpdateEcho(); // a new stream has a new delay

        var process = Process.Start(start);
        if (process == null) return "scrcpy didn't start";
        link.Stream = process;
        // Losing the cable ends scrcpy, which then goes through the normal reconnect path
        source.Failed += ex =>
        {
            Log.Write($"Sound path to the cable failed: {ex.Message}");
            try { process.Kill(true); } catch { }
        };
        _mixer.Add(source);
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => Post(() => MicLost(link, process));

        // Keep both pipes drained: a full log pipe would block scrcpy and freeze the audio
        string? lastError = null;
        void OnLog(object _, DataReceivedEventArgs e)
        {
            if (e.Data?.StartsWith("ERROR: ") == true) lastError = e.Data[7..];
            var gap = UnderflowLog().Match(e.Data ?? "");
            if (gap.Success) Interlocked.Add(ref link.GapMs, int.Parse(gap.Groups[1].Value) / 48);
        }
        process.OutputDataReceived += OnLog;
        process.ErrorDataReceived += OnLog;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var deadline = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < deadline && !source.Streaming.IsCompleted)
        {
            await Task.Delay(100);
            if (replaced()) return null; // the process object is already disposed
            if (process.HasExited) return lastError ?? source.Streaming.Exception?.InnerException?.Message ?? "scrcpy closed unexpectedly";
        }
        if (!source.Streaming.IsCompletedSuccessfully) return lastError ?? "No sound arrived from the phone";

        link.Options = options;
        return null;
    }

    private void DisconnectMic(MicLink link)
    {
        RemoveMic(link);
        AfterMicsChanged();
        Update();
    }

    private void RemoveMic(MicLink link)
    {
        _mics.Remove(link);
        link.Attempt++;
        StopStream(link);
    }

    /// <summary>Ends what only makes sense while a mic is on.</summary>
    private void AfterMicsChanged()
    {
        UpdateKeepAwake();
        _micProblem = "";
        if (_mics.Count > 0) return;
        _monitor.Stop();
        _ = StopRecordingAsync();
        if (_speakers.Count == 0 && _calls.Count == 0) _healthTimer.Stop();
    }

    private void StopStream(MicLink link)
    {
        if (link.Stream is { } stream)
        {
            link.Stream = null;
            try { if (!stream.HasExited) stream.Kill(true); }
            catch { }
            stream.Dispose();
        }
        if (link.PcMic is { } own)
        {
            link.PcMic = null;
            Task.Run(own.Dispose);
        }
        if (link.Source is not { } source) return;
        link.Source = null;
        _mixer.Remove(source);
        var echo = source.Echo;
        source.Echo = null;
        UpdateEcho();
        echo?.Dispose();
    }

    /// <summary>Ends streams left over from a crash, so Android's mic is never locked by a duplicate.</summary>
    private void StopStrayStreams()
    {
        var ours = _mics.Select(l => l.Stream).OfType<Process>().Select(p => { try { return p.Id; } catch { return 0; } }).ToHashSet();
        foreach (var stray in Process.GetProcessesByName("scrcpy"))
        {
            try { if (!ours.Contains(stray.Id)) stray.Kill(true); stray.Dispose(); } catch { }
        }
    }

    // scrcpy reports once a second how many samples it had to replace with silence
    [GeneratedRegex(@"underflow=(\d+)")] private static partial Regex UnderflowLog();

    private async void MicLost(MicLink link, object stream)
    {
        // While connecting, StartStreamAsync notices the exit itself
        if (stream != link.Stream && stream != link.PcMic || link.State != LinkState.On || !_mics.Contains(link)) return;
        Log.Write($"Connection to {link.Phone.Name} lost");
        if (Settings.AutoReconnect) await RunMicAsync(link, reconnecting: true);
        else
        {
            DisconnectMic(link);
            Say($"{link.Phone.Name} disconnected", true);
        }
    }

    // ---- Health, every five seconds ----

    private async Task CheckBatteriesAsync()
    {
        var phones = _mics.Select(l => l.Phone).Concat(_speakers.Select(l => l.Phone)).Concat(_calls.Select(l => l.Phone)).Where(p => !p.IsPc).DistinctBy(p => p.Id).ToList();
        foreach (var phone in phones)
        {
            _batteries.TryGetValue(phone.Id, out var known);
            if (known.askedAt != 0 && Environment.TickCount64 - known.askedAt < 60_000) continue;
            _batteries[phone.Id] = known with { askedAt = Environment.TickCount64 };
            if (await Manager.GetBatteryAsync(phone.Target) is not { } now) continue;
            bool low = now is (<= 15, false);
            if (low && !known.warned) Desktop.Notify($"{phone.Name} is at {now.percent}%");
            _batteries[phone.Id] = (now.percent, now.charging, Environment.TickCount64, low || known.warned && !now.charging);
        }
    }

    private async void HealthTimer_Tick(object? sender, EventArgs e)
    {
        CheckSpeakers();
        CheckCalls();
        if (MicOn && VoiceCatalog.Get(Settings.VoiceEffect).IsPerson && Voice.UsualPitch is var pitch && Math.Abs(pitch - Settings.UsualPitch) > 2)
        {
            Settings.UsualPitch = pitch;
            SaveSoon();
        }
        await CheckBatteriesAsync();
        MicLink? weak = null;
        foreach (var link in _mics.Where(l => l.State == LinkState.On).ToList())
        {
            int gapMs = Interlocked.Exchange(ref link.GapMs, 0);
            if (link.Checks++ == 0) gapMs = 0; // filling the buffer at the start counts as a gap
            link.Problem = gapMs >= GapLimitMs ? "Cutting out" : "";
            if (gapMs < GapLimitMs) continue;
            weak = link;
            if (Settings.BufferMs != 0 || AutoDelays.FirstOrDefault(d => d > DelayFor(link)) is not (> 0 and int longer)) continue;
            Log.Write($"{link.Phone.Name}: {gapMs} ms of audio missing in {HealthSeconds} s, delay raised to {longer} ms");
            Manager.TuningOf(link.Phone.Id).MicDelay[link.Phone.ConnectionType] = longer; // start with it next time
            Manager.SaveSettings();
            _ = RunMicAsync(link);
        }
        if (!MicOn)
        {
            Update();
            return;
        }

        var (pc, calls) = await Task.Run(() => (VirtualMic.HearsPc, VirtualMic.HearsCalls));
        if (pc || calls)
        {
            _micProblem = pc ? "Callers hear your PC. Pick another sound output" : "Callers hear themselves. Change the call output";
            if (!_cableWarned)
            {
                _cableWarned = true;
                Log.Write(pc ? "PC sound goes into the cable" : "Call sound goes into the cable");
                Desktop.Notify(pc ? "Callers hear your PC, even while muted. Plug in your headphones or pick another output."
                    : "Callers hear themselves. In Windows' sound settings, pick another default device for communications.");
            }
        }
        else
        {
            _cableWarned = false;
            _micProblem = weak == null ? "" : _mics.Count > 1 ? $"{weak.Phone.Name} is cutting out" : "Cutting out";
        }
        Update();
    }

    /// <summary>One for each phone that is reached without a cable, whatever it is used for.</summary>
    private void UpdateKeepAwake()
    {
        bool keepAwake = Settings.KeepWifiAwake;
        var wanted = _mics.Select(l => l.Phone).Concat(_speakers.Select(l => l.Phone)).Concat(_calls.Select(l => l.Phone))
            .Where(p => p.Target.Contains(':')).Select(p => p.Target.Split(':')[0]).ToHashSet();
        foreach (var (host, running) in _keepAwake.ToList())
        {
            if (wanted.Contains(host) && running.KeepsAwake == keepAwake) continue;
            running.Dispose();
            _keepAwake.Remove(host);
        }
        foreach (string host in wanted) if (!_keepAwake.ContainsKey(host)) _keepAwake[host] = new WifiKeepAwake(host, keepAwake);
    }

    /// <summary>"Strong Wi-Fi", or just the kind of connection while it can't be judged.</summary>
    private string LinkQuality(DiscoveredPhone phone) =>
        !_keepAwake.TryGetValue(phone.Target.Split(':')[0], out var pings) ? phone.ConnectionType : pings.TypicalReplyMs switch
        {
            null => phone.ConnectionType,
            <= 30 => $"Strong {phone.ConnectionType}",
            <= 100 => $"Fair {phone.ConnectionType}",
            _ => $"Weak {phone.ConnectionType}"
        };

    // ---- Mute, record, listen ----

    public void ToggleMute()
    {
        Talk.Muted = !Talk.Muted;
        if (Settings.MuteSound)
        {
            if (_pcOutput.IsMuted && SpeakerOn) _hub.Play(MuteSound.Samples(Talk.Muted));
            else MuteSound.Play(Talk.Muted);
        }
        Update();
    }

    public DateTime? RecordingSince => _recorder?.StartedUtc;

    public async Task ToggleRecordingAsync()
    {
        if (_recorder != null) await StopRecordingAsync();
        else if (MicOn)
        {
            try
            {
                _recorder = new MicRecorder();
                if (Settings.KeepOriginal)
                {
                    _originalRecorder = new MicRecorder("Mic original");
                    Voice.InputTap = _originalRecorder.Add;
                }
                Voice.OutputTap = _recorder.Add;
            }
            catch (Exception ex) { Say($"Can't record: {ex.Message}", true); }
            Update();
        }
    }

    private async Task StopRecordingAsync()
    {
        if (_recorder is not { } recorder) return;
        var original = _originalRecorder;
        Voice.OutputTap = Voice.InputTap = null;
        _recorder = _originalRecorder = null;
        Update();
        if (original != null) await original.FinishAsync();
        Say($"Saved {Path.GetFileName(await recorder.FinishAsync())}");
    }

    public bool Listening => _monitor.IsRunning;

    public void ToggleListening()
    {
        if (_monitor.IsRunning) _monitor.Stop();
        else if (_pcOutput.IsMuted) Say("Your PC is silent while the phone plays its sound", true);
        else if (_monitor.Start() is (false, var problem)) Say(problem, true);
        Update();
    }

    // ---- Settings ----

    public void SaveSoon()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    /// <summary>Puts changed settings to work and keeps them.</summary>
    public void SettingsChanged()
    {
        SaveSoon();
        ApplySettings();
        Update();
    }

    private void ApplySettings()
    {
        var s = Settings;
        Voice.NoiseRemoval = s.NoiseRemoval;
        Voice.Volume = s.Volume / 100f;
        Voice.PitchShift = s.VoicePitch;
        Voice.Effect = VoiceCatalog.Get(s.VoiceEffect).Effect;
        if (Talk.PushToTalkKey != s.PushToTalkKey) Talk.PushToTalkKey = s.PushToTalkKey;
        Voice.GateLevel = s.NoiseGateLevel;
        Voice.BoostDb = s.BoostDb;
        _mixer.FollowVoice = s.FollowVoice;
        ApplySpeakerSettings();
        UpdateKeepAwake();
        if (_mics.Count == 0) return; // otherwise some settings need a new stream
        _applyTimer.Stop();
        _applyTimer.Start();
    }

    private async void ApplyTimer_Tick(object? sender, EventArgs e)
    {
        if (_mics.Any(l => l.State == LinkState.Connecting)) return; // look again on the next tick, once this attempt has finished
        _applyTimer.Stop();
        await Task.WhenAll(_mics.Where(l => StreamOptionsFor(l) != l.Options).ToList().Select(l => RunMicAsync(l)));
    }

    private string StreamOptionsFor(MicLink link)
    {
        if (link.Phone.IsPc) return $"PC mic {Settings.PcMic}";
        string codec = Settings.HdRawAudio ? "--audio-codec=raw" : "--audio-codec=opus --audio-bit-rate=192K";
        // The call mode's noise removal and automatic volume leave marks that a changed voice makes worse
        string source = Settings.VoicePreset == "mic-voice-communication" && VoiceCatalog.Get(Settings.VoiceEffect).IsPerson
            ? "mic-voice-recognition" : Settings.VoicePreset;
        // The only kind that stays the real microphone on a phone whose apps get the finished voice
        if (_calls.Any(l => l.Phone.Id == link.Phone.Id)) source = "mic-unprocessed";
        return $"--audio-source={source} {codec} --audio-buffer={DelayFor(link)}";
    }

    private int DelayFor(MicLink link) => Settings.BufferMs > 0 ? Settings.BufferMs
        : Math.Max(Manager.TuningOf(link.Phone.Id).MicDelay.GetValueOrDefault(link.Phone.ConnectionType),
            link.Phone.ConnectionType switch { "Wi-Fi" => 300, "USB" => 50, _ => 150 });

    /// <summary>Everything but the phones, the window and the look goes back to how it came.</summary>
    public void ResetSettings()
    {
        var fresh = new AppSettings();
        var s = Settings;
        s.VoicePreset = fresh.VoicePreset;
        s.NoiseRemoval = fresh.NoiseRemoval;
        s.VoiceEffect = fresh.VoiceEffect;
        s.VoicePitch = fresh.VoicePitch;
        s.Volume = fresh.Volume;
        s.PushToTalkKey = fresh.PushToTalkKey;
        s.MuteSound = fresh.MuteSound;
        s.FollowVoice = fresh.FollowVoice;
        s.NoiseGateLevel = fresh.NoiseGateLevel;
        s.BoostDb = fresh.BoostDb;
        s.KeepOriginal = fresh.KeepOriginal;
        s.BufferMs = fresh.BufferMs;
        s.PcMic = fresh.PcMic;
        s.HdRawAudio = fresh.HdRawAudio;
        s.KeepWifiAwake = fresh.KeepWifiAwake;
        s.CompactOnTop = fresh.CompactOnTop;
        s.StartWith = fresh.StartWith;
        s.SoundMode = fresh.SoundMode;
        s.PhoneOnly = fresh.PhoneOnly;
        s.SpeakerDelayMs = fresh.SpeakerDelayMs;
        s.RemoveEcho = fresh.RemoveEcho;
        s.VolumeKeys = fresh.VolumeKeys;
        s.AutoReconnect = fresh.AutoReconnect;
        s.MinimizeToTrayOnClose = fresh.MinimizeToTrayOnClose;
        if (s.SoundFrom.Length > 0) _ = PlayFromAsync("");
        foreach (var tuning in s.Tuning.Values) tuning.MicDelay.Clear();
        try { StartupEntry.IsEnabled = false; } catch (Exception ex) { Log.Write(ex.Message); }
        Manager.SaveSettings();
        SettingsChanged();
    }
}
