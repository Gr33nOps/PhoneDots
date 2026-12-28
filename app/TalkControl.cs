using System;
using System.Threading;

namespace PhoneDots;

/// <summary>Decides when the mic is silent: the mute button, plus push-to-talk when a key is chosen.</summary>
public sealed class TalkControl : IDisposable
{
    private const int ReleaseDelayMs = 200; // so the end of the last word isn't cut

    private readonly VoiceProcessor _voice;
    private readonly System.Threading.Timer _timer;
    private volatile bool _muted;
    private volatile int _key;
    private long _lastHeld = long.MinValue / 2;

    public TalkControl(VoiceProcessor voice)
    {
        _voice = voice;
        _timer = new System.Threading.Timer(_ => Update(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>The mic went silent or live. Raised on a background thread.</summary>
    public event Action? Changed;

    public bool Muted
    {
        get => _muted;
        set { _muted = value; Update(); }
    }

    /// <summary>Windows' number for the key (Linux translates it), or 0 for an always-open mic.</summary>
    public int PushToTalkKey
    {
        get => _key;
        set
        {
            _key = value;
            int period = value == 0 ? Timeout.Infinite : 15;
            Keys.Watch(value);
            _timer.Change(period, period);
            Update();
        }
    }

    /// <summary>True when only the push-to-talk key is keeping the mic silent.</summary>
    public bool WaitingForKey => !_muted && _voice.Muted;

    private void Update()
    {
        int key = _key;
        if (key != 0 && Keys.IsDown(key)) _lastHeld = Environment.TickCount64;
        bool silent = _muted || (key != 0 && Environment.TickCount64 - _lastHeld > ReleaseDelayMs);
        if (silent == _voice.Muted) return;
        _voice.Muted = silent;
        Changed?.Invoke();
    }

    public void Dispose() => _timer.Dispose();
}
