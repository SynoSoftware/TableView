using System.Collections.ObjectModel;
using Microsoft.UI.Dispatching;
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

    private readonly List<(UIElement Element, long Token)> _visibilityObservers = [];
    private readonly Dictionary<EffectiveColumn, double> _fittedWidths = [];
    private readonly HashSet<EffectiveColumn> _emptyColumns = [];
    private DispatcherQueueTimer? _resizeDue;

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
    /// The horizontal 12 is the platform's: it is what the resource tree publishes for an item in a
    /// list, corroborated three ways — <c>ListBoxItemPadding</c> 12,9,12,12,
    /// <c>SelectorBarItemPadding</c> 12,10,12,7, and <c>PivotItemMargin</c> 12,0,12,0 — and it is
    /// also what both hosts here had arrived at independently. The vertical 6 has no platform
    /// source: enumerating all 7,484 <c>Thickness</c> resources found no cell padding at all, and
    /// what settles it is that the two hosts had independently written 6 as well.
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
    internal void Fit(EffectiveColumn column)
    {
        if (FitEach([column]))
        {
            EffectiveLayout.Rebuild();
            RaiseLayoutChanged(LayoutChange.Fit);
        }
    }

    /// <summary>
    /// Fit each visible resizable column independently and report the whole operation once.
    /// </summary>
    public void FitColumns()
    {
        if (FitVisible())
        {
            RaiseLayoutChanged(LayoutChange.Fit);
        }
    }

    /// <summary>
    /// Fit each visible resizable column, then scale those columns so they end at the table's
    /// right edge, and report the whole operation once.
    /// </summary>
    public void FitWidth() => FitWidth(notify: true);

    private void FitWidth(bool notify)
    {
        // The fit and the scale each move widths, and a second fill moves them away and back, so
        // only the widths the command ends with say whether it changed anything.
        double[] before = notify
            ? EffectiveLayout.VisibleColumns.Select(visible => visible.Width).ToArray()
            : [];

        bool changed = FitVisible(publish: false, reuse: !notify && _resizeDue?.IsRunning == true);
        changed |= ScaleToWidth();
        if (changed)
            EffectiveLayout.Rebuild();
        _personSized = false;

        if (
            notify
            && !EffectiveLayout
                .VisibleColumns.Select(visible => visible.Width)
                .SequenceEqual(before)
        )
        {
            RaiseLayoutChanged(LayoutChange.Fit);
        }
    }

    /// <summary>
    /// Scale the visible resizable columns so the visible columns end at the header strip's right
    /// edge. Spare width goes to the columns with content; a shortfall comes from the empty
    /// columns first, and from the others only once the empty ones are at their minimum.
    /// </summary>
    /// <remarks>
    /// An empty column has nothing to show in more width, and cutting its header hides less than
    /// cutting a value. Each step takes only the missing width, so the widths follow a window
    /// resize continuously instead of jumping when the empty columns run out of room. With no
    /// empty column, or only empty ones, every column scales together.
    /// </remarks>
    private bool ScaleToWidth()
    {
        double width = _headerStrip?.ActualWidth ?? 0;
        if (width <= 0)
        {
            return false;
        }

        List<EffectiveColumn> scaled = EffectiveLayout
            .VisibleColumns.Select(visible => visible.Column)
            .Where(CanFitColumn)
            .ToList();
        List<EffectiveColumn> empty = scaled.Where(_emptyColumns.Contains).ToList();
        List<EffectiveColumn> filled = scaled.Except(empty).ToList();

        if (empty.Count == 0 || filled.Count == 0)
        {
            return ScaleToWidth(scaled, width);
        }

        double shortfall = EffectiveLayout.VisibleColumns.Sum(visible => visible.Width) - width;
        if (shortfall <= 0)
        {
            return ScaleToWidth(filled, width);
        }

        double slack = empty.Sum(column => column.Width - FillMinimum(column));
        bool changed = ScaleToWidth(empty, width);
        if (shortfall > slack)
        {
            changed |= ScaleToWidth(filled, width);
        }

        return changed;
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
    private bool ScaleToWidth(List<EffectiveColumn> columns, double width)
    {
        List<EffectiveColumn> scaled = new(columns);

        // What the scaled columns share: the room less the visible columns that keep theirs.
        double room =
            width
            - EffectiveLayout.VisibleColumns.Sum(visible => visible.Width)
            + scaled.Sum(column => column.Width);
        bool changed = false;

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
                    Scaled(column) < FillMinimum(column) || Scaled(column) > FillMaximum(column)
                )
                .ToArray();

            if (held.Length == 0)
            {
                foreach (EffectiveColumn column in scaled)
                {
                    changed |= SetColumnWidth(column, Scaled(column), publish: false);
                }

                break;
            }

            foreach (EffectiveColumn column in held)
            {
                double bound = Math.Clamp(
                    Scaled(column),
                    FillMinimum(column),
                    FillMaximum(column)
                );
                changed |= SetColumnWidth(column, bound, publish: false);
                room -= bound;
                scaled.Remove(column);
            }
        }
        return changed;
    }

    /// <summary>
    /// Scaling starts from fitted widths, so a protected column keeps that width as its floor. A
    /// column with content keeps the default width, or its fit when narrower: when every other
    /// column is protected it takes the whole shortfall, and a name cut to its first letter no
    /// longer tells the rows apart. The columns that then do not fit run past the edge.
    /// </summary>
    private double FillMinimum(EffectiveColumn column)
    {
        if (!column.Column.CanShrink)
        {
            return column.Width;
        }

        if (_emptyColumns.Contains(column))
        {
            return column.Column.MinWidth;
        }

        return column.Clamp(Math.Min(column.Width, Column.DefaultWidth));
    }

    // Scaling starts from fitted widths, so a column that cannot grow keeps that width as its
    // ceiling.
    private static double FillMaximum(EffectiveColumn column) =>
        column.Column.CanGrow ? double.PositiveInfinity : column.Width;

    /// <returns>False when no width changed.</returns>
    private bool FitVisible(bool publish = true, bool reuse = false)
    {
        bool changed = FitEach(
            EffectiveLayout.VisibleColumns.Select(visible => visible.Column),
            reuse
        );

        if (changed && publish)
            EffectiveLayout.Rebuild();
        return changed;
    }

    /// <summary>
    /// Fit each column independently, reading the rows a fit measures once for all of them. The
    /// caller publishes the new widths.
    /// </summary>
    /// <returns>False when no width changed.</returns>
    private bool FitEach(IEnumerable<EffectiveColumn> columns, bool reuse = false)
    {
        List<CellsPanel>? panels = null;
        bool changed = false;

        foreach (EffectiveColumn column in columns)
        {
            if (!CanFitColumn(column))
            {
                continue;
            }

            // Keep the unscaled fit: scaling a width already clamped at MinWidth
            // would change its proportion when the table grows again.
            if (reuse && _fittedWidths.TryGetValue(column, out double fitted))
            {
                changed |= SetColumnWidth(column, fitted, publish: false);
                continue;
            }

            panels ??= RealizedPanels(fitting: true).ToList();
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

    private void WatchVisibility()
    {
        StopWatchingVisibility();
        for (
            DependencyObject? ancestor = this;
            ancestor is not null;
            ancestor = VisualTreeHelper.GetParent(ancestor)
        )
        {
            if (ancestor is UIElement element)
                _visibilityObservers.Add(
                    (
                        element,
                        element.RegisterPropertyChangedCallback(
                            VisibilityProperty,
                            OnFillVisibilityChanged
                        )
                    )
                );
        }
    }

    private void StopWatchingVisibility()
    {
        foreach (var (element, token) in _visibilityObservers)
            element.UnregisterPropertyChangedCallback(VisibilityProperty, token);
        _visibilityObservers.Clear();
    }

    private void OnFillVisibilityChanged(DependencyObject sender, DependencyProperty property) =>
        QueueFill();

    private void OnFillSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (!IsLoaded)
            return;
        var widthChanged = args.NewSize.Width != args.PreviousSize.Width;
        var appeared = args.PreviousSize.Height <= 0 && args.NewSize.Height > 0;
        if (!widthChanged && !appeared)
            return;

        if (_resizeDue is null)
        {
            _resizeDue = DispatcherQueue.CreateTimer();
            _resizeDue.IsRepeating = false;
            _resizeDue.Interval = TimeSpan.FromMilliseconds(150);
            _resizeDue.Tick += (_, _) =>
            {
                if (_detached)
                    return;
                _fittedWidths.Clear();
                FillViewport();
            };
        }

        // Unbounded fitting changes WinUI's cached measure constraint. Reuse
        // that fit until size changes settle, then measure the final viewport.
        if (!_resizeDue.IsRunning)
            _fittedWidths.Clear();
        _resizeDue.Stop();
        _resizeDue.Start();
        QueueFill();
    }

    private void QueueFill()
    {
        if (!IsLoaded)
            return;
        // Coalesce visibility and size changes until rows and the header have
        // their new bounds; fitting from SizeChanged would use the old layout.
        LayoutUpdated -= OnFillLayout;
        LayoutUpdated += OnFillLayout;
    }

    private void OnFillLayout(object? sender, object args) => FillViewport();

    private bool _fillPending;

    /// <summary>
    /// Runs while a fill waits for the content to settle, after a list the person chose or a cut
    /// (section 10). Each one restarts it, so the lists a person passes through quickly and a
    /// burst of updates fill once.
    /// </summary>
    private DispatcherQueueTimer? _fillDelay;

    /// <summary>
    /// The waiting fill is a sort command's, which fills only for a cut it can show
    /// (<see cref="DelayFillAfterSort"/>). A list, a cut or anything else that waits fills.
    /// </summary>
    private bool _fillOnlyIfCut;

    private void DelayFill()
    {
        StartFillDelay(FillWait);
        _fillOnlyIfCut = false;
    }

    /// <summary>
    /// Section 10: a sort command can bring longer values onto the screen, but most new orders
    /// fit, and a fill in the layout that shows the order made each click wait for it: about
    /// 200 ms of a 500 ms click with 79 torrents on 17 December 2026. So the table waits until
    /// the person has stopped sorting for a second, then fills only when a row it fits cuts a
    /// value off in a column the fill can widen. A run of clicks fills at most once.
    /// </summary>
    private void DelayFillAfterSort()
    {
        bool fillWaits = _fillDelay?.IsRunning == true && !_fillOnlyIfCut;
        StartFillDelay(TimeSpan.FromSeconds(1));
        _fillOnlyIfCut = !fillWaits;
    }

    /// <summary>How long a fill waits after the change that asks for it, unless a sort asked.</summary>
    private static readonly TimeSpan FillWait = TimeSpan.FromMilliseconds(300);

    private void StartFillDelay(TimeSpan interval)
    {
        if (_fillDelay is null)
        {
            _fillDelay = DispatcherQueue.CreateTimer();
            _fillDelay.IsRepeating = false;
            _fillDelay.Tick += (_, _) => OnFillDue();
        }

        _fillDelay.Stop();
        _fillDelay.Interval = interval;
        _fillDelay.Start();
    }

    /// <summary>
    /// The wait ended. A preparation in flight may bring the next list, and a fill now would run
    /// in the layout that shows it, which is the cost the wait avoids; a header gesture holds the
    /// geometry it read at the press. Either one waits the same wait again. An empty list is not
    /// filled: the fit would find only the headers and move the columns under the empty-list
    /// text, so the next list the person stays on fills instead.
    /// </summary>
    private void OnFillDue()
    {
        if (_preparingView || _headerStrip?.HasGesture == true)
        {
            StartFillDelay(_fillDelay?.Interval ?? FillWait);
            return;
        }

        if (View.Count == 0)
        {
            return;
        }

        if (_fillOnlyIfCut && !ShowsCutAFillCanShow())
        {
            return;
        }

        FillViewport();
    }

    private bool ShowsCutAFillCanShow()
    {
        foreach (CellsPanel panel in RealizedPanels(fitting: true))
        {
            if (panel.ShowsCut(FillCanShowCut))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The person set a width since the last fill: a resize or a reset. A cut then fills
    /// nothing, because the fill would undo that width; the next fill of another kind ends it.
    /// </summary>
    private bool _personSized;

    /// <summary>
    /// Section 10: a cell of <paramref name="panel"/>'s row started to cut off a longer value in
    /// this column. It fills after the delay when the row is one a fit measures and a fill can
    /// show the value.
    /// </summary>
    internal void FillAfterCut(CellsPanel panel, Column column)
    {
        if (FillCanShowCut(column) && RealizedPanels(fitting: true).Contains(panel))
        {
            DelayFill();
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
        IsAutomaticFillEnabled
        && !_personSized
        && EffectiveLayout.Find(column) is EffectiveColumn effective
        && (
            !_fittedWidths.TryGetValue(effective, out double fitted)
            || _emptyColumns.Contains(effective)
            // Half a DIP absorbs the floating-point error of the fill's scaling.
            || effective.Width + 0.5 >= fitted
        );

    /// <summary>
    /// Section 10: the width the person dragged a column to. A fill still waiting would undo it,
    /// so the wait ends.
    /// </summary>
    internal void ResizeColumn(EffectiveColumn column, double width)
    {
        if (SetColumnWidth(column, width))
        {
            _fillDelay?.Stop();
            _personSized = true;
            RaiseLayoutChanged(LayoutChange.Resize);
        }
    }

    /// <summary>
    /// The last automatic fill ran while the view had no rows, so it fitted the headers alone and
    /// the first rows to arrive fill again (section 10).
    /// </summary>
    private bool _filledEmpty;

    /// <summary>
    /// The fill now waiting in the next layout repeats one that measured too few rows, so it does
    /// not repeat itself (section 10).
    /// </summary>
    private bool _fillRepeats;

    /// <summary>
    /// Whether the fill that just ran measured fewer rows than the table has room for. A fill
    /// measures only the rows drawn at that moment, and one that ran before the list drew the
    /// view's rows fitted the headers and a few rows alone. Room is counted in whole rows of the
    /// tallest row measured, so a fill that measured every row on screen missed none.
    /// </summary>
    private bool MeasuredTooFewRows()
    {
        // A rows area with no height draws no row, so nothing more would be measured.
        if (_surface is not { ActualHeight: > 0 } surface)
            return false;
        int measured = 0;
        double rowHeight = 0;
        foreach (CellsPanel panel in RealizedPanels(fitting: true))
        {
            if (ReferenceEquals(panel, _headerStrip?.Panel))
                continue;
            measured++;
            // The row's own container, because the list's ContainerFromItem answers from the
            // instance it recorded, which a publish replaces (see RebindRows).
            DependencyObject? row = panel;
            while (row is not null and not Microsoft.UI.Xaml.Controls.Primitives.SelectorItem)
                row = VisualTreeHelper.GetParent(row);
            if (row is Microsoft.UI.Xaml.Controls.Primitives.SelectorItem container)
                rowHeight = Math.Max(rowHeight, container.ActualHeight);
        }

        if (measured == 0)
            return true;
        if (rowHeight <= 0)
            return false;
        int room = (int)Math.Floor(surface.ActualHeight / rowHeight);
        return measured < Math.Min(View.Count, room);
    }

    /// <summary>
    /// Section 10: the table fills its width by itself at the times that section lists. It is
    /// saved with the layout, and the header menu switches it.
    /// </summary>
    internal bool IsAutomaticFillEnabled { get; private set; } = true;

    /// <summary>
    /// Section 12's Auto fit. Switching it on fills at once, because the person who asked for
    /// fitted columns is looking at them.
    /// </summary>
    internal void ToggleAutomaticFill()
    {
        IsAutomaticFillEnabled = !IsAutomaticFillEnabled;
        if (IsAutomaticFillEnabled)
        {
            FillViewport();
        }

        RaiseLayoutChanged(LayoutChange.AutomaticFill);
    }

    private void FillViewport()
    {
        // Whatever this call does also serves the list or the cut a waiting fill was for: it fills
        // now, queues a fill for the layout after the preparation, or finds the table hidden,
        // unloaded or switched off, where showing it or switching it on fills.
        _fillDelay?.Stop();
        LayoutUpdated -= OnFillLayout;
        if (!IsAutomaticFillEnabled)
        {
            return;
        }

        if (_preparingView)
        {
            _fillPending = true;
            return;
        }
        if (
            !_schemaCaptured
            || !IsLoaded
            || ActualHeight <= 0
            || _headerStrip is not { ActualWidth: > 0 }
        )
        {
            return;
        }

        // A collapsed ancestor can leave nonzero bounds from an earlier layout.
        for (
            DependencyObject? ancestor = this;
            ancestor is not null;
            ancestor = VisualTreeHelper.GetParent(ancestor)
        )
        {
            if (ancestor is UIElement { Visibility: Visibility.Collapsed })
                return;
        }

        // Automatic fills do not save layout: widths belong to this instance.
        FitWidth(notify: false);
        _filledEmpty = View.Count == 0;
        // The list draws the rows it holds over the next layouts, so a fill that ran first
        // measured the headers and a few rows alone; once is enough for the list to draw them.
        bool repeat = !_filledEmpty && !_fillRepeats && MeasuredTooFewRows();
        _fillRepeats = repeat;
        if (repeat)
        {
            QueueFill();
            InvalidateMeasure();
        }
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
        IsAutomaticFillEnabled = true;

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
        _fillDelay?.Stop();
        _personSized = true;

        // SetOrder republishes the layout, which re-realizes each header cell and so clears the
        // sort glyph of the column that had one.
        EffectiveLayout.SetOrder(_baselineOrder);

        if (sorted)
        {
            RebuildView();
        }

        RaiseLayoutChanged(LayoutChange.Reset);
    }

    /// <summary>Section 12: a fit is offered for a visible column the host allows to be resized.</summary>
    internal bool CanFitColumn(EffectiveColumn column) =>
        column.IsVisible && column.Column.CanResize;

    internal bool CanFitColumns =>
        EffectiveLayout.VisibleColumns.Any(visible => CanFitColumn(visible.Column));

    /// <summary>Batch sizing defers publication until all final widths are set.</summary>
    /// <returns>False when the clamped width is already the effective width.</returns>
    internal bool SetColumnWidth(EffectiveColumn column, double width, bool publish = true)
    {
        double clamped = column.Clamp(width);
        if (clamped == column.Width)
        {
            return false;
        }

        column.WidthOverride = clamped;
        if (publish)
            EffectiveLayout.Rebuild();
        return true;
    }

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

        EffectiveLayout.Rebuild();
        if (sortCleared)
        {
            RebuildView();
        }

        RaiseLayoutChanged(LayoutChange.Visibility);
    }

    /// <summary>
    /// Section 11's one placement rule, shared by the header drag and the menu's move commands.
    /// <paramref name="boundary"/> is counted among the visible columns with this one taken out:
    /// 0 is before the first, the count is after the last, and the column's own visible index puts
    /// it back where it was. Every other column, hidden ones included, keeps its relative order.
    /// </summary>
    /// <returns>False when the placement leaves the order as it is.</returns>
    internal bool MoveColumnTo(EffectiveColumn column, int boundary, FocusState? focus)
    {
        int index = EffectiveLayout.IndexOfVisible(column);
        if (index < 0 || column.IsHierarchy)
        {
            return false;
        }

        boundary = Math.Clamp(
            boundary,
            _hierarchy is null ? 0 : 1,
            EffectiveLayout.VisibleColumns.Count - 1
        );
        if (boundary == index)
        {
            return false;
        }

        List<EffectiveColumn> order = new(EffectiveLayout.Order);
        order.Remove(column);
        order.Insert(InsertionPoint(order, boundary), column);

        // Section 19: the move has to read as movement. Where every cell is rendered now is the
        // only thing the animation needs; everything after this is an ordinary layout change.
        Dictionary<Column, double> before = Motion.CaptureOffsets(EffectiveLayout);

        EffectiveLayout.SetOrder(order);
        Motion.SlideFrom(this, before);
        FocusHeaderOf(column, focus);
        RaiseLayoutChanged(LayoutChange.Move);
        return true;
    }

    /// <summary>
    /// Section 12's Move left and Move right, by the same rule as a drag. They move no focus: the
    /// menu they are invoked from stays open across the move and holds focus while it is open, and
    /// it returns focus to the header it was opened on when it closes, with the state the request
    /// arrived in. Asking for focus here put a focus visual on a header behind an open menu, and
    /// put it there for a mouse click, which draws a focus visual nowhere else in the table.
    /// </summary>
    internal bool MoveColumnBy(EffectiveColumn column, int step) =>
        MoveColumnTo(column, EffectiveLayout.IndexOfVisible(column) + step, focus: null);

    /// <summary>A move is offered while there is a neighbouring visible place to move into.</summary>
    internal bool CanMoveColumnBy(EffectiveColumn column, int step)
    {
        int index = EffectiveLayout.IndexOfVisible(column);
        return !column.IsHierarchy
            && index >= 0
            && Math.Clamp(
                index + step,
                _hierarchy is null ? 0 : 1,
                EffectiveLayout.VisibleColumns.Count - 1
            ) != index;
    }

    /// <summary>
    /// The step in visible order toward the screen's left. XAML mirrors a right-to-left table, so
    /// there the screen's left is the next column.
    /// </summary>
    internal int LeftStep => FlowDirection == FlowDirection.RightToLeft ? 1 : -1;

    /// <summary>
    /// Section 11: the moved header keeps focus, with the state the move arrived in. Null is a move
    /// that leaves focus where it is, which is what a menu command wants: the menu holds focus for
    /// as long as it is open and restores it itself.
    /// </summary>
    /// <remarks>
    /// This asked for Programmatic on the belief that it draws no ring. It does: the platform draws
    /// its focus visual for Keyboard and for Programmatic, and suppresses it only for Pointer. So a
    /// header drag left a focus ring behind on the moved header.
    /// </remarks>
    private void FocusHeaderOf(EffectiveColumn column, FocusState? focus)
    {
        if (focus is null)
        {
            return;
        }

        int index = EffectiveLayout.IndexOfVisible(column);
        if (
            _headerStrip?.Panel is Panel header
            && index < header.Children.Count
            && header.Children[index] is Control cell
        )
        {
            cell.Focus(focus.Value);
        }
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
            // A realized panel is already synced to the current visible columns: a column-set
            // change reconciles every attached panel's cells synchronously, and CellsPanel's
            // measure and arrange throw if the counts ever disagree. This guard is defensive, not
            // load-bearing — index is already within panel.Children.Count here.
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
        _fittedWidths[column] = column.Clamp(widest);
        if (filled)
            _emptyColumns.Remove(column);
        else
            _emptyColumns.Add(column);
        return SetColumnWidth(column, widest, publish: false);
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
    /// <summary>
    /// Fitting includes only visible rows and one cached row above and below,
    /// so longer values farther off-screen do not take space from visible values.
    /// Column motion uses the whole cache to animate rows entering the viewport.
    /// </summary>
    /// <remarks>
    /// The panel's cache range, not its <c>Children</c>: a container left over from before a scroll
    /// stays in <c>Children</c>, still holding the content of the row it last showed. Measuring one
    /// would fit the column to a row the current visual layout does not contain. For the same
    /// reason a fit leaves out a row below the screen whose cells still show the old list's row
    /// while it waits for a different list's (<see cref="QueueRebind"/>). The check reads the
    /// cells' row, not the container's: the container can already hold the new row while its
    /// cells still show the old one.
    /// </remarks>
    internal IEnumerable<CellsPanel> RealizedPanels(bool fitting = false)
    {
        if (_headerStrip?.Panel is CellsPanel header)
        {
            yield return header;
        }

        if (_surface?.ItemsPanelRoot is not ItemsStackPanel rows)
        {
            yield break;
        }

        int first = rows.FirstCacheIndex;
        int last = rows.LastCacheIndex;
        if (first < 0 || last < first)
        {
            yield break;
        }

        if (fitting)
        {
            if (rows.FirstVisibleIndex < 0 || rows.LastVisibleIndex < rows.FirstVisibleIndex)
                yield break;

            first = Math.Max(first, rows.FirstVisibleIndex - 1);
            last = Math.Min(last, rows.LastVisibleIndex + 1);
        }

        for (int index = first; index <= last; index++)
        {
            if (
                _surface.ContainerFromIndex(index) is DependencyObject container
                && FindDescendant<CellsPanel>(container) is CellsPanel panel
                && (
                    !fitting
                    || (index < View.Count && ReferenceEquals(Body.Placement.RowOf(panel.DataContext), View[index]))
                )
            )
            {
                yield return panel;
            }
        }
    }
}
