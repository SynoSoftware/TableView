using System.Runtime.InteropServices;

namespace Syno.TableView.Body;

/// <summary>A built <see cref="Places"/>, or one whose change is still being made, read alike.</summary>
internal interface IPlaces
{
    bool TryGet(object row, out Places.Place place);
}

/// <summary>
/// Where each captured row of a hierarchy is: its parent, its index among the children the host
/// supplied, and its own children. Immutable: a change builds a new map that shares every part it
/// did not touch, so the preparation worker builds the next map while the UI thread reads the
/// current one, and a change of k rows copies the few leaves those rows fall in, never the map.
/// </summary>
/// <remarks>
/// A trie of fixed depth: 64 branches of 64 leaves, chosen by 12 bits of the row's hash, each leaf
/// a small array. A row costs one entry in one leaf and no object of its own.
/// </remarks>
internal sealed class Places : IPlaces
{
    private const int Fan = 64;

    private static readonly Entry[] NoEntries = [];

    private readonly ItemIdentity _identity;
    private readonly Entry[][][] _root;

    internal Places(ItemIdentity identity)
        : this(identity, Empty()) { }

    private Places(ItemIdentity identity, Entry[][][] root)
    {
        _identity = identity;
        _root = root;
    }

    internal ItemIdentity Identity => _identity;

    /// <param name="Natural">The row's index in its parent's children as the host supplied them.</param>
    /// <param name="Children">The row's captured children, or null when it has none.</param>
    internal readonly record struct Place(object Row, object? Parent, int Natural, Group? Children);

    private readonly record struct Entry(int Hash, Place Place);

    public bool TryGet(object row, out Place place)
    {
        int hash = _identity.GetHashCode(row);
        return Find(Leaf(_root, Spread(hash)), hash, row, out place);
    }

    internal Builder Change() => new(this);

    private bool Find(ReadOnlySpan<Entry> leaf, int hash, object row, out Place place)
    {
        foreach (Entry entry in leaf)
        {
            if (entry.Hash == hash && _identity.Equals(entry.Place.Row, row))
            {
                place = entry.Place;
                return true;
            }
        }

        place = default;
        return false;
    }

    // Fibonacci hashing spreads keys whose low bits repeat, such as small integers.
    private static int Spread(int hash) => (int)(((uint)hash * 2654435769u) >> 20);

    private static Entry[] Leaf(Entry[][][] root, int spread) => root[spread >> 6][spread & (Fan - 1)];

    private static Entry[][][] Empty()
    {
        Entry[][] branch = new Entry[Fan][];
        Array.Fill(branch, NoEntries);
        Entry[][][] root = new Entry[Fan][][];
        Array.Fill(root, branch);
        return root;
    }

    /// <summary>One change to a map, made on one thread and then built into a new map.</summary>
    internal sealed class Builder(Places map) : IPlaces
    {
        /// <summary>
        /// A leaf this change touched: its entries, how many of them are in use, and how many rows
        /// the change still expects to add to it (<see cref="Expect"/>).
        /// </summary>
        private struct Touched
        {
            internal Entry[] Items;
            internal int Count;
            internal int Expected;
        }

        private readonly Dictionary<int, Touched> _leaves = [];

        public bool TryGet(object row, out Place place) => TryGet(row, HashOf(row), out place);

        /// <param name="hash">The row's <see cref="HashOf"/>, which a caller that reads it once passes on.</param>
        internal bool TryGet(object row, int hash, out Place place) => Find(Spread(hash), hash, row, out place);

        internal int HashOf(object row) => map._identity.GetHashCode(row);

        /// <summary>
        /// Make room for those of <paramref name="rows"/> the map does not hold yet, so each leaf
        /// they fall in grows once, to its final size, and the built map keeps that array.
        /// </summary>
        /// <param name="hashes">Each row's <see cref="HashOf"/>.</param>
        internal void Expect(object[] rows, ReadOnlySpan<int> hashes)
        {
            for (int i = 0; i < rows.Length; i++)
            {
                int spread = Spread(hashes[i]);
                if (!Find(spread, hashes[i], rows[i], out _))
                    Touch(spread).Expected++;
            }
        }

        /// <summary>Add the row's place, or replace the place it has.</summary>
        internal void Put(Place place) => Put(place, HashOf(place.Row));

        /// <inheritdoc cref="Put(Place)"/>
        /// <param name="hash">The row's <see cref="HashOf"/>.</param>
        internal void Put(Place place, int hash)
        {
            ref Touched leaf = ref Touch(Spread(hash));
            Span<Entry> entries = leaf.Items.AsSpan(0, leaf.Count);
            for (int i = 0; i < entries.Length; i++)
            {
                if (entries[i].Hash == hash && map._identity.Equals(entries[i].Place.Row, place.Row))
                {
                    entries[i] = new(hash, place);
                    return;
                }
            }

            if (leaf.Count == leaf.Items.Length)
                Array.Resize(ref leaf.Items, leaf.Count + Math.Max(leaf.Expected, 1));
            leaf.Items[leaf.Count++] = new(hash, place);
            if (leaf.Expected > 0)
                leaf.Expected--;
        }

        internal void Remove(object row)
        {
            int hash = map._identity.GetHashCode(row);
            ref Touched leaf = ref Touch(Spread(hash));
            for (int i = 0; i < leaf.Count; i++)
            {
                if (leaf.Items[i].Hash == hash && map._identity.Equals(leaf.Items[i].Place.Row, row))
                {
                    Array.Copy(leaf.Items, i + 1, leaf.Items, i, leaf.Count - i - 1);
                    leaf.Items[--leaf.Count] = default;
                    return;
                }
            }
        }

        internal Places Build()
        {
            if (_leaves.Count == 0)
            {
                return map;
            }

            Entry[][][] root = (Entry[][][])map._root.Clone();
            bool[] copied = new bool[Fan];
            foreach ((int spread, Touched leaf) in _leaves)
            {
                int branch = spread >> 6;
                if (!copied[branch])
                {
                    root[branch] = (Entry[][])root[branch].Clone();
                    copied[branch] = true;
                }

                root[branch][spread & (Fan - 1)] =
                    leaf.Count == 0 ? NoEntries
                    : leaf.Count == leaf.Items.Length ? leaf.Items
                    : leaf.Items[..leaf.Count];
            }

            return new(map._identity, root);
        }

        private bool Find(int spread, int hash, object row, out Place place) =>
            _leaves.TryGetValue(spread, out Touched leaf)
                ? map.Find(leaf.Items.AsSpan(0, leaf.Count), hash, row, out place)
                : map.Find(Leaf(map._root, spread), hash, row, out place);

        /// <summary>The leaf as this change has it, copied from the map the first time it is touched.</summary>
        private ref Touched Touch(int spread)
        {
            ref Touched leaf = ref CollectionsMarshal.GetValueRefOrAddDefault(_leaves, spread, out bool exists);
            if (!exists)
            {
                leaf.Items = [.. Leaf(map._root, spread)];
                leaf.Count = leaf.Items.Length;
            }
            return ref leaf;
        }
    }
}
