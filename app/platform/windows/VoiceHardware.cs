using Microsoft.ML.OnnxRuntime;

namespace PhoneDots;

/// <summary>What the voice models run on: the graphics card, through DirectX 12.</summary>
internal static class VoiceHardware
{
    public const string TooSlow = "This graphics card is too slow for real voices";

    public static SessionOptions Options()
    {
        // Loaded by its full path first, or Windows picks its own older copy
        string folders = AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string ?? "";
        string? library = folders.Split(Path.PathSeparator).Prepend(AppContext.BaseDirectory)
            .Select(folder => Path.Combine(folder, "DirectML.dll")).FirstOrDefault(File.Exists);
        if (library != null) System.Runtime.InteropServices.NativeLibrary.Load(library);
        OrtEnv.Instance().DisableTelemetryEvents(); // nothing about this app is anybody else's business
        var options = new SessionOptions
        {
            EnableMemoryPattern = false, // both required by DirectML
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
        };
        options.AppendExecutionProvider_DML(0);
        return options;
    }
}
