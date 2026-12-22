using System.Collections;
using System.Collections.Specialized;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Syno.TableView;

/// <summary>
/// A hierarchy table's updates. The UI thread gathers what the host and the person changed into a
/// <see cref="Body.Tree.Request"/>; the preparation worker grows the next tree from it; the UI
/// thread then shows that tree, telling the list only what changed among the rows it holds. The
/// flat pipeline (<see cref="Body.Projection"/>, <see cref="Body.Slots"/>, <see cref="Body.Changes"/>)
/// serves flat tables only.
/// </summary>
public sealed partial class Table
{
    private Hierarchy? _hierarchy;

    /// <summary>What the next preparation of the hierarchy changes.</summary>
    private Body.Tree.Request? _growth;

    /// <summary>The sort the hierarchy was last asked to show, so any change of it reaches the tree.</summary>
    private (Column? Column, SortDirection Direction) _treeOrder = (null, SortDirection.Ascending);

    /// <summary>The table's sort when the tree last took one, which a refused sort goes back to.</summary>
    private (EffectiveColumn? Column, SortDirection Direction) _shownSort = (null, SortDirection.Ascending);

    /// <summary><see cref="Withdraw"/> ran while a preparation was growing the tree.</summary>
    private bool _rootsWithdrawn;

    /// <summary>Rows whose sort keys wait for the next settle, and whether every row's do.</summary>
    private HashSet<object>? _waitingKeys;

    private bool _allKeysWaiting;

    /// <summary>
    /// Rows whose notifying children are copied when the next preparation starts, so a collection
    /// that raises many notices in one turn is copied once.
    /// </summary>
    private HashSet<object>? _uncopied;

    /// <summary>
    /// What refused requests asked for, without their sort, tried again on its own after the next
    /// change (<see cref="TakeRefused"/>), so a person's expansion or a collection that does not
    /// notify again is not lost with it, and it never holds back a later request.
    /// </summary>
    private Body.Tree.Request? _refused;

    /// <summary>Counts the changes asked of the tree, so a refused request is tried again only after a later one.</summary>
    private long _treeChanges;

    /// <summary>The <see cref="_treeChanges"/> that <see cref="_refused"/> last took in.</summary>
    private long _refusedAt;

    internal Hierarchy? Hierarchy => _hierarchy;

    internal void SetHierarchy(Hierarchy hierarchy)
    {
        if (_hierarchy is not null)
            throw ConfigurationError("A table has one hierarchy.");
        _hierarchy = hierarchy;
        hierarchy.Start(_identity);
        _growth = new(_identity);
        _waitingKeys = new(_identity);
        _uncopied = new(_identity);
        _view.Flip(hierarchy.Tree);
        _source.Hierarchy = hierarchy;
        hierarchy.ChildrenChanged += (_, parent) =>
        {
            if (!DispatcherQueue.HasThreadAccess)
                throw ConfigurationError("Hierarchy updates must use the table's UI thread.");
            _uncopied!.Add(parent);
            RebuildView();
        };
    }

    internal bool IsHierarchyColumn(Column column) => ReferenceEquals(_hierarchy?.Column, column);

    private void RebuildTree(IReadOnlyList<object>? snapshot, bool sortChanged)
    {
        var growth = _growth!;
        if (snapshot is not null)
        {
            _source.Accept(snapshot);
            growth.Roots = snapshot;
        }

        if (!_schemaCaptured)
            return;
        _treeChanges++;
        _sortChangedPending |= sortChanged;
        (Column? Column, SortDirection Direction) order = SortsLocally
            ? (_sortColumn!.Column, _sortDirection)
            : (null, SortDirection.Ascending);
        if (sortChanged || order != _treeOrder)
        {
            _treeOrder = order;
            growth.Sorts = true;
            growth.Sort = order.Column is { SortKeys: { } keys } ? new(keys, order.Direction) : null;
        }

        if (_viewReady?.Task.IsCompleted != false)
            _viewReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_preparingView && !_detached)
            PrepareTree();
    }

    private async void PrepareTree()
    {
        _preparingView = true;
        try
        {
            // Every request made in this turn reaches the rows in one preparation.
            await Task.Yield();
            while (!_detached)
            {
                long taken = _treeChanges;
                Body.Tree.Request? request = TakeGrowth();
                bool retry = request is null;
                request ??= TakeRefused();
                if (request is null)
                    break;
                bool caused = !retry && _personChange == PersonChange.Pending;
                bool sortChanged = !retry && _sortChangedPending;
                if (!retry)
                    _sortChangedPending = false;
                var order = _treeOrder;
                var sort = (_sortColumn, _sortDirection);
                _rootsWithdrawn = false;
                Body.Tree.Grown grown;
                List<object> observed = [];
                try
                {
                    grown = await GrowWhole(request, observed);
                }
                catch (Exception error)
                {
                    // A hierarchy that breaks the rules of hierarchy.md changes nothing shown, the
                    // sort included. What the request asked for is tried again after the next
                    // change, because it would fail at once until the host corrects the rows. A
                    // retry that fails again faulted ViewReady the first time.
                    Unfollow(observed);
                    if (request.Sorts && _treeOrder == order)
                        RestoreSort();
                    request.Sorts = false;
                    request.Sort = null;
                    Refuse(request, taken);
                    if (!retry)
                        _viewReady?.TrySetException(error);
                    continue;
                }

                if (_detached || (_rootsWithdrawn && request.Roots is not null))
                {
                    // The tree the worker grew is not shown, because its roots were withdrawn or
                    // the table is not shown. It is grown again from the same request, with what
                    // arrived meanwhile, at once or when the table is shown again.
                    Unfollow(observed);
                    if (_rootsWithdrawn)
                        request.Roots = null;
                    request.Merge(_growth!);
                    _growth = request;
                    _sortChangedPending |= sortChanged;
                    continue;
                }

                if (request.Sorts)
                    _shownSort = sort;
                // Shown roots replace the roots a refused request still holds.
                if (request.Roots is not null && _refused is { } refused)
                    refused.Roots = null;
                ApplyTree(grown, request, caused, sortChanged);
            }

            // A selection the host set while the tree was prepared waits for an update that shows
            // rows, and a preparation may end without one.
            if (!_detached && _pendingSelection is not null)
                ReconcileSelection(FocusState.Unfocused, null, visuals: false);
            if (_detached)
                _viewReady?.TrySetCanceled();
            else
                _viewReady?.TrySetResult();
        }
        catch (Exception error)
        {
            _viewReady?.TrySetException(error);
            throw;
        }
        finally
        {
            _preparingView = false;
            if (_fillPending && !_detached)
            {
                _fillPending = false;
                QueueFill();
                InvalidateMeasure();
            }
            if (!_detached)
            {
                ApplyPendingScroll();
                if (!_layoutPending)
                    Reveal();
                QueueCatchUp();
            }
        }
    }

    /// <summary>
    /// Grow the next tree on the worker from a request, then from the notifying children of the
    /// rows it captured, which only the UI thread reads, until no captured row has any left to
    /// read. The tree is then shown whole, or refused whole when the hierarchy breaks the rules of
    /// hierarchy.md, and a row's children are known before the row is shown, so its expander is
    /// there from the start.
    /// </summary>
    /// <param name="observed">Rows whose collections this growth started to follow, which <see cref="Unfollow"/> releases if the tree is not shown.</param>
    private async Task<Body.Tree.Grown> GrowWhole(Body.Tree.Request request, List<object> observed)
    {
        Hierarchy hierarchy = _hierarchy!;
        Type? rowType = _rowType;
        Body.Tree tree = hierarchy.Tree;
        bool expandable = hierarchy.HasChildren;
        Body.Tree.Grown grown = await Task.Run(() => tree.Grow(request, hierarchy, rowType, expandable));
        bool deepened = false;
        while (grown.Uncopied.Count > 0 && !_detached)
        {
            Body.Tree.Request deeper = new(_identity);
            foreach (object row in grown.Uncopied)
            {
                if (CopyChildren(row, grown.Tree, deeper))
                    observed.Add(row);
            }

            if (deeper.IsEmpty)
            {
                // Every copied collection is empty, as the worker would find it.
                grown = grown with { Uncopied = [] };
                break;
            }

            deeper.Observes = hierarchy.Observes;
            Body.Tree next = grown.Tree;
            bool known = grown.Shown.Expandable;
            grown = grown.Then(await Task.Run(() => next.Grow(deeper, hierarchy, rowType, known)));
            deepened = true;
        }

        // New roots that shared no captured row may share rows the later stages captured below
        // them; only a list that shares no row the list shows may take the rows without notices.
        if (grown.Shown.IsDifferentList && deepened)
        {
            Body.Tree grownTree = grown.Tree;
            if (await Task.Run(() => tree.SharesShownRow(grownTree)))
                grown = grown with { Shown = grown.Shown with { IsDifferentList = false } };
        }

        return grown;
    }

    /// <summary>Stop following the collections of rows a growth observed that the shown tree does not hold.</summary>
    private void Unfollow(List<object> observed)
    {
        foreach (object row in observed)
        {
            if (_hierarchy!.Tree.Find(row) is null)
                _hierarchy.Release(row);
        }
    }

    /// <summary>
    /// Show the sort the tree's rows have again after the tree refused a new one, as a flat
    /// table's sort setter leaves the table unchanged when a key fails.
    /// </summary>
    private void RestoreSort()
    {
        if (_shownSort == (_sortColumn, _sortDirection))
            return;
        (_sortColumn, _sortDirection) = _shownSort;
        _treeOrder = SortsLocally ? (_sortColumn!.Column, _sortDirection) : (null, SortDirection.Ascending);
        _headerStrip?.Panel?.RefreshHeader();
        RaiseLayoutChanged(LayoutChange.Sort);
    }

    /// <summary>
    /// Drop roots that wait for a preparation, and the roots of the one in flight, because the
    /// person withdrew the source they came from (<see cref="Withdraw"/>).
    /// </summary>
    private void WithdrawRoots()
    {
        _growth!.Roots = null;
        if (_refused is { } refused)
            refused.Roots = null;
        _rootsWithdrawn = _preparingView;
    }

    /// <summary>Keep what a refused request asked for, to try again after the next change.</summary>
    /// <param name="taken">The <see cref="_treeChanges"/> when the request was taken.</param>
    private void Refuse(Body.Tree.Request request, long taken)
    {
        if (_refused is { } earlier)
            earlier.Merge(request);
        else
            _refused = request;
        _refusedAt = taken;
    }

    /// <summary>
    /// What refused requests asked for, as a request of its own, once a change has been asked of
    /// the tree since; otherwise null. Its notifying collections are copied again, because a copy
    /// kept from the refusal may be older than what a later request showed.
    /// </summary>
    private Body.Tree.Request? TakeRefused()
    {
        if (_refused is not { } refused || _refusedAt == _treeChanges)
            return null;
        _refused = null;
        Body.Tree.Request retry = new(_identity)
        {
            Roots = refused.Roots,
            All = refused.All,
            AllKeys = refused.AllKeys,
        };
        retry.Named.UnionWith(refused.Named);
        retry.Keys.UnionWith(refused.Keys);
        CopyEach(refused.Copies.Keys, retry);
        if (retry.IsEmpty)
            return null;
        retry.Observes = _hierarchy!.Observes;
        return retry;
    }

    /// <summary>
    /// Copy the notifying children of <paramref name="rows"/> into a request. A collection that
    /// cannot be read is refused, as the worker refuses a hierarchy that breaks the rules of
    /// hierarchy.md, and the other rows' copies go ahead. Returns the first error, or null.
    /// </summary>
    private Exception? CopyEach(IEnumerable<object> rows, Body.Tree.Request into)
    {
        Exception? failed = null;
        foreach (object row in rows)
        {
            try
            {
                CopyChildren(row, _hierarchy!.Tree, into);
            }
            catch (Exception error)
            {
                failed ??= error;
                Body.Tree.Request refused = new(_identity);
                // Only the row counts: its collection is read again when the request is tried again.
                refused.Copies[row] = (Array.Empty<object>(), Array.Empty<object>());
                Refuse(refused, _treeChanges);
            }
        }

        return failed;
    }

    /// <summary>
    /// Hand the gathered request to a preparation, or null when nothing changed. Expansion and
    /// children of the rows a refresh named are read at once; their sort keys wait for the settle
    /// when the table settles its order (<see cref="SortInterval"/>).
    /// </summary>
    private Body.Tree.Request? TakeGrowth()
    {
        Exception? failed = CopyEach(_uncopied!, _growth!);
        _uncopied!.Clear();
        if (failed is not null)
            _viewReady?.TrySetException(failed);

        var request = _growth!;
        request.All |= _allChanged;
        if (SortsLocally)
            _allKeysWaiting |= _allChanged;
        _allChanged = false;
        if (_waitingKeys!.Count > 0 || _allKeysWaiting)
        {
            TimeSpan? wait = Body.Projection.SettleWait(
                UsesInterval ? _sortInterval : TimeSpan.Zero, _orderSettledAt, View.Count == 0, _settleShowing);
            if (wait is { } due)
            {
                // The settle at the end of the interval moves the rows.
                ScheduleSettle(due);
            }
            else
            {
                request.Keys.UnionWith(_waitingKeys);
                request.AllKeys |= _allKeysWaiting;
                _waitingKeys.Clear();
                _allKeysWaiting = false;
            }
        }

        if (request.IsEmpty)
            return null;
        request.Observes = _hierarchy!.Observes;
        _growth = new(_identity);
        return request;
    }

    /// <summary>
    /// Name rows to the next preparation, which reads their children, expansion and sort keys
    /// again. A later <see cref="RefreshView()"/> keeps them, because it reads no children.
    /// </summary>
    private void NameRows(IEnumerable<object> rows)
    {
        bool keys = SortsLocally;
        foreach (object row in rows)
        {
            _growth!.Named.Add(row);
            if (keys)
                _waitingKeys!.Add(row);
        }
    }

    /// <param name="caused">The person chose this list (<see cref="Withdraw"/>), so it is a different list.</param>
    /// <param name="sortChanged">The request carries a sort command, so a cut value fills later (section 10).</param>
    private void ApplyTree(Body.Tree.Grown grown, Body.Tree.Request request, bool caused, bool sortChanged)
    {
        Hierarchy hierarchy = _hierarchy!;
        Body.Tree.Shown change = grown.Shown;
        // Capture how the rows hold focus before the view changes; see ApplyProjection. Focus on a
        // control inside a row, such as a check box, counts only when this update hides the row.
        FocusState rowFocus = RowSurfaceFocusState();
        object? focusedItem =
            rowFocus != FocusState.Unfocused
            && FocusManager.GetFocusedElement(XamlRoot) is ListViewItem focusedRow
                ? RowItem(focusedRow)
                : null;
        if (focusedItem is null && FocusInRow() is ({ } inner, var innerFocus) && grown.Tree.IndexOf(inner) < 0)
            (focusedItem, rowFocus) = (inner, innerFocus);
        int head = Reach();
        if (change.Splices.Count > 0 && rowFocus != FocusState.Unfocused)
            _surface?.Focus(FocusState.Pointer);
        Body.Tree before = hierarchy.Tree;
        Body.Arrangement arrangement = Body.Changes.Choose(
            before.Count > 0 && grown.Tree.Count > 0, caused || change.IsDifferentList, sortChanged);
        int currentAt = arrangement != Body.Arrangement.DifferentList && _selection.Current is { } current
            ? IndexInView(current)
            : -1;

        hierarchy.Tree = grown.Tree;
        hierarchy.HasChildren = change.Expandable;
        bool changed = true;
        if (arrangement != Body.Arrangement.Told)
        {
            _view.Flip(grown.Tree);
        }
        else
        {
            int cached = _surface?.ItemsPanelRoot is ItemsStackPanel rows ? rows.FirstCacheIndex : 0;
            changed = _view.Show(before, grown, RealizedIndices(), cached);
        }

        _realized = null;
        if (request.Roots is { } roots)
            _shownSource = roots;
        if (caused)
            _personChange = PersonChange.None;
        foreach (object row in grown.Dropped)
        {
            // A row the update forgot and captured again, such as one moved into a folder, keeps
            // the collection it is followed by while its children still notify.
            if (grown.Tree.Find(row) is not { } node || hierarchy.ChildrenOf(node.Item) is not INotifyCollectionChanged)
                hierarchy.Release(row);
        }

        if (changed)
        {
            // As in ApplyProjection: when the rows end inside the list's cache, the whole change in
            // count goes with the update, unless a flip at the top keeps every container where it
            // is, and a flip shows the rows off screen after the screen.
            bool inPlace = arrangement != Body.Arrangement.Told && InnerScrollViewer() is not { VerticalOffset: > 0 };
            CatchUp(View.Count < head && !inPlace ? long.MaxValue : Stopwatch.GetTimestamp() + SliceTicks);
            (int first, int end) = RowsToRebind(arrangement);
            RebindRows(first, end);
            QueueRealized();
            // Rows placed without a notification are invisible to the panel; see ApplyProjection.
            _surface?.ItemsPanelRoot?.InvalidateMeasure();
            WaitForLayout();
        }

        ReconcileDrag();
        if (change.Reordered)
            ShowSettle();
        UpdatePlaceholder();
        // Focus in a row this update hid moves to its nearest shown ancestor, which is scrolled into
        // view; a focused row that is still shown, perhaps as a new instance, stays where it is.
        object? shown = focusedItem is null ? null : ResolveItem(focusedItem);
        object? retained = shown ?? CollapsedAncestor(focusedItem);
        if (shown is null && retained is not null && rowFocus != FocusState.Unfocused)
            ScrollIntoView(retained);
        bool showedSelection = _publishedSelection.Items.Count != 0;
        // Expansion, children and interactivity may have changed for any shown row.
        ReconcileSelection(rowFocus, retained, visuals: true, currentAt);
        if (arrangement != Body.Arrangement.Told)
            ShowFlipped(arrangement, showedSelection);

        if (_filledEmpty && View.Count > 0 && !caused)
        {
            _filledEmpty = false;
            FillViewport();
        }
        else if (caused)
        {
            DelayFill();
        }
        else if (sortChanged)
        {
            DelayFillAfterSort();
        }
    }

    /// <summary>
    /// Copy the notifying children of a row of <paramref name="tree"/> into a request and observe
    /// them. The host changes such a collection on the UI thread, so only the UI thread reads it.
    /// Returns whether the row's children are observed.
    /// </summary>
    private bool CopyChildren(object row, Body.Tree tree, Body.Tree.Request into)
    {
        Hierarchy hierarchy = _hierarchy!;
        if (tree.Find(row) is not { } node)
            return false;
        // The instance the tree holds now, which a notice for an earlier instance may not name.
        row = node.Item;
        IEnumerable source = hierarchy.ChildrenOf(row);
        if (source is not INotifyCollectionChanged notifying)
        {
            // The row's children are no longer a collection the table follows.
            hierarchy.Release(row);
            into.Named.Add(row);
            return false;
        }

        hierarchy.Observe(notifying, row);
        object[] rows = Body.Tree.Read(source);
        // An empty collection for a row with no children changes nothing, so it asks the worker nothing.
        if (rows.Length > 0 || node.Children is not null)
            into.Copies[row] = (source, rows);
        return true;
    }

    internal void Expand(object item, bool expanded)
    {
        if (
            _hierarchy is null
            || ResolveItem(item) is not { } current
            || _hierarchy.Find(current) is not { } node
            || !_hierarchy.IsExpandable(node)
            || !IsInteractive(current)
            || _hierarchy.IsExpanded(current) == expanded
        )
            return;
        _hierarchy.SetExpanded(current, expanded);
        _growth!.Named.Add(current);
        RebuildView();
    }

    /// <summary>The nearest shown, interactive ancestor of a row that is not shown, or null.</summary>
    private object? CollapsedAncestor(object? item)
    {
        if (item is null || _hierarchy is null)
            return null;
        Body.Tree tree = _hierarchy.Tree;
        if (tree.IndexOf(item) >= 0 || tree.Find(item) is not { } node)
            return null;
        for (object? parent = node.Parent; parent is not null; )
        {
            if (tree.Find(parent) is not { } above)
                return null;
            if (tree.IndexOf(above.Item) >= 0 && IsInteractive(above.Item))
                return above.Item;
            parent = above.Parent;
        }
        return null;
    }

    private bool NavigateHierarchy(VirtualKey key, bool extend, bool ctrl)
    {
        if (
            _hierarchy is null
            || _selection.Current is not { } item
            || _hierarchy.Find(item) is not { } node
        )
            return false;
        bool open =
            key
            == (FlowDirection == FlowDirection.LeftToRight ? VirtualKey.Right : VirtualKey.Left);
        if (_hierarchy.IsExpandable(node) && _hierarchy.IsExpanded(item) != open)
        {
            Expand(item, open);
            return true;
        }
        object? target = null;
        if (open)
        {
            // An open row's children follow it, each with its own rows after it.
            int index = IndexInView(item);
            for (int i = index + 1; index >= 0 && i < View.Count; i++)
            {
                object row = View[i];
                if (_hierarchy.Find(row) is not { } child || child.Depth <= node.Depth)
                    break;
                if (child.Depth == node.Depth + 1 && IsInteractive(row))
                {
                    target = row;
                    break;
                }
            }
        }
        else
        {
            for (object? parent = node.Parent; parent is not null; )
            {
                if (_hierarchy.Find(parent) is not { } above)
                    break;
                if (IsInteractive(above.Item))
                {
                    target = above.Item;
                    break;
                }
                parent = above.Parent;
            }
        }
        if (target is not null)
            return MoveCurrentTo(target, extend, ctrl);
        return true;
    }

    internal int HierarchyPosition(object item) =>
        _hierarchy?.Find(item) is { } node && IndexInView(item) >= 0 ? node.Position + 1 : 0;

    internal int HierarchyCount(object item) => _hierarchy?.Find(item)?.Siblings.Count ?? 0;

    /// <summary>The row that holds the focused control, such as a check box in a cell, and how that control is focused.</summary>
    private (object? Item, FocusState State) FocusInRow()
    {
        if (XamlRoot is null)
            return default;
        var focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        FocusState state = focused is Control control ? control.FocusState : FocusState.Unfocused;
        for (var node = focused; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, this))
                break;
            if (node is ListViewItem row && IsInsideRows(row) && RowItem(row) is { } item)
                return (item, state);
        }
        return default;
    }
}
