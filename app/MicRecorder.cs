using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;
using NAudio.Wave;

namespace PhoneDots;

/// <summary>Saves what listeners hear, or what the phone plays, as an MP3. The disk is written on its own thread so it can't disturb the call.</summary>
public sealed class MicRecorder
{
    public static string Folder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "PhoneDots");

    private readonly BlockingCollection<float[]> _frames = new();
    private readonly Task _writing;
    private readonly string _wavPath;

    public DateTime StartedUtc { get; } = DateTime.UtcNow;

    public MicRecorder(string what = "Mic", int channels = 1)
    {
        Directory.CreateDirectory(Folder);
        _wavPath = Path.Combine(Folder, $"{what} {DateTime.Now:yyyy-MM-dd HH.mm.ss}.wav");
        var writer = new WaveFileWriter(_wavPath, new WaveFormat(VoiceProcessor.SampleRate, 16, channels));
        _writing = Task.Factory.StartNew(() =>
        {
            using (writer)
                foreach (var frame in _frames.GetConsumingEnumerable()) writer.WriteSamples(frame, 0, frame.Length);
        }, TaskCreationOptions.LongRunning);
    }

    /// <summary>Called on the audio thread; the frame is copied because the caller reuses it.</summary>
    public void Add(float[] frame)
    {
        try { _frames.Add((float[])frame.Clone()); }
        catch (InvalidOperationException) { } // stopped between two frames
    }

    /// <summary>Closes the WAV, which is complete and playable from here on.</summary>
    public void Stop()
    {
        _frames.CompleteAdding();
        _writing.Wait();
    }

    /// <summary>Stops and converts to MP3, keeping the WAV if the PC can't encode it. Returns the file's path.</summary>
    public Task<string> FinishAsync() => Task.Run(() =>
    {
        Stop();
        string mp3Path = Path.ChangeExtension(_wavPath, ".mp3");
        try
        {
            Mp3.Encode(_wavPath, mp3Path);
            File.Delete(_wavPath);
            return mp3Path;
        }
        catch
        {
            try { File.Delete(mp3Path); } catch { }
            return _wavPath;
        }
    });
}
