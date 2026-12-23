using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;

namespace Syno.TableView.Body;

/// <summary>
/// Section 16's row drag while it runs: the order it started from, the rows it moves, and the
/// wheel that shows where they would go. Until it ends the rows do not scroll, and the mouse
/// wheel turns the drag's wheel wherever the pointer is in the window.
/// </summary>
internal sealed class Drag
{
    private readonly Table _table;

    /// <summary>The host's complete order at the start; a drop is offered only while it stands.</summary>
    private readonly Order.Entry[] _order;

    /// <summary>The order without the moving rows: the destinations.</summary>
    private readonly Order.Entry[] _remaining;

    private readonly HashSet<object> _moving;

    /// <summary>The moving rows' average position, where the wheel opens.</summary>
    private readonly double _average;

    private readonly Wheel _wheel;
    private readonly ScrollViewer? _scroller;
    private readonly ScrollMode _scrollMode;
    private readonly XamlRoot _root;
    private readonly UIElement _input;

    /// <summary>Kept because <c>RemoveHandler</c> finds a handler only by the delegate it was added with.</summary>
    private readonly PointerEventHandler _wheelTurned;

    private GestureKeys? _keys;

    /// <summary>The insertion place under the pointer among <see cref="_remaining"/>, or null for none.</summary>
    private int? _gap;

    /// <param name="table">The table whose rows move.</param>
    /// <param name="order">The host's complete order.</param>
    /// <param name="packet">The rows that move, in ascending order; at least one.</param>
    /// <param name="scroller">The rows' scroll viewer.</param>
    internal Drag(Table table, Order.Entry[] order, Order.Entry[] packet, ScrollViewer? scroller)
    {
        _table = table;
        _order = order;
        Packet = packet.Select(entry => entry.Item).ToArray();
        _moving = new HashSet<object>(Packet, table.Identity);
        _remaining = order.Where(entry => !_moving.Contains(entry.Item)).ToArray();
        _average = packet.Average(entry => (double)entry.Position);
        _wheel = new Wheel(table, packet.Length);
        _wheelTurned = OnWheelTurned;
        _root = table.XamlRoot;
        _input = _root.Content;
        _scroller = scroller;
        _scrollMode = scroller?.VerticalScrollMode ?? default;
    }

    /// <summary>The rows that move, in ascending order.</summary>
    internal IReadOnlyList<object> Packet { get; }

    internal bool Moves(object item) => _moving.Contains(item);

    /// <param name="origin">The press position in the window, which the wheel opens beside.</param>
    internal void Begin(Point origin)
    {
        if (_scroller is not null)
        {
            _scroller.VerticalScrollMode = ScrollMode.Disabled;
        }

        _wheel.Begin(_remaining, _average, origin);
        _input.AddHandler(UIElement.PointerWheelChangedEvent, _wheelTurned, handledEventsToo: true);
        _keys = new GestureKeys(_table, OnKey);
        _root.Changed += OnRootChanged;
        ShowGap(null);
    }

    internal void End()
    {
        _wheel.End();
        if (_scroller is not null)
        {
            _scroller.VerticalScrollMode = _scrollMode;
        }

        _input.RemoveHandler(UIElement.PointerWheelChangedEvent, _wheelTurned);
        _keys?.Stop();
        _root.Changed -= OnRootChanged;
        Announce(string.Empty);
    }

    /// <summary>Show the destination again, in the table's current language.</summary>
    internal void RefreshText() => ShowGap(_gap);

    /// <param name="point">The pointer's position in the window.</param>
    internal void Track(Point point) => ShowGap(_wheel.Track(point));

    /// <summary>
    /// <paramref name="order"/> still has the entries the drag started from, and every moving row
    /// can still move.
    /// </summary>
    internal bool IsCurrent(Order.Entry[] order) =>
        Packet.All(_table.IsInteractive)
        && order.Length == _order.Length
        && order.Zip(_order).All(pair =>
            ReferenceEquals(pair.First.Item, pair.Second.Item)
            && pair.First.Position == pair.Second.Position);

    /// <summary>
    /// The request a drop at the last tracked place makes, or null when that place is outside
    /// every gap or leaves the order as it is.
    /// </summary>
    internal ReorderRequestedEventArgs? Drop()
    {
        if (_gap is not int gap)
        {
            return null;
        }

        IEnumerable<object> moved = _remaining.Take(gap).Select(entry => entry.Item)
            .Concat(Packet)
            .Concat(_remaining.Skip(gap).Select(entry => entry.Item));
        return moved.SequenceEqual(_order.Select(entry => entry.Item), _table.Identity)
            ? null
            : new ReorderRequestedEventArgs(Packet, gap < _remaining.Length ? _remaining[gap].Item : null);
    }

    private void OnWheelTurned(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        var point = e.GetCurrentPoint(null);
        if (!point.Properties.IsHorizontalMouseWheel)
        {
            ShowGap(_wheel.Scroll(point.Properties.MouseWheelDelta, point.Position));
        }
    }

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => _table.CancelDrag();

    /// <summary>
    /// A key can change the selection or focus, and a drop would then move rows other than the
    /// selected ones, so any key but a modifier ends the drag.
    /// </summary>
    private void OnKey(VirtualKey key)
    {
        if (key is not (VirtualKey.Shift or VirtualKey.Control or VirtualKey.Menu))
        {
            _table.CancelDrag();
        }
    }

    private void ShowGap(int? gap)
    {
        _gap = gap;
        string destination =
            _remaining.Length == 0 ? _table.Strings.NothingToMove
            : gap is not int index ? _table.Strings.ChoosePosition
            : index == _remaining.Length ? _table.Strings.DropAtEnd
            : _table.Strings.DropBeforeRow(_remaining[index].Position);
        _wheel.RefreshText(destination);
        Announce(destination);
    }

    /// <summary>Tell a screen reader the destination when it changes.</summary>
    private void Announce(string destination)
    {
        if (AutomationProperties.GetItemStatus(_table) == destination)
        {
            return;
        }

        AutomationProperties.SetItemStatus(_table, destination);
        if (destination.Length > 0)
        {
            FrameworkElementAutomationPeer
                .FromElement(_table)
                ?.RaiseNotificationEvent(
                    AutomationNotificationKind.Other,
                    AutomationNotificationProcessing.MostRecent,
                    destination,
                    "TableViewRowDrag"
                );
        }
    }
}
