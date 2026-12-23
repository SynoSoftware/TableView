using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace Syno.TableView.Body;

/// <summary>
/// Section 14's rectangle while it runs: the overlay it drives, the rows it covers, and the
/// auto-scroll at the viewport edges. It decides coverage only; what coverage means for the
/// selection is the table's, because only the table knows the modifier and the mode.
/// </summary>
/// <remarks>
/// Coverage is reported as view indices, not items. Containers come and go under a gesture that
/// auto-scrolls, so what is measurable changes; an index does not, and a row that has scrolled out
/// keeps the membership it had. The gesture also runs on through a source update: the rectangle
/// covers a band of the viewport, and the table asks again which rows stand in that band.
/// </remarks>
internal sealed class Marquee
{
    /// <summary>How close to an edge the pointer must be for auto-scroll to run.</summary>
    private const double AutoScrollBandDips = 24;

    /// <summary>Vertical dips per tick at the very edge, scaled down across the band.</summary>
    private const double AutoScrollStepDips = 24;

    private readonly ListView _rows;
    private readonly ScrollViewer? _scroller;
    private readonly FrameworkElement? _overlay;
    private readonly SortedSet<int> _covered = new();
    private readonly DispatcherTimer _autoScroll = new() { Interval = TimeSpan.FromMilliseconds(50) };

    /// <summary>Moves the rectangle without a layout pass; its size is the layout part.</summary>
    private readonly TranslateTransform _overlayOffset = new();

    /// <summary>
    /// The fixed corner, held in content coordinates. In viewport coordinates it would slide up the
    /// list as auto-scroll runs, and rows the user had already swept would fall back out.
    /// </summary>
    private readonly double _originContentY;

    private readonly double _originX;
    private Point _pointer;
    private GestureKeys? _keys;

    /// <param name="rows">The row surface.</param>
    /// <param name="scroller">The rows' scroll viewer.</param>
    /// <param name="overlay">The element that draws the rectangle.</param>
    /// <param name="origin">The press position, relative to <paramref name="rows"/>.</param>
    internal Marquee(ListView rows, ScrollViewer? scroller, FrameworkElement? overlay, Point origin)
    {
        _rows = rows;
        _scroller = scroller;
        _overlay = overlay;
        _originX = origin.X;
        _originContentY = origin.Y + VerticalOffset();
        _pointer = origin;
        _autoScroll.Tick += OnAutoScrollTick;
    }

    /// <summary>Told when the covered rows changed. It can end the gesture.</summary>
    internal required Action CoverageChanged { private get; init; }

    /// <summary>Told when Escape was pressed.</summary>
    internal required Action Escaped { private get; init; }

    /// <summary>The covered rows' view indices, ascending, so they are already in visual order.</summary>
    internal IReadOnlyCollection<int> CoveredIndices => _covered;

    internal int LowestCovered => _covered.Min;

    internal int HighestCovered => _covered.Max;

    internal void Begin()
    {
        _keys = new GestureKeys(_rows, OnKey);
        if (_overlay is not null)
        {
            _overlay.RenderTransform = _overlayOffset;
        }

        Advance(alwaysReport: true);
    }

    /// <param name="pointer">The pointer position, relative to the row surface.</param>
    internal void Track(Point pointer)
    {
        _pointer = pointer;

        // First, because the report can end the gesture, and the timer must not start after that.
        UpdateAutoScroll();
        Advance(alwaysReport: false);
    }

    internal void End()
    {
        _keys?.Stop();
        _autoScroll.Stop();
        if (_overlay is not null)
        {
            _overlay.Visibility = Visibility.Collapsed;
        }
    }

    internal void Refresh()
    {
        _covered.RemoveWhere(index => index >= _rows.Items.Count);
        UpdateCoverage(CurrentRect());
    }

    private void OnKey(VirtualKey key)
    {
        if (key == VirtualKey.Escape)
        {
            Escaped();
        }
    }

    // ------------------------------------------------------------------ geometry

    private void Advance(bool alwaysReport)
    {
        Rect rect = CurrentRect();
        PositionOverlay(rect);

        if (UpdateCoverage(rect) || alwaysReport)
        {
            CoverageChanged();
        }
    }

    private Rect CurrentRect()
    {
        double originY = _originContentY - VerticalOffset();

        return new Rect(
            Math.Min(_originX, _pointer.X),
            Math.Min(originY, _pointer.Y),
            Math.Abs(_pointer.X - _originX),
            Math.Abs(_pointer.Y - originY)
        );
    }

    /// <summary>
    /// Section 14 measures realized geometry only, so this visits the realized containers and
    /// nothing else. A row that is not realized keeps whatever membership it already had.
    /// </summary>
    private bool UpdateCoverage(Rect rect)
    {
        // The panel's cache range, not its Children. A container left over from before a scroll
        // stays in Children, stays Visible, and still round-trips through IndexFromContainer and
        // ContainerFromIndex for the row it last showed — at bounds from where that row used to be.
        // Measured: after scrolling 60 rows the panel's range was 51..73 while Children still held
        // a container claiming row 0, whose stale bounds took row 0 back out of the rectangle.
        if (_rows.ItemsPanelRoot is not ItemsStackPanel panel)
        {
            return false;
        }

        int first = panel.FirstCacheIndex;
        int last = Math.Min(panel.LastCacheIndex, _rows.Items.Count - 1);
        if (first < 0 || last < first)
        {
            return false;
        }

        bool changed = false;
        double panelTop = panel.TransformToVisual(_rows).TransformPoint(default).Y;
        for (int index = first; index <= last; index++)
        {
            if (_rows.ContainerFromIndex(index) is not FrameworkElement container)
            {
                continue;
            }

            // A row is a band across the whole row surface: how far the rectangle reaches across it,
            // or beside its columns, says nothing about whether the row is in it. Inclusive, so a
            // straight vertical drag, a rectangle with no width, still covers.
            double top = panelTop + container.ActualOffset.Y;
            changed |= rect.Top <= top + container.ActualHeight && top <= rect.Bottom
                ? _covered.Add(index)
                : _covered.Remove(index);
        }

        return changed;
    }

    // ------------------------------------------------------------------ auto-scroll

    private void UpdateAutoScroll()
    {
        if (AutoScrollStep() == 0)
        {
            _autoScroll.Stop();
        }
        else if (!_autoScroll.IsEnabled)
        {
            // Starting a running timer restarts its interval, so a moving pointer would never scroll.
            _autoScroll.Start();
        }
    }

    private void OnAutoScrollTick(object? sender, object e)
    {
        double step = AutoScrollStep();
        if (step == 0 || _scroller is null)
        {
            _autoScroll.Stop();
            return;
        }

        _scroller.ChangeView(null, _scroller.VerticalOffset + step, null, disableAnimation: true);

        // The rows realized by that scroll must exist before the rectangle is measured against them.
        _rows.UpdateLayout();

        // The layout can run the host's code, which can end the gesture.
        if (_autoScroll.IsEnabled)
        {
            Advance(alwaysReport: false);
        }
    }

    private double AutoScrollStep()
    {
        if (_scroller is null)
        {
            return 0;
        }

        double aboveTop = AutoScrollBandDips - _pointer.Y;
        if (aboveTop > 0)
        {
            return -StepFor(aboveTop);
        }

        double belowBottom = _pointer.Y - (_rows.ActualHeight - AutoScrollBandDips);
        return belowBottom > 0 ? StepFor(belowBottom) : 0;
    }

    private static double StepFor(double depthIntoBand) =>
        Math.Min(depthIntoBand, AutoScrollBandDips) / AutoScrollBandDips * AutoScrollStepDips;

    // ------------------------------------------------------------------ overlay

    private void PositionOverlay(Rect rect)
    {
        if (_overlay is null)
        {
            return;
        }

        _overlayOffset.X = rect.X;
        _overlayOffset.Y = rect.Y;
        _overlay.Width = rect.Width;
        _overlay.Height = rect.Height;
        _overlay.Visibility = Visibility.Visible;
    }

    private double VerticalOffset() => _scroller?.VerticalOffset ?? 0;
}
