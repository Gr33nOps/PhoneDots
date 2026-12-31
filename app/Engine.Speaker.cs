namespace PhoneDots;

/// <summary>The speaker side: the PC's sound on the phones.</summary>
public sealed partial class Engine
{
    private readonly SpeakerHub _hub = new();
    private readonly List<SpeakerLink> _speakers = new();
    private readonly PcOutput _pcOutput;
    private MicRecorder? _speakerRecorder;
    private uint _soundFromId;
    private bool _volumeKeysTaken;
    private long _lastHeard;
    private int _speakerDelay;

    public bool SpeakerOn => _speakers.Any(l => l.State == LinkState.On);
    public bool SpeakerConnecting => !SpeakerOn && _speakers.Count > 0;
    public bool SpeakerMuted { get; private set; }
    public string SpeakerProblem { get; private set; } = "";
    public float SpeakerPeak => SpeakerOn && !SpeakerMuted ? _hub.Peak : 0;
    public MarkState SpeakerState => SpeakerConnecting ? MarkState.Connecting : !SpeakerOn ? MarkState.Off : SpeakerMuted ? MarkState.Muted : MarkState.Live;

    /// <summary>False while the PC has been silent for a few seconds.</summary>
    public bool Playing => Environment.TickCount64 - _lastHeard < 2500;

    /// <summary>The phone's volume; with several phones the loudest one's.</summary>
    public int SpeakerVolume { get; private set; }

    public async Task ToggleSpeakerAsync()
    {
        if (_speakers.Count > 0) foreach (var link in _speakers.ToList()) DisconnectSpeaker(link);
        else if (RememberedOrAsk(Sides.Speaker) is { } phones) await Task.WhenAll(phones.Select(ConnectSpeakerAsync));
    }

    // ---- Connecting ----

    /// <summary>Adds a phone to the speakers, or moves it to this connection if it is one already.</summary>
    private Task ConnectSpeakerAsync(DiscoveredPhone phone)
    {
        if (_speakers.Find(l => l.Phone.Id == phone.Id) is { } old)
        {
            if (old.Phone.Target == phone.Target) return Task.CompletedTask;
            RemoveSpeaker(old);
        }
        var link = new SpeakerLink(phone);
        _speakers.Add(link);
        return RunSpeakerAsync(link);
    }

    /// <summary>Starts a phone's link, replacing its running one. Reconnecting works like it does for the mics.</summary>
    private async Task RunSpeakerAsync(SpeakerLink link, bool reconnecting = false)
    {
        int id = ++link.Attempt;
        bool Replaced() => id != link.Attempt || !_speakers.Contains(link);
        link.State = LinkState.Connecting;
        link.Problem = "";
        StopSpeakerLink(link);
        Update();

        string? error = null;
        int[] waits = reconnecting ? new[] { 1, 2, 4, 8, 15, 20 } : new[] { 0 };
        for (int attempt = 0; attempt < waits.Length; attempt++)
        {
            if (reconnecting)
            {
                await Task.Delay(TimeSpan.FromSeconds(waits[attempt]));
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
                error = await StartSpeakerAsync(link, Replaced);
            }
            catch (Exception ex)
            {
                Log.Write($"Speaker: {ex}");
                error = ex.Message;
            }
            if (Replaced()) return;
            if (error == null) break;
            StopSpeakerLink(link);
        }

        var phone = link.Phone;
        if (error == null && link.Speaker is { } speaker)
        {
            link.State = LinkState.On;
            RememberTarget(phone);
            RenewEcho(); // playing together with others changes the delay
            link.GapsSeen = speaker.Latest?.Gaps ?? 0;
            SpeakerProblem = "";
            ApplyPhoneOnly();
            UpdateKeepAwake();
            _healthTimer.Start();
            Log.Write($"Speaker on {phone.Name} ({phone.ConnectionType}, {(speaker.IsDirect ? "direct" : "through adb")})");
        }
        else
        {
            RemoveSpeaker(link);
            AfterSpeakersChanged();
            Log.Write($"Speaker not connected: {error}");
            Say(error ?? "Phone disconnected", true);
        }
        Update();
    }

    private async Task<string?> StartSpeakerAsync(SpeakerLink link, Func<bool> replaced)
    {
        var phone = link.Phone;
        if (_speakers.All(l => l.State != LinkState.On)) // otherwise it is being listened to already
        {
            _soundFromId = 0;
            if (Settings.SoundFrom.Length > 0)
            {
                uint? found = await Task.Run(() => PcSound.FindProgram(Settings.SoundFrom));
                if (found == null) return $"{Settings.SoundFrom} isn't open";
                _soundFromId = found.Value;
            }
            _hub.Listen(_soundFromId);
        }
        if (phone.Target.Contains(':') && !(await Manager.ConnectWirelessAsync(phone.Target)).ok) return $"Can't reach {phone.Name}";
        if (replaced()) return "Cancelled";

        var speaker = new PhoneSpeaker(Manager) { Part = Manager.TuningOf(phone.Id).Part };
        link.Speaker = speaker;
        UpdateKeepAwake(); // already helps while the connection is being made
        speaker.Failed += reason => Post(() => SpeakerLost(link, speaker, reason));
        speaker.Reported += report =>
        {
            _hub.KeepTogether();
            Post(() => ShowReport(link, speaker, report));
        };
        UpdateEcho();
        return await speaker.StartAsync(phone.Target, Settings.SpeakerDelayMs, _hub);
    }

    private async void SpeakerLost(SpeakerLink link, PhoneSpeaker? speaker, string reason)
    {
        if (speaker != link.Speaker || link.State != LinkState.On || !_speakers.Contains(link)) return;
        Log.Write($"Speaker lost: {reason}");
        if (Settings.AutoReconnect) await RunSpeakerAsync(link, reconnecting: true);
        else
        {
            DisconnectSpeaker(link);
            Say(reason, true);
        }
    }

    private void DisconnectSpeaker(SpeakerLink link)
    {
        RemoveSpeaker(link);
        AfterSpeakersChanged();
        Update();
    }

    private void RemoveSpeaker(SpeakerLink link)
    {
        _speakers.Remove(link);
        link.Attempt++;
        StopSpeakerLink(link);
    }

    private void AfterSpeakersChanged()
    {
        UpdateKeepAwake();
        ApplyPhoneOnly();
        SpeakerProblem = "";
        RenewEcho();
        if (_speakers.Count > 0) return;
        _ = StopSpeakerRecordingAsync();
        if (_mics.Count == 0 && _calls.Count == 0) _healthTimer.Stop();
    }

    private void StopSpeakerLink(SpeakerLink link)
    {
        if (link.Speaker is not { } speaker) return;
        link.Speaker = null;
        _ = Task.Run(() =>
        {
            _hub.Remove(speaker);
            speaker.Dispose(); // waits for the phone's program to end
        });
        UpdateEcho();
    }

    // ---- What the running links depend on ----

    /// <summary>
    /// Every mic gets its own echo removal, because each phone hears the speakers with a different delay.
    /// Called on every change that matters to it: links, recording, echo setting.
    /// </summary>
    private void UpdateEcho()
    {
        // The canceller follows one sound. What the phones play is the usual one, a call heard on the PC the other.
        bool phonesPlay = _speakers.Any(l => l.Speaker != null), callHere = !phonesPlay && _calls.Any(l => l.Player != null);
        bool wanted = (phonesPlay || callHere) && Settings.RemoveEcho;
        var removers = new List<EchoRemover>();
        foreach (var source in _mics.Select(l => l.Source).OfType<MicSource>())
        {
            if (wanted && source.Echo == null)
            {
                try { source.Echo = new EchoRemover(); }
                catch (Exception ex) { Log.Write($"No echo removal: {ex.Message}"); }
            }
            else if (!wanted && source.Echo is { } old)
            {
                source.Echo = null;
                old.Dispose();
            }
            if (source.Echo is { } echo) removers.Add(echo);
        }
        var recorder = _speakerRecorder;
        var all = removers.ToArray();
        _callEchoes = callHere ? all : Array.Empty<EchoRemover>();
        _hub.Tap = all.Length == 0 && recorder == null ? null : piece =>
        {
            foreach (var echo in all) echo.Played(piece);
            recorder?.Add(piece);
        };
    }

    /// <summary>Forgets the delay that was found, for when it has certainly changed.</summary>
    private void RenewEcho()
    {
        foreach (var source in _mics.Select(l => l.Source).OfType<MicSource>())
        {
            var old = source.Echo;
            source.Echo = null;
            old?.Dispose();
        }
        UpdateEcho();
    }

    private void ApplyPhoneOnly()
    {
        bool only = SpeakerOn && Settings.PhoneOnly;
        // During a reconnect the PC stays silent, so a call or a film doesn't suddenly play out loud
        if (only) _pcOutput.Mute();
        else if (!SpeakerConnecting) _pcOutput.Restore();

        bool keys = only && Settings.VolumeKeys;
        if (keys == _volumeKeysTaken) return;
        _volumeKeysTaken = keys;
        foreach (var key in new[] { Hotkey.VolumeUp, Hotkey.VolumeDown, Hotkey.VolumeMute })
        {
            if (keys) _hotkeys.Take(key);
            else _hotkeys.Release(key);
        }
    }

    private void HandleHotkey(Hotkey key)
    {
        if (key == Hotkey.MuteMic) ToggleMute();
        else if (key is Hotkey.MuteSpeaker or Hotkey.VolumeMute) ToggleSpeakerMute();
        else
        {
            if (SpeakerMuted && key == Hotkey.VolumeUp) ToggleSpeakerMute();
            SetSpeakerVolume(Math.Clamp(SpeakerVolume + (key == Hotkey.VolumeUp ? 7 : -7), 0, 100));
            Update();
        }
    }

    public void ToggleSpeakerMute()
    {
        SpeakerMuted = !SpeakerMuted;
        _hub.Muted = SpeakerMuted;
        Update();
    }

    // ---- Volume: the phone's own, so its buttons and the slider always agree ----

    /// <summary>With several phones the others keep their distance to the loudest one.</summary>
    public void SetSpeakerVolume(int percent)
    {
        var on = _speakers.Where(l => l.State == LinkState.On).ToList();
        if (on.Count == 0) return;
        SpeakerVolume = percent;
        int loudest = on.Max(l => l.Volume);
        foreach (var link in on) SetVolume(link, loudest == 0 ? percent : (int)Math.Round((double)link.Volume * percent / loudest));
    }

    public void SetSpeakerVolume(DiscoveredPhone phone, int percent)
    {
        if (_speakers.Find(l => l.Phone.Target == phone.Target && l.State == LinkState.On) is { } link && link.Volume != percent) SetVolume(link, percent);
    }

    private static void SetVolume(SpeakerLink link, int percent)
    {
        link.Volume = percent;
        link.VolumeSetAt = Environment.TickCount64;
        link.Speaker?.SetVolume(percent);
    }

    private void ShowReport(SpeakerLink link, PhoneSpeaker speaker, SpeakerReport report)
    {
        if (speaker != link.Speaker) return;
        bool wasPlaying = Playing;
        int before = SpeakerVolume;
        if (report.Volume >= 0 && Environment.TickCount64 - link.VolumeSetAt > 1500) link.Volume = report.Volume;
        var on = _speakers.Where(l => l.State == LinkState.On).ToList();
        if (on.Count > 0 && on.All(l => Environment.TickCount64 - l.VolumeSetAt > 1500)) SpeakerVolume = on.Max(l => l.Volume);
        if (_hub.Peak > 0.0005f) _lastHeard = Environment.TickCount64;
        if (wasPlaying != Playing || before != SpeakerVolume) Update();
        else UpdatePhoneRows();
    }

    public void SetPart(DiscoveredPhone phone, SpeakerPart part)
    {
        Manager.TuningOf(phone.Id).Part = phone.Part = part;
        if (_speakers.Find(l => l.Phone.Id == phone.Id)?.Speaker is { } speaker) speaker.Part = part;
        Manager.SaveSettings();
    }

    private void CheckSpeakers()
    {
        if (!SpeakerOn) return;
        if (Settings.PhoneOnly) _pcOutput.Mute(); // follows a newly plugged in headset

        SpeakerLink? troubled = null;
        foreach (var link in _speakers.Where(l => l.State == LinkState.On))
        {
            if (link.Speaker?.Latest is not { } report) continue;
            int gaps = report.Gaps - link.GapsSeen;
            link.GapsSeen = report.Gaps;
            link.Problem = report.Volume == 0 ? "The phone's volume is at 0" : gaps >= 2 ? "Wi-Fi is busy" : "";
            if (link.Problem.Length > 0) troubled = link;
        }
        SpeakerProblem = troubled == null ? "" : _speakers.Count > 1 ? $"{troubled.Phone.Name}: {troubled.Problem}" : troubled.Problem;

        uint listening = _soundFromId;
        if (listening == 0) return;
        string name = Settings.SoundFrom; // the chosen program may have been closed and opened again
        Task.Run(() =>
        {
            if (PcSound.IsOpen(listening) || PcSound.FindProgram(name) is not { } id) return;
            Post(() =>
            {
                if (_soundFromId == 0 || !SpeakerOn) return;
                _soundFromId = id;
                _hub.Listen(id);
            });
        });
    }

    // ---- Test, record, sound ----

    public void TestSpeaker()
    {
        if (SpeakerOn && !SpeakerMuted) _hub.Play(MuteSound.Chime());
    }

    public DateTime? SpeakerRecordingSince => _speakerRecorder?.StartedUtc;

    public async Task ToggleSpeakerRecordingAsync()
    {
        if (_speakerRecorder != null) await StopSpeakerRecordingAsync();
        else if (SpeakerOn)
        {
            try { _speakerRecorder = new MicRecorder("PC sound", 2); }
            catch (Exception ex) { Say($"Can't record: {ex.Message}", true); }
            UpdateEcho();
            Update();
        }
    }

    private async Task StopSpeakerRecordingAsync()
    {
        if (_speakerRecorder is not { } recorder) return;
        _speakerRecorder = null;
        UpdateEcho();
        Update();
        Say($"Saved {Path.GetFileName(await recorder.FinishAsync())}");
    }

    /// <summary>Plays one program only, or everything if the name is empty.</summary>
    public async Task PlayFromAsync(string name)
    {
        Settings.SoundFrom = name;
        Manager.SaveSettings();
        Update();
        if (!SpeakerOn) return;
        uint? id = name.Length == 0 ? 0 : await Task.Run(() => PcSound.FindProgram(name));
        if (name != Settings.SoundFrom || id == null) return;
        _soundFromId = id.Value;
        await Task.Run(() => _hub.Listen(id.Value));
    }

    private void ApplySpeakerSettings()
    {
        _hub.Mode = Settings.SoundMode;
        if (_speakerDelay != Settings.SpeakerDelayMs)
            foreach (var link in _speakers.Where(l => l.State == LinkState.On)) link.Speaker?.SetDelay(Settings.SpeakerDelayMs);
        _speakerDelay = Settings.SpeakerDelayMs;
        UpdateEcho();
        ApplyPhoneOnly();
    }
}
