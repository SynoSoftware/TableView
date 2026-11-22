using System.Collections;
using System.Collections.Specialized;

namespace Syno.TableView;

/// <summary>
/// A hierarchy table's host callbacks, the rows it shows (<see cref="Tree"/>), and the notifying
/// child collections it observes. The UI thread owns it; the preparation worker reads only the
/// callbacks, which hierarchy.md requires to be pure reads.
/// </summary>
internal sealed class Hierarchy(
    Column column,
    Func<object, IEnumerable> children,
    Func<object, bool> isExpanded,
    Action<object, bool> setExpanded,
    Func<object, bool>? hasUnrealizedChildren
)
{
    /// <summary>Each observed collection's row, so a notice names the row.</summary>
    private readonly Dictionary<INotifyCollectionChanged, object> _observed = new(ReferenceEqualityComparer.Instance);

    /// <summary>Each row's observed collection, so a row that leaves or gets a new collection releases it.</summary>
    private Dictionary<object, INotifyCollectionChanged> _sources = null!;

    private bool _suspended;

    internal Column Column => column;

    /// <summary>The rows the table shows now, which the view reads.</summary>
    internal Body.Tree Tree { get; set; } = null!;

    /// <summary>Start with no rows, under the table's row identity.</summary>
    internal void Start(ItemIdentity identity)
    {
        Tree = new Body.Tree(identity);
        _sources = new(identity);
    }

    /// <summary>Some row's notifying children are observed.</summary>
    internal bool Observes => _sources.Count > 0;

    /// <summary>Raised on the UI thread with the row whose observed children changed.</summary>
    internal event EventHandler<object>? ChildrenChanged;

    internal IEnumerable ChildrenOf(object item) =>
        children(item) ?? throw new InvalidOperationException("The children selector returned null.");

    internal bool IsExpanded(object item) => isExpanded(item);

    internal void SetExpanded(object item, bool value) => setExpanded(item, value);

    internal Body.Tree.Node? Find(object item) => Tree.Find(item);

    /// <summary>Whether any shown row is expandable, so the expander slot is reserved.</summary>
    internal bool HasChildren { get; set; }

    /// <summary>
    /// Whether the person can expand the row: it has children, or the host has some it has
    /// not supplied yet. Supplied children take precedence over the host's flag.
    /// </summary>
    internal bool IsExpandable(Body.Tree.Node node) =>
        node.Children is not null || HasUnrealizedChildren(node.Item);

    internal bool HasUnrealizedChildren(object item) => hasUnrealizedChildren?.Invoke(item) == true;

    /// <summary>
    /// Follow a row's notifying children until <see cref="Release"/>. A row given a new
    /// collection stops following the one before.
    /// </summary>
    internal void Observe(INotifyCollectionChanged source, object parent)
    {
        if (_sources.TryGetValue(parent, out INotifyCollectionChanged? followed))
        {
            if (ReferenceEquals(followed, source))
                return;
            Release(parent);
        }

        _sources.Add(parent, source);
        // One empty collection that a host gives many rows is followed once.
        if (_observed.TryAdd(source, parent) && !_suspended)
            source.CollectionChanged += OnChanged;
    }

    /// <summary>Stop following the children of a row that left the hierarchy.</summary>
    internal void Release(object row)
    {
        if (!_sources.Remove(row, out INotifyCollectionChanged? source)
            || !_observed.TryGetValue(source, out object? parent)
            || !_sources.Comparer.Equals(parent, row))
            return;
        _observed.Remove(source);
        if (!_suspended)
            source.CollectionChanged -= OnChanged;
    }

    internal void Suspend()
    {
        if (_suspended)
            return;
        _suspended = true;
        foreach (INotifyCollectionChanged source in _observed.Keys)
            source.CollectionChanged -= OnChanged;
    }

    /// <summary>Follow the observed collections again and report each, since any may have changed meanwhile.</summary>
    internal void Resume()
    {
        if (!_suspended)
            return;
        _suspended = false;
        foreach ((INotifyCollectionChanged source, object parent) in _observed.ToArray())
        {
            source.CollectionChanged += OnChanged;
            ChildrenChanged?.Invoke(this, parent);
        }
    }

    private void OnChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (sender is INotifyCollectionChanged source && _observed.TryGetValue(source, out object? parent))
            ChildrenChanged?.Invoke(this, parent);
    }
}
