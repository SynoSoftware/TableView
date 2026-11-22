# Hierarchical rows

Status: accepted extension to TableView, written 2026-10-06. This document
specifies the library behavior and its first host, the Files browser. It extends
the version 1 [contract](tableview-contract.md) with optional child rows; all
other contract behavior remains applicable. No change to an owner ruling is
implied. Acceptance of the design is not evidence of runtime validation.

## Purpose and scope

Files needs independent row selection for commands on several files, alongside
the checkboxes that decide what to download. It also needs the same column
geometry, resizing, fitting and sorting as the other tables. Extending TableView
gives those mechanics one owner instead of teaching a separate file tree to
imitate them.

A hierarchical table displays roots and expanded descendants as ordinary rows
in its existing virtualized body. The name cell adds indentation and an expand
arrow; other cells remain aligned with their headers regardless of depth.
There is one header, one column layout, one selection model and one scroller.
Flat hosts, including the torrent queue, keep their existing behavior.

The extension covers finite hierarchies, sibling sorting, expansion, selection,
keyboard navigation and accessible expansion. A host may supply a row's children
later; see [rows with unrealized children](#rows-with-unrealized-children). The
table never loads anything itself. Group summaries, arbitrary grouping, tree
editing and hierarchical row dragging are outside this scope because Files
requires none of them. No separate tree control, rendering system or general
hierarchy framework is introduced.

## Ordinary tables stay ordinary

Hierarchy is explicitly opt-in through `Schema<TRow>.Hierarchy`. An existing
flat host compiles and runs unchanged: same row types, XAML, schema calls,
source updates, selection events and layout snapshots. It needs no mode flag,
empty child callback, expansion property, interface, adapter or new dependency.
The library does not inspect rows to guess whether they contain children.

Without that call, every column keeps its existing hide/reorder behavior,
`CanReorder` still enables queue dragging, and keyboard and automation behavior
remain those of the flat table. Hierarchy-only restrictions and validation
apply only to a schema that requests hierarchy. This prevents an optional Files
feature from changing the other hosts' contracts.

A flat table allocates no hierarchy projection, parent/depth index, child
subscriptions or expansion state. Its rows acquire no expander elements or
extra first-cell layout containers, even collapsed ones. Flat source capture,
sorting, refresh, selection and scrolling perform no child traversal, hierarchy
validation or per-item hierarchy callback. A cheap feature check at the relevant
entry point is acceptable; passing every flat row through a tree representation
is not, because it adds work proportional to a feature the host did not request.

Keep the existing control and shared mechanics. The hierarchy has its own
private view, `Body.Tree`, built on the preparation worker in place of the flat
projection, because a flat projection of a tree is sized by every shown row and
a hierarchy's update must be sized by what changed. Layout, selection,
reconciliation and input arbitration stay one implementation for both, and a
flat table never reaches the tree's code.

## Ownership and host API

Use the existing [owners](tableview-implementation.md#owners-in-the-current-code).
Source capture owns root and child membership; the private view owns visible
order and derived depth; selection owns current, anchor and selected items;
the existing layout and row input owners handle geometry and gestures.
These are responsibilities, not requirements to introduce new classes.

The host owns row objects, their child collections, expansion state and domain
commands. Expansion belongs there because Files retains it when filtering
temporarily removes rows from the supplied source. TableView neither knows file
types nor keeps a second expansion store to synchronize with the host. Its
captured relationships supply parent and depth information; callers do not
maintain matching parent pointers or depth values for the control.

Add one setup-only operation to the existing typed schema:

```csharp
public Schema<TRow> Hierarchy(
    Column column,
    Func<TRow, IEnumerable<TRow>> children,
    Func<TRow, bool> isExpanded,
    Action<TRow, bool> setExpanded,
    Func<TRow, bool>? hasUnrealizedChildren = null);
```

For the existing Files model, hierarchy setup follows the same schema chain as
a flat table. `NameColumn` is its declared XAML column:

```csharp
table.Schema<FileNode>()
    .Key(node => node.Path)
    .Hierarchy(NameColumn,
        children: node => node.Children,
        isExpanded: node => node.IsExpanded,
        setExpanded: (node, value) => node.IsExpanded = value)
    .SortKey(NameColumn, node => node.Name);

table.ItemsSource = model.Roots;
```

`column` identifies the cell containing hierarchy navigation. `children` returns
immediate children in natural order, with an empty enumerable for a leaf.
`isExpanded` reads host state; `setExpanded` writes the requested value for both
expansion and collapse. The optional `hasUnrealizedChildren` reads whether the
host has children for the row that it has not supplied yet; omit it when every
row's children are supplied. It is the fifth parameter because it is optional and
existing declarations stay unchanged. WinUI's `TreeViewNode.HasUnrealizedChildren`
names the same fact. No new row interface, node wrapper, options object or
binding-expression compiler is needed to describe these facts.

`Hierarchy` follows the existing fluent schema vocabulary of `Key` and `SortKey`:
it declares a relationship, not a runtime command. The boolean reader and state
writer have distinct names at the call site. `children` means immediate children;
descendants is reserved for the whole subtree. These names follow the existing
[naming policy](agents/naming.md) without introducing synonyms for item,
identity, source snapshot or private view.

Declare hierarchy at most once before schema capture, with a column belonging
to this table and non-null callbacks. The declaration itself makes that column
visible, non-hideable and first in the effective layout. The caller does not set
matching flags or arrange declarations to make hierarchy valid. Its width,
templates and sort key remain ordinary column settings. Initial source and
schema setup retain the existing control lifecycle; no extra load handler is
required. Row templates, sort keys and selection packets receive the original
`TRow`, never projection wrappers.

The read callbacks are pure. `setExpanded` is a synchronous state write, not a
policy callback or a request event: when it returns, `isExpanded` returns the
requested value. It may raise the row's normal property notification, but does
not call the table, change source membership or wait for asynchronous work. A
request for the current state does nothing. The table calls `setExpanded` only
for the person's request (arrow, keyboard or automation); a host write such as
Expand all or Collapse all does not call it. TableView then commits the view
and selection through their existing owners; the host need not call
`RefreshView()` in this callback. Callback defects follow the existing failure
boundary, without a new rollback or accept/reject protocol.

Hosts can change expansion directly, including Expand all and Collapse all,
then call `RefreshView()` once after the batch. TableView re-reads expansion in
that operation. Property notifications alone still update bound content, not
the projection, so telemetry cannot accidentally rebuild the hierarchy.
The initial expansion state is the host's supplied value. No expansion event,
default-state setting or saved-expansion collection duplicates that authority.

For example, the existing Files command expands its folders and publishes the
new view once:

```csharp
model.Expand(true);
table.RefreshView();
```

## Source, identity and projection

`ItemsSource` supplies roots. Each item occurs exactly once in the complete
supplied hierarchy, including collapsed descendants. Effective identities use
the existing key selector, or object identity when none is configured, and are
unique across the whole hierarchy rather than just among siblings. Reject null
rows, null child enumerables, rows of another type, null keys and repeated
identities before publishing the candidate snapshot. The same uniqueness rule
rejects cycles and shared children; it needs no separate graph policy. This
prevents a row from appearing under two parents or expansion from recursing
forever. The table reads children on its preparation worker, so a rejected
hierarchy faults `ViewReady` with an `InvalidOperationException` instead of
throwing from the `ItemsSource` setter, and the rows shown before stay. Later
updates apply as usual, and what the refused update asked for is tried again
after each of them, so it appears once the host corrects the rows.

The hierarchy is captured on the preparation worker, one group of children at
a time, using the source contract's finite, stable enumeration rule. Each row's
children are captured when the row first enters the hierarchy, including those
below collapsed rows, so whether a row has children is known without asking the
host again. The callbacks `children`, `isExpanded`, `hasUnrealizedChildren`
and the sort keys therefore run on the worker, and must read state that the UI
thread does not change while they run. `setExpanded` runs on the UI thread.

A notifying child collection is the host's to change on the UI thread, so the
UI thread copies it and observes it, also below collapsed rows, so membership
does not become stale while a folder is closed. A notification copies that one
collection again, and the worker captures the rows that are new in it. The
collections of rows an update captures are copied before the update is shown,
so the update shows every level at once, with each row's expand arrow, or is
refused whole. Release
subscriptions when their collections leave the captured hierarchy or the
control unloads, using the existing source lifetime rules.

A plain child collection is read on the worker and must not change once
supplied. A host that has new children for a row gives the row a new
collection and calls `RefreshView(rows)` with that row; the table reads that
row's children and expansion again and nothing else. Publishing a replacement
root enumerable through `ItemsSource` reads every captured group again, so it
costs the whole captured hierarchy and suits a reload, not each change.
Assigning the same dependency-property value is not a refresh mechanism.
`RefreshView()` reuses captured membership and re-evaluates the expansion of
the open rows, interactivity and sort values. These update paths retain the
existing distinction between a source snapshot and its private view.

The private view is a depth-first sequence: each row precedes its visible
descendants. Roots have depth zero. A child is visible only when all its
ancestors are expanded. Having children is determined from the supplied
hierarchy, not from the expanded flag. A row with no supplied children has no
expand arrow and is a leaf for navigation and automation, unless the host
reports that it has unrealized children.

Expansion inserts the visible descendant sequence; collapse removes it.
Expansion changes neither source order nor descendant expansion flags, so
reopening a parent restores the descendant branches the person left open.
Neither operation changes column widths or fits columns. Use the existing
collection reconciliation and native scroll anchoring; expansion must not recreate unaffected rows or jump to the top of the table.

Filtering remains a host projection. TableView receives the surviving hierarchy
and does not invent search, ancestor retention or forced expansion. A filtered
row is unavailable for selection under the existing source rules. Replacing
objects under the same keys preserves table-owned state for surviving visible
rows; the host carries expansion to replacement objects because it owns it.

`ScrollIntoView` continues to address the current private view. A hidden child
does not implicitly expand its ancestors; a host that intends to reveal it
expands the path, refreshes once, then scrolls to it. This keeps scrolling from
silently changing host expansion state.

## Rows with unrealized children

A host can load a folder's contents only when the person opens it. Without
this rule a folder whose contents are not loaded would look like a leaf.

- A row for which `hasUnrealizedChildren` returns true and that has no supplied
  children shows a collapsed expand arrow, as a row with children does. The
  Right key and a click on the arrow expand it, and UI Automation reports
  `ExpandCollapseState.Collapsed`, not `LeafNode`. A row with supplied children
  is expandable whatever the flag says.
- Expanding such a row is the person's request, so the table calls
  `setExpanded(row, true)` and then refreshes, as for any row. The host learns of
  the request there and starts its own load; the load is the host's work and the
  table never calls the host to start one.
- Until the children arrive, the row shows the expanded arrow and reports
  `Expanded`, with no child rows below it and no progress indicator, as WinUI's
  TreeView does. The host shows its own progress in the row's content if it
  wants any.
- The children arrive the way all children do: the host adds them to the row's
  notifying child collection, or gives the row a new collection and calls
  `RefreshView(rows)` with the row. They
  then appear under the open row in the active sort order. The host sets
  `hasUnrealizedChildren` to false when the load ends. If the load ends with no
  children, the row becomes a leaf. If the load fails and the flag stays true,
  the person can collapse and expand the row to ask again.
- Collapse all, an expansion state the host restores, `RefreshView()` and a
  republished `ItemsSource` start no loads, because the table calls
  `setExpanded` only for the person's request. A restored expanded row whose
  children are unrealized shows the expanded arrow without children until the
  host loads them.
- `hasUnrealizedChildren` is a pure read, re-read by `RefreshView()` like
  `isExpanded`. The expander slot is reserved while any shown row is expandable.

## Cost of enabled hierarchy

The existing [performance contract](tableview-contract.md#20-performance-requirements)
still applies. UI virtualization limits realized controls; it does not by itself
bound source enumeration, sorting or allocations. Distinguish these costs:

An update's work is sized by what changed and by the rows on screen, never by
every shown row, because a folder of 25,662 subfolders opened under a tree of
a few hundred rows must cost its own rows once and nothing per later click.

- **The private view is immutable and shared between threads.** Each group of
  captured children is one array. The open rows of a group are a short sorted
  list with the number of shown rows before each, so finding the row at a view
  index, or the index of a row, walks one path from a root: O(depth × log e),
  where e is the number of open rows in each group on the path. A map from each
  row to its parent, its index and its children is a persistent hash trie, so a
  change copies the few leaves it touches. A shown row costs no object of its
  own; a captured row costs its slot in its group's array and one map entry,
  about 48 bytes.
- **The worker builds the next view** from the current one and a request that
  names what changed: rows to read again, notifying collections the UI thread
  copied, new roots, a new sort. A new group costs its own rows; opening or
  closing a row costs the path to it plus the open rows inside it. The worker
  also reports each change as a splice: an index, rows removed and rows
  inserted.
- **The UI thread applies a finished view.** It swaps the reference, raises
  collection notices only for rows in the list's cache, and tells the list the
  rest of the change in count in the slices the flat table already uses
  between the person's input. Opening a folder of 25,662 rows on screen raises
  notices for the rows in view, not for all of them.
- **Sorting is per group and lazy.** A sort change marks every group stale;
  a group is sorted when it is next shown, so collapsed groups cost nothing
  until opened. A value-only refresh reads the named rows' keys and re-sorts
  only their groups, after the `SortInterval` settle.
- **Scrolling, pointer movement and column layout do no hierarchy-wide work.**
  Realized rows read depth and parent from the view; measuring or arranging a
  cell does not walk its ancestors or instantiate descendant controls.
- **Display-only property changes** update bound cells without rebuilding or
  resorting. The extension adds no per-row timers, polling or forced layout to
  keep expansion synchronized; the existing explicit update model supplies it.

Two costs remain proportional to more than the change. Publishing new roots
reads every captured group again on the worker, which is why a host names
changed rows instead. A notifying child collection is copied on the UI thread
when it changes, which costs that collection's rows; a host with very large
groups supplies plain collections.

## Columns and first-cell geometry

The effective layout has one additional constraint: the hierarchy column is
visible and first in reading order. Resolve it in the existing layout owner
for initial layout, header actions, programmatic layout, restore and reset,
so every entry point preserves access to hierarchy navigation. The declaration
overrides that column's visibility, hideability and order; other columns retain
their relative order and ordinary rules. No new per-column locking setting is
needed. Resizing, fitting and sorting remain available for the hierarchy column.

Indentation and the expander occupy space inside that column's effective width.
They never shift subsequent columns. Each depth adds one consistent indent;
siblings reserve the same expander slot whether or not they have children.
A hierarchy containing only root leaves reserves no expander slot, so an
ordinary flat file list does not start with a blank navigation gutter.

Use the targeted WinUI TreeView's indentation and expander presentation as the
geometry reference, resolved in the library's existing layout path. There is
no host copy of template offsets, no independent column grid and no new public
spacing framework. Respect the existing rich-cell padding and overflow policy;
deep names can truncate within a narrow column without covering other cells.

Fit includes indentation and expander space for cells available to normal
visual layout. It retains the current bounded measurement contract: it does
not expand folders, create off-screen templates or inspect hidden descendants
solely to find the widest name. Column persistence stores column layout only;
it does not acquire selection or expansion state.

## Sorting

Apply the existing column comparer independently to the sibling collections
that enter the view, then flatten the result. Hidden child collections acquire
their current sorted order when opened. A parent's visible descendants travel
with it as a contiguous subtree. Descending order reverses the sibling
comparison, never the flattened sequence, so a child cannot precede its parent.
Equal keys retain the latest sibling source order; clearing sort restores it.

The same active sort applies when a folder is opened. Header sort changes take
effect through the existing sort operation. Value-only refreshes retain the
existing `SortInterval` policy; expansion, collapse and structural changes take
effect immediately because delaying membership would make an arrow lie about
what it displays. Settling can move sibling subtrees, never separate a parent
from its descendants. A changed parent relationship is structural even when
the complete set of identities is unchanged.

The host supplies natural order and typed sort values for every row. The library
knows no folders-first rule or aggregate calculation; those belong to the host's
domain. One existing comparer contract serves flat rows and sibling rows.

## Selection, current item and collapse

Row selection is independent of expansion and of controls inside cells.
Selecting a parent selects that row only. Commands can interpret a folder as
its descendants; the library never silently adds those descendants to selection.
Extended selection, Ctrl-click, Shift ranges, marquee and Ctrl+A act on interactive
rows in the current visible sequence, including rows outside the viewport.
Collapsed descendants are excluded, so a range cannot select invisible files.

Expansion preserves selection, current and anchor. Activating an expand arrow
does not select its row, invoke it or start marquee/drag. It is not an extra Tab
stop; keyboard expansion is available from the passive row. A pointer expansion
leaves existing keyboard focus alone unless collapse would hide that focus.

Collapse follows one atomic transition:

1. Remove descendants that became hidden from selection.
2. If current or row focus became hidden, move it to the nearest remaining
   visible, interactive ancestor. For Collapse all this is the surviving root,
   not an intermediate ancestor that also disappeared. Other visible selection
   stays selected; the ancestor is not automatically selected.
3. Clear a hidden range anchor. The next range gesture follows the table's
   existing no-anchor behavior rather than retaining an invisible endpoint.
4. Publish at most one `SelectionChanged` for the final exposed packet, and
   reveal the new current row when keyboard focus needed to move.

If no interactive ancestor survives, use the existing removal fallback for current
and focus. A collapse must not steal focus from an unrelated control. Reopening
does not restore hidden selections, so later commands cannot unexpectedly regain
targets. Ordinary source removal and filtering retain their existing pruning
rules rather than treating every removal as a collapse.

Explicit `Selection` assignments also resolve only visible interactive rows.
Selection by a key under a collapsed ancestor does not expand it. Non-interactive
rows retain the contract's exclusion from input, including expansion, while the
host can still set their expansion state before refreshing.

## Keyboard, invocation and gestures

For the passive row surface, use tree navigation in the reading direction:

| Key in left-to-right layout | Behavior |
| --- | --- |
| Right on a collapsed parent | Expand it; keep current and selection. |
| Right on an expanded parent | Move to its first interactive visible immediate child; if none exists, stay. |
| Right on a leaf | Stay. |
| Left on an expanded parent | Collapse it using the transition above. |
| Left on a collapsed parent or leaf | Move to the nearest interactive visible ancestor; at a root, stay. |

A row with unrealized children is a parent in this table; once expanded and
still without children, Right on it stays.

Swap Left and Right in right-to-left layout, matching the mirrored arrow.
Navigation to another row uses the existing selection-mode and modifier rules:
Ctrl preserves selection and anchor, Shift extends through visible rows, and
unmodified navigation selects according to the current mode. Expansion-only
actions do not extend a range. Alt-modified keys remain available to the shell.
Up/Down, Home/End, Page keys, Space and Ctrl+A keep the table's visible-list rules.

Rich controls retain their input: an open priority ComboBox handles its arrows,
and a checkbox handles Space. Headers retain their separate Left/Right column
navigation. Enter and passive-row double-click keep the existing invocation
contract; they do not also toggle expansion. This prevents one input from both
opening a file and changing the hierarchy.

Marquee uses the visible flattened rows and the existing gesture arbiter. A
host expansion, collapse or refresh during marquee preserves the rectangle and
recomputes coverage as an ordinary view update; a hidden anchor is still cleared.
An expander press never enters that arbiter's marquee or reorder path. Header
resize and column drag remain independent of hierarchy membership changes.

Hierarchy makes row reordering ineligible through the existing drag-eligibility
decision, just as a sort can make it ineligible. `CanReorder` remains the host's
permission, not a guarantee that the current view admits a reorder. A hierarchy
never starts a row drag or raises `ReorderRequested`, even when that permission
is true; there is no meaningful flat insertion boundary across parents. This
needs neither an extra caller flag nor a new setter exception. Ordinary marquee
behavior remains available, and flat queue dragging keeps its current behavior.

## Accessibility and virtualized rows

Retain the current list/list-item automation structure and named headers. Add
hierarchy information to the existing item peer: one-based level, one-based
position within its displayed sibling order and sibling count after host
filtering. Counts describe siblings, not every flattened row or just realized
containers, so scrolling does not change a row's announced position.

Rows expose `ExpandCollapse` with Expanded, Collapsed or LeafNode state as
appropriate; a row with unrealized children is never LeafNode. Expand and Collapse use the same host write and reconciliation
path as pointer and keyboard input. Repeated requests for the current state
are no-ops; leaf and unavailable operations follow the platform pattern rules.
Selection remains the existing `SelectionItem` behavior; the file checkbox
retains its own Toggle behavior and accessible name.

Recycled and keyed item peers must resolve the current row's depth, parent,
expansion and interactivity before acting, so an old peer cannot expand a different
file. Collapsed descendants are absent from the navigable visible collection;
a cached peer cannot select, invoke or expand them. Off-screen visible rows
retain the existing virtualization and realization behavior without
materializing an entire subtree of controls.

Publish the corresponding expansion, structure and selection changes after a
coherent update. The expander glyph is decorative in automation when its row
provides the action, avoiding duplicate controls. Generic control text follows
the library catalogue and live-language path; file names and file commands stay
with the host. Preserve the existing theme, focus and input requirements.

Microsoft permits conditional ExpandCollapse support on ListItem controls;
see [control patterns](https://learn.microsoft.com/en-us/windows/win32/winauto/uiauto-controlpatternmapping)
and [hierarchy properties](https://learn.microsoft.com/en-us/windows/win32/winauto/uiauto-implementingcustomnavigation).
This extension does not claim full Grid/Table patterns or promise a particular
Narrator phrase such as "tree grid". Acceptance requires observing that Narrator
communicates hierarchy, selection and expanded state and can operate expansion;
properties in an in-process cache alone do not establish that experience.

## Files browser integration

TinyTorrent's [Files policy](https://github.com/SynoSoftware/TinyTorrent2/blob/main/docs/contracts/ui/torrents.md#file-browser) owns its columns,
priority actions, command targets and wanted choices. The shared `FileBrowser`
uses a hierarchy column whose host content is the checkbox, file-type icon and
name; TableView supplies the indent and arrow. Column widths, first fill,
overflow, selection and sibling sorting use the existing control mechanics.
The host supplies domain sort keys and folder aggregates. TableView emits rows,
never torrent file indices or engine commands, so the library remains usable
by hosts without torrent concepts.

## Contract amendments for implementation

The proposal deliberately changes these version 1 boundaries; this list keeps
the extension from being mistaken for behavior already guaranteed today.

| Existing owner | Amendment when implemented |
| --- | --- |
| TableView contract section 2 | Admit this optional hierarchy; retain the other grouping non-goals. |
| Sections 5 and 5.3 | Add typed hierarchy setup, child source capture and expansion writes/refresh semantics. |
| Sections 6, 11, 12 and 18 | Keep the hierarchy column visible and first through every layout entry point. |
| Sections 8 and 10 | Include hierarchy chrome in shared first-cell geometry and bounded fit. |
| Section 9 | Sort siblings and settle whole subtrees. |
| Sections 13 and 14 | Define visible-only ranges, collapse reconciliation and tree navigation. |
| Section 16 | Include hierarchy in the existing row-reorder eligibility decision. |
| Section 19 | Add hierarchy properties and ExpandCollapse to existing item peers. |
| Section 20 | Preserve the flat-table cost and API boundaries; bound optional hierarchy work as specified here. |
| Product interface, file choices | Specify independent row selection, bulk Priority and passive-row Space selecting rows; retain wanted-checkbox Space and F2 priority access. |

## Delivery and evidence

Implement in coherent slices, following [testing](agents/testing.md).
This specification does not authorize desktop launches or require a new test
framework. Inspect existing coverage before adding checks; each new test must
watch a failure not already guarded at a cheaper layer.

1. Extend source/projection and the existing selection owner together. Complete
   when nested expansion, sibling sorting and collapse yield coherent visible
   rows and one final selection packet, while a flat schema follows its existing
   path. A focused behavioral check earns its place if it catches a child
   separated from its parent or a hidden selected file remaining a command target.
2. Add hierarchy chrome, keyboard and automation to existing rows. Complete when
   the existing non-torrent sample can exercise a nested hierarchy using the
   same header, layout and virtualized body. Reuse that host; no second sample
   application or hidden measurement tree is needed.
3. Migrate Files and consolidate priority commands. Complete when an arbitrary
   multi-selection changes the intended files once, overlapping folder/file
   targets are deduplicated, and the copied header/geometry is gone. A focused
   check should pin the command's exact target set because ordinary control
   selection tests cannot catch a host sending priority to the wrong files.
4. Review the integrated journey with pointer, keyboard and Narrator when a
   desktop run is explicitly authorized. Check expansion near the viewport edge,
   collapse containing focus, Shift ranges across folders, Ctrl+A versus wanted
   checkboxes, filtered folder edits, column fit/reorder, RTL and a deep long
   name. Observe themes and focus in the actual control rather than asserting
   XAML, pixels or wording in unit tests.

Before completion, exercise the affected flat-table selection, sorting,
marquee and queue-drag paths through relevant existing checks. Existing flat
hosts must require no source edits to accommodate the extension; compilation
and review establish that API boundary without a new compatibility framework.

Before implementation, capture a flat-table baseline with the existing sample
and diagnostics. After the change, compare the same build configuration, rows,
columns, viewport and update sequence on the same machine. Cover initial load,
sorting, live updates, scrolling and selection/drag input. Record operation time,
UI-thread work, allocations, retained memory, realized containers and collection
notifications where they explain a difference. Separate startup from steady
state and repeat a comparison only enough to distinguish a regression from
measurement noise; no new standing benchmark suite is required.

A repeatable flat-table slowdown or additional per-row hierarchy cost blocks
acceptance. Find and remove its cause before shipping the extension; performance
claims require the before/after evidence rather than an arbitrary percentage
allowance or a claim that the difference is probably imperceptible. If the
authorized measurement is unavailable, mark this acceptance check unverified.

For hierarchy itself, use a focused large source with most branches collapsed,
then expand a representative large branch. Establish that collapsed data adds
no recurring layout/scroll work, opening a branch does not enumerate its source
again, and live progress updates do not recreate the tree. Include the actual
Files aggregate sort keys, since sample-only comparers can hide host costs.
Report source review, compilation, behavioral checks and desktop observations
separately. An unperformed Narrator or interaction review remains an explicit
acceptance gap, not a claim inferred from a successful build.

### Implementation evidence, 2026-10-06

This evidence is for the first implementation, which captured the hierarchy on
the UI thread and projected it through `Body.Projection`. The worker-built
`Body.Tree` that replaced it (November 2026) has not been built, run or
captured yet.

The library, Files host and Project plan sample implement this extension. The
Files host retains its existing wanted and priority model; toolbar, context,
F2 and inline priority actions converge on `FileSelection.Change`. That method
unions descendant files by file index and rejects targets from a replaced source.

Independent standards and specification reviews found and corrected duplicate
expansion refreshes, obsolete host properties, F2 target selection, collapse
focus reveal, hidden-peer lookup cost and a captured name-sort culture.

The existing desktop test host adds four checks in
[HierarchyTests](../tests/HierarchyTests.cs):

| Check | Failure it protects against |
| --- | --- |
| Sibling sorting and collapse | Children separating from their parents, or hidden selected files remaining command targets. Existing flat tests have no parent relationships. |
| Captured children and invalid hidden membership | Re-enumeration during expansion, or accepting duplicate identities in a collapsed branch instead of faulting `ViewReady` and keeping the rows shown before. Flat source tests do not traverse children. |
| Restored hierarchy layout | A saved layout hiding or moving the only hierarchy navigation column; flat layouts permit both actions. |
| Row-reorder rejection | Hierarchical rows entering flat queue dragging when a host enables reordering; moving a child would break its parent relationship. |

Visual Studio MSBuild Debug/x64 builds of the app, library, sample and existing
test host pass with zero warnings and zero errors. The final app build reuses
the library outputs verified by the sample and test-host builds. The prescribed
Everything check was unavailable because its service was not running; a direct
directory scan found no generated output outside the permitted artifact roots.

These four checks compile but their desktop test host has not run. The later
authorized product self-capture, `LibraryCapture-5cc7b53c-434a-4cf1-9f43-d46f9adf9213`,
used native automation providers to select a child and an outside file, collapse
their folder, and expand it. Hidden selection was pruned, outside selection was
retained, current moved to the folder, and expansion left priorities unchanged.
All 300 torrents and 307 payload hashes were retained. Twelve Files captures
across EN/ES, Light/Dark and the three supported sizes passed an independent
image review. The app build and Everything output-path check passed.

The later `LibraryCapture-88080534-8c7b-4f9e-843d-cc7bf429e73e` selected a folder,
its child and an outside file through native selection providers, then invoked
High through the real priority menu. Persisted priorities were exactly
`[7,7,7,4,4,4,4,4]`; the same menu restored the original Normal values. All 300
torrents and 307 payload hashes were retained. This closes the host's exact bulk
target check without deriving the expected indexes from its selection code.

Physical pointer/keyboard input, Narrator, actual High Contrast and before/after
flat-table performance remain unverified
acceptance checks. Native programmatic header focus passed in LTR and RTL, but
does not establish physical tree-key navigation. No comparative responsiveness
claim follows from source review, compilation or these captures.
