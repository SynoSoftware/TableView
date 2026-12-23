using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Syno.TableView;

public sealed partial class Table
{
    /// <summary>Set while a snapshot is being applied to the private view.</summary>
    private bool _reconcilingView;

    /// <summary>The rows' slots and what preparations keep by slot; created with the schema's identity.</summary>
    private Body.Slots? _slots;

    /// <summary>The private view, in current visual row order.</summary>
    internal IReadOnlyList<object> View => _view.Rows;

    private int IndexInView(object? item)
    {
        if (item is null)
        {
            return -1;
        }

        if (_hierarchy is not null)
        {
            return _hierarchy.Tree.IndexOf(item);
        }

        if (_slots is not null && !_reconcilingView)
        {
            return _slots.IndexOf(item);
        }

        for (int i = 0; i < View.Count; i++)
        {
            if (Identity.Equals(View[i], item))
            {
                return i;
            }
        }

        return -1;
    }

    internal object? ResolveItem(object item)
    {
        var index = IndexInView(item);
        return index < 0 ? null : View[index];
    }

    /// <summary>
    /// Re-evaluate the current source snapshot after a batch changed values the active sort or
    /// <see cref="CanInteract"/> depends on, in rows the host does not name. Every row's sort key
    /// is read again. It re-sorts and reconciles, and does not re-enumerate the source.
    /// </summary>
    public void RefreshView()
    {
        if (_hierarchy is not null)
        {
            _hierarchy.Requests.NameEvery(keys: SortsLocally);
            RebuildView();
            return;
        }

        _allChanged = true;
        _changed.Clear();
        _refreshed = true;
        RebuildView();
    }

    /// <summary>
    /// Re-evaluate the current source snapshot after a batch changed values of
    /// <paramref name="changed"/> that the active sort or <see cref="CanInteract"/> depends on.
    /// Only those rows' sort keys are read again, so the work follows the rows named. The table
    /// keeps the names until the rows take their sorted places, so a refresh the host skips
    /// loses none. A row the source does not have is ignored. An <see cref="ItemsSource"/> set
    /// in the same turn reaches the view in the same update. In a hierarchy the named rows'
    /// expansion and children are read again too, so a host that gives a row a new child
    /// collection names the row here.
    /// </summary>
    public void RefreshView(IEnumerable<object> changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        if (_hierarchy is not null)
        {
            _hierarchy.Requests.Name(changed, keys: SortsLocally);
            RebuildView();
            return;
        }

        _refreshed = true;
        if (!_allChanged)
        {
            _changed.AddRange(changed);

            // A table that cannot prepare, such as one out of the tree, would otherwise collect
            // names without limit, and more names than rows cost more than reading every row.
            if (_changed.Count > _source.Snapshot.Length)
            {
                RefreshView();
                return;
            }
        }

        RebuildView();
    }

    // ------------------------------------------------------------------ view reconciliation

    private bool _preparingView;

    internal bool IsPreparing => _preparingView;

    private bool _sortChangedPending;
    private long _viewVersion;
    private TaskCompletionSource? _viewReady;

    /// <summary>The keys a sort or layout request read on the UI thread, until a preparation keeps them.</summary>
    private (Column Column, Body.SortKeys Keys)? _readKeys;

    /// <summary>Rows <see cref="RefreshView(IEnumerable{object})"/> named since a preparation last took them.</summary>
    private List<object> _changed = [];

    /// <summary><see cref="RefreshView()"/> ran since a preparation last took the names.</summary>
    private bool _allChanged;

    /// <summary>
    /// A refresh ran since the view last applied an update, so whether a row is interactive may
    /// have changed, and the rows read it again (<see cref="ApplyProjection"/>).
    /// </summary>
    private bool _refreshed;

    /// <summary>Cancels the preparation running on the worker; see <see cref="Supersede"/>.</summary>
    private CancellationTokenSource? _preparation;

    /// <summary>
    /// After the first Loaded, completes when the latest requested source and sort have reached
    /// the displayed view. Native layout may still be pending. A hierarchy that refuses a request
    /// (hierarchy.md) faults it, even when a later request was shown, because the refused one
    /// was not; a request made after the refusal gets a new task.
    /// </summary>
    public Task ViewReady => _viewReady?.Task ?? Task.CompletedTask;

    /// <param name="sortChanged">The table's sort changed.</param>
    /// <param name="readKeys">The new sort column's keys, when the request read them.</param>
    private void RebuildView(bool sortChanged = false, Body.SortKeys? readKeys = null)
    {
        if (_hierarchy is not null)
        {
            RebuildTree(sortChanged);
            return;
        }

        if (!_schemaCaptured)
            return;
        Supersede();
        _sortChangedPending |= sortChanged;
        if (sortChanged)
            _readKeys = readKeys is null ? null : (_sortColumn!.Column, readKeys);
        if (_viewReady?.Task.IsCompleted != false)
            _viewReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_preparingView && !_detached)
            PrepareView();
    }

    private async void PrepareView()
    {
        _preparingView = true;
        try
        {
            // Every request made in this turn reaches the view in one preparation. A host that
            // sets a new list and names the rows whose values changed makes two calls, and
            // starting on the first would prepare the update twice.
            await Task.Yield();
            while (!_detached)
            {
                long version = _viewVersion;
                Body.Projection.Input input = CaptureProjection();
                if (_allChanged || _changed.Count > 0)
                    input = input with { Refresh = TakeRefresh() };
                var slots = _slots!;
                using var cancellation = new CancellationTokenSource();
                _preparation = cancellation;
                var token = cancellation.Token;
                var preparation = Task.Run(() => new Body.Projection(input, slots).Prepare(token), token);
                await ((Task)preparation).ConfigureAwait(
                    ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
                _preparation = null;
                // A preparation that was cancelled or failed may have stopped before it marked the
                // rows the host named, and the host names a row only once.
                if (!preparation.IsCompletedSuccessfully)
                    RestoreRefresh(input.Refresh);
                // The preparation kept these keys in the slots, discarded or not; a cancelled one
                // may have stopped before it did.
                if (!preparation.IsCanceled && input.Ordering.Read is { } read && ReferenceEquals(_readKeys?.Keys, read))
                    _readKeys = null;
                if (_detached)
                    break;
                if (version != _viewVersion || !input.Screen.Realized.SequenceEqual(RealizedIndices()))
                    continue;
                var prepared = await preparation;
                _sortChangedPending = false;
                ApplyProjection(prepared, input);
                if (version != _viewVersion)
                    continue;
                _viewReady!.TrySetResult();
                return;
            }
            _viewReady?.TrySetCanceled();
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

    /// <summary>Run what waited for a preparation, of a flat table or a hierarchy, to end.</summary>
    private void EndPreparation()
    {
        _preparingView = false;
        if (_detached)
            return;
        _fill.PreparationEnded();
        ApplyPendingScroll();
        if (!_layoutPending)
            Reveal();
        QueueCatchUp();

        // The host set it after the update took the selection, or no update came. Last, because
        // SelectionChanged runs the host's code, which can start the next preparation.
        if (_pendingSelection is { } pending)
        {
            _pendingSelection = null;
            Selection = pending;
        }
    }

    /// <summary>
    /// A newer request makes the preparation in flight obsolete: its result cannot publish, and
    /// its work on the worker stops at the next point it checks.
    /// </summary>
    private void Supersede()
    {
        _viewVersion++;
        _preparation?.Cancel();
    }

    /// <summary>Hand the rows RefreshView named to a preparation, which marks their keys stale in the slots.</summary>
    private Body.Projection.Refresh TakeRefresh()
    {
        var refresh = new Body.Projection.Refresh(_changed, _allChanged);
        _changed = [];
        _allChanged = false;
        return refresh;
    }

    /// <summary>Give back what <see cref="TakeRefresh"/> handed to a preparation that did not finish.</summary>
    private void RestoreRefresh(Body.Projection.Refresh refresh)
    {
        if (refresh.All)
        {
            _allChanged = true;
            _changed.Clear();
        }
        else if (!_allChanged)
        {
            _changed.AddRange(refresh.Rows);
        }
    }

    private Body.Projection.Input CaptureProjection()
    {
        return new Body.Projection.Input(
            new Body.Projection.Rows
            {
                Source = _source.Snapshot,
                Identity = Identity,
                RowType = _rowType,
            },
            new Body.Projection.Ordering
            {
                Keys = SortsLocally ? _sortColumn!.Column.SortKeys : null,
                Read = SortsLocally && _readKeys is { } read && read.Column == _sortColumn!.Column
                    ? read.Keys
                    : null,
                Direction = _sortDirection,
                Reorders = Reorders,
                Changed = _sortChangedPending,
                Interval = UsesInterval ? _sortInterval : TimeSpan.Zero,
                SettledAt = _orderSettledAt,
                Showing = _settleShowing,
            },
            new Body.Projection.Holding
            {
                Pointed = IsPointed,
                PointedRow = _pointedRow,
                MenuRow = _menuRow,
                Held = _held,
                Released = _released,
                Lifetime = ReleaseLifetime,
                Releases = _releases.ToArray(),
                Caused = _personChange == PersonChange.Pending,
            },
            new Body.Changes.Screen(RealizedIndices(), Reach()));
    }

    private void ApplyProjection(Body.Projection.Prepared prepared, Body.Projection.Input input)
    {
        // The rows read their held look and whether they can be acted on or dragged again only
        // when the update may have changed one of them. Whether a row can be dragged follows the
        // order's rows, which any update can change.
        bool visuals = _refreshed || _order is not null
            || (!ReferenceEquals(_held, prepared.Held) && !_held.SetEquals(prepared.Held));
        _refreshed = false;
        _held = prepared.Held;
        _releases.RemoveRange(0, input.Holding.Releases.Count);
        _released = prepared.Released;
        _shownSource = input.Rows.Source;
        if (input.Holding.Caused)
            _personChange = PersonChange.None;
        if (prepared.SettleAfter is { } due)
            ScheduleSettle(due);

        Body.Changes changes = prepared.Changes;
        if (changes.Changed || changes.Edits.Length > 0)
        {
            Update update = BeginUpdate(changes.Arrangement, changes.Changed, RowFocus());
            _reconcilingView = true;
            try
            {
                _slots!.Commit();
                _view.Apply(changes);
            }
            finally
            {
                _reconcilingView = false;
            }
            changes.Return();
            EndUpdate(update, settles: prepared.SettleAfter is null, visuals);
        }
        else
        {
            _slots!.Commit();
            KeepRows(visuals);
        }

        _fill.RowsShown(chosen: input.Holding.Caused, sorted: input.Ordering.Changed);
    }

    // ------------------------------------------------------------------ one update of the rows

    /// <summary>
    /// What <see cref="BeginUpdate"/> read before the rows changed, for <see cref="EndUpdate"/>. A
    /// flat table and a hierarchy change their rows in their own way between the two calls.
    /// </summary>
    /// <param name="Moves">Some row joins, leaves or moves, or a flip shows other rows. Otherwise rows only take new instances.</param>
    /// <param name="Reach">The positions the list's cache reached (<see cref="Reach"/>).</param>
    /// <param name="CurrentAt">Where the current row stood, or -1 for a different list.</param>
    /// <param name="Focus">How the rows held focus, and which row held it.</param>
    private readonly record struct Update(
        Arrangement Arrangement,
        bool Moves,
        int Reach,
        int CurrentAt,
        (FocusState State, object? Item) Focus
    );

    /// <summary>
    /// How the rows hold keyboard focus, and the focused row when its container holds it. Read
    /// before the view changes: once the focused row's container is gone the framework has already
    /// rescued focus, carrying that container's state to whatever it landed on.
    /// </summary>
    private (FocusState State, object? Item) RowFocus()
    {
        FocusState state = RowSurfaceFocusState();
        return (
            state,
            state != FocusState.Unfocused
            && FocusManager.GetFocusedElement(XamlRoot) is ListViewItem row
                ? RowItem(row)
                : null
        );
    }

    private Update BeginUpdate(
        Arrangement arrangement, bool moves, (FocusState State, object? Item) focus)
    {
        Update update = new(
            arrangement,
            moves,
            Reach(),
            arrangement == Arrangement.DifferentList ? -1 : IndexInView(_selection.Current),
            focus
        );

        // Remove keyboard focus before containers leave so native focus rescue cannot
        // carry a row's keyboard cue onto an unrelated control.
        if (moves && focus.State != FocusState.Unfocused)
            _surface?.Focus(FocusState.Pointer);
        return update;
    }

    /// <summary>
    /// Bring everything that follows the rows to the ones the view now has: the list's count and
    /// containers, the drag, the placeholder, the selection and focus.
    /// </summary>
    /// <param name="settles">The rows took their sorted places, so the settling interval starts again.</param>
    /// <param name="visuals">The update may have changed what the rows show besides the selection.</param>
    private void EndUpdate(Update update, bool settles, bool visuals)
    {
        _realized = null;
        bool flipped = update.Arrangement != Arrangement.Told;

        // The first slice of a change in count goes with the update; QueueCatchUp tells the rest.
        // A position past the last row that the list builds a container for shows the platform's
        // placeholder. A flip keeps every container where it is unless the table scrolls it to
        // the top, and any other update can bring such a position into the cache, so when the
        // rows end inside the cache the update tells the whole change in count.
        bool inPlace = flipped && InnerScrollViewer() is not { VerticalOffset: > 0 };
        bool whole = View.Count < update.Reach && !inPlace;
        CatchUp(whole ? long.MaxValue : Stopwatch.GetTimestamp() + SliceTicks);
        (int first, int end) = RowsToRebind(update.Arrangement);
        RebindRows(first, end);
        QueueRealized();
        ReconcileDrag();

        // Rows that only took new instances changed nothing on screen, so they start no interval
        // and need no layout.
        if (update.Moves)
        {
            if (settles)
                ShowSettle();

            // Rows placed without a notification are invisible to the panel, so it would go on
            // holding the containers it had and leave the foot of the viewport blank. This tells
            // it only to look again, not what changed.
            _surface?.ItemsPanelRoot?.InvalidateMeasure();
            WaitForLayout();
        }

        UpdatePlaceholder();

        // Focus in a row this update hid moves to its nearest shown ancestor, which is scrolled into
        // view; a focused row that is still shown, perhaps as a new instance, stays where it is.
        (FocusState state, object? focused) = update.Focus;
        object? shown = focused is null ? null : ResolveItem(focused);
        object? retained = shown ?? CollapsedAncestor(focused);
        if (shown is null && retained is not null && state != FocusState.Unfocused)
            ScrollIntoView(retained);

        bool showedSelection = _publishedSelection.Items.Count != 0;
        ReconcileSelection(state, retained, visuals, update.CurrentAt);
        if (flipped)
            ShowFlipped(update.Arrangement, showedSelection);
    }

    /// <summary>
    /// End an update that left every row in its place and instance. The selection then stands,
    /// unless a row may no longer be interactive or the host has set another one.
    /// </summary>
    /// <param name="visuals"><inheritdoc cref="EndUpdate" path="/param[@name='visuals']"/></param>
    private void KeepRows(bool visuals)
    {
        ReconcileDrag();
        UpdatePlaceholder();
        if (visuals || _pendingSelection is not null)
            ReconcileSelection(FocusState.Unfocused, null, visuals);
    }

    /// <summary>
    /// Finish a flip, whose rows <see cref="RebindRows"/> put into the containers the list holds
    /// (contract section 5.3). A different list is shown from its first row; a host's
    /// <see cref="ScrollTo"/> waiting for this view keeps the host's offset. A new order keeps the
    /// offset.
    /// </summary>
    /// <param name="showedSelection">
    /// The old rows had selected rows. A container that showed one now shows another row, and the
    /// list is told nothing of a flip, so it reads every container's selection again.
    /// </param>
    private void ShowFlipped(Arrangement arrangement, bool showedSelection)
    {
        if (_detached || _surface is null)
        {
            return;
        }

        if (arrangement == Arrangement.DifferentList
            && _pendingScroll is null && InnerScrollViewer() is { VerticalOffset: > 0 } scroller)
        {
            WatchScrolling();
            _ownScroll = scroller.ChangeView(null, 0, null, disableAnimation: true);
        }

        if (showedSelection)
        {
            RefreshContainers();
        }

        // Each item peer still names the container it named, which now shows another row, and
        // nothing else tells a screen reader that the rows changed.
        if (AutomationPeer.ListenerExists(AutomationEvents.StructureChanged)
            && FrameworkElementAutomationPeer.FromElement(_surface) is { } peer)
        {
            peer.RaiseStructureChangedEvent(
                arrangement == Arrangement.NewOrder
                    ? AutomationStructureChangeType.ChildrenReordered
                    : AutomationStructureChangeType.ChildrenInvalidated,
                null
            );
        }
    }
}
