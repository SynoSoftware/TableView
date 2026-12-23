using Microsoft.UI.Xaml;
using Windows.Foundation;

namespace Syno.TableView;

/// <summary>Section 16's row drag: which rows can be dragged, and the request a drop makes.</summary>
public sealed partial class Table
{
    private Order? _order;

    /// <summary>The row drag under way, or null.</summary>
    private Body.Drag? _drag;

    /// <summary>
    /// Whether dragging the selected rows would move any. Every selected row on screen asks, and
    /// the answer can walk the whole selection, so it stands until the rows read their look again.
    /// </summary>
    private bool? _packetMoves;

    /// <summary>
    /// Requests a host-owned reorder after the gesture completes. TableView does not mutate
    /// the source or infer whether the host accepts the request.
    /// </summary>
    public event EventHandler<ReorderRequestedEventArgs>? ReorderRequested;

    /// <summary>
    /// Off by default, and the asymmetry with the marquee is sayable: a reorder is a domain request
    /// and means something only where the host owns an order, which most tables do not.
    /// </summary>
    public static readonly DependencyProperty CanReorderProperty = DependencyProperty.Register(
        nameof(CanReorder),
        typeof(bool),
        typeof(Table),
        new PropertyMetadata(false, OnReorderChanged)
    );

    public bool CanReorder
    {
        get => (bool)GetValue(CanReorderProperty);
        set => SetValue(CanReorderProperty, value);
    }

    /// <summary>
    /// Section 5.3: withdrawing reordering mid-drag cancels it, and raises no request. Either way
    /// the rows re-read whether they can be dragged, because the cursor they show says so.
    /// </summary>
    private static void OnReorderChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Table table)
        {
            return;
        }

        if (!(bool)e.NewValue)
        {
            table.CancelDrag();
        }

        table.RefreshRowVisuals();
    }

    internal void SetOrder(Order order)
    {
        if (_order is not null)
            throw ConfigurationError("An order is already configured.");
        _order = order;
    }

    /// <summary>Whether a drag may start on this row, asked of the host now.</summary>
    internal bool CanStartDrag(object item)
    {
        _packetMoves = null;
        return ShowsDraggable(item);
    }

    /// <summary>
    /// Whether the row shows the move cursor: <see cref="CanStartDrag"/>, with the selection's
    /// answer as the rows last read it.
    /// </summary>
    internal bool ShowsDraggable(object item)
    {
        if (_hierarchy is not null || _order is not { } order || !CanReorder || !IsInteractive(item))
            return false;
        return _selection.IsSelected(item)
            ? _packetMoves ??= order.CanReorder
                && SelectedItems.Any(selected => IsInteractive(selected) && order.Contains(selected))
            : order.Contains(item) && order.CanReorder;
    }

    internal bool IsDragging(object? item) => item is not null && _drag?.Moves(item) == true;

    private Point ToRoot(Point point) => _surface!.TransformToVisual(null).TransformPoint(point);

    private void BeginDrag(object item, Point origin)
    {
        Order.Entry[] order = _order!.Capture(Identity);
        HashSet<object> selected = new(_selection.IsSelected(item) ? SelectedItems : new[] { item }, Identity);
        Order.Entry[] packet = order
            .Where(entry => selected.Contains(entry.Item) && IsInteractive(entry.Item))
            .ToArray();
        // A host can number a row that its order does not list; then there is nothing to move.
        if (packet.Length == 0)
            return;

        _drag = new Body.Drag(this, order, packet, InnerScrollViewer());
        _drag.Begin(ToRoot(origin));
        RefreshRowVisuals();
    }

    /// <summary>End a drag whose destinations an update has made stale.</summary>
    private void ReconcileDrag()
    {
        if (_drag is not null && !IsDragCurrent(_drag))
            CancelGesture();
    }

    private bool IsDragCurrent(Body.Drag drag) =>
        CanReorder && _order is { } order && drag.IsCurrent(order.Capture(Identity));

    /// <param name="point">The drop position in the window.</param>
    private void CompleteDrag(Body.Drag drag, Point point)
    {
        drag.Track(point);
        ReorderRequestedEventArgs? request = IsDragCurrent(drag) ? drag.Drop() : null;
        CancelGesture();
        if (request is not null)
            ReorderRequested?.Invoke(this, request);
    }

    internal void CancelDrag()
    {
        if (_drag is not null)
            CancelGesture();
    }
}
