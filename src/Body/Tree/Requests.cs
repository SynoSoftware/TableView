using System.Collections;

namespace Syno.TableView.Body;

internal sealed partial class Tree
{
    /// <summary>
    /// What one preparation changes in the tree. It is handed to the worker whole and not touched
    /// again until the worker is done.
    /// </summary>
    internal sealed class Request(ItemIdentity identity)
    {
        /// <summary>
        /// A new root snapshot. Every captured group is read again with it, because a host that
        /// publishes new roots may have changed children without a notice (hierarchy.md).
        /// </summary>
        internal object[]? Roots { get; set; }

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

    /// <summary>
    /// What the host and the person asked of a hierarchy's tree and no preparation has shown yet.
    /// The UI thread owns it: it gathers one request until a preparation takes it, keeps sort keys
    /// back for the settle, and keeps what a refused request asked for.
    /// </summary>
    internal sealed class Requests(Hierarchy hierarchy, ItemIdentity identity)
    {
        private Request _next = new(identity);

        /// <summary>
        /// What refused requests asked for, without their sort. It is tried again on its own
        /// (<see cref="Retry"/>), so a person's expansion or a collection that does not notify
        /// again is not lost, and it never holds back a later request.
        /// </summary>
        private Request? _refused;

        /// <summary>Rows whose sort keys wait for the next settle.</summary>
        private readonly HashSet<object> _keys = new(identity);

        /// <summary>Every row's sort key waits for the next settle.</summary>
        private bool _allKeys;

        /// <summary>
        /// Rows whose notifying children are copied when the next preparation starts, so a
        /// collection that raises many notices in one turn is copied once.
        /// </summary>
        private readonly HashSet<object> _uncopied = new(identity);

        /// <summary>Counts the changes asked of the tree, so a refused request is tried again only after a later one.</summary>
        private long _asked;

        /// <summary>The <see cref="_asked"/> when a preparation last took a request.</summary>
        private long _taken;

        /// <summary>The <see cref="_asked"/> that <see cref="_refused"/> last took in.</summary>
        private long _refusedAt;

        /// <summary>The person withdrew the roots since a preparation last took a request.</summary>
        private bool _withdrawn;

        /// <summary>Some row's sort key waits for the settle.</summary>
        internal bool KeysWait => _allKeys || _keys.Count > 0;

        /// <summary>A sort waits for the next preparation.</summary>
        internal bool Sorts => _next.Sorts;

        // ------------------------------------------------------------------ what is asked

        /// <summary>Note that a preparation is asked for, after which a refused request is worth trying again.</summary>
        internal void Ask() => _asked++;

        internal void SetRoots(object[] roots) => _next.Roots = roots;

        /// <summary>Order the tree by <paramref name="sort"/>, or by the host's order for null.</summary>
        internal void SortBy(Sorting? sort)
        {
            _next.Sorts = true;
            _next.Sort = sort;
        }

        /// <summary>Read the children and expansion of <paramref name="rows"/> again.</summary>
        /// <param name="keys">Read their sort keys again too, at the settle.</param>
        internal void Name(IEnumerable<object> rows, bool keys)
        {
            foreach (object row in rows)
            {
                _next.Named.Add(row);
                if (keys)
                    _keys.Add(row);
            }
        }

        /// <summary>Read every shown row's expansion again. Rows already named keep their names, because this reads no children.</summary>
        /// <param name="keys">Read every row's sort key again too, at the settle.</param>
        internal void NameEvery(bool keys)
        {
            _next.All = true;
            _allKeys |= keys;
        }

        /// <summary>The notifying children of <paramref name="parent"/> changed.</summary>
        internal void ChildrenChanged(object parent) => _uncopied.Add(parent);

        /// <summary>
        /// Drop roots that wait for a preparation, and the roots of the one in flight
        /// (<see cref="Withdrew"/>), because the person withdrew the source they came from.
        /// </summary>
        internal void WithdrawRoots()
        {
            _withdrawn = true;
            _next.Roots = null;
            if (_refused is { } refused)
                refused.Roots = null;
        }

        // ------------------------------------------------------------------ what a preparation takes

        /// <summary>
        /// Copy the notifying children that changed into the next request. Returns the first error
        /// of a collection that cannot be read, or null.
        /// </summary>
        internal Exception? Copy()
        {
            Exception? failed = CopyEach(_uncopied, _next);
            _uncopied.Clear();
            return failed;
        }

        /// <summary>The request gathered so far, or null when nothing was asked.</summary>
        /// <param name="settles">The rows take their sorted places now, so the sort keys that waited go with it.</param>
        internal Request? Take(bool settles)
        {
            _taken = _asked;
            _withdrawn = false;
            if (settles)
            {
                _next.Keys.UnionWith(_keys);
                _next.AllKeys |= _allKeys;
                _keys.Clear();
                _allKeys = false;
            }

            if (_next.IsEmpty)
                return null;
            Request request = _next;
            _next = new(identity);
            return request;
        }

        /// <summary>
        /// What refused requests asked for, as a request of its own, once a change has been asked
        /// of the tree since; otherwise null. Its notifying collections are copied again, because a
        /// copy kept from the refusal may be older than what a later request showed.
        /// </summary>
        internal Request? Retry()
        {
            if (_refused is not { } refused || _refusedAt == _asked)
                return null;
            _refused = null;
            Request retry = new(identity)
            {
                Roots = refused.Roots,
                All = refused.All,
                AllKeys = refused.AllKeys,
            };
            retry.Named.UnionWith(refused.Named);
            retry.Keys.UnionWith(refused.Keys);
            CopyEach(refused.Copies.Keys, retry);
            return retry.IsEmpty ? null : retry;
        }

        // ------------------------------------------------------------------ how a preparation ended

        /// <summary>The person withdrew the roots <paramref name="request"/> carries while a preparation grew them.</summary>
        internal bool Withdrew(Request request) => _withdrawn && request.Roots is not null;

        /// <summary>Take back a request whose tree is not shown, without withdrawn roots, to grow it again with what arrived meanwhile.</summary>
        internal void Return(Request request)
        {
            if (_withdrawn)
                request.Roots = null;
            request.Merge(_next);
            _next = request;
        }

        /// <summary>
        /// Keep what a refused request asked for, to try again after the next change: it would fail
        /// at once until the host corrects the rows. Its sort is the table's to restore.
        /// </summary>
        internal void Refuse(Request request)
        {
            request.Sorts = false;
            request.Sort = null;
            Keep(request, _taken);
        }

        /// <summary>The table shows <paramref name="request"/>: its roots replace the ones a refused request still holds.</summary>
        internal void Shown(Request request)
        {
            if (request.Roots is not null && _refused is { } refused)
                refused.Roots = null;
        }

        private void Keep(Request refused, long asked)
        {
            if (_refused is { } earlier)
                earlier.Merge(refused);
            else
                _refused = refused;
            _refusedAt = asked;
        }

        /// <summary>
        /// Copy the notifying children of <paramref name="rows"/> into a request. A collection that
        /// cannot be read is refused, as the worker refuses a hierarchy that breaks the rules of
        /// hierarchy.md, and the other rows' copies go ahead. Returns the first error, or null.
        /// </summary>
        private Exception? CopyEach(IEnumerable<object> rows, Request into)
        {
            Exception? failed = null;
            foreach (object row in rows)
            {
                try
                {
                    hierarchy.CopyChildren(row, hierarchy.Tree, into);
                }
                catch (Exception error)
                {
                    failed ??= error;
                    Request refused = new(identity);
                    // Only the row counts: its collection is read again when the request is tried again.
                    refused.Copies[row] = (Array.Empty<object>(), Array.Empty<object>());
                    Keep(refused, _asked);
                }
            }

            return failed;
        }
    }
}
