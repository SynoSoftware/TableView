using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Syno.TableView.Header;

/// <summary>
/// One header cell. It shows the column's own header content when the host supplied any, and a
/// one-line label from <see cref="Column.DisplayName"/>, or its optional short name, otherwise.
/// </summary>
public sealed partial class Cell : Control
{
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(Cell cell) : FrameworkElementAutomationPeer(cell), IInvokeProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() =>
            AutomationControlType.HeaderItem;

        protected override bool IsContentElementCore() => false;

        protected override object GetPatternCore(PatternInterface pattern) =>
            pattern == PatternInterface.Invoke && cell.Column.CanSort
                ? this
                : base.GetPatternCore(pattern);

        public void Invoke()
        {
            if (!IsEnabled())
                throw new ElementNotEnabledException();
            cell.ActivateSort();
        }
    }

    private const string ContentPartName = "PART_Header";
    private const string SortGlyphPartName = "PART_SortGlyph";

    private const string AscendingGlyph = Segoe.ChevronUp;
    private const string DescendingGlyph = Segoe.ChevronDown;

    private readonly Table _table;
    private ContentPresenter? _presenter;
    private FontIcon? _sortGlyph;
    private FrameworkElement? _label;

    internal Cell(Table table, Column column)
    {
        _table = table;
        Column = column;
        DefaultStyleKey = typeof(Cell);
    }

    internal Column Column { get; }

    /// <returns>False when the column cannot be sorted.</returns>
    internal bool ActivateSort()
    {
        if (!Column.CanSort)
            return false;
        _table.ActivateSort(Column);
        FrameworkElementAutomationPeer
            .FromElement(this)
            ?.RaiseAutomationEvent(AutomationEvents.InvokePatternOnInvoked);
        return true;
    }

    /// <summary>
    /// Section 11's "the dragged header remains identifiable". The state carries the platform's own
    /// drag opacity, so no colour and no new resource is involved, and it applies without a
    /// transition because section 19 requires drag feedback to track the input.
    /// </summary>
    internal void SetDragging(bool dragging) =>
        VisualStateManager.GoToState(
            this,
            dragging ? "Dragging" : "NotDragging",
            useTransitions: false
        );

    /// <summary>Show the column's current name, language and sort.</summary>
    internal void Refresh()
    {
        AutomationProperties.SetName(this, Column.DisplayName);
        ApplyContent();
        ApplySort();
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _presenter = GetTemplateChild(ContentPartName) as ContentPresenter;
        _label = null;
        _sortGlyph = GetTemplateChild(SortGlyphPartName) as FontIcon;
        ApplyContent();
        ApplySort();
    }

    /// <summary>
    /// Section 9: the sorted column's header shows its direction with a glyph and states it
    /// through UI Automation.
    /// </summary>
    private void ApplySort()
    {
        SortDirection? sort = _table.SortDirectionOf(Column);
        AutomationProperties.SetItemStatus(
            this,
            sort switch
            {
                SortDirection.Ascending => _table.Strings.SortedAscending,
                SortDirection.Descending => _table.Strings.SortedDescending,
                _ => string.Empty,
            }
        );

        if (_sortGlyph is null)
        {
            return;
        }

        _sortGlyph.FontFamily = Segoe.Font;
        _sortGlyph.Glyph = sort == SortDirection.Descending ? DescendingGlyph : AscendingGlyph;
        _sortGlyph.Visibility = sort is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ApplyContent()
    {
        if (_presenter is null)
        {
            return;
        }

        if (Column.Header is not null || Column.HeaderTemplate is not null)
        {
            _label = null;
            if (!ReferenceEquals(_presenter.Content, Column.Header))
            {
                _presenter.Content = Column.Header;
            }
            _presenter.ContentTemplate = Column.HeaderTemplate;
            return;
        }

        _presenter.ContentTemplate = null;
        TextBlock fullName;
        if (Column.ShortName is { Length: > 0 } shortName)
        {
            if (_label is not Label label)
            {
                _label = label = new Label { VerticalAlignment = VerticalAlignment.Center };
                label.FullName.IsTextTrimmedChanged += (_, _) =>
                    ApplyToolTip(label, label.FullName);
            }
            label.SetNames(Column.DisplayName, shortName);
            fullName = label.FullName;
        }
        else
        {
            if (_label is not TextBlock label)
            {
                _label = label = new TextBlock
                {
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    TextWrapping = TextWrapping.NoWrap,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                label.IsTextTrimmedChanged += (_, _) => ApplyToolTip(label, label);
            }
            label.Text = Column.DisplayName;
            fullName = label;
        }
        ApplyToolTip(_label, fullName);
        if (!ReferenceEquals(_presenter.Content, _label))
        {
            _presenter.Content = _label;
        }
    }

    /// <summary>
    /// Whether the generated label cuts off the name a fit sizes the header for: the short name
    /// when the column has one, else the full name. A host's own header reports nothing.
    /// </summary>
    internal bool CutsLabel => _label switch
    {
        Label label => label.ShortName.IsTextTrimmed,
        TextBlock label => label.IsTextTrimmed,
        _ => false,
    };

    /// <summary>
    /// A tooltip that repeats the readable label adds nothing, so a generated label
    /// offers its full DisplayName only while the header cuts that name off.
    /// </summary>
    private static void ApplyToolTip(FrameworkElement label, TextBlock fullName) =>
        ToolTipService.SetToolTip(label, fullName.IsTextTrimmed ? fullName.Text : null);

    private sealed partial class Label : Panel
    {
        private readonly TextBlock _full = new();
        private readonly TextBlock _short = new();

        internal Label()
        {
            foreach (var label in new[] { _full, _short })
            {
                label.TextTrimming = TextTrimming.CharacterEllipsis;
                label.TextWrapping = TextWrapping.NoWrap;
                AutomationProperties.SetAccessibilityView(label, AccessibilityView.Raw);
                Children.Add(label);
            }
        }

        /// <summary>
        /// The full name. It is arranged at the shown width even while hidden, so its
        /// <see cref="TextBlock.IsTextTrimmed"/> is true whenever the short name shows.
        /// </summary>
        internal TextBlock FullName => _full;

        internal TextBlock ShortName => _short;

        internal void SetNames(string full, string shortName)
        {
            _full.Text = full;
            _short.Text = shortName;
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var natural = new Size(double.PositiveInfinity, availableSize.Height);
            _full.Measure(natural);
            _short.Measure(natural);
            // Fits have no width constraint; the short name keeps the header from
            // widening a column whose values need less room.
            var width = double.IsPositiveInfinity(availableSize.Width)
                || _full.DesiredSize.Width > availableSize.Width
                ? _short.DesiredSize.Width
                : _full.DesiredSize.Width;
            return new Size(width, Math.Max(_full.DesiredSize.Height, _short.DesiredSize.Height));
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var full = _full.DesiredSize.Width <= finalSize.Width;
            _full.Opacity = full ? 1 : 0;
            _short.Opacity = full ? 0 : 1;
            var bounds = new Rect(new Point(), finalSize);
            _full.Arrange(bounds);
            _short.Arrange(bounds);
            return finalSize;
        }
    }
}
