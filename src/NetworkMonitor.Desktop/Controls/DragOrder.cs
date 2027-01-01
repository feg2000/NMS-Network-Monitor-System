using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace NetworkMonitor.Desktop.Controls;

/// <summary>Lets people drag the items of a list up and down. The others make room at once, so the result is always visible.</summary>
public sealed class DragOrder(StackPanel list, Action changed)
{
    private const double Threshold = 8;   // a click with an unsteady hand is still a click

    public void Attach(Control item)
    {
        double? pressed = null;
        var dragging = false;

        item.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(item).Properties.IsLeftButtonPressed) pressed = e.GetPosition(list).Y;
        }, RoutingStrategies.Tunnel);
        item.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            var y = e.GetPosition(list).Y;
            if (pressed is not { } from || !dragging && Math.Abs(y - from) < Threshold) return;
            (dragging, item.Opacity) = (true, 0.6);
            while (Step(item, y) is var step and not 0)
            {
                var at = list.Children.IndexOf(item);
                list.Children.Move(at, at + step);
                list.UpdateLayout();
            }
        }, RoutingStrategies.Tunnel);
        item.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            pressed = null;
            if (!dragging) return;
            e.Handled = true;   // otherwise it would also count as a click
            Finish();
            e.Pointer.Capture(null);
        }, RoutingStrategies.Tunnel);
        item.PointerCaptureLost += (_, _) =>
        {
            pressed = null;
            Finish();
        };

        void Finish()
        {
            if (!dragging) return;
            (dragging, item.Opacity) = (false, 1);
            changed();
        }
    }

    /// <summary>An item changes places once the pointer has passed the middle of its neighbour.</summary>
    private int Step(Control item, double y)
    {
        var at = list.Children.IndexOf(item);
        double Middle(int i) => list.Children[i].Bounds.Center.Y;
        return at > 0 && y < Middle(at - 1) ? -1 : at >= 0 && at < list.Children.Count - 1 && y > Middle(at + 1) ? 1 : 0;
    }
}
