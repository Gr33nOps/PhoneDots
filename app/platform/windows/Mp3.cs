using NAudio.MediaFoundation;
using NAudio.Wave;

namespace PhoneDots;

/// <summary>Turns a finished WAV into an MP3 with the encoder that comes with Windows.</summary>
internal static class Mp3
{
    public static void Encode(string wavPath, string mp3Path)
    {
        MediaFoundationApi.Startup();
        using var wav = new WaveFileReader(wavPath);
        MediaFoundationEncoder.EncodeToMp3(wav, mp3Path, wav.WaveFormat.Channels == 1 ? 128_000 : 192_000);
    }
}
