// SPDX-License-Identifier: MIT
// Item data between worlds (Persist.Carried) end to end, through the production paths: kiln.items.storage's carried_map row
// (the TestKit fake, 136-byte table), PlayerStorageNative's captures-done staging, WorldStore's stage, writer and commit,
// CarriedStore's publication, CarriedSync's visits and admission, the binary messages of kiln:carried-items (encoded and
// decoded on every hop) and the player's companion file in a test Kiln folder. Worlds A and B are two sessions of the one
// store (each its own folder), as a player meets them one after the other. Only the transport is the test's (TestLink).
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Kiln.TestKit;
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public sealed class CarriedDeliveryTests : IDisposable
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly InstanceKeyOptions CarriedOptions = new() { Persist = Persist.Carried };
    private readonly InstanceHarness _h = new("world-a");
    private readonly ItemsStorageFake _fake = new ItemsStorageFake().Install();
    private readonly string _kiln = Path.Combine(AppContext.BaseDirectory, "carried-tests", Guid.NewGuid().ToString("N"));
    private readonly string _rootB = Path.Combine(AppContext.BaseDirectory, "carried-tests", Guid.NewGuid().ToString("N"));
    private readonly string _rootC = Path.Combine(AppContext.BaseDirectory, "carried-tests", Guid.NewGuid().ToString("N"));
    private readonly string _oldRoot = KilnPaths.Root;
    private readonly string? _oldConfig = (string?)typeof(KilnPaths).GetField("_config", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null);
    private readonly Action<string>? _hook = WorldStore.IoHook;
    private readonly object? _serverCharacters = ServerCharacterState.GetValue(null);
    private static readonly FieldInfo ServerCharacterState = typeof(ServerCharacters).GetField("_status", BindingFlags.NonPublic | BindingFlags.Static)!;
    private InstanceKey<Kills> _travels;
    private uint _nextId = 20000;

    public CarriedDeliveryTests()
    {
        typeof(KilnPaths).GetProperty("Root")!.SetValue(null, _kiln);
        typeof(KilnPaths).GetProperty("Config")!.SetValue(null, Path.Combine(_kiln, "config"));
        PlayerStorageNative.ResetForTests();
        PlayerStorageRuntime.ResetForTests();
        Assert.True(PlayerStorageNative.Attach());
        CarriedSync.ResetForTests();
        _h.Mod.BuiltForApi = new Version(1, 0, 0);
        _travels = _h.Declare<Kills>("travels", CarriedOptions);
    }

    public void Dispose()
    {
        WorldStore.IoHook = _hook;
        ServerCharacterState.SetValue(null, _serverCharacters);
        CarriedSync.ResetForTests();
        PlayerStorageNative.ResetForTests();
        _fake.Dispose();
        _h.Dispose();
        typeof(KilnPaths).GetProperty("Root")!.SetValue(null, _oldRoot);
        typeof(KilnPaths).GetProperty("Config")!.SetValue(null, _oldConfig);
        foreach (var d in new[] { _kiln, _rootB, _rootC })
        {
            try
            {
                Directory.Delete(d, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    // ------------------------------------------------------------------------------------------------- the game ----

    private static ulong Hash(string s) => BitConverter.ToUInt64(SHA256.HashData(Encoding.UTF8.GetBytes(s)), 0);

    /// <summary>The record hash kiln.items reads at a place: the saved record's bytes (here: its fields and count).</summary>
    private static ulong RecordOf(int slot, InstanceFields f) => Hash($"{slot}|{f}|{f.Count}");

    /// <summary>The inventory witness: every record of the character.</summary>
    private static ulong WitnessOf(FakeInstanceWorld w, EntityId player) =>
        Hash(string.Join(";", w.Items.Values.Where(i => i.Holder == player).OrderBy(i => i.Slot).Select(i => $"{i.Slot}|{i.Fields}|{i.Fields.Count}")));

    /// <summary>The carried pairs the game's converters give for the player's inventory as it is now.</summary>
    private static StorageNative.CarriedPair[] PairsOf(FakeInstanceWorld w, EntityId player, params int[] ambiguous) =>
        w.Items.Values.Where(i => i.Holder == player).OrderBy(i => i.Slot).Select(i => new StorageNative.CarriedPair
        {
            Place = i.Slot >= 256 ? StorageNative.PlaceWorn : StorageNative.PlaceMain, Index = (uint)(i.Slot >= 256 ? i.Slot - 256 : i.Slot),
            Flags = ambiguous.Contains(i.Slot) ? StorageNative.PairAmbiguous : 0, Item = i.Fields.Item.Value, Count = (uint)i.Fields.Count,
            Entity = i.Ref.Entity.Id.Value, Slot = (uint)i.Slot, Record = RecordOf(i.Slot, i.Fields),
        }).ToArray();

    /// <summary>The character joins world <paramref name="w"/> from its file; kiln.items reads and applies the join with its
    /// carried pairs; the store's join pass runs.</summary>
    private EntityId Join(FakeInstanceWorld w, Func<EntityId, StorageNative.CarriedPair[]>? pairs = null, ulong? witness = null)
    {
        var e = w.Join(Hero, "Hero");
        _fake.CarriedPairs[0] = pairs?.Invoke(e) ?? PairsOf(w, e);
        _fake.JoinRead(0, Hero.Account, Hero.Id, witness ?? WitnessOf(w, e));
        _fake.JoinApply(0, e.Value);
        _h.Tick();
        return e;
    }

    /// <summary>A whole save: Kiln's stagings, the game's capture of the character (its pairs as they are now), the
    /// captures-done staging, the world write and its confirmation, then the writer's outcomes on the tick.</summary>
    private void Save(EntityId player, uint revision, bool commit = true, Action? beforeCommit = null)
    {
        var w = _h.World;
        _fake.CarriedPairs[0] = PairsOf(w, player);
        w.SendCharacter(player);
        Store.Stage(revision, SaveReason.Request, late: false);
        Store.Stage(revision, SaveReason.Request, late: false, snapshot: true);
        _fake.SaveRevision = revision;
        _fake.SavesSeq = revision * 10;
        _fake.CaptureOf(0, WitnessOf(w, player));
        _fake.CapturesDone();
        beforeCommit?.Invoke();
        if (!commit) return;
        Store.Commit(revision, 1000 + revision, SaveReason.Request);
        Written();
        Store.Carried.PollWrites();
    }

    /// <summary>The next world session: <paramref name="root"/>'s folder, its generation <paramref name="load"/> read (none:
    /// a new world), the player's character file carried over (it is the player's).</summary>
    private FakeInstanceWorld Enter(string root, string id, uint? load)
    {
        var files = _h.World.CharacterFiles.ToDictionary(kv => kv.Key, kv => kv.Value);
        SavesRuntime.EndSession();
        Directory.CreateDirectory(Path.Combine(root, "manifests"));
        Directory.CreateDirectory(Path.Combine(root, "blobs"));
        OpenFolder(root, id);
        var w = new FakeInstanceWorld(_nextId += 10000);
        foreach (var (c, f) in files) w.CharacterFiles[c] = f;
        _h.World = w;
        Store.Instances.World = w;
        Store.Instances.Clock = () => _h.Now;
        if (load is { } rev) typeof(WorldStore).GetMethod("Load", Hidden)!.Invoke(Store, [rev, 1000 + rev]);
        Store.Instances.StartMatching();
        Assert.True(PlayerStorageNative.Attach());
        _h.Kills = _h.Declare<Kills>("kills");
        _travels = _h.Declare<Kills>("travels", CarriedOptions);
        return w;
    }

    private static void Step(params (EntityId Entity, ICarriedLink? Link)[] present) =>
        CarriedSync.Step(present.Select(p => new CarriedPresence(p.Entity, Hero, "Hero", p.Link is null, p.Link)).ToArray());

    private int Travels(ItemInstanceRef item) => TestMods.As(_h.Mod, () => item.TryGet(_travels, out var k) ? k.Count : -1);

    private void SetTravels(ItemInstanceRef item, int count, InstanceKey<Kills>? key = null, ModContext? mod = null) =>
        TestMods.As(mod ?? _h.Mod, () => item.Set(key ?? _travels, new Kills { Count = count, Tag = $"t{count}" }));

    private static CarriedSnapshot? Copy() =>
        CarriedCompanion.Load(Hero.Id) is { State: CarriedCompanion.State.Ok, Bytes: { } b } ? CarriedCodec.Decode(b, Hero.Id, out _, out _) : null;

    private static CarriedStore.Record RecordHere() => Store.Carried.RecordOf(Hero);

    // ---------------------------------------------------------------------------------------------- the transport ----

    /// <summary>kiln.net between the world and the player's Kiln, in one process: every message is encoded and decoded.</summary>
    private sealed class TestLink(EntityId player) : ICarriedLink
    {
        public bool IsReady = true, HasChannel = true, DropAcks, HoldOffers;
        public int Limit = 256 * 1024;  // kiln.net's default maxMessageBytes, on both ends
        public readonly List<object> Sent = [];
        public readonly List<CarriedOffer> Offers = [];
        public int Acks;

        public bool Ready => IsReady;

        public bool Speaks => HasChannel;

        public int MaxBytes => Limit;

        public bool Send(CarriedHello m)
        {
            Sent.Add(m);
            var offer = Wire(CarriedSync.ClientHello(Wire(m, (x, w) => x.Encode(w), CarriedHello.Decode), Limit), (x, w) => x.Encode(w), CarriedOffer.Decode);
            Offers.Add(offer);
            if (!HoldOffers) CarriedSync.Offered(player, offer);
            return true;
        }

        public bool Send(CarriedResult m)
        {
            Sent.Add(Wire(m, (x, w) => x.Encode(w), CarriedResult.Decode));
            return true;
        }

        public bool Send(CarriedUpdate m)
        {
            Assert.True(Size(m) <= Limit, "the world sent a message over the connection's limit");
            Sent.Add(m);
            var ack = CarriedSync.ClientUpdate(Wire(m, (x, w) => x.Encode(w), CarriedUpdate.Decode));
            if (ack is null || DropAcks) return true;
            Acks++;
            CarriedSync.Ack(player, Wire(ack, (x, w) => x.Encode(w), CarriedAck.Decode));
            return true;
        }

        public void Deliver() => CarriedSync.Offered(player, Offers[^1]);

        public IEnumerable<T> Of<T>() => Sent.OfType<T>();

        private static int Size(CarriedUpdate m)
        {
            var w = new NetWriter();
            m.Encode(w);
            return w.WrittenSpan.Length;
        }
    }

    private delegate T Reader<T>(ref NetReader r);

    private static T Wire<T>(T m, Action<T, NetWriter> encode, Reader<T> decode)
    {
        var w = new NetWriter();
        encode(m, w);
        var r = new NetReader(w.WrittenSpan);
        var back = decode(ref r);
        Assert.True(r.End, "a message has bytes left after its decode");
        return back;
    }

    // ------------------------------------------------------------------------------------------------------ tests ----

    [Fact]
    public void ACarriedValueTravelsAToBToAThroughTheRealSavesAndTheChannel()
    {
        // world A: the character's first visit, a sword in slot 3
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        var linkA = new TestLink(a);
        Step((a, linkA));
        var visit = CarriedSync.VisitOf(a)!;
        Assert.Equal((true, CarriedVerdict.Missing, true), (visit.Decided, visit.Verdict, visit.Participates));
        Assert.Null(Assert.Single(linkA.Offers).Snapshot);  // no copy yet: none, not an empty one
        var sword = _h.World.At(a, 3);
        SetTravels(sword, 7);
        _h.Tag(sword, 5);  // a World value beside it: it stays on A
        Save(a, 1);
        var s1 = Copy()!;
        Assert.Equal((1ul, "world-a", 1ul), (s1.Revision, s1.World, s1.Generation));
        var entry = Assert.Single(s1.Entries);
        Assert.Equal((CarriedPlace.Main, 3u, "sword-mod", "travels"), (entry.Place, entry.Index, entry.Mod, entry.Key));
        Assert.Contains("\"Count\":7", entry.Json);
        Assert.Equal(s1.Id, visit.AckedId);
        Assert.Equal(1, linkA.Acks);

        // world B: a new world takes it on the item the join rebuilt from the same record
        var b = Join(Enter(_rootB, "world-b", load: null));
        var linkB = new TestLink(b);
        var imported = new List<CarriedItemsImportedEvent>();
        using (Events.On<CarriedItemsImportedEvent>(imported.Add))
            Step((b, linkB));
        Assert.Equal(CarriedVerdict.Accept, CarriedSync.VisitOf(b)!.Verdict);
        var swordB = _h.World.At(b, 3);
        Assert.Equal(7, Travels(swordB));
        Assert.Null(_h.Count(swordB));  // A's World value did not travel
        var ev = Assert.Single(imported);
        Assert.Equal(("Carried item data of Hero", DisplayNameSource.Game, 1ul), (ev.DisplayName, ev.DisplayNameSource, ev.Revision));
        Assert.Equal("sword-mod:travels", $"{Assert.Single(ev.Applied).Mod}:{ev.Applied[0].Key}");
        var result = Assert.Single(linkB.Of<CarriedResult>());
        Assert.Equal((CarriedVerdict.Accept, 1ul), (result.Verdict, result.Revision));
        SetTravels(swordB, 9);
        _h.Tag(swordB, 100);
        Save(b, 1);
        var s2 = Copy()!;
        Assert.Equal((2ul, "world-b"), (s2.Revision, s2.World));
        Assert.Equal(s1.Id, s2.Ancestry[0]);

        // back on A (its generation 1 read again): B's descendant replaces A's carried value; A's World value is A's
        var again = Join(Enter(_h.Root, "world-a", load: 1));
        Assert.Equal(1ul, RecordHere().Ledger.LastRevision);
        var swordA = _h.World.At(again, 3);
        Step((again, new TestLink(again)));
        Assert.Equal(CarriedVerdict.Accept, CarriedSync.VisitOf(again)!.Verdict);
        Assert.Equal(9, Travels(swordA));
        Assert.Equal(5, _h.Count(swordA));
        Save(again, 2);
        Assert.Equal(s2.Id, Copy()!.Id);  // nothing changed since B: the same snapshot holds, nothing new is sent
        SetTravels(swordA, 11);
        Save(again, 3);
        var s3 = Copy()!;
        Assert.Equal(3ul, s3.Revision);
        Assert.Equal([s2.Id, s1.Id], s3.Ancestry);
        Assert.Equal(s3.Id, RecordHere().Ledger.LastId);
    }

    [Fact]
    public void ARemovalTravelsLikeAValue()
    {
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword)), (5, Rec.Of(Rec.Bow))];
        var a = Join(_h.World);
        Step((a, new TestLink(a)));
        SetTravels(_h.World.At(a, 3), 1);
        SetTravels(_h.World.At(a, 5), 2);
        Save(a, 1);

        // on B the mod removes the bow's value: B's snapshot lists only the sword
        var b = Join(Enter(_rootB, "world-b", load: null));
        Step((b, new TestLink(b)));
        var bow = _h.World.At(b, 5);
        Assert.Equal(2, Travels(bow));
        Assert.True(TestMods.As(_h.Mod, () => bow.Remove(_travels)));
        Save(b, 1);
        Assert.Equal("sword-mod", Assert.Single(Copy()!.Entries).Mod);

        // back on A (its generation 1 still has the bow's value): the removal is taken, the sword's value stays
        var again = Join(Enter(_h.Root, "world-a", load: 1));
        Step((again, new TestLink(again)));
        Assert.Equal(CarriedVerdict.Accept, CarriedSync.VisitOf(again)!.Verdict);
        Assert.Equal(1, Travels(_h.World.At(again, 3)));
        Assert.Equal(-1, Travels(_h.World.At(again, 5)));
    }

    [Fact]
    public void ALostAckSendsTheSameSnapshotAgainAndTheCopyIsWrittenOnce()
    {
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        var link = new TestLink(a) { DropAcks = true };
        Step((a, link));
        SetTravels(_h.World.At(a, 3), 4);
        Save(a, 1);
        var first = Assert.Single(link.Of<CarriedUpdate>());
        var path = CarriedCompanion.PathOf(Hero.Id);
        var written = File.GetLastWriteTimeUtc(path);
        Assert.Null(CarriedSync.VisitOf(a)!.AckedId);
        link.DropAcks = false;
        for (var i = 0; i < CarriedSync.RetrySteps; i++) Step((a, link));
        var updates = link.Of<CarriedUpdate>().ToList();
        Assert.Equal(2, updates.Count);
        Assert.Equal(first.Id, updates[1].Id);  // the same id, the same bytes
        Assert.Equal(first.Snapshot, updates[1].Snapshot);
        Assert.Equal(first.Id, CarriedSync.VisitOf(a)!.AckedId);
        Assert.Equal(written, File.GetLastWriteTimeUtc(path));  // already there: acknowledged, not written again
        Assert.False(File.Exists(path + ".prev"));
    }

    [Fact]
    public void AnOlderOrVanillaPeerIsSentNothingAndGivesNothing()
    {
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        var link = new TestLink(a) { HasChannel = false };
        Step((a, link));
        var v = CarriedSync.VisitOf(a)!;
        Assert.Equal((true, true, false), (v.Decided, v.Older, v.Participates));
        SetTravels(_h.World.At(a, 3), 4);  // the values are this world's: usable
        Save(a, 1);
        Assert.Empty(link.Sent);  // no hello, no result, no update
        Assert.False(File.Exists(CarriedCompanion.PathOf(Hero.Id)));
        Assert.Equal(1ul, RecordHere().Ledger.LastRevision);  // the world keeps its own snapshot
        var status = TestMods.As(_h.Mod, () => InstanceData.CarriedStatus(a));
        Assert.False(status.CanTravel);
        Assert.Contains("older one", status.Reason);
    }

    [Fact]
    public void NothingIsPublishedBeforeBothWritesInEitherOrderAndNeverAfterAFailedOne()
    {
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        var link = new TestLink(a);
        Step((a, link));
        var sword = _h.World.At(a, 3);
        SetTravels(sword, 1);

        // the staging is on disk, the world file is not written (no confirmation): nothing goes
        Save(a, 1, commit: false);
        Written();
        Store.Carried.PollWrites();
        Assert.Empty(link.Of<CarriedUpdate>());

        // the staging fails: the world's confirmation publishes nothing of it
        SetTravels(sword, 2);
        WorldStore.IoHook = op => { if (op is "create" or "rename") throw new IOException("disk full"); };
        Save(a, 2, commit: false);
        Written();  // the writer finished: its jobs failed
        WorldStore.IoHook = _hook;
        Store.Commit(2, 1002, SaveReason.Request);
        Written();
        Store.Carried.PollWrites();
        Assert.Empty(link.Of<CarriedUpdate>());
        Assert.NotNull(Store.Carried.Failure);

        // the world write is confirmed before the staging lands: published when it lands
        SetTravels(sword, 3);
        Save(a, 3, commit: false);
        Store.Commit(3, 1003, SaveReason.Request);
        Written();
        Store.Carried.PollWrites();
        var update = Assert.Single(link.Of<CarriedUpdate>());
        Assert.Contains("\"Count\":3", Assert.Single(CarriedCodec.Decode(update.Snapshot, Hero.Id, out _, out _)!.Entries).Json);
        Assert.Equal(update.Id, Copy()!.Id);
    }

    [Fact]
    public void AnInterruptedCommitAndARestartKeepTheLastGoodSnapshotAndItsLedger()
    {
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        Step((a, new TestLink(a)));
        var sword = _h.World.At(a, 3);
        SetTravels(sword, 1);
        Save(a, 1);
        var published = Copy()!;
        SetTravels(sword, 2);
        Save(a, 2, commit: false);  // the process dies before the world file of 2 is written
        Written();

        // the restart reads generation 1 (the world file's): the player's copy is that world's last
        var again = Join(Enter(_h.Root, "world-a", load: 1));
        Assert.Equal(published.Id, RecordHere().Ledger.LastId);
        Step((again, new TestLink(again)));
        Assert.Equal(CarriedVerdict.Same, CarriedSync.VisitOf(again)!.Verdict);
        Assert.Equal(1, Travels(_h.World.At(again, 3)));
    }

    [Fact]
    public void AConflictOrARollbackIsKeptHereAndThePlayersCopyIsLeftAlone()
    {
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        Step((a, new TestLink(a)));
        var sword = _h.World.At(a, 3);
        SetTravels(sword, 1);
        Save(a, 1);
        var s1 = Copy()!;
        SetTravels(sword, 2);
        Save(a, 2);
        var s2 = Copy()!;

        // a rollback: the player brings A's older snapshot back (a restored backup)
        Assert.True(CarriedCompanion.Write(Hero.Id, CarriedCodec.Encode(s1), out _));
        var again = Join(Enter(_h.Root, "world-a", load: 2));
        var link = new TestLink(again);
        Step((again, link));
        var v = CarriedSync.VisitOf(again)!;
        Assert.Equal(CarriedVerdict.Stale, v.Verdict);
        Assert.Equal(2, Travels(_h.World.At(again, 3)));  // values never roll back
        Assert.Equal(1, RecordHere().Parked.Count);
        Save(again, 3);  // this world's lineage replaces the restored copy: the player has s2 again
        Assert.Equal(s2.Id, Copy()!.Id);
        Assert.Equal(1, RecordHere().Parked.Count);

        // a conflict: another lineage at the same revision (lost ancestry): kept, the copy is not overwritten
        var other = new CarriedSnapshot(Hero.Id, "world-z", 9, s2.Revision, [], s2.Witness,
            [s2.Entries[0] with { Json = "{\"Count\":77,\"Tag\":null}" }]);
        Assert.True(CarriedCompanion.Write(Hero.Id, CarriedCodec.Encode(other), out _));
        var third = Join(Enter(_h.Root, "world-a", load: 3));
        var link3 = new TestLink(third);
        Step((third, link3));
        var v3 = CarriedSync.VisitOf(third)!;
        Assert.Equal((CarriedVerdict.Parked, false), (v3.Verdict, v3.Participates));
        Assert.Equal(2, Travels(_h.World.At(third, 3)));
        SetTravels(_h.World.At(third, 3), 3);
        Save(third, 4);
        Assert.Empty(link3.Of<CarriedUpdate>());
        Assert.Equal(other.Id, Copy()!.Id);  // the player's other lineage stays theirs
        Assert.Equal(2, RecordHere().Parked.Count);
        Assert.Contains(RecordHere().Parked, p => p.Bytes.Contains("world-z"));
    }

    [Fact]
    public void WornTwinsMovedItemsAndLookalikesAreKeptNotAttached()
    {
        var ring = Rec.Of(Rec.Ring);
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword)), (5, Rec.Of(Rec.Bow)), (256, ring), (257, ring)];
        var a = Join(_h.World);
        Step((a, new TestLink(a)));
        SetTravels(_h.World.At(a, 3), 1);
        SetTravels(_h.World.At(a, 5), 2);
        SetTravels(_h.World.At(a, 256), 3);
        SetTravels(_h.World.At(a, 257), 4);
        Save(a, 1);
        Assert.Equal(4, Copy()!.Entries.Count);

        // B: the worn rings are twins (kiln.items cannot tell which went where), the bow's record at its place is another
        // one (a look-alike), and the sword leaves the inventory before the offer is decided
        var w = Enter(_rootB, "world-b", load: null);
        var b = Join(w, e => PairsOf(w, e, 256, 257).Select(p => p.Slot == 5 ? p with { Record = p.Record ^ 1 } : p).ToArray());
        var chest = w.Chest(ChestTemplate, A);
        var link = new TestLink(b) { HoldOffers = true };
        Step((b, link));
        w.Move(w.At(b, 3), chest, 0);
        link.Deliver();
        Step((b, link));
        Assert.Equal(CarriedVerdict.Accept, CarriedSync.VisitOf(b)!.Verdict);
        Assert.Equal(-1, Travels(w.At(chest, 0)));
        Assert.Equal(-1, Travels(w.At(b, 5)));
        Assert.Equal(-1, Travels(w.At(b, 256)));
        Assert.Equal(-1, Travels(w.At(b, 257)));
        var parked = Assert.Single(RecordHere().Parked);
        Assert.Contains("4 value(s) not attached", parked.Reason);
        Assert.Contains("no longer in the player's inventory", parked.Reason);
        Assert.Contains("not the saved one", parked.Reason);
        Assert.Contains("worn record equals another", parked.Reason);
    }

    [Fact]
    public void WithImportsOffNoValuesLeaveThePlayersMachineAndNothingChanges()
    {
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        Step((a, new TestLink(a)));
        SetTravels(_h.World.At(a, 3), 7);
        Save(a, 1);
        var s1 = Copy()!;

        Directory.CreateDirectory(KilnPaths.Config);
        File.WriteAllText(Path.Combine(KilnPaths.Config, "characters.json"), "{\"importProgress\":false}");
        var b = Join(Enter(_rootB, "world-b", load: null));
        var link = new TestLink(b);
        Step((b, link));
        var offer = Assert.Single(link.Offers);
        Assert.Null(offer.Snapshot);  // the player's Kiln sends no values to a world that takes none
        Assert.Contains("takes no carried data", offer.Withheld);
        var v = CarriedSync.VisitOf(b)!;
        Assert.Equal((CarriedVerdict.Missing, false), (v.Verdict, v.Participates));
        SetTravels(_h.World.At(b, 3), 1);
        Save(b, 1);
        Assert.Empty(link.Of<CarriedUpdate>());
        Assert.Equal(s1.Id, Copy()!.Id);
    }

    [Fact]
    public void AnAbsentModsValuesAreKeptUnreadAndTravelOn()
    {
        var other = TestMods.Create("quiver-mod");
        other.BuiltForApi = new Version(1, 0, 0);
        var quiver = _h.Declare<Kills>("arrows", CarriedOptions, other);
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        Step((a, new TestLink(a)));
        SetTravels(_h.World.At(a, 3), 7);
        SetTravels(_h.World.At(a, 3), 12, quiver, other);
        Save(a, 1);
        Assert.Equal(2, Copy()!.Entries.Count);

        // B without quiver-mod: its value is kept on the item, unread, and goes on with the next snapshot
        TestMods.Retire(other);
        var b = Join(Enter(_rootB, "world-b", load: null));
        Step((b, new TestLink(b)));
        Assert.Equal(7, Travels(_h.World.At(b, 3)));
        Assert.Contains(("quiver-mod", "arrows"), Store.Instances.CarriedKeysOf(_h.World.At(b, 3)));
        SetTravels(_h.World.At(b, 3), 8);
        Save(b, 1);
        var s2 = Copy()!;
        Assert.Contains(s2.Entries, e => e is { Mod: "quiver-mod", Key: "arrows" } && e.Json.Contains("\"Count\":12"));
    }

    [Fact]
    public void ServerHeldCharactersKeepTheirValuesHereAndSendNothing()
    {
        ServerCharacterState.SetValue(null, new ServerCharactersStatus(true, true, null));
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        var link = new TestLink(a);
        Step((a, link));
        var v = CarriedSync.VisitOf(a)!;
        Assert.Equal((true, true, false), (v.Decided, v.ServerHeld, v.Participates));
        SetTravels(_h.World.At(a, 3), 7);
        Assert.Equal(7, Travels(_h.World.At(a, 3)));
        Save(a, 1);
        Assert.Empty(link.Sent);
        Assert.Equal(0ul, RecordHere().Ledger.LastRevision);  // no snapshot: nothing travels
        Assert.False(TestMods.As(_h.Mod, () => InstanceData.CarriedStatus(a)).CanTravel);
    }

    [Fact]
    public void OffersOfAnotherVisitPeerOrCharacterAreIgnoredAndABrokenOneIsRefusedWhole()
    {
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        var link = new TestLink(a) { HoldOffers = true };
        Step((a, link));
        var v = CarriedSync.VisitOf(a)!;
        var hello = Assert.Single(link.Of<CarriedHello>());
        var forged = new CarriedOffer(Hero.Id, hello.Visit, CarriedSync.Format, 256 * 1024, Encoding.UTF8.GetBytes("{}"), null);
        CarriedSync.Offered(new EntityId(a.Value + 1), forged);                                  // another peer
        CarriedSync.Offered(a, forged with { Visit = Guid.NewGuid() });                           // another visit
        CarriedSync.Offered(a, forged with { Character = Guid.NewGuid() });                       // another character
        Assert.False(v.OfferCame);
        CarriedSync.Offered(a, forged with { Snapshot = Encoding.UTF8.GetBytes("{\"schema\":1,\"character\":\"x\"") });  // broken
        Step((a, link));
        Assert.Equal((CarriedVerdict.Refused, true), (v.Verdict, v.Participates));
        CarriedSync.Offered(a, link.Offers[0]);  // late: decided already
        Assert.Equal(CarriedVerdict.Refused, v.Verdict);
        Assert.Single(RecordHere().Parked);

        // no answer at all: decided after the window, nothing taken or sent
        var b = Join(Enter(_rootB, "world-b", load: null));
        var silent = new TestLink(b) { HoldOffers = true };
        for (var i = 0; i <= CarriedSync.OfferSteps + 1; i++) Step((b, silent));
        var vb = CarriedSync.VisitOf(b)!;
        Assert.Equal((true, true, false), (vb.Decided, vb.TimedOut, vb.Participates));
    }

    [Fact]
    public void AModsVetoKeepsTheOfferHereAndLeavesThePlayersCopy()
    {
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        Step((a, new TestLink(a)));
        SetTravels(_h.World.At(a, 3), 7);
        Save(a, 1);
        var s1 = Copy()!;
        var b = Join(Enter(_rootB, "world-b", load: null));
        var link = new TestLink(b);
        CarriedItemsImportingEvent? seen = null;
        using (Events.On<CarriedItemsImportingEvent>(e =>
               {
                   seen = e;
                   e.Reason = "anti-cheat says no";
                   e.Cancel();
               }))
            Step((b, link));
        Assert.NotNull(seen);
        Assert.Equal(("Carried item data of Hero", 1ul, 0ul), (seen!.DisplayName, seen.Revision, seen.WorldRevision));
        Assert.Contains("\"Count\":7", Assert.Single(seen.Values).Json);
        var v = CarriedSync.VisitOf(b)!;
        Assert.Equal((CarriedVerdict.Parked, false), (v.Verdict, v.Participates));
        Assert.Equal(-1, Travels(_h.World.At(b, 3)));
        Assert.Contains("anti-cheat says no", Assert.Single(RecordHere().Parked).Reason);
        Assert.Contains("anti-cheat says no", Assert.Single(link.Of<CarriedResult>()).Reason);
        Assert.Equal(s1.Id, Copy()!.Id);
    }

    [Fact]
    public void ValuesWaitForTheVisitAndASaveBeforeItMakesNoSnapshot()
    {
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        var sword = _h.World.At(a, 3);
        var e = Assert.Throws<KilnUnavailableException>(() => Travels(sword));  // in game, no visit yet
        Assert.Contains("try again", e.Reason);
        var link = new TestLink(a) { HoldOffers = true };
        Step((a, link));
        e = Assert.Throws<KilnUnavailableException>(() => SetTravels(sword, 1));
        Assert.Equal(InstanceData.CarriedCapability, e.Capability);
        Assert.Contains("try again", e.Reason);
        var status = TestMods.As(_h.Mod, () => InstanceData.CarriedStatus(a));
        Assert.Equal((false, true), (status.CanTravel, status.Pending));
        Assert.Equal("Carried item data of Hero", status.DisplayName);

        Save(a, 1);  // a save while the copy is on its way: no snapshot, nothing published
        Assert.Equal(0ul, RecordHere().Ledger.LastRevision);
        Assert.Empty(link.Of<CarriedUpdate>());

        link.Deliver();
        Step((a, link));
        SetTravels(sword, 2);
        status = TestMods.As(_h.Mod, () => InstanceData.CarriedStatus(a));
        Assert.Equal((true, false, ""), (status.CanTravel, status.Pending, status.Reason));
        Save(a, 2);
        Assert.Equal(1ul, TestMods.As(_h.Mod, () => InstanceData.CarriedStatus(a)).Revision);
    }

    [Fact]
    public void TheLeaveSaveTravelsToTheLeavingVisit()
    {
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        var link = new TestLink(a);
        Step((a, link));
        var sword = _h.World.At(a, 3);
        SetTravels(sword, 5);
        Save(a, 1);
        SetTravels(sword, 6);
        _h.World.BeginLeave(a);
        Step();  // the player is out of the in-game list: the visit closes, its leave save still goes to it
        _h.Tick();
        Save(a, 2);
        var final = link.Of<CarriedUpdate>().Last();
        Assert.True(final.Final);
        Assert.Contains("\"Count\":6", Assert.Single(Copy()!.Entries).Json);
    }

    [Fact]
    public void AHostedWorldsOwnPlayerReadsAndWritesItsCopyDirectly()
    {
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        Step((a, null));
        var v = CarriedSync.VisitOf(a)!;
        Assert.Equal((true, true, CarriedVerdict.Missing), (v.Local, v.Participates, v.Verdict));
        SetTravels(_h.World.At(a, 3), 3);
        Save(a, 1);
        Written();  // the writer wrote the copy off the tick
        Step((a, null));
        Assert.Equal(v.Sending!.Id, v.AckedId);
        Assert.Equal(v.AckedId, Copy()!.Id);

        var again = Join(Enter(_h.Root, "world-a", load: 1));
        Step((again, null));
        Assert.Equal(CarriedVerdict.Same, CarriedSync.VisitOf(again)!.Verdict);
    }

    [Fact]
    public void ASnapshotOverTheConnectionsMessageLimitStaysOnItsSideAndSaysWhy()
    {
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        var link = new TestLink(a);
        Step((a, link));
        var sword = _h.World.At(a, 3);
        SetTravels(sword, 1);
        Save(a, 1);
        var s1 = Copy()!;

        // the player's game takes small messages only (its kiln.net maxMessageBytes): the world keeps the next snapshot
        CarriedSync.VisitOf(a)!.PeerMax = 300;
        SetTravels(sword, 2);
        Save(a, 2);
        Assert.Equal(2ul, RecordHere().Ledger.LastRevision);  // staged and on this world: no size refusal at the save
        Assert.Single(link.Of<CarriedUpdate>());
        Assert.Equal(s1.Id, Copy()!.Id);
        var status = TestMods.As(_h.Mod, () => InstanceData.CarriedStatus(a));
        Assert.False(status.CanTravel);
        Assert.Contains("300-byte kiln.net message limit", status.Reason);
        CarriedSync.VisitOf(a)!.PeerMax = 256 * 1024;
        SetTravels(sword, 3);
        Save(a, 3);
        Assert.Contains("\"Count\":3", Assert.Single(Copy()!.Entries).Json);
        Assert.True(TestMods.As(_h.Mod, () => InstanceData.CarriedStatus(a)).CanTravel);

        // a world that takes small messages only: the player's copy stays with the player, and says why
        var b = Join(Enter(_rootB, "world-b", load: null));
        var small = new TestLink(b) { Limit = 300 };
        Step((b, small));
        var offer = Assert.Single(small.Offers);
        Assert.Null(offer.Snapshot);
        Assert.Contains("300-byte kiln.net message limit", offer.Withheld);
        Assert.Equal(300, offer.MaxBytes);
        var v = CarriedSync.VisitOf(b)!;
        Assert.Equal((CarriedVerdict.Missing, false), (v.Verdict, v.Participates));
        Assert.Equal(-1, Travels(_h.World.At(b, 3)));
    }

    [Fact]
    public void AnOlderKilnItemsWithoutTheRowStagesStorageAndNoCarriedValues()
    {
        _fake.CarriedRow = false;  // v1's 128-byte header
        unsafe
        {
            Assert.True(StorageNative.T != null);
            Assert.Equal(128u, StorageNative.T->Header.Size);
            Assert.True(StorageNative.CarriedMapRow(StorageNative.T) == null);
        }
        var row = InstanceCapabilities.CarriedNow()!.Value;
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.ServiceOlder), (row.State, row.Reason));
        Assert.Contains("older than 1.0.0", row.Text);
        var chest = _h.World.Chest(ChestTemplate, A);
        _h.World.Give(chest, 0, Rec.Of(Rec.Sword));
        Assert.Contains("older than 1.0.0", Assert.Throws<KilnUnavailableException>(() => Travels(_h.World.At(chest, 0))).Reason);

        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        var link = new TestLink(a);
        Step((a, link));
        Assert.Contains("older than 1.0.0", CarriedSync.VisitOf(a)!.Reason);
        Save(a, 1);  // the batch stages as before
        Assert.DoesNotContain(CarriedStore.Scope(Hero), _h.Scopes(1));
        Assert.Null(Store.Carried.Failure);  // no pairs is not a failure: there is nothing to stage
        Assert.Equal(0ul, RecordHere().Ledger.LastRevision);
        Assert.Empty(link.Sent);

        _fake.CarriedRow = true;
        Assert.Equal(CapabilityState.Available, InstanceCapabilities.CarriedNow()!.Value.State);
        _fake.CarriedOn = false;
        Assert.Null(Store.Storage.Native!.CarriedJoin(a, out var why));
        Assert.Contains("carried pairs are off", why);
    }
}
