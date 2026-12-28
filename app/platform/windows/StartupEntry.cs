using System;
using Microsoft.Win32;

namespace PhoneDots;

/// <summary>The per-user "start with Windows" entry. Windows holds the state, so it is never copied to settings.json.</summary>
public static class StartupEntry
{
    public const string TrayArgument = "--tray";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "PhoneDots";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) != null;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue(ValueName, $"\"{Environment.ProcessPath}\" {TrayArgument}");
            else key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}
