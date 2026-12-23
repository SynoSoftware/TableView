using System.Collections;
using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace Syno.TableView;

/// <summary>
/// A generic table surface: one vertical scrolling owner and one effective column layout shared
/// by the header strip and every realized row. Columns past the right edge are cut off; the table
/// never scrolls sideways.
/// </summary>
public sealed partial class Table : Control
{
    protected override AutomationPeer OnCreateAutomationPeer() =>
        new FrameworkElementAutomationPeer(this);

    private const string HeaderStripPartName = "PART_HeaderStrip";
    private const string SurfacePartName = "PART_Surface";
    private const string PlaceholderPartName = "PART_Placeholder";
    private const string MarqueeOverlayPartName = "PART_MarqueeOverlay";

    /// <summary>What makes two items one row: the key <see cref="Schema{TRow}"/> names, or the reference.</summary>
    internal ItemIdentity Identity { get; } = new();

    private readonly Body.Source _source;
    private readonly Body.View _view;
    private readonly List<EffectiveColumn> _baselineOrder = new();
    private readonly SelectionState _selection;

    private Header.Strip? _headerStrip;
    private Body.Surface? _surface;
    private ContentPresenter? _placeholderPresenter;
    private FrameworkElement? _marqueeOverlay;

    private bool _schemaCaptured;
    private double? _pendingScroll;

    public Table()
    {
        DefaultStyleKey = typeof(Table);
        _selection = new SelectionState(Identity, IndexInView, IsInteractive);
        _view = new Body.View(_selection.IsSelected, () => _selection.Items.Select(IndexInView));
        _released = new Dictionary<object, (bool Present, long Named)>(Identity);
        _source = new Body.Source(DispatcherQueue);
        _source.SnapshotChanged += OnSnapshotChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        _fill = new Fill(this);
        SizeChanged += _fill.OnSizeChanged;
    }

    /// <summary>
    /// Set while the table is out of the tree, so a settle that is already on the queue does not
    /// rebuild against template parts that have gone. Stopping the timer is not enough on its own:
    /// stopping it does not recall a tick the dispatcher has already picked up.
    /// </summary>
    private bool _detached;

    /// <summary>
    /// Raised once after each completed effective sort, column move, resize, fit, visibility,
    /// reset, or switch of automatic fill, carrying which of those it was. Never raised by initial
    /// setup, automatic fills, or restoring <see cref="Layout"/>. In external sort mode it reports
    /// the requested criterion; publishing its ordered rows belongs to the host. A host reads
    /// <see cref="Layout"/> for the snapshot.
    /// </summary>
    public event EventHandler<LayoutChange>? LayoutChanged;

    /// <summary>The effective layout read by the header panel and every realized row panel.</summary>
    internal EffectiveLayout EffectiveLayout { get; } = new();

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        DetachTemplateParts();

        _headerStrip = GetTemplateChild(HeaderStripPartName) as Header.Strip;
        _surface = GetTemplateChild(SurfacePartName) as Body.Surface;
        _placeholderPresenter = GetTemplateChild(PlaceholderPartName) as ContentPresenter;
        _marqueeOverlay = GetTemplateChild(MarqueeOverlayPartName) as FrameworkElement;

        if (_headerStrip is not null)
        {
            _headerStrip.Attach(this);
            _headerStrip.SizeChanged += _fill.OnSizeChanged;
            _fill.Queue();
        }

        if (_surface is not null)
        {
            _surface.ItemsSource = _view;
            _surface.ContainerContentChanging += OnRowsRealizing;
            _surface.SizeChanged += OnRowsResized;
            _surface.GotFocus += OnRowsFocus;
            _surface.LostFocus += OnRowsFocus;
        }

        AttachInput();

        UpdatePlaceholder();
    }

    private void DetachTemplateParts()
    {
        DetachInput();

        if (_headerStrip is not null)
            _headerStrip.SizeChanged -= _fill.OnSizeChanged;
        if (_surface is not null)
        {
            _surface.ContainerContentChanging -= OnRowsRealizing;
            _surface.SizeChanged -= OnRowsResized;
            _surface.GotFocus -= OnRowsFocus;
            _surface.LostFocus -= OnRowsFocus;
        }

        _realized = null;

        // A settle waiting to fire would rebuild a view whose template parts have just been taken
        // away, and would hold this table alive to do it.
        StopSettling();
    }

    /// <summary>Suspend external notifications and visual work while retaining logical state.</summary>
    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // WinUI queues Unloaded and can deliver it while the table is still in
        // the tree, as ContentDialog does to its content
        // (microsoft/microsoft-ui-xaml#8402). A table still in the tree keeps
        // its rows.
        if (IsLoaded)
        {
            return;
        }

        CancelPreparation();
        Supersede();
        _viewReady?.TrySetCanceled();
        _detached = true;
        QueueRealized();
        _fill.Unload();

        // A table taken out of the tree sees no exit, and nothing points at rows it no longer shows.
        _pointerOver = false;
        _pointedRow = null;
        _menuRow = null;
        _scrolling = false;
        _ownScroll = false;
        _hierarchy?.Suspend();
        _source.Suspend();
        if (_surface is not null)
            _surface.ItemsSource = null;
        _realized = null;
        foreach (Column column in Columns)
            column.TextChanged -= OnColumnTextChanged;
        StopSettling();
        if (!CancelCommittedGesture())
        {
            CancelGesture();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _fill.Load();
        // The child collections the hierarchy follows report themselves; plain ones change only
        // through a refresh or new roots, which the table kept while it was away.
        _hierarchy?.Resume();
        _source.Resume();
        _detached = false;
        if (_surface is not null)
            _surface.ItemsSource = _view;
        foreach (Column column in Columns)
        {
            column.TextChanged -= OnColumnTextChanged;
            column.TextChanged += OnColumnTextChanged;
        }
        RefreshText();

        if (_schemaCaptured)
        {
            RebuildView();
            return;
        }

        CaptureSchema();
    }

    // ---------------------------------------------------------------- schema

    private object? _schema;
    private Type? _rowType;

    /// <summary>
    /// State the row type once, and hand over the identity selector, the interaction predicate and
    /// every column's sort key with it. Setup-only, like <see cref="Columns"/>: the table captures
    /// the schema at its first <c>Loaded</c> and asking for one afterwards is a configuration error.
    /// </summary>
    public Schema<TRow> Schema<TRow>()
        where TRow : class
    {
        RequireSetup();
        if (_schema is Schema<TRow> existing)
            return existing;
        if (_schema is not null)
            throw ConfigurationError("A table has one schema row type.");
        _rowType = typeof(TRow);
        Schema<TRow> schema = new(this);
        _schema = schema;
        return schema;
    }

    internal void RequireSetup()
    {
        if (_schemaCaptured)
            throw ConfigurationError("The schema is fixed at first Loaded.");
    }

    /// <summary>
    /// Which items the user may act on, from <see cref="Schema{TRow}"/>. Null means all of them.
    /// The predicate is fixed; what it answers for an item need not be, and the table does not
    /// watch for that. Section 5.3's rule covers it: after a change to anything the predicate
    /// reads, the host calls <see cref="RefreshView"/> once, and the rows re-read their
    /// interactivity and the cursor that shows it there.
    /// </summary>
    internal Func<object, bool>? CanInteract { get; set; }

    /// <summary>
    /// Capture the setup-only schema exactly once, validate it, and resolve the first effective
    /// layout — including a layout state the host applied before load.
    /// </summary>
    private void CaptureSchema()
    {
        ValidateColumns();

        _baselineOrder.Clear();
        foreach (Column column in Columns)
        {
            column.Capture();
            _baselineOrder.Add(new EffectiveColumn(column, IsHierarchyColumn(column)));
        }

        _schemaCaptured = true;
        Columns.CollectionChanged += OnColumnsMutatedAfterCapture;

        // A hierarchy keeps its rows in its tree instead (Table/Hierarchy.cs).
        if (_hierarchy is null)
            _slots = new Body.Slots(Identity, _view.Rows);
        else
            _hierarchy.Requests.SetRoots(_source.Snapshot);

        EffectiveLayout.SetOrder(_baselineOrder);
        if (_hierarchy is not null)
        {
            _baselineOrder.Clear();
            _baselineOrder.AddRange(EffectiveLayout.Order);
        }

        if (_pendingLayout is not null)
        {
            ColumnLayout pending = _pendingLayout;
            _pendingLayout = null;
            ApplyLayoutCore(pending);
        }

        if (_hasPendingSort)
        {
            if (_pendingSort is Sort requested && !Enum.IsDefined(requested.Direction))
                throw ConfigurationError("The initial sort direction is invalid.");
            _sortColumn = _pendingSort is Sort sort ? RequireSortable(sort.Column) : null;
            _sortDirection = _pendingSort?.Direction ?? SortDirection.Ascending;
            _pendingSort = null;
            _hasPendingSort = false;
        }

        // The first order is not a sort command, but the tree sorts only when it is asked.
        if (_hierarchy is not null && SortsLocally)
            SortTree();
        RebuildView();
    }

    private void ValidateColumns()
    {
        if (_hierarchy is not null && !Columns.Contains(_hierarchy.Column))
            throw ConfigurationError("The hierarchy column must belong to this table.");
        HashSet<string> ids = new(StringComparer.Ordinal);
        bool anyVisible = false;

        foreach (Column column in Columns)
        {
            if (column is null)
            {
                throw ConfigurationError("Columns contains a null entry.");
            }

            // Id is optional: a table whose layout is never saved needs no persistence keys. What
            // is not optional is that a supplied one identifies exactly one column.
            if (column.Id is string id)
            {
                if (id.Length == 0)
                {
                    throw ConfigurationError("A column Id must be non-empty, or absent.");
                }

                if (!ids.Add(id))
                {
                    throw ConfigurationError($"Duplicate column Id '{id}'.");
                }
            }

            if (string.IsNullOrEmpty(column.DisplayName))
            {
                throw ConfigurationError(
                    $"Column '{Describe(column)}' needs a non-empty DisplayName."
                );
            }

            if (!double.IsFinite(column.Width) || column.Width <= 0)
            {
                throw ConfigurationError(
                    $"Column '{Describe(column)}' needs a finite Width greater than zero."
                );
            }

            if (!double.IsFinite(column.MinWidth) || column.MinWidth < 0)
            {
                throw ConfigurationError(
                    $"Column '{Describe(column)}' needs a finite, non-negative MinWidth."
                );
            }

            if (column.IsVisible || IsHierarchyColumn(column))
            {
                anyVisible = true;
            }
        }

        // A table declaring no columns has no visible column either, so it belongs here rather than
        // in an exemption: nothing can add one afterwards, because the schema is captured now.
        if (!anyVisible)
        {
            throw ConfigurationError("At least one column must be visible by default.");
        }

        if (_order is not null && !Columns.Contains(_order.Column))
            throw ConfigurationError("The order column must belong to this table.");
    }

    private void OnColumnsMutatedAfterCapture(object? sender, NotifyCollectionChangedEventArgs e) =>
        throw ConfigurationError(
            "Columns is setup-only. Adding, removing, or replacing a column after the first "
                + "Loaded is a configuration error."
        );

    private static InvalidOperationException ConfigurationError(string message) => new(message);

    /// <summary>How a configuration error names a column, whose Id may be absent.</summary>
    private static string Describe(Column column) => column.Id ?? column.DisplayName;

    // ---------------------------------------------------------------- source

    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource),
        typeof(IEnumerable),
        typeof(Table),
        new PropertyMetadata(null, OnItemsSourceChanged)
    );

    /// <summary>The host's already filtered projection. The table never filters it further.</summary>
    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    private static void OnItemsSourceChanged(
        DependencyObject d,
        DependencyPropertyChangedEventArgs e
    ) => ((Table)d).SetItemsSource(e.NewValue as IEnumerable);

    private void SetItemsSource(IEnumerable? source)
    {
        // Only the host's set is the person's change. A hierarchy table that loads again raises
        // the snapshot it already shows.
        if (_personChange == PersonChange.Expected)
        {
            _personChange = PersonChange.Pending;
        }

        _source.Set(source);
    }

    private void OnSnapshotChanged(object? sender, EventArgs e)
    {
        _hierarchy?.Requests.SetRoots(_source.Snapshot);
        RebuildView();
    }

    /// <summary>Where the person's change stands after <see cref="Withdraw"/>.</summary>
    private PersonChange _personChange;

    /// <summary>The source snapshot the view shows, which <see cref="Withdraw"/> goes back to.</summary>
    private object[] _shownSource = [];

    /// <summary>
    /// Drop the source the table has accepted and not yet shown, because the person changed what
    /// the table is to show, such as another torrent. The rows on screen stay. The next new
    /// <see cref="ItemsSource"/> value is the person's change: it applies whole, even with the
    /// pointer over the rows, as a change named by <see cref="Release"/> does. It is a different
    /// list, shown at once from its first row without animation, even when it shares rows with the
    /// shown one (section 5.3). While automatic fill is on, the table fills for it once it has
    /// stayed on screen (section 10).
    /// </summary>
    /// <remarks>
    /// Until then the table no longer follows the withdrawn source's collection notifications, and
    /// <see cref="ItemsSource"/> still returns it. Setting that instance again is not a change, as
    /// for any dependency property, so the host supplies a new instance, even of the same rows.
    /// Each call can move the table to its first row, so a host calls it only for a list the
    /// person chose, never for rows that join or leave by themselves.
    /// </remarks>
    public void Withdraw()
    {
        _personChange = PersonChange.Expected;
        _source.Withdraw(_shownSource);
        _fill.Withdraw();
        if (_hierarchy is not null)
        {
            _hierarchy.Requests.WithdrawRoots();
        }
        else if (_preparingView)
        {
            Supersede();
        }
    }

    // -------------------------------------------------------- scroll offset

    /// <summary>How far the rows are scrolled, in DIPs.</summary>
    public double VerticalOffset => _pendingScroll ?? InnerScrollViewer()?.VerticalOffset ?? 0;

    /// <summary>
    /// Scroll the rows to the given offset in DIPs, clamped to the scrollable range, without
    /// changing selection or keyboard focus. A non-finite offset makes the call do nothing.
    /// </summary>
    /// <remarks>
    /// The rows are laid out first, so an offset into rows the host has only just supplied is not
    /// clamped to the shorter extent of the rows before them. Called before the table has loaded,
    /// the offset is held and applied when it loads.
    /// </remarks>
    public void ScrollTo(double verticalOffset)
    {
        if (!double.IsFinite(verticalOffset))
        {
            return;
        }

        _pendingScroll = verticalOffset;
        ApplyPendingScroll();
    }

    private void ApplyPendingScroll()
    {
        if (_pendingScroll is not double offset || !_schemaCaptured || _preparingView || _detached || _surface is null)
        {
            return;
        }

        // The offset can lie in rows the list has not been told of yet.
        CatchUp(long.MaxValue);
        _surface.UpdateLayout();
        if (InnerScrollViewer() is not ScrollViewer scroller)
        {
            return;
        }

        _pendingScroll = null;
        scroller.ChangeView(null, offset, null, disableAnimation: true);
    }
}
