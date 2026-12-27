// SPDX-License-Identifier: MIT
// One character with one storage in several worlds: every world is closed and read from its files again between two visits.
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

public sealed partial class PlayerStorageStoreTests
{
    /// <summary>One stack in a storage. <paramref name="Wear"/> (0: none) is the durability of an item that has one.</summary>
    private readonly record struct Stack(int Item, int Count = 1, int Wear = 0)
    {
        public static implicit operator Stack(int item) => new(item);

        internal JsonNode Row(int slot)
        {
            var bytes = new byte[Wear == 0 ? 8 : 16];
            bytes[0] = (byte)slot;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(1), (uint)Item);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(5), (ushort)Count);
            if (Wear != 0)
            {
                bytes[7] = 2;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), (uint)Wear);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12), 100);
            }
            return PlayerStorageDocument.Mirror(new JsonObject { ["s"] = slot, ["b64"] = Convert.ToBase64String(bytes) }, bytes);
        }

        internal static Stack Of(JsonNode record)
        {
            var bytes = Convert.FromBase64String(record["b64"]!.GetValue<string>());
            return new((int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(1)),
                System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(5)),
                (bytes[7] & 2) != 0 ? (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8)) : 0);
        }
    }

    private static JsonObject Stored(string key, params Stack[] stacks) => new()
    {
        [key] = new JsonObject { ["slots"] = 64, ["refs"] = new JsonObject(), ["records"] = new JsonArray(stacks.Select((s, slot) => s.Row(slot)).ToArray()) },
    };

    /// <summary>A full chest of 64 items.</summary>
    private static Stack[] Many(int first) => [.. Enumerable.Range(0, 64).Select(i => new Stack(first + i, 1, 50))];

    private static Stack[] StacksOf(JsonObject? bags) => (bags ?? []).SelectMany(b => b.Value!["records"]!.AsArray()).Select(r => Stack.Of(r!)).ToArray();

    /// <summary>One character and the worlds it plays in (a session of the hosting player writes the player's file directly).</summary>
    private sealed class Traveller : IDisposable
    {
        private readonly InstanceHarness _h = new(Id("a"));
        private readonly HostedSession _player = new();
        private readonly Dictionary<string, (string Root, uint Saves)> _worlds = [];
        private readonly Func<NetPeer, CharUpdate, bool> _sender = CharacterSync.UpdateSender;
        private string _at = "";
        private bool _server, _lost;

        /// <summary>A server's update reaches the player's file (as <c>OnUpdate</c> writes it) unless it is lost on the way.</summary>
        internal Traveller() => CharacterSync.UpdateSender = (_, u) =>
        {
            if (!_lost) CharacterSidecar.Apply(Key.Id, u.Revision, u.Changes!, null);
            return true;
        };

        internal readonly Persist Native = new() { Frozen = null, Definitions = new() { ["mod:bag"] = 64, ["mod:belt"] = 64 } };

        internal static string Id(string world) => new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(world))).ToString();

        internal CharacterKey Key => _player.Character;

        /// <summary>What the game holds in the storages now, and beside them; and the character's backpack by name.</summary>
        internal JsonObject Live = [], Parked = [];
        internal string Backpack = "new";

        /// <summary>Whether the worlds take storage from a player's copy at all.</summary>
        internal bool Trusted = true;

        internal Stack[] Held => StacksOf(Parked);

        internal static PlayerStorageStore Store => InstanceHarness.Store.Storage;

        /// <summary>The world opens from its files and the character joins it with their backpack.</summary>
        /// <param name="old">Nothing in the world's records of the storage says more than an older Kiln wrote.</param>
        /// <param name="answers">The player's copy comes in time.</param>
        /// <param name="server">A server the player joins, not a world they host: their file gets what reaches them.</param>
        internal void Enter(string world, bool old = false, bool answers = true, bool server = false)
        {
            _server = server;
            SavesRuntime.EndSession();
            if (!_worlds.TryGetValue(world, out var w)) w = (Path.Combine(_h.Root, world), 0);
            Directory.CreateDirectory(Path.Combine(w.Root, "manifests"));
            Directory.CreateDirectory(Path.Combine(w.Root, "blobs"));
            InstanceHarness.OpenFolder(w.Root, Id(world));
            _h.World = new FakeInstanceWorld();
            InstanceHarness.Store.Instances.World = _h.World;
            if (w.Saves > 0) typeof(WorldStore).GetMethod("Load", Hidden)!.Invoke(InstanceHarness.Store, [w.Saves, 1000 + w.Saves]);
            InstanceHarness.Store.Instances.StartMatching();
            (_at, _worlds[world]) = (world, w);
            if (old) Forget();
            Store.Native = Native;
            Native.JoinWitness = Backpack;
            CharacterSync.Returned(Key);
            var type = _player.Session.GetType();
            var next = Activator.CreateInstance(type, Hidden, null, [Key, new EntityId(1), "hosted player"], null)!;
            type.GetField("Local")!.SetValue(next, !server);
            if (server) type.GetField("Peer")!.SetValue(next, ReadyPeer());
            type.GetField("StorageTrusted")!.SetValue(next, Trusted);
            HostedSession.Sessions[1u] = next;
            typeof(HostedSession).GetField("Session", Hidden)!.SetValue(_player, next);
            if (answers) Offer(_player);
            else
            {
                TimeOut(WindowOf(_player));
                typeof(CharacterSync).GetMethod("RestoreStorage", Hidden)!.Invoke(null, [next]);
            }
            Live = (JsonObject)Native.Restored!.DeepClone();
            Parked = (JsonObject)Native.Parked!.DeepClone();
        }

        internal void Answer() => Offer(_player);

        /// <summary>Leaves out what only this version writes about the player's copy.</summary>
        private void Forget()
        {
            if (InstanceHarness.Store.FindBundle(PlayerStorageStore.Prefix + Key.Text)?.Keys.GetValueOrDefault(PlayerStorageStore.Key) is { Json: { } json } slot)
                slot.Json = Older(json);
        }

        internal static string Older(string json)
        {
            var document = JsonNode.Parse(json)!.AsObject();
            foreach (var name in new[] { "seen", "shared", "by", "arrived" }) document.Remove(name);
            return document.ToJsonString();
        }

        internal void Put(string key, params Stack[] stacks) => Live[key] = Stored(key, stacks)[key]!.DeepClone();

        /// <summary>A world save. <paramref name="arrives"/> false: its update never reaches the player's file.</summary>
        internal void Save(bool arrives = true)
        {
            var before = File;
            // (the game's side knows the bytes of a record, nothing else in it)
            var parked = (JsonObject)Parked.DeepClone();
            foreach (var record in parked.SelectMany(b => b.Value!["records"]!.AsArray()).OfType<JsonObject>())
                foreach (var name in record.Select(r => r.Key).Where(k => k is not ("s" or "b64" or "item" or "n")).ToArray()) record.Remove(name);
            Native.Frozen = new(Backpack, (JsonObject)Live.DeepClone(), parked);
            _lost = !arrives;
            Commit();
            _lost = false;
            if (!arrives && !_server) File = before;
        }

        private void Commit()
        {
            var w = _worlds[_at];
            _worlds[_at] = w with { Saves = w.Saves + 1 };
            _h.Save(w.Saves + 1);
            CharacterSync.OnWorldSaving(SaveReason.Request);
            SaveWriter.Shared.Drain("test");
        }

        /// <summary>The player leaves a server, whose leave save captures the storage (<paramref name="arrives"/> false: it
        /// never gets there). The server saves once more without them.</summary>
        /// <param name="closed">Kiln saw them gone before that save was written: the visit closes first and the storage goes
        /// alone. Else it is the last update of a visit that is still open.</param>
        /// <returns>The number of the leave save.</returns>
        internal uint LeaveServer(bool arrives = true, bool closed = true)
        {
            if (closed) Leave();
            Save(arrives);
            if (!closed)
            {
                _lost = !arrives;
                Leave();
                _lost = false;
            }
            var save = _worlds[_at].Saves;
            Native.Frozen = null;
            Commit();
            return save;
        }

        internal void Leave()
        {
            Close(_player.Session);
            HostedSession.Sessions.Clear();
            SaveWriter.Shared.Drain("test");
        }

        /// <summary>So many saves in a row, each with other items in the storage and another backpack.</summary>
        internal void Play(int saves, int from = 1000)
        {
            for (var i = 0; i < saves; i++)
            {
                Put("mod:bag", from + i);
                Backpack = $"{_at} {from + i}";
                Save();
            }
        }

        /// <summary>The storage in the player's own file.</summary>
        internal string? File
        {
            get => CharacterSidecar.Load(Key.Id).Mods.GetValueOrDefault("kiln-items")?.GetValueOrDefault("storage");
            set
            {
                CharacterSidecar.Apply(Key.Id, CharacterSidecar.Load(Key.Id).Revision,
                    new() { ["kiln-items"] = new() { ["storage"] = value is null ? null : JsonDocument.Parse(value).RootElement } }, null);
                Assert.Equal(value is null, File is null);
            }
        }

        /// <summary>An admin puts the world back to its save number <paramref name="save"/>.</summary>
        internal void Restored(string world, uint save) => _worlds[world] = _worlds[world] with { Saves = save };

        public void Dispose()
        {
            CharacterSync.UpdateSender = _sender;
            ((System.Collections.IList)typeof(CharacterSync).GetField("Leaving", Hidden)!.GetValue(null)!).Clear();
            _player.Dispose();
            Store.Native = null;
            _h.Dispose();
        }
    }

    // ---- ordinary travel holds nothing ----

    [Theory]
    [InlineData(1, false)]
    [InlineData(7, false)]
    [InlineData(8, false)]
    [InlineData(9, false)]
    [InlineData(40, false)]
    [InlineData(1, true)]
    [InlineData(9, true)]
    [InlineData(40, true)]
    public void Between_two_worlds_the_storage_is_one_and_nothing_is_ever_held(int saves, bool old)
    {
        using var p = new Traveller();
        for (var visit = 0; visit < 5; visit++)
        {
            p.Enter(visit % 2 == 0 ? "a" : "b", old);
            Assert.Equal(visit == 0 ? [] : [new Stack(visit * 1000 + saves - 1)], StacksOf(p.Live));  // what the last world had
            Assert.Empty(p.Held);
            p.Play(saves, (visit + 1) * 1000);
            p.Leave();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]  // the backpack changes at every save: the same items under many numbers
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void A_storage_nobody_touches_for_forty_saves_is_never_held(bool backpack, bool old)
    {
        using var p = new Traveller();
        p.Enter("a");
        p.Put("mod:bag", 1, 2);
        for (var visit = 0; visit < 4; visit++)
        {
            for (var i = 0; i < 40; i++)
            {
                if (backpack) p.Backpack = $"{visit} {i}";
                p.Save();
            }
            p.Leave();
            p.Enter(visit % 2 == 0 ? "b" : "a", old);
            Assert.Equal([1, 2], StacksOf(p.Live));
            Assert.Empty(p.Held);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_storage_so_big_that_only_a_few_pairs_fit_the_players_copy_is_not_held(bool old)
    {
        // About 45 KB a pair: the copy of 128 KiB has two of them.
        using var p = new Traveller();
        for (var i = 0; i < 6; i++) p.Native.Definitions[$"mod:chest{i}"] = 64;
        p.Enter("a");
        for (var i = 0; i < 6; i++) p.Put($"mod:chest{i}", Many(1000 * i + 1));
        p.Backpack = "packed";
        p.Save();
        p.Leave();
        p.Enter("b");
        for (var i = 0; i < 5; i++)
        {
            p.Put("mod:chest0", Many(10000 + 100 * i));
            p.Backpack = $"b {i}";
            p.Save();
        }
        p.Leave();
        Assert.True(JsonNode.Parse(p.File!)!["history"]!.AsArray().Count < 8);
        p.Enter("a", old);
        Assert.Equal(384, StacksOf(p.Live).Length);
        Assert.Empty(p.Held);
    }

    [Fact]
    public void What_the_player_brought_to_a_first_visit_was_theirs_although_no_update_followed()
    {
        using var p = new Traveller();
        p.Enter("a");
        p.Put("mod:bag", 1, 2);
        p.Save();
        p.Leave();
        p.Enter("b");
        p.Save(arrives: false);  // gone before the first save's update could reach them
        p.Leave();
        p.Enter("a");
        p.Play(12);  // both items were used up here
        p.Leave();
        p.Enter("b");
        Assert.Empty(p.Held);
    }

    [Fact]
    public void Worn_moved_and_split_stacks_are_still_the_same_items()
    {
        using var p = new Traveller();
        p.Enter("a");
        p.Put("mod:bag", new Stack(1, 1, 90), new Stack(2, 100), 3);
        p.Backpack = "stored";
        p.Save();
        p.Put("mod:bag", new Stack(1, 1, 60), new Stack(2, 40), new Stack(2, 60));
        p.Put("mod:belt", 3);
        p.Backpack = "left";
        p.Save(arrives: false);
        p.Leave();
        p.Backpack = "stored";
        p.Enter("b");
        p.Play(2);
        p.Leave();
        p.Enter("a");
        Assert.Empty(p.Held);
    }

    [Fact]
    public void Of_a_stack_that_grew_only_what_was_added_is_held()
    {
        using var p = new Traveller();
        p.Enter("a");
        p.Put("mod:bag", new Stack(2, 100), new Stack(1, 1, 90));
        p.Backpack = "stored";
        p.Save();
        p.Put("mod:bag", new Stack(2, 130), new Stack(1, 1, 90), new Stack(1, 1, 80));
        p.Backpack = "left";
        p.Save(arrives: false);
        p.Leave();
        p.Backpack = "stored";
        p.Enter("b");
        p.Play(1);
        p.Leave();
        p.Enter("a");
        Assert.Equal([new Stack(2, 30), new Stack(1, 1, 80)], p.Held.OrderByDescending(s => s.Count));
        var row = p.Parked["mod:bag"]!["records"]!.AsArray().First(r => Stack.Of(r!).Item == 2)!;
        Assert.Equal(30, row["n"]!.GetValue<int>());  // the readable copy says the same
    }

    // ---- what never reached the player's copy is held, once ----

    [Theory]
    [InlineData(1)]
    [InlineData(12)]
    public void What_went_in_after_the_last_update_that_arrived_is_held_however_long_they_were_away(int saves)
    {
        using var p = new Traveller();
        p.Enter("a");
        p.Put("mod:bag", 1);
        p.Backpack = "one";
        p.Save();
        p.Put("mod:bag", 1, 2);
        p.Backpack = "two";
        p.Save(arrives: false);
        p.Leave();
        p.Enter("b");
        Assert.Equal([1], StacksOf(p.Live));
        p.Play(saves);
        p.Leave();
        for (var visit = 0; visit < 2; visit++)
        {
            p.Enter("a");
            Assert.Equal([2], p.Held);
            p.Leave();
        }
        // it goes along with the player's copy, and no world holds it twice
        p.Enter("a");
        p.Play(3, 2000);
        p.Leave();
        p.Enter("b");
        Assert.Equal([2], p.Held);
        p.Play(12, 3000);
        p.Leave();
        p.Enter("a");
        Assert.Equal([2], p.Held);
        // released in one world, it is not held in the other
        p.Parked = [];
        p.Play(12, 4000);
        p.Leave();
        p.Enter("b");
        Assert.Empty(p.Held);
    }

    [Fact]
    public void The_same_backpack_under_the_same_number_in_another_world_says_nothing()
    {
        using var p = new Traveller();
        p.Enter("a");
        p.Put("mod:bag", 1);
        p.Backpack = "one";
        p.Save();
        p.Put("mod:bag", 1, 2);
        p.Backpack = "two";
        p.Save(arrives: false);
        p.Leave();
        p.Enter("b");
        p.Save();  // nothing changed yet: the backpack of the last save there, and the next number too
        p.Play(2);
        p.Leave();
        p.Enter("a");
        Assert.Equal([2], p.Held);
    }

    [Fact]
    public void An_item_taken_out_and_put_back_is_held_when_only_the_taking_out_arrived()
    {
        using var p = new Traveller();
        p.Enter("a");
        p.Put("mod:bag", 1, 2);
        p.Backpack = "stored";
        p.Save();
        p.Put("mod:bag", 1);
        p.Backpack = "taken out";
        p.Save();
        p.Put("mod:bag", 1, 2);
        p.Backpack = "put back";
        p.Save(arrives: false);
        p.Leave();
        p.Enter("b");
        Assert.Equal([1], StacksOf(p.Live));
        p.Play(2);
        p.Leave();
        p.Enter("a");
        Assert.Equal([2], p.Held);
    }

    [Fact]
    public void A_visit_without_any_answer_holds_all_of_its_storage_when_the_players_copy_counts_again()
    {
        using var p = new Traveller();
        p.Enter("home");
        p.Play(12);
        p.Leave();
        p.Enter("a", answers: false);
        p.Put("mod:bag", 5, 6);
        p.Backpack = "guest";
        for (var i = 0; i < 40; i++) p.Save();
        p.Leave();
        p.Enter("home");
        p.Play(2, 2000);
        p.Leave();
        p.Enter("a");
        Assert.Equal([2001], StacksOf(p.Live));
        Assert.Equal([5, 6], p.Held);
    }

    [Fact]
    public void A_visit_of_many_saves_after_the_last_update_still_knows_what_the_player_had()
    {
        using var p = new Traveller();
        p.Enter("a");
        p.Put("mod:bag", 1, 2);
        p.Backpack = "stored";
        p.Save();
        // From here on it is more than fits the player's copy (128 KiB), and no update goes out any more. This world's own
        // records (1 MiB) have room for a few saves of it.
        for (var i = 0; i < 24; i++) p.Native.Definitions[$"mod:chest{i}"] = 64;
        for (var i = 0; i < 24; i++) p.Put($"mod:chest{i}", Many(1000 * (i + 1)));
        for (var i = 0; i < 12; i++)
        {
            p.Put("mod:bag", 1, 2, 3, 100 + i);
            p.Backpack = $"long {i}";
            p.Save();
        }
        Assert.DoesNotContain("long", p.File);
        p.Leave();
        p.Enter("b");
        Assert.Equal([1, 2], StacksOf(p.Live));
        p.Play(12);
        p.Leave();
        p.Enter("a");
        Assert.Equal([3, 111], StacksOf(new() { ["mod:bag"] = p.Parked["mod:bag"]!.DeepClone() }));
        Assert.Equal(24 * 64 + 2, p.Held.Length);
    }

    [Fact]
    public void A_world_put_back_to_an_older_save_holds_nothing_the_players_copy_went_past()
    {
        using var p = new Traveller();
        p.Enter("a");
        p.Put("mod:bag", 1);
        p.Backpack = "one";
        p.Save();
        p.Put("mod:bag", 1, 2);
        p.Backpack = "two";
        p.Save(arrives: false);
        p.Put("mod:bag", 3);
        p.Backpack = "three";
        p.Save();
        p.Leave();
        p.Restored("a", 2);
        p.Enter("b");
        p.Play(12);
        p.Leave();
        p.Enter("a");
        Assert.Empty(p.Held);
    }

    // ---- the limits of the player's copy ----

    [Fact]
    public void Held_items_that_do_not_fit_the_players_copy_stay_on_this_server_and_the_storage_still_travels()
    {
        using var p = new Traveller();
        for (var i = 0; i < 12; i++) p.Native.Definitions[$"mod:chest{i}"] = 64;
        p.Enter("home");
        for (var i = 0; i < 8; i++) p.Put($"mod:chest{i}", Many(1000 * i + 1));
        p.Backpack = "home";
        p.Save();
        p.Leave();
        p.Enter("a", answers: false);
        for (var i = 4; i < 12; i++) p.Put($"mod:chest{i}", Many(10000 * i));
        p.Backpack = "guest";
        p.Save();
        p.Leave();
        p.Backpack = "home";
        p.Enter("a");
        Assert.Equal((512, 512), (StacksOf(p.Live).Length, p.Held.Length));
        for (var round = 0; round < 2; round++)
        {
            for (var i = 0; i < 3; i++)
            {
                p.Put("mod:bag", 7 + i);
                p.Backpack = $"here {round} {i}";
                p.Save();
                Assert.Null(Traveller.Store.Failure);
                Assert.Contains(p.Backpack, p.File);  // the storage goes home
            }
            p.Leave();
            p.Enter("b");
            Assert.Empty(p.Held);
            p.Play(3, 500);
            p.Leave();
            p.Enter("a");
            Assert.Equal(512, p.Held.Length);  // and what is held is still here, once
        }
    }

    // ---- items that only wait for their mod ----

    [Fact]
    public void Items_that_only_wait_for_their_mod_come_back_with_it_although_held_ones_lie_with_them()
    {
        using var p = new Traveller();
        p.Enter("a");
        p.Put("mod:bag", 1, 2);
        p.Backpack = "one";
        p.Save();
        p.Put("mod:bag", 1, 2, 9);
        p.Backpack = "two";
        p.Save(arrives: false);
        p.Leave();
        p.Native.Definitions.Remove("mod:bag");
        p.Enter("a");  // this server's storage counts: nothing is held yet, all of it waits
        Assert.Equal([1, 2, 9], p.Held.OrderBy(s => s.Item));
        p.Leave();
        p.Enter("b");
        p.Backpack = "b";
        p.Save();
        p.Leave();
        p.Enter("a");
        Assert.Equal([1, 2, 9], p.Held.OrderBy(s => s.Item));  // no mod: one bag, and only one of the three is for an admin
        p.Backpack = "a again";
        p.Save();
        p.Leave();
        p.Native.Definitions["mod:bag"] = 64;
        p.Enter("a");
        Assert.Equal([1, 2], StacksOf(p.Live).OrderBy(s => s.Item));
        Assert.Equal([9], p.Held);
    }

    [Fact]
    public void When_the_whole_storage_is_held_what_waited_for_its_mod_is_held_too()
    {
        using var p = new Traveller();
        p.Enter("a");
        p.Put("mod:bag", 1);
        p.Backpack = "one";
        p.Save();
        p.Put("mod:bag", 1, 9);
        p.Backpack = "two";
        p.Save(arrives: false);
        p.Leave();
        p.Native.Definitions.Remove("mod:bag");
        p.Enter("b");
        p.Backpack = "b";
        p.Save();
        p.Leave();
        p.Enter("a");  // 1 waits for its mod, 9 is held, in one bag
        p.Backpack = "a again";
        p.Save();
        p.Leave();
        p.Enter("b");
        p.Backpack = "b again";
        p.Save();
        p.Leave();
        // The server stops taking players' copies, and the backpack is one it has never seen: 1 may be in there by now.
        p.Trusted = false;
        p.Backpack = "changed outside";
        p.Enter("a");
        p.Save();
        p.Leave();
        p.Native.Definitions["mod:bag"] = 64;
        p.Enter("a");
        Assert.Empty(StacksOf(p.Live));
        Assert.Equal([1, 9], p.Held.OrderBy(s => s.Item));
    }
}
