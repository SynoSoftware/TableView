namespace Syno.TableView;

/// <summary>
/// An element in a cell template that shortens its own text to fit, so no
/// <c>TextBlock</c> trims. The table fills its columns for such a cut as it does for a trimmed
/// text block (contract section 10).
/// </summary>
public interface ICuttable
{
    bool IsCut { get; }

    /// <summary>
    /// Raise it during the arrange that lays out the changed text: the table ignores a cut in the
    /// arrange that first shows a row.
    /// </summary>
    event EventHandler? IsCutChanged;
}
