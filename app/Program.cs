using System.Runtime.InteropServices;
using Avalonia;

namespace PhoneDots;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        string request = args.FirstOrDefault(a => a is "--mute" or "--mute-speaker" or "--quit") ?? "--show";
        if (!Instance.IsFirst(request))
        {
            if (request == "--quit") Instance.WaitForEnd(); // the installer replaces the files next
            return 0;
        }
        if (request != "--show") return 0; // nothing is running that could be muted or closed
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Write($"Ended by an error: {e.ExceptionObject}");
            App.Rescue(); // the PC must not stay silent
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            // The search for phones closes its own sockets when it has finished
            if (e.Exception.InnerException is not (System.Net.Sockets.SocketException or ObjectDisposedException or OperationCanceledException)) Log.Write($"Background error: {e.Exception.InnerException?.Message}");
        };
#if LINUX
        // Signing out and shutting down end programs this way; the sound server has to be put back first
        var ends = new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP }.Select(signal => PosixSignalRegistration.Create(signal, context =>
        {
            context.Cancel = true;
            Avalonia.Threading.Dispatcher.UIThread.Post(App.Quit);
        })).ToArray();
#endif
        int result = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        Instance.End();
#if LINUX
        foreach (var end in ends) end.Dispose();
#endif
        return result;
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>().UsePlatformDetect();
#if WINDOWS
        builder = builder.With(new Win32PlatformOptions { RenderingMode = Rendering(), CompositionMode = Composition() });
#else
        if (Environment.GetEnvironmentVariable("PHONEDOTS_RENDER") != "gpu") builder = builder.With(new X11PlatformOptions { RenderingMode = new[] { X11RenderingMode.Software } });
#endif
        if (Environment.GetEnvironmentVariable("PHONEDOTS_DEBUG") != null) builder = builder.LogToTextWriter(Console.Error, Avalonia.Logging.LogEventLevel.Warning);
        return builder;
    }

#if WINDOWS
    // Drawing without the graphics card takes a quarter of the memory, a third of the threads and no video memory,
    // and is no slower for a window this small. PHONEDOTS_RENDER=gpu is there to compare.
    private static readonly bool Gpu = Environment.GetEnvironmentVariable("PHONEDOTS_RENDER") == "gpu";
    private static Win32RenderingMode[] Rendering() => Gpu ? new[] { Win32RenderingMode.AngleEgl, Win32RenderingMode.Software } : new[] { Win32RenderingMode.Software };
    private static Win32CompositionMode[] Composition() => Gpu ? new[] { Win32CompositionMode.WinUIComposition, Win32CompositionMode.RedirectionSurface } : new[] { Win32CompositionMode.RedirectionSurface };
#endif
}
