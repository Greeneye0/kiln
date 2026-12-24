// SPDX-License-Identifier: MIT
// A field edit of a resource whose list a data rule made longer. The rule's list lies in Kiln's memory, outside the resource, and
// the resource points at it with an offset relative to itself. The edited resource is served at another address: it has to bring
// the list along, or the game follows that offset into whatever lies there.
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace Kiln.Api.Tests;

public partial class ReflectedResourceTests
{
    private static readonly Guid Kit = Guid.Parse("4d622bd9-8170-41b1-822e-d3984b386d95");

    [Fact]
    public void An_edit_brings_the_list_a_rule_made_longer()
    {
        using var memory = _game.NearMemory();
        _game.RuleSetsTags(Sword, (7, 10), (8, 20), (9, 30));
        Assert.Equal(7L, Res(Sword)["tags[0].id"]);                             // reads the rule's moved list before any edit

        var r = Res(Sword);
        Assert.True(r.Set("weight", 8f).Ok);

        Assert.Equal(new long[] { 7, 8, 9 }, r.GetAll<long>("tags", "id"));
        Assert.Equal(new long[] { 10, 20, 30 }, r.GetAll<long>("tags", "weight"));
        Assert.Equal(8.0, r["weight"]);
        Assert.Equal("Sword", r["name"]);
        Assert.Equal(99L, r["extra.power"]);
        Assert.Equal(5L, r["part.x"]);
        FakeGame.AssertTagsInside(r.Bytes, 3);

        Assert.Throws<InvalidDataException>(() => r.Set("tags[0].weight", 11));     // an element of the rule's list is not changed, as before
        Assert.Equal(new long[] { 10, 20, 30 }, r.GetAll<long>("tags", "weight"));
        Assert.True(r.Set("stack", 3).Ok);
        Assert.Equal(new long[] { 7, 8, 9 }, r.GetAll<long>("tags", "id"));
        Assert.Equal(2, r.RestoreAll());
        Assert.Equal(_game.Resources[(Sword, FakeGame.ItemHash, 0)], r.Bytes);      // the game's own, with the rule's list, again
    }

    [Fact]
    public void An_edit_keeps_what_a_rules_list_refers_to()
    {
        using var memory = _game.NearMemory();
        // A config a rule adds: the new list's first element still points at the game's part inside the resource, the second at
        // the part the rule made, outside it.
        var hash = _game.RuleAddsPart(Kit, own: 5, added: 77);
        var r = ReflectedResources.Get(Kit, "Test::Kit")!;
        Assert.Equal(hash, r.Type.Hash);
        Assert.True(r.Set("stack", 4).Ok);
        Assert.Equal(new long[] { 5, 77 }, new[] { (long)r["parts[0].x"]!, (long)r["parts[1].x"]! });

        Assert.Throws<InvalidDataException>(() => r.Set("parts[0].x", 6));
        Assert.Throws<InvalidDataException>(() => r.Set("parts[1].x", 78));
        Assert.Equal(4L, r["stack"]);
    }

    [Fact]
    public void An_edit_is_refused_when_the_rules_list_cannot_be_read()
    {
        using var memory = _game.NearMemory();
        _game.RuleSetsTags(Sword, (7, 10), (8, 20), (9, 30));
        _game.Unreadable = true;
        var before = Res(Sword).Bytes;

        var result = Res(Sword).Set("weight", 8f);

        Assert.Equal(OverrideStatus.Unavailable, result.Status);
        Assert.Contains("'tags'", result.Message);
        Assert.Equal(before, Res(Sword).Bytes);
        Assert.Equal(0, _game.Puts);
        Assert.Empty(Overrides.Active);

        _game.Unreadable = false;
        Assert.True(Res(Sword).Set("weight", 8f).Ok);
    }

    [Fact]
    public void An_edit_takes_the_list_a_rule_set_while_it_was_copied()
    {
        using var memory = _game.NearMemory();
        _game.RuleSetsTags(Sword, (7, 10), (8, 20), (9, 30));
        var once = true;
        _game.BeforeListRead = () =>
        {
            if (!once) return;
            once = false;
            _game.RuleSetsTags(Sword, (1, 1), (2, 2), (3, 3), (4, 4));
        };
        Assert.True(Res(Sword).Set("weight", 8f).Ok);
        Assert.Equal(new long[] { 1, 2, 3, 4 }, Res(Sword).GetAll<long>("tags", "id"));
    }

    [Fact]
    public void An_edit_is_refused_when_where_the_game_reads_the_resource_is_unknown()
    {
        BinaryPrimitives.WriteInt32LittleEndian(_game.Resources[(Sword, FakeGame.ItemHash, 0)].AsSpan(40), 1 << 20);   // tags: far behind it

        var result = Res(Sword).Set("weight", 8f);

        Assert.Equal(OverrideStatus.Unavailable, result.Status);
        Assert.Contains("the list 'tags'", result.Message);
        Assert.Contains("where the game reads the resource was not found", result.Message);
        Assert.Equal(0, _game.Puts);
        Assert.Empty(Overrides.Active);
    }

    [Fact]
    public void An_edit_is_refused_when_a_rule_changes_the_list_each_time_it_is_copied()
    {
        using var memory = _game.NearMemory();
        _game.RuleSetsTags(Sword, (7, 10));
        ushort n = 0;
        _game.BeforeListRead = () => { n++; _game.RuleSetsTags(Sword, (n, n)); };

        var result = Res(Sword).Set("weight", 8f);

        Assert.Equal(OverrideStatus.Unavailable, result.Status);
        Assert.Contains("the list 'tags'", result.Message);
        Assert.Contains("changed the resource each time it was copied", result.Message);
        Assert.Equal(3, n);
        Assert.Equal(0, _game.Puts);
        Assert.Empty(Overrides.Active);
    }

    // A mod registers its resource again with a list that can't be copied: the edits stay on the bytes from before, and the log names the list.
    [Fact]
    public void A_reload_keeps_the_edits_on_the_earlier_bytes_when_a_list_cannot_be_copied()
    {
        var mod = NewMod("editor");
        _game.Register(1, Made, MadeItem());
        As(mod, () => Edit(false, "stack", 20));
        _game.Revoke(1);
        var again = MadeItem(12, "Again");
        BinaryPrimitives.WriteInt32LittleEndian(again.AsSpan(40), 1 << 20);
        _game.Register(2, Made, again);

        Events.Post(new ModReloadedEvent("maker", "1.1.0", true, []));

        Assert.Equal((20L, "Made"), ((long)Res(Made)["stack"]!, (string)Res(Made)["name"]!));
        Assert.True(Backend.Logged($"Warn: overrides: Test::Item {Made}: the changes stay on the bytes from before: the list 'tags'"));
        mod.Retire();
        Assert.Equal(again, _game.Served(Made));
    }

    [Fact]
    public void An_edit_of_a_resource_that_holds_its_lists_copies_nothing_else()
    {
        using var memory = _game.NearMemory();
        var size = Res(Sword).Bytes.Length;
        Assert.True(Res(Sword).Set("tags[1].weight", 21).Ok);
        Assert.Equal(size, Res(Sword).Bytes.Length);
        Assert.Equal(0, _game.MemoryReads);
    }

    [Fact]
    public void Reads_a_list_a_rule_made_longer_without_an_edit()
    {
        using var memory = _game.NearMemory();
        _game.RuleSetsTags(Sword, (7, 10), (8, 20), (9, 30));
        var r = Res(Sword);
        var rawLen = _game.Resources[(Sword, FakeGame.ItemHash, 0)].Length;

        Assert.Equal(3, r.Count("tags"));
        Assert.Equal(7L, r["tags[0].id"]);
        Assert.Equal(9L, r.Get<long>("tags[2].id"));
        Assert.Equal(30L, r.Get<long>("tags[2].weight"));
        Assert.Equal(new long[] { 7, 8, 9 }, r.GetAll<long>("tags", "id"));
        Assert.Equal(new long[] { 10, 20, 30 }, r.GetAll<long>("tags", "weight"));
        Assert.Equal(2, r.FindIndex("tags", "id", 9L));
        Assert.Equal(9L, r.Original("tags[2].id"));
        Assert.Contains("tags[2].id = 9", r.Describe());
        Assert.DoesNotContain("outside the resource", r.Describe());
        Assert.Contains(ReflectedResources.FindByField("Test::Item", "tags[2].id", 9L), x => x.Guid == Sword);
        Assert.Equal(rawLen, r.Bytes.Length);  // Bytes stays the raw served block

        var hash = _game.RuleAddsPart(Kit, own: 5, added: 77);
        var kit = ReflectedResources.Get(Kit, "Test::Kit")!;
        Assert.Equal(hash, kit.Type.Hash);
        Assert.Equal(2, kit.Count("parts"));
        Assert.Equal("Test::PartA", kit.VariantType("parts[0]")?.QualifiedName);
        Assert.Equal("Test::PartA", kit.VariantType("parts[1]")?.QualifiedName);
        Assert.True(kit.IsSet("parts[1]"));
        Assert.Equal(5L, kit["parts[0].x"]);
        Assert.Equal(77L, kit["parts[1].x"]);
    }

    [Fact]
    public void Reads_stay_cheap_when_no_rule_moved_a_list()
    {
        using var memory = _game.NearMemory();
        var r = Res(Sword);

        Assert.Equal(2, r.Count("tags"));
        Assert.Equal(7L, r["tags[0].id"]);
        Assert.Equal(8L, r.Get<long>("tags[1].id"));
        Assert.Equal(new long[] { 7, 8 }, r.GetAll<long>("tags", "id"));
        Assert.Equal(1, r.FindIndex("tags", "id", 8L));
        Assert.Equal(8L, r.Original("tags[1].id"));
        Assert.Contains("tags[1].id = 8", r.Describe());
        Assert.Contains(ReflectedResources.FindByField("Test::Item", "tags[1].id", 8L), x => x.Guid == Sword);
        Assert.Equal(0, _game.MemoryReads);
    }

    [Fact]
    public void Reads_follow_pack_reload_and_rule_takeback_on_a_held_handle()
    {
        using var memory = _game.NearMemory();
        var original = _game.Resources[(Sword, FakeGame.ItemHash, 0)].ToArray();
        var held = Res(Sword);

        _game.RuleSetsTags(Sword, (7, 10), (8, 20), (9, 30));
        Assert.Equal(new long[] { 7, 8, 9 }, held.GetAll<long>("tags", "id"));
        Assert.True(_game.MemoryReads > 0);

        // Pack reloads with a longer list: the same held handle reads the reloaded list.
        _game.RuleSetsTags(Sword, (11, 1), (12, 2), (13, 3), (14, 4));
        Assert.Equal(4, held.Count("tags"));
        Assert.Equal(14L, held["tags[3].id"]);

        // Rule is taken back (restoring the resource's original in-place list): held handle returns to the cheap fast path.
        _game.RestoreRaw(Sword, original);
        var beforeReads = _game.MemoryReads;
        Assert.Equal(2, held.Count("tags"));
        Assert.Equal(new long[] { 7, 8 }, held.GetAll<long>("tags", "id"));
        Assert.Equal(beforeReads, _game.MemoryReads);
        Assert.Throws<ResourcePathMiss>(() => held["tags[2].id"]);

        // An unreadable moved list still throws InvalidDataException, never an internal copy exception.
        _game.RuleSetsTags(Sword, (7, 10), (8, 20), (9, 30));
        _game.Unreadable = true;
        Assert.Throws<InvalidDataException>(() => held["tags[0].id"]);
    }

    private sealed partial class FakeGame
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int DataFn(nint key, nint data, nint length);

        private const int Near = 4096, Room = 3 * Near;   // the resource, then Kiln's memory near it
        private readonly Dictionary<(Guid, uint, uint), nint> _live = new();
        private int _nearUsed;
        public bool Unreadable;
        public Action? BeforeListRead;
        public int MemoryReads;

        /// <summary>Resources lie at an address, and memory is read through this game, until it is disposed.</summary>
        public IDisposable NearMemory()
        {
            Bind<ResourceStore.TableReads>(global::Kiln.Backend.Current.Service("kiln.assets", 1), "ResourceData", new DataFn(Data));
            return new Seam(this);
        }

        private sealed class Seam : IDisposable
        {
            private readonly ResourceCopy.Reader _before = ResourceCopy.Memory;
            public Seam(FakeGame game) => ResourceCopy.Memory = game.ReadLive;
            public void Dispose() => ResourceCopy.Memory = _before;
        }

        // The resource at an address of its own, as the game has it. What a rule allocates goes behind it.
        private unsafe Span<byte> Live((Guid, uint, uint) key)
        {
            if (!_live.TryGetValue(key, out var at))
            {
                at = _live[key] = Alloc(Room);
                _nearUsed = Near;
                Resources[key].CopyTo(new Span<byte>((void*)at, Near));
            }
            return new Span<byte>((void*)at, Room);
        }

        private int Data(nint key, nint data, nint length)
        {
            var k = KeyAt(key);
            if (!_live.TryGetValue(k, out var at)) return 2;
            Marshal.WriteIntPtr(data, at);
            Marshal.WriteIntPtr(length, Resources[k].Length);
            return 0;
        }

        private unsafe bool ReadLive(nint address, Span<byte> into)
        {
            MemoryReads++;
            foreach (var at in _live.Values)
            {
                if (address < at || address + into.Length > at + Room) continue;
                if (address >= at + Near)
                {
                    BeforeListRead?.Invoke();
                    if (Unreadable) return false;
                }
                new ReadOnlySpan<byte>((void*)address, into.Length).CopyTo(into);
                return true;
            }
            return false;
        }

        // kiln.content's rule: a new list in near memory, and the header in the resource pointing at it.
        public void RuleSetsTags(Guid guid, params (ushort Id, ushort Weight)[] tags)
        {
            var key = (guid, ItemHash, 0u);
            var live = Live(key);
            var list = _nearUsed;
            foreach (var (id, weight) in tags)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(live[_nearUsed..], id);
                BinaryPrimitives.WriteUInt16LittleEndian(live[(_nearUsed + 2)..], weight);
                _nearUsed += 4;
            }
            Header(live, 40, list, tags.Length);
            Resources[key] = live[..Resources[key].Length].ToArray();
        }

        // Rule taken back: restores the original in-place bytes in both the live block and the served copy.
        public void RestoreRaw(Guid guid, byte[] original)
        {
            var key = (guid, ItemHash, 0u);
            var live = Live(key);
            original.CopyTo(live);
            Resources[key] = original.ToArray();
        }

        // A Test::Kit {stack, parts} with one part, and a rule that adds another: the list is the rule's, its first element still
        // points at the resource's own part.
        public uint RuleAddsPart(Guid guid, int own, int added)
        {
            var list = Add("BlobArray<BlobVariant<Test::Part>>", GameTypeKind.BlobArray, 8, inner: _byName["BlobVariant<Test::Part>"]);
            Add("Test::Kit", GameTypeKind.Struct, 12, fields: [("stack", _byName["i32"], 0), ("parts", list, 4)]);
            var key = (guid, Fnv("Test::Kit"), 0u);
            var bytes = new byte[28];                                                // the struct, its list of one, that one's value
            BinaryPrimitives.WriteInt32LittleEndian(bytes, 1);
            Header(bytes, 4, 12, 1);
            Part(bytes, 12, 24, own);
            Resources[key] = bytes;

            var live = Live(key);
            var at = _nearUsed;
            Part(live, at, 24, own);
            Part(live, at + 12, at + 24, added);
            _nearUsed += 28;
            Header(live, 4, at, 2);
            Resources[key] = live[..bytes.Length].ToArray();
            return key.Item2;
        }

        private static void Header(Span<byte> d, int at, int data, int count)
        {
            BinaryPrimitives.WriteInt32LittleEndian(d[at..], data - at);
            BinaryPrimitives.WriteInt32LittleEndian(d[(at + 4)..], count);
        }

        private static void Part(Span<byte> d, int at, int value, int x)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(d[at..], Fnv("Test::PartA"));
            Header(d, at + 4, value, 4);
            BinaryPrimitives.WriteInt32LittleEndian(d[value..], x);
        }

        public static void AssertTagsInside(byte[] served, int count)
        {
            var start = 40 + BinaryPrimitives.ReadInt32LittleEndian(served.AsSpan(40));
            Assert.Equal(count, BinaryPrimitives.ReadInt32LittleEndian(served.AsSpan(44)));
            Assert.InRange(start, 64, served.Length - 4 * count);
        }
    }
}
