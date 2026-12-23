using Microsoft.UI.Xaml.Controls;

namespace Syno.TableView;

/// <summary>
/// Section 5's identity rule: two items are one row when their keys are equal. Without a key
/// selector an item is its own key and keys compare by reference; with one the key is the
/// selector's, compared by the schema's comparer. The host names its key during setup, so the
/// table creates the instance without one.
/// </summary>
internal sealed class ItemIdentity : IEqualityComparer<object>
{
    private Func<object, object>? _key;

    internal IEqualityComparer<object> KeyComparer { get; private set; } =
        ReferenceEqualityComparer.Instance;

    internal void SetKey(Func<object, object> key, IEqualityComparer<object> comparer)
    {
        _key = key;
        KeyComparer = comparer;
    }

    /// <remarks>
    /// Null only from a selector that breaks section 5. Where rows enter, the table refuses such a
    /// row: <see cref="Body.Slots.Number"/> and <see cref="Body.Tree.Grow"/>.
    /// </remarks>
    internal object KeyOf(object item) => _key is { } key ? key(item) : item;

    public new bool Equals(object? x, object? y) =>
        ReferenceEquals(x, y)
        || (x is not null && y is not null && KeyComparer.Equals(KeyOf(x), KeyOf(y)));

    public int GetHashCode(object obj) => KeyComparer.GetHashCode(KeyOf(obj));
}

/// <summary>
/// The table's authoritative selection state as pure logic: no input, no visual, no XAML tree.
/// Visual order belongs to the view, so the model stores an unordered identity set and every
/// operation that needs order takes the current ordered view as an argument.
/// </summary>
/// <remarks>
/// Table owns the ordered published snapshot and change notifications.
/// </remarks>
internal sealed class SelectionState(
    ItemIdentity identity,
    Func<object, int> indexOf,
    Func<object, bool> isInteractive
)
{
    private readonly HashSet<object> _selected = new(identity);

    /// <summary>Setup-only, as <see cref="Table.SelectionMode"/> enforces.</summary>
    internal ListViewSelectionMode Mode { get; set; } = ListViewSelectionMode.Extended;

    internal object? Current { get; private set; }

    /// <summary>The row a range selection extends from.</summary>
    internal object? Anchor { get; private set; }

    /// <summary>Logical row focus. Not the same thing as physical keyboard focus.</summary>
    internal object? Focus { get; private set; }

    internal sealed record Checkpoint(
        object[] Items,
        object? Current,
        object? Anchor,
        object? Focus
    );

    internal Checkpoint Capture() => new(_selected.ToArray(), Current, Anchor, Focus);

    internal void Restore(Checkpoint checkpoint, IReadOnlyList<object> view)
    {
        Apply(checkpoint.Items, checkpoint.Current, checkpoint.Anchor, checkpoint.Focus);
        Reconcile(view);
    }

    internal bool AllowsMultiple =>
        Mode is ListViewSelectionMode.Multiple or ListViewSelectionMode.Extended;

    internal bool IsSelected(object item) => _selected.Contains(item);

    internal IReadOnlyCollection<object> Items => _selected;

    // ------------------------------------------------------------------ pointer and keyboard

    /// <summary>
    /// Section 13's click, tap and Space rules. The mode's semantics live here so every input
    /// path reports the same selection action.
    /// </summary>
    internal void Select(object item, bool ctrl, bool shift, IReadOnlyList<object> view)
    {
        if (!isInteractive(item))
        {
            return;
        }

        if (shift && AllowsMultiple)
        {
            Extend(item, add: ctrl, view);
        }
        else if (!shift && (ctrl || Mode == ListViewSelectionMode.Multiple))
        {
            Toggle(item);
        }
        else
        {
            Replace(item);
        }
    }

    internal void Navigate(object item, bool ctrl, bool shift, IReadOnlyList<object> view)
    {
        if (!isInteractive(item))
        {
            return;
        }

        if (shift && AllowsMultiple)
        {
            Extend(item, add: ctrl, view);
        }
        else if (ctrl || Mode == ListViewSelectionMode.Multiple)
        {
            Current = item;
            Focus = item;
        }
        else
        {
            Replace(item);
        }
    }

    private void Replace(object item) => Apply(Limit([item]), item, item, item);

    private void Toggle(object item)
    {
        List<object> next = Mode == ListViewSelectionMode.Single ? [] : [.. _selected];
        if (!_selected.Contains(item))
        {
            next.Add(item);
        }
        else
        {
            next.RemoveAll(other => _selected.Comparer.Equals(other, item));
        }

        Apply(Limit(next), item, item, item);
    }

    /// <summary>
    /// The inclusive range from the anchor to <paramref name="item"/>. The anchor does not move,
    /// so a second Shift click re-projects the range instead of growing it.
    /// </summary>
    private void Extend(object item, bool add, IReadOnlyList<object> view)
    {
        int to = indexOf(item);
        if (to < 0)
        {
            return;
        }

        object anchor = Anchor ?? item;
        int from = indexOf(anchor);
        if (from < 0)
        {
            from = to;
            anchor = item;
        }

        // A row selected before keeps its place in the set, so adding it again changes nothing.
        List<object> next = add ? [.. _selected] : [];
        next.AddRange(Interactive(view, Math.Min(from, to), Math.Max(from, to)));
        Apply(next, item, anchor, item);
    }

    /// <summary>Ctrl+A. Only multiple selection can express it, and it leaves the anchor alone.</summary>
    internal void SelectAll(IReadOnlyList<object> view)
    {
        if (!AllowsMultiple)
        {
            return;
        }

        List<object> next = [.. Interactive(view, 0, view.Count - 1)];
        object? current = Current ?? (next.Count > 0 ? next[0] : null);
        Apply(next, current, Anchor ?? current, Focus ?? current);
    }

    internal void Clear() => Apply([], null, null, null);

    /// <summary>
    /// Section 14. The marquee's result replaces the selected packet and moves nothing else. The
    /// anchor especially must not move: a Shift marquee re-projects its range from that anchor on
    /// every pointer move, and an anchor that followed the result would walk with it.
    /// </summary>
    internal void SetMarqueeSelection(IEnumerable<object> items, IReadOnlyList<object> view) =>
        Apply(ResolveAll(items, view), Current, Anchor, Focus);

    // ------------------------------------------------------------------ programmatic and source

    /// <summary>
    /// Select the requested rows the view has and the person may act on, within the mode's limit.
    /// The first of them becomes current when <paramref name="current"/> is not one the view has.
    /// </summary>
    internal void SetSelection(
        IEnumerable<object> items,
        object? current,
        IReadOnlyList<object> view
    )
    {
        List<object> selected = ResolveAll(items, view);
        object? row = Resolve(current, view) ?? selected.FirstOrDefault();
        Apply(selected, row, row, row);
    }

    /// <summary>
    /// Take the view's instances of the tracked rows, drop those that left or became
    /// non-interactive, and repair the current row, without a scan of every displayed row.
    /// </summary>
    /// <param name="currentAt">Where the current row stood before the update, or -1 for a different list.</param>
    internal void Reconcile(
        IReadOnlyList<object> view,
        object? currentFallback = null,
        object? focusFallback = null,
        int currentAt = -1
    )
    {
        List<object> kept = ResolveAll(_selected, view);
        object? current = Resolve(Current, view) ?? currentFallback;
        object? focus = Resolve(Focus, view) ?? focusFallback;

        // A lost current falls back to the first selected row that stays. Otherwise the row that
        // took its place becomes current, or the last row when it was last.
        if (Current is not null && current is null)
        {
            current =
                kept.Count > 0 ? kept[0]
                : currentAt >= 0 && view.Count > 0
                    ? Resolve(view[Math.Min(currentAt, view.Count - 1)], view)
                : null;
        }

        Apply(kept, current, Resolve(Anchor, view), focus);
    }

    // ------------------------------------------------------------------ internals

    /// <summary>The position of a row the view has and the person may act on, or -1.</summary>
    private int PositionOf(object? item, IReadOnlyList<object> view)
    {
        int index = item is null ? -1 : indexOf(item);
        return index >= 0 && index < view.Count && isInteractive(view[index]) ? index : -1;
    }

    private object? Resolve(object? item, IReadOnlyList<object> view) =>
        PositionOf(item, view) is var index and >= 0 ? view[index] : null;

    /// <summary>The view's instances of <paramref name="items"/>, each once and in view order, within the mode's limit.</summary>
    private List<object> ResolveAll(IEnumerable<object> items, IReadOnlyList<object> view)
    {
        List<int> positions = [];
        foreach (object item in items)
        {
            if (PositionOf(item, view) is var index and >= 0)
            {
                positions.Add(index);
            }
        }

        positions.Sort();
        return Limit([.. positions.Distinct().Select(index => view[index])]);
    }

    private IEnumerable<object> Interactive(IReadOnlyList<object> view, int first, int last)
    {
        for (int index = first; index <= last; index++)
        {
            if (isInteractive(view[index]))
            {
                yield return view[index];
            }
        }
    }

    private List<object> Limit(List<object> items) =>
        Mode switch
        {
            ListViewSelectionMode.None => [],
            ListViewSelectionMode.Single when items.Count > 1 => [items[0]],
            _ => items,
        };

    /// <summary>
    /// Always adopt the resolved instances, even when their identities are unchanged.
    /// </summary>
    private void Apply(IReadOnlyList<object> selected, object? current, object? anchor, object? focus)
    {
        _selected.Clear();
        _selected.UnionWith(selected);
        Current = current;
        Anchor = anchor;
        Focus = focus;
    }
}
