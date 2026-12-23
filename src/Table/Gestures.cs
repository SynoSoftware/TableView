using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;

namespace Syno.TableView;

/// <summary>The one pointer-gesture arbiter of sections 13 to 16: what a press on the row surface becomes.</summary>
public sealed partial class Table
{
    /// <summary>
    /// The press under way, or null. It stays while the gesture it became runs: the
    /// <see cref="_marquee"/> or the <see cref="_drag"/>.
    /// </summary>
    private Press? _press;

    /// <summary>The marquee under way, or null.</summary>
    private Body.Marquee? _marquee;

    /// <summary>
    /// On by default. A marquee is a selection gesture, so it is meaningful in every table, and
    /// design decision 16 rules that a press nothing else competes for must not be a dead press.
    /// </summary>
    public static readonly DependencyProperty IsMarqueeEnabledProperty =
        DependencyProperty.Register(
            nameof(IsMarqueeEnabled),
            typeof(bool),
            typeof(Table),
            new PropertyMetadata(true, OnMarqueeChanged)
        );

    public bool IsMarqueeEnabled
    {
        get => (bool)GetValue(IsMarqueeEnabledProperty);
        set => SetValue(IsMarqueeEnabledProperty, value);
    }

    /// <summary>Section 5.3: withdrawing the marquee mid-gesture cancels it before the flag applies.</summary>
    private static void OnMarqueeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Table table && !(bool)e.NewValue)
        {
            table.CancelMarquee();
        }
    }

    private void OnRowsPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_surface is null)
        {
            return;
        }

        PointerPoint point = e.GetCurrentPoint(_surface);
        if (!IsMouseOrPen(e.Pointer.PointerDeviceType) || !point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        CancelGesture();
        HitTarget hit = HitTest(e.OriginalSource as DependencyObject, point.Position, out object? item);
        if (hit == HitTarget.Suppressed)
        {
            return;
        }

        BeginPress(
            new Press(_selection, item, IsDown(VirtualKey.Control), IsDown(VirtualKey.Shift))
            {
                PointerId = e.Pointer.PointerId,
                Origin = point.Position,
                CouldDrag = item is not null && CanStartDrag(item),
            }
        );
    }

    private void OnRowsPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        // Under a captured gesture the pointed row stays the one the gesture began on, so the row
        // being dragged keeps its place as the pointed row does.
        if (_press?.Capture is null)
        {
            PointAt(RowFrom(e.OriginalSource as DependencyObject));
        }

        if (_press is not { } press || e.Pointer.PointerId != press.PointerId)
        {
            return;
        }

        PointerPoint point = e.GetCurrentPoint(_surface);
        if (press.Capture is null && !point.Properties.IsLeftButtonPressed)
        {
            // Without a capture, a release outside the rows never arrives here, so the press ended
            // out there.
            CancelGesture();
            return;
        }

        Point now = point.Position;

        if (_marquee is not null)
        {
            _marquee.Track(now);
            return;
        }

        if (_drag is not null)
        {
            _drag.Track(ToRoot(now));
            return;
        }

        if (
            Math.Abs(now.X - press.Origin.X) < DragDistance.Horizontal
            && Math.Abs(now.Y - press.Origin.Y) < DragDistance.Vertical
        )
        {
            return;
        }

        CommitGesture(press, e.Pointer);
        _marquee?.Track(now);
    }

    /// <summary>
    /// The threshold is crossed. Which gesture that becomes is decided once, here, and no selection
    /// change is committed on the way. A press that can become neither gesture stays a press, so
    /// its release still applies the click the press deferred.
    /// </summary>
    private void CommitGesture(Press press, Pointer pointer)
    {
        RowGesture gesture = GestureAtThreshold();
        if (_surface is not { } rows || gesture == RowGesture.None)
        {
            return;
        }

        // A committed gesture has to keep reporting once the pointer leaves the list, and has to
        // get the release that ends it wherever that happens. Without the capture there is no
        // such release: a gesture begun anyway would outlive the button, overlay drawn and the
        // marquee's auto-scroll running, until the next press cancelled it. So no capture, no
        // gesture; the press stays a press and its release, if it arrives, is the click.
        if (!rows.CapturePointer(pointer))
        {
            return;
        }

        press.Capture = pointer;

        if (gesture == RowGesture.RowDrag)
        {
            BeginDrag(press.Item!, press.Origin);
        }
        else
        {
            BeginMarquee(rows, press);
        }
    }

    /// <summary>
    /// Which gesture the press becomes once the threshold is crossed: a press on a row the table
    /// would drag becomes section 16's drag, and any other press draws section 14's rectangle,
    /// from empty row surface or from a row the table withholds the drag from. Nothing guesses
    /// from the direction of the first movement: a user selecting rows sweeps downward and a user
    /// reordering drags downward, so any threshold between the two is a guess, and the wrong guess
    /// changes queue positions. The pointer has already said which it is: <see cref="Body.Row"/>
    /// shows the move cursor over a row that can be dragged, and nothing else does. The space
    /// beside the columns starts the rectangle because a full table has no other place for one.
    /// </summary>
    private RowGesture GestureAtThreshold()
    {
        if (_press is { Item: { } item, CouldDrag: true } && CanStartDrag(item))
        {
            return RowGesture.RowDrag;
        }

        return IsMarqueeEnabled && _selection.AllowsMultiple ? RowGesture.Marquee : RowGesture.None;
    }

    private void OnRowsPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != _press?.PointerId)
            return;

        if (_drag is not null)
        {
            // The drop ends the gesture itself, before the request reaches the host.
            CompleteDrag(_drag, ToRoot(e.GetCurrentPoint(_surface).Position));
            return;
        }

        if (_marquee is null)
        {
            DispatchClick();
        }

        CancelGesture();
    }

    /// <summary>
    /// A cancelled press keeps whatever click it applied, as any press the system cancels does. A
    /// cancelled marquee goes back to the selection as it stood before the press, that click
    /// included, because a rectangle begun on a row is one gesture with its press. Section 16
    /// leaves the selection alone until the host acts on the request, so a cancelled drag has
    /// nothing to put back.
    /// </summary>
    private void OnRowsPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != _press?.PointerId)
            return;
        CancelMarquee();
        CancelGesture();
    }

    /// <summary>
    /// Losing the capture the table took ends the gesture where it stands, and leaves a marquee's
    /// result alone: the user has watched it apply row by row, and taking that back would be the
    /// surprise. A control inside a cell can lose a capture of its own, and that loss bubbles
    /// through here too, so only the row surface's own loss counts.
    /// </summary>
    private void OnRowsPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (
            _press is { Capture: not null } press
            && ReferenceEquals(e.OriginalSource, _surface)
            && e.Pointer.PointerId == press.PointerId
        )
        {
            CancelGesture();
        }
    }

    /// <summary>Start the press, with the click unless it waits for the release.</summary>
    private void BeginPress(Press press)
    {
        _press = press;
        if (!press.IsDeferred)
        {
            ApplyPressSelection(press.Item, press.Ctrl, press.Shift);
        }
    }

    /// <summary>Release with no gesture running: the click a press held back, if it held one.</summary>
    private void DispatchClick()
    {
        if (_press is { IsDeferred: true } press)
        {
            ApplyPressSelection(press.Item, press.Ctrl, press.Shift);
        }
    }

    /// <summary>
    /// The selection change a press stands for: section 13's rules over a row, and the clear for
    /// the surface beside the rows. One implementation, whether the press applies it, the release
    /// does or a touch tap does, so they can never disagree about what a click means.
    /// </summary>
    private void ApplyPressSelection(object? item, bool ctrl, bool shift)
    {
        if (item is not null)
        {
            SelectItem(item, ctrl, shift);
            return;
        }

        _selection.Clear();
        CommitSelection();
    }

    /// <summary>Section 13's click, tap, and Space selection, applied through one model operation.</summary>
    private void SelectItem(object item, bool ctrl, bool shift)
    {
        if (ResolveItem(item) is not { } current)
            return;
        _selection.Select(current, ctrl, shift, View);
        CommitSelection();
    }

    private void OnRowsTapped(object sender, TappedRoutedEventArgs e)
    {
        if (
            e.PointerDeviceType == PointerDeviceType.Touch
            && SelectFromTap(
                e.OriginalSource as DependencyObject,
                e.GetPosition(_surface),
                IsDown(VirtualKey.Control),
                IsDown(VirtualKey.Shift)
            )
        )
        {
            e.Handled = true;
        }
    }

    private bool SelectFromTap(DependencyObject? source, Point? position, bool ctrl, bool shift)
    {
        HitTarget hit = HitTest(source, position, out object? item);
        if (hit == HitTarget.Suppressed)
        {
            return false;
        }

        CancelGesture();
        ApplyPressSelection(item, ctrl, shift);
        return true;
    }

    /// <summary>
    /// Section 14's rectangle from the press position: empty row surface, or a row the table would
    /// not drag.
    /// </summary>
    private void BeginMarquee(ListView rows, Press press)
    {
        _marquee = new Body.Marquee(rows, InnerScrollViewer(), _marqueeOverlay, press.Origin)
        {
            CoverageChanged = () => ApplyMarqueeCoverage(press),
            Escaped = CancelMarquee,
        };
        _marquee.Begin();
    }

    /// <summary>End the press and the gesture it became, and leave the selection as it stands.</summary>
    private void CancelGesture()
    {
        Pointer? capture = _press?.Capture;
        Body.Marquee? marquee = _marquee;
        Body.Drag? drag = _drag;
        _press = null;
        _marquee = null;
        _drag = null;
        marquee?.End();
        drag?.End();
        if (capture is not null)
        {
            _surface?.ReleasePointerCapture(capture);
        }

        if (drag is not null)
        {
            RefreshRowVisuals();
        }
    }

    /// <summary>
    /// End a running gesture as if it had never begun. The marquee has already changed the selection
    /// and puts it back; a row drag has changed nothing and simply stops, with no request.
    /// </summary>
    /// <returns>False when no gesture was running.</returns>
    private bool CancelCommittedGesture()
    {
        if (_marquee is null && _drag is null)
        {
            return false;
        }

        CancelMarquee();
        CancelDrag();
        return true;
    }

    // ------------------------------------------------------------------ marquee

    /// <summary>
    /// Section 14's three compositions. The gesture's modifiers are the ones read at press, so a
    /// key pressed or released mid-drag does not change the rule the user started under.
    /// </summary>
    private void ApplyMarqueeCoverage(Press press)
    {
        if (_marquee is not { } marquee)
        {
            return;
        }

        _selection.SetMarqueeSelection(MarqueeItems(marquee, press), View);
        CommitSelection();
    }

    /// <summary>
    /// What the rectangle selects, under the modifier the gesture started with. Read on every
    /// pointer move and again whenever a source update reorders the rows beneath it, because the
    /// answer is a question about the current view and not about the one the gesture began on.
    /// </summary>
    private List<object> MarqueeItems(Body.Marquee marquee, Press press) =>
        press.Shift ? MarqueeExtendedFromAnchor(marquee, press)
        : press.Ctrl ? MarqueeToggledAgainstStart(marquee, press)
        : MarqueeCovered(marquee);

    private List<object> MarqueeCovered(Body.Marquee marquee)
    {
        List<object> items = new();
        foreach (int index in marquee.CoveredIndices)
        {
            // A vacant position the list has not been told is gone covers no row.
            if (index >= View.Count)
            {
                continue;
            }

            object item = View[index];
            if (IsInteractive(item))
            {
                items.Add(item);
            }
        }

        return items;
    }

    /// <summary>Ctrl: each covered row flips against the selection as it stood at press.</summary>
    private List<object> MarqueeToggledAgainstStart(Body.Marquee marquee, Press press)
    {
        HashSet<object> items = new(press.Before.Items, Identity);
        items.SymmetricExceptWith(MarqueeCovered(marquee));
        return items.ToList();
    }

    /// <summary>
    /// Shift: the inclusive run from the anchor out to the far edge of what is covered, or, with no
    /// anchor to extend from, the covered rows.
    /// </summary>
    private List<object> MarqueeExtendedFromAnchor(Body.Marquee marquee, Press press)
    {
        if (marquee.CoveredIndices.Count == 0)
        {
            return new List<object>(press.Before.Items);
        }

        int anchor = IndexInView(_selection.Anchor);
        if (anchor < 0)
        {
            return MarqueeCovered(marquee);
        }

        int low = Math.Min(anchor, marquee.LowestCovered);
        int high = Math.Min(Math.Max(anchor, marquee.HighestCovered), View.Count - 1);

        List<object> items = new();
        for (int i = low; i <= high; i++)
        {
            if (IsInteractive(View[i]))
            {
                items.Add(View[i]);
            }
        }

        return items;
    }

    /// <summary>
    /// Section 14's Escape, a cancelled pointer, and a host withdrawing the marquee mid-drag: each
    /// ends it and puts back the selection it started from.
    /// </summary>
    private void CancelMarquee()
    {
        if (_marquee is null || _press is not { } press)
        {
            return;
        }

        CancelGesture();
        _selection.Restore(press.Before, View);
        CommitSelection();
    }

    private void OnRowsDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (
            HitTest(e.OriginalSource as DependencyObject, e.GetPosition(_surface), out object? item)
                != HitTarget.Row
            || item is null
        )
        {
            return;
        }

        if (!IsInteractive(item))
        {
            return;
        }

        // A mouse raises this on the second press, which has already armed a press. Left live, a
        // movement before its release would start a row drag or a marquee after the invocation.
        CancelGesture();
        ItemInvoked?.Invoke(this, new ItemInvokedEventArgs(item, SelectedItems));
        e.Handled = true;
    }
}
