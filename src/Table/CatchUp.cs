using System.Diagnostics;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Syno.TableView;

/// <summary>
/// What the list learns after an update: the rest of a change in count, told in slices (contract
/// section 5.3), and when it has laid the update out.
/// </summary>
public sealed partial class Table
{
    /// <summary>
    /// The list has not laid out this turn's view change in a frame yet. A reveal waits for the
    /// frame after that layout; see <see cref="ScrollIntoView(object)"/>.
    /// </summary>
    /// <remarks>
    /// The list counts the rows inserted and removed per layout tick, and in a tick with an insert
    /// it plays the insert animation on every container it builds: invisible for 300 ms, then a
    /// fade. A scroll in that tick to a row that has no container yet makes the panel recycle every
    /// row and build them all again, and a scroll to a row off screen builds the rows it brings in,
    /// so the rows built that way go blank for those 300 ms. The tick ends with the frame.
    /// <c>CompositionTarget.Rendering</c> fires only inside a frame, after that frame's layout, so it
    /// clears this. <c>LayoutUpdated</c> also fires from a synchronous <c>UpdateLayout</c> in the
    /// same tick, which would clear it too early.
    /// </remarks>
    private bool _layoutPending;

    /// <summary>
    /// The <see cref="Stopwatch"/> timestamp of the frame that laid out the last view change, where
    /// the rows it inserted start their <see cref="ArrivalDelay"/>.
    /// </summary>
    private long _laidOutAt;

    /// <summary>
    /// How long a row the list inserts stays invisible before it fades in. The platform does not
    /// publish its insert transition's timing, so this is the measured value in the remarks on
    /// <see cref="_layoutPending"/>.
    /// </summary>
    private static readonly TimeSpan ArrivalDelay = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// How long one slice of a change in count may run: a few milliseconds, so input waits at most
    /// that long however many rows the count changes by.
    /// </summary>
    private static readonly long SliceTicks = Stopwatch.Frequency * 4 / 1000;

    /// <summary>A slice of the change in count waits on the queue.</summary>
    private bool _catchingUp;

    /// <summary>The rows are scrolling, so rows that arrive wait; see <see cref="CatchUpSlice"/>.</summary>
    private bool _scrolling;

    /// <summary>The scroll viewer whose view changes <see cref="_scrolling"/> follows.</summary>
    private ScrollViewer? _watched;

    /// <summary>
    /// The table's own scroll to a different list's first row is under way. It recycles the
    /// containers the list holds at the old offset, which then show the new list's rows anyway,
    /// so the rows below the screen wait for <see cref="QueueRebind"/> instead of the scroll.
    /// </summary>
    private bool _ownScroll;

    /// <summary>Tell the list the change in count it is owed, until <paramref name="deadline"/>.</summary>
    private void CatchUp(long deadline)
    {
        if (_view.Behind)
        {
            _view.CatchUp(deadline);
            _realized = null;
        }
    }

    /// <summary>
    /// Tell the list the rest of a change in count in slices below input and below normal posted
    /// work (contract section 5.3). A newer update replaces what is left, because each slice tells
    /// the list what the view owes it now.
    /// </summary>
    private void QueueCatchUp()
    {
        if (_catchingUp || !_view.Behind || _detached)
        {
            return;
        }

        WatchScrolling();
        _catchingUp = DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            CatchUpSlice
        );
    }

    /// <remarks>
    /// Slices pause while a preparation runs, because its update can undo what they would tell,
    /// and the update queues the next slice. Rows wait to arrive while the rows scroll, because
    /// the list plays the insert animation on every container it builds in a layout tick with an
    /// insert (<see cref="_layoutPending"/>), and the rows a scroll brings in would stay blank for
    /// 300 ms; the scroll's end queues the next slice.
    /// </remarks>
    private void CatchUpSlice()
    {
        _catchingUp = false;
        if (_detached || _preparingView || (_scrolling && _view.Arriving))
        {
            return;
        }

        CatchUp(Stopwatch.GetTimestamp() + SliceTicks);
        QueueCatchUp();
    }

    /// <summary>
    /// Tell the list of the rows up to <paramref name="item"/>'s at once, so it can scroll to that
    /// row. The scroll then waits for the frame, because it would build its rows in the tick of
    /// these insertions (<see cref="_layoutPending"/>).
    /// </summary>
    private void CatchUpTo(object item)
    {
        int index = IndexInView(item);
        if (!_view.Arriving || index < _view.Count)
        {
            return;
        }

        _view.CatchUpTo(index);
        _realized = null;
        WaitForLayout();
    }

    /// <summary>Note that the list has a view change to lay out; see <see cref="_layoutPending"/>.</summary>
    private void WaitForLayout()
    {
        if (!_layoutPending)
        {
            _layoutPending = true;
            CompositionTarget.Rendering += OnLaidOut;
        }
    }

    private void WatchScrolling()
    {
        if (InnerScrollViewer() is not ScrollViewer scroller || ReferenceEquals(scroller, _watched))
        {
            return;
        }

        if (_watched is not null)
        {
            _watched.ViewChanging -= OnRowsScrolling;
            _watched.ViewChanged -= OnRowsScrolled;
        }

        _watched = scroller;
        _scrolling = false;
        scroller.ViewChanging += OnRowsScrolling;
        scroller.ViewChanged += OnRowsScrolled;
    }

    /// <summary>The rows start or keep scrolling: held rows below the screen show their rows first.</summary>
    private void OnRowsScrolling(object? sender, ScrollViewerViewChangingEventArgs args)
    {
        _scrolling = true;
        if (!_ownScroll)
        {
            FlushRebind();
        }
    }

    private void OnRowsScrolled(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        if (!args.IsIntermediate)
        {
            _scrolling = false;
            _ownScroll = false;
            QueueCatchUp();
        }
    }

    private void OnLaidOut(object? sender, object e)
    {
        CompositionTarget.Rendering -= OnLaidOut;
        _laidOutAt = Stopwatch.GetTimestamp();
        // The tick ends when the frame returns, so the note clears and the reveal runs past it.
        // A view change made inside a frame, from a Loaded or a SizeChanged handler, is laid out
        // after this event in the same frame, which is why the note cannot clear here.
        DispatcherQueue.TryEnqueue(() =>
        {
            _layoutPending = false;
            Reveal();
        });
    }
}
