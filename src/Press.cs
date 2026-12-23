using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace Syno.TableView;

/// <summary>The left press on the row surface, from the button going down until its gesture ends.</summary>
/// <param name="selection">The selection the press finds.</param>
/// <param name="item">The pressed row, or null for empty row surface.</param>
/// <param name="ctrl">Ctrl was held at the press; a key pressed or let go later changes nothing.</param>
/// <param name="shift">Shift was held at the press.</param>
internal sealed class Press(SelectionState selection, object? item, bool ctrl, bool shift)
{
    private readonly bool _wasSelected = item is not null && selection.IsSelected(item);

    internal object? Item { get; } = item;

    internal bool Ctrl { get; } = ctrl;

    internal bool Shift { get; } = shift;

    /// <summary>The selection before the press changed it, for a gesture that is cancelled.</summary>
    internal SelectionState.Checkpoint Before { get; } = selection.Capture();

    internal required uint PointerId { get; init; }

    /// <summary>Relative to the row surface, the space the marquee measures in.</summary>
    internal required Point Origin { get; init; }

    /// <summary>
    /// The table would have dragged the row at the press. The threshold asks again, and a drag
    /// needs both answers: a row that became draggable after a press that had already selected it
    /// must not then move a packet the press just changed.
    /// </summary>
    internal required bool CouldDrag { get; init; }

    /// <summary>Set only while the table holds a capture of its own, so it releases nothing else.</summary>
    internal Pointer? Capture { get; set; }

    /// <summary>
    /// The click waits for the release, because the gesture the press may become must find the
    /// selection unchanged: an empty-surface marquee, a drag of the selected packet, and section
    /// 16's drag of an unselected row, which leaves the existing selection standing.
    /// </summary>
    /// <remarks>Owner decision: this wait stays, although answering at the press would be faster.</remarks>
    internal bool IsDeferred => Item is null || (!Ctrl && !Shift && (_wasSelected || CouldDrag));
}
