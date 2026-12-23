using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Syno.TableView;

/// <summary>
/// Automatic fill: when the table fits its columns to its width by itself (contract section 10).
/// It hears what happens to the table and decides whether to fill now, after the next layout,
/// after a wait, or not at all. The widths a fill sets are the table's
/// (<see cref="Table.FillWidth"/>).
/// </summary>
internal sealed class Fill
{
    /// <summary>
    /// How long a fill waits after a list the person chose or a cut, so the lists a person passes
    /// through quickly and a burst of updates fill once.
    /// </summary>
    private static readonly TimeSpan ContentWait = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// How long it waits after a sort command. Most new orders fit, and a fill in the layout that
    /// shows the order makes each click wait for it: about 200 ms of a 500 ms click with 79 rows.
    /// So it runs once the person has stopped sorting.
    /// </summary>
    private static readonly TimeSpan SortWait = TimeSpan.FromSeconds(1);

    private readonly Table _table;
    private readonly DispatcherQueueTimer _wait;

    /// <summary>
    /// Runs while the table's size changes. Fitting without a bound changes WinUI's cached measure
    /// constraint, so fills reuse the first fit until the size settles, then measure once more.
    /// </summary>
    private readonly DispatcherQueueTimer _resizing;

    /// <summary>The table and its ancestors, whose visibility decides whether it is on screen.</summary>
    private readonly List<(UIElement Element, long Token)> _path = [];

    /// <summary>
    /// The waiting fill is a sort command's, which fills only for a cut it can show. A list, a cut
    /// or anything else that waits fills.
    /// </summary>
    private bool _onlyIfCut;

    /// <summary>A fill came while a preparation ran, so it runs in the layout that shows its rows.</summary>
    private bool _afterPreparation;

    /// <summary>
    /// The last fill ran while the view had no rows, so it fitted the headers alone and the first
    /// rows to arrive fill again.
    /// </summary>
    private bool _foundNoRows;

    /// <summary>The queued fill repeats one that measured too few rows, so it does not repeat itself.</summary>
    private bool _repeats;

    /// <summary>
    /// The person set a width since the last fill: a resize or a reset. A cut then fills nothing,
    /// because the fill would undo that width; the next fill of another kind ends it.
    /// </summary>
    private bool _personSized;

    internal Fill(Table table)
    {
        _table = table;
        _wait = table.DispatcherQueue.CreateTimer();
        _wait.IsRepeating = false;
        _wait.Tick += (_, _) => OnWaited();
        _resizing = table.DispatcherQueue.CreateTimer();
        _resizing.IsRepeating = false;
        _resizing.Interval = TimeSpan.FromMilliseconds(150);
        _resizing.Tick += (_, _) =>
        {
            _table.ForgetFits();
            Now();
        };
    }

    /// <summary>Saved with the layout; the header menu switches it.</summary>
    internal bool IsEnabled { get; set; } = true;

    /// <summary>A value that starts to be cut off may ask for a fill.</summary>
    internal bool ServesCuts => IsEnabled && !_personSized;

    // ------------------------------------------------------------------ what happens to the table

    internal void Load()
    {
        ForgetPath();
        for (DependencyObject? node = _table; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is UIElement element)
            {
                _path.Add((element, element.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, OnVisibilityChanged)));
            }
        }

        Queue();
    }

    internal void Unload()
    {
        ForgetPath();
        _table.LayoutUpdated -= OnLayout;
        _resizing.Stop();
        _wait.Stop();
    }

    internal void OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        bool widthChanged = args.NewSize.Width != args.PreviousSize.Width;
        bool appeared = args.PreviousSize.Height <= 0 && args.NewSize.Height > 0;
        if (!_table.IsLoaded || (!widthChanged && !appeared))
        {
            return;
        }

        if (!_resizing.IsRunning)
        {
            _table.ForgetFits();
        }

        _resizing.Stop();
        _resizing.Start();
        Queue();
    }

    /// <summary>
    /// An update has shown its rows. The first rows after a fill that found none replace what the
    /// screen shows, so a fill then moves nothing the person did not already change. A list the
    /// person chose replaces the screen too, but fills only once the person stays on it, because
    /// each fill costs time.
    /// </summary>
    /// <param name="chosen">The person chose the list (<see cref="Table.Withdraw"/>).</param>
    /// <param name="sorted">The update carried a sort command.</param>
    internal void RowsShown(bool chosen, bool sorted)
    {
        if (chosen)
        {
            Wait(ContentWait, onlyIfCut: false);
        }
        else if (_foundNoRows && _table.View.Count > 0)
        {
            _foundNoRows = false;
            Now();
        }
        else if (sorted)
        {
            Wait(SortWait, onlyIfCut: true);
        }
    }

    /// <summary>A value on screen started to be cut off in a column a fill can widen.</summary>
    internal void ValueCut() => Wait(ContentWait, onlyIfCut: false);

    /// <summary>The person set a width, which a fill still waiting would undo.</summary>
    internal void PersonSized()
    {
        _wait.Stop();
        _personSized = true;
    }

    /// <summary>The person left the rows a waiting fill was for.</summary>
    internal void Withdraw() => _wait.Stop();

    /// <summary>The columns fill the width, by the person's command or by themselves.</summary>
    internal void Filled() => _personSized = false;

    internal void PreparationEnded()
    {
        if (_afterPreparation)
        {
            _afterPreparation = false;
            QueueLayout();
        }
    }

    // ------------------------------------------------------------------ when to fill

    /// <summary>
    /// Fill after the next layout. Visibility and size changes of one turn meet there, and the rows
    /// and the header have their new bounds.
    /// </summary>
    internal void Queue()
    {
        if (_table.IsLoaded)
        {
            _table.LayoutUpdated -= OnLayout;
            _table.LayoutUpdated += OnLayout;
        }
    }

    /// <summary>Fill after a layout that nothing else may ask for.</summary>
    private void QueueLayout()
    {
        Queue();
        _table.InvalidateMeasure();
    }

    /// <summary>
    /// Fill now, or in the layout after a running preparation. This also serves whatever a waiting
    /// fill was for: a table that is hidden, unloaded or switched off fills when that ends.
    /// </summary>
    internal void Now()
    {
        _wait.Stop();
        _table.LayoutUpdated -= OnLayout;
        if (!IsEnabled || !_table.IsLoaded)
        {
            return;
        }

        if (_table.IsPreparing)
        {
            _afterPreparation = true;
            return;
        }

        // A collapsed ancestor can leave the table nonzero bounds from an earlier layout.
        if (!_table.CanFill || _path.Any(step => step.Element.Visibility == Visibility.Collapsed))
        {
            return;
        }

        // It reports no layout change: automatic widths belong to this table, not to a saved layout.
        bool reuse = _resizing.IsRunning;
        _table.FillWidth(reuse);
        _foundNoRows = _table.View.Count == 0;
        // The list draws the rows it holds over the next layouts, so a fill that ran first measured
        // the headers and a few rows alone; once is enough for the list to draw them. While the size
        // changes a repeat would measure nothing, and the fill that ends the change measures again.
        _repeats = !reuse && !_foundNoRows && !_repeats && _table.MeasuredTooFewRows();
        if (_repeats)
        {
            QueueLayout();
        }
    }

    /// <summary>Fill after a wait, which each later change starts again.</summary>
    private void Wait(TimeSpan interval, bool onlyIfCut)
    {
        // A sort command does not take back a fill that already waits for another reason.
        _onlyIfCut = onlyIfCut && (_onlyIfCut || !_wait.IsRunning);
        _wait.Stop();
        _wait.Interval = interval;
        _wait.Start();
    }

    /// <summary>
    /// The wait ended. A preparation in flight may bring the next list, and a fill now would run
    /// in the layout that shows it, which is the cost the wait avoids; a header gesture holds the
    /// geometry it read at the press. Either one waits again. An empty list is not filled: the fit
    /// would find only the headers and move the columns under the empty-list text.
    /// </summary>
    private void OnWaited()
    {
        if (_table.IsPreparing || _table.HasHeaderGesture)
        {
            _wait.Stop();
            _wait.Start();
        }
        else if (_table.View.Count > 0 && (!_onlyIfCut || _table.ShowsCut()))
        {
            Now();
        }
    }

    private void OnLayout(object? sender, object args) => Now();

    private void OnVisibilityChanged(DependencyObject sender, DependencyProperty property) => Queue();

    private void ForgetPath()
    {
        foreach ((UIElement element, long token) in _path)
        {
            element.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, token);
        }

        _path.Clear();
    }
}
