using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Syno.TableView;

/// <summary>
/// A hierarchy table's updates. The UI thread gathers what the host and the person changed in
/// <see cref="Body.Tree.Requests"/>; the preparation worker grows the next tree from a request; the
/// UI thread then shows that tree, telling the list only what changed among the rows it holds. The
/// flat pipeline (<see cref="Body.Projection"/>, <see cref="Body.Slots"/>, <see cref="Body.Changes"/>)
/// serves flat tables only.
/// </summary>
public sealed partial class Table
{
    private Hierarchy? _hierarchy;

    /// <summary>The table's sort when the tree last took one, which a refused sort goes back to.</summary>
    private (EffectiveColumn? Column, SortDirection Direction) _shownSort = (null, SortDirection.Ascending);

    internal Hierarchy? Hierarchy => _hierarchy;

    internal void SetHierarchy(Hierarchy hierarchy)
    {
        if (_hierarchy is not null)
            throw ConfigurationError("A table has one hierarchy.");
        _hierarchy = hierarchy;
        hierarchy.Start(Identity);
        _view.Flip(hierarchy.Tree);
        hierarchy.ChildrenChanged += (_, parent) =>
        {
            if (!DispatcherQueue.HasThreadAccess)
                throw ConfigurationError("Hierarchy updates must use the table's UI thread.");
            hierarchy.Requests.ChildrenChanged(parent);
            RebuildView();
        };
    }

    internal bool IsHierarchyColumn(Column column) => ReferenceEquals(_hierarchy?.Column, column);

    private void RebuildTree(bool sortChanged)
    {
        if (!_schemaCaptured)
            return;
        _hierarchy!.Requests.Ask();
        if (sortChanged)
            SortTree();
        if (_viewReady?.Task.IsCompleted != false)
            _viewReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_preparingView && !_detached)
            PrepareTree();
    }

    /// <summary>Ask the tree for the table's sort. Under an external sort the host's order is the sorted one.</summary>
    private void SortTree() =>
        _hierarchy!.Requests.SortBy(
            SortsLocally && _sortColumn!.Column.SortKeys is { } keys ? new(keys, _sortDirection) : null);

    private async void PrepareTree()
    {
        _preparingView = true;
        Body.Tree.Requests requests = _hierarchy!.Requests;
        try
        {
            // Every request made in this turn reaches the rows in one preparation.
            await Task.Yield();
            while (!_detached)
            {
                Body.Tree.Request? request = TakeRequest();
                bool retry = request is null;
                request ??= requests.Retry();
                if (request is null)
                    break;
                // Only the list the person chose is their change. Another update that shows before
                // it, such as an expansion while that list is refused, is not.
                bool caused = request.Roots is not null && _personChange == PersonChange.Pending;
                var sort = (_sortColumn, _sortDirection);
                Body.Tree.Grown grown;
                List<object> observed = [];
                try
                {
                    grown = await GrowWhole(request, observed);
                }
                catch (Exception error)
                {
                    // A hierarchy that breaks the rules of hierarchy.md changes nothing shown, the
                    // sort included. A retry that fails again faulted ViewReady the first time.
                    Unfollow(observed);
                    if (request.Sorts && !requests.Sorts)
                        RestoreSort();
                    requests.Refuse(request);
                    if (!retry)
                        _viewReady?.TrySetException(error);
                    continue;
                }

                if (_detached || requests.Withdrew(request))
                {
                    // It is grown again at once, or when the table is shown again.
                    Unfollow(observed);
                    requests.Return(request);
                    continue;
                }

                if (request.Sorts)
                    _shownSort = sort;
                requests.Shown(request);
                ApplyTree(grown, request, caused);
            }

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
            EndPreparation();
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
        request.Observes = hierarchy.Observes;
        Body.Tree.Grown grown = await Task.Run(() => tree.Grow(request, hierarchy, rowType, expandable));
        bool deepened = false;
        while (grown.Uncopied.Count > 0 && !_detached)
        {
            Body.Tree.Request deeper = new(Identity);
            foreach (object row in grown.Uncopied)
            {
                if (hierarchy.CopyChildren(row, grown.Tree, deeper))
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
    /// Go back to the sort the tree's rows have after the tree refused a new one, as a flat table's
    /// sort setter leaves the table unchanged when a key fails.
    /// </summary>
    private void RestoreSort()
    {
        (EffectiveColumn? column, SortDirection direction) = _shownSort;

        // The person hid the column meanwhile, and a hidden sort has no header to see or undo it by.
        bool hidden = column is { IsVisible: false };
        if (hidden)
            (column, direction) = (null, SortDirection.Ascending);

        if (!ReferenceEquals(column, _sortColumn) || direction != _sortDirection)
        {
            _sortColumn = column;
            _sortDirection = direction;
            _headerStrip?.Panel?.RefreshHeader();
            RaiseLayoutChanged(LayoutChange.Sort);
        }

        // The rows still stand in the hidden column's order, unless a handler has sorted them anew.
        if (hidden && !_hierarchy!.Requests.Sorts)
            SortTree();
    }

    /// <summary>
    /// The request gathered so far, or null when nothing changed. Expansion and children of the
    /// rows a refresh named are read at once; their sort keys wait for the settle when the table
    /// settles its order (<see cref="SortInterval"/>).
    /// </summary>
    private Body.Tree.Request? TakeRequest()
    {
        Body.Tree.Requests requests = _hierarchy!.Requests;
        if (requests.Copy() is { } failed)
            _viewReady?.TrySetException(failed);

        TimeSpan? wait = Body.Projection.SettleWait(
            UsesInterval ? _sortInterval : TimeSpan.Zero, _orderSettledAt, View.Count == 0, _settleShowing);
        Body.Tree.Request? request = requests.Take(settles: wait is null);
        if (wait is { } due && requests.KeysWait)
            ScheduleSettle(due);
        return request;
    }

    /// <param name="caused">The person chose this list (<see cref="Withdraw"/>), so it is a different list.</param>
    private void ApplyTree(Body.Tree.Grown grown, Body.Tree.Request request, bool caused)
    {
        Hierarchy hierarchy = _hierarchy!;
        Body.Tree.Shown change = grown.Shown;
        Body.Tree before = hierarchy.Tree;
        Arrangement arrangement = Body.Changes.Choose(
            before.Count > 0 && grown.Tree.Count > 0, caused || change.IsDifferentList, request.Sorts);
        bool flipped = arrangement != Arrangement.Told;
        var focus = RowFocus();
        // Focus on a control inside a row, such as a check box, counts only when this update hides the row.
        if (focus.Item is null && FocusInRow() is ({ } inner, var state) && grown.Tree.IndexOf(inner) < 0)
            focus = (state, inner);
        Update update = BeginUpdate(arrangement, flipped || change.Moves, focus);

        hierarchy.Tree = grown.Tree;
        hierarchy.HasChildren = change.Expandable;
        if (flipped)
        {
            _view.Flip(grown.Tree);
        }
        else
        {
            int cached = _surface?.ItemsPanelRoot is ItemsStackPanel rows ? rows.FirstCacheIndex : 0;
            _view.Show(before, grown, RealizedIndices(), cached);
        }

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

        // Expansion, children and interactivity may have changed for any shown row.
        if (update.Moves)
            EndUpdate(update, settles: change.Reordered, visuals: true);
        else
            KeepRows(visuals: true);
        _fill.RowsShown(chosen: caused, sorted: request.Sorts);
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
        _hierarchy.Requests.Name(new[] { current }, keys: false);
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
            || KeyboardRow() is not { } item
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
