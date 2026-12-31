using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Heron.ClientFramework.Shell;

public partial class SidebarTree
{
    private sealed class Drag(IPointer pointer, ISidebarItem item, Point origin, Size surfaceSize, Point grabOffset,
        double contentLeft, Window? owner)
    {
        public IPointer Pointer { get; } = pointer;
        public ISidebarItem Source { get; } = item;
        public Size SurfaceSize { get; } = surfaceSize;
        public Point GrabOffset { get; } = grabOffset;
        public double ContentLeft { get; } = contentLeft;
        public Window? Owner { get; } = owner;
        public Point Position { get; set; } = origin;
        public bool Started { get; set; }
        public int Scroll { get; set; }
        public Vector Offset { get; set; }
        public ISidebarItem? Target { get; set; }
        public string? Placement { get; set; }
    }

    private Drag? _drag;
    private readonly TranslateTransform _previewPosition = new();
    private readonly DispatcherTimer _autoScroll = new();

    private void SetupDrag()
    {
        DragPreview.RenderTransform = _previewPosition;
        AddHandler(PointerPressedEvent, StartDrag, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, MoveDrag, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, EndDrag, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape || _drag is not { Started: true }) return;
            e.Handled = true;
            ClearDrag();
        }, RoutingStrategies.Tunnel);
        PointerCaptureLost += (_, e) =>
        {
            if (_drag?.Pointer == e.Pointer && e.Pointer.Captured != this) ClearDrag();
        };
        DetachedFromVisualTree += (_, _) => ClearDrag();
        _autoScroll.Tick += ScrollDrag;
    }

    private void StartDrag(object? sender, PointerPressedEventArgs e)
    {
        ClearDrag();
        if (e.Pointer.Type != PointerType.Mouse || e.ClickCount != 1 ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var button = (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true);
        if (button?.DataContext is not ISidebarItem { Draggable: true } row || !button.Classes.Contains("row")) return;
        var surface = button.FindAncestorOfType<Border>(includeSelf: false, predicate: b => b.Classes.Contains("surface"));
        var surfaceSize = surface is { Bounds.Width: > 0, Bounds.Height: > 0 }
            ? surface.Bounds.Size
            : new Size(Math.Max(0, RowScroll.Bounds.Width - 6), row.IsGroup ? 36 : 32);
        var grabOffset = surface != null
            ? e.GetPosition(surface)
            : new Point(surfaceSize.Width / 2, surfaceSize.Height / 2);
        var contentLeft = row.Indent.Left + (button.Classes.Contains("withStatus") ? 25 : 9);
        _drag = new(e.Pointer, row, e.GetPosition(RowScroll), surfaceSize, grabOffset, contentLeft,
            TopLevel.GetTopLevel(this) as Window);
        if (_drag.Owner != null) _drag.Owner.Deactivated += CancelDrag;
    }

    private void MoveDrag(object? sender, PointerEventArgs e)
    {
        if (_drag is not { } drag || drag.Pointer != e.Pointer) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) { ClearDrag(); return; }
        var point = e.GetPosition(RowScroll);
        if (!drag.Started)
        {
            var delta = point - drag.Position;
            if (Math.Abs(delta.X) < 6 && Math.Abs(delta.Y) < 6) return;
            e.Pointer.Capture(this);
            if (drag != _drag || e.Pointer.Captured != this) { ClearDrag(); return; }
            drag.Started = true;
            drag.Offset = RowScroll.Offset;
            RowScroll.LayoutUpdated += RefreshDropPosition;
            RowList.Classes.Add("dragging");
            DragPreview.Width = drag.SurfaceSize.Width;
            DragPreview.Height = drag.SurfaceSize.Height;
            DragPreview.Padding = new Thickness(drag.ContentLeft, 0, 8, 0);
            DragIcon.Content = RowIcon(drag.Source, detail: false);
            DragTitle.Text = drag.Source.Title;
            DragTitle.FontSize = drag.Source.IsGroup ? 14 : 13;
            DragTitle.FontWeight = drag.Source.IsGroup ? FontWeight.SemiBold : FontWeight.Normal;
            DragPreview.IsVisible = true;
            DragHintBar.IsVisible = true;
        }
        e.Handled = true;
        drag.Position = point;
        UpdateFeedback(drag);
        var size = RowScroll.Bounds.Size;
        var direction = !new Rect(size).Contains(point) ? 0 : point.Y < 24 ? -1 : point.Y > size.Height - 24 ? 1 : 0;
        if (direction == drag.Scroll) return;
        drag.Scroll = direction;
        _autoScroll.Stop();
        if (direction == 0) return;
        _autoScroll.Interval = TimeSpan.FromMilliseconds(260);
        _autoScroll.Start();
    }

    private (ISidebarItem? Item, string? Placement) HitDrop(ISidebarItem source, Point point)
    {
        if (!new Rect(RowScroll.Bounds.Size).Contains(point)) return default;
        // During auto-scroll the compositor can still hit-test against the preceding frame.
        foreach (var container in RowList.GetRealizedContainers())
        {
            if (container is not ContentPresenter { Child: Panel { DataContext: ISidebarItem target } entry } ||
                !entry.Classes.Contains("entry") || !entry.IsEffectivelyVisible ||
                RowScroll.TranslatePoint(point, entry) is not { } local ||
                !new Rect(entry.Bounds.Size).Contains(local)) continue;
            if (!CanMove(source, target)) return default;
            if (DropInside(source, target)) return (target, "inside");
            return (target, local.Y < entry.Bounds.Height / 2 ? "before" : "after");
        }
        return default;
    }

    private void UpdateFeedback(Drag drag, bool refresh = false)
    {
        var p = drag.Position;
        var size = RowScroll.Bounds.Size;
        var width = drag.SurfaceSize.Width > 0 ? Math.Min(drag.SurfaceSize.Width, size.Width) : Math.Max(0, size.Width - 6);
        var height = drag.SurfaceSize.Height;
        DragPreview.Width = width;
        _previewPosition.X = Math.Clamp(p.X - drag.GrabOffset.X, 0, Math.Max(0, size.Width - width));
        _previewPosition.Y = Math.Clamp(p.Y - drag.GrabOffset.Y, 0, Math.Max(0, size.Height - height));
        var (target, placement) = HitDrop(drag.Source, p);
        if (!refresh && DragAction.Text != null && ReferenceEquals(drag.Target, target) && drag.Placement == placement) return;
        drag.Target = target;
        drag.Placement = placement;
        DragAction.Text = MoveHint(drag.Source, target, placement);
        var allowed = target != null;
        DragPreview.Classes.Set("allowed", allowed);
        DragHintBar.Classes.Set("allowed", allowed);
        Cursor = new Cursor(allowed ? StandardCursorType.Hand : StandardCursorType.No);
        MarkRows(drag);
    }

    private void MarkRows(Drag? drag)
    {
        // Limit feedback to realized items, including containers recycled during edge scrolling.
        foreach (var container in RowList.GetRealizedContainers())
        {
            if (container is not ContentPresenter { Child: Panel { DataContext: ISidebarItem row } panel } ||
                !panel.Classes.Contains("entry")) continue;
            var active = ReferenceEquals(row, drag?.Target);
            panel.Classes.Set("dragSource", drag != null && row.Id == drag.Source.Id && row.IsGroup == drag.Source.IsGroup);
            panel.Classes.Set("dropTarget", drag != null && row.IsGroup && CanMove(drag.Source, row));
            panel.Classes.Set("activeGroup", row.IsGroup && drag?.Target is { } target && IsDropGroup(row, target));
            panel.Classes.Set("inside", active && drag?.Placement == "inside");
            panel.Classes.Set("before", active && drag?.Placement == "before");
            panel.Classes.Set("after", active && drag?.Placement == "after");
        }
    }

    private void RefreshDropPosition(object? sender, EventArgs e)
    {
        // The pointer can stay still while the virtualized list scrolls underneath it.
        if (_drag is not { Started: true } drag || drag.Offset == RowScroll.Offset) return;
        drag.Offset = RowScroll.Offset;
        UpdateFeedback(drag, true);
    }

    private void ScrollDrag(object? sender, EventArgs e)
    {
        if (_drag is not { Started: true } drag) { _autoScroll.Stop(); return; }
        _autoScroll.Interval = TimeSpan.FromMilliseconds(60);
        var before = RowScroll.Offset;
        if (drag.Scroll < 0) RowScroll.LineUp();
        else RowScroll.LineDown();
        if (RowScroll.Offset == before) _autoScroll.Stop();
    }

    private void CancelDrag(object? sender, EventArgs e) => ClearDrag();

    private void ClearDrag()
    {
        if (_drag is not { } drag) return;
        _drag = null;
        if (drag.Owner != null) drag.Owner.Deactivated -= CancelDrag;
        if (!drag.Started) return;
        _autoScroll.Stop();
        RowScroll.LayoutUpdated -= RefreshDropPosition;
        RowList.Classes.Remove("dragging");
        MarkRows(null);
        DragPreview.IsVisible = false;
        DragPreview.Classes.Remove("allowed");
        DragIcon.Content = null;
        DragHintBar.IsVisible = false;
        DragHintBar.Classes.Remove("allowed");
        DragAction.Text = null;
        Cursor = Cursor.Default;
        if (drag.Pointer.Captured == this) drag.Pointer.Capture(null);
    }

    private async void EndDrag(object? sender, PointerReleasedEventArgs e)
    {
        if (_drag is not { } drag || drag.Pointer != e.Pointer) return;
        if (!drag.Started || drag.Pointer.Captured != this) { ClearDrag(); return; }
        e.Handled = true;
        var (target, placement) = HitDrop(drag.Source, e.GetPosition(RowScroll));
        ClearDrag();
        if (target != null && placement != null)
            await Dispatch(SidebarActionKind.Move, drag.Source, placement, target);
    }
}
