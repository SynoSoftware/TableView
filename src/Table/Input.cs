using System.Diagnostics;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace Syno.TableView;

/// <summary>
/// The row surface's input: its handlers, which row a pointer is on, and section 15's context
/// requests.
/// </summary>
public sealed partial class Table
{
    /// <summary>
    /// The handlers on the row surface, kept because <c>RemoveHandler</c> finds a handler only by
    /// the delegate it was added with.
    /// </summary>
    private (RoutedEvent Routed, object Handler)[] _rowHandlers = [];

    private ScrollViewer? _innerScrollViewer;

    /// <summary>
    /// Section 7's escape hatch for a custom interactive control the table cannot recognize. Set
    /// to false on the control's root or an ancestor inside a cell template.
    /// </summary>
    public static readonly DependencyProperty IsRowGestureEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsRowGestureEnabled",
            typeof(bool),
            typeof(Table),
            new PropertyMetadata(true)
        );

    /// <summary>Raised after the table has processed the input that invoked a row.</summary>
    public event EventHandler<ItemInvokedEventArgs>? ItemInvoked;

    /// <summary>
    /// Raised after the table has applied section 15's context mechanics, so a handler that reads
    /// <see cref="SelectedItems"/> sees the packet the menu will act on.
    /// </summary>
    public event EventHandler<ItemContextRequestedEventArgs>? ItemContextRequested;

    public static void SetIsRowGestureEnabled(DependencyObject element, bool value) =>
        element.SetValue(IsRowGestureEnabledProperty, value);

    public static bool GetIsRowGestureEnabled(DependencyObject element) =>
        (bool)element.GetValue(IsRowGestureEnabledProperty);

    private void AttachInput()
    {
        PreviewKeyDown += OnTablePreviewKeyDown;

        if (_surface is null)
        {
            return;
        }

        _rowHandlers =
        [
            (UIElement.PointerEnteredEvent, new PointerEventHandler(OnRowsPointerEntered)),
            (UIElement.PointerExitedEvent, new PointerEventHandler(OnRowsPointerExited)),
            (UIElement.PointerPressedEvent, new PointerEventHandler(OnRowsPointerPressed)),
            (UIElement.PointerMovedEvent, new PointerEventHandler(OnRowsPointerMoved)),
            (UIElement.PointerReleasedEvent, new PointerEventHandler(OnRowsPointerReleased)),
            (UIElement.PointerCanceledEvent, new PointerEventHandler(OnRowsPointerCanceled)),
            (UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnRowsPointerCaptureLost)),
            (UIElement.DoubleTappedEvent, new DoubleTappedEventHandler(OnRowsDoubleTapped)),
            (UIElement.TappedEvent, new TappedEventHandler(OnRowsTapped)),
        ];

        // The container handles pointer input first and marks it handled, so every one of these
        // must be registered with handledEventsToo.
        foreach ((RoutedEvent routed, object handler) in _rowHandlers)
        {
            _surface.AddHandler(routed, handler, handledEventsToo: true);
        }

        // Deliberately not handledEventsToo: a cell control that shows its own context flyout marks
        // this handled, and section 15 leaves that control its own menu.
        _surface.ContextRequested += OnRowsContextRequested;
    }

    private void DetachInput()
    {
        PreviewKeyDown -= OnTablePreviewKeyDown;
        CancelGesture();

        if (_surface is null)
        {
            return;
        }

        foreach ((RoutedEvent routed, object handler) in _rowHandlers)
        {
            _surface.RemoveHandler(routed, handler);
        }

        _rowHandlers = [];
        _surface.ContextRequested -= OnRowsContextRequested;

        _innerScrollViewer = null;
    }

    // ------------------------------------------------------------------ context requests

    /// <summary>
    /// Section 15's context invocation. The platform raises this for right-click, touch
    /// press-and-hold, Menu, and Shift+F10 alike, so the table needs no long-press timer of its own
    /// and no second keyboard path.
    /// </summary>
    private void OnRowsContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (
            _surface is null
            || HitTest(
                e.OriginalSource as DependencyObject,
                e.TryGetPosition(_surface, out Point pointer) ? pointer : null,
                out object? item
            ) == HitTarget.Suppressed
        )
        {
            return;
        }

        // Menu and Shift+F10 address the current row wherever row focus physically sits. A pointer
        // request that landed on no row is empty surface, and asks for nothing.
        if (item is null)
        {
            if (e.TryGetPosition(_surface, out _))
            {
                return;
            }

            item = _selection.Current;
        }

        if (item is null || RowContainer(item) is not FrameworkElement row)
        {
            return;
        }

        Point? relativePoint = e.TryGetPosition(row, out Point position) ? position : null;
        e.Handled = RequestRowContext(item, row, relativePoint);
    }

    /// <summary>Section 15's mechanics, completed before the request reaches the host.</summary>
    private bool RequestRowContext(
        object item,
        FrameworkElement placementTarget,
        Point? relativePoint
    )
    {
        if (!IsInteractive(item))
        {
            return false;
        }

        // A right button pressed during a left-button press would otherwise leave the arbiter armed,
        // and its release would then re-select over this request's selection.
        CancelGesture();
        SelectForContext(item);
        Selection packet = CommitSelection();

        if (
            _detached
            || !IsInteractive(item)
            || !SameSelection(packet, Selection)
            || !ReferenceEquals(ResolveItem(item), item)
            || _surface is null
            || !ReferenceEquals(RowItem(placementTarget), item)
        )
            return true;

        IReadOnlyList<Popup> open = OpenPopups();
        ItemContextRequested?.Invoke(
            this,
            new ItemContextRequestedEventArgs(item, packet.Items, placementTarget, relativePoint)
        );
        HoldForMenu(item, open);
        return true;
    }

    /// <summary>
    /// Walk from the input target up to the row surface. An interactive descendant, an explicit
    /// <c>IsRowGestureEnabled="False"</c> subtree, and the scroll bars all stop a table gesture; anything
    /// else that reaches the list without passing a container is empty row surface.
    /// </summary>
    /// <param name="position">The pointer's position on the row surface, or null without a pointer.</param>
    /// <remarks>
    /// While the list moves rows after a view change, a press can land on a row that is
    /// animating out, whose container has no index any more, or reach the surface through a row
    /// that is animating in. A row animating out is still visible, so the press targets it. A
    /// row animating in is invisible until <see cref="ArrivalDelay"/> after the frame that laid it
    /// out, and a press there landed on a place that looked empty, so it targets nothing and
    /// clears nothing; after that, the press targets the row.
    /// </remarks>
    private HitTarget HitTest(DependencyObject? source, Point? position, out object? item)
    {
        item = null;
        if (_surface is null)
        {
            return HitTarget.Suppressed;
        }

        DependencyObject? node = source;
        while (node is not null && !ReferenceEquals(node, _surface))
        {
            if (node is ListViewItem container)
            {
                item =
                    RowItem(container)
                    ?? (Body.Placement.RowOf(container.Content) is { } shown ? ResolveItem(shown) : null);
                return item is null ? HitTarget.Suppressed : HitTarget.Row;
            }

            if (node is ScrollBar || !GetIsRowGestureEnabled(node))
            {
                return HitTarget.Suppressed;
            }

            if (OwnsInput(node))
            {
                return HitTarget.Suppressed;
            }

            node = VisualTreeHelper.GetParent(node);
        }

        if (node is null)
        {
            return HitTarget.Suppressed;
        }

        item = position is Point at ? RowAt(at) : null;
        if (item is null)
        {
            return HitTarget.EmptySurface;
        }

        if (_layoutPending || Stopwatch.GetElapsedTime(_laidOutAt) < ArrivalDelay)
        {
            item = null;
            return HitTarget.Suppressed;
        }

        return HitTarget.Row;
    }

    /// <summary>
    /// The row the list has laid out under <paramref name="position"/> on the row surface, from
    /// the layout rather than hit testing, which skips a row that is animating in.
    /// </summary>
    private object? RowAt(Point position)
    {
        if (_surface?.ItemsPanelRoot is not ItemsStackPanel rows || rows.FirstVisibleIndex < 0)
        {
            return null;
        }

        Point point = _surface.TransformToVisual(rows).TransformPoint(position);
        int last = Math.Min(rows.LastVisibleIndex, View.Count - 1);
        for (int index = rows.FirstVisibleIndex; index <= last; index++)
        {
            if (_surface.ContainerFromIndex(index) is not FrameworkElement container)
            {
                continue;
            }

            // A row is only as wide as its columns; beside them is empty surface.
            Rect slot = LayoutInformation.GetLayoutSlot(container);
            if (
                point.Y >= slot.Top
                && point.Y < slot.Bottom
                && point.X >= slot.Left
                && point.X < slot.Left + container.ActualWidth
            )
            {
                return View[index];
            }
        }

        return null;
    }

    /// <summary>
    /// Whether a position relative to <paramref name="element"/> is on it. The right and bottom
    /// edges are outside, as in WinUI's hit test; <c>Rect.Contains</c> counts them inside, so a
    /// pointer that left through one would still be over the element.
    /// </summary>
    internal static bool Covers(FrameworkElement element, Point position) =>
        position.X >= 0
        && position.X < element.ActualWidth
        && position.Y >= 0
        && position.Y < element.ActualHeight;

    /// <summary>
    /// Section 7: a button, editor, selector or toggle in a cell or a header owns its own input,
    /// even when its template turns its tab stop off. Any other tab stop is treated the same.
    /// Passive controls such as <c>ProgressBar</c> stay part of the surface around them.
    /// </summary>
    internal static bool OwnsInput(DependencyObject node) =>
        node is ButtonBase or TextBox or PasswordBox or RichEditBox or Selector or Slider
            or ToggleSwitch or NumberBox or AutoSuggestBox or CalendarDatePicker or DatePicker
            or TimePicker or RatingControl
        || node is Control { IsTabStop: true };

    /// <summary>
    /// Section 19: resizing, column and row drags and the marquee are mouse and pen gestures, and
    /// touch keeps the platform's own scrolling, selection and press-and-hold.
    /// </summary>
    internal static bool IsMouseOrPen(PointerDeviceType type) =>
        type is PointerDeviceType.Mouse or PointerDeviceType.Pen;

    private ScrollViewer? InnerScrollViewer()
    {
        if (_innerScrollViewer is not null || _surface is null)
        {
            return _innerScrollViewer;
        }

        _innerScrollViewer = FindDescendant<ScrollViewer>(_surface);
        return _innerScrollViewer;
    }

    private static T? FindDescendant<T>(DependencyObject root)
        where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }

            if (FindDescendant<T>(child) is T deeper)
            {
                return deeper;
            }
        }

        return null;
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
}
