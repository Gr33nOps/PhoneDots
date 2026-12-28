using Avalonia.Threading;
using NAudio.CoreAudioApi;

namespace PhoneDots;

/// <summary>
/// Silences the PC's own speakers or headphones while the phone plays instead, and gives the sound back afterwards.
/// What was muted is kept in the settings, so it is undone at the next start if the app didn't get to close properly.
/// </summary>
public sealed class PcOutput
{
    private readonly PhoneManager _phones;

    private readonly DispatcherTimer _waiting = new() { Interval = TimeSpan.FromSeconds(3) };

    public PcOutput(PhoneManager phones)
    {
        _phones = phones;
        _waiting.Tick += (_, _) => UnmuteReturned();
        _waiting.IsEnabled = phones.Settings.UnmuteLater.Count > 0;
    }

    public bool IsMuted => _phones.Settings.MutedOutputs.Count > 0;

    /// <summary>Mutes whatever Windows plays through now. Calling it again follows a change of output.</summary>
    public void Mute()
    {
        var muted = _phones.Settings.MutedOutputs;
        try
        {
            using var devices = new MMDeviceEnumerator();
            var current = new List<string>();
            bool changed = false;
            foreach (var role in new[] { Role.Multimedia, Role.Communications })
            {
                if (!devices.HasDefaultAudioEndpoint(DataFlow.Render, role)) continue;
                using var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, role);
                if (current.Contains(device.ID)) continue;
                current.Add(device.ID);
                if (_phones.Settings.UnmuteLater.Remove(device.ID)) // back again, and still muted by this app
                {
                    muted.Add(device.ID);
                    changed = true;
                }
                // Already handled (and perhaps unmuted by hand since), muted by the user, or the way to the mic
                if (muted.Contains(device.ID) || device.AudioEndpointVolume.Mute || device.FriendlyName.Contains("VB-Audio")) continue;
                device.AudioEndpointVolume.Mute = true;
                muted.Add(device.ID);
                changed = true;
            }
            foreach (string old in muted.Except(current).ToList())
            {
                Unmute(devices, old);
                muted.Remove(old);
                changed = true;
            }
            if (changed) _phones.SaveSettings();
        }
        catch (Exception ex) { Log.Write($"Can't mute the PC: {ex.Message}"); }
    }

    public void Restore()
    {
        var muted = _phones.Settings.MutedOutputs;
        if (muted.Count == 0) return;
        using (var devices = new MMDeviceEnumerator())
            foreach (string id in muted) Unmute(devices, id);
        muted.Clear();
        _phones.SaveSettings();
    }

    /// <summary>Windows only lets an output be changed while it is plugged in, so a headset that was pulled out waits here.</summary>
    private void UnmuteReturned()
    {
        var later = _phones.Settings.UnmuteLater;
        var waiting = later.ToList();
        later.Clear();
        using (var devices = new MMDeviceEnumerator())
            foreach (string id in waiting) Unmute(devices, id);
        if (later.Count == waiting.Count) return;
        _phones.SaveSettings();
        _waiting.IsEnabled = later.Count > 0;
    }

    private void Unmute(MMDeviceEnumerator devices, string id)
    {
        try
        {
            using var device = devices.GetDevice(id);
            if (device.State == DeviceState.Active)
            {
                device.AudioEndpointVolume.Mute = false;
                return;
            }
        }
        catch (Exception ex) { Log.Write($"Can't unmute an output: {ex.Message}"); }
        _phones.Settings.UnmuteLater.Add(id);
        _waiting.Start();
    }
}
