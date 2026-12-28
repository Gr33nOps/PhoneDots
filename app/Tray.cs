using Avalonia.Controls;

namespace PhoneDots;

/// <summary>The icon beside the clock: shows whether you are heard, and keeps the app reachable while its window is closed.</summary>
public sealed class Tray : IDisposable
{
    private readonly Engine _engine;
    private readonly TrayIcon _icon;
    private readonly NativeMenuItem _status = new("Off") { IsEnabled = false }, _mute, _speakerMute;
    private MarkState? _shown;

    public Tray(Engine engine, Action show, Action quit)
    {
        _engine = engine;
        _mute = Item("Mute mic", engine.ToggleMute);
        _speakerMute = Item("Mute speaker", engine.ToggleSpeakerMute);
        var menu = new NativeMenu { _status, new NativeMenuItemSeparator(), Item("Open PhoneDots", show), _mute, _speakerMute, new NativeMenuItemSeparator(), Item("Quit", quit) };
        _icon = new TrayIcon { Menu = menu, IsVisible = true };
        TrayIcon.SetIcons(Avalonia.Application.Current!, new TrayIcons { _icon }); // it appears only when the app has it
        _icon.Clicked += (_, _) => show();
        engine.Changed += Update;
        Skin.Changed += Repaint;
        Update();
    }

    private static NativeMenuItem Item(string name, Action click)
    {
        var item = new NativeMenuItem(name);
        item.Click += (_, _) => click();
        return item;
    }

    private void Repaint()
    {
        _shown = null;
        Update();
    }

    private void Update()
    {
        string label = $"Mic {SideView.Word(_engine, false).ToLowerInvariant()}, speaker {SideView.Word(_engine, true).ToLowerInvariant()}";
        if (_status.Header != label)
        {
            _status.Header = label;
            _icon.ToolTipText = $"PhoneDots: {label}";
        }
        string mute = $"{(_engine.Talk.Muted ? "Unmute" : "Mute")} mic (Ctrl+Shift+M)", speakerMute = $"{(_engine.SpeakerMuted ? "Unmute" : "Mute")} speaker (Ctrl+Shift+Alt+M)";
        if (_mute.Header != mute) _mute.Header = mute;
        if (_speakerMute.Header != speakerMute) _speakerMute.Header = speakerMute;

        // Red is about being heard, so the mic decides on it unless the speaker is all there is
        var state = _engine.MicOn ? _engine.MicState : _engine.SpeakerState;
        if (state == MarkState.Waiting) state = MarkState.Muted;
        if (state == MarkState.Connecting) state = MarkState.Off;
        if (state == _shown) return;
        _shown = state;
        using var picture = Meter.Picture(state, 32);
        _icon.Icon = new WindowIcon(picture);
    }

    public void Dispose()
    {
        _engine.Changed -= Update;
        Skin.Changed -= Repaint;
        _icon.IsVisible = false;
        _icon.Dispose();
    }
}
