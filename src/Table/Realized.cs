using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Syno.TableView;

/// <summary>
/// The rows the list holds containers for: which positions they are, which row each container
/// shows, and what the host reads of them (<see cref="RealizedItems"/>).
/// </summary>
public sealed partial class Table
{
    /// <summary>
    /// <see cref="RealizedIndices"/> as last read, or null once a container's row, a view change or
    /// the template may have changed them.
    /// </summary>
    private IReadOnlyList<int>? _realized;

    /// <summary>
    /// The view positions the list is holding a container for. Everywhere else it keeps nothing but
    /// the count and reads the row when it realizes the position, so those are the only positions a
    /// reorder has to be announced at.
    /// </summary>
    /// <remarks>
    /// Read from the panel's children rather than from <c>FirstCacheIndex</c> to
    /// <c>LastCacheIndex</c>. A pinned container — the focused row's, above all — lives outside that
    /// range, and so does one the panel has not recycled yet: the comment in
    /// <see cref="Body.Marquee"/> records a container still answering for row 0 after the range had
    /// moved to 51..73. Changing a row quietly under a container that still answers for its index is
    /// the one failure this must not have, so the test is deliberately generous: a container counts
    /// if it names an index and the list hands that index back to it.
    /// <para>
    /// The answer is kept until it can have changed: the list raises
    /// <c>ContainerContentChanging</c> for every container it fills or recycles, and the view's own
    /// notices move indices. A walk of the panel costs two native calls per container, and every
    /// preparation asked twice.
    /// </para>
    /// </remarks>
    private IReadOnlyList<int> RealizedIndices()
    {
        if (_realized is not null)
        {
            return _realized;
        }

        if (_surface?.ItemsPanelRoot is not Panel panel)
        {
            return Array.Empty<int>();
        }

        List<int> indices = new(panel.Children.Count);
        foreach (UIElement child in panel.Children)
        {
            int index = _surface.IndexFromContainer(child);
            if (index >= 0 && ReferenceEquals(_surface.ContainerFromIndex(index), child))
            {
                indices.Add(index);
            }
        }

        indices.Sort();
        _realized = indices;
        return indices;
    }

    /// <summary>
    /// How many leading positions the list's cache reaches: the visible rows and the cache around
    /// them, without a pinned container far from them.
    /// </summary>
    /// <remarks>
    /// Never more than the positions the list knows. The panel reports its last layout, and an
    /// update that removed rows inside the cache can be followed by the next preparation before
    /// the panel lays out again; a reach past the list's count would announce a change at a
    /// position the list has not been told of, which the view refuses with an exception.
    /// </remarks>
    private int Reach() =>
        _surface?.ItemsPanelRoot is ItemsStackPanel rows && rows.LastCacheIndex >= 0
            ? Math.Min(rows.LastCacheIndex + 1, _view.Count)
            : 0;

    /// <summary>Set while a refresh of <see cref="RealizedItems"/> waits on the queue.</summary>
    private bool _realizing;

    private readonly List<object> _realizedRead = [];

    /// <summary>
    /// The items whose rows the table realizes, in view order: the visible rows, about a quarter
    /// viewport above and below them, and the row that holds keyboard focus. A host that loads
    /// data only for rows on screen reads these. Empty while the table is out of the tree.
    /// </summary>
    public IReadOnlyList<object> RealizedItems { get; private set; } = Array.Empty<object>();

    /// <summary>
    /// Raised with the new <see cref="RealizedItems"/> after a scroll, a size change, a view
    /// change or a focus move changed them, once for all the rows one layout pass realized.
    /// </summary>
    public event EventHandler<IReadOnlyList<object>>? RealizedItemsChanged;

    /// <summary>
    /// Show in each realized container the row the view now holds at its position, where the
    /// reconcile put a new instance of the same row, or a different list's row, without a
    /// notification. The container keeps its place, and its row element rebinds through its
    /// <c>DataContext</c>.
    /// </summary>
    /// <remarks>
    /// The list still records the <see cref="Body.Placement"/> it was given for that container, and
    /// its <c>ItemFromContainer</c> and <c>ContainerFromItem</c> answer from that record, so the
    /// table finds rows and containers by view position instead: see <see cref="RowItem"/> and
    /// <see cref="RowContainer"/>. A container on a vacant position shows no row.
    /// </remarks>
    /// <param name="first">The first position rebound now.</param>
    /// <param name="end">
    /// The position after the last one rebound now. Positions outside <paramref name="first"/> to
    /// here are left for <see cref="QueueRebind"/>.
    /// </param>
    private void RebindRows(int first = 0, int end = int.MaxValue)
    {
        bool left = false;
        foreach (int index in RealizedIndices())
        {
            if (index < first || index >= end)
            {
                left = true;
                continue;
            }

            if (_surface?.ContainerFromIndex(index) is ContentControl container)
            {
                object? row = index < View.Count ? View[index] : null;
                if (!ReferenceEquals(Body.Placement.RowOf(container.Content), row))
                {
                    container.Content = row;
                }
            }
        }

        if (left)
        {
            QueueRebind();
        }
    }

    /// <summary>Set while held containers off screen wait for <see cref="RebindRows"/>.</summary>
    private bool _rebinding;

    /// <summary>
    /// Show a flip's rows in the held containers off screen at low priority, after the rows on
    /// screen, or at once when the rows start to scroll (<see cref="OnRowsScrolling"/>).
    /// </summary>
    /// <remarks>
    /// The list holds half a viewport of rows past each edge of the screen, so about a third of
    /// its containers are off screen, and showing a row costs every cell its content and a
    /// measure. Rows nobody sees wait, and a click that switches again first drops them.
    /// </remarks>
    private void QueueRebind()
    {
        if (_rebinding)
        {
            return;
        }

        WatchScrolling();
        _rebinding = DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            FlushRebind
        );
    }

    private void FlushRebind()
    {
        if (!_rebinding)
        {
            return;
        }

        _rebinding = false;
        RebindRows();
    }

    /// <summary>The current instance of the row <paramref name="container"/> shows; see <see cref="RebindRows"/>.</summary>
    private object? RowItem(DependencyObject container)
    {
        int index = _surface?.IndexFromContainer(container) ?? -1;
        return index >= 0 && index < View.Count ? View[index] : null;
    }

    /// <summary>The realized container of <paramref name="item"/>'s row, found by identity; see <see cref="RebindRows"/>.</summary>
    private DependencyObject? RowContainer(object item)
    {
        int index = item is Body.Placement ? _view.IndexOf(item) : IndexInView(item);
        return index < 0 ? null : _surface?.ContainerFromIndex(index);
    }

    /// <summary>
    /// The row the container the list generated for <paramref name="generated"/> shows, or, where
    /// the list holds no container for it, that row's current instance; see <see cref="RebindRows"/>.
    /// </summary>
    internal object? ShownRow(object generated) =>
        _surface?.ContainerFromItem(generated) is { } container
            ? RowItem(container)
            : ResolveItem(generated is Body.Placement placement ? placement.Row : generated);

    /// <summary>
    /// What the list recorded for <paramref name="item"/>'s realized container, normally a
    /// <see cref="Body.Placement"/>, which an automation peer must name for the list to find that
    /// container; see <see cref="RebindRows"/>.
    /// </summary>
    internal object ContainerItem(object item) =>
        RowContainer(item) is { } container && _surface!.ItemFromContainer(container) is { } generated
            ? generated
            : item;

    private void OnRowsRealizing(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        _realized = null;
        QueueRealized();
        if (args.InRecycleQueue)
        {
            _view.Recycled(args.Item);
            return;
        }

        // One delegate for every container, so each registration reuses one native wrapper.
        args.RegisterUpdateCallback(_showCurrent ??= ShowCurrent);
    }

    private Windows.Foundation.TypedEventHandler<ListViewBase, ContainerContentChangingEventArgs>? _showCurrent;

    /// <summary>
    /// Put the view's row into a container the list filled from the placement it recorded. The list
    /// fills a container after the preparation event, or, for a placeholder shown while scrolling,
    /// in a later pass. An update in between gave the position a new instance or a different
    /// list's row (<see cref="RebindRows"/>), and the fill puts the placement's older row back.
    /// This corrects an empty fill too, should the list have recorded the placeholder
    /// an arriving row was announced as (<see cref="Body.View.CatchUp(long)"/>).
    /// </summary>
    /// <remarks>
    /// The list calls this after it has filled and measured the container, and measures it again
    /// afterwards, so the row element takes the new instance as its data context in the same
    /// pass. Setting the content from the row element's own <c>DataContextChanged</c> does not
    /// work: the list raises that while it applies the data context, and drops a change made
    /// there.
    /// </remarks>
    private void ShowCurrent(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer is ContentControl container
            && RowItem(container) is { } current && !ReferenceEquals(current, Body.Placement.RowOf(container.Content)))
        {
            container.Content = current;
        }
    }

    private void OnRowsResized(object sender, SizeChangedEventArgs args) => QueueRealized();

    private void OnRowsFocus(object sender, RoutedEventArgs args) => QueueRealized();

    private void QueueRealized()
    {
        if (_realizing)
        {
            return;
        }

        _realizing = true;
        // Low priority runs after the layout pass that moves the panel's cache range.
        DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () =>
            {
                _realizing = false;
                int? pinned = PinnedIndex();
                if (!_detached && _surface?.ItemsPanelRoot is ItemsStackPanel rows)
                {
                    _view.LetGo(rows.FirstCacheIndex, rows.LastCacheIndex, pinned);
                }

                List<object> items = ReadRealized(pinned);
                if (items.SequenceEqual(RealizedItems, ReferenceEqualityComparer.Instance))
                {
                    return;
                }

                RealizedItems = items.ToArray();
                RealizedItemsChanged?.Invoke(this, RealizedItems);
            }
        );
    }

    /// <summary>
    /// Read from the panel's cache range, not its children as <see cref="RealizedIndices"/> is:
    /// a container left from before a scroll keeps its old row without showing it. The list pins
    /// the focused row's container outside that range, so that row is added.
    /// </summary>
    /// <returns>
    /// A list this method reuses on its next call, because most reads find the rows unchanged.
    /// </returns>
    /// <param name="pinned">The position of the row that holds keyboard focus (<see cref="PinnedIndex"/>).</param>
    private List<object> ReadRealized(int? pinned)
    {
        List<object> items = _realizedRead;
        items.Clear();
        if (_detached || _surface?.ItemsPanelRoot is not ItemsStackPanel rows)
        {
            return items;
        }

        int first = rows.FirstCacheIndex;
        int last = Math.Min(rows.LastCacheIndex, View.Count - 1);
        for (int index = Math.Max(first, 0); index <= last; index++)
        {
            items.Add(View[index]);
        }

        if (pinned is int focused && focused < View.Count && (focused < first || focused > last))
        {
            items.Insert(focused < first ? 0 : items.Count, View[focused]);
        }

        return items;
    }

    /// <summary>The position of the row that holds keyboard focus, whose container the list pins.</summary>
    private int? PinnedIndex()
    {
        if (
            _surface is null
            || RowSurfaceFocusState() == FocusState.Unfocused
            || FocusManager.GetFocusedElement(XamlRoot) is not ListViewItem focused
        )
        {
            return null;
        }

        int index = _surface.IndexFromContainer(focused);
        return index >= 0 ? index : null;
    }

    /// <summary>
    /// The positions an update rebinds at once; <see cref="RebindRows"/> leaves the rest of the
    /// held containers for later. A flip shows its rows on screen first: a different list from its
    /// first row, unless a host's <see cref="ScrollTo"/> waits, and a new order where the screen is.
    /// </summary>
    private (int First, int End) RowsToRebind(Arrangement arrangement)
    {
        if (arrangement == Arrangement.DifferentList && _pendingScroll is null && ScreenRows() is int rows)
        {
            return (0, rows);
        }

        if (arrangement == Arrangement.NewOrder
            && _surface?.ItemsPanelRoot is ItemsStackPanel panel && panel.FirstVisibleIndex >= 0)
        {
            return (panel.FirstVisibleIndex, panel.LastVisibleIndex + 1);
        }

        return (0, int.MaxValue);
    }

    /// <summary>
    /// How many rows the screen shows, read from the last layout: the positions a different list
    /// shows once it starts at the top. Null before the list has laid out a row.
    /// </summary>
    private int? ScreenRows() =>
        _surface?.ItemsPanelRoot is ItemsStackPanel rows && rows.FirstVisibleIndex >= 0
            ? rows.LastVisibleIndex - rows.FirstVisibleIndex + 1
            : null;
}
