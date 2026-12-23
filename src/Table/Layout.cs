namespace Syno.TableView;

/// <summary>Section 18: the layout as data a host can store, and restoring one defensively.</summary>
public sealed partial class Table
{
    /// <summary>A layout assigned before the first <c>Loaded</c>, until the schema is captured.</summary>
    private ColumnLayout? _pendingLayout;

    /// <summary>
    /// The layout snapshot, as data the host can store. Reading gives an independent
    /// snapshot of the overrides only; assigning restores one defensively — unknown, stale, or
    /// impossible entries are ordinary compatibility input, recovered as section 18 defines, not a
    /// configuration error.
    /// </summary>
    /// <remarks>
    /// The setter is silent: it never raises <see cref="LayoutChanged"/>, because the host that
    /// applied it is the host that would be told. Assigned before the first <c>Loaded</c> it is
    /// held and resolved immediately after schema capture, so a saved layout can be restored at
    /// construction.
    /// <para>
    /// A column with no <see cref="Column.Id"/> is not persisted: it appears in neither the
    /// order nor the override maps, and a restore leaves it in the declared order after every
    /// column the snapshot did name.
    /// </para>
    /// </remarks>
    public ColumnLayout Layout
    {
        get
        {
            if (!_schemaCaptured && _pendingLayout is not null)
            {
                ColumnLayout pending = CopyLayout(_pendingLayout);
                return _hasPendingSort
                    ? pending with
                    {
                        SortColumnId = _pendingSort?.Column.Id,
                        SortDirection = _pendingSort?.Direction ?? SortDirection.Ascending,
                    }
                    : pending;
            }
            List<string> order = new();
            Dictionary<string, bool> visibility = new(StringComparer.Ordinal);

            if (_schemaCaptured)
            {
                foreach (EffectiveColumn column in EffectiveLayout.Order)
                {
                    if (column.Id is not string id)
                    {
                        continue;
                    }

                    order.Add(id);

                    if (
                        column.VisibilityOverride is bool visible
                        && visible != column.IsBaselineVisible
                    )
                    {
                        visibility[id] = visible;
                    }
                }
            }
            else
            {
                foreach (Column column in Columns)
                {
                    if (column.Id is string id)
                    {
                        order.Add(id);
                    }
                }
            }

            Sort? sort = Sort;
            return new ColumnLayout(
                order,
                visibility,
                sort?.Column.Id,
                sort?.Direction ?? SortDirection.Ascending,
                IsAutomaticFillEnabled
            );
        }
        set
        {
            ArgumentNullException.ThrowIfNull(value);

            if (!_schemaCaptured)
            {
                _pendingLayout = CopyLayout(value);
                _pendingSort = null;
                _hasPendingSort = false;
                return;
            }

            ApplyLayoutCore(value, rebuild: true);
        }
    }

    private static ColumnLayout CopyLayout(ColumnLayout value) =>
        new(
            value.Order?.ToArray() ?? Array.Empty<string>(),
            value.VisibilityOverrides is null
                ? new Dictionary<string, bool>()
                : new Dictionary<string, bool>(value.VisibilityOverrides),
            value.SortColumnId,
            value.SortDirection,
            value.IsAutomaticFillEnabled
        );

    private void ApplyLayoutCore(ColumnLayout state, bool rebuild = false)
    {
        Dictionary<string, EffectiveColumn> byId = new(StringComparer.Ordinal);
        foreach (EffectiveColumn column in _baselineOrder)
        {
            if (column.Id is string id)
            {
                byId[id] = column;
            }
        }

        // Order: known IDs first, duplicates dropped after their first valid occurrence, then every
        // column the snapshot did not name — a new one, or one with no Id — in definition order.
        List<EffectiveColumn> ordered = new();
        HashSet<EffectiveColumn> placed = new();

        if (state.Order is not null)
        {
            foreach (string id in state.Order)
            {
                if (
                    id is null
                    || !byId.TryGetValue(id, out EffectiveColumn? column)
                    || !placed.Add(column)
                )
                {
                    continue;
                }

                ordered.Add(column);
            }
        }

        foreach (EffectiveColumn column in _baselineOrder)
        {
            if (placed.Add(column))
            {
                ordered.Add(column);
            }
        }

        // An omitted visibility override restores the declared visibility, without changing live widths.
        Dictionary<EffectiveColumn, bool?> visibility = ordered.ToDictionary(
            column => column,
            _ => (bool?)null
        );

        if (state.VisibilityOverrides is not null)
        {
            foreach (KeyValuePair<string, bool> entry in state.VisibilityOverrides)
            {
                if (entry.Key is null || !byId.TryGetValue(entry.Key, out EffectiveColumn? column))
                {
                    continue;
                }

                // A required column saved as hidden is restored.
                if (!entry.Value && !column.CanHide)
                {
                    continue;
                }

                visibility[column] = entry.Value;
            }
        }

        bool IsVisible(EffectiveColumn column) =>
            column.IsHierarchy || (visibility[column] ?? column.IsBaselineVisible);
        if (ordered.Count > 0 && !ordered.Any(IsVisible))
        {
            EffectiveColumn fallback =
                ordered.FirstOrDefault(column => column.IsBaselineVisible) ?? ordered[0];
            visibility[fallback] = true;
        }

        EffectiveColumn? sortColumn = null;
        SortDirection direction = SortDirection.Ascending;
        // A hidden sort would have no header through which the user could see or undo it.
        if (
            state.SortColumnId is string sortId
            && byId.TryGetValue(sortId, out EffectiveColumn? saved)
            && saved.Column.CanSort
            && IsVisible(saved)
            && Enum.IsDefined(state.SortDirection)
        )
        {
            sortColumn = saved;
            direction = state.SortDirection;
        }

        bool moved =
            !ReferenceEquals(sortColumn, _sortColumn)
            || (sortColumn is not null && direction != _sortDirection);
        var keys = rebuild && moved ? CaptureSort(sortColumn) : null;
        foreach (EffectiveColumn column in ordered)
        {
            column.VisibilityOverride = visibility[column];
        }
        _sortColumn = sortColumn;
        _sortDirection = direction;
        _fill.IsEnabled = state.IsAutomaticFillEnabled;

        // SetOrder republishes the layout, which re-applies each header cell's sort indicator.
        EffectiveLayout.SetOrder(ordered);
        if (rebuild && moved)
            RebuildView(sortChanged: true, readKeys: keys);
    }
}
