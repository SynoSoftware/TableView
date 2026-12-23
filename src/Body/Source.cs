using System.Collections;
using System.Collections.Specialized;
using Microsoft.UI.Dispatching;

namespace Syno.TableView.Body;

/// <summary>
/// The source pipeline of specification section 5.3. It subscribes to
/// <see cref="INotifyCollectionChanged"/>, captures one ordered snapshot per notification, and
/// enforces UI-thread affinity. It never filters, dispatches, or reorders.
/// </summary>
internal sealed class Source
{
    private readonly DispatcherQueue _dispatcher;
    private IEnumerable? _source;
    private INotifyCollectionChanged? _notifier;
    private bool _suspended = true;

    internal Source(DispatcherQueue dispatcher) => _dispatcher = dispatcher;

    /// <summary>Raised once <see cref="Snapshot"/> is the new one.</summary>
    internal event EventHandler? SnapshotChanged;

    /// <summary>The source's rows as last captured. The array never changes; a later capture is another one.</summary>
    internal object[] Snapshot { get; private set; } = [];

    internal void Set(IEnumerable? source)
    {
        RequireUiThread();

        // A source that cannot be captured leaves the table on the one it follows.
        object[] next = Capture(source);
        Detach();
        _source = source;
        if (!_suspended)
            Attach();
        Accept(next);
    }

    private void Accept(object[] snapshot)
    {
        Snapshot = snapshot;
        SnapshotChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Stop following the host's source and take <paramref name="shown"/>, the snapshot the view
    /// shows, as the latest one, without raising <see cref="SnapshotChanged"/>.
    /// </summary>
    internal void Withdraw(object[] shown)
    {
        RequireUiThread();
        Detach();
        _source = null;
        Snapshot = shown;
    }

    internal void Suspend()
    {
        _suspended = true;
        Detach();
    }

    internal void Resume()
    {
        if (!_suspended)
            return;
        _suspended = false;
        Attach();
        if (_source is INotifyCollectionChanged)
            Accept(Capture(_source));
    }

    private void Attach()
    {
        _notifier = _source as INotifyCollectionChanged;
        if (_notifier is not null)
            _notifier.CollectionChanged += OnSourceCollectionChanged;
    }

    private void Detach()
    {
        if (_notifier is not null)
            _notifier.CollectionChanged -= OnSourceCollectionChanged;
        _notifier = null;
    }

    private void OnSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RequireUiThread();
        if (!_suspended)
            Accept(Capture(_source));
    }

    /// <summary>
    /// One ordered enumeration. A one-shot iterator is consumed here and is therefore treated as a
    /// snapshot; the host supplies a new iterator for a later source update.
    /// </summary>
    private static object[] Capture(IEnumerable? source)
    {
        object[] rows = source is null ? [] : Read(source);
        if (Array.IndexOf(rows, null) >= 0)
            throw new InvalidOperationException("ItemsSource contains a null row.");
        // Updates tell two snapshots apart by reference, and every other empty array is one object.
        return rows.Length == 0 ? new object[0] : rows;
    }

    /// <summary>
    /// A host collection's rows, copied once, without an enumerator for a collection that can copy
    /// itself. A null row is the caller's to refuse.
    /// </summary>
    internal static object[] Read(IEnumerable source)
    {
        if (source is ICollection collection)
        {
            // Most rows of a hierarchy have no children, and an empty array costs nothing.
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

    private void RequireUiThread()
    {
        if (!_dispatcher.HasThreadAccess)
        {
            throw new InvalidOperationException(
                "Table is UI-thread-affine. ItemsSource assignment and collection notifications "
                    + "must occur on the control's DispatcherQueue."
            );
        }
    }
}
