using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using NetworkMonitor.Core;

namespace NetworkMonitor.Desktop.Controls;

/// <summary>Heights that someone gave to the parts of a page, and the order of their menu. They belong to this person on this computer.</summary>
public sealed class PaneSizes(string? file = null)
{
    private readonly Dictionary<string, double> _heights = Load(file);

    public static string DefaultFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetworkMonitor", "panes.json");
    public double? this[string pane] => _heights.TryGetValue(pane, out var height) ? height : null;

    public void Set(string pane, double? height)
    {
        if (height is { } h) _heights[pane] = Math.Round(h);
        else _heights.Remove(pane);
        Save();
    }

    /// <summary>The order that someone gave to a list, or nothing if they never changed it.</summary>
    public List<string> Order(string list) => [.. _heights.Where(h => h.Key.StartsWith(list + "/")).OrderBy(h => h.Value).Select(h => h.Key[(list.Length + 1)..])];

    public void SetOrder(string list, IReadOnlyList<string> ids)
    {
        foreach (var id in Order(list)) _heights.Remove($"{list}/{id}");
        for (var i = 0; i < ids.Count; i++) _heights[$"{list}/{ids[i]}"] = i;
        Save();
    }

    private void Save()
    {
        if (file is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, JsonSerializer.Serialize(_heights, NmsJson.Options));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // it then lasts until the app is closed
    }

    private static Dictionary<string, double> Load(string? file)
    {
        try { return file is not null && File.Exists(file) ? JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(file), NmsJson.Options) ?? [] : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }
}

/// <summary>
/// Parts of a page below each other, with a handle between them. A part has its natural height until someone drags
/// the handle below it. The last part can fill what is left of the window.
/// </summary>
public sealed class PaneStack : Panel
{
    public const double Least = 140;
    private const double HandleHeight = 10;

    private sealed record Pane(Control Content, double? Fill) { public double? Height; }

    private readonly List<Pane> _panes = [];
    private readonly List<double> _tops = [];
    private double _viewport;

    /// <summary>Visible height of the page.</summary>
    public double Viewport
    {
        get => _viewport;
        set
        {
            _viewport = Math.Floor(value);
            InvalidateMeasure();
        }
    }

    /// <param name="fill">If set, it takes the rest of the window, but at least this height.</param>
    /// <param name="changed">Called with the new height, or with null for the natural one.</param>
    public void Add(Control content, double? height, double? fill, Action<double?>? changed)
    {
        var pane = new Pane(content, fill) { Height = height };
        _panes.Add(pane);
        Children.Add(content);
        if (changed is not null) Children.Add(new Handle(this, pane, changed));
    }

    protected override Size MeasureOverride(Size available)
    {
        _tops.Clear();
        var (width, top) = (double.IsInfinity(available.Width) ? 1000 : available.Width, 0.0);
        foreach (var child in Children)
        {
            _tops.Add(top);
            if (child is Handle)
            {
                child.Measure(new(width, HandleHeight));
                top += HandleHeight;
                continue;
            }
            var pane = _panes.First(p => p.Content == child);
            var height = pane.Height ?? (pane.Fill is { } least ? Math.Max(least, Viewport - top) : double.PositiveInfinity);
            child.Measure(new(width, height));
            top += double.IsInfinity(height) ? child.DesiredSize.Height : height;
        }
        _tops.Add(top);
        return new(width, top);
    }

    protected override Size ArrangeOverride(Size final)
    {
        for (var i = 0; i < Children.Count; i++) Children[i].Arrange(new(0, _tops[i], final.Width, _tops[i + 1] - _tops[i]));
        return final;
    }

    private sealed class Handle : Border
    {
        private readonly PaneStack _stack;
        private readonly Pane _pane;
        private readonly Action<double?> _changed;
        private readonly Border _grip = new() { Width = 48, Height = 4, CornerRadius = new(2), Background = Palette.Line, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        private (double Pointer, double Height)? _drag;

        public Handle(PaneStack stack, Pane pane, Action<double?> changed)
        {
            (_stack, _pane, _changed) = (stack, pane, changed);
            (Background, Child, Cursor, Focusable) = (Brushes.Transparent, _grip, new Cursor(StandardCursorType.SizeNorthSouth), true);
            ToolTip.SetTip(this, "Drag to resize. Double-click for the standard size.");
            AutomationProperties.SetName(this, "Resize");
        }

        private void Resize(double height)
        {
            _pane.Height = Math.Max(Least, height);
            _stack.InvalidateMeasure();
        }

        private void Mark(bool active) => _grip.Background = active || _drag is not null || IsFocused ? Palette.Accent : Palette.Line;

        protected override void OnPointerEntered(PointerEventArgs e) { base.OnPointerEntered(e); Mark(true); }
        protected override void OnPointerExited(PointerEventArgs e) { base.OnPointerExited(e); Mark(false); }
        protected override void OnGotFocus(FocusChangedEventArgs e) { base.OnGotFocus(e); Mark(true); }
        protected override void OnLostFocus(FocusChangedEventArgs e) { base.OnLostFocus(e); Mark(false); }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            if (e.ClickCount == 2)
            {
                _drag = null;
                _changed(null);
                return;
            }
            _drag = (e.GetPosition(_stack).Y, _pane.Content.Bounds.Height);
            e.Pointer.Capture(this);
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (_drag is { } d) Resize(d.Height + e.GetPosition(_stack).Y - d.Pointer);
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (_drag is not { } d) return;
            _drag = null;
            e.Pointer.Capture(null);

            // A click without moving changes nothing.
            if (_pane.Height is { } height && Math.Abs(height - d.Height) >= 1) _changed(height);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.Key is not (Key.Up or Key.Down)) return;
            e.Handled = true;
            Resize(_pane.Content.Bounds.Height + (e.Key == Key.Down ? 20 : -20));
            _changed(_pane.Height);
        }
    }
}
