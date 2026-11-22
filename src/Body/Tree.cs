using System.Collections;

namespace Syno.TableView.Body;

/// <summary>
/// A hierarchy's rows as one immutable state: every captured group of children, which of them are
/// open, and the visible rows that follows from both. The preparation worker builds the next state
/// (<see cref="Grow"/>) while the UI thread reads this one, which the view shows as its rows.
/// </summary>
/// <remarks>
/// No list of visible rows exists. An open group is a <see cref="Branch"/> that keeps only its open
/// children and the rows each of them shows, so finding the row at a visible index, or the index of
/// a row, costs about <c>depth × log(open children)</c>, and opening a folder of k rows costs the
/// worker k place entries and the UI thread nothing per row. Contract section "Cost of enabled
/// hierarchy" in hierarchy.md states what this bounds.
/// </remarks>
internal sealed partial class Tree : IReadOnlyList<object>
{
    internal Tree(ItemIdentity identity)
        : this(Group.Empty, Branch.Empty, new Places(identity), null, 0) { }

    private Tree(Group roots, Branch view, Places places, Sorting? sorting, int generation)
    {
        Roots = roots;
        View = view;
        Places = places;
        Sort = sorting;
        Generation = generation;
    }

    /// <summary>The rows the host supplied as roots.</summary>
    internal Group Roots { get; }

    /// <summary>The open branch of the roots: what the table shows.</summary>
    internal Branch View { get; }

    internal Places Places { get; }

    /// <summary>The order groups take when they are shown, or null for the host's order.</summary>
    internal Sorting? Sort { get; }

    /// <summary>Changes with every new sort or full refresh of sort keys; a group sorted under
    /// another generation is sorted again before it is shown.</summary>
    internal int Generation { get; }

    public int Count => View.Count;

    public object this[int index] =>
        (uint)index < (uint)View.Count ? Row(index) : throw new ArgumentOutOfRangeException(nameof(index));

    /// <summary>A sort column's keys and direction.</summary>
    internal sealed record Sorting(Func<SortKeys> Keys, SortDirection Direction);

    /// <summary>
    /// A row's place, for the row's cell and automation: where the hierarchy captured it, its
    /// depth from 0, and its siblings.
    /// </summary>
    internal readonly record struct Node(Places.Place Place, int Depth, Group Siblings)
    {
        internal object Item => Place.Row;

        internal object? Parent => Place.Parent;

        /// <summary>The row's display position among its siblings, from 0.</summary>
        internal int Position => Siblings.PositionOf(Place.Natural);

        /// <summary>The row's own children, or null.</summary>
        internal Group? Children => Place.Children;
    }

    /// <summary>
    /// Rows <c>At</c> up to <c>At + Removed</c> of the visible rows before the change became
    /// <c>Inserted</c> rows, in the visible rows after the splices before it.
    /// </summary>
    internal readonly record struct Splice(int At, int Removed, int Inserted);

    /// <summary>The row at a visible index.</summary>
    internal object Row(int index) => Row(View, index);

    /// <summary>The row at an index of the rows <paramref name="branch"/> shows.</summary>
    private static object Row(Branch branch, int index)
    {
        while (true)
        {
            int j = branch.Containing(index);
            if (j < 0)
            {
                return branch.Group.At(index);
            }

            int start = branch.Start(j);
            Branch open = branch.Opened[j].Branch;
            if (index < start + open.Count)
            {
                index -= start;
                branch = open;
                continue;
            }

            return branch.Group.At(index - branch.Before(j + 1));
        }
    }

    /// <summary>The visible index of a row, found by identity, or -1 when it is not shown.</summary>
    internal int IndexOf(object row) => IndexOf(Places, Roots, View, row);

    /// <summary>Whether <paramref name="other"/> captured a row this state shows.</summary>
    internal bool SharesShownRow(Tree other)
    {
        foreach (object row in this)
        {
            if (other.Places.TryGet(row, out _))
                return true;
        }

        return false;
    }

    /// <summary>The visible index of a row in <paramref name="view"/>, or -1 when it is not shown.</summary>
    private static int IndexOf<TPlaces>(TPlaces places, Group roots, Branch view, object row)
        where TPlaces : IPlaces
    {
        Span<int> path = stackalloc int[64];
        int depth = Path(places, roots, row, path);
        if (depth == TooDeep)
        {
            path = new int[MaxDepth];
            depth = Path(places, roots, row, path);
        }

        return depth < 0 ? -1 : IndexOf(view, path[..depth]);
    }

    /// <summary>The row's place by identity, or null when the hierarchy has not captured it.</summary>
    internal Node? Find(object row)
    {
        if (!Places.TryGet(row, out Places.Place place))
        {
            return null;
        }

        Group siblings = Roots;
        if (place.Parent is { } parent)
        {
            if (!Places.TryGet(parent, out Places.Place above) || above.Children is not { } group)
            {
                return null;
            }

            siblings = group;
        }

        int depth = 0;
        for (object? ancestor = place.Parent; ancestor is not null; depth++)
        {
            ancestor = Places.TryGet(ancestor, out Places.Place up) ? up.Parent : null;
        }

        return new Node(place, depth, siblings);
    }

    public IEnumerator<object> GetEnumerator()
    {
        Stack<(Branch Branch, int Position, int Opened)> levels = new();
        levels.Push((View, 0, 0));
        while (levels.TryPop(out var level))
        {
            (Branch branch, int position, int opened) = level;
            if (position >= branch.Group.Count)
            {
                continue;
            }

            yield return branch.Group.At(position);
            bool open = opened < branch.Opened.Length && branch.Opened[opened].Position == position;
            levels.Push((branch, position + 1, open ? opened + 1 : opened));
            if (open)
            {
                levels.Push((branch.Opened[opened].Branch, 0, 0));
            }
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private const int TooDeep = -2;

    /// <summary>The deepest a row can be shown; a row below it is never found.</summary>
    private const int MaxDepth = 4096;

    /// <summary>
    /// Write the display position of the row and of each of its ancestors, root first, and return
    /// how many there are; -1 when a row on the way is not captured, and <see cref="TooDeep"/> when
    /// <paramref name="path"/> cannot hold them.
    /// </summary>
    private static int Path<TPlaces>(TPlaces places, Group roots, object row, Span<int> path)
        where TPlaces : IPlaces
    {
        if (!places.TryGet(row, out Places.Place place))
        {
            return -1;
        }

        // Each row's parent is looked up once: its place is the next row's.
        int depth = 0;
        while (true)
        {
            if (depth == path.Length)
            {
                return TooDeep;
            }

            if (place.Parent is not { } parent)
            {
                path[depth++] = roots.PositionOf(place.Natural);
                break;
            }

            if (!places.TryGet(parent, out Places.Place above) || above.Children is not { } siblings)
            {
                return -1;
            }

            path[depth++] = siblings.PositionOf(place.Natural);
            place = above;
        }

        path[..depth].Reverse();
        return depth;
    }

    /// <summary>The visible index of the row at <paramref name="path"/>, or -1 when an ancestor is closed.</summary>
    private static int IndexOf(Branch view, ReadOnlySpan<int> path)
    {
        Branch branch = view;
        int index = 0;
        for (int level = 0; level < path.Length; level++)
        {
            int position = path[level];
            int j = branch.Search(position);
            index += position + branch.Before(j);
            if (level == path.Length - 1)
            {
                return index;
            }

            if (j >= branch.Opened.Length || branch.Opened[j].Position != position)
            {
                return -1;
            }

            index++;
            branch = branch.Opened[j].Branch;
        }

        return -1;
    }
}

/// <summary>
/// The children of one row, or the roots, as the table captured them. Immutable: a new capture or a
/// new order is a new group.
/// </summary>
internal sealed class Group
{
    internal static readonly Group Empty = new(null, null, [], null, 0);

    internal Group(object? parent, IEnumerable? source, object[] rows, GroupOrder? order, int sorted)
    {
        Parent = parent;
        Source = source;
        Rows = rows;
        Order = order;
        Sorted = sorted;
    }

    internal object? Parent { get; }

    /// <summary>The host's collection the rows came from, so a new collection can be told apart.</summary>
    internal IEnumerable? Source { get; }

    /// <summary>The rows in the host's order.</summary>
    internal object[] Rows { get; }

    /// <summary>The rows in a sort's order, or null in the host's order.</summary>
    internal GroupOrder? Order { get; }

    /// <summary>
    /// The <see cref="Tree.Generation"/> whose order the rows are in, or <see cref="Unsorted"/> for
    /// a group captured under a sort and not yet shown.
    /// </summary>
    internal int Sorted { get; }

    /// <summary>No generation: generations count up from 0.</summary>
    internal const int Unsorted = -1;

    internal int Count => Rows.Length;

    internal object At(int position) => Rows[Order is { } order ? order.Natural[position] : position];

    internal int PositionOf(int natural) => Order is { } order ? order.Position[natural] : natural;
}

/// <summary>A group's rows in a sort's order, and the keys they were sorted by.</summary>
/// <param name="Natural">The host's index of the row at each display position.</param>
/// <param name="Position">The display position of the row at each of the host's indices.</param>
/// <param name="Keys">
/// Each row's sort key by the host's index. Only the preparation worker reads or writes it, one
/// preparation at a time.
/// </param>
/// <param name="KeysFrom">
/// The sort column's factory that made <paramref name="Keys"/>, so a later sort by the same column
/// reads its keys into the same store.
/// </param>
internal sealed record GroupOrder(int[] Natural, int[] Position, SortKeys Keys, Func<SortKeys> KeysFrom);

/// <summary>
/// An open group: the group, the children of it that are open, each with its own branch, and how
/// many rows all of it shows.
/// </summary>
internal sealed class Branch
{
    internal static readonly Branch Empty = new(Group.Empty, []);

    // _before[j] is the number of rows the open children before Opened[j] show.
    private readonly int[] _before;

    /// <param name="opened">The open children, by ascending display position.</param>
    internal Branch(Group group, Open[] opened)
    {
        Group = group;
        Opened = opened;
        _before = new int[opened.Length + 1];
        for (int j = 0; j < opened.Length; j++)
        {
            _before[j + 1] = _before[j] + opened[j].Branch.Count;
        }

        Count = group.Count + _before[opened.Length];
    }

    internal readonly record struct Open(int Position, Branch Branch);

    internal Group Group { get; }

    internal Open[] Opened { get; }

    /// <summary>The rows this branch shows: its group's rows and every open child's.</summary>
    internal int Count { get; }

    /// <summary>This branch with a child opened.</summary>
    internal Branch Inserted(Open open)
    {
        int j = Search(open.Position);
        Open[] opened = new Open[Opened.Length + 1];
        Array.Copy(Opened, opened, j);
        opened[j] = open;
        Array.Copy(Opened, j, opened, j + 1, Opened.Length - j);
        return new(Group, opened);
    }

    /// <summary>This branch with the child at <paramref name="position"/> closed.</summary>
    internal Branch Removed(int position)
    {
        int j = Search(position);
        Open[] opened = new Open[Opened.Length - 1];
        Array.Copy(Opened, opened, j);
        Array.Copy(Opened, j + 1, opened, j, Opened.Length - j - 1);
        return new(Group, opened);
    }

    /// <summary>This branch with <c>Opened[j]</c> showing <paramref name="child"/>.</summary>
    internal Branch Replaced(int j, Branch child)
    {
        Open[] opened = (Open[])Opened.Clone();
        opened[j] = opened[j] with { Branch = child };
        return new(Group, opened);
    }

    /// <summary>The rows the open children before <c>Opened[j]</c> show.</summary>
    internal int Before(int j) => _before[j];

    /// <summary>The index, within this branch, of the first row <c>Opened[j]</c> shows.</summary>
    internal int Start(int j) => Opened[j].Position + 1 + _before[j];

    /// <summary>The first open child at or after <paramref name="position"/>.</summary>
    internal int Search(int position)
    {
        int low = 0;
        int high = Opened.Length;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (Opened[middle].Position < position)
                low = middle + 1;
            else
                high = middle;
        }

        return low;
    }

    /// <summary>The last open child whose rows start at or before <paramref name="index"/>, or -1.</summary>
    internal int Containing(int index)
    {
        int low = 0;
        int high = Opened.Length;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (Start(middle) <= index)
                low = middle + 1;
            else
                high = middle;
        }

        return low - 1;
    }
}
