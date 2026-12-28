using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Platform;
using Avalonia.Themes.Simple;
using Avalonia.Threading;

namespace PhoneDots;

public sealed class App : Application
{
    private static Engine? _engine;
    private static MainWindow? _window;
    private static Tray? _tray;

    public static WindowIcon Icon { get; } = new(AssetLoader.Open(new Uri("avares://PhoneDots/phonedots.ico")));

    public override void Initialize()
    {
        Name = "PhoneDots";
        Styles.Add(new SimpleTheme());
        Styles.Add(new StyleInclude(new Uri("avares://PhoneDots/")) { Source = new Uri("avares://PhoneDots/Styles.axaml") });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var desktop = (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!;
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // A slip in the window must not end a call that runs through this app
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            Log.Write($"Window: {e.Exception}");
            e.Handled = true;
        };

        _engine = new Engine();
        Skin.Start(_engine.Settings.Look.Checked());
        _window = new MainWindow(_engine);
        _tray = new Tray(_engine, _window.ShowUp, Quit);
        desktop.ShutdownRequested += (_, _) => { if (_window != null) _window.Quitting = true; _engine?.Close(); }; // signing out
        desktop.Exit += (_, _) => End();

        Instance.Asked += request => Dispatcher.UIThread.Post(() => Do(request));
        string[] args = desktop.Args ?? Array.Empty<string>();
        if (!args.Contains(StartupEntry.TrayArgument)) _window.Show();
        Dispatcher.UIThread.Post(async () =>
        {
            try { await _engine.StartAsync(); }
            catch (Exception ex) { Log.Write($"Start: {ex}"); }
        }, DispatcherPriority.Background);
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>What a second copy, or a key set up in the desktop's settings, asked for.</summary>
    private static void Do(string request)
    {
        if (request == "--mute") _engine?.ToggleMute();
        else if (request == "--mute-speaker") _engine?.ToggleSpeakerMute();
        else if (request == "--quit") Quit();
        else _window?.ShowUp();
    }

    public static void Rescue() => _engine?.Rescue();

    public static void Quit()
    {
        if (_window != null) _window.Quitting = true;
        End();
        ((IClassicDesktopStyleApplicationLifetime)Current!.ApplicationLifetime!).Shutdown();
    }

    private static void End()
    {
        _tray?.Dispose();
        _tray = null;
        _window?.Hide();
        _engine?.Close();
    }
}
