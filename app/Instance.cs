using System.IO.Pipes;

namespace PhoneDots;

/// <summary>Only one copy runs. A second one passes on what it was asked to do and ends.</summary>
public static class Instance
{
    private static readonly string Pipe = $"phonedots-{Environment.UserName}";
    private static FileStream? _lock;

    /// <summary>Raised on a background thread, with what the other copy was asked to do.</summary>
    public static event Action<string>? Asked;

    public static bool IsFirst(string request)
    {
        string folder = Files.Data;
        Directory.CreateDirectory(folder);
        try { _lock = new FileStream(Path.Combine(folder, "running"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException)
        {
            Ask(request);
            return false;
        }
        _ = ListenAsync();
        return true;
    }

    private static void Ask(string request)
    {
#if WINDOWS
        AllowSetForegroundWindow(-1); // Windows only lets the program in front bring another one forward
#endif
        try
        {
            using var pipe = new NamedPipeClientStream(".", Pipe, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(2000);
            using var writer = new StreamWriter(pipe);
            writer.WriteLine(request);
        }
        catch (Exception ex) { Log.Write($"The running copy doesn't answer: {ex.Message}"); }
    }

    private static async Task ListenAsync()
    {
        string? problem = null;
        while (true)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(Pipe, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync();
                using var reader = new StreamReader(pipe);
                if (await reader.ReadLineAsync() is { } request) Asked?.Invoke(request);
            }
            catch (Exception ex)
            {
                if (ex.Message != problem) Log.Write($"Second copy: {problem = ex.Message}"); // once, not every second
                await Task.Delay(1000);
            }
        }
    }

    public static void End() => _lock?.Dispose();

    /// <summary>Waits up to ten seconds for the running copy to end.</summary>
    public static void WaitForEnd()
    {
        for (int i = 0; i < 50; i++)
        {
            try
            {
                using (new FileStream(Path.Combine(Files.Data, "running"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) return;
            }
            catch (IOException) { Thread.Sleep(200); }
        }
    }

#if WINDOWS
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int process);
#endif
}
