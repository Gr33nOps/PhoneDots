using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace PhoneDots;

/// <summary>
/// The sound server. PulseAudio and PipeWire both answer to pactl and to PulseAudio's simple library,
/// so one way works on every desktop.
/// </summary>
internal static class Pulse
{
    /// <summary>Everything this app adds to the sound server starts with this, so leftovers can be found again.</summary>
    public const string Prefix = "phonedots_";
    public const string Cable = Prefix + "cable", Mic = Prefix + "mic", Speaker = Prefix + "speaker";
    public const string OwnMark = "phonedots.own";

    /// <summary>What pactl prints, or null if it failed.</summary>
    public static string? Ask(params string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo("pactl") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
            start.Environment["LC_ALL"] = "C.UTF-8"; // some versions write numbers the local way, which isn't JSON
            using var pactl = Process.Start(start)!;
            var problem = pactl.StandardError.ReadToEndAsync();
            string answer = pactl.StandardOutput.ReadToEnd();
            if (!pactl.WaitForExit(4000)) { pactl.Kill(); return null; }
            if (pactl.ExitCode == 0) return answer.Trim();
            Log.Write($"pactl {string.Join(' ', arguments)}: {problem.Result.Trim()}");
        }
        catch (Exception ex) { Log.Write($"pactl: {ex.Message}"); }
        return null;
    }

    public const string Loopback = "pw-loopback";
    private static bool Has(string program) => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Any(folder => File.Exists(Path.Combine(folder, program)));
    public static bool Installed { get; } = Has("pactl");
    public static bool IsPipeWire => Has(Loopback) && Ask("info")?.Contains("PipeWire") == true;

    /// <summary>Loads a module and returns its number, or null.</summary>
    public static string? Load(params string[] arguments) => Ask(arguments.Prepend("load-module").ToArray());
    public static void Unload(string? module) { if (module != null) Ask("unload-module", module); }

    public static string DefaultSink => Ask("get-default-sink") ?? "";
    public static string DefaultSource => Ask("get-default-source") ?? "";

    /// <summary>Removes what a copy that didn't get to close properly has left behind.</summary>
    public static void CleanUp()
    {
        foreach (var loop in Process.GetProcessesByName(Loopback))
        {
            try { if (File.ReadAllText($"/proc/{loop.Id}/cmdline").Contains(Prefix)) loop.Kill(); } catch { }
            loop.Dispose();
        }
        foreach (string line in (Ask("list", "short", "modules") ?? "").Split('\n').Reverse())
            if (line.Contains(Prefix)) Unload(line.Split('\t')[0]);
    }

    /// <summary>A program that is playing something.</summary>
    public sealed record Stream(string Index, string Sink, string Program, string Name);

    /// <summary>What other programs are playing now.</summary>
    public static List<Stream> Streams()
    {
        var streams = new List<Stream>();
        if (Ask("-f", "json", "list", "sink-inputs") is not { Length: > 0 } text) return streams;
        try
        {
            using var json = JsonDocument.Parse(text);
            foreach (var input in json.RootElement.EnumerateArray())
            {
                if (!input.TryGetProperty("properties", out var properties)) continue;
                string Get(string key) => properties.TryGetProperty(key, out var value) ? value.GetString() ?? "" : "";
                if (Get(OwnMark).Length > 0 || Get("application.process.id") == Environment.ProcessId.ToString()) continue;
                string name = Get("application.name"), program = Get("application.process.binary");
                if (name.Length == 0) name = program.Length > 0 ? program : Get("node.name");
                if (name.Length == 0 || name.StartsWith("speech-dispatcher")) continue;
                streams.Add(new Stream(input.GetProperty("index").ToString(), input.GetProperty("sink").ToString(), program.Length > 0 ? program : name, name));
            }
        }
        catch (Exception ex) { Log.Write($"Programs: {ex.Message}"); }
        return streams;
    }

    /// <summary>The number of a sink, which is what the list of streams uses.</summary>
    public static string? IndexOf(string sink) => (Ask("list", "short", "sinks") ?? "").Split('\n')
        .Select(line => line.Split('\t')).FirstOrDefault(parts => parts.Length > 1 && parts[1] == sink)?[0];

    // ---- The simple library ----

    /// <summary>A stream of stereo floats at 48 kHz, played or recorded.</summary>
    public sealed unsafe class Line : IDisposable
    {
        private readonly object _sync = new();
        private nint _handle;

        /// <param name="bufferMs">How much sound may wait in the server.</param>
        public Line(bool record, string? device, string what, int bufferMs, int channels = 2, int rate = 48000, bool shorts = false)
        {
            var format = new Format { Kind = shorts ? 3 : 5, Rate = (uint)rate, Channels = (byte)channels };
            uint size = (uint)(rate * channels * (shorts ? 2 : 4) / 1000 * bufferMs);
            var buffer = new Buffer { MaxLength = uint.MaxValue, Target = size, Before = record ? uint.MaxValue : size / 2, Request = uint.MaxValue, Fragment = size };
            _handle = pa_simple_new(null, "PhoneDots", record ? 2 : 1, device, what, ref format, 0, ref buffer, out int error);
            if (_handle == 0) throw new IOException($"Sound server: {Marshal.PtrToStringUTF8(pa_strerror(error))}");
        }

        /// <summary>Waits until the server has room.</summary>
        public void Write<T>(ReadOnlySpan<T> samples) where T : unmanaged
        {
            fixed (T* data = samples) Check(pa_simple_write(_handle, data, (nuint)(samples.Length * sizeof(T)), out int error), error);
        }

        /// <summary>Waits until all of it is there.</summary>
        public void Read(Span<float> samples)
        {
            fixed (float* data = samples) Check(pa_simple_read(_handle, data, (nuint)(samples.Length * sizeof(float)), out int error), error);
        }

        public void Finish() => pa_simple_drain(_handle, out _);

        private static void Check(int result, int error)
        {
            if (result < 0) throw new IOException($"Sound server: {Marshal.PtrToStringUTF8(pa_strerror(error))}");
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_handle != 0) pa_simple_free(_handle);
                _handle = 0;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Format { public int Kind; public uint Rate; public byte Channels; }
    [StructLayout(LayoutKind.Sequential)] private struct Buffer { public uint MaxLength, Target, Before, Request, Fragment; }
    private const string Simple = "libpulse-simple.so.0";
    [DllImport(Simple)] private static extern nint pa_simple_new([MarshalAs(UnmanagedType.LPUTF8Str)] string? server, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int direction,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? device, [MarshalAs(UnmanagedType.LPUTF8Str)] string what, ref Format format, nint map, ref Buffer buffer, out int error);
    [DllImport(Simple)] private static extern unsafe int pa_simple_write(nint line, void* data, nuint bytes, out int error);
    [DllImport(Simple)] private static extern unsafe int pa_simple_read(nint line, void* data, nuint bytes, out int error);
    [DllImport(Simple)] private static extern int pa_simple_drain(nint line, out int error);
    [DllImport(Simple)] private static extern void pa_simple_free(nint line);
    [DllImport("libpulse.so.0")] private static extern nint pa_strerror(int error);
}
