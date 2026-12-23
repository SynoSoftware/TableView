using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Syno.TableView.Header;

/// <summary>
/// Section 12's generated header menu. It is table mechanics only and has no extension surface.
/// Every item invokes the operation its pointer gesture invokes, so a command and a gesture cannot
/// disagree about what a legal result is, and every item is enabled by the operation's own
/// predicate rather than by a second copy of the rule. Generic labels come from the control's own
/// resources; column names come from the host's <see cref="Column.DisplayName"/>.
/// </summary>
internal static class Menu
{
    /// <summary>
    /// The menu for <paramref name="active"/>, or the one unused header space gets when there is no
    /// active column: the same menu without the actions that need one.
    /// </summary>
    internal static MenuFlyout Create(Table owner, EffectiveColumn? active)
    {
        MenuFlyout menu = new();

        // Column visibility and ordering stay open for repeated changes. WinUI has
        // no stay-open switch, so refuse the invocation's close until the next
        // dispatcher turn. Sizing commands and outside clicks close normally.
        bool holdOpen = false;
        menu.Closing += (_, closing) => closing.Cancel = holdOpen;

        Action Close(Action invoke) => () =>
        {
            holdOpen = false;
            invoke();
        };

        // Items that stay open must be right after invocation, not just when built.
        // Hiding a column can leave another as the last visible one and
        // disable its entry; moving a column to an edge disables the command that moved it there;
        // hiding the column the menu was opened on turns that item into the one that shows it back.
        // So an item declares its label, its icon and whether it is enabled as questions about the
        // current state, and this list re-asks all of them after every invocation. No item can be
        // left saying something that has stopped being true.
        List<Action> refresh = new();

        MenuFlyoutItem Item(
            Func<string> text,
            Func<IconElement?> icon,
            Func<bool> enabled,
            Action invoke,
            Func<string>? status = null
        )
        {
            MenuFlyoutItem item = new();

            void Update()
            {
                item.Text = text();
                item.Icon = icon();
                item.IsEnabled = enabled();

                if (status is not null)
                {
                    AutomationProperties.SetItemStatus(item, status());
                }
            }

            item.Click += (_, _) =>
            {
                holdOpen = true;
                invoke();

                if (holdOpen)
                {
                    Refresh(owner, EventArgs.Empty);
                    menu.DispatcherQueue.TryEnqueue(() => holdOpen = false);
                }
            };

            refresh.Add(Update);
            Update();
            return item;
        }

        if (active is not null)
        {
            // One item for both directions. The column it names is the one the menu was opened on,
            // so hiding it leaves the menu standing over a column that is gone; the item that hid
            // it is then the obvious place to get it back, and a second entry saying so would be a
            // second control for one state.
            menu.Items.Add(
                Item(
                    () =>
                        active.IsVisible
                            ? owner.Strings.HideColumn(active.Column.DisplayName)
                            : owner.Strings.ShowColumn(active.Column.DisplayName),
                    () => active.IsVisible ? Icons.HideColumn() : Icons.ShowColumn(),
                    () => !active.IsVisible || owner.CanHideColumn(active),
                    () => owner.SetColumnVisibility(active, !active.IsVisible)
                )
            );

            menu.Items.Add(
                Item(
                    () => owner.Strings.FitColumn(active.Column.DisplayName),
                    Icons.FitColumn,
                    () => active.CanFit,
                    Close(() => owner.Fit(active))
                )
            );

            menu.Items.Add(
                Item(
                    () => owner.Strings.MoveLeft,
                    Icons.MoveLeft,
                    () => owner.CanMoveColumnBy(active, owner.LeftStep),
                    () => owner.MoveColumnBy(active, owner.LeftStep)
                )
            );
            menu.Items.Add(
                Item(
                    () => owner.Strings.MoveRight,
                    Icons.MoveRight,
                    () => owner.CanMoveColumnBy(active, -owner.LeftStep),
                    () => owner.MoveColumnBy(active, -owner.LeftStep)
                )
            );

            // The commands above act on this column; the ones below act on every column.
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        // A right-click on unused header space has no column to act on, so the menu starts here.
        // Auto fit is a check box, so it keeps the menu open like the column list.
        menu.Items.Add(
            Item(
                () => owner.Strings.AutoFit,
                () => owner.IsAutomaticFillEnabled ? Icons.Checked() : Icons.Unchecked(),
                () => owner.CanFitColumns,
                owner.ToggleAutomaticFill,
                () => owner.IsAutomaticFillEnabled ? owner.Strings.On : owner.Strings.Off
            )
        );
        menu.Items.Add(
            Item(
                () => owner.Strings.FitWidth,
                Icons.FitWidth,
                () => owner.CanFitColumns,
                Close(owner.FitWidth)
            )
        );
        menu.Items.Add(
            Item(
                () => owner.Strings.FitColumns,
                Icons.FitColumns,
                () => owner.CanFitColumns,
                Close(owner.FitColumns)
            )
        );

        // A header click only sorts or reverses, so this is the way back to natural order.
        menu.Items.Add(
            Item(
                () => owner.Strings.ClearSort,
                Icons.ClearSort,
                () => owner.Sort is not null,
                Close(() => owner.Sort = null)
            )
        );

        // No Narrow and no Widen: a step per invocation takes a dozen of them to make a name column
        // readable, and fitting gets there in one. Continuous keyboard resizing, if it is wanted,
        // belongs on the focused header as a held key, where repeat does the work.

        // The column list, in this menu rather than in a submenu of it: a submenu is a second popup
        // whose close cannot be refused, so it would collapse after every column.
        menu.Items.Add(new MenuFlyoutSeparator());

        foreach (EffectiveColumn column in owner.EffectiveLayout.Order)
        {
            // A plain item carrying its state as an icon, not a ToggleMenuFlyoutItem. A toggle keeps
            // its check in a column of its own that holds its width even while the check is
            // invisible, so one standing beside items that carry icons gives the menu two glyph
            // columns and pushes every label past both.
            EffectiveColumn target = column;
            menu.Items.Add(
                Item(
                    () => target.Column.DisplayName,
                    () => target.IsVisible ? Icons.Checked() : Icons.Unchecked(),
                    () => !target.IsVisible || owner.CanHideColumn(target),
                    () => owner.SetColumnVisibility(target, !target.IsVisible),
                    () => target.IsVisible ? owner.Strings.ColumnShown : owner.Strings.ColumnHidden
                )
            );
        }

        void Refresh(object? sender, EventArgs args)
        {
            foreach (Action update in refresh)
            {
                update();
            }
        }
        menu.Opened += (_, _) => owner.TextChanged += Refresh;
        menu.Closed += (_, _) => owner.TextChanged -= Refresh;
        return menu;
    }
}
