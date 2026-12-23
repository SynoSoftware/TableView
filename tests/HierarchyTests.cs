using System.Collections;
using System.Collections.ObjectModel;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Syno.TableView.Tests;

[TestClass]
public class HierarchyTests
{
    private sealed class Node(string name, params Node[] children)
    {
        internal string Name { get; } = name;
        internal ObservableCollection<Node> Children { get; } = new(children);
        internal bool IsExpanded { get; set; } = true;
        internal bool HasUnrealizedChildren { get; set; }

        public override string ToString() => Name;
    }

    /// <summary>A row whose children are a plain list the host replaces, as file and folder trees do.</summary>
    private sealed class PlainNode(string name)
    {
        internal string Name { get; } = name;
        internal IReadOnlyList<PlainNode> Children { get; set; } = [];
        internal bool IsExpanded { get; set; } = true;
        internal bool HasUnrealizedChildren { get; set; }

        public override string ToString() => Name;
    }

    // A folder tree opens a folder whose children are not read yet, reads them, and names the
    // folder to RefreshView. A large folder, such as Windows' WinSxS, must show every child.
    [TestMethod]
    [DataRow(4)]
    [DataRow(25_662)]
    public Task OpenedFolderShowsTheChildrenItReadsLater(int count) =>
        TestHost.RunAsync(async () =>
        {
            PlainNode before = new("a"),
                folder = new("m") { IsExpanded = false, HasUnrealizedChildren = true },
                after = new("z");
            PlainNode drive = new("drive") { Children = new[] { before, folder, after } };
            Column name = TestData.Column("name");
            Table table = TestData.Table(name);
            table
                .Schema<PlainNode>()
                .Key(row => row.Name)
                .Hierarchy(
                    name,
                    row => row.Children,
                    row => row.IsExpanded,
                    (row, value) => row.IsExpanded = value,
                    row => row.HasUnrealizedChildren
                );
            table.ItemsSource = new[] { drive };
            await TableHarness.LoadAsync(table);
            table.UpdateLayout();
            var list = Proof.Descendant<ListView>(table)!;
            var peer = FrameworkElementAutomationPeer.CreatePeerForElement(list);
            var branch = (IExpandCollapseProvider)
                peer.GetChildren()
                    .Single(row => row.GetName() == "m")
                    .GetPattern(PatternInterface.ExpandCollapse);
            branch.Expand();
            await table.ViewReady;
            Assert.IsTrue(folder.IsExpanded);

            folder.Children = Enumerable.Range(0, count).Select(i => new PlainNode($"m\\{i:D5}")).ToArray();
            folder.HasUnrealizedChildren = false;
            table.RefreshView(new object[] { folder });
            await table.ViewReady;
            // The list learns the rows past its cache over the next frames.
            await TableHarness.WaitUntilAsync(
                () => ((IList)list.ItemsSource).Count == 4 + count,
                "every child to reach the list"
            );
            string[] names = Names(table);
            CollectionAssert.AreEqual(new[] { "drive", "a", "m", "m\\00000" }, names[..4]);
            Assert.AreEqual("z", names[^1]);
        });

    [TestMethod]
    public Task NamedRefreshReadsANewPlainChildList() =>
        TestHost.RunAsync(async () =>
        {
            PlainNode folder = new("folder"),
                leaf = new("leaf");
            Column name = TestData.Column("name");
            Table table = TestData.Table(name);
            table
                .Schema<PlainNode>()
                .Key(row => row.Name)
                .Hierarchy(
                    name,
                    row => row.Children,
                    row => row.IsExpanded,
                    (row, value) => row.IsExpanded = value
                );
            table.ItemsSource = new[] { folder, leaf };
            await TableHarness.LoadAsync(table);
            CollectionAssert.AreEqual(new[] { "folder", "leaf" }, Names(table));

            folder.Children = new[] { new PlainNode("child") };
            table.RefreshView(new object[] { folder });
            await table.ViewReady;
            CollectionAssert.AreEqual(new[] { "folder", "child", "leaf" }, Names(table));
        });

    [TestMethod]
    public Task SiblingSortingAndCollapseKeepCommandsOnVisibleRows() =>
        TestHost.RunAsync(async () =>
        {
            Node first = new("a"),
                last = new("z");
            Node folder = new("folder", first, last);
            Node leaf = new("root");
            Column name = TestData.Column("name");
            Table table = TestData.Table(name);
            table
                .Schema<Node>()
                .Key(row => row.Name)
                .Hierarchy(
                    name,
                    row => row.Children,
                    row => row.IsExpanded,
                    (row, value) => row.IsExpanded = value
                )
                .SortKey(name, row => row.Name, StringComparer.Ordinal);
            table.ItemsSource = new[] { folder, leaf };
            await TableHarness.LoadAsync(table);
            table.Sort = new(name, SortDirection.Descending);
            await table.ViewReady;
            CollectionAssert.AreEqual(new[] { "root", "folder", "z", "a" }, Names(table));
            table.Selection = new(new object[] { first, leaf }, first);
            int changes = 0;
            table.SelectionChanged += (_, _) => changes++;

            table.UpdateLayout();
            var list = Proof.Descendant<ListView>(table)!;
            var peer = FrameworkElementAutomationPeer.CreatePeerForElement(list);
            var branch = peer.GetChildren().Single(child => child.GetName() == "folder");
            var expansion = (IExpandCollapseProvider)
                branch.GetPattern(PatternInterface.ExpandCollapse);
            expansion.Collapse();
            await table.ViewReady;

            CollectionAssert.AreEqual(new[] { "root", "folder" }, Names(table));
            CollectionAssert.AreEqual(new object[] { leaf }, table.Selection.Items.ToArray());
            Assert.AreSame(folder, table.Selection.Current);
            Assert.AreEqual(1, changes);
            expansion.Expand();
            await table.ViewReady;
            CollectionAssert.AreEqual(new[] { "root", "folder", "z", "a" }, Names(table));
            CollectionAssert.AreEqual(new object[] { leaf }, table.Selection.Items.ToArray());
            Assert.AreEqual(1, branch.GetLevel());
            Assert.AreEqual(2, branch.GetPositionInSet());
            Assert.AreEqual(2, branch.GetSizeOfSet());
        });

    [TestMethod]
    public Task UnrealizedChildrenExpandOnRequestOnlyAndAppearWhenSupplied() =>
        TestHost.RunAsync(async () =>
        {
            Node folder = new("folder") { IsExpanded = false, HasUnrealizedChildren = true },
                leaf = new("leaf");
            List<bool> requests = new();
            Column name = TestData.Column("name");
            Table table = TestData.Table(name);
            table
                .Schema<Node>()
                .Key(row => row.Name)
                .Hierarchy(
                    name,
                    row => row.Children,
                    row => row.IsExpanded,
                    (row, value) =>
                    {
                        row.IsExpanded = value;
                        requests.Add(value);
                    },
                    row => row.HasUnrealizedChildren
                );
            table.ItemsSource = new[] { folder, leaf };
            await TableHarness.LoadAsync(table);
            table.UpdateLayout();
            var list = Proof.Descendant<ListView>(table)!;
            var peer = FrameworkElementAutomationPeer.CreatePeerForElement(list);
            var rows = peer.GetChildren();
            var branch = (IExpandCollapseProvider)
                rows.Single(row => row.GetName() == "folder")
                    .GetPattern(PatternInterface.ExpandCollapse);
            var file = (IExpandCollapseProvider)
                rows.Single(row => row.GetName() == "leaf")
                    .GetPattern(PatternInterface.ExpandCollapse);
            Assert.AreEqual(ExpandCollapseState.Collapsed, branch.ExpandCollapseState);
            Assert.AreEqual(ExpandCollapseState.LeafNode, file.ExpandCollapseState);

            folder.IsExpanded = true;
            table.RefreshView();
            await table.ViewReady;
            folder.IsExpanded = false;
            table.RefreshView();
            await table.ViewReady;
            Assert.AreEqual(0, requests.Count);

            branch.Expand();
            await table.ViewReady;
            CollectionAssert.AreEqual(new[] { true }, requests);
            Assert.AreEqual(ExpandCollapseState.Expanded, branch.ExpandCollapseState);
            CollectionAssert.AreEqual(new[] { "folder", "leaf" }, Names(table));

            folder.Children.Add(new("child"));
            await table.ViewReady;
            folder.HasUnrealizedChildren = false;
            CollectionAssert.AreEqual(new[] { "folder", "child", "leaf" }, Names(table));
        });

    [TestMethod]
    public Task RefreshUsesCapturedChildrenAndRejectsInvalidHiddenMembership() =>
        TestHost.RunAsync(async () =>
        {
            Node child = new("child"),
                root = new("root");
            root.Children.Add(child);
            root.IsExpanded = false;
            int reads = 0;
            IEnumerable<Node> Children(Node node)
            {
                reads++;
                return node.Children;
            }
            Column name = TestData.Column("name");
            Table table = TestData.Table(name);
            table
                .Schema<Node>()
                .Key(row => row.Name)
                .Hierarchy(
                    name,
                    Children,
                    row => row.IsExpanded,
                    (row, value) => row.IsExpanded = value
                );
            table.ItemsSource = new[] { root };
            await TableHarness.LoadAsync(table);
            int captured = reads;
            root.IsExpanded = true;
            table.RefreshView();
            await table.ViewReady;
            root.IsExpanded = false;
            table.RefreshView();
            await table.ViewReady;
            Assert.AreEqual(captured, reads);

            Node addition = new("addition");
            root.Children.Add(addition);
            await table.ViewReady;
            CollectionAssert.AreEqual(new[] { "root" }, Names(table));
            root.IsExpanded = true;
            table.RefreshView();
            await table.ViewReady;
            CollectionAssert.AreEqual(new[] { "root", "child", "addition" }, Names(table));

            // The table reads a group on its worker, so a collapsed group with a repeated row is
            // refused through ViewReady, and the rows shown before stay.
            Node invalid = new("invalid", new("duplicate"), new("duplicate"))
            {
                IsExpanded = false,
            };
            table.ItemsSource = new[] { invalid };
            InvalidOperationException? refused = null;
            try
            {
                await table.ViewReady;
            }
            catch (InvalidOperationException error)
            {
                refused = error;
            }
            Assert.IsNotNull(refused);
            CollectionAssert.AreEqual(new[] { "root", "child", "addition" }, Names(table));
        });

    [TestMethod]
    public Task RestoredLayoutCannotHideOrMoveHierarchyBehindOtherColumns() =>
        TestHost.RunAsync(async () =>
        {
            Column other = TestData.Column("other"),
                name = TestData.Column("name");
            name.IsVisible = false;
            Table table = TestData.Table(other, name);
            table
                .Schema<Node>()
                .Hierarchy(
                    name,
                    row => row.Children,
                    row => row.IsExpanded,
                    (row, value) => row.IsExpanded = value
                );
            table.ItemsSource = new[] { new Node("root") };
            await TableHarness.LoadAsync(table);
            table.Layout = TestData.Layout(
                order: new[] { "other", "name" },
                visibility: new Dictionary<string, bool> { ["name"] = false }
            );
            CollectionAssert.AreEqual(new[] { "name", "other" }, table.Layout.Order.ToArray());
            Assert.IsFalse(
                table.Layout.VisibilityOverrides.TryGetValue("name", out bool shown) && !shown
            );
        });

    [TestMethod]
    public Task HierarchyRejectsRowReorderingEvenWhenEnabled() =>
        TestHost.RunAsync(async () =>
        {
            Node child = new("child"),
                folder = new("folder", child),
                leaf = new("leaf");
            Column name = TestData.Column("name");
            Table table = TestData.Table(name);
            table
                .Schema<Node>()
                .Order(
                    name,
                    row =>
                        row == folder ? 1
                        : row == child ? 2
                        : 3,
                    () => new[] { folder, child, leaf }
                )
                .Hierarchy(
                    name,
                    row => row.Children,
                    row => row.IsExpanded,
                    (row, value) => row.IsExpanded = value
                );
            table.ItemsSource = new[] { folder, leaf };
            table.CanReorder = true;
            await TableHarness.LoadAsync(table);

            Assert.IsFalse((bool)Proof.Call(table, "CanStartDrag", folder)!);
            Assert.IsFalse((bool)Proof.Call(table, "CanStartDrag", child)!);
            CollectionAssert.AreEqual(new[] { "folder", "child", "leaf" }, Names(table));
        });

    private static string[] Names(Table table) =>
        ((IEnumerable)Proof.Descendant<ListView>(table)!.ItemsSource)
            .Cast<object>()
            .Select(row => $"{row}")
            .ToArray();
}
