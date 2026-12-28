using System.Runtime.InteropServices;
using NAudio.Wave;

namespace PhoneDots;

/// <summary>Plays the mic on the PC's own output, so you can hear yourself.</summary>
public sealed class MicMonitor : IDisposable
{
    public bool IsRunning { get; private set; }

    public (bool ok, string message) Start()
    {
        if (IsRunning) return (true, "");
        if (Route.Real == null) return (false, "Pick your headphones as the sound output first");
        Route.SetListening(true);
        IsRunning = Route.Listening;
        return IsRunning ? (true, "") : (false, "The sound server doesn't answer");
    }

    public void Stop()
    {
        if (!IsRunning) return;
        IsRunning = false;
        Route.SetListening(false);
    }

    public void Dispose() => Stop();
}

/// <summary>Silences the PC while the phone plays instead. <see cref="Route"/> does the work and undoes it.</summary>
public sealed class PcOutput
{
    public PcOutput(PhoneManager phones) { }
    public bool IsMuted { get; private set; }
    public void Mute() => Route.SetPhoneOnly(IsMuted = true);
    public void Restore() => Route.SetPhoneOnly(IsMuted = false);
}

/// <summary>Plays a short WAV on the output the user hears.</summary>
internal static class Blip
{
    public static void Play(byte[] wav) => Task.Run(() =>
    {
        try
        {
            using var reader = new WaveFileReader(new MemoryStream(wav));
            var data = new byte[reader.Length];
            int length = reader.Read(data, 0, data.Length);
            using var line = new Pulse.Line(false, Route.Real, "Mute sound", 60, reader.WaveFormat.Channels, reader.WaveFormat.SampleRate, shorts: true);
            line.Write<byte>(data.AsSpan(0, length));
            line.Finish();
        }
        catch (Exception ex) { Log.Write($"Sound: {ex.Message}"); }
    });
}

/// <summary>Turns a finished WAV into an MP3 with LAME. Without LAME the caller keeps the WAV.</summary>
internal static class Mp3
{
    public static unsafe void Encode(string wavPath, string mp3Path)
    {
        using var wav = new WaveFileReader(wavPath);
        int channels = wav.WaveFormat.Channels;
        nint lame = lame_init();
        try
        {
            lame_set_in_samplerate(lame, wav.WaveFormat.SampleRate);
            lame_set_num_channels(lame, channels);
            lame_set_brate(lame, channels == 1 ? 128 : 192);
            lame_set_quality(lame, 5);
            lame_set_bWriteVbrTag(lame, 0);
            if (lame_init_params(lame) < 0) throw new IOException("LAME doesn't take this sound");

            using var mp3 = File.Create(mp3Path);
            var sound = new byte[1152 * 8 * channels * 2];
            var packed = new byte[sound.Length + 7200];
            int read;
            while ((read = wav.Read(sound, 0, sound.Length)) > 0)
            {
                int samples = read / 2 / channels, written;
                fixed (byte* s = sound)
                fixed (byte* p = packed)
                    written = channels == 1 ? lame_encode_buffer(lame, (short*)s, (short*)s, samples, p, packed.Length)
                        : lame_encode_buffer_interleaved(lame, (short*)s, samples, p, packed.Length);
                if (written < 0) throw new IOException("LAME failed");
                mp3.Write(packed, 0, written);
            }
            int rest;
            fixed (byte* p = packed) rest = lame_encode_flush(lame, p, packed.Length);
            mp3.Write(packed, 0, Math.Max(0, rest));
        }
        finally { lame_close(lame); }
    }

    private const string Lame = "libmp3lame.so.0";
    [DllImport(Lame)] private static extern nint lame_init();
    [DllImport(Lame)] private static extern int lame_set_in_samplerate(nint lame, int rate);
    [DllImport(Lame)] private static extern int lame_set_num_channels(nint lame, int channels);
    [DllImport(Lame)] private static extern int lame_set_brate(nint lame, int kilobits);
    [DllImport(Lame)] private static extern int lame_set_quality(nint lame, int quality);
    [DllImport(Lame)] private static extern int lame_set_bWriteVbrTag(nint lame, int on);
    [DllImport(Lame)] private static extern int lame_init_params(nint lame);
    [DllImport(Lame)] private static extern unsafe int lame_encode_buffer(nint lame, short* left, short* right, int samples, byte* mp3, int size);
    [DllImport(Lame)] private static extern unsafe int lame_encode_buffer_interleaved(nint lame, short* stereo, int samples, byte* mp3, int size);
    [DllImport(Lame)] private static extern unsafe int lame_encode_flush(nint lame, byte* mp3, int size);
    [DllImport(Lame)] private static extern int lame_close(nint lame);
}
