using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;

namespace PhoneDots;

/// <summary>The few pieces every screen is put together from, so the same thing looks the same everywhere.</summary>
public static class Ui
{
    public const double Edge = 24; // from the window's side to its content

    /// <summary>Follows one of the theme's values.</summary>
    public static T Use<T>(this T control, AvaloniaProperty property, string key) where T : StyledElement
    {
        control.Bind(property, new DynamicResourceExtension(key));
        return control;
    }

    /// <summary>What screen readers say, and what tests look for.</summary>
    public static T Named<T>(this T control, string id, string? name = null) where T : StyledElement
    {
        AutomationProperties.SetAutomationId(control, id);
        if (name != null) AutomationProperties.SetName(control, name);
        return control;
    }

    public static T Tip<T>(this T control, string? tip) where T : Control
    {
        ToolTip.SetTip(control, tip);
        return control;
    }

    public static ControlTheme ThemeOf(string key) => (ControlTheme)Application.Current!.FindResource(key)!;

    public static TextBlock Label(string text, string size = "TextBody", string colour = "Text", FontWeight weight = FontWeight.Normal) =>
        new TextBlock { Text = text, FontWeight = weight, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis }
            .Use(TextBlock.FontSizeProperty, size).Use(TextBlock.ForegroundProperty, colour);

    /// <summary>The window's own small buttons: all the same square, all with the same icon size.</summary>
    public static Button IconButton(string id, Geometry icon, string name, Action click)
    {
        var button = new Button { Theme = ThemeOf("PlainButton"), Width = 32, Height = 32, Content = new Icon(icon, 16) }
            .Use(TemplatedControl.CornerRadiusProperty, "CornerSmall").Use(TemplatedControl.ForegroundProperty, "Dim").Named(id, name).Tip(name);
        button.Click += (_, _) => click();
        return button;
    }

    public static Button TextButton(string id, string text, Action click, Geometry? icon = null, bool main = false)
    {
        object content = icon == null ? text : new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new Icon(icon, 16), new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center } } };
        var button = new Button { Content = content }.Named(id, text);
        if (main) button.Theme = ThemeOf("MainButton");
        button.Click += (_, _) => click();
        return button;
    }
}

/// <summary>
/// A screen made of rows: name on the left, control on the right edge. The controls read their values again
/// whenever something changes, and only pass on what a person does.
/// </summary>
public abstract class Page : UserControl
{
    private readonly List<Action> _refresh = new();
    private bool _reading;

    public abstract string Title { get; }

    public virtual void Refresh()
    {
        _reading = true;
        foreach (var action in _refresh) action();
        _reading = false;
    }

    protected void OnRefresh(Action action) => _refresh.Add(action);

    protected static Grid Row(string name, Control control, string? tip = null)
    {
        control.HorizontalAlignment = HorizontalAlignment.Right;
        control.VerticalAlignment = VerticalAlignment.Center;
        var row = new Grid { ColumnDefinitions = new("*,Auto"), Background = Brushes.Transparent, Children = { Ui.Label(name), control } }.Use(Layoutable.HeightProperty, "RowHeight").Tip(tip);
        Grid.SetColumn(control, 1);
        if (AutomationProperties.GetName(control) == null) AutomationProperties.SetName(control, name);
        return row;
    }

    protected static TextBlock Heading(string text)
    {
        var heading = Ui.Label(text, "TextBody", "Dim", FontWeight.SemiBold);
        heading.Margin = new Thickness(0, 20, 0, 4);
        return heading;
    }

    protected Grid Switch(string id, string name, Func<bool> get, Action<bool> set, string? tip = null)
    {
        var control = new ToggleButton { Theme = Ui.ThemeOf("Switch") }.Named(id);
        control.IsCheckedChanged += (_, _) => { if (!_reading) set(control.IsChecked == true); };
        OnRefresh(() => control.IsChecked = get());
        return Row(name, control, tip);
    }

    protected Grid Choice<T>(string id, string name, (T value, string name)[] options, Func<T> get, Action<T> set, string? tip = null)
    {
        var control = new ComboBox { ItemsSource = options.Select(o => o.name).ToList() }.Named(id);
        control.SelectionChanged += (_, _) => { if (!_reading && control.SelectedIndex >= 0) set(options[control.SelectedIndex].value); };
        OnRefresh(() => control.SelectedIndex = Math.Max(0, Array.FindIndex(options, o => EqualityComparer<T>.Default.Equals(o.value, get()))));
        return Row(name, control, tip);
    }

    /// <summary>The slider is as wide as a choice, so both columns line up.</summary>
    protected Grid Amount(string id, string name, int from, int to, Func<int> get, Action<int> set, Func<int, string>? show = null, string? tip = null)
    {
        show ??= v => v.ToString();
        var control = new Slider { Minimum = from, Maximum = to, SmallChange = 1, LargeChange = Math.Max(1, (to - from) / 10) }.Named(id, name);
        var value = Ui.Label("", "TextSmall", "Dim");
        value.HorizontalAlignment = HorizontalAlignment.Right;
        control.ValueChanged += (_, e) =>
        {
            int now = (int)Math.Round(e.NewValue);
            value.Text = show(now);
            if (!_reading && now != get()) set(now);
        };
        OnRefresh(() => { if (!IsDragging(control)) control.Value = get(); value.Text = show(get()); });
        var both = new Grid { Width = 150, ColumnDefinitions = new("*,44"), Children = { control, value } };
        Grid.SetColumn(value, 1);
        return Row(name, both, tip);
    }

    public static bool IsDragging(Slider slider) => slider.Classes.Contains(":pressed");

    protected static ScrollViewer Scrolling(Control content)
    {
        content.Margin = new Thickness(Ui.Edge, 0, Ui.Edge, Ui.Edge);
        return new ScrollViewer { Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }

    /// <summary>One of several side by side, in a common rail.</summary>
    public static Border Segments(string id, IEnumerable<string> names, Func<int> get, Action<int> pick, out Action refresh)
    {
        var grid = new UniformGrid { Rows = 1 };
        var buttons = names.Select((name, i) =>
        {
            var button = new RadioButton { Theme = Ui.ThemeOf("Pick"), Content = name, Height = 32, GroupName = id }.Named($"{id}{name}", name);
            button.IsCheckedChanged += (_, _) => { if (button.IsChecked == true && get() != i) pick(i); };
            grid.Children.Add(button);
            return button;
        }).ToList();
        refresh = () => { int now = get(); for (int i = 0; i < buttons.Count; i++) buttons[i].IsChecked = i == now; };
        refresh();
        return new Border { Padding = new Thickness(3), Child = grid }.Use(Border.BackgroundProperty, "Raised").Use(Border.CornerRadiusProperty, "Corner");
    }
}
