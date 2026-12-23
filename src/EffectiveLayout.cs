namespace Syno.TableView;

/// <summary>
/// One column's effective state. Width and visibility are baseline plus an optional override so
/// that section 18's sparse override maps can be emitted without guessing.
/// </summary>
internal sealed class EffectiveColumn
{
    internal EffectiveColumn(Column column, bool hierarchy = false)
    {
        Column = column;
        IsHierarchy = hierarchy;
        BaselineWidth = Clamp(column.Width);
    }

    internal Column Column { get; }
    internal bool IsHierarchy { get; }
    internal bool CanHide => !IsHierarchy && Column.CanHide;

    /// <summary>The persistence key, or null for a column the host does not persist.</summary>
    internal string? Id => Column.Id;

    /// <summary>Declared default width, raised to the column's minimum.</summary>
    internal double BaselineWidth { get; }

    internal bool IsBaselineVisible => IsHierarchy || Column.IsVisible;

    internal double? WidthOverride { get; set; }

    internal bool? VisibilityOverride { get; set; }

    internal double Width => WidthOverride ?? BaselineWidth;

    internal bool IsVisible => IsHierarchy || (VisibilityOverride ?? IsBaselineVisible);

    /// <summary>Section 12: a fit is offered for a visible column the host allows to be resized.</summary>
    internal bool CanFit => IsVisible && Column.CanResize;

    /// <summary>The width of the last fit, before a fill scaled it. Null until a fit, or once the fits are forgotten.</summary>
    internal double? FittedWidth { get; set; }

    /// <summary>The last fit found no content in any row.</summary>
    internal bool IsEmpty { get; set; }

    /// <summary>
    /// The least a fill gives this column, asked while it still has its fitted width: a protected
    /// column keeps that width. A column with content keeps the default width, or its fit when
    /// narrower: when every other column is protected it takes the whole shortfall, and a name cut
    /// to its first letter no longer tells the rows apart. The columns that then do not fit run
    /// past the edge.
    /// </summary>
    internal double FillMinimum =>
        !Column.CanShrink ? Width
        : IsEmpty ? Column.MinWidth
        : Clamp(Math.Min(Width, Column.DefaultWidth));

    /// <summary>The most a fill gives this column, asked while it still has its fitted width.</summary>
    internal double FillMaximum => Column.CanGrow ? double.PositiveInfinity : Width;

    /// <summary>This width raised to the column's minimum, the only bound a width has.</summary>
    internal double Clamp(double width) => Math.Max(width, Column.MinWidth);

    /// <summary>Set the clamped width. The caller publishes the layout.</summary>
    /// <returns>False when that is already the effective width.</returns>
    internal bool SetWidth(double width)
    {
        double clamped = Clamp(width);
        if (clamped == Width)
        {
            return false;
        }

        WidthOverride = clamped;
        return true;
    }
}

/// <summary>A visible column with its derived geometry.</summary>
internal readonly struct VisibleColumn
{
    internal VisibleColumn(EffectiveColumn column, double offset)
    {
        Column = column;
        Offset = offset;
    }

    internal EffectiveColumn Column { get; }

    /// <summary>Cumulative x of this column's left edge.</summary>
    internal double Offset { get; }

    internal double Width => Column.Width;
}

/// <summary>
/// The single layout source. The header panel and every realized row panel read it and
/// nothing else computes column geometry.
/// </summary>
internal sealed class EffectiveLayout
{
    private readonly List<EffectiveColumn> _order = new();
    private readonly List<VisibleColumn> _visible = new();
    private double _totalWidth;

    internal event EventHandler<LayoutInvalidationReason>? Invalidated;

    /// <summary>The complete ordered column list, including hidden columns.</summary>
    internal IReadOnlyList<EffectiveColumn> Order => _order;

    /// <summary>Derived visible geometry, in effective order.</summary>
    internal IReadOnlyList<VisibleColumn> VisibleColumns => _visible;

    /// <summary>Sum of visible effective widths.</summary>
    internal double TotalWidth => _totalWidth;

    /// <summary>
    /// The effective column for this definition, or null when the table did not declare it. By
    /// reference, so it answers for a column the host chose not to give a persistence key.
    /// </summary>
    internal EffectiveColumn? Find(Column declared)
    {
        foreach (EffectiveColumn column in _order)
        {
            if (ReferenceEquals(column.Column, declared))
            {
                return column;
            }
        }

        return null;
    }

    /// <summary>This column's place among the visible ones, or -1 when it is hidden.</summary>
    internal int IndexOfVisible(EffectiveColumn column)
    {
        for (int i = 0; i < _visible.Count; i++)
        {
            if (ReferenceEquals(_visible[i].Column, column))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// The first visible index a move may put a column at: the hierarchy column stays first.
    /// </summary>
    internal int FirstBoundary => _visible.Count > 0 && _visible[0].Column.IsHierarchy ? 1 : 0;

    /// <summary>
    /// The visible column whose trailing edge is nearest to <paramref name="x"/> and within
    /// <paramref name="tolerance"/> of it, or -1 when none is. Of two edges at one distance it is
    /// the later one, because a column dragged to no width shares its edge with the column before
    /// it, and only its own edge can open it again.
    /// </summary>
    internal int TrailingEdgeNear(double x, double tolerance)
    {
        int nearest = -1;
        for (int i = 0; i < _visible.Count; i++)
        {
            double distance = Math.Abs(x - (_visible[i].Offset + _visible[i].Width));
            if (distance <= tolerance)
            {
                nearest = i;
                tolerance = distance;
            }
        }

        return nearest;
    }

    internal void SetOrder(IEnumerable<EffectiveColumn> columns)
    {
        _order.Clear();
        _order.AddRange(columns);
        int index = _order.FindIndex(column => column.IsHierarchy);
        if (index > 0)
        {
            var first = _order[index];
            _order.RemoveAt(index);
            _order.Insert(0, first);
        }

        Publish(LayoutInvalidationReason.Columns);
    }

    /// <summary>
    /// Scale the visible resizable columns, which have their fitted widths, so the visible columns
    /// end at <paramref name="width"/>. Spare width goes to the columns with content; a shortfall
    /// comes from the empty columns first, and from the others only once the empty ones are at
    /// their minimum. The caller publishes the new widths.
    /// </summary>
    /// <remarks>
    /// An empty column has nothing to show in more width, and cutting its header hides less than
    /// cutting a value. Each step takes only the missing width, so the widths follow a window
    /// resize continuously instead of jumping when the empty columns run out of room. With no
    /// empty column, or only empty ones, every column scales together.
    /// </remarks>
    internal void ScaleToWidth(double width)
    {
        List<EffectiveColumn> scaled = _visible
            .Select(visible => visible.Column)
            .Where(column => column.CanFit)
            .ToList();
        List<EffectiveColumn> empty = scaled.Where(column => column.IsEmpty).ToList();
        List<EffectiveColumn> filled = scaled.Where(column => !column.IsEmpty).ToList();

        if (empty.Count == 0 || filled.Count == 0)
        {
            ScaleToWidth(scaled, width);
            return;
        }

        double shortfall = _visible.Sum(visible => visible.Width) - width;
        if (shortfall <= 0)
        {
            ScaleToWidth(filled, width);
            return;
        }

        double slack = empty.Sum(column => column.Width - column.FillMinimum);
        ScaleToWidth(empty, width);
        if (shortfall > slack)
        {
            ScaleToWidth(filled, width);
        }
    }

    /// <summary>
    /// Scale these columns by one factor so the visible columns end at <paramref name="width"/>,
    /// while every other visible column keeps its width.
    /// </summary>
    /// <remarks>
    /// One factor keeps the fitted proportions, so the columns a fit found widest, which are the
    /// most likely to hold longer values in rows not yet shown, keep the most room. A column the
    /// factor would take below its fill minimum or above its fill maximum stays there and the
    /// others share what is left; when even the minimums do not fit, the columns run past the edge
    /// as section 8 allows.
    /// </remarks>
    private void ScaleToWidth(List<EffectiveColumn> columns, double width)
    {
        List<EffectiveColumn> scaled = new(columns);

        // What the scaled columns share: the room less the visible columns that keep theirs.
        double room =
            width
            - _visible.Sum(visible => visible.Width)
            + scaled.Sum(column => column.Width);

        while (scaled.Count > 0)
        {
            double share = Math.Max(room, 0);
            double total = scaled.Sum(column => column.Width);
            int count = scaled.Count;

            // Columns whose fitted widths are all zero have no proportions to keep, so they share
            // the room equally; one factor over their zero sum would give every one NaN.
            double Scaled(EffectiveColumn column) =>
                total > 0 ? column.Width * share / total : share / count;

            EffectiveColumn[] held = scaled
                .Where(column =>
                    Scaled(column) < column.FillMinimum || Scaled(column) > column.FillMaximum
                )
                .ToArray();

            if (held.Length == 0)
            {
                foreach (EffectiveColumn column in scaled)
                {
                    column.SetWidth(Scaled(column));
                }

                break;
            }

            foreach (EffectiveColumn column in held)
            {
                double bound = Math.Clamp(Scaled(column), column.FillMinimum, column.FillMaximum);
                column.SetWidth(bound);
                room -= bound;
                scaled.Remove(column);
            }
        }
    }

    /// <summary>
    /// Compute the visible geometry again and announce what the caller changed. Widths skip the
    /// check of every realized row's cells against the columns.
    /// </summary>
    internal void Publish(LayoutInvalidationReason reason)
    {
        _visible.Clear();
        double x = 0;
        foreach (EffectiveColumn column in _order)
        {
            if (!column.IsVisible)
            {
                continue;
            }

            _visible.Add(new VisibleColumn(column, x));
            x += column.Width;
        }

        _totalWidth = x;
        Invalidated?.Invoke(this, reason);
    }
}
