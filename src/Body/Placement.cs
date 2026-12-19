namespace Syno.TableView.Body;

/// <summary>
/// What the list is given for one position in place of the row: an object that no other position
/// is ever given while the list may still hold it (contract section 5.3). The list records one item
/// per container and finds a container by that item. A sort command puts a row at a new position
/// without telling the list, so if the list were given rows, two containers could record the same
/// row, and the list and UI Automation would find the wrong one. The container still shows the row:
/// <see cref="RowOf"/> reads it wherever the table reads a container's content. A placement stands
/// for one row for its whole life, so a container the list fills again always gets a content that
/// changed, which the list sets in its own phase.
/// </summary>
internal sealed class Placement(object row, int at)
{
    /// <summary>The row this placement was given out for.</summary>
    internal object Row { get; } = row;

    /// <summary>Its position, which every notice moves while the view keeps the placement.</summary>
    internal int At { get; set; } = at;

    /// <summary>The row an item the list holds stands for: a placement's row, or the item itself.</summary>
    internal static object? RowOf(object? item) => item is Placement placement ? placement.Row : item;

    /// <summary>WinUI's item peer names an item that has no container by its text.</summary>
    public override string? ToString() => Row.ToString();
}
