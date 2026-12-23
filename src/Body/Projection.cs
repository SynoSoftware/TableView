using System.Buffers;
using System.Diagnostics;

namespace Syno.TableView.Body;

/// <summary>
/// Prepares one update of a flat table's display projection from captured values and the rows'
/// <see cref="Slots"/>, without accessing WinUI. A hierarchy's rows are prepared by
/// <see cref="Tree"/> instead.
/// </summary>
internal sealed class Projection
{
    internal sealed record Rows
    {
        internal required object[] Source { get; init; }
        internal required ItemIdentity Identity { get; init; }
        internal Type? RowType { get; init; }
    }

    internal sealed record Ordering
    {
        /// <summary>Creates the sort column's key store; null when the table does not sort locally.</summary>
        internal Func<SortKeys>? Keys { get; init; }

        /// <summary>The keys a sort or layout request read on the UI thread for that column.</summary>
        internal SortKeys? Read { get; init; }

        internal SortDirection Direction { get; init; }
        internal bool Reorders { get; init; }
        internal bool Changed { get; init; }
        internal TimeSpan Interval { get; init; }
        internal long? SettledAt { get; init; }
        internal bool Showing { get; init; }
    }

    internal sealed record Holding
    {
        internal bool Pointed { get; init; }
        internal object? PointedRow { get; init; }
        internal object? MenuRow { get; init; }

        /// <summary>The keys of the rows the view holds now.</summary>
        internal required HashSet<object> Held { get; init; }

        internal required IReadOnlyDictionary<object, (bool Present, long Named)> Released { get; init; }
        internal TimeSpan Lifetime { get; init; }
        internal IReadOnlyList<Release> Releases { get; init; } = [];

        /// <summary>
        /// The source is a list the person chose (<c>Table.Withdraw</c>), so it applies whole, as
        /// a different list.
        /// </summary>
        internal bool Caused { get; init; }
    }

    /// <summary>
    /// Rows <c>Table.Release</c> named, each with whether the view showed it then, and the source
    /// as it was then.
    /// </summary>
    internal sealed record Release(IReadOnlyList<(object Row, bool Shown)> Items, IReadOnlyList<object> Source, long Named)
    {
        internal bool WaitingOnly { get; init; }
    }

    /// <summary>
    /// The rows <c>Table.RefreshView</c> named as changed since a preparation last took them, or,
    /// with <see cref="All"/>, a refresh that named none, so every row may have changed.
    /// </summary>
    internal sealed record Refresh(IReadOnlyList<object> Rows, bool All);

    internal sealed record Input(Rows Rows, Ordering Ordering, Holding Holding, Changes.Screen Screen)
    {
        internal Refresh Refresh { get; init; } = new([], false);
    }

    internal sealed record Prepared
    {
        internal required HashSet<object> Held { get; init; }
        internal required IReadOnlyDictionary<object, (bool Present, long Named)> Released { get; init; }
        internal required Changes Changes { get; init; }

        /// <summary>How long the order still waits for its settle, or null when this update is one.</summary>
        internal TimeSpan? SettleAfter { get; init; }
    }

    private static readonly HashSet<int> NoPins = [];

    private readonly Input _input;
    private readonly Slots _slots;
    private readonly ItemIdentity _identity;
    private readonly Comparison<int> _compare;
    private readonly Dictionary<object, (bool Present, long Named)> _released;
    private HashSet<object> _held;
    private IReadOnlyList<object> _source = [];
    private TimeSpan? _settleAfter;
    private CancellationToken _cancellation;

    internal Projection(Input input, Slots slots)
    {
        _input = input;
        _slots = slots;
        _identity = input.Rows.Identity;
        _compare = Compare;
        _released = new(input.Holding.Released, _identity);
        _held = input.Holding.Held;
    }

    /// <param name="cancellation">
    /// Cancelled by a newer request, which makes this result obsolete. A cancelled preparation
    /// leaves the slots as a discarded one does.
    /// </param>
    internal Prepared Prepare(CancellationToken cancellation)
    {
        _cancellation = cancellation;
        var rows = _input.Rows;
        _source = rows.Source;
        _slots.Begin();
        _slots.Number(_source, rows.RowType, cancellation);
        cancellation.ThrowIfCancellationRequested();
        _slots.SortBy(_input.Ordering.Keys, _input.Ordering.Read, _input.Ordering.Direction);
        if (_input.Refresh.All)
            _slots.NameEvery();
        else
            _slots.Name(_input.Refresh.Rows);
        AddReleases();
        (bool arranged, IReadOnlySet<int> pinned) = _input.Ordering.Changed || _input.Holding.Caused
            ? ChangedOrder()
            : ViewOrder();
        cancellation.ThrowIfCancellationRequested();
        var changes = new Changes();
        // A kept order of the source the view already shows has nothing to change.
        if (arranged || !_slots.Shows(_source))
        {
            changes.Prepare(_slots.View, _slots.Shown, arranged ? _slots.Order : _slots.Shown,
                _slots.Targets, _slots.Row, _input.Screen, pinned, _input.Holding.Caused, _input.Ordering.Changed);
        }
        _slots.Remap();
        return new Prepared
        {
            Held = _held,
            Released = _released,
            Changes = changes,
            SettleAfter = _settleAfter,
        };
    }

    /// <summary>
    /// Record what each new <see cref="Release"/> expects: a row the view showed as the source had
    /// it is to leave, a row it did not show is to arrive, and a held or waiting row is to end as
    /// the source had it.
    /// </summary>
    private void AddReleases()
    {
        foreach (var release in _input.Holding.Releases)
        {
            HashSet<object>? live = ReferenceEquals(release.Source, _source) ? null : new(release.Source, _identity);
            foreach ((object row, bool shown) in release.Items)
            {
                bool present = live?.Contains(row) ?? InSource(row);
                if (!release.WaitingOnly || present && !shown)
                    _released[row] = (present == shown ? !present : present, release.Named);
            }
        }
    }

    private bool InSource(object row) => _slots.SlotOf(row) is var slot && slot >= 0 && _slots.InSource(slot);

    /// <summary>
    /// The person's own sort or list, applied whole: every row takes its place now, and none is
    /// held, waits or keeps its index.
    /// </summary>
    private (bool Arranged, IReadOnlySet<int> Pinned) ChangedOrder()
    {
        List<object> released = Fulfilled();
        Arrange(Sorted(staying: false));
        AcceptHold([], released);
        return (true, NoPins);
    }

    /// <summary>The slots' order buffer holds <paramref name="count"/> rows to show; make them the prepared order.</summary>
    private void Arrange(int count) => _slots.Arrange(count, sorted: _slots.Keys is not null);

    /// <summary>
    /// Write the rows to show into the slots' order buffer, sorted when the table sorts, and
    /// return how many there are: every row of the source, or, when <paramref name="staying"/>,
    /// only the rows the view already shows.
    /// </summary>
    /// <remarks>
    /// A sort reads a row's key only when the row is not in the view or the host named it as
    /// changed (<see cref="Slots.IsStale"/>), because every other row's key is the one the last
    /// sort placed it by. So a sort that can trust the view's order merges: the rows that need a
    /// place are sorted on their own and each is placed into the view's order by binary search,
    /// which compares about <c>C log N</c> times for C such rows instead of <c>N log N</c>.
    /// </remarks>
    private int Sorted(bool staying)
    {
        ReadOnlySpan<int> source = _slots.Source;
        int[] order = _slots.OrderBuffer(source.Length);
        int count = 0;
        if (_slots.Keys is null)
        {
            foreach (int slot in source)
            {
                if (!staying || _slots.InView(slot))
                    order[count++] = slot;
            }
            return count;
        }
        if (!_slots.Unsorted && _slots.Shown.Count > 0)
            return Merge(staying, order);
        foreach (int slot in source)
        {
            if (staying && !_slots.InView(slot))
                continue;
            // Reading a key calls the host's selector, the longest part of a full sort.
            if ((count & 4095) == 0)
            {
                _cancellation.ThrowIfCancellationRequested();
            }

            ReadKey(slot);
            order[count++] = slot;
        }
        order.AsSpan(0, count).Sort(_compare);
        return count;
    }

    private int Merge(bool staying, int[] order)
    {
        int count = 0;
        foreach (int slot in _slots.Shown)
        {
            if (_slots.InSource(slot) && !_slots.IsStale(slot))
                order[count++] = slot;
        }
        ReadOnlySpan<int> source = _slots.Source;
        int[] placing = ArrayPool<int>.Shared.Rent(source.Length);
        try
        {
            int placed = 0;
            foreach (int slot in source)
            {
                if (_slots.InView(slot) ? !_slots.IsStale(slot) : staying)
                    continue;
                _slots.Keys!.Read(slot, _slots.Row(slot));
                placing[placed++] = slot;
            }
            placing.AsSpan(0, placed).Sort(_compare);

            // From the back, so each row of the view's order moves once.
            int end = count;
            int write = count + placed;
            for (int i = placed - 1; i >= 0; i--)
            {
                int slot = placing[i];
                int low = 0;
                int high = end;
                while (low < high)
                {
                    int middle = (low + high) >>> 1;
                    if (Compare(order[middle], slot) > 0)
                        high = middle;
                    else
                        low = middle + 1;
                }
                write -= end - low;
                Array.Copy(order, low, order, write, end - low);
                order[--write] = slot;
                end = low;
            }
            return count + placed;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(placing);
        }
    }

    private void ReadKey(int slot)
    {
        if (_slots.IsStale(slot) || !_slots.InView(slot))
            _slots.Keys!.Read(slot, _slots.Row(slot));
    }

    /// <summary>
    /// The sort column's order, and the source's order between rows whose keys are equal, so the
    /// result is the one a stable sort of the source gives.
    /// </summary>
    private int Compare(int left, int right)
    {
        int order = _slots.Keys!.Compare(left, right, _input.Ordering.Direction == SortDirection.Descending);
        return order != 0 ? order : _slots.SourceAt(left).CompareTo(_slots.SourceAt(right));
    }

    /// <summary>
    /// The order the rows are actually shown in: the sorted source, except that rows already on
    /// screen are left where they are between reorders, and that held rows and the pointed row keep
    /// their index.
    /// </summary>
    /// <remarks>
    /// A sort over a value the source keeps changing would otherwise re-order the whole table every
    /// time the source publishes. A table that reshuffles a whole screen because one row completed
    /// cannot be clicked on: the row being reached for moves out from under the pointer. The owner
    /// chose a cadence for that reason, not for the milliseconds.
    /// <para>
    /// Membership waits with position. WinUI's list animates no add or remove that comes within one
    /// second of its previous change (<c>fastmutationThreshold</c> in its
    /// <c>ModernCollectionBasePanel</c>), so rows that arrived or left one by one between settles
    /// would appear and vanish without their transition. Inside the interval the hold of
    /// section 5.3 therefore keeps a row that leaves and holds back a row that arrives, as it does
    /// while the rows are pointed at, and the settle applies them with the moves in one update.
    /// <see cref="Hold"/> names the changes that apply at once. When the rows do take their sorted
    /// places, the pointed row keeps its own (section 9).
    /// </para>
    /// <para>
    /// Inside the interval, a refresh of the source the view already shows changes nothing: the
    /// rows, their instances and the held rows are those of the last update. It only records the
    /// rows the host named, so it costs work in proportion to them.
    /// </para>
    /// </remarks>
    /// <returns>
    /// Whether the slots hold a new order, and the rows that keep their index, whose containers the
    /// reconcile keeps.
    /// </returns>
    private (bool Arranged, IReadOnlySet<int> Pinned) ViewOrder()
    {
        Ordering ordering = _input.Ordering;
        TimeSpan? wait = SettleWait(
            ordering.Interval, ordering.SettledAt, _slots.Shown.Count == 0, ordering.Showing);
        bool settles = wait is null;
        if (!settles && _input.Holding.Releases.Count == 0 && _slots.Shows(_source))
        {
            _settleAfter = wait;
            return (false, NoPins);
        }
        var (staying, held, released) = Hold(waits: !settles);

        // A kept update keeps the order the view already has, so all it needs from the source is
        // which rows are in it, and sorting to answer a question about membership is work thrown
        // away.
        //
        // A membership change the hold let through is never kept back, so it is also never
        // settled: Kept refuses it, and the sorted order is what the arriving row needs anyway.
        bool keeps = !settles && Kept(staying);
        IReadOnlySet<int> pinned = NoPins;
        if (!keeps)
            Arrange(Pin(Sorted(staying), staying, held, out pinned));
        // A failed comparison must not consume a release or change held-row interactivity.
        AcceptHold(held, released);
        if (keeps)
            _settleAfter = wait;
        return (!keeps, pinned);
    }

    /// <summary>
    /// How long a change of order waits for the settle at the end of the sort interval, or null
    /// when it applies now. A flat table and a hierarchy settle by this one rule.
    /// </summary>
    /// <param name="interval">The sort interval, or zero when the sort never waits.</param>
    /// <param name="settledAt">The <see cref="Stopwatch"/> timestamp of the last settle, or null before the first.</param>
    /// <param name="empty">The view shows no rows.</param>
    /// <param name="showing">A frame has not yet shown the last settle.</param>
    internal static TimeSpan? SettleWait(TimeSpan interval, long? settledAt, bool empty, bool showing)
    {
        // Natural order belongs to the host, which reorders when it means to, and the row-order
        // column shows that same order, so holding it would delay the person's own reorder; an
        // empty view has no established order to preserve; and a zero interval is the host asking
        // for none of this. Until a frame shows the last settle, every update is one, so the
        // changes of one turn land in one update.
        if (interval <= TimeSpan.Zero || empty || showing || settledAt is not long at)
            return null;
        TimeSpan elapsed = Stopwatch.GetElapsedTime(at);
        return elapsed >= interval ? null : interval - elapsed;
    }

    /// <summary>
    /// The view's order can stay: the rows it shows, held rows aside, are exactly the rows to
    /// show. Keeping it then costs nothing but the instance swaps the reconcile makes.
    /// </summary>
    /// <remarks>
    /// A kept order never merges membership: a source that adds or removes a row is not kept, and
    /// the caller takes the sorted order for it, which puts the arrival where it belongs straight
    /// away. While the rows are pointed at, and inside the settling interval, the hold has already
    /// deferred every membership change, so the rows are always the same.
    /// <para>
    /// This also keeps the cost bounded. A held order is not sorted, so placing arrivals into it
    /// would scan it for each one and still give close to arbitrary positions, and a wider filter
    /// can bring back most rows at once.
    /// </para>
    /// </remarks>
    private bool Kept(bool staying)
    {
        if (staying)
            return true;
        if (_slots.Source.Length != _slots.Shown.Count)
            return false;
        foreach (int slot in _slots.Shown)
        {
            if (!_slots.InSource(slot))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Whether only the rows the view already shows are shown. While the rows are pointed at, or
    /// while the change <paramref name="waits"/> for the settle, that is so, and every shown row
    /// the source no longer has becomes a held row.
    /// </summary>
    /// <remarks>
    /// An empty view takes its rows at once: nothing is on screen to be moved. So does a source
    /// that carries a change named by <see cref="Release"/>, and, with the pointer away, a source
    /// that shares no row with the view: a different list, or an emptied one, does not wait.
    /// </remarks>
    private (bool Staying, List<int> Held, List<object> Released) Hold(bool waits)
    {
        bool holds = _slots.Shown.Count > 0 && (_input.Holding.Pointed || waits);
        List<object> released = Fulfilled();
        if (released.Count > 0 || !holds)
        {
            return (false, [], released);
        }

        List<int> held = [];
        int staying = 0;
        foreach (int slot in _slots.Shown)
        {
            if (_slots.InSource(slot))
                staying++;
            else
                held.Add(slot);
        }

        if (staying == 0 && !_input.Holding.Pointed)
        {
            return (false, [], released);
        }

        return (true, held, released);
    }

    /// <summary>The rows <see cref="Release"/> named whose change this source carries.</summary>
    private List<object> Fulfilled()
    {
        if (_released.Count == 0)
        {
            return [];
        }

        // An entry whose change did not come within its lifetime ends here, so it cannot let a
        // later background change through the hold.
        foreach (object row in _released
            .Where(entry => Stopwatch.GetElapsedTime(entry.Value.Named) > _input.Holding.Lifetime)
            .Select(entry => entry.Key).ToList())
        {
            _released.Remove(row);
        }

        return _released
            .Where(entry => InSource(entry.Key) == entry.Value.Present)
            .Select(entry => entry.Key)
            .ToList();
    }

    private void AcceptHold(List<int> held, List<object> released)
    {
        _held = new HashSet<object>(held.Count, _identity.KeyComparer);
        foreach (int slot in held)
            _held.Add(_identity.KeyOf(_slots.Row(slot)));
        foreach (object row in released)
            _released.Remove(row);
    }

    /// <summary>
    /// Put every held row back at the index it has, and, under a sort that reorders, the pointed row
    /// and the row whose menu is open at theirs; every other row takes the next free place in the
    /// <paramref name="count"/> sorted rows of the order buffer. Also reports those rows, so the
    /// reconcile keeps their containers, and returns the order's new length.
    /// </summary>
    /// <remarks>
    /// While the rows are pointed at, the hold keeps membership unchanged, so the result has exactly
    /// the view's count and every pinned index is a place in it.
    /// </remarks>
    private int Pin(int count, bool staying, List<int> held, out IReadOnlySet<int> pinned)
    {
        pinned = NoPins;
        bool reorders = _input.Ordering.Reorders;
        int menu = reorders ? _slots.SlotOf(_input.Holding.MenuRow) : -1;
        int pointed = reorders ? _slots.SlotOf(_input.Holding.PointedRow) : -1;
        if (held.Count == 0 && menu < 0 && pointed < 0)
        {
            return count;
        }

        ReadOnlySpan<int> shown = _slots.Shown;
        int length = count + held.Count;
        int[] at = ArrayPool<int>.Shared.Rent(length);
        int[] sorted = ArrayPool<int>.Shared.Rent(count);
        try
        {
            HashSet<int> pins = [];
            for (int i = 0; i < length; i++)
            {
                at[i] = -1;
                if (i >= shown.Length)
                    continue;
                int slot = shown[i];
                if (staying && !_slots.InSource(slot)
                    || (slot == menu || slot == pointed) && _slots.InSource(slot))
                {
                    at[i] = slot;
                    pins.Add(slot);
                }
            }

            if (pins.Count == 0)
            {
                return count;
            }

            Array.Copy(_slots.OrderBuffer(count), sorted, count);
            int[] order = _slots.OrderBuffer(length);
            int next = 0;
            for (int i = 0; i < length; i++)
            {
                if (at[i] >= 0)
                {
                    order[i] = at[i];
                    continue;
                }

                while (pins.Contains(sorted[next]))
                {
                    next++;
                }

                order[i] = sorted[next++];
            }

            foreach (int slot in pins)
            {
                if (slot == menu || slot == pointed)
                    _slots.Pin(slot);
            }

            pinned = pins;
            return length;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(at);
            ArrayPool<int>.Shared.Return(sorted);
        }
    }
}
