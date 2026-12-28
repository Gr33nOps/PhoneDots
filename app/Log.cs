using System;
using System.IO;

namespace PhoneDots;

/// <summary>A small connection history for working out why a call dropped. Keeps the last file too.</summary>
public static class Log
{
    private const long MaxBytes = 200_000;
    private static readonly object Sync = new();
    private static readonly string FilePath =
        Path.Combine(Files.Data, "log.txt");

    public static void Write(string message)
    {
        lock (Sync)
        {
            try
            {
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length > MaxBytes)
                    File.Move(FilePath, FilePath + ".old", overwrite: true);
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
            }
            catch { }
        }
    }
}
