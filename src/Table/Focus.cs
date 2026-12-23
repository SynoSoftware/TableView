using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Syno.TableView;

/// <summary>Keyboard focus on the rows, and scrolling a row into view.</summary>
public sealed partial class Table
{
    /// <summary>
    /// How the row surface holds focus, or <see cref="FocusState.Unfocused"/> when it does not.
    /// </summary>
    /// <remarks>
    /// The state matters as much as the fact. The platform draws its focus visual for
    /// <see cref="FocusState.Keyboard"/> and <see cref="FocusState.Programmatic"/> but not for
    /// <see cref="FocusState.Pointer"/>, which is why clicking anything in Windows leaves no focus
    /// ring while tabbing to it does. Restoring focus after a snapshot has to restore the state the
    /// row already had; asking for Programmatic instead turns every pointer click, and every tick
    /// of a live source, into a keyboard-style ring around the row.
    /// </remarks>
    private FocusState RowSurfaceFocusState()
    {
        if (_surface is null || XamlRoot is null)
        {
            return FocusState.Unfocused;
        }

        if (FocusManager.GetFocusedElement(XamlRoot) is not DependencyObject focused)
        {
            return FocusState.Unfocused;
        }

        if (ReferenceEquals(focused, this) || ReferenceEquals(focused, _surface))
        {
            return ((Control)focused).FocusState;
        }

        return focused is ListViewItem row && IsInsideRows(focused)
            ? row.FocusState
            : FocusState.Unfocused;
    }

    private bool IsInsideRows(DependencyObject node)
    {
        DependencyObject? current = node;
        while (current is not null)
        {
            if (ReferenceEquals(current, _surface))
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    /// <summary>
    /// The reveal waiting for the list to lay out the view change, with the focus that goes with
    /// it. A newer reveal replaces it; see <see cref="_layoutPending"/>.
    /// </summary>
    private (object Item, FocusState Focus)? _pendingReveal;

    /// <summary>
    /// Focus the current row, or the first row when none is current, without changing selection
    /// or requiring a surviving row. The list alone restores focus to the container at its last
    /// focused index, which after a view change can show another row, often off screen (measured).
    /// </summary>
    public bool FocusRows(FocusState state)
    {
        if (_surface is null)
        {
            return false;
        }

        // A selection waiting for the view is the one that will stand.
        object? current = _pendingSelection is { } pending ? pending.Current : _selection.Current;
        if (current is not null)
        {
            return FocusRow(current, state) || _surface.Focus(state);
        }
        return View.Count > 0 && _surface.ContainerFromIndex(0) is Control first
            ? first.Focus(state)
            : _surface.Focus(state);
    }

    /// <summary>
    /// Reveal an item without changing selection or keyboard focus. A source arrival waiting
    /// under the pointer is released before scrolling. After a view change in the same turn the
    /// scroll runs a frame later, once the list has laid the change out.
    /// </summary>
    public void ScrollIntoView(object item)
    {
        if (!_preparingView && _slots?.IsWaiting(item) == true)
            QueueRelease(new[] { item }, waitingOnly: true);

        if (!_preparingView)
        {
            CatchUpTo(item);
        }

        if (_preparingView || _layoutPending)
        {
            _pendingReveal = (item, FocusState.Unfocused);
            return;
        }
        _pendingReveal = null;
        // The list finds a row by the placement it was given, and the host may name an earlier
        // instance of the row.
        int index = IndexInView(item);
        if (index >= 0)
        {
            _surface?.ScrollIntoView(_view[index]);
        }
    }

    /// <summary>Scroll to the waiting reveal, and focus it if keyboard navigation asked.</summary>
    private void Reveal()
    {
        if (_preparingView || _layoutPending || _pendingReveal is not { } reveal)
            return;
        _pendingReveal = null;
        ScrollIntoView(reveal.Item);
        if (_preparingView || _layoutPending)
        {
            _pendingReveal = reveal;
            return;
        }
        if (reveal.Focus != FocusState.Unfocused)
            FocusRow(reveal.Item, reveal.Focus);
    }

    /// <summary>
    /// Reveal a batch's waiting arrivals together, then scroll to its target without changing
    /// selection or focus. Already displayed items do not release a future membership change.
    /// </summary>
    public void ScrollIntoView(object item, IEnumerable<object> arrivals)
    {
        ArgumentNullException.ThrowIfNull(arrivals);
        if (_hierarchy is null)
            QueueRelease(arrivals, waitingOnly: true);
        ScrollIntoView(item);
    }

    /// <summary>
    /// Put row focus back where it was before the view changed, in the state it was in.
    /// </summary>
    /// <remarks>
    /// The state has to be captured before the change, not read back after it. When the framework
    /// removes the container holding focus it rescues focus itself, and it hands the leaving
    /// element's own focus state to whatever it lands on. That target is not scoped to this
    /// control, so focus can leave the table entirely: measured here, a sort with a focused row
    /// left focus on the host page's own Clear button. Restore the retained physical row when
    /// available, otherwise the selection's logical focus. With neither, as in a different list,
    /// the table keeps focus.
    /// </remarks>
    private void RestoreRowFocus(FocusState state, object? row = null)
    {
        if (state == FocusState.Unfocused || _surface is null)
        {
            return;
        }

        if ((row ?? _selection.Focus) is not object item)
        {
            KeepFocusWithoutRows(state);
            return;
        }

        if (RowContainer(item) is Control container)
        {
            container.Focus(state);
            return;
        }

        object? handoff = row is null ? null : FocusManager.GetFocusedElement(XamlRoot);
        object? focus = _selection.Focus;
        DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () =>
            {
                if (
                    (
                        row is null
                            ? Identity.Equals(item, _selection.Focus)
                            : ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), handoff)
                                && ReferenceEquals(_selection.Focus, focus)
                                && ReferenceEquals(ResolveItem(item), item)
                    ) && RowContainer(item) is Control realized
                )
                {
                    realized.Focus(state);
                }
            }
        );
    }

    /// <summary>
    /// Keep the focus that the rows held when no row was named to take it, as in a different list.
    /// The focused container may leave in the coming layout, and the framework's rescue would then
    /// carry focus to the next control outside the table (measured: a host's command line). Or the
    /// list recycles that container for another row, often off screen, so a screen reader names a
    /// row that is not the current one (measured). So the table holds focus itself until layout is
    /// done, then hands it to the rows through <see cref="FocusRows"/>; an empty list is not a tab
    /// stop, so the table keeps it then. The table's key handling serves the rows in every case.
    /// </summary>
    private void KeepFocusWithoutRows(FocusState state)
    {
        if (FocusManager.GetFocusedElement(XamlRoot) is DependencyObject held && IsInsideRows(held))
        {
            Focus(state);
        }

        DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () =>
            {
                object? focused = FocusManager.GetFocusedElement(XamlRoot);
                bool stray = ReferenceEquals(focused, this)
                    || focused is ListViewItem row && IsInsideRows(row)
                        && !(RowItem(row) is { } shown && Identity.Equals(shown, _selection.Current));
                if (_detached || _surface is null || !stray)
                {
                    return;
                }

                _ = FocusRows(state) || Focus(state);
            }
        );
    }

    /// <returns>Whether the row took focus, or will take it with the reveal that builds it.</returns>
    private bool FocusRow(object item, FocusState state)
    {
        if (_surface is null)
        {
            return false;
        }

        // A realized row takes focus as it is. The forced layout pass is only for a row that
        // ScrollIntoView has just asked for and the list has not built yet.
        Control? container = RowContainer(item) as Control;
        if (container is null)
        {
            _surface.UpdateLayout();
            container = RowContainer(item) as Control;
        }

        if (container is null && ReferenceEquals(_pendingReveal?.Item, item))
        {
            // The reveal that builds it is waiting for the frame; the focus goes with it.
            _pendingReveal = (item, state);
            return true;
        }

        return container?.Focus(state) == true;
    }
}
