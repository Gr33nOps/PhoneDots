using System.Diagnostics;

namespace PhoneDots;

/// <summary>One phone used as a microphone.</summary>
public sealed class MicLink(DiscoveredPhone phone)
{
    public DiscoveredPhone Phone = phone;
    public LinkState State = LinkState.Connecting;
    public int Attempt; // changes whenever a connection attempt starts or is cancelled
    public Process? Stream;
    public MicSource? Source;
    public string Options = ""; // what the running stream was started with
    public int AutoDelay;       // raised by Auto when the connection is weak; 0 = not raised
    public int GapMs;           // audio missing since the last check, counted by scrcpy
    public int Checks;
    public string Problem = "";
}

/// <summary>One phone used as a speaker.</summary>
public sealed class SpeakerLink(DiscoveredPhone phone)
{
    public DiscoveredPhone Phone = phone;
    public LinkState State = LinkState.Connecting;
    public int Attempt;
    public PhoneSpeaker? Speaker;
    public int GapsSeen;
    public int Volume;
    public long VolumeSetAt; // until the phone has caught up, its reports still show the old volume
    public string Problem = "";
}
