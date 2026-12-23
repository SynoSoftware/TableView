using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;

namespace Syno.TableView;

/// <summary>The keyboard set of section 13: the keys the rows answer, and how they move the current row.</summary>
/// <remarks>
/// Keyboard handling is gated on the focused element, not on <c>Handled</c>: a single-line
/// <c>TextBox</c> in a cell leaves the arrow keys unhandled, and gating on that would move the
/// current row while the caret is in the editor.
/// </remarks>
public sealed partial class Table
{
    private void OnTablePreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled || _surface is null || RowSurfaceFocusState() == FocusState.Unfocused)
        {
            return;
        }

        if (
            IsDown(VirtualKey.Menu)
            || IsDown(VirtualKey.LeftWindows)
            || IsDown(VirtualKey.RightWindows)
        )
        {
            return;
        }

        bool ctrl = IsDown(VirtualKey.Control);
        bool shift = IsDown(VirtualKey.Shift);

        e.Handled = e.Key switch
        {
            VirtualKey.Left or VirtualKey.Right => NavigateHierarchy(e.Key, shift, ctrl),
            VirtualKey.Up => MoveCurrentBy(-1, shift, ctrl),
            VirtualKey.Down => MoveCurrentBy(1, shift, ctrl),
            VirtualKey.PageUp => MoveCurrentByPage(-1, shift, ctrl),
            VirtualKey.PageDown => MoveCurrentByPage(1, shift, ctrl),
            VirtualKey.Home => MoveCurrentToEdge(first: true, shift, ctrl),
            VirtualKey.End => MoveCurrentToEdge(first: false, shift, ctrl),
            VirtualKey.A when ctrl => SelectAllFromKeyboard(),
            VirtualKey.Enter => InvokeCurrentItem(),
            VirtualKey.Space => SelectFocusedItem(ctrl, shift),
            _ => false,
        };
    }

    /// <summary>The row whose focus visual the person sees, or null.</summary>
    private object? FocusedRow() =>
        FocusManager.GetFocusedElement(XamlRoot) is ListViewItem focused && IsInsideRows(focused)
            ? RowItem(focused)
            : null;

    /// <summary>
    /// The row a key acts on or moves from. Space selects the focused row instead, because it
    /// answers for the element that has focus, as it does on any control.
    /// </summary>
    private object? KeyboardRow() => _selection.Current ?? FocusedRow();

    private bool MoveCurrentBy(int delta, bool extend, bool ctrl)
    {
        int index = IndexInView(KeyboardRow());
        if (index < 0)
            return MoveCurrentToEdge(delta > 0, extend, ctrl);
        int target = index;
        int step = Math.Sign(delta);
        int remaining = Math.Abs(delta);
        while (remaining > 0 && index + step >= 0 && index + step < View.Count)
        {
            index += step;
            if (!IsInteractive(View[index]))
                continue;
            target = index;
            remaining--;
        }
        return MoveCurrentTo(View[target], extend, ctrl);
    }

    private bool MoveCurrentToEdge(bool first, bool extend, bool ctrl)
    {
        for (
            int index = first ? 0 : View.Count - 1;
            index >= 0 && index < View.Count;
            index += first ? 1 : -1
        )
        {
            if (IsInteractive(View[index]))
                return MoveCurrentTo(View[index], extend, ctrl);
        }
        return false;
    }

    private bool MoveCurrentTo(object item, bool extend, bool ctrl)
    {
        _selection.Navigate(item, ctrl, extend, View);
        CommitSelection();
        if (_detached || !ReferenceEquals(_selection.Current, item))
            return true;

        ScrollIntoView(item);

        // Keyboard navigation is the one path that should show the platform's focus ring: this is
        // reached from the arrow, Home, End and page keys, and section 19 requires a visible focus
        // cue for exactly this case.
        if (!_detached && ReferenceEquals(_selection.Current, item))
            FocusRow(item, FocusState.Keyboard);
        return true;
    }

    private bool SelectFocusedItem(bool ctrl, bool shift)
    {
        if (_surface is null || RowSurfaceFocusState() == FocusState.Unfocused)
        {
            return false;
        }

        if ((FocusedRow() ?? _selection.Current) is not object item || !IsInteractive(item))
        {
            return false;
        }

        SelectItem(item, ctrl, shift);
        return true;
    }

    private bool SelectAllFromKeyboard()
    {
        if (!_selection.AllowsMultiple)
        {
            return false;
        }

        _selection.SelectAll(View);
        CommitSelection();
        return true;
    }

    private bool InvokeCurrentItem()
    {
        if (KeyboardRow() is not object item || !IsInteractive(item))
        {
            return false;
        }

        ItemInvoked?.Invoke(this, new ItemInvokedEventArgs(item, SelectedItems));
        return true;
    }

    /// <summary>
    /// Page Down moves to the last fully visible row, and from that row to the last row that fits
    /// in a viewport below its top; Page Up does the same upwards. The nearest interactive row at
    /// or before that boundary becomes current.
    /// </summary>
    private bool MoveCurrentByPage(int direction, bool extend, bool ctrl)
    {
        int index = IndexInView(KeyboardRow());
        if (index < 0)
        {
            return MoveCurrentToEdge(direction > 0, extend, ctrl);
        }

        for (int target = PageBoundary(index, direction); target != index; target -= direction)
        {
            if (IsInteractive(View[target]))
            {
                return MoveCurrentTo(View[target], extend, ctrl);
            }
        }

        return MoveCurrentBy(direction, extend, ctrl);
    }

    /// <summary>
    /// The view index a page key moves to from <paramref name="index"/>, read from the realized
    /// rows' positions, because rows can differ in height. The list realizes only a small cache
    /// past the viewport, so a page that reaches beyond the last realized row continues at that
    /// row's height. A current row scrolled out of view moves by a viewport of rows at a
    /// realized row's height, and the move then scrolls the target into view.
    /// </summary>
    private int PageBoundary(int index, int direction)
    {
        int next = Math.Clamp(index + direction, 0, View.Count - 1);
        if (InnerScrollViewer() is not ScrollViewer scroller || scroller.ViewportHeight <= 0)
        {
            return next;
        }

        double viewport = scroller.ViewportHeight;
        if (RowBounds(index, scroller) is not Rect current)
        {
            double height = RealizedIndices()
                .Select(row => RowBounds(row, scroller)?.Height ?? 0)
                .FirstOrDefault(rowHeight => rowHeight > 0);
            int rows = height > 0 ? Math.Max(1, (int)(viewport / height)) : 1;
            return Math.Clamp(index + rows * direction, 0, View.Count - 1);
        }

        // Layout rounding can leave a fully shown row a fraction of a pixel past the edge.
        const double Slack = 0.5;
        int visible = index;
        int page = index;
        Rect last = current;
        bool pageEnds = false;
        foreach (int row in RealizedIndices())
        {
            if ((row - index) * direction <= 0 || RowBounds(row, scroller) is not Rect bounds)
            {
                continue;
            }

            bool shown = bounds.Top >= -Slack && bounds.Bottom <= viewport + Slack;
            bool fits = direction > 0
                ? bounds.Bottom <= current.Top + viewport + Slack
                : bounds.Top >= current.Bottom - viewport - Slack;
            if (shown && (row - visible) * direction > 0)
            {
                visible = row;
            }

            if (!fits)
            {
                pageEnds = true;
            }
            else if ((row - page) * direction > 0)
            {
                page = row;
                last = bounds;
            }
        }

        if (visible != index)
        {
            return visible;
        }

        if (!pageEnds && last.Height > 0)
        {
            double room = direction > 0
                ? current.Top + viewport - last.Bottom
                : last.Top - (current.Bottom - viewport);
            page = Math.Clamp(
                page + (int)Math.Floor((room + Slack) / last.Height) * direction,
                0,
                View.Count - 1
            );
        }

        return page != index ? page : next;
    }

    /// <summary>A realized row's bounds in the viewport's coordinates, or null when it has no container.</summary>
    private Rect? RowBounds(int index, ScrollViewer scroller)
    {
        if (_surface?.ContainerFromIndex(index) is not FrameworkElement row)
        {
            return null;
        }

        Rect local = new(0, 0, row.ActualWidth, row.ActualHeight);
        return row.TransformToVisual(scroller).TransformBounds(local);
    }
}
