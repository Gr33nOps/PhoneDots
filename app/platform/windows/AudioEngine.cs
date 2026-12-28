using System;
using System.Runtime.InteropServices;

namespace PhoneDots;

public static class AudioEngine
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject { }

    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class PolicyConfigClient { }

    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection ppDevices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
    }

    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        int GetCount(out int pcDevices);
        int Item(int nDevice, out IMMDevice ppDevice);
    }

    [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        int OpenPropertyStore(int stgmAccess, out IPropertyStore ppProperties);
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
        int GetState(out int pdwState);
    }

    [Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        int GetCount(out int cProps);
        int GetAt(int iProp, out PROPERTYKEY pkey);
        int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY { public Guid fmtid; public int pid; }

    [StructLayout(LayoutKind.Explicit)]
    private struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr p;
    }

    [Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        int a(); int b(); int c(); int d(); int e(); int f(); int g(); int h(); int i(); int j();
        int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        int k();
    }

    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr pNotify);
        int UnregisterControlChangeNotify(IntPtr pNotify);
        int GetChannelCount(out int pnChannelCount);
        int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        int GetMasterVolumeLevel(out float pfLevelDB);
        int GetMasterVolumeLevelScalar(out float pfLevel);
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    private static string GetFriendlyName(IMMDevice dev)
    {
        try
        {
            dev.OpenPropertyStore(0, out var store);
            var key = new PROPERTYKEY { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
            store.GetValue(ref key, out var pv);
            return pv.vt == 31 && pv.p != IntPtr.Zero ? (Marshal.PtrToStringUni(pv.p) ?? "") : "";
        }
        catch { return ""; }
    }

    public static string? GetDefaultDeviceId(int dataFlow, int role = 0)
    {
        try
        {
            var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            en.GetDefaultAudioEndpoint(dataFlow, role, out var dev);
            dev.GetId(out var id);
            return id;
        }
        catch { return null; }
    }

    public static string GetDefaultDeviceName(int dataFlow)
    {
        try
        {
            var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            en.GetDefaultAudioEndpoint(dataFlow, 0, out var dev);
            return GetFriendlyName(dev);
        }
        catch { return "(None)"; }
    }

    /// <summary>
    /// True when Windows plays PC or call sound into the cable, usually because the headphones were unplugged.
    /// Callers then hear all of it, even while the mic is muted.
    /// </summary>
    /// <param name="calls">Whether to look at the output for calls, which Windows chooses separately.</param>
    public static bool PcSoundGoesIntoCable(bool calls)
    {
        try
        {
            var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            en.GetDefaultAudioEndpoint(0, calls ? 2 : 0, out var dev);
            return GetFriendlyName(dev).Contains("VB-Audio", StringComparison.OrdinalIgnoreCase);
        }
        catch { }
        return false;
    }

    public static string? FindDeviceIdByName(int dataFlow, string containsName)
    {
        try
        {
            var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            en.EnumAudioEndpoints(dataFlow, 1, out var col);
            col.GetCount(out int count);
            for (int i = 0; i < count; i++)
            {
                col.Item(i, out var dev);
                string name = GetFriendlyName(dev);
                if (name.IndexOf(containsName, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    dev.GetId(out var id);
                    return id;
                }
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Makes a capture device the default microphone without moving playback. Windows also switches the
    /// default output (here to CABLE In 16ch), and does so slightly later, overriding an immediate restore.
    /// So the output is put back until it has stayed correct for several checks in a row.
    /// </summary>
    public static async System.Threading.Tasks.Task SetDefaultMicrophoneAsync(string micId)
    {
        const int roles = 3; // console, multimedia, communications
        var outputs = new string?[roles];
        bool alreadyDefault = true;
        for (int role = 0; role < roles; role++)
        {
            outputs[role] = GetDefaultDeviceId(0, role);
            alreadyDefault &= GetDefaultDeviceId(1, role) == micId;
        }
        if (alreadyDefault) return;

        for (int role = 0; role < roles; role++) SetDefaultEndpoint(micId, role);
        for (int attempt = 0, stable = 0; attempt < 20 && stable < 4; attempt++)
        {
            await System.Threading.Tasks.Task.Delay(100);
            stable++;
            for (int role = 0; role < roles; role++)
            {
                if (outputs[role] is not string id || GetDefaultDeviceId(0, role) == id) continue;
                SetDefaultEndpoint(id, role);
                stable = 0;
            }
        }
    }

    private static void SetDefaultEndpoint(string id, int role)
    {
        try { ((IPolicyConfig)new PolicyConfigClient()).SetDefaultEndpoint(id, role); }
        catch { }
    }

    /// <summary>Activates a COM interface on one specific endpoint, independent of the Windows default device.</summary>
    internal static object ActivateInterface(string deviceId, Guid iid)
    {
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        en.GetDevice(deviceId, out var dev);
        dev.Activate(ref iid, 23, IntPtr.Zero, out var obj);
        return obj;
    }

    /// <summary>
    /// Sets both ends of the cable to 100% and unmuted in Windows. PhoneDots's own mute and volume are applied to
    /// the audio itself (VoiceProcessor), because the cable's driver ignores the Windows controls.
    /// </summary>
    public static void ResetCableLevels(params string[] deviceIds)
    {
        foreach (string id in deviceIds)
        {
            try
            {
                var volume = (IAudioEndpointVolume)ActivateInterface(id, typeof(IAudioEndpointVolume).GUID);
                var context = Guid.Empty;
                volume.SetMute(false, ref context);
                volume.SetMasterVolumeLevelScalar(1f, ref context);
            }
            catch { }
        }
    }
}
