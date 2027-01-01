using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace NetworkMonitor.Desktop;

public static class Palette
{
    public static readonly IBrush Background = Brush("#11161C"), Panel = Brush("#1A222B"), PanelLight = Brush("#24303C"), Line = Brush("#34424F");
    public static readonly IBrush Text = Brush("#E8EDF2"), Muted = Brush("#9FB0BF"), Accent = Brush("#4DA3FF");
    public static readonly IBrush Ok = Brush("#43A047"), Down = Brush("#E53935"), Unknown = Brush("#78909C");

    /// <summary>Chart colours that stay distinct with common colour vision deficiencies.</summary>
    public static readonly IBrush[] Series =
        [.. new[] { "#56B4E9", "#E69F00", "#009E73", "#F0E442", "#CC79A7", "#D55E00", "#0072B2", "#BBBBBB" }.Select(Brush)];

    private static IBrush Brush(string color) => new SolidColorBrush(Color.Parse(color)).ToImmutable();
}

/// <summary>Short helpers for building screens in code.</summary>
public static class Ui
{
    public static TextBlock Text(string text, double size = 14, IBrush? color = null, bool bold = false) => new()
    {
        Text = text, FontSize = size, Foreground = color ?? Palette.Text, FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
        TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
    };

    public static Border Card(Control content, string? title = null, Control? tools = null)
    {
        Control inner = content;
        if (title is { Length: > 0 } || tools is not null)
        {
            var dock = new DockPanel();
            Control heading = Text(title ?? "", 14, Palette.Muted, bold: true);
            if (tools is not null)
            {
                var bar = new DockPanel();
                DockPanel.SetDock(tools, Dock.Right);
                bar.Children.AddRange([tools, heading]);
                heading = bar;
            }
            heading.Margin = new(0, 0, 0, 8);
            DockPanel.SetDock(heading, Dock.Top);
            dock.Children.Add(heading);
            dock.Children.Add(content);
            inner = dock;
        }
        return new() { Background = Palette.Panel, CornerRadius = new(6), Padding = new(12), Margin = new(5), Child = inner };
    }

    public static StackPanel Row(params Control[] children) => Stack(Orientation.Horizontal, 8, children);
    public static StackPanel Column(params Control[] children) => Stack(Orientation.Vertical, 8, children);

    private static StackPanel Stack(Orientation orientation, double spacing, Control[] children)
    {
        var panel = new StackPanel { Orientation = orientation, Spacing = spacing };
        panel.Children.AddRange(children);
        return panel;
    }

    public static Button Button(string text, Action action, bool primary = false)
    {
        var button = new Button { Content = text, VerticalAlignment = VerticalAlignment.Center };
        if (primary) button.Classes.Add("accent");
        button.Click += (_, _) => action();
        return button;
    }

    /// <summary>A small button with a picture. Its name is a tooltip and is read aloud by screen readers.</summary>
    public static Button IconButton(string name, string icon, Action action)
    {
        var button = new Button
        {
            Content = new PathIcon { Data = Geometry.Parse(icon), Width = 12, Height = 12, Foreground = Palette.Text },
            Padding = new(6), Background = Palette.PanelLight, VerticalAlignment = VerticalAlignment.Center,
        };
        button.PropertyChanged += (_, e) => { if (e.Property == InputElement.IsEnabledProperty) button.Opacity = button.IsEnabled ? 1 : 0.35; };
        button.Click += (_, _) => action();
        ToolTip.SetTip(button, name);
        Avalonia.Automation.AutomationProperties.SetName(button, name);
        return button;
    }

    /// <summary>A labelled input field.</summary>
    public static Control Field(string label, Control input, string? hint = null)
    {
        input.HorizontalAlignment = HorizontalAlignment.Stretch;
        Avalonia.Automation.AutomationProperties.SetName(input, label);
        var column = Column(Text(label, 12, Palette.Muted), input);
        column.Spacing = 3;
        if (hint is not null) column.Children.Add(Text(hint, 11, Palette.Muted));
        return column;
    }

    public static ComboBox Choice<T>(IEnumerable<T> items, Func<T, string> label, T? selected) where T : class
    {
        var list = items.ToList();
        return new()
        {
            ItemsSource = list, SelectedItem = selected is null ? null : list.FirstOrDefault(i => i.Equals(selected)),
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<T>((item, _) => new TextBlock { Text = item is null ? "" : label(item) }),
        };
    }

    public static string Duration(TimeSpan time) =>
        time.TotalSeconds < 60 ? $"{Math.Max(1, (int)time.TotalSeconds)} s" : time.TotalMinutes < 60 ? $"{(int)time.TotalMinutes} min"
        : time.TotalHours < 24 ? $"{(int)time.TotalHours} h {time.Minutes} min" : $"{(int)time.TotalDays} days";

    public static string Age(DateTimeOffset time)
    {
        var age = DateTimeOffset.UtcNow - time;
        return age.TotalSeconds < 60 ? $"{Math.Max(0, (int)age.TotalSeconds)} s ago"
            : age.TotalMinutes < 60 ? $"{(int)age.TotalMinutes} min ago"
            : age.TotalHours < 24 ? $"{(int)age.TotalHours} h ago" : $"{(int)age.TotalDays} days ago";
    }
}

/// <summary>A screen part that redraws when new data arrives.</summary>
public interface ILive
{
    void Refresh();
}
