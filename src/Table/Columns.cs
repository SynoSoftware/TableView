using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Syno.TableView;

/// <summary>
/// The column baseline, the cell padding setting, and every operation on the
/// effective column layout: section 10's widths and fits, section 11's move, and the visibility
/// change section 12's menu makes. Each operation has a matching predicate, so a menu item is
/// enabled by the same rule that decides whether the operation changes anything.
/// </summary>
public sealed partial class Table
{
    private static readonly Size Unbounded = new(double.PositiveInfinity, double.PositiveInfinity);

    private readonly Fill _fill;

    private static readonly Thickness DefaultCellPadding = new(12, 6, 12, 6);

    public static readonly DependencyProperty CellPaddingProperty = DependencyProperty.Register(
        nameof(CellPadding),
        typeof(Thickness),
        typeof(Table),
        new PropertyMetadata(DefaultCellPadding)
    );

    /// <summary>
    /// The immutable column baseline. Setup-only: the table captures it at its first
    /// <c>Loaded</c> and a structural change afterwards is a configuration error.
    /// </summary>
    public ObservableCollection<Column> Columns { get; } = new();

    /// <summary>
    /// The inset inside every column, applied to the header cell and the row cell alike so that
    /// the two cannot drift apart. Read as each cell is realized, so a host that wants its own
    /// sets it in XAML or in an implicit <c>Style</c>, the way any control default is overridden.
    /// </summary>
    /// <remarks>
    /// The default's horizontal 12 is the inset WinUI gives an item in a list
    /// (<c>ListBoxItemPadding</c>, <c>SelectorBarItemPadding</c>). WinUI publishes no vertical
    /// inset for a cell; the 6 is the table's own.
    /// </remarks>
    public Thickness CellPadding
    {
        get => (Thickness)GetValue(CellPaddingProperty);
        set => SetValue(CellPaddingProperty, value);
    }

    /// <summary>
    /// Fit one column to its header, visible rows, and one realized row above
    /// and below.
    /// A hidden or non-resizable column is a no-op; a column this table does not hold is an
    /// argument error.
    /// </summary>
    public void Fit(Column column) => Fit(RequireColumn(column, nameof(column)));

    /// <summary>The same fit for a column the header's separator and menu have resolved.</summary>
    internal void Fit(EffectiveColumn column) => FitAndReport(new[] { column });

    /// <summary>
    /// Fit each visible resizable column independently and report the whole operation once.
    /// </summary>
    public void FitColumns() => FitAndReport(VisibleColumns());

    private void FitAndReport(IEnumerable<EffectiveColumn> columns)
    {
        if (FitEach(columns, reuse: false))
        {
            EffectiveLayout.Publish(LayoutInvalidationReason.Widths);
            RaiseLayoutChanged(LayoutChange.Fit);
        }
    }

    private IEnumerable<EffectiveColumn> VisibleColumns() =>
        EffectiveLayout.VisibleColumns.Select(visible => visible.Column);

    /// <summary>
    /// Fit each visible resizable column, then scale those columns so they end at the table's
    /// right edge, and report the whole operation once.
    /// </summary>
    public void FitWidth()
    {
        if (FillWidth(reuse: false))
        {
            RaiseLayoutChanged(LayoutChange.Fit);
        }
    }

    /// <summary>Fit and scale the columns, and report nothing to the host.</summary>
    /// <param name="reuse">Take the widths of the last fit instead of measuring again.</param>
    /// <returns>False when every column ends with the width it had.</returns>
    internal bool FillWidth(bool reuse)
    {
        // The fit and the scale each move widths, and a repeated fill moves them away and back, so
        // only the widths it ends with say whether it changed anything.
        double[] before = VisibleColumns().Select(column => column.Width).ToArray();
        FitEach(VisibleColumns(), reuse);
        if (_headerStrip is { ActualWidth: > 0 and var width })
        {
            EffectiveLayout.ScaleToWidth(width);
        }

        _fill.Filled();
        if (VisibleColumns().Select(column => column.Width).SequenceEqual(before))
        {
            return false;
        }

        EffectiveLayout.Publish(LayoutInvalidationReason.Widths);
        return true;
    }

    /// <summary>The next fit measures every column again.</summary>
    internal void ForgetFits()
    {
        foreach (EffectiveColumn column in EffectiveLayout.Order)
        {
            column.FittedWidth = null;
        }
    }

    /// <summary>The table has columns and room to show them.</summary>
    internal bool CanFill => _schemaCaptured && ActualHeight > 0 && _headerStrip is { ActualWidth: > 0 };

    internal bool HasHeaderGesture => _headerStrip?.HasGesture == true;

    /// <summary>
    /// Fit each column independently, reading the rows a fit measures once for all of them. The
    /// caller publishes the new widths.
    /// </summary>
    /// <param name="reuse">Take the width of the last fit where a column has one.</param>
    /// <returns>False when no width changed.</returns>
    private bool FitEach(IEnumerable<EffectiveColumn> columns, bool reuse)
    {
        List<CellsPanel>? panels = null;
        bool changed = false;

        foreach (EffectiveColumn column in columns)
        {
            if (!column.CanFit)
            {
                continue;
            }

            // Keep the unscaled fit: scaling a width already clamped at MinWidth
            // would change its proportion when the table grows again.
            if (reuse && column.FittedWidth is double fitted)
            {
                changed |= column.SetWidth(fitted);
                continue;
            }

            panels ??= PanelsToFit().ToList();
            changed |= FitColumn(column, panels);
        }

        if (panels is null)
        {
            return changed;
        }

        // An unbounded desired size is not the one the panel arranges with, and the panel is the
        // only thing that measures a cell at its effective width.
        foreach (CellsPanel panel in panels)
        {
            panel.InvalidateMeasure();
        }

        return changed;
    }

    /// <summary>A row a fit measures, or the header, cuts a value off that a fill can show.</summary>
    internal bool ShowsCut() => PanelsToFit().Any(panel => panel.ShowsCut(FillCanShowCut));

    /// <summary>
    /// Section 10: a cell of <paramref name="panel"/>'s row started to cut off a longer value in
    /// this column. It fills after the delay when the row is one a fit measures and a fill can
    /// show the value.
    /// </summary>
    internal void FillAfterCut(CellsPanel panel, Column column)
    {
        if (!FillCanShowCut(column) || RowsToFit() is not (int first, int last))
        {
            return;
        }

        int index = IndexInView(Body.Placement.RowOf(panel.DataContext));
        if (index >= first && index <= last && ReferenceEquals(PanelToFit(index), panel))
        {
            _fill.ValueCut();
        }
    }

    /// <summary>
    /// Whether a fill can show a value cut off in this column: automatic fill is on, no width the
    /// person set is in force, and the column is at least as wide as its last fit, or that fit
    /// found it empty or never measured it. A column a fill made narrower than its fit stays,
    /// because a fill would only narrow it again; a column that cannot shrink is never narrower
    /// than its fit.
    /// </summary>
    private bool FillCanShowCut(Column column) =>
        _fill.ServesCuts
        && EffectiveLayout.Find(column) is EffectiveColumn effective
        && (
            effective.FittedWidth is not double fitted
            || effective.IsEmpty
            // Half a DIP absorbs the floating-point error of the fill's scaling.
            || effective.Width + 0.5 >= fitted
        );

    /// <summary>Section 10: the width the person dragged a column to.</summary>
    internal void ResizeColumn(EffectiveColumn column, double width)
    {
        if (column.SetWidth(width))
        {
            EffectiveLayout.Publish(LayoutInvalidationReason.Widths);
            _fill.PersonSized();
            RaiseLayoutChanged(LayoutChange.Resize);
        }
    }

    /// <summary>
    /// Whether the fill that just ran measured fewer rows than the table has room for. A fill
    /// measures only the rows drawn at that moment, and one that ran before the list drew the
    /// view's rows fitted the headers and a few rows alone. Room is counted in whole rows of the
    /// tallest row measured, so a fill that measured every row on screen missed none.
    /// </summary>
    internal bool MeasuredTooFewRows()
    {
        // A rows area with no height draws no row, so nothing more would be measured.
        if (_surface is not { ActualHeight: > 0 } surface)
            return false;
        int measured = 0;
        double rowHeight = 0;
        if (RowsToFit() is (int first, int last))
        {
            for (int index = first; index <= last; index++)
            {
                if (PanelToFit(index) is not null
                    && surface.ContainerFromIndex(index) is FrameworkElement container)
                {
                    measured++;
                    rowHeight = Math.Max(rowHeight, container.ActualHeight);
                }
            }
        }

        if (measured == 0)
            return true;
        if (rowHeight <= 0)
            return false;
        int room = (int)Math.Floor(surface.ActualHeight / rowHeight);
        return measured < Math.Min(View.Count, room);
    }

    internal bool IsAutomaticFillEnabled => _fill.IsEnabled;

    /// <summary>
    /// Section 12's Auto fit. Switching it on fills at once, because the person who asked for
    /// fitted columns is looking at them.
    /// </summary>
    internal void ToggleAutomaticFill()
    {
        _fill.IsEnabled = !_fill.IsEnabled;
        if (_fill.IsEnabled)
        {
            _fill.Now();
        }

        RaiseLayoutChanged(LayoutChange.AutomaticFill);
    }

    /// <summary>
    /// Sections 5 and 10: return to the captured baseline. Every width and visibility override is
    /// discarded, the effective order returns to the
    /// declared one, and because that baseline carries no sort criterion the local sort goes with
    /// it. Automatic fill is switched back on. It fits nothing to the current data.
    /// </summary>
    public void ResetLayout()
    {
        bool changed =
            !EffectiveLayout.Order.SequenceEqual(_baselineOrder) || !IsAutomaticFillEnabled;
        _fill.IsEnabled = true;

        foreach (EffectiveColumn column in _baselineOrder)
        {
            changed |= column.WidthOverride is not null || column.VisibilityOverride is not null;
            column.WidthOverride = null;
            column.VisibilityOverride = null;
        }

        bool sorted = ClearSort();
        if (!changed && !sorted)
        {
            return;
        }

        // The baseline widths are the person's, and a fill still waiting or a later cut would
        // replace them.
        _fill.PersonSized();

        // SetOrder republishes the layout, which re-realizes each header cell and so clears the
        // sort glyph of the column that had one.
        EffectiveLayout.SetOrder(_baselineOrder);

        if (sorted)
        {
            RebuildView(sortChanged: true);
        }

        RaiseLayoutChanged(LayoutChange.Reset);
    }

    internal bool CanFitColumns => VisibleColumns().Any(column => column.CanFit);

    /// <summary>
    /// Section 12: a column can be hidden while the host allows it and another visible column would
    /// remain. It is also what disables the last visible column's toggle, so the menu cannot reach
    /// a state with no visible column.
    /// </summary>
    internal bool CanHideColumn(EffectiveColumn column) =>
        column.IsVisible && column.CanHide && EffectiveLayout.VisibleColumns.Count > 1;

    internal void SetColumnVisibility(EffectiveColumn column, bool visible)
    {
        if (visible == column.IsVisible || (!visible && !CanHideColumn(column)))
        {
            return;
        }

        // Section 10: a column keeps its effective width across a hide and a show.
        column.VisibilityOverride = visible;

        // Section 9: the header is the only place the sort shows and the only place it is
        // changed, so hiding the sorted column takes the sort with it. Left in force, the view
        // would stay ordered by a column no longer on screen, with no chevron to say so and, under
        // section 16, no row drag either, and nothing on screen to explain why.
        bool sortCleared = !visible && ReferenceEquals(_sortColumn, column) && ClearSort();

        EffectiveLayout.Publish(LayoutInvalidationReason.Columns);
        if (sortCleared)
        {
            RebuildView(sortChanged: true);
        }

        RaiseLayoutChanged(LayoutChange.Visibility);
    }

    /// <summary>
    /// Section 11's one placement rule, shared by the header drag and the menu's move commands.
    /// <paramref name="boundary"/> is counted among the visible columns with this one taken out:
    /// 0 is before the first, the count is after the last, and the column's own visible index puts
    /// it back where it was. Every other column, hidden ones included, keeps its relative order.
    /// </summary>
    /// <param name="focus">The state to focus the moved header with (section 11), or null to leave focus where it is.</param>
    /// <returns>False when the placement leaves the order as it is.</returns>
    internal bool MoveColumnTo(EffectiveColumn column, int boundary, FocusState? focus)
    {
        if (Destination(column, boundary) is not int destination)
        {
            return false;
        }

        List<EffectiveColumn> order = new(EffectiveLayout.Order);
        order.Remove(column);
        order.Insert(InsertionPoint(order, destination), column);

        // Section 19: the move has to read as movement. Where every cell is rendered now is the
        // only thing the animation needs; everything after this is an ordinary layout change.
        Dictionary<Column, double> before = Motion.CaptureOffsets(EffectiveLayout);

        EffectiveLayout.SetOrder(order);
        Motion.SlideFrom(this, before);
        if (focus is { } state)
        {
            FocusHeader(column, state);
        }

        RaiseLayoutChanged(LayoutChange.Move);
        return true;
    }

    /// <summary>
    /// Section 12's Move left and Move right, by the same rule as a drag. They move no focus: the
    /// menu they are invoked from stays open and holds it, and focuses the header when it closes.
    /// </summary>
    internal bool MoveColumnBy(EffectiveColumn column, int step) =>
        MoveColumnTo(column, EffectiveLayout.IndexOfVisible(column) + step, focus: null);

    /// <summary>A move is offered while there is a neighbouring visible place to move into.</summary>
    internal bool CanMoveColumnBy(EffectiveColumn column, int step) =>
        Destination(column, EffectiveLayout.IndexOfVisible(column) + step) is not null;

    /// <summary>
    /// The legal boundary nearest to the one a move asks for, or null when the column is hidden,
    /// holds the hierarchy or already stands there.
    /// </summary>
    private int? Destination(EffectiveColumn column, int boundary)
    {
        int index = EffectiveLayout.IndexOfVisible(column);
        if (index < 0 || column.IsHierarchy)
        {
            return null;
        }

        boundary = Math.Clamp(
            boundary,
            EffectiveLayout.FirstBoundary,
            EffectiveLayout.VisibleColumns.Count - 1
        );
        return boundary == index ? null : boundary;
    }

    /// <summary>
    /// The step in visible order toward the screen's left. XAML mirrors a right-to-left table, so
    /// there the screen's left is the next column.
    /// </summary>
    internal int LeftStep => FlowDirection == FlowDirection.RightToLeft ? 1 : -1;

    /// <summary>
    /// Focus this column's header or, when the column is hidden, the visible header that took its
    /// place.
    /// </summary>
    internal void FocusHeader(EffectiveColumn column, FocusState state)
    {
        if (_headerStrip?.Panel is not { Children.Count: > 0 } header)
        {
            return;
        }

        int index = EffectiveLayout.Order
            .TakeWhile(other => !ReferenceEquals(other, column))
            .Count(other => other.IsVisible);
        (header.Children[Math.Min(index, header.Children.Count - 1)] as Control)?.Focus(state);
    }

    /// <summary>
    /// Where a visible boundary sits in the full order. It is anchored to the neighbouring visible
    /// column, so a hidden column beside the boundary is not stepped over and a drop on the moving
    /// column's own boundary stays a no-op.
    /// </summary>
    private static int InsertionPoint(List<EffectiveColumn> order, int boundary)
    {
        int visible = 0;
        int afterLastVisible = 0;

        for (int i = 0; i < order.Count; i++)
        {
            if (!order[i].IsVisible)
            {
                continue;
            }

            if (visible == boundary)
            {
                return i;
            }

            visible++;
            afterLastVisible = i + 1;
        }

        return afterLastVisible;
    }

    internal void RaiseLayoutChanged(LayoutChange kind) => LayoutChanged?.Invoke(this, kind);

    private EffectiveColumn RequireColumn(Column column, string parameter)
    {
        ArgumentNullException.ThrowIfNull(column, parameter);

        if (EffectiveLayout.Find(column) is EffectiveColumn resolved)
        {
            return resolved;
        }

        throw new ArgumentException(
            _schemaCaptured
                ? "That column is not one of this table's columns."
                : "The column schema is captured at the first Loaded, so no column resolves yet.",
            parameter
        );
    }

    /// <param name="panels">The rows a fit measures; <see cref="FitEach"/> lays them out again.</param>
    private bool FitColumn(EffectiveColumn column, List<CellsPanel> panels)
    {
        int index = EffectiveLayout.IndexOfVisible(column);
        double widest = 0;
        bool measured = false;
        bool filled = false;

        foreach (CellsPanel panel in panels)
        {
            // A panel out of the tree does not follow a change of the visible columns.
            if (index >= panel.Children.Count)
            {
                continue;
            }

            UIElement cell = panel.Children[index];
            widest = Math.Max(widest, UnboundedWidth(cell));
            filled |= cell is not Header.Cell && HoldsContent(cell);
            measured = true;
        }

        if (!measured)
            return false;
        // Layout rounds each edge of a cell to a whole pixel, which can take a pixel from a
        // column exactly as wide as its widest value, and that value then ends in "…".
        widest += 1;
        column.FittedWidth = column.Clamp(widest);
        column.IsEmpty = !filled;
        return column.SetWidth(widest);
    }

    /// <summary>
    /// A row cell holds content when what its template shows has width. The cell's padding does
    /// not count: an empty cell measures as its padding alone. A hierarchy cell always counts as
    /// content, so the hierarchy column never gives up width as an empty one.
    /// </summary>
    private static bool HoldsContent(UIElement cell) =>
        cell is not ContentPresenter presenter
        || (
            VisualTreeHelper.GetChildrenCount(presenter) > 0
            && VisualTreeHelper.GetChild(presenter, 0) is UIElement { DesiredSize.Width: > 0 }
        );

    private static double UnboundedWidth(UIElement cell)
    {
        cell.Measure(Unbounded);
        return cell.DesiredSize.Width;
    }

    /// <summary>The header and every row in the list's cache, so a column move animates a row that enters the viewport too.</summary>
    internal IEnumerable<CellsPanel> RealizedPanels()
    {
        if (_headerStrip?.Panel is CellsPanel header)
        {
            yield return header;
        }

        if (_surface?.ItemsPanelRoot is not ItemsStackPanel { FirstCacheIndex: >= 0 } rows)
        {
            yield break;
        }

        for (int index = rows.FirstCacheIndex; index <= rows.LastCacheIndex; index++)
        {
            if (RowPanel(index) is CellsPanel panel)
            {
                yield return panel;
            }
        }
    }

    /// <summary>The header and the rows a fit measures.</summary>
    private IEnumerable<CellsPanel> PanelsToFit()
    {
        if (_headerStrip?.Panel is CellsPanel header)
        {
            yield return header;
        }

        if (RowsToFit() is not (int first, int last))
        {
            yield break;
        }

        for (int index = first; index <= last; index++)
        {
            if (PanelToFit(index) is CellsPanel panel)
            {
                yield return panel;
            }
        }
    }

    /// <summary>
    /// The positions a fit measures: the visible rows and one cached row above and below, so longer
    /// values farther off-screen do not take space from visible values. Null before the list has
    /// laid out a row.
    /// </summary>
    /// <remarks>
    /// The panel's cache range, not its <c>Children</c>: a container left over from before a scroll
    /// stays in <c>Children</c>, still holding the content of the row it last showed.
    /// </remarks>
    private (int First, int Last)? RowsToFit() =>
        _surface?.ItemsPanelRoot is ItemsStackPanel { FirstCacheIndex: >= 0, FirstVisibleIndex: >= 0 } rows
            ? (
                Math.Max(rows.FirstCacheIndex, rows.FirstVisibleIndex - 1),
                Math.Min(Math.Min(rows.LastCacheIndex, rows.LastVisibleIndex + 1), View.Count - 1)
            )
            : null;

    /// <summary>
    /// The cells of the row at this position, or null while they show another row: a row below the
    /// screen shows the old list's row until its rebind (<see cref="QueueRebind"/>). The check
    /// reads the cells' row, because the container can already hold the new one.
    /// </summary>
    private CellsPanel? PanelToFit(int index) =>
        RowPanel(index) is CellsPanel panel
        && ReferenceEquals(Body.Placement.RowOf(panel.DataContext), View[index])
            ? panel
            : null;

    private CellsPanel? RowPanel(int index) =>
        _surface?.ContainerFromIndex(index)
            is ContentControl { ContentTemplateRoot: Body.Row { Content: CellsPanel panel } }
            ? panel
            : null;
}
