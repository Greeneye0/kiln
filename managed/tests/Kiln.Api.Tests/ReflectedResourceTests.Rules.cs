// SPDX-License-Identifier: MIT
// Field edits with kiln.content's data rules (kiln.internal.resource_rules, ResourceRules): the bytes the edits go on are read
// without rules, every edit of a resource is put through kiln.content with its own number, a refusal names the list, the last
// edit given back tells kiln.content, and a resource its mod registers again is forgotten and put anew. Without the table, or
// when it can't say for a resource, the earlier path (ResourceCopy and a put of the whole bytes) is taken. The composing itself
// is native/services/content/tests/resource_rules_test.cpp's; the fake table here composes the edits alone.
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace Kiln.Api.Tests;

public partial class ReflectedResourceTests
{
    private static (Guid, uint, uint) KeyOf(Guid g) => (g, FakeGame.ItemHash, 0);

    // A Sword a data rule made heavier (5 instead of 2.5): what the game reads now.
    private void RuleDoublesSwordWeight(FakeRules rules)
    {
        var withRule = FakeGame.Item(id: 0x43108313, stack: 1, weight: 5f, rarity: 3, flag: true, reference: Target, name: "Sword",
            tags: [(7, 10), (8, 20)], extraPower: 99, partX: 5);
        _game.PutOver(55, KeyOf(Sword), withRule);
        rules.WithoutRules[KeyOf(Sword)] = _game.Resources[KeyOf(Sword)];
    }

    [Fact]
    public void With_kiln_content_edits_go_on_the_bytes_without_rules()
    {
        using var rules = new FakeRules(_game, Backend);
        RuleDoublesSwordWeight(rules);
        Assert.Equal(5.0, Res(Sword)["weight"]);                                    // a read is what the game reads, as before

        var result = Res(Sword).Set("stack", 3);

        Assert.True(result.Ok, result.Message);
        Assert.Contains("(was 1)", result.Message);
        var put = Assert.Single(rules.Puts);
        Assert.Equal(_game.Resources[KeyOf(Sword)], put.Original);                  // without the rule's 5
        var edit = Assert.Single(put.Edits);
        Assert.Equal(4u, edit.Offset);
        Assert.Equal(BitConverter.GetBytes(3), edit.Bytes);
        Assert.True(edit.Id > 0);
        Assert.Equal(0, _game.Puts);                                                // nothing put past kiln.content
        Assert.Equal(2.5, Res(Sword).Original("weight"));                           // the value the rules work on
        var reads = rules.Reads;

        Assert.True(Res(Sword).Set("weight", 8f).Ok);
        Assert.Equal(2, rules.Puts[^1].Edits.Count);                                // every edit each time, each with its own number
        Assert.Equal(edit.Id, rules.Puts[^1].Edits[0].Id);
        Assert.Equal(reads, rules.Reads);                                           // read with the first edit only
        Assert.Equal(8.0, Res(Sword)["weight"]);
    }

    [Fact]
    public void An_edit_in_a_list_a_rule_replaced_is_refused_naming_it()
    {
        using var rules = new FakeRules(_game, Backend)
        {
            Refuse = "the field lies in the list 'tags', which a data rule replaced: the game reads the rule's list",
        };
        var before = _game.Served(Sword);

        var result = Res(Sword).Set("tags[0].weight", 11);

        Assert.Equal(OverrideStatus.Unavailable, result.Status);
        Assert.Contains("the list 'tags'", result.Message);
        Assert.Empty(Overrides.Active);
        Assert.Equal(before, _game.Served(Sword));
        Assert.Equal(0u, Assert.Single(rules.Removes).Flags);                      // back to what was served before the call
    }

    [Fact]
    public void A_list_kiln_content_cannot_read_refuses_the_edit()
    {
        using var rules = new FakeRules(_game, Backend) { ReadResult = 1, ReadWhy = "the list 'tags' could not be read there" };

        var result = Res(Sword).Set("stack", 3);

        Assert.Equal(OverrideStatus.Unavailable, result.Status);
        Assert.Contains("the list 'tags' could not be read there", result.Message);
        Assert.Empty(rules.Puts);
        Assert.Equal(0, _game.Puts);
        Assert.Empty(Overrides.Active);
    }

    [Fact]
    public void Two_mods_edit_one_resource_and_give_their_fields_back()
    {
        using var rules = new FakeRules(_game, Backend);
        var a = NewMod("a");
        var b = NewMod("b");
        As(a, () => Assert.True(Res(Sword).Set("stack", 3).Ok));
        As(b, () => Assert.True(Res(Sword).Set("weight", 8f).Ok));
        var bs = rules.Puts[^1].Edits[1];

        a.Retire();
        var left = Assert.Single(rules.Puts[^1].Edits);
        Assert.Equal((bs.Id, bs.Offset), (left.Id, left.Offset));                  // b's edit keeps its number
        Assert.Equal(1L, Res(Sword)["stack"]);
        Assert.Equal(8.0, Res(Sword)["weight"]);
        Assert.Empty(rules.Removes);

        b.Retire();
        Assert.Equal(0u, Assert.Single(rules.Removes).Flags);                      // kiln.content decides how long the rules stay
        Assert.Equal(_game.Resources[KeyOf(Sword)], _game.Served(Sword));
        Assert.Empty(Overrides.Active);
    }

    [Fact]
    public void When_kiln_content_cannot_say_the_served_bytes_are_copied_as_before()
    {
        using var rules = new FakeRules(_game, Backend) { ReadResult = 3 };      // a type outside its reflection, say

        Assert.True(Res(Sword).Set("stack", 3).Ok);

        Assert.Empty(rules.Puts);
        Assert.Equal(1, _game.Puts);
        Assert.Equal(3L, Res(Sword)["stack"]);
    }

    [Fact]
    public void A_resource_its_mod_registers_again_is_forgotten_and_put_anew()
    {
        using var rules = new FakeRules(_game, Backend);
        var maker = NewMod("maker");
        var other = NewMod("other");
        _game.Register(1, Made, MadeItem());
        As(other, () => Edit(false, "stack", 20));
        Assert.Single(rules.Puts);

        maker.Retire();
        _game.Revoke(1);
        maker = NewMod("maker");
        _game.Register(2, Made, MadeItem(12, "Again"));
        Events.Post(new ModReloadedEvent("maker", "1.1.0", true, []));

        Assert.Equal(1u, Assert.Single(rules.Removes).Flags);                      // forgotten: its record goes now
        Assert.Equal(MadeItem(12, "Again"), rules.Puts[^1].Original);
        Assert.Equal(20L, Res(Made)["stack"]);
        Assert.Equal("Again", Res(Made)["name"]);
        other.Retire();
        maker.Retire();
    }

    private sealed partial class FakeGame
    {
        /// <summary>An override of another owner (a data rule's bytes, say), as kiln.assets serves it.</summary>
        public void PutOver(ulong owner, (Guid, uint, uint) key, byte[] bytes) => Place(owner, key, bytes, 2);

        public void TakeOff(ulong owner, (Guid, uint, uint) key) => Overrides.RemoveAll(o => o.Owner == owner && o.Key == key);

        internal static (Guid, uint, uint) Key(nint key)
        {
            var bytes = new byte[16];
            Marshal.Copy(key, bytes, 0, 16);
            return (new Guid(bytes), (uint)Marshal.ReadInt32(key, 16), (uint)Marshal.ReadInt32(key, 20));
        }
    }

    // kiln.internal.resource_rules over the fake kiln.assets: read gives the bytes without rules (WithoutRules, else what is
    // served; of a resource with edits, those bytes with its edits), put serves the original with the edits for the owner.
    private sealed class FakeRules : IDisposable
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadFn(nint key, nint buffer, nuint capacity, nint outLength, nint why, nuint whyCap);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PutFn(ulong owner, nint key, nint original, nuint length, nint edits, nuint count, nint why, nuint whyCap);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int RemoveFn(ulong owner, nint key, uint flags);

        public sealed record Edit(ulong Id, uint Offset, byte[] Bytes);
        public sealed record Put(ulong Owner, (Guid, uint, uint) Key, byte[] Original, List<Edit> Edits);

        private readonly FakeGame _game;
        private readonly nint _table;
        private readonly List<Delegate> _keep = [];
        private readonly FakeServiceRegistration _registration;
        private readonly Dictionary<(Guid, uint, uint), byte[]> _clean = new();

        public readonly Dictionary<(Guid, uint, uint), byte[]> WithoutRules = new();
        public readonly List<Put> Puts = [];
        public readonly List<(ulong Owner, (Guid, uint, uint) Key, uint Flags)> Removes = [];
        public int Reads;
        public int ReadResult;          // not 0: read answers this, with ReadWhy
        public string ReadWhy = "";
        public string? Refuse;          // put refuses with this

        public FakeRules(FakeGame game, FakeBackend backend)
        {
            _game = game;
            var size = Marshal.SizeOf<ResourceRules.Table>();
            _table = Marshal.AllocHGlobal(size);
            Marshal.WriteInt32(_table, 0, size);
            Marshal.WriteInt32(_table, 4, (int)ResourceRules.Version);
            Bind("Read", new ReadFn(Read));
            Bind("Put", new PutFn(PutCall));
            Bind("Remove", new RemoveFn(Remove));
            _registration = new FakeServiceRegistration(backend.Tables, ResourceRules.Name, _table);
        }

        private void Bind(string member, Delegate fn)
        {
            _keep.Add(fn);
            Marshal.WriteIntPtr(_table, (int)Marshal.OffsetOf<ResourceRules.Table>(member), Marshal.GetFunctionPointerForDelegate(fn));
        }

        private static void Say(nint why, nuint cap, string text)
        {
            if (why == 0 || cap == 0) return;
            var b = System.Text.Encoding.UTF8.GetBytes(text);
            var n = Math.Min(b.Length, (int)cap - 1);
            Marshal.Copy(b, 0, why, n);
            Marshal.WriteByte(why, n, 0);
        }

        private int Read(nint key, nint buffer, nuint capacity, nint outLength, nint why, nuint whyCap)
        {
            Reads++;
            if (ReadResult != 0)
            {
                Say(why, whyCap, ReadWhy);
                return ReadResult;
            }
            var k = FakeGame.Key(key);
            var bytes = _clean.GetValueOrDefault(k) ?? WithoutRules.GetValueOrDefault(k) ?? _game.ServedAt(k).Bytes;
            if (bytes == null) return 2;
            Marshal.WriteIntPtr(outLength, bytes.Length);
            if (capacity < (nuint)bytes.Length) return 5;
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
            return 0;
        }

        private int PutCall(ulong owner, nint key, nint original, nuint length, nint edits, nuint count, nint why, nuint whyCap)
        {
            var k = FakeGame.Key(key);
            var bytes = new byte[(int)length];
            Marshal.Copy(original, bytes, 0, bytes.Length);
            var list = new List<Edit>();
            for (var i = 0; i < (int)count; i++)
            {
                var row = edits + i * 24;
                var e = new byte[Marshal.ReadInt32(row, 12)];
                Marshal.Copy(Marshal.ReadIntPtr(row, 16), e, 0, e.Length);
                list.Add(new Edit((ulong)Marshal.ReadInt64(row, 0), (uint)Marshal.ReadInt32(row, 8), e));
            }
            Puts.Add(new Put(owner, k, bytes, list));
            if (Refuse != null)
            {
                Say(why, whyCap, Refuse);
                return 1;
            }
            var served = (byte[])bytes.Clone();
            foreach (var e in list) e.Bytes.CopyTo(served, (int)e.Offset);
            _game.PutOver(owner, k, served);
            _clean[k] = served;
            return 0;
        }

        private int Remove(ulong owner, nint key, uint flags)
        {
            var k = FakeGame.Key(key);
            Removes.Add((owner, k, flags));
            _game.TakeOff(owner, k);
            _clean.Remove(k);
            return 0;
        }

        public void Dispose()
        {
            _registration.Dispose();
            Marshal.FreeHGlobal(_table);
            GC.KeepAlive(_keep);
        }
    }
}
