using System.Runtime.InteropServices;

namespace PhoneDots;

/// <summary>Whether a push-to-talk key is held, whichever program is in front.</summary>
internal static class Keys
{
    public static bool Available => true;
    public static void Watch(int key) { }
    public static bool IsDown(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int virtualKey);
}
