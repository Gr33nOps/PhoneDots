namespace PhoneDots;

/// <summary>One phone whose apps use the PC's voice as their microphone.</summary>
public sealed class CallLink(DiscoveredPhone phone)
{
    public DiscoveredPhone Phone = phone;
    public LinkState State = LinkState.Connecting;
    public int Attempt;
    public PhoneSpeaker? Speaker;
    public CallPlayer? Player;
    public int GapsSeen;
    public string Problem = "";
}

/// <summary>The call side: the finished voice as the microphone of other phones, and this PC's own mic.</summary>
public sealed partial class Engine
{
    private readonly CallHub _callHub = new();
    private readonly List<CallLink> _calls = new();

    /// <summary>This PC, which can be a mic like a phone. It is kept out of <see cref="Phones"/>, because nothing else fits it.</summary>
    public DiscoveredPhone Pc { get; } = new() { Id = "pc", Target = "pc", Name = "This PC", ConnectionType = "PC", IsOnline = true };

    public async Task SwitchCallAsync(DiscoveredPhone phone)
    {
        if (_calls.Find(l => l.Phone.Target == phone.Target) is { } running)
        {
            DisconnectCall(running);
            return;
        }
        if (_calls.Find(l => l.Phone.Id == phone.Id) is { } old) RemoveCall(old); // over USB before, now over Wi-Fi
        var link = new CallLink(phone);
        _calls.Add(link);
        AfterCallsChanged();
        await RunCallAsync(link);
    }

    /// <summary>Reconnecting works like it does for the mics. Meanwhile the phone's apps hear silence for a while.</summary>
    private async Task RunCallAsync(CallLink link, bool reconnecting = false)
    {
        int id = ++link.Attempt;
        bool Replaced() => id != link.Attempt || !_calls.Contains(link);
        link.State = LinkState.Connecting;
        link.Problem = "";
        StopCallLink(link);
        Update();

        string? error = null;
        int[] waits = reconnecting ? new[] { 0, 1, 2, 4, 8, 15, 20 } : new[] { 0 };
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
                if (attempt > 1 && link.Phone.Target.Contains(':'))
                {
                    var phones = await Manager.ScanPhonesAsync();
                    if (Replaced()) return;
                    link.Phone = phones.FirstOrDefault(p => p.Id == link.Phone.Id && p.IsOnline && p.ConnectionType != "USB") ?? link.Phone;
                    ShowPhones(phones);
                }
                error = await StartCallAsync(link, Replaced);
            }
            catch (Exception ex)
            {
                Log.Write($"Calls: {ex}");
                error = ex.Message;
            }
            if (Replaced()) return;
            if (error == null) break;
            StopCallLink(link);
        }

        if (error == null && link.Speaker is { } speaker)
        {
            link.State = LinkState.On;
            link.GapsSeen = speaker.Latest?.Gaps ?? 0;
            RememberTarget(link.Phone);
            _healthTimer.Start();
            Log.Write($"Voice goes to {link.Phone.Name} ({link.Phone.ConnectionType}, {(speaker.IsDirect ? "direct" : "through adb")})");
            ApplyCallSound(link);
        }
        else
        {
            RemoveCall(link);
            Log.Write($"Voice doesn't reach {link.Phone.Name}: {error}");
            Say(error ?? "Phone disconnected", true);
        }
        AfterCallsChanged();
        Update();
    }

    private async Task<string?> StartCallAsync(CallLink link, Func<bool> replaced)
    {
        var phone = link.Phone;
        if (phone.Target.Contains(':') && !(await Manager.ConnectWirelessAsync(phone.Target)).ok) return $"Can't reach {phone.Name}";
        if (replaced()) return "Cancelled";
        var speaker = new PhoneSpeaker(Manager, forCalls: true);
        link.Speaker = speaker;
        speaker.Failed += reason => Post(() => CallLost(link, speaker, reason));
        speaker.Reported += _ => Post(() => { if (speaker == link.Speaker) UpdatePhoneRows(); });
        speaker.CallSoundFailed += reason => Post(() => { if (speaker == link.Speaker) { Log.Write($"Call sound: {reason}"); Say("This phone keeps its call sound", true); SetCallOnPc(link.Phone, false); } });
        return await speaker.StartAsync(phone.Target, 0, _callHub);
    }

    private async void CallLost(CallLink link, PhoneSpeaker speaker, string reason)
    {
        if (speaker != link.Speaker || link.State != LinkState.On || !_calls.Contains(link)) return;
        Log.Write($"Voice to {link.Phone.Name} lost: {reason}");
        if (Settings.AutoReconnect) await RunCallAsync(link, reconnecting: true);
        else
        {
            DisconnectCall(link);
            Say(reason, true);
        }
    }

    private void DisconnectCall(CallLink link)
    {
        RemoveCall(link);
        AfterCallsChanged();
        Update();
    }

    private void RemoveCall(CallLink link)
    {
        _calls.Remove(link);
        link.Attempt++;
        StopCallLink(link, goodbye: true);
    }

    private void StopCallLink(CallLink link, bool goodbye = false)
    {
        link.Player?.Dispose();
        link.Player = null;
        UpdateEcho();
        if (link.Speaker is not { } speaker) return;
        link.Speaker = null;
        _ = Task.Run(() =>
        {
            _callHub.Remove(speaker);
            if (goodbye) speaker.Goodbye();
            speaker.Dispose();
        });
    }

    private void AfterCallsChanged()
    {
        UpdateKeepAwake();
        // A phone that is the mic as well needs another kind of mic stream, see StreamOptionsFor
        if (_mics.Any(l => l.State == LinkState.On && StreamOptionsFor(l) != l.Options)) _applyTimer.Start();
        if (_calls.Count == 0 && _mics.Count == 0 && _speakers.Count == 0) _healthTimer.Stop();
    }

    // ---- The sound of the phone's apps ----

    public void SetCallOnPc(DiscoveredPhone phone, bool onPc)
    {
        if (phone.CallOnPc == onPc) return;
        Manager.TuningOf(phone.Id).CallOnPc = phone.CallOnPc = onPc;
        Manager.SaveSettings();
        if (_calls.Find(l => l.Phone.Id == phone.Id && l.State == LinkState.On) is { } link) ApplyCallSound(link);
        Update();
    }

    private void ApplyCallSound(CallLink link)
    {
        if (link.Speaker is not { } speaker) return;
        bool wanted = Manager.TuningOf(link.Phone.Id).CallOnPc;
        // Otherwise the PC's sound would go to the phone and straight back
        if (wanted && _speakers.Find(l => l.Phone.Id == link.Phone.Id) is { } both) DisconnectSpeaker(both);
        if (wanted == (link.Player != null)) return;
        if (wanted)
        {
            var player = link.Player = new CallPlayer(link.Phone.Target.Contains(':'), CallSoundPlayed);
            speaker.CallSound = player.Add;
        }
        else
        {
            speaker.CallSound = null;
            link.Player?.Dispose();
            link.Player = null;
        }
        speaker.HearCalls(wanted);
        RenewEcho();
    }

    private volatile EchoRemover[] _callEchoes = Array.Empty<EchoRemover>();
    private void CallSoundPlayed(float[] stereo) { foreach (var echo in _callEchoes) echo.Played(stereo); }

    private void CheckCalls()
    {
        foreach (var link in _calls.Where(l => l.State == LinkState.On))
        {
            if (link.Speaker?.Latest is not { } report) continue;
            int gaps = report.Gaps - link.GapsSeen;
            link.GapsSeen = report.Gaps;
            link.Problem = gaps >= 2 ? "Wi-Fi is busy" : "";
        }
    }

    // ---- This PC's own mic ----

    private async Task<string?> StartPcMicAsync(MicLink link, Func<bool> replaced)
    {
        // Its voice also goes into the cable if there is one, but Windows' own choice of mic stays as it is
        await VirtualMic.PrepareAsync(makeDefault: false);
        if (replaced()) return null;
        var source = new MicSource(ownPhone: false) { Level = Manager.TuningOf(Pc.Id).MicLevel / 100f };
        link.Source = source;
        UpdateEcho();
        string? error = null;
        PcMic? mic = null;
        mic = new PcMic(Settings.PcMic, source.Push, ex =>
        {
            Log.Write($"PC mic: {ex.Message}");
            error = ex is IOException ? ex.Message : "The PC's microphone can't be opened";
            Post(() => { if (link.PcMic == mic) MicLost(link, mic!); });
        });
        link.PcMic = mic;
        source.Failed += ex =>
        {
            Log.Write($"Sound path to the cable failed: {ex.Message}");
            Post(() => { if (link.PcMic == mic) MicLost(link, mic); });
        };
        _mixer.Add(source);
        for (int i = 0; i < 50 && !source.Streaming.IsCompleted && error == null; i++)
        {
            await Task.Delay(100);
            if (replaced()) return null;
        }
        if (error != null) return error;
        if (!source.Streaming.IsCompletedSuccessfully) return "No sound arrived from the PC's microphone";
        link.Options = StreamOptionsFor(link);
        return null;
    }
}
