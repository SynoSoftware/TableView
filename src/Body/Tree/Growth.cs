using System.Buffers;
using System.Collections;
using System.Collections.Specialized;

namespace Syno.TableView.Body;

internal sealed partial class Tree
{
    /// <summary>
    /// What the UI thread asks the next preparation to change, gathered between preparations. It is
    /// handed to the worker whole and not touched again.
    /// </summary>
    internal sealed class Request(ItemIdentity identity)
    {
        /// <summary>
        /// A new root snapshot. Every captured group is read again with it, because a host that
        /// publishes new roots may have changed children without a notice (hierarchy.md).
        /// </summary>
        internal IReadOnlyList<object>? Roots { get; set; }

        /// <summary>Rows whose expansion and children are read again.</summary>
        internal HashSet<object> Named { get; } = new(identity);

        /// <summary>Every shown row's expansion is read again.</summary>
        internal bool All { get; set; }

        /// <summary>Rows whose sort keys are read again.</summary>
        internal HashSet<object> Keys { get; } = new(identity);

        /// <summary>Every row's sort key is read again, each group's when it is next shown.</summary>
        internal bool AllKeys { get; set; }

        /// <summary>Children the UI thread copied from notifying collections, by parent row.</summary>
        internal Dictionary<object, (IEnumerable Source, object[] Rows)> Copies { get; } = new(identity);

        /// <summary>The table follows a notifying collection, so rows that leave are reported (<see cref="Grown.Dropped"/>).</summary>
        internal bool Observes { get; set; }

        /// <summary>The sort changed to <see cref="Sort"/>.</summary>
        internal bool Sorts { get; set; }

        internal Sorting? Sort { get; set; }

        internal bool IsEmpty =>
            Roots is null && Named.Count == 0 && !All && Keys.Count == 0 && !AllKeys && Copies.Count == 0 && !Sorts;

        /// <summary>Add a later request's changes to this one, which comes first.</summary>
        internal void Merge(Request later)
        {
            Roots = later.Roots ?? Roots;
            Named.UnionWith(later.Named);
            All |= later.All;
            Keys.UnionWith(later.Keys);
            AllKeys |= later.AllKeys;
            foreach ((object parent, var copy) in later.Copies)
                Copies[parent] = copy;
            if (later.Sorts)
            {
                Sorts = true;
                Sort = later.Sort;
            }
        }
    }

    /// <summary>The next state, what changed in the visible rows, and what the UI thread does next.</summary>
    /// <param name="Uncopied">Rows whose children are a notifying collection the UI thread copies and observes.</param>
    /// <param name="Dropped">Rows that left the hierarchy, whose children the UI thread stops observing.</param>
    internal sealed record Grown(Tree Tree, Shown Shown, IReadOnlyList<object> Uncopied, IReadOnlyList<object> Dropped)
    {
        /// <summary>This growth followed by <paramref name="next"/>, which grew from this one's tree.</summary>
        internal Grown Then(Grown next) =>
            new(next.Tree, Shown.Then(next.Shown), next.Uncopied, [.. Dropped, .. next.Dropped]);
    }

    /// <summary>What a growth changed in the visible rows, which the view tells the list.</summary>
    /// <param name="Reordered">A sort moved shown rows.</param>
    /// <param name="Expandable">
    /// Some shown row is expandable. Every root is shown, and a shown child's root has children,
    /// so this holds exactly when some root is expandable.
    /// </param>
    /// <param name="IsDifferentList">New roots share no row with the rows shown before (contract section 5.3).</param>
    internal sealed record Shown(IReadOnlyList<Splice> Splices, bool Reordered, bool Expandable, bool IsDifferentList)
    {
        /// <summary>These changes followed by <paramref name="next"/>'s, made to the rows these left.</summary>
        internal Shown Then(Shown next) =>
            new([.. Splices, .. next.Splices], Reordered || next.Reordered, next.Expandable, IsDifferentList);
    }

    /// <summary>
    /// Build the next state from this one on the preparation worker. Work follows the change: a new
    /// group costs its rows, an opened or closed row costs the path to it, and a row on no changed
    /// path costs nothing. A hierarchy that breaks the rules of hierarchy.md throws, and this state
    /// stays as it is.
    /// </summary>
    /// <param name="expandable">Some root of this state is expandable (<see cref="Shown.Expandable"/>).</param>
    internal Grown Grow(Request request, Hierarchy hierarchy, Type? rowType, bool expandable)
    {
        Growth growth = new(this, hierarchy, rowType);
        growth.Run(request);
        // Only new roots, a root's new children or the host's flags read again can change it, so a
        // sort or a refresh of values does not ask every root again.
        bool reads = request.Roots is not null || request.All || request.Named.Count > 0 || request.Copies.Count > 0;
        return growth.Result(reads ? null : expandable);
    }

    private sealed class Growth(Tree before, Hierarchy hierarchy, Type? rowType)
    {
        private readonly Places.Builder _places = before.Places.Change();
        private readonly ItemIdentity _identity = before.Places.Identity;
        private Group _roots = before.Roots;
        private Branch _view = before.View;
        private Sorting? _sort = before.Sort;
        private int _generation = before.Generation;
        private readonly List<Splice> _splices = [];
        private readonly List<object> _uncopied = [];
        private readonly List<object> _dropped = [];
        private bool _observes;
        private bool _reordered;
        private bool _different;

        /// <summary>Rows found already captured while capturing a group, kept or moved.</summary>
        private int _found;

        /// <summary>Rows that moved to another parent, with the parent they left; see <see cref="CheckMoves"/>.</summary>
        private readonly List<(object Row, object? From)> _moved = [];

        /// <param name="known">Whether some root is expandable, when the request cannot have changed it.</param>
        internal Grown Result(bool? known)
        {
            bool expandable = known ?? false;
            for (int i = 0; known is null && !expandable && i < _roots.Rows.Length; i++)
            {
                object root = _roots.Rows[i];
                expandable = (_places.TryGet(root, out Places.Place place) && place.Children is not null)
                    || hierarchy.HasUnrealizedChildren(root);
            }

            Tree tree = new(_roots, _view, _places.Build(), _sort, _generation);
            return new(tree, new Shown(_splices, _reordered, expandable, _different), _uncopied, _dropped);
        }

        internal void Run(Request request)
        {
            _observes = request.Observes;
            // A new order or new keys apply to every group as it is shown, so they come first.
            if (request.Sorts)
            {
                _sort = request.Sort;
                _generation++;
            }
            else if (request.AllKeys && _sort is not null)
            {
                _generation++;
            }

            if (request.Roots is { } roots)
            {
                Group shown = _roots;
                int found = _found;
                Recapture(null, null, [.. roots]);
                _different = !ReferenceEquals(shown, _roots) && shown.Count > 0 && _roots.Count > 0 && _found == found;
                ReadAgain(_roots);
            }

            foreach ((object parent, (IEnumerable source, object[] rows)) in request.Copies)
            {
                if (_places.TryGet(parent, out _))
                    Recapture(parent, source, rows);
            }

            foreach (object row in request.Named)
            {
                ReadChildren(row);
                ReadExpansion(row);
            }

            if (request.All)
            {
                int index = 0;
                _view = ReadExpansion(_view, ref index, 0);
            }

            CheckMoves();
            if (_generation != before.Generation)
            {
                Resort();
            }
            else if (request.Keys.Count > 0 && _sort is not null)
            {
                ReadKeys(request.Keys);
            }
        }

        /// <summary>
        /// Make <paramref name="rows"/> the children of <paramref name="parent"/>, or the roots,
        /// and show what changed. Rows the group keeps keep their own children.
        /// </summary>
        private void Recapture(object? parent, IEnumerable? source, object[] rows)
        {
            Group? old = GroupOf(parent);
            if (old is null ? rows.Length == 0 : ReferenceEquals(old.Source, source) && SameRows(old.Rows, rows))
                return;
            Group? group = Register(parent, source, rows, old);
            ShowGroup(parent, group);
        }

        /// <summary>
        /// Record each row's place under <paramref name="parent"/>, capture the children of each
        /// row that is new, forget the rows <paramref name="old"/> had that are gone, and return the
        /// group, in the host's order until it is shown, or null when there are no rows.
        /// </summary>
        private Group? Register(object? parent, IEnumerable? source, object[] rows, Group? old)
        {
            // Every row is checked before its key is read, because the key selector casts the row.
            foreach (object? row in rows)
            {
                if (row is null)
                    throw new InvalidOperationException("The hierarchy contains a null row.");
                if (rowType is not null && !rowType.IsInstanceOfType(row))
                    throw new InvalidOperationException($"The source contains a row outside {rowType}.");
            }

            int[] hashes = ArrayPool<int>.Shared.Rent(rows.Length);
            try
            {
                for (int natural = 0; natural < rows.Length; natural++)
                    hashes[natural] = _places.HashOf(rows[natural]);
                _places.Expect(rows, hashes.AsSpan(0, rows.Length));
                for (int natural = 0; natural < rows.Length; natural++)
                {
                    object row = rows[natural];
                    if (_places.TryGet(row, hashes[natural], out Places.Place place))
                    {
                        Claim(place, parent, natural, rows);
                        continue;
                    }

                    if (_identity.KeyOf(row) is null)
                        throw new InvalidOperationException("The schema key selector returned null.");
                    _places.Put(new(row, parent, natural, null), hashes[natural]);
                    CaptureChildren(row, null);
                }
            }
            finally
            {
                ArrayPool<int>.Shared.Return(hashes);
            }

            if (old is not null)
            {
                foreach (object row in old.Rows)
                {
                    if (_places.TryGet(row, out Places.Place place)
                        && Same(place.Parent, parent)
                        && !(place.Natural < rows.Length && Same(rows[place.Natural], row)))
                        Forget(row, place);
                }
            }

            if (rows.Length == 0)
                return null;
            // A group is sorted when it is shown (OpenBranch), so a group below a closed row reads no keys.
            return new(parent, source, rows, null, _sort is null ? _generation : Group.Unsorted);
        }

        /// <summary>
        /// Take a row the hierarchy already has into this capture of <paramref name="parent"/>'s
        /// children. A row of the parent's last capture keeps its own children; a new instance of
        /// it has them read again. A row from another parent's last capture moves here, which
        /// <see cref="CheckMoves"/> confirms once the whole request is read. A row this capture
        /// already holds, or that another group took in this request, is repeated.
        /// </summary>
        /// <param name="place">The place the hierarchy has for the row at <paramref name="natural"/>.</param>
        private void Claim(Places.Place place, object? parent, int natural, object[] rows)
        {
            object row = rows[natural];
            if (Same(place.Parent, parent))
            {
                if (place.Natural < natural && Same(rows[place.Natural], row))
                    throw Repeated();
            }
            else if (before.Places.TryGet(row, out Places.Place was) && Same(was.Parent, place.Parent))
            {
                _moved.Add((row, place.Parent));
            }
            else
            {
                throw Repeated();
            }

            _found++;
            bool replaced = !ReferenceEquals(place.Row, row);
            if (replaced || place.Natural != natural || !Same(place.Parent, parent))
                _places.Put(place with { Row = row, Parent = parent, Natural = natural });
            if (replaced)
                CaptureChildren(row, place.Children);
        }

        /// <summary>
        /// Confirm each row that moved to another parent: the parent it left no longer holds it,
        /// and it is not below itself. Otherwise the hierarchy repeats the row or has a cycle.
        /// </summary>
        private void CheckMoves()
        {
            Dictionary<Group, HashSet<object>>? left = null;
            foreach ((object row, object? from) in _moved)
            {
                if (!_places.TryGet(row, out Places.Place place))
                    continue;
                if (GroupOf(from) is { } group)
                {
                    left ??= new(ReferenceEqualityComparer.Instance);
                    if (!left.TryGetValue(group, out HashSet<object>? held))
                        left.Add(group, held = new(group.Rows, _identity));
                    if (held.Contains(row))
                        throw Repeated();
                }

                int depth = 0;
                for (object? up = place.Parent; up is not null; up = _places.TryGet(up, out Places.Place above) ? above.Parent : null)
                {
                    if (Same(up, row) || ++depth > MaxDepth)
                        throw Repeated();
                }
            }
        }

        private static InvalidOperationException Repeated() =>
            new("The hierarchy contains duplicate row identities or a cycle.");

        /// <summary>
        /// Capture the children of a row that is new, or a new instance of a row whose captured
        /// children were <paramref name="old"/>, so whether it has any is known without asking the
        /// host again. A notifying collection is the host's to change on the UI thread, so the UI
        /// thread copies it (<see cref="Grown.Uncopied"/>).
        /// </summary>
        private void CaptureChildren(object row, Group? old)
        {
            IEnumerable source = hierarchy.ChildrenOf(row);
            if (ReferenceEquals(old?.Source, source))
                return;
            if (source is INotifyCollectionChanged)
            {
                _uncopied.Add(row);
                return;
            }

            object[] rows = Read(source);
            if (old is null && rows.Length == 0)
                return;
            Group? group = Register(row, source, rows, old);
            _places.TryGet(row, out Places.Place place);
            _places.Put(place with { Children = group });
        }

        /// <summary>
        /// Read a captured row's children again when the host gives a new collection. The
        /// collection captured before is unchanged: a plain one must not change once supplied, and
        /// a notifying one is followed.
        /// </summary>
        private void ReadChildren(object row)
        {
            if (!_places.TryGet(row, out Places.Place place))
                return;
            // The host is asked about the instance the hierarchy holds now, which a request that
            // named an earlier instance of the row may not be.
            row = place.Row;
            IEnumerable source = hierarchy.ChildrenOf(row);
            if (ReferenceEquals(place.Children?.Source, source))
                return;
            if (source is INotifyCollectionChanged)
            {
                _uncopied.Add(row);
                return;
            }

            Recapture(row, source, Read(source));
        }

        /// <summary>
        /// After new roots, ask every captured row for its children again, since a host that
        /// publishes roots may have given a row a new collection without naming the row.
        /// </summary>
        /// <remarks>
        /// A row that moved to another parent is read under that parent. Following only the rows
        /// a group still holds walks down from the roots, so rows the host put in a cycle, which
        /// <see cref="CheckMoves"/> refuses afterwards, are never reached and cannot recurse forever.
        /// </remarks>
        private void ReadAgain(Group group)
        {
            foreach (object row in group.Rows)
            {
                if (!_places.TryGet(row, out Places.Place place) || !Same(place.Parent, group.Parent))
                    continue;
                ReadChildren(row);
                if (GroupOf(row) is { } children)
                    ReadAgain(children);
            }
        }

        /// <summary>Forget a row and everything captured below it.</summary>
        private void Forget(object row, Places.Place place)
        {
            // Removed first, so rows the host put in a cycle end the walk when it comes back here.
            _places.Remove(row);
            if (_observes)
                _dropped.Add(row);
            if (place.Children is { } children)
            {
                foreach (object child in children.Rows)
                {
                    // A child that moved to another parent in this request stays.
                    if (_places.TryGet(child, out Places.Place below) && Same(below.Parent, row))
                        Forget(child, below);
                }
            }
        }

        /// <summary>
        /// Make <paramref name="group"/> the children of <paramref name="parent"/> and change the
        /// shown rows to match: a shown open row shows the new group, a shown row the host has
        /// expanded opens, and a row with no children left closes.
        /// </summary>
        private void ShowGroup(object? parent, Group? group)
        {
            if (parent is null)
            {
                _roots = group ?? Group.Empty;
                Branch view = OpenBranch(_roots);
                AddSplice(0, _view, view);
                _view = view;
                return;
            }

            _places.TryGet(parent, out Places.Place place);
            int[]? path = PathOf(parent);
            int index = path is null ? -1 : IndexOf(_view, path);
            Branch? open = index < 0 ? null : BranchAt(_view, path!);
            _places.Put(place with { Children = group });
            if (index < 0)
                return;
            if (open is not null)
            {
                if (group is null)
                {
                    Close(path!, index, open);
                    return;
                }

                Branch branch = OpenBranch(group);
                _view = Edit(_view, path!, _ => branch);
                AddSplice(index + 1, open, branch);
            }
            else if (group is not null && hierarchy.IsExpanded(parent))
            {
                Open(path!, index, group);
            }
        }

        /// <summary>Open or close a shown row with children as the host now says it is.</summary>
        private void ReadExpansion(object row)
        {
            if (!_places.TryGet(row, out Places.Place place) || place.Children is not { } group)
                return;
            int[]? path = PathOf(row);
            int index = path is null ? -1 : IndexOf(_view, path);
            if (index < 0)
                return;
            Branch? open = BranchAt(_view, path!);
            bool expanded = hierarchy.IsExpanded(place.Row);
            if (expanded && open is null)
                Open(path!, index, group);
            else if (!expanded && open is not null)
                Close(path!, index, open);
        }

        /// <summary>
        /// Record that the rows <paramref name="old"/> showed at <paramref name="at"/> became the
        /// rows <paramref name="next"/> shows, as one splice of the rows between the rows both
        /// start and end with. A row that joins or leaves near the start of a long branch is then
        /// placed where it is, so the view tells the list a change in count above the screen there.
        /// Rows that stay as new instances get a splice of their own that keeps the count, so the
        /// view gives their containers the new instances.
        /// </summary>
        /// <remarks>
        /// Rows that join or leave at both ends of the screen in one update still make one splice
        /// across it; the view then reconciles the screen's rows by identity, with notices.
        /// </remarks>
        private void AddSplice(int at, Branch old, Branch next)
        {
            int same = Math.Min(old.Count, next.Count);
            bool renewed = false;
            int start = 0;
            for (; start < same; start++)
            {
                object was = Row(old, start), now = Row(next, start);
                if (!Same(was, now))
                    break;
                renewed |= !ReferenceEquals(was, now);
            }

            int end = 0;
            for (; end < same - start; end++)
            {
                object was = Row(old, old.Count - 1 - end), now = Row(next, next.Count - 1 - end);
                if (!Same(was, now))
                    break;
                renewed |= !ReferenceEquals(was, now);
            }

            if (start + end < old.Count || start + end < next.Count)
                _splices.Add(new(at + start, old.Count - start - end, next.Count - start - end));
            if (renewed)
                _splices.Add(new(at, next.Count, next.Count));
        }

        private void Open(int[] path, int index, Group group)
        {
            Branch branch = OpenBranch(group);
            int position = path[^1];
            _view = Edit(_view, path.AsSpan(0, path.Length - 1), parent => parent.Inserted(new(position, branch)));
            _splices.Add(new(index + 1, 0, branch.Count));
        }

        private void Close(int[] path, int index, Branch open)
        {
            int position = path[^1];
            _view = Edit(_view, path.AsSpan(0, path.Length - 1), parent => parent.Removed(position));
            _splices.Add(new(index + 1, open.Count, 0));
        }

        /// <summary>
        /// The branch a group shows once open: the group in the current order, with each child the
        /// host has expanded open too. Reads expansion only for rows that have children.
        /// </summary>
        /// <remarks>
        /// Rows the host moved in this request can stand in a cycle until <see cref="CheckMoves"/>
        /// refuses them, so a branch deeper than any row can be shown is refused here, before the
        /// worker's stack runs out.
        /// </remarks>
        private Branch OpenBranch(Group group, int depth = 0)
        {
            if (depth > MaxDepth)
                throw Repeated();
            if (group.Sorted != _generation)
            {
                group = Ordered(group, read: true);
                SetGroup(group.Parent, group);
            }

            List<Branch.Open>? opened = null;
            for (int position = 0; position < group.Count; position++)
            {
                object row = group.At(position);
                if (_places.TryGet(row, out Places.Place place)
                    && place.Children is { } children
                    && hierarchy.IsExpanded(row))
                    (opened ??= []).Add(new(position, OpenBranch(children, depth + 1)));
            }

            return new Branch(group, opened?.ToArray() ?? []);
        }

        /// <summary>
        /// Open and close every shown row with children as the host now says, in one walk of the
        /// shown rows, so that Expand all over many siblings builds each branch once rather than
        /// once per sibling.
        /// </summary>
        /// <param name="index">
        /// The visible index of the branch's first row, after the splices before it; on return,
        /// the index after the branch's last row.
        /// </param>
        private Branch ReadExpansion(Branch branch, ref int index, int depth)
        {
            Group group = branch.Group;
            List<Branch.Open>? opened = null;
            int j = 0;
            for (int position = 0; position < group.Count; position++)
            {
                object row = group.At(position);
                index++;
                Branch? shown = j < branch.Opened.Length && branch.Opened[j].Position == position
                    ? branch.Opened[j++].Branch
                    : null;
                Branch? next = shown;
                if (_places.TryGet(row, out Places.Place place) && place.Children is { } children)
                {
                    bool expanded = hierarchy.IsExpanded(row);
                    if (expanded && shown is null)
                    {
                        next = OpenBranch(children, depth + 1);
                        _splices.Add(new(index, 0, next.Count));
                        index += next.Count;
                    }
                    else if (!expanded && shown is not null)
                    {
                        next = null;
                        _splices.Add(new(index, shown.Count, 0));
                    }
                    else if (shown is not null)
                    {
                        next = ReadExpansion(shown, ref index, depth + 1);
                    }
                }
                else if (shown is not null)
                {
                    index += shown.Count;
                }

                if (opened is null && !ReferenceEquals(next, shown))
                {
                    // The first change: the open rows before it stand as they were.
                    opened = new(branch.Opened.Length + 1);
                    opened.AddRange(branch.Opened.AsSpan(0, shown is null ? j : j - 1));
                }

                if (next is not null)
                    opened?.Add(new(position, next));
            }

            return opened is null ? branch : new Branch(group, [.. opened]);
        }

        /// <summary>
        /// Order every open group by the current sort, reading their keys again; closed groups
        /// keep their old order until they are shown (<see cref="OpenBranch"/>).
        /// </summary>
        private void Resort()
        {
            bool moved = false;
            Branch view = Reorder(_view, ref moved);
            if (moved)
            {
                _splices.Add(new(0, _view.Count, view.Count));
                _reordered = true;
            }

            _view = view;
        }

        /// <summary>
        /// The branch with every open group in the current order. <paramref name="moved"/> is set
        /// when a shown row changed position; groups re-sorted into the same order only take the
        /// new generation.
        /// </summary>
        private Branch Reorder(Branch branch, ref bool moved)
        {
            Group group = branch.Group;
            if (group.Sorted != _generation)
            {
                group = Ordered(group, read: true);
                SetGroup(group.Parent, group);
            }

            bool reordered = !ReferenceEquals(group.Order?.Natural, branch.Group.Order?.Natural);
            moved |= reordered;
            Branch.Open[] opened = new Branch.Open[branch.Opened.Length];
            bool changed = !ReferenceEquals(group, branch.Group);
            for (int j = 0; j < opened.Length; j++)
            {
                Branch child = Reorder(branch.Opened[j].Branch, ref moved);
                changed |= !ReferenceEquals(child, branch.Opened[j].Branch);
                opened[j] = new(Moved(branch.Group, group, branch.Opened[j].Position), child);
            }

            if (!changed)
                return branch;
            if (reordered)
                Array.Sort(opened, (left, right) => left.Position.CompareTo(right.Position));
            return new Branch(group, opened);
        }

        /// <summary>
        /// Read the named rows' keys again and order the groups they are in. A group not shown
        /// since the sort changed holds another sort's keys; it is sorted when it is shown.
        /// </summary>
        private void ReadKeys(HashSet<object> rows)
        {
            Dictionary<Group, object?> changed = new(ReferenceEqualityComparer.Instance);
            foreach (object row in rows)
            {
                if (!_places.TryGet(row, out Places.Place place)
                    || GroupOf(place.Parent) is not { Order.Keys: { } keys } group
                    || group.Sorted != _generation)
                    continue;
                keys.Read(place.Natural, place.Row);
                changed[group] = place.Parent;
            }

            foreach ((Group group, object? parent) in changed)
            {
                Group ordered = Ordered(group, read: false);
                // The keys changed in the group's own store; when the order stands, nothing shown moves.
                if (ReferenceEquals(ordered, group))
                    continue;
                SetGroup(parent, ordered);
                int[]? path = parent is null ? [] : PathOf(parent);
                if (path is null)
                    continue;
                // The roots' rows start the view; a row's children start after it, if it is shown.
                int start = parent is null ? 0 : IndexOf(_view, path) + 1;
                if ((parent is not null && start == 0) || BranchAt(_view, path) is not { } open)
                    continue;
                Branch.Open[] opened = new Branch.Open[open.Opened.Length];
                for (int j = 0; j < opened.Length; j++)
                    opened[j] = open.Opened[j] with { Position = Moved(group, ordered, open.Opened[j].Position) };
                Array.Sort(opened, (left, right) => left.Position.CompareTo(right.Position));
                Branch branch = new(ordered, opened);
                _view = Edit(_view, path, _ => branch);
                _splices.Add(new(start, open.Count, branch.Count));
                _reordered = true;
            }
        }

        /// <summary>
        /// The group in the current sort's order, with each row's key read when
        /// <paramref name="read"/> is set or the group has none, or in the host's order. A group
        /// whose order did not change keeps its <see cref="GroupOrder.Natural"/> array, so a caller
        /// tells a move by that array's reference, and a group that changed in nothing is returned
        /// itself.
        /// </summary>
        private Group Ordered(Group group, bool read)
        {
            if (_sort is null)
                return group.Order is null && group.Sorted == _generation
                    ? group
                    : new Group(group.Parent, group.Source, group.Rows, null, _generation);

            object[] rows = group.Rows;
            // A store holds its group's keys by the host's index, so the same column's keys of the
            // same rows are read again into it rather than into a new store.
            SortKeys keys = group.Order is { } kept && kept.KeysFrom == _sort.Keys ? kept.Keys : _sort.Keys();
            if ((read || !ReferenceEquals(keys, group.Order?.Keys)) && rows.Length > 0)
            {
                // The last row first, so the key store grows once to the group's size.
                keys.Read(rows.Length - 1, rows[^1]);
                for (int natural = 0; natural < rows.Length - 1; natural++)
                    keys.Read(natural, rows[natural]);
            }

            int[] scratch = ArrayPool<int>.Shared.Rent(rows.Length);
            try
            {
                Span<int> order = scratch.AsSpan(0, rows.Length);
                for (int natural = 0; natural < order.Length; natural++)
                    order[natural] = natural;
                bool descending = _sort.Direction == SortDirection.Descending;
                // Equal keys keep the host's order, so the result is a stable sort's.
                order.Sort((left, right) =>
                {
                    int compared = descending ? keys.Compare(right, left) : keys.Compare(left, right);
                    return compared != 0 ? compared : left.CompareTo(right);
                });
                if (group.Order is { } shown && order.SequenceEqual(shown.Natural))
                {
                    if (!ReferenceEquals(keys, shown.Keys))
                        shown = shown with { Keys = keys, KeysFrom = _sort.Keys };
                    else if (group.Sorted == _generation)
                        return group;
                    return new Group(group.Parent, group.Source, rows, shown, _generation);
                }

                int[] position = new int[order.Length];
                for (int at = 0; at < order.Length; at++)
                    position[order[at]] = at;
                return new Group(group.Parent, group.Source, rows, new(order.ToArray(), position, keys, _sort.Keys), _generation);
            }
            finally
            {
                ArrayPool<int>.Shared.Return(scratch);
            }
        }

        private Group? GroupOf(object? parent) =>
            parent is null ? _roots
            : _places.TryGet(parent, out Places.Place place) ? place.Children
            : null;

        private void SetGroup(object? parent, Group group)
        {
            if (parent is null)
                _roots = group;
            else if (_places.TryGet(parent, out Places.Place place))
                _places.Put(place with { Children = group });
        }

        /// <summary>The display positions from a root down to <paramref name="row"/>, or null.</summary>
        private int[]? PathOf(object row)
        {
            Span<int> path = stackalloc int[64];
            int depth = Path(_places, _roots, row, path);
            if (depth == TooDeep)
            {
                path = new int[MaxDepth];
                depth = Path(_places, _roots, row, path);
            }

            return depth < 0 ? null : path[..depth].ToArray();
        }

        private bool Same(object? left, object? right) =>
            left is null ? right is null : right is not null && _identity.Equals(left, right);

        private bool SameRows(object[] left, object[] right)
        {
            if (left.Length != right.Length)
                return false;
            for (int i = 0; i < left.Length; i++)
            {
                if (!ReferenceEquals(left[i], right[i]))
                    return false;
            }

            return true;
        }

        /// <summary>Where the row at a position of <paramref name="before"/> stands in <paramref name="after"/>.</summary>
        private static int Moved(Group before, Group after, int position)
        {
            int natural = before.Order is { } order ? order.Natural[position] : position;
            return after.PositionOf(natural);
        }
    }

    /// <summary>The branch of the row at <paramref name="path"/>, or null when a row on the way is closed.</summary>
    private static Branch? BranchAt(Branch view, ReadOnlySpan<int> path)
    {
        Branch branch = view;
        foreach (int position in path)
        {
            int j = branch.Search(position);
            if (j >= branch.Opened.Length || branch.Opened[j].Position != position)
                return null;
            branch = branch.Opened[j].Branch;
        }

        return branch;
    }

    /// <summary>
    /// Replace the branch at <paramref name="path"/> with what <paramref name="edit"/> makes of it,
    /// copying only the branches on the way, whose counts change with it.
    /// </summary>
    private static Branch Edit(Branch branch, ReadOnlySpan<int> path, Func<Branch, Branch> edit)
    {
        if (path.IsEmpty)
            return edit(branch);
        int j = branch.Search(path[0]);
        Branch child = Edit(branch.Opened[j].Branch, path[1..], edit);
        return branch.Replaced(j, child);
    }

    /// <summary>A collection's rows, copied once, without an enumerator for a collection that can copy itself.</summary>
    internal static object[] Read(IEnumerable source)
    {
        if (source is ICollection collection)
        {
            // Most rows have no children, and an empty array costs nothing.
            if (collection.Count == 0)
                return [];
            object[] rows = new object[collection.Count];
            collection.CopyTo(rows, 0);
            return rows;
        }

        List<object> read = [];
        foreach (object? row in source)
            read.Add(row!);
        return [.. read];
    }
}
