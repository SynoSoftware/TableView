using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;

namespace Syno.TableView;

/// <summary>
/// The table-owned selection surface of specification sections 5, 5.3 and 13. The table is the
/// single interactive selection owner: the row surface reads each row's selected state from the
/// private view, which answers from the model here, and keeps no selection of its own.
/// </summary>
public sealed partial class Table
{
    private Selection _publishedSelection = Selection.Empty;
    private Selection? _pendingSelection;
    private Action? _cancelPreparation;

    /// <summary>
    /// Runs selection-dependent preparation on a worker thread. A newer selection,
    /// another preparation, or cancellation ends the wait and cancels this work.
    /// Call on the UI thread; marshal presentation back to it and check the token
    /// before applying results. The returned task reports completion or failure.
    /// </summary>
    public Task PrepareSelection(
        Func<Selection, CancellationToken, Task> prepare,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        CancelPreparation();
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var token = source.Token;
        Task? cancelling = null;
        Action cancel = () => cancelling ??= source.CancelAsync();
        _cancelPreparation = cancel;
        var selection = Selection;
        var preparation = Task.Run(() => prepare(selection, token), token).WaitAsync(token);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Complete();
        return completion.Task;

        async Task Complete()
        {
            await preparation.ConfigureAwait(
                ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            if (_cancelPreparation == cancel)
                _cancelPreparation = null;
            cancel();
            try
            {
                using (source)
                    await cancelling!.ConfigureAwait(false);
                // Preserve cancellation without throwing it through the UI dispatcher.
                if (preparation.IsCanceled)
                    completion.TrySetCanceled(token);
                else if (preparation.Exception is { } error)
                    completion.TrySetException(error.InnerExceptions);
                else
                    completion.TrySetResult();
            }
            catch (Exception error)
            {
                completion.TrySetException(error);
            }
        }
    }

    private void CancelPreparation()
    {
        _cancelPreparation?.Invoke();
    }

    /// <summary>
    /// Raised once after any completed selection or current-item change, including the ones caused
    /// by assignment and source reconciliation. Replacement instances and packet order changes
    /// also notify, so observers always receive the exposed rows.
    /// </summary>
    public event EventHandler<Selection>? SelectionChanged;

    /// <summary>Row visuals re-read the table's selected and current state when this fires.</summary>
    internal event EventHandler? RowVisualsChanged;

    private void RefreshRowVisuals()
    {
        _packetMoves = null;
        RowVisualsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Setup-only. Default <see cref="ListViewSelectionMode.Extended"/>.</summary>
    public ListViewSelectionMode SelectionMode
    {
        get => _selection.Mode;
        set
        {
            RequireSetup();
            if (!Enum.IsDefined(value))
                throw new ArgumentOutOfRangeException(nameof(value));
            _selection.Mode = value;
        }
    }

    /// <summary>
    /// The selected packet and the current row. Reading gives the state that stands; assigning is
    /// an idempotent request for a different one, resolved against the interactive rows of the current
    /// view. An equal logical request raises no event, so a host can project the selection out to
    /// another surface and push it back without a suppression flag.
    /// </summary>
    /// <remarks>
    /// Deliberately not a dependency property. Section 5.2 forbids a two-way selected-items
    /// binding because it would create a competing selection owner; leaving this un-bindable makes
    /// that structural instead of a rule somebody has to have read.
    /// </remarks>
    public Selection Selection
    {
        get => _pendingSelection ?? _publishedSelection;
        set
        {
            ArgumentNullException.ThrowIfNull(value);

            if (!_schemaCaptured || _preparingView)
            {
                _pendingSelection = value;
                return;
            }
            if (SameSelection(_publishedSelection, value))
                return;
            CancelGesture();
            _selection.SetSelection(value.Items, value.Current, View);
            CommitSelection();
        }
    }

    /// <summary>
    /// The packet the rows show as selected, in current visual row order. A gesture acts on what the
    /// person sees, so it reads this and not <see cref="Selection"/>, which already gives a
    /// selection the host set while an update is prepared.
    /// </summary>
    internal IReadOnlyList<object> SelectedItems => _publishedSelection.Items;

    internal bool IsRowSelected(object? item) => item is not null && _selection.IsSelected(item);

    /// <summary>
    /// Section 15: an already-selected row keeps the whole selected packet, and any other row
    /// becomes the selection. Both make the row current, focused, and the next range anchor, so a
    /// context request on an already-selected row still reports the moved current item.
    /// </summary>
    private void SelectForContext(object item) =>
        _selection.SetSelection(
            _selection.IsSelected(item) ? SelectedItems : new[] { item },
            item,
            View
        );

    /// <summary>
    /// Bring the table-owned state to the view a snapshot left, and put row focus back where it
    /// was: the framework moves it when the focused container leaves.
    /// </summary>
    /// <param name="visuals">The update may have changed what the rows show besides the selection.</param>
    /// <param name="currentAt">Where the current row stood before the update; see <see cref="SelectionState.Reconcile"/>.</param>
    private void ReconcileSelection(FocusState rowFocus, object? focusedItem, bool visuals, int currentAt = -1)
    {
        if (_pendingSelection is Selection pending)
        {
            _pendingSelection = null;
            _selection.SetSelection(pending.Items, pending.Current, View);
        }
        else
        {
            _selection.Reconcile(
                View,
                CollapsedAncestor(_selection.Current),
                CollapsedAncestor(_selection.Focus),
                currentAt
            );
        }
        if (_marquee is { } marquee && _press is { } press)
        {
            marquee.Refresh();
            _selection.SetMarqueeSelection(MarqueeItems(marquee, press), View);
        }

        if (!_detached)
            RestoreRowFocus(rowFocus, focusedItem);
        CommitSelection(visuals);
        if (_hierarchy is not null && _surface is { } surface)
            surface.RefreshHierarchy();
    }

    // ------------------------------------------------------------------ commit

    /// <summary>
    /// Publish after compound model updates, so observers see only the final packet
    /// and current item.
    /// </summary>
    /// <param name="visuals">
    /// Something besides the selection may have changed what the rows show, so they read it again
    /// even when the selection stands.
    /// </param>
    private Selection CommitSelection(bool visuals = true)
    {
        _pendingSelection = null;
        Selection previous = _publishedSelection;
        Selection next = new(BuildSelectedPacket(), _selection.Current);
        bool changed = !SameSelection(previous, next);
        _publishedSelection = next;
        if (changed)
            CancelPreparation();
        if (!_detached)
        {
            if (changed)
            {
                RefreshContainers();
            }

            if (changed || visuals)
            {
                RefreshRowVisuals();
            }
            if (changed && _surface is not null && Body.Surface.SelectionListens)
                _surface.RaiseSelectionEvents(
                    Except(next, previous),
                    Except(previous, next),
                    next.Items.Count
                );
        }
        if (changed)
            SelectionChanged?.Invoke(this, next);
        return next;
    }

    /// <summary>The rows of <paramref name="selection"/> that <paramref name="other"/> lacks.</summary>
    private object[] Except(Selection selection, Selection other)
    {
        HashSet<object> others = new(other.Items, Identity);
        return selection.Items.Where(item => !others.Contains(item)).ToArray();
    }

    private static bool SameSelection(Selection left, Selection right)
    {
        if (left.Items.Count != right.Items.Count || !ReferenceEquals(left.Current, right.Current))
        {
            return false;
        }
        for (int index = 0; index < left.Items.Count; index++)
        {
            if (!ReferenceEquals(left.Items[index], right.Items[index]))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>The selected rows in view order, after those the view does not show.</summary>
    private object[] BuildSelectedPacket()
    {
        object[] packet = _selection.Items.ToArray();
        // Each key holds a row's position and, below it, the row's place in the set, so the
        // sort keeps the set's order among the rows the view does not show.
        long[] keys = new long[packet.Length];
        for (int index = 0; index < packet.Length; index++)
        {
            keys[index] = ((long)IndexInView(packet[index]) << 32) | (uint)index;
        }

        Array.Sort(keys, packet);
        return packet;
    }

    /// <summary>
    /// Make the list read the selected state of the containers it holds again. The private view
    /// answers for the selection and ignores a range call, and after one, whatever its range, the
    /// list asks the view about every container.
    /// </summary>
    private void RefreshContainers()
    {
        if (!_detached && View.Count > 0)
        {
            _surface?.DeselectRange(new ItemIndexRange(0, 1));
        }
    }
}
