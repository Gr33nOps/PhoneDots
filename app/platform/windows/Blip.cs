using System.Runtime.InteropServices;

namespace PhoneDots;

/// <summary>Plays a short WAV on the default output.</summary>
internal static class Blip
{
    private const uint Async = 1, NoDefault = 2, Memory = 4;
    private static GCHandle _playing;

    public static void Play(byte[] wav)
    {
        PlaySound(0, 0, 0); // ends the one before, whose memory is still in use
        if (_playing.IsAllocated) _playing.Free();
        _playing = GCHandle.Alloc(wav, GCHandleType.Pinned);
        PlaySound(_playing.AddrOfPinnedObject(), 0, Async | NoDefault | Memory);
    }

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW")] private static extern bool PlaySound(nint sound, nint module, uint flags);
}
