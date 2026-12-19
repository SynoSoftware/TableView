using System.Collections;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Interop;
using Windows.Foundation.Collections;
using WinRT;

namespace Syno.TableView.Body;

/// <summary>
/// The live private view handed to the row surface. It applies the worker's prepared
/// removals, insertions and replacements, so a row that did not
/// change keeps its container and the list animates only what moved. The collection exposes no
/// <c>Move</c> operation. Never <c>Clear</c>: see <see cref="ClearItems"/>. The view also answers
/// the list's selection questions from the table's selection, so the list keeps none of its own:
/// see <see cref="IsSelected"/>.
/// </summary>
/// <remarks>
/// The view has two faces. <see cref="Rows"/> is the table's: every row of the projection, in
/// order. The collection itself is the list's: as many positions as the notices have told it of.
/// The two differ only at the end, while the list is still owed a change in count
/// (<see cref="CatchUp(long)"/>): rows past the list's count wait to arrive, and positions past
/// the last row are vacant and read as null, the platform's placeholder item. The list's face
/// gives out a <see cref="Placement"/> for each row it reads, never the row itself.
/// </remarks>
internal sealed class View : Collection<object?>, IBindableObservableVector, ISelectionInfo
{
    private readonly Positions _positions;
    private readonly Func<object, bool> _isSelected;
    private readonly Func<IEnumerable<int>> _selected;
    private Change _change = new();

    /// <param name="isSelected">Whether the table's selection holds a row.</param>
    /// <param name="selected">The positions of the selected rows in <see cref="Rows"/>, in any order.</param>
    internal View(Func<object, bool> isSelected, Func<IEnumerable<int>> selected)
        : this(new Positions(new List<object>()), isSelected, selected) { }

    private View(Positions positions, Func<object, bool> isSelected, Func<IEnumerable<int>> selected)
        : base(positions)
    {
        _positions = positions;
        _isSelected = isSelected;
        _selected = selected;
    }

    /// <summary>The table's face of the view: every row it shows, in order.</summary>
    internal IReadOnlyList<object> Rows => _positions.Rows;

    /// <summary>The list is still owed a change in count: its count is not the view's.</summary>
    internal bool Behind => Count != _positions.Rows.Count;

    /// <summary>Rows wait to arrive at the end, rather than vacant positions to leave.</summary>
    internal bool Arriving => Count < _positions.Rows.Count;

    // Native vector events avoid marshaling a .NET collection event and its item lists per row.
    public event BindableVectorChangedEventHandler? VectorChanged;

    protected override void InsertItem(int index, object? item)
    {
        base.InsertItem(index, item);
        Raise(CollectionChange.ItemInserted, index);
    }

    protected override void RemoveItem(int index)
    {
        base.RemoveItem(index);
        Raise(CollectionChange.ItemRemoved, index);
    }

    protected override void SetItem(int index, object? item)
    {
        base.SetItem(index, item);
        Raise(CollectionChange.ItemChanged, index);
    }

    /// <summary>
    /// Raise one notice with the one arguments object the view reuses, as WinUI's own vectors do
    /// (<c>DXamlCore::GetVectorChangedEventArgsFromPool</c>). A new object per notice gave every
    /// notice its own COM wrapper, GC handle and finalizable releaser. The list reads the
    /// arguments inside the notice; a listener that still holds them afterwards keeps them, and
    /// the next notice takes a new object, which is WinUI's own rule for its pool.
    /// </summary>
    private void Raise(CollectionChange kind, int index)
    {
        _positions.Told(kind, index);
        if (VectorChanged is not { } handler)
        {
            return;
        }

        Change change = _change;
        change.Kind = kind;
        change.At = index;
        handler(this, change);
        IntPtr held = MarshalInspectable<object>.FromManaged(change);
        if (Marshal.Release(held) > 0)
        {
            _change = new Change();
        }
    }

    private sealed class Change : IVectorChangedEventArgs
    {
        internal CollectionChange Kind;
        internal int At;

        public CollectionChange CollectionChange => Kind;
        public uint Index => (uint)At;
    }

    // ------------------------------------------------------------------ the change in count

    /// <summary>
    /// Tell the list the change in count it is still owed, one notice per position at the end of
    /// the view, until it knows the count or <paramref name="deadline"/>, a
    /// <see cref="Stopwatch"/> timestamp, has passed. Returns whether it knows the count.
    /// </summary>
    /// <remarks>
    /// The list keeps nothing but the count for a position it holds no container for, so the
    /// notices can trail the update that changed the count: contract section 5.3 says what a
    /// person sees meanwhile.
    /// </remarks>
    internal bool CatchUp(long deadline)
    {
        while (Behind && Stopwatch.GetTimestamp() < deadline)
        {
            if (Arriving)
            {
                Arrive(Count);
            }
            else
            {
                _positions.Count--;
                Raise(CollectionChange.ItemRemoved, _positions.Count);
            }
        }

        return !Behind;
    }

    /// <summary>Tell the list of the rows up to <paramref name="index"/>, so it can scroll to one.</summary>
    internal void CatchUpTo(int index)
    {
        while (Arriving && Count <= index)
        {
            Arrive(Count);
        }
    }

    /// <summary>
    /// Tell the list of a row arriving at <paramref name="at"/>, as the platform's placeholder,
    /// null. The list reads the inserted item inside the notice and wraps it for COM, so
    /// announcing the row itself gave every row the table ever inserted a wrapper, a GC handle and
    /// a finalizable releaser, on screen or not: 165,559 wrappers for 159,810 peers. Inside a
    /// notice the panel only records the insertion (<c>ModernCollectionBasePanel::OnItemAdded</c>)
    /// and builds containers in its next layout, which reads the row standing there by then.
    /// </summary>
    private void Arrive(int at)
    {
        _positions.Placeholder = at;
        _positions.Count++;
        try
        {
            Raise(CollectionChange.ItemInserted, at);
        }
        finally
        {
            _positions.Placeholder = -1;
        }
    }

    // ------------------------------------------------------------------ selection

    /// <summary>
    /// The list asks this when it builds a container and after every range call, so a container is
    /// right as built and nothing is re-applied after a reconcile.
    /// </summary>
    /// <remarks>
    /// A list that keeps a selection of its own drops a row from it on the row's removal, and a
    /// reorder is a removal, so the table had to clear the list's selection and apply its own
    /// again after every reconcile. That re-apply made the list scroll to the first selected row
    /// with a forced layout in the reconcile's own tick, and the rows that scroll built took the
    /// insert animation: blank for its first 300 ms.
    /// </remarks>
    public bool IsSelected(int index) =>
        index >= 0 && index < Count && index < _positions.Rows.Count && _isSelected(_positions.Rows[index]);

    /// <summary>
    /// Called by the list for its own gestures, a press, a tap, Space or Ctrl+A on a container,
    /// and by the table's own range calls. The table arbitrates every gesture itself and has
    /// applied its own changes before it calls, so nothing changes here; the list then re-reads
    /// every realized row through <see cref="IsSelected"/>.
    /// </summary>
    public void SelectRange(ItemIndexRange itemIndexRange) { }

    /// <inheritdoc cref="SelectRange"/>
    public void DeselectRange(ItemIndexRange itemIndexRange) { }

    /// <summary>The selected positions the list knows of, as runs, read from the selection.</summary>
    public IReadOnlyList<ItemIndexRange> GetSelectedRanges()
    {
        int end = Math.Min(Count, _positions.Rows.Count);
        List<int> positions = _selected().Where(index => index >= 0 && index < end).ToList();
        positions.Sort();

        List<ItemIndexRange> ranges = new();
        int start = -1;
        int last = -2;
        foreach (int index in positions)
        {
            if (index != last + 1)
            {
                if (start >= 0)
                {
                    ranges.Add(new ItemIndexRange(start, (uint)(last - start + 1)));
                }

                start = index;
            }

            last = index;
        }

        if (start >= 0)
        {
            ranges.Add(new ItemIndexRange(start, (uint)(last - start + 1)));
        }

        return ranges;
    }

    internal void Apply(Changes changes)
    {
        foreach (var edit in changes.Edits)
        {
            switch (edit.Kind)
            {
                case EditKind.Remove:
                    RemoveAt(edit.Index);
                    break;
                case EditKind.Insert:
                    Insert(edit.Index, edit.Row!);
                    break;
                case EditKind.Replace:
                    _positions.List[edit.Index] = edit.Row!;
                    break;
                case EditKind.Resize:
                    // A longer view's new positions are null only until the replacements that
                    // follow place every one of them (Changes.Resize).
                    CollectionsMarshal.SetCount(_positions.List, edit.Index);
                    break;
            }
        }
    }

    /// <summary>
    /// The list recycled the container that recorded <paramref name="item"/>, so it records it no
    /// longer.
    /// </summary>
    internal void Recycled(object? item)
    {
        if (item is Placement placement)
        {
            _positions.Recycled(placement);
        }
    }

    /// <summary>
    /// Forget the placements outside the list's cache, <paramref name="first"/> to
    /// <paramref name="last"/>, except the one at <paramref name="pinned"/>. A container far
    /// from the screen keeps its placement, which then only answers -1 to <c>IndexOf</c>.
    /// </summary>
    /// <remarks>
    /// The list reads positions it never builds a container for, as UI Automation's
    /// <c>FindItemByProperty</c> does for every position, and each read gives out a placement.
    /// </remarks>
    internal void LetGo(int first, int last, int? pinned) => _positions.LetGo(first, last, pinned);

    /// <summary>
    /// Show a hierarchy's rows after an update, and return whether any row joined, left or moved.
    /// The list is told, with notices at their positions, every row that leaves, joins or moves
    /// among the containers it holds, as <see cref="Changes"/> tells it for a flat table, and the
    /// change in count above its cache, as the flat table tells the membership inside its cache.
    /// Every other position takes its row without a notice, and the rest of the change in count
    /// reaches the list at its end (<see cref="CatchUp(long)"/>). The work is sized by the
    /// containers and by the change in count above the cache, not by the rows.
    /// </summary>
    /// <param name="before">The rows the list was last told of.</param>
    /// <param name="realized">The positions the list holds a container for, ascending.</param>
    /// <param name="cached">
    /// The first position of the list's cache. A container above it is one the list pinned, such
    /// as the focused row's, and the change in count between it and the cache is told too.
    /// </param>
    /// <remarks>
    /// A change in count above the cache is told row by row, because the list takes no notice for
    /// several rows and a reset drops every container. A count that changes inside or below the
    /// cache is told at the end instead, so a folder of any size that opens on screen costs notices
    /// only for the containers it moves.
    /// </remarks>
    internal bool Show(Tree before, Tree.Grown grown, IReadOnlyList<int> realized, int cached)
    {
        Tree after = grown.Tree;
        IReadOnlyList<Tree.Splice> splices = grown.Shown.Splices;
        _positions.Rows = after;
        bool changed = false;
        foreach (Tree.Splice splice in splices)
            changed |= splice.Removed > 0 || splice.Inserted > 0;
        if (!changed)
            return false;

        // A container on a vacant position shows no row and takes no part.
        int end = Math.Min(Count, before.Count);
        List<Held> held = new(realized.Count);
        int top = -1;
        foreach (int index in realized)
        {
            if (index >= end)
                break;
            held.Add(new(before[index], index));
            if (top < 0 && index >= cached)
                top = index;
        }

        if (held.Count == 0)
            return true;
        TellAbove(splices, top >= 0 ? top : held[0].At, held);
        held.RemoveAll(container => container.At < 0);

        List<Run> runs = [];
        for (int i = 0; i < held.Count; i++)
        {
            int at = held[i].At;
            if (runs.Count > 0 && runs[^1].End == at)
                runs[^1] = runs[^1] with { End = at + 1 };
            else
                runs.Add(new(at, at + 1, i));
        }

        // Every run loses its leaving rows before any run gains its new ones, highest run first,
        // so no row is in the list twice and no run's removals move a run below it.
        List<int>[] stayed = new List<int>[runs.Count];
        for (int r = runs.Count - 1; r >= 0; r--)
            stayed[r] = RemoveFromRun(after, runs[r], held);
        for (int r = 0; r < runs.Count; r++)
            InsertIntoRun(after, runs[r], stayed[r]);

        return true;
    }

    /// <summary>
    /// Show a hierarchy's rows that share no row with the rows before, a different list, or a sort
    /// command's new order. Every position takes its new row without a notice, as
    /// <see cref="Changes"/> flips a flat table's, and the change in count reaches the list at its
    /// end.
    /// </summary>
    internal void Flip(Tree after) => _positions.Rows = after;

    /// <summary>A container's row before the update, and its position in the list, or -1 once the list was told the row left.</summary>
    private readonly record struct Held(object Row, int At);

    /// <summary>Containers at consecutive positions: <c>Start</c> up to <c>End</c>, the first of them at <c>First</c> in the held containers.</summary>
    private readonly record struct Run(int Start, int End, int First);

    /// <summary>
    /// Tell the list the splices' changes in count above <paramref name="top"/>, the first
    /// container of the cache, where they happen, and move the held containers with them.
    /// </summary>
    private void TellAbove(IReadOnlyList<Tree.Splice> splices, int top, List<Held> held)
    {
        foreach (Tree.Splice splice in splices)
        {
            // Positions up to the shorter of the two runs are replaced; past it the count changes.
            int at = splice.At + Math.Min(splice.Removed, splice.Inserted);
            int difference = splice.Inserted - splice.Removed;
            if (difference > 0 && at <= top)
            {
                for (int i = 0; i < difference; i++)
                    Arrive(at + i);
                Move(held, at, difference);
                top += difference;
            }
            else if (difference < 0 && at < top)
            {
                // A removal that reaches into the cache leaves the rest to the runs.
                int above = Math.Min(-difference, top - at);
                for (int i = 0; i < above; i++)
                {
                    _positions.Count--;
                    Raise(CollectionChange.ItemRemoved, at);
                }

                Move(held, at, -above);
                top -= above;
            }
        }
    }

    /// <summary>
    /// Move the held containers after <paramref name="count"/> positions joined at
    /// <paramref name="at"/>, or left from it when negative. A container whose position left is
    /// marked gone.
    /// </summary>
    private static void Move(List<Held> held, int at, int count)
    {
        for (int i = 0; i < held.Count; i++)
        {
            int position = held[i].At;
            if (position < at)
                continue;
            held[i] = held[i] with { At = count < 0 && position < at - count ? -1 : position + count };
        }
    }

    /// <summary>
    /// Remove from a run of containers, highest first, every row that does not stay in it: a row
    /// stays when its new position is in the run and it belongs to a longest run of such rows
    /// whose positions increase. Returns the new positions of the rows that stay, ascending.
    /// </summary>
    private List<int> RemoveFromRun(Tree after, Run run, List<Held> held)
    {
        int count = run.End - run.Start;
        int[] target = new int[count];
        for (int i = 0; i < count; i++)
        {
            int to = after.IndexOf(held[run.First + i].Row);
            target[i] = to >= run.Start && to < run.End ? to : -1;
        }

        bool[] stays = Changes.Longest(target);
        for (int i = count - 1; i >= 0; i--)
        {
            if (stays[i])
                continue;
            _positions.Count--;
            Raise(CollectionChange.ItemRemoved, run.Start + i);
        }

        List<int> stayed = new(count);
        for (int i = 0; i < count; i++)
        {
            if (stays[i])
                stayed.Add(target[i]);
        }

        return stayed;
    }

    /// <summary>
    /// Insert into a run, ascending, every position whose row did not stay there. A position past
    /// the last row stays vacant, so a run at the end may end shorter.
    /// </summary>
    /// <param name="stayed">The positions of the rows that stayed, ascending.</param>
    private void InsertIntoRun(Tree after, Run run, List<int> stayed)
    {
        int next = 0;
        int end = Math.Min(run.End, after.Count);
        for (int index = run.Start; index < end; index++)
        {
            if (next < stayed.Count && stayed[next] == index)
            {
                next++;
                continue;
            }

            Arrive(index);
        }
    }

    /// <summary>
    /// Refused. A reset makes the list drop every container: the rows that leave vanish instead of
    /// animating out, and the new rows appear in one step, which the owner reads as a flash. Every
    /// change applies the worker's <see cref="Changes"/> in place.
    /// </summary>
    protected override void ClearItems() =>
        throw new NotSupportedException(
            "Never Clear a displayed collection: the list drops every container and nothing "
                + "animates. Reconcile the snapshot in place instead."
        );

    /// <summary>
    /// The list's face of the rows: the positions it has been told of. Past the last row a position
    /// is vacant and reads as null; a row past <see cref="Count"/> has not arrived.
    /// </summary>
    private sealed class Positions(List<object> list) : IList<object?>
    {
        /// <summary>A flat table's rows, which its edits change in place.</summary>
        internal List<object> List { get; } = list;

        /// <summary>The rows the positions read: <see cref="List"/>, or a hierarchy's tree.</summary>
        internal IReadOnlyList<object> Rows { get; set; } = list;

        /// <summary>The position an insertion notice announces as a placeholder, or -1.</summary>
        internal int Placeholder { get; set; } = -1;

        /// <summary>How many positions the list has been told of.</summary>
        public int Count { get; set; }

        public bool IsReadOnly => false;

        /// <summary>
        /// The placements given out, ascending by position, at most one per position. A placement
        /// stays while its container may show its position, and a placement that left is never
        /// given out again while the list may record it.
        /// </summary>
        private readonly List<Placement> _placed = [];

        /// <summary>
        /// The list reads a position: the placement it was given there, while that placement
        /// still stands for the position's row, or else a placement for the row.
        /// </summary>
        public object? this[int index]
        {
            get
            {
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count, nameof(index));
                object? row = index < Rows.Count && index != Placeholder ? Rows[index] : null;
                return row is null ? null : Place(row, index);
            }
            set => List[index] = value ?? throw new ArgumentNullException(nameof(value));
        }

        public int IndexOf(object? item)
        {
            if (item is null)
                return -1;
            if (item is Placement placement)
            {
                int found = Find(placement.At);
                return found >= 0 && ReferenceEquals(_placed[found], placement) && placement.At < Count
                    ? placement.At
                    : -1;
            }
            if (Rows is not Tree tree)
                return List.IndexOf(item, 0, Math.Min(Count, List.Count));
            int index = tree.IndexOf(item);
            return index >= 0 && index < Count && ReferenceEquals(tree[index], item) ? index : -1;
        }

        private Placement Place(object row, int at)
        {
            int found = Find(at);
            if (found >= 0 && ReferenceEquals(_placed[found].Row, row))
            {
                return _placed[found];
            }

            Placement placement = new(row, at);

            // A placement that stood for an earlier row stays with the container that records it.
            if (found >= 0)
            {
                _placed[found] = placement;
            }
            else
            {
                _placed.Insert(~found, placement);
            }

            return placement;
        }

        /// <summary>
        /// The index in <see cref="_placed"/> of the placement at <paramref name="at"/>, or the
        /// bitwise complement of the index where one would go.
        /// </summary>
        private int Find(int at)
        {
            int low = 0;
            int high = _placed.Count - 1;
            while (low <= high)
            {
                int middle = low + (high - low) / 2;
                int position = _placed[middle].At;
                if (position == at)
                {
                    return middle;
                }

                if (position < at)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle - 1;
                }
            }

            return ~low;
        }

        /// <summary>
        /// Move the placements with a notice, before the list reads it, so a container's position
        /// and its placement's stay equal: the list moves its containers by the same notices. A
        /// placement whose position is removed or replaced leaves; its container, which may still
        /// animate out, keeps it.
        /// </summary>
        internal void Told(CollectionChange kind, int index)
        {
            int found = Find(index);
            int from = found >= 0 ? found : ~found;
            if (kind == CollectionChange.ItemInserted)
            {
                for (int i = from; i < _placed.Count; i++)
                {
                    _placed[i].At++;
                }

                return;
            }

            if (found >= 0)
            {
                _placed.RemoveAt(found);
            }

            if (kind == CollectionChange.ItemRemoved)
            {
                for (int i = from; i < _placed.Count; i++)
                {
                    _placed[i].At--;
                }
            }
        }

        /// <summary>
        /// The list recycled the container that recorded <paramref name="placement"/>, so the
        /// placement leaves. The container may keep it as content until the list fills it again,
        /// and the list sets a content only when it changed, in the phase where it fills rows
        /// while they scroll. So the position's next container gets a new placement; one given out
        /// again would need the table to fill the row itself, outside that phase.
        /// </summary>
        internal void Recycled(Placement placement)
        {
            int found = Find(placement.At);
            if (found >= 0 && ReferenceEquals(_placed[found], placement))
            {
                _placed.RemoveAt(found);
            }
        }

        /// <inheritdoc cref="View.LetGo"/>
        internal void LetGo(int first, int last, int? pinned) =>
            _placed.RemoveAll(placement =>
                (placement.At < first || placement.At > last) && placement.At != pinned);

        public void Insert(int index, object? item)
        {
            List.Insert(index, item ?? throw new ArgumentNullException(nameof(item)));
            Count++;
        }

        public void RemoveAt(int index)
        {
            List.RemoveAt(index);
            Count--;
        }

        public void Add(object? item) => Insert(Count, item);

        public void Clear() => throw new NotSupportedException();

        public bool Contains(object? item) => IndexOf(item) >= 0;

        public bool Remove(object? item)
        {
            int index = IndexOf(item);
            if (index < 0)
            {
                return false;
            }

            RemoveAt(index);
            return true;
        }

        public void CopyTo(object?[] array, int arrayIndex)
        {
            for (int i = 0; i < Count; i++)
            {
                array[arrayIndex + i] = this[i];
            }
        }

        public IEnumerator<object?> GetEnumerator()
        {
            for (int i = 0; i < Count; i++)
            {
                yield return this[i];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
