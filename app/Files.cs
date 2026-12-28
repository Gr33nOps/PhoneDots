namespace PhoneDots;

/// <summary>Where the app keeps its settings and log. PHONEDOTS_DATA moves them, for a portable copy or for tests.</summary>
internal static class Files
{
    public static string Data { get; } = Environment.GetEnvironmentVariable("PHONEDOTS_DATA") is { Length: > 0 } own ? own
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "PhoneDots");
}
