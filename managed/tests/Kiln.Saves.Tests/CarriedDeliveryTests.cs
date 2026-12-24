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
    /// captures-done staging, the world write and its confirmation, then the writer's outcomes on the tick.
    /// <paramref name="captured"/> false: kiln.items has no join for the player, so the save captures no character.</summary>
    private void Save(EntityId player, uint revision, bool commit = true, Action? beforeCommit = null, Action? beforeCapture = null,
        bool captured = true)
    {
        var w = _h.World;
        _fake.CarriedPairs[0] = PairsOf(w, player);
        w.SendCharacter(player);
        Store.Stage(revision, SaveReason.Request, late: false);
        Store.Stage(revision, SaveReason.Request, late: false, snapshot: true);
        _fake.SaveRevision = revision;
        _fake.SavesSeq = revision * 10;
        beforeCapture?.Invoke();
        if (captured) _fake.CaptureOf(0, WitnessOf(w, player));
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

    // Pump the writer and the next client tick explicitly in this in-process transport.
    private static CarriedOffer AnswerHello(CarriedHello hello, int max)
    {
        CarriedSync.ClientHello(hello, null);
        Written();
        CarriedOffer? reply = null;
        CarriedSync.SendOffer(max, offer => { reply = offer; return true; });
        return Assert.IsType<CarriedOffer>(reply);
    }

    /// <summary>kiln.net between the world and the player's Kiln, in one process: every message is encoded and decoded.</summary>
    private sealed class TestLink(EntityId player) : ICarriedLink
    {
        public bool IsReady = true, HasChannel = true, DropAcks, DropUpdates, HoldOffers, HoldWrites;
        public int LostHellos;  // so many of the next hellos: accepted for sending, dropped on the way (kiln.net's queue)
        public int FailHellos;  // so many of the next hellos: refused synchronously (Send returns false)
        public int Limit = 256 * 1024;  // kiln.net's default maxMessageBytes, on both ends
        public readonly List<object> Sent = [];
        public readonly List<CarriedOffer> Offers = [];
        public int Acks;

        public bool Ready => IsReady;

        public bool Speaks => HasChannel;

        public int MaxBytes => Limit;

        public bool Send(CarriedHello m)
        {
            if (FailHellos > 0)
            {
                FailHellos--;
                return false;
            }
            Sent.Add(m);
            if (LostHellos > 0)
            {
                LostHellos--;
                return true;
            }
            var offer = Wire(AnswerHello(Wire(m, (x, w) => x.Encode(w), CarriedHello.Decode), Limit), (x, w) => x.Encode(w), CarriedOffer.Decode);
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
            if (DropUpdates) return true;  // the connection went before it arrived
            CarriedSync.ClientUpdate(Wire(m, (x, w) => x.Encode(w), CarriedUpdate.Decode));
            if (!HoldWrites) Land();
            return true;
        }

        /// <summary>The player's writer finishes its writes; the player's Kiln acknowledges the ones that landed (its tick).</summary>
        public void Land()
        {
            InstanceHarness.Written();
            foreach (var ack in CarriedSync.ClientAcks())
            {
                if (DropAcks) continue;
                Acks++;
                CarriedSync.Ack(player, Wire(ack, (x, w) => x.Encode(w), CarriedAck.Decode));
            }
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
        var (itemName, itemSource) = ItemNames.Of(swordB.Item);  // the item as players see it, never its id
        Assert.Equal(($"{NamedCodeInfo.HolderOf("sword-mod")}: travels on {itemName}", itemSource), (ev.Applied[0].DisplayName, ev.Applied[0].DisplayNameSource));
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
        // both sides are kept: the player's other lineage as set-aside records of the character, claimable and discardable
        var kept = TestMods.As(_h.Mod, () => InstanceData.Parked(_travels));
        Assert.Contains(kept, p => p.Value!.Count == 77 && p.State == ParkedState.SetAside && p.Character == Hero);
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

    /// <summary>What a mod made for 0.x does (InstanceApiTests: the refusal by name): it catches the refusal and keeps the value
    /// with Persist.World.</summary>
    private InstanceKey<Kills> OldModsKey(ModContext old)
    {
        try
        {
            return _h.Declare<Kills>("travels", CarriedOptions, old);
        }
        catch (KilnUnavailableException e) when (e.Capability == InstanceData.CarriedCapability)
        {
            return _h.Declare<Kills>("travels", mod: old);
        }
    }

    [Fact]
    public void AModMadeBeforeOnePointOhKeepsItsWorldFallbackOnThisWorldAndNothingOfItTravels()
    {
        var old = TestMods.Create("old-mod");
        old.BuiltForApi = new Version(0, 2, 60);  // ModApiBuiltFor: kilnBuild.api, else the floor of apiVersion
        var fallback = OldModsKey(old);
        Assert.Equal(Persist.World, fallback.Persist);
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        Step((a, new TestLink(a)));
        var sword = _h.World.At(a, 3);
        SetTravels(sword, 7);                  // the 1.0 mod's Carried value
        SetTravels(sword, 40, fallback, old);  // the old mod's World value, on the same item in the player's inventory
        Save(a, 1);
        var only = Assert.Single(Copy()!.Entries);
        Assert.Equal(("sword-mod", "travels"), (only.Mod, only.Key));
        Assert.False(Store.Instances.LiveOf(sword)!.Values.ByMod["old-mod"]["travels"].Carried);

        // another world: the old mod's value stayed on world A's save (never read as Carried), the 1.0 mod's came along
        var b = Join(Enter(_rootB, "world-b", load: null));
        Step((b, new TestLink(b)));
        fallback = OldModsKey(old);
        Assert.Equal(7, Travels(_h.World.At(b, 3)));
        Assert.False(TestMods.As(old, () => _h.World.At(b, 3).Has(fallback)));
        Assert.DoesNotContain(("old-mod", "travels"), Store.Instances.CarriedKeysOf(_h.World.At(b, 3)));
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
        Written();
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
        Written();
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

    // ------------------------------------------------------------------------------- recovery (v1-carry-recovery) ----

    /// <summary>A copy of another lineage at the same revision (a conflict): the world keeps it as a dispute.</summary>
    private static CarriedSnapshot Dispute(CarriedSnapshot s, int count, string world = "world-z") =>
        new(Hero.Id, world, 9, s.Revision, [], s.Witness, [s.Entries[0] with { Json = $"{{\"Count\":{count},\"Tag\":null}}" }]);

    private IReadOnlyList<ParkedInstance<Kills>> KeptHere() => TestMods.As(_h.Mod, () => InstanceData.Parked(_travels));

    /// <summary>Character A's first visit with a sword carrying 7, saved and sent: the player's copy is s1.</summary>
    private (EntityId Player, CarriedSnapshot S1) FirstVisit()
    {
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword)), (5, Rec.Of(Rec.Bow))];
        var a = Join(_h.World);
        Step((a, new TestLink(a)));
        SetTravels(_h.World.At(a, 3), 7);
        Save(a, 1);
        return (a, Copy()!);
    }

    [Fact]
    public void FourKeptOffersStayTheFifthIsRefusedAndStaysThePlayersDuplicatesAreKeptOnceAndARestartKeepsThemAll()
    {
        var (a, s1) = FirstVisit();
        // four disputes of the account (the existing bound: CarriedStore.MaxParked), each with its values as a set-aside record
        for (var i = 1; i <= CarriedStore.MaxParked; i++)
        {
            var d = Dispute(s1, 100 + i);
            var kept = Store.Carried.Park(Hero, CarriedCodec.Encode(d), d.Entries, d.Revision, $"dispute {i}", "test");
            Assert.True(kept.Kept, kept.Why);
        }
        var oldest = RecordHere().Parked[0];
        // the same bytes again: kept once, not counted again
        var again = Dispute(s1, 101);
        var dup = Store.Carried.Park(Hero, CarriedCodec.Encode(again), again.Entries, again.Revision, "dispute 1 again", "test");
        Assert.Equal((true, "kept already", oldest.Id), (dup.Kept, dup.Why, dup.Offer!.Id));
        Assert.Equal(CarriedStore.MaxParked, RecordHere().Parked.Count);
        // bytes over the wire bound are never stored
        var huge = Store.Carried.Park(Hero, new byte[CarriedCodec.MaxBytes + 1], null, 0, "too big", "test");
        Assert.False(huge.Kept);
        Assert.Contains("over the", huge.Why);
        Save(a, 2);

        // a restart: every kept offer and its records come back (nothing kept is erased at a load)
        var b = Join(Enter(_h.Root, "world-a", load: 2));
        Assert.Equal(CarriedStore.MaxParked, RecordHere().Parked.Count);
        Assert.Equal(oldest.Id, RecordHere().Parked[0].Id);
        Assert.Equal([101, 102, 103, 104], KeptHere().Select(p => p.Value!.Count).Order());
        Assert.All(KeptHere(), p => Assert.Equal(ParkedState.SetAside, p.State));
        Assert.Contains(Store.Carried.Listing(Hero), l => l.Contains($"kept offer {oldest.Id}"));

        // a fifth dispute through a visit: refused, nothing kept is dropped, the player's copy stays theirs
        var fifth = Dispute(s1, 105);
        Assert.True(CarriedCompanion.Write(Hero.Id, CarriedCodec.Encode(fifth), out _));
        var link = new TestLink(b);
        Step((b, link));
        var v = CarriedSync.VisitOf(b)!;
        Assert.Equal((CarriedVerdict.Parked, false), (v.Verdict, v.Participates));
        Assert.Contains("not kept here", v.Reason);
        Assert.Contains($"{CarriedStore.MaxParked} unresolved offer(s)", Assert.Single(link.Of<CarriedResult>()).Reason);
        Assert.Equal(CarriedStore.MaxParked, RecordHere().Parked.Count);
        Assert.Equal(oldest.Id, RecordHere().Parked[0].Id);
        Assert.DoesNotContain(KeptHere(), p => p.Value!.Count == 105);
        SetTravels(_h.World.At(b, 3), 8);
        Save(b, 3);
        Assert.Empty(link.Of<CarriedUpdate>());
        Assert.Equal(fifth.Id, Copy()!.Id);  // the player's original is untouched

        // an oversized broken copy through a visit is not kept either: refused and left with the player
        var c = Join(Enter(_rootB, "world-b", load: null));
        var big = new TestLink(c) { HoldOffers = true };
        Step((c, big));
        CarriedSync.Offered(c, big.Offers[0] with { Snapshot = new byte[CarriedCodec.MaxBytes + 1] });
        Step((c, big));
        var vc = CarriedSync.VisitOf(c)!;
        Assert.Equal((CarriedVerdict.Refused, false), (vc.Verdict, vc.Participates));
        Assert.Empty(RecordHere().Parked);
    }

    [Fact]
    public void AHoldersRecordCapNeverDropsAKeptOffer()
    {
        var (_, s1) = FirstVisit();
        Assert.True(CarriedCompanion.Write(Hero.Id, CarriedCodec.Encode(Dispute(s1, 77)), out _));
        var b = Join(Enter(_h.Root, "world-a", load: 1));
        Step((b, new TestLink(b)));
        var kept = Assert.Single(KeptHere());
        // the same mod's values on the player's own items pass the 256 records a holder keeps per mod: the oldest waiting
        // or set-aside records go (InstanceStore.ApplyCap), never a kept offer's (before: it was the oldest, so it went)
        for (var slot = 10; slot < 10 + InstanceStore.MaxRecordsPerHolderPerMod; slot++)
            _h.Tag(_h.World.Give(b, slot, Rec.Of(Rec.Ring)), 1);
        Save(b, 2);
        Assert.Equal(kept.RecordId, Assert.Single(KeptHere()).RecordId);
        Assert.Equal(77, Assert.Single(KeptHere()).Value!.Count);
    }

    [Fact]
    public void ACopyReplacedByThisWorldIsOnDiskHereFirst()
    {
        var (a, s1) = FirstVisit();
        var sword = _h.World.At(a, 3);
        SetTravels(sword, 8);
        Save(a, 2, commit: false);  // generation 2 staged: its snapshot is on its way
        var before = Store.Carried.Park(Hero, CarriedCodec.Encode(Dispute(s1, 50)), Dispute(s1, 50).Entries, 1, "kept after the staging", "test");
        Assert.True(before.Kept);
        Assert.True(Store.Carried.HoldsDelivery(Hero));
        var updates = CarriedSync.VisitOf(a)!.AckedId;
        Store.Commit(2, 1002, SaveReason.Request);
        Written();
        Store.Carried.PollWrites();
        // generation 2 is published, but the offer kept after its staging is not on disk yet: nothing replaces the copy
        Assert.Equal(updates, CarriedSync.VisitOf(a)!.AckedId);
        Assert.Equal(s1.Id, Copy()!.Id);
        Assert.True(Store.Carried.HoldsDelivery(Hero));
        // a failed staging keeps holding it
        SetTravels(sword, 9);
        WorldStore.IoHook = op => { if (op is "create" or "rename") throw new IOException("disk full"); };
        Save(a, 3, commit: false);
        Written();
        WorldStore.IoHook = _hook;
        Store.Commit(3, 1003, SaveReason.Request);
        Written();
        Store.Carried.PollWrites();
        Assert.Equal(s1.Id, Copy()!.Id);
        // the next good save has the kept offer: the copy goes
        Save(a, 4);
        Assert.False(Store.Carried.HoldsDelivery(Hero));
        Assert.Contains("\"Count\":9", Assert.Single(Copy()!.Entries.Where(e => e.Index == 3)).Json);
    }

    // ---- claim and discard: the existing parked records and /instances ----

    private static void RegisterCommand()
    {
        _ = typeof(Commands).Assembly;
        Commands.Unregister(InstanceCommand.Name);
        InstanceCommand.ResetForTests();
        Assert.True(InstanceCommand.TryRegister(final: true));
    }

    [Fact]
    public void AKeptDisputeIsClaimedOnlyOntoItsItemInItsCharactersInventoryWithAReasonAndTheCarriedRules()
    {
        RegisterCommand();
        var (a, s1) = FirstVisit();
        // the player comes back from another lineage: kept, not taken
        Assert.True(CarriedCompanion.Write(Hero.Id, CarriedCodec.Encode(Dispute(s1, 77)), out _));
        var b = Join(Enter(_h.Root, "world-a", load: 1));
        Step((b, new TestLink(b)));
        Assert.Equal(CarriedVerdict.Parked, CarriedSync.VisitOf(b)!.Verdict);
        var kept = Assert.Single(KeptHere());
        Assert.Equal((77, ParkedState.SetAside, Hero), (kept.Value!.Count, kept.State, kept.Character));
        var offer = Assert.Single(RecordHere().Parked);
        Assert.Contains($"carried offer {offer.Id}", kept.Reason);
        var sword = _h.World.At(b, 3);
        var listing = Commands.Execute(CommandSource.Console, $"/instances {b.Value}");
        Assert.Contains(listing.Output, l => l.Contains($"record {kept.RecordId}") && l.Contains("set aside"));

        // the claim names the record, the item and a reason; anything else is refused and changes nothing
        var noReason = Commands.Execute(CommandSource.Console, $"/instances claim {kept.RecordId} {b.Value} 3");
        Assert.Contains("give a reason", noReason.Error);
        var wrongItem = Commands.Execute(CommandSource.Console, $"/instances claim {kept.RecordId} {b.Value} 5 the bow");
        Assert.Contains("go only onto that item type", string.Join("\n", wrongItem.Output));
        var taken = Commands.Execute(CommandSource.Console, $"/instances claim {kept.RecordId} {b.Value} 3 player asked");
        Assert.Contains("already has", string.Join("\n", taken.Output));  // this world's own value stays until removed
        Assert.Equal(7, Travels(sword));
        TestMods.As(_h.Mod, () => sword.Remove(_travels));
        var chest = _h.World.Chest(ChestTemplate, A);
        _h.World.Move(sword, chest, 0);
        var away = Commands.Execute(CommandSource.Console, $"/instances claim {kept.RecordId} {chest.Value} 0 into the chest");
        Assert.Contains("character's inventory", string.Join("\n", away.Output));
        _h.World.Move(sword, b, 3);
        // a mod's veto of carried imports holds for a claim too
        using (Events.On<CarriedItemsImportingEvent>(e =>
               {
                   e.Reason = "no rollbacks";
                   e.Cancel();
               }))
            Assert.Contains("no rollbacks", string.Join("\n", Commands.Execute(CommandSource.Console, $"/instances claim {kept.RecordId} {b.Value} 3 player asked").Output));
        // imports off: no carried data from players, kept or not
        Directory.CreateDirectory(KilnPaths.Config);
        File.WriteAllText(Path.Combine(KilnPaths.Config, "characters.json"), "{\"importProgress\":false}");
        Assert.Contains("takes no carried data", string.Join("\n", Commands.Execute(CommandSource.Console, $"/instances claim {kept.RecordId} {b.Value} 3 player asked").Output));
        File.Delete(Path.Combine(KilnPaths.Config, "characters.json"));
        Assert.Single(KeptHere());
        Assert.Equal(-1, Travels(sword));

        var ok = Commands.Execute(CommandSource.Console, $"/instances claim {kept.RecordId} {b.Value} 3 player asked for the other world's");
        Assert.True(ok.Ok, ok.Error);
        Assert.Equal(77, Travels(sword));  // a carried value again: it travels with the next snapshot
        Assert.True(Store.Instances.LiveOf(sword)!.Values.ByMod[_h.Mod.Info.Id]["travels"].Carried);
        Assert.Empty(KeptHere());
        Assert.Empty(RecordHere().Parked);  // resolved: nothing of it is left
        // a stale selection: the record is gone
        Assert.Contains("no parked record", Commands.Execute(CommandSource.Console, $"/instances claim {kept.RecordId} {b.Value} 3 again").Error);
        Save(b, 2);
        Assert.Contains("\"Count\":77", Assert.Single(RecordHere().Last!.Entries).Json);
    }

    [Fact]
    public void AModClaimsOnlyItsOwnKeptValuesByTheKeysRulesAndAnOpaqueOfferIsDiscardedByItsIdWithAReason()
    {
        RegisterCommand();
        var (_, s1) = FirstVisit();
        Assert.True(CarriedCompanion.Write(Hero.Id, CarriedCodec.Encode(Dispute(s1, 77)), out _));
        var b = Join(Enter(_h.Root, "world-a", load: 1));
        Step((b, new TestLink(b)));
        var kept = Assert.Single(KeptHere());
        var bow = _h.World.At(b, 5);
        // the mod's own claim (InstanceData.Claim) takes the same rules: the record's item only
        var e = TestMods.As(_h.Mod, () => InstanceData.Claim(kept, bow));
        Assert.False(e.Ok);
        Assert.Contains("item type", e.Reason);
        var discarded = Commands.Execute(CommandSource.Console, $"/instances discard {kept.RecordId}");
        Assert.Contains("give a reason", discarded.Error);
        Assert.True(Commands.Execute(CommandSource.Console, $"/instances discard {kept.RecordId} the player kept this world's").Ok);
        Assert.Empty(KeptHere());
        Assert.Empty(RecordHere().Parked);

        // bytes that do not read: kept as they came, never claimed, discarded by the offer's id and a reason
        var c = Join(Enter(_rootB, "world-b", load: null));
        var link = new TestLink(c) { HoldOffers = true };
        Step((c, link));
        var raw = new byte[] { 0xff, 0xfe, (byte)'{' };
        CarriedSync.Offered(c, link.Offers[0] with { Snapshot = raw });
        Step((c, link));
        var opaque = Assert.Single(RecordHere().Parked);
        Assert.Equal(raw, opaque.Opaque);  // exactly as it came (not a lossy text decode)
        Assert.Contains("cannot be claimed", Commands.Execute(CommandSource.Console, $"/instances claim {opaque.Id} {c.Value} 3 x").Error);
        Assert.Contains("with a reason", Commands.Execute(CommandSource.Console, $"/instances discard {opaque.Id}").Error);
        Assert.True(Commands.Execute(CommandSource.Console, $"/instances discard {opaque.Id} garbage from a broken client").Ok);
        Assert.Empty(RecordHere().Parked);
    }

    [Fact]
    public void ANewArrivalNeverResolvesAnOlderDispute()
    {
        var (_, s1) = FirstVisit();
        Assert.True(CarriedCompanion.Write(Hero.Id, CarriedCodec.Encode(Dispute(s1, 77)), out _));
        var b = Join(Enter(_h.Root, "world-a", load: 1));
        Step((b, new TestLink(b)));
        SetTravels(_h.World.At(b, 3), 8);
        Save(b, 2);
        var kept = Assert.Single(KeptHere());

        // the player's copy is lost (another machine): that visit has none, this world's values go to the player
        File.Delete(CarriedCompanion.PathOf(Hero.Id));
        File.Delete(CarriedCompanion.PathOf(Hero.Id) + ".prev");  // (the copy before is read when the newest is gone)
        var c = Join(Enter(_h.Root, "world-a", load: 2));
        Step((c, new TestLink(c)));
        Assert.Equal(CarriedVerdict.Missing, CarriedSync.VisitOf(c)!.Verdict);
        SetTravels(_h.World.At(c, 3), 9);
        Save(c, 3);
        Assert.Equal(RecordHere().Ledger.LastId, Copy()!.Id);
        Assert.Equal(kept.RecordId, Assert.Single(KeptHere()).RecordId);

        // the player's next copy descends from this world's: taken, and the older dispute is still there
        var d = Join(Enter(_rootB, "world-b", load: null));
        Step((d, new TestLink(d)));
        SetTravels(_h.World.At(d, 3), 20);
        Save(d, 1);
        var back = Join(Enter(_h.Root, "world-a", load: 3));
        Step((back, new TestLink(back)));
        Assert.Equal(CarriedVerdict.Accept, CarriedSync.VisitOf(back)!.Verdict);
        Assert.Equal(20, Travels(_h.World.At(back, 3)));
        var still = Assert.Single(KeptHere());  // never resolved by a new arrival
        Assert.Equal((kept.RecordId, 77), (still.RecordId, still.Value!.Count));
    }

    /// <summary>A world save with no character in game (nothing of the player is captured).</summary>
    private void SaveWithoutThePlayer(uint revision)
    {
        Store.Stage(revision, SaveReason.Request, late: false);
        Store.Stage(revision, SaveReason.Request, late: false, snapshot: true);
        _fake.SaveRevision = revision;
        _fake.SavesSeq = revision * 10;
        _fake.CapturesDone();
        Store.Commit(revision, 1000 + revision, SaveReason.Request);
        Written();
        Store.Carried.PollWrites();
    }

    [Fact]
    public void AValueChangedHereAfterTheCharacterLeftIsNotReplacedSilentlyByItsNextCopyEvenAfterARestart()
    {
        var (a, s1) = FirstVisit();
        _h.World.Leave(a);
        Step();
        _h.Tick();
        // a paid change of this world's settled on the character's waiting record (PaidChanges.Settle marks it so)
        Store.Carried.ChangedHere(Hero, "paid change test settled after the character left");
        SaveWithoutThePlayer(2);

        // the player plays world B; that copy descends from this world's last snapshot
        var c = Join(Enter(_rootB, "world-b", load: null));
        Step((c, new TestLink(c)));
        Assert.Equal(CarriedVerdict.Accept, CarriedSync.VisitOf(c)!.Verdict);
        SetTravels(_h.World.At(c, 3), 30);
        Save(c, 1);
        var fromB = Copy()!;
        Assert.Contains(s1.Id, fromB.Ancestry);

        // world A again, from its save (the mark is in it): the copy is kept, not taken over this world's values
        var home = Join(Enter(_h.Root, "world-a", load: 2));
        Assert.Contains("settled after the character left", RecordHere().ChangedHere);
        Step((home, new TestLink(home)));
        var v = CarriedSync.VisitOf(home)!;
        Assert.Equal((CarriedVerdict.Parked, false), (v.Verdict, v.Participates));
        Assert.Contains("changed the character's carried values after its last snapshot", v.Reason);
        Assert.Equal(7, Travels(_h.World.At(home, 3)));
        Assert.Equal(30, Assert.Single(KeptHere()).Value!.Count);  // the player's branch, claimable by the usual tools
        Assert.Equal(fromB.Id, Copy()!.Id);  // nothing replaced the player's copy this visit
        // the next snapshot holds this world's own values: the mark is gone
        Save(home, 3);
        Assert.Null(RecordHere().ChangedHere);
    }

    // ---- the ordinary progress veto: CharacterSync's session decides it once for the visit ----

    private static readonly BindingFlags AnyHidden = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;

    private static System.Collections.IDictionary Sessions =>
        (System.Collections.IDictionary)typeof(CharacterSync).GetField("Sessions", AnyHidden)!.GetValue(null)!;

    /// <summary>CharacterSync's session of the player (as its tick makes one): remote, or this machine's (hosted).</summary>
    private static object Session(EntityId player, bool local = false)
    {
        var type = typeof(CharacterSync).GetNestedType("Session", BindingFlags.NonPublic)!;
        var s = Activator.CreateInstance(type, AnyHidden, null, [Hero, player, "Hero"], null)!;
        type.GetField("Local", AnyHidden)!.SetValue(s, local);
        Sessions[player.Value] = s;
        return s;
    }

    /// <summary>The session's progress offer, as CharacterSync's handler takes it (once).</summary>
    private static CharResult ProgressOffer(object session)
    {
        session.GetType().GetField("Offered", AnyHidden)!.SetValue(session, true);
        var offered = new Dictionary<string, Dictionary<string, string>> { ["game"] = new() { ["points"] = "5" } };
        return (CharResult)typeof(CharacterSync).GetMethod("Decide", AnyHidden)!.Invoke(null, [session, 1L, offered])!;
    }

    private static IDisposable Veto(string why) => Events.On<CharacterImportingEvent>(e =>
    {
        e.Reason = why;
        e.Cancel();
    });

    [Fact]
    public void AProgressVetoRefusesTheVisitsCarriedValuesWhicheverComesFirstAndHoldsForTheWholeVisit()
    {
        var (_, s1) = FirstVisit();
        try
        {
            // the carried offer first: it waits for the progress decision, which a mod refuses
            var b = Join(Enter(_rootB, "world-b", load: null));
            var session = Session(b);
            var link = new TestLink(b);
            Step((b, link));
            var v = CarriedSync.VisitOf(b)!;
            Assert.True(v.OfferCame);
            Assert.False(v.Decided);
            using (Veto("progress is this server's"))
                Assert.False(ProgressOffer(session).Accepted);
            Step((b, link));
            Assert.Equal((CarriedVerdict.Refused, false), (v.Verdict, v.Participates));
            Assert.Contains("progress is this server's", v.Reason);
            Assert.Equal(-1, Travels(_h.World.At(b, 3)));
            // the handler is gone (the mod reloaded), the offer comes again: the visit's decision stays
            link.Deliver();
            Step((b, link));
            Assert.Equal(CarriedVerdict.Refused, v.Verdict);
            Assert.Equal(CharacterSync.Progress.Vetoed, CharacterSync.ProgressGate(b, Hero, out _));
            Assert.Equal(-1, Travels(_h.World.At(b, 3)));
            Save(b, 1);
            Assert.Empty(link.Of<CarriedUpdate>());
            Assert.Equal(s1.Id, Copy()!.Id);

            // the progress offer first: the carried offer is refused at once
            Sessions.Clear();
            var c = Join(Enter(_rootC, "world-c", load: null));
            var first = Session(c);
            using (Veto("not here"))
                ProgressOffer(first);
            Step((c, new TestLink(c)));
            Assert.Equal((CarriedVerdict.Refused, false), (CarriedSync.VisitOf(c)!.Verdict, CarriedSync.VisitOf(c)!.Participates));

            // the next visit (a new session, no veto) decides again: taken
            Sessions.Clear();
            var d = Join(Enter(_rootC, "world-c2", load: null));
            ProgressOffer(Session(d));
            Step((d, new TestLink(d)));
            Assert.Equal(CarriedVerdict.Accept, CarriedSync.VisitOf(d)!.Verdict);
            Assert.Equal(7, Travels(_h.World.At(d, 3)));
        }
        finally
        {
            Sessions.Clear();
        }
    }

    [Fact]
    public void AHostedPlayersVetoedProgressRefusesItsCarriedValuesAndAProgressOfferThatNeverComesTakesNothing()
    {
        FirstVisit();
        try
        {
            var b = Join(Enter(_rootB, "world-b", load: null));
            var local = Session(b, local: true);
            using (Veto("hosted rule"))
                ProgressOffer(local);  // a hosted game's sidecar is decided at the session's start
            Step((b, null));
            var v = CarriedSync.VisitOf(b)!;
            Assert.Equal((CarriedVerdict.Refused, false), (v.Verdict, v.Participates));
            Assert.Contains("hosted rule", v.Reason);

            // a remote player whose progress offer never comes: its carried values wait the window, then nothing is taken
            Sessions.Clear();
            var c = Join(Enter(_rootC, "world-c", load: null));
            Session(c);
            var link = new TestLink(c);
            for (var i = 0; i <= CarriedSync.OfferSteps; i++) Step((c, link));
            var vc = CarriedSync.VisitOf(c)!;
            Assert.Equal((true, true, false), (vc.Decided, vc.TimedOut, vc.Participates));
            Assert.Contains("progress offer did not come", vc.Reason);
            Assert.Equal(-1, Travels(_h.World.At(c, 3)));
        }
        finally
        {
            Sessions.Clear();
        }
    }

    [Fact]
    public void TheVisitsAreCharacterSyncsSessionsAndTheOfferWindowIsPlayerStoragesFifteenSeconds()
    {
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        try
        {
            // one rule for who is hosted-local: CharacterSync's, as it decided each session
            Session(a, local: true);
            var other = new EntityId(a.Value + 7);
            Session(other);
            var present = CarriedSync.Present();
            Assert.Equal([(a, true), (other, false)], present.Select(p => (p.Entity, p.Local)).OrderBy(p => p.Item1.Value));
            Assert.All(present, p => Assert.Equal(Hero, p.Key));
            Assert.All(present.Where(p => p.Local), p => Assert.Null(p.Link));
        }
        finally
        {
            Sessions.Clear();
        }

        // timing: the window is StorageOfferWindow's (15 s); before 1.0's follow-up the visit waited one step more
        Assert.Equal(StorageOfferWindow.TimeoutSteps, (ulong)CarriedSync.OfferSteps * CarriedSync.WindowPerStep);
        var silent = new TestLink(a) { HoldOffers = true };
        Step((a, silent));  // the visit begins (step 0 of its window)
        var v = CarriedSync.VisitOf(a)!;
        for (var i = 1; i < CarriedSync.OfferSteps; i++) Step((a, silent));
        Assert.False(v.Decided);  // 14 steps in: still waiting
        var storage = new StorageOfferWindow(0);
        Assert.False(storage.Poll(StorageOfferWindow.TimeoutSteps - 1, vanilla: false));
        Step((a, silent));  // 15 steps: decided, the same step player storage's window ends (the old rule took a 16th)
        Assert.True(storage.Poll(StorageOfferWindow.TimeoutSteps, vanilla: false));
        Assert.Equal((true, true), (v.Decided, v.TimedOut));
        Assert.Equal(5, silent.Of<CarriedHello>().Count());  // at 0, 3, 6, 9 and 12: none in the step the window ends
        Assert.Contains("asked 5 times", v.Reason);
    }

    // ---- a hello or its answer lost on the way (kiln#436): kiln.net says "sent" and drops it 2 s later behind a busy join ----

    [Fact]
    public void ALostHelloGoesAgainUntilTheOfferIsHere()
    {
        var (_, s1) = FirstVisit();
        var b = Join(Enter(_rootB, "world-b", load: null));
        var link = new TestLink(b) { LostHellos = 2 };
        Step((b, link));
        var v = CarriedSync.VisitOf(b)!;
        for (var i = 1; i < CarriedSync.HelloSteps; i++) Step((b, link));
        Assert.Single(link.Of<CarriedHello>());  // the first may still be waiting in kiln.net's queue
        Step((b, link));
        Assert.Equal(2, link.Of<CarriedHello>().Count());
        Assert.False(v.Decided);
        for (var i = 0; i < CarriedSync.HelloSteps; i++) Step((b, link));  // the third arrives and is answered
        Assert.Equal((CarriedVerdict.Accept, true), (v.Verdict, v.Participates));
        Assert.Equal(7, Travels(_h.World.At(b, 3)));
        Assert.Equal(s1.Id, v.CopyId);
        Assert.Equal(v.Token, Assert.Single(link.Of<CarriedHello>().Select(h => h.Visit).Distinct()));  // one visit, asked again
        for (var i = 0; i < CarriedSync.OfferSteps; i++) Step((b, link));
        Assert.Equal(3, link.Of<CarriedHello>().Count());  // answered: not asked again

        // the visit counts in full: its next save is the player's copy
        SetTravels(_h.World.At(b, 3), 8);
        Save(b, 1);
        Assert.Equal((2ul, "world-b"), (Copy()!.Revision, Copy()!.World));
    }

    [Fact]
    public void ALostOfferIsGivenAgainAndASecondOneChangesNothing()
    {
        var (_, s1) = FirstVisit();
        var b = Join(Enter(_rootB, "world-b", load: null));
        var link = new TestLink(b) { HoldOffers = true };  // the player's answer doesn't arrive
        Step((b, link));
        var v = CarriedSync.VisitOf(b)!;
        for (var i = 0; i < CarriedSync.HelloSteps; i++) Step((b, link));
        Assert.Equal(2, link.Offers.Count);
        Assert.All(link.Offers, o => Assert.Equal(CarriedCodec.Encode(s1), o.Snapshot));
        link.Deliver();
        CarriedSync.Offered(b, link.Offers[0] with { Snapshot = null });  // the first one after all, behind it: one offer counts
        Step((b, link));
        Assert.Equal((CarriedVerdict.Accept, true), (v.Verdict, v.Participates));
        Assert.Equal(7, Travels(_h.World.At(b, 3)));

        // a hello sent before the offer arrived reaches the player last: the visit's updates still land
        CarriedSync.ClientHello(link.Of<CarriedHello>().Last(), null);
        SetTravels(_h.World.At(b, 3), 8);
        Save(b, 1);
        Assert.Equal((2ul, "world-b"), (Copy()!.Revision, Copy()!.World));
        Assert.Equal(Copy()!.Id, v.AckedId);
    }

    [Fact]
    public void TheSameHelloAgainIsOneReadAndOneAnswerWhileTheFirstIsWaiting()
    {
        FirstVisit();
        var hello = new CarriedHello(Hero.Id, Guid.NewGuid(), CarriedSync.Format, 0, true);
        var reads = 0;
        CarriedCompanion.ResetForTests();
        WorldStore.IoHook = op => { if (op == "read") Interlocked.Increment(ref reads); };
        try
        {
            CarriedSync.ClientHello(hello, null);
            Written();
            var once = reads;
            Assert.NotEqual(0, once);
            CarriedSync.ClientHello(hello, null);
            Written();
            Assert.Equal(once, reads);
        }
        finally
        {
            WorldStore.IoHook = _hook;
        }
        var answers = 0;
        CarriedSync.SendOffer(0, _ => ++answers > 0);
        CarriedSync.SendOffer(0, _ => ++answers > 0);
        Assert.Equal(1, answers);
        CarriedSync.ClientHello(hello, null);  // asked again: the answer was lost
        Written();
        CarriedSync.SendOffer(0, _ => ++answers > 0);
        Assert.Equal(2, answers);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(24.5)]
    public void AStepIsASecondAtEveryTickRateAndAWorldThatStoodStillMakesOne(double ticksPerSecond)
    {
        CarriedSync.ResetForTests();
        var steps = 0;
        for (var i = 0; i < (int)(15 * ticksPerSecond) + 1; i++)
            if (CarriedSync.StepDue(1000 / ticksPerSecond)) steps++;
        Assert.Equal(15, steps);  // the window's 15 seconds; at 60 a second they were over after 6
        Assert.True(CarriedSync.StepDue(20_000));  // a long freeze
        Assert.False(CarriedSync.StepDue(1000 / ticksPerSecond));
    }

    [Fact]
    public void APauseWithRemainderAndNonFiniteDeltasNeverFireTwoStepsOrPoisonTheClock()
    {
        CarriedSync.ResetForTests();
        Assert.False(CarriedSync.StepDue(0));  // first step
        Assert.True(CarriedSync.StepDue(20_990));  // long pause whose remainder mod 1 s is nearly a second
        Assert.False(CarriedSync.StepDue(1000 / 60.0));  // still one step, not a second one 16 ms later

        CarriedSync.ResetForTests();
        Assert.False(CarriedSync.StepDue(990));
        Assert.True(CarriedSync.StepDue(20_000));
        Assert.False(CarriedSync.StepDue(1000 / 60.0));

        CarriedSync.ResetForTests();
        Assert.False(CarriedSync.StepDue(-5_000));
        Assert.False(CarriedSync.StepDue(double.NaN));
        Assert.False(CarriedSync.StepDue(double.PositiveInfinity));
        Assert.False(CarriedSync.StepDue(double.NegativeInfinity));
        Assert.False(CarriedSync.StepDue(1000 / 60.0));
        var steps = 0;
        for (var i = 0; i < 15 * 60; i++)
            if (CarriedSync.StepDue(1000 / 60.0)) steps++;
        Assert.Equal(15, steps);
    }

    [Fact]
    public void ALeavingPlayerIsNotReopenedByAStalePresenceScanAndRepeatsStop()
    {
        // undecided player leaves before CharacterSync's next scan: no phantom visit, no more hellos
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        var linkA = new TestLink(a) { HoldOffers = true };
        Step((a, linkA));
        Assert.NotNull(CarriedSync.VisitOf(a));
        _h.World.BeginLeave(a);
        _h.World.Holders[a.Value].Identity = _h.World.Holders[a.Value].Identity with { Visit = 0 };
        Step((a, linkA));  // stale roster still lists the player
        Assert.Null(CarriedSync.VisitOf(a));
        for (var i = 0; i < CarriedSync.HelloSteps; i++) Step((a, linkA));
        Assert.Single(linkA.Of<CarriedHello>());

        // undecided player fires PlayerLeftEvent between scans: dropped at once, late offer ignored
        var w = Enter(_rootB, "world-b", load: null);
        var last = new Player { State = PlayerState.InGame, AccountId = Hero.Account, Handle = 64, JoinedStep = 31 };
        var b = Join(w, entity =>
        {
            last = last with { Entity = entity };
            w.Holders[entity.Value].Identity = w.Holders[entity.Value].Identity with { Visit = ((PlayerRef)last).Entity.Serial };
            return PairsOf(w, entity);
        });
        var linkB = new TestLink(b) { HoldOffers = true };
        Step((b, linkB));
        var vb = CarriedSync.VisitOf(b)!;
        w.BeginLeave(b);
        w.Holders[b.Value].Identity = w.Holders[b.Value].Identity with { Visit = 0 };
        var left = new PlayerEvent(2ul, false, 56, last);
        Events.Post((PlayerLeftEvent)Activator.CreateInstance(typeof(PlayerLeftEvent), Hidden, null, [left], null)!);
        Assert.Null(CarriedSync.VisitOf(b));
        CarriedSync.Offered(b, linkB.Offers[0]);
        Assert.False(vb.OfferCame);

        // decided player leaves and Step sees Visit == 0 before OnPlayerLeft: closed into Leaving and leave save still lands
        var wC = Enter(_rootC, "world-c", load: null);
        var c = Join(wC);
        var linkC = new TestLink(c);
        Step((c, linkC));
        SetTravels(wC.At(c, 3), 7);
        Save(c, 1);
        SetTravels(wC.At(c, 3), 42);
        wC.BeginLeave(c);
        wC.Holders[c.Value].Identity = wC.Holders[c.Value].Identity with { Visit = 0 };
        Step((c, linkC));  // stale roster still lists c
        Assert.Null(CarriedSync.VisitOf(c));
        Save(c, 2);
        Assert.True(linkC.Of<CarriedUpdate>().Last().Final);
        Assert.Contains("t42", Assert.Single(Copy()!.Entries).Json);
    }

    [Fact]
    public void ALateHelloAfterTheWorldsVerdictOrAnUpdateIsIgnoredAndDoesNotEnableUpdates()
    {
        var (_, s1) = FirstVisit();
        const BindingFlags shared = BindingFlags.NonPublic | BindingFlags.Static;
        var server = typeof(Network).Assembly.GetType("Kiln.NetEngine")!.GetField("_link", shared)!;
        var saved = server.GetValue(null);
        var peer = (NetPeer)Activator.CreateInstance(typeof(NetPeer), Hidden, null, [uint.MaxValue], null)!;
        typeof(NetPeer).GetProperty(nameof(NetPeer.State))!.SetValue(peer, NetPeerState.Ready);
        var ctx = (NetContext)Activator.CreateInstance(typeof(NetContext), Hidden, null, [null, peer, NetDirection.ToClient], null)!;
        var onHello = typeof(CarriedSync).GetMethod("OnHello", shared)!;
        var onResult = typeof(CarriedSync).GetMethod("OnResult", shared)!;
        var bytes = CarriedCodec.Encode(s1);
        var reads = 0;
        var answers = 0;
        try
        {
            server.SetValue(null, peer);
            // timed out while the first read was still waiting: a late repeat of that hello must not re-read or enable updates
            var hello1 = new CarriedHello(Hero.Id, Guid.NewGuid(), CarriedSync.Format, 0, true);
            onHello.Invoke(null, [hello1, ctx]);
            Written();
            onResult.Invoke(null, [new CarriedResult(Hero.Id, hello1.Visit, CarriedVerdict.Missing, "timed out", 0), ctx]);
            CarriedCompanion.ResetForTests();
            WorldStore.IoHook = op => { if (op == "read") Interlocked.Increment(ref reads); };
            onHello.Invoke(null, [hello1, ctx]);
            Written();
            CarriedSync.SendOffer(0, _ => ++answers > 0);
            Assert.Equal(0, reads);
            Assert.Equal(0, answers);
            Assert.False(CarriedSync.ClientUpdate(new(Hero.Id, hello1.Visit, s1.Id, bytes, false)));

            // an update already arrived (even without a result): a late repeat of that hello does not re-read, updates keep landing
            WorldStore.IoHook = _hook;
            var hello2 = new CarriedHello(Hero.Id, Guid.NewGuid(), CarriedSync.Format, 0, true);
            onHello.Invoke(null, [hello2, ctx]);
            Written();
            CarriedSync.SendOffer(0, _ => ++answers > 0);
            Assert.Equal(1, answers);
            Assert.True(CarriedSync.ClientUpdate(new(Hero.Id, hello2.Visit, s1.Id, bytes, false)));
            Written();
            CarriedCompanion.ResetForTests();
            WorldStore.IoHook = op => { if (op == "read") Interlocked.Increment(ref reads); };
            onHello.Invoke(null, [hello2, ctx]);
            Written();
            CarriedSync.SendOffer(0, _ => ++answers > 0);
            Assert.Equal(0, reads);
            Assert.Equal(1, answers);
            Assert.True(CarriedSync.ClientUpdate(new(Hero.Id, hello2.Visit, s1.Id, bytes, false)));

            // a new visit of the same character answers again as usual
            WorldStore.IoHook = _hook;
            var hello3 = new CarriedHello(Hero.Id, Guid.NewGuid(), CarriedSync.Format, 0, true);
            onHello.Invoke(null, [hello3, ctx]);
            Written();
            CarriedSync.SendOffer(0, _ => ++answers > 0);
            Assert.Equal(2, answers);
        }
        finally
        {
            WorldStore.IoHook = _hook;
            server.SetValue(null, saved);
        }
    }

    [Fact]
    public void DetachedClosesVisitsCancelsPendingHostedReadsAndResetsTheStepClock()
    {
        CarriedSync.ResetForTests();
        Assert.False(CarriedSync.StepDue(990));
        CarriedSync.Detached();
        Assert.False(CarriedSync.StepDue(20));

        FirstVisit();
        var b = Join(Enter(_rootB, "world-b", null));
        CarriedCompanion.ResetForTests();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        WorldStore.IoHook = op =>
        {
            if (op != "read") return;
            entered.Set();
            release.Wait(5000);
        };
        try
        {
            Step((b, null));
            var v = CarriedSync.VisitOf(b)!;
            Assert.True(entered.Wait(5000));
            var read = v.LocalRead!;
            CarriedSync.Detached();
            Assert.True(v.Closed);
            Assert.True(read.Canceled);
            Assert.Null(CarriedSync.VisitOf(b));
        }
        finally
        {
            release.Set();
            Written();
            WorldStore.IoHook = _hook;
        }
    }

    [Fact]
    public void AFailedHelloSendRetriesOnTheNextStepAndStopsOnceAnsweredOrClosed()
    {
        var (_, s1) = FirstVisit();
        var b = Join(Enter(_rootB, "world-b", load: null));
        var link = new TestLink(b) { FailHellos = 1, LostHellos = 1 };
        Step((b, link));  // step 0: send fails -> retried at step 1
        var v = CarriedSync.VisitOf(b)!;
        Assert.Empty(link.Of<CarriedHello>());
        Assert.False(v.HelloSent);
        Step((b, link));  // step 1: sent (lost on wire), next due at step 4
        Assert.Single(link.Of<CarriedHello>());
        link.FailHellos = 1;  // step 4 repeat fails synchronously -> retried at step 5
        Step((b, link));  // step 2
        Step((b, link));  // step 3
        Step((b, link));  // step 4: repeat send fails
        Assert.Single(link.Of<CarriedHello>());
        Step((b, link));  // step 5: repeat succeeds and is answered
        Assert.Equal(2, link.Of<CarriedHello>().Count());
        Assert.Equal((CarriedVerdict.Accept, true), (v.Verdict, v.Participates));
        Assert.Equal(s1.Id, v.CopyId);
        for (var i = 0; i < CarriedSync.OfferSteps; i++) Step((b, link));
        Assert.Equal(2, link.Of<CarriedHello>().Count());

        // imports off with a lost hello: repeats until the withheld answer arrives, then stops
        Directory.CreateDirectory(KilnPaths.Config);
        File.WriteAllText(Path.Combine(KilnPaths.Config, "characters.json"), "{\"importProgress\":false}");
        var c = Join(Enter(_rootC, "world-c", load: null));
        var linkC = new TestLink(c) { LostHellos = 1 };
        Step((c, linkC));
        for (var i = 0; i < CarriedSync.HelloSteps; i++) Step((c, linkC));
        var vc = CarriedSync.VisitOf(c)!;
        Assert.Equal((true, false), (vc.Decided, vc.Participates));
        Assert.Equal(2, linkC.Of<CarriedHello>().Count());
        for (var i = 0; i < CarriedSync.OfferSteps; i++) Step((c, linkC));
        Assert.Equal(2, linkC.Of<CarriedHello>().Count());
    }

    [Fact]
    public void ARejoinStartsANewVisitAndIgnoresLateOffersFromThePreviousOne()
    {
        var (_, s1) = FirstVisit();
        var w = Enter(_rootB, "world-b", load: null);
        var first = Join(w);
        var link1 = new TestLink(first) { HoldOffers = true };
        Step((first, link1));
        var v1 = CarriedSync.VisitOf(first)!;
        var staleOffer = Assert.Single(link1.Offers);

        w.BeginLeave(first);
        Step();  // player left
        Assert.Null(CarriedSync.VisitOf(first));
        w.Crash(first);
        var second = Join(w);
        var link2 = new TestLink(second) { HoldOffers = true };
        Step((second, link2));
        var v2 = CarriedSync.VisitOf(second)!;
        Assert.NotEqual(v1.Token, v2.Token);

        // late offer from visit 1 (same character, old token) is ignored; visit 2's own offer is accepted
        CarriedSync.Offered(second, staleOffer);
        Assert.False(v2.OfferCame);
        link2.Deliver();
        Step((second, link2));
        Assert.Equal((CarriedVerdict.Accept, true), (v2.Verdict, v2.Participates));
        Assert.Equal(s1.Id, v2.CopyId);
        Assert.Equal(7, Travels(w.At(second, 3)));
    }

    // ---- the player's side: writes off the tick, acknowledged only when that exact write landed for its visit ----

    [Fact]
    public void AnUpdateIsWrittenOffTheTickAndAcknowledgedOnlyForItsVisitOnceItLanded()
    {
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        var link = new TestLink(a) { HoldWrites = true };
        Step((a, link));
        var v = CarriedSync.VisitOf(a)!;
        SetTravels(_h.World.At(a, 3), 1);
        Save(a, 1);
        var s1 = Assert.Single(link.Of<CarriedUpdate>());
        Assert.Null(v.AckedId);  // not acknowledged before it landed
        Assert.Equal(s1.Id, Copy()!.Id);  // the newest: what the next hello offers
        link.Land();
        Assert.Equal(s1.Id, v.AckedId);
        Assert.True(File.Exists(CarriedCompanion.PathOf(Hero.Id)));

        // a failed write on the player's disk: no ack, the file before stays; the world sends it again and that one lands
        SetTravels(_h.World.At(a, 3), 2);
        WorldStore.IoHook = op =>  // the player's disk only (the world's writes land)
        {
            if (op is "create" && Environment.StackTrace.Contains(nameof(CarriedCompanion))) throw new IOException("disk full");
        };
        Save(a, 2);
        link.Land();
        WorldStore.IoHook = _hook;
        var s2 = link.Of<CarriedUpdate>().Last();
        Assert.NotEqual(s1.Id, s2.Id);
        Assert.NotEqual(s2.Id, v.AckedId);
        Assert.Equal(s1.Id, CarriedCodec.Decode(File.ReadAllBytes(CarriedCompanion.PathOf(Hero.Id)), Hero.Id, out _, out _)!.Id);
        for (var i = 0; i < CarriedSync.RetrySteps; i++) Step((a, link));
        link.Land();
        Assert.Equal(s2.Id, v.AckedId);

        // an update that does not read, or names another id: never written, never acknowledged
        var forged = s2 with { Id = new string('0', 64) };
        Assert.True(CarriedSync.ClientUpdate(forged));
        Assert.True(CarriedSync.ClientUpdate(s2 with { Snapshot = "{"u8.ToArray() }));
        Written();
        Assert.Empty(CarriedSync.ClientAcks());
        Assert.Equal(s2.Id, Copy()!.Id);

        // two updates waiting: the newest is written once and only it is acknowledged
        SetTravels(_h.World.At(a, 3), 3);
        link.HoldWrites = true;
        Save(a, 3);
        var s3 = link.Of<CarriedUpdate>().Last();
        Assert.True(CarriedSync.ClientUpdate(s2));
        Assert.True(CarriedSync.ClientUpdate(s3));
        Written();
        var acks = CarriedSync.ClientAcks().ToList();
        Assert.Equal(s3.Id, Assert.Single(acks).Id);
        Assert.Equal(s3.Id, Copy()!.Id);
    }

    [Fact]
    public void AWriteThatLandsAfterTheNextVisitBeganIsNotAcknowledgedAndThatVisitIsOfferedTheNewestCopy()
    {
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        var link = new TestLink(a) { HoldWrites = true };
        Step((a, link));
        SetTravels(_h.World.At(a, 3), 1);
        Save(a, 1);
        var s1 = Assert.Single(link.Of<CarriedUpdate>());
        // the player is in another world before the write lands: its hello offers the newest copy (the one being written)
        var hello = new CarriedHello(Hero.Id, Guid.NewGuid(), CarriedSync.Format, 256 * 1024, true);
        var offer = AnswerHello(hello, 256 * 1024);
        Assert.Equal(s1.Snapshot, offer.Snapshot);
        Written();
        Assert.Empty(CarriedSync.ClientAcks());  // A's visit is over here: no ack goes to the next world
        Assert.Equal(s1.Id, CarriedCodec.Decode(File.ReadAllBytes(CarriedCompanion.PathOf(Hero.Id)), Hero.Id, out _, out _)!.Id);
        Assert.Null(CarriedSync.VisitOf(a)!.AckedId);

        // an update of this visit, then the player switches to another character before it lands: written, not acknowledged
        var s2 = s1 with { Visit = hello.Visit };
        Assert.True(CarriedSync.ClientUpdate(s2));
        var other = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-000000000002");
        Assert.Null(AnswerHello(new CarriedHello(other, Guid.NewGuid(), CarriedSync.Format, 0, true), 0).Snapshot);
        Written();
        Assert.Empty(CarriedSync.ClientAcks());
        Assert.False(CarriedSync.ClientUpdate(s2));  // the earlier character's visit is over: nothing more of it is written
    }

    [Fact]
    public void TheLargestUpdateKilnNetCarriesCostsTheTickOnlyItsHandOff()
    {
        // a snapshot near 16 MiB (kiln.net's largest message), each value under InstanceStore's 64 KiB value bound: measured, the
        // decode and the write through are the writer's
        var entries = Enumerable.Range(0, 255).Select(i => new CarriedEntry(i < 16 ? CarriedPlace.Worn : CarriedPlace.Main,
            (uint)(i < 16 ? i : i - 16), Rec.Sword.Value, (ulong)i + 1, "sword-mod", "travels",
            $"{{\"Count\":{i},\"Tag\":\"{new string('x', 63 * 1024)}\"}}")).ToList();
        var snapshot = new CarriedSnapshot(Hero.Id, "world-a", 1, 1, [], 0x1234, entries);
        var bytes = CarriedCodec.Encode(snapshot);
        Assert.InRange(bytes.Length, 15 * 1024 * 1024, CarriedCodec.MaxBytes);
        var hello = new CarriedHello(Hero.Id, Guid.NewGuid(), CarriedSync.Format, 0, true);
        AnswerHello(hello, 0);
        var update = new CarriedUpdate(Hero.Id, hello.Visit, snapshot.Id, bytes, false);
        var cold = System.Diagnostics.Stopwatch.StartNew();  // the first call of the process (its code compiled)
        Assert.True(CarriedSync.ClientUpdate(update));
        cold.Stop();
        var writer = System.Diagnostics.Stopwatch.StartNew();
        Written();
        var ack = Assert.Single(CarriedSync.ClientAcks());
        writer.Stop();
        Assert.Equal(snapshot.Id, ack.Id);

        // the next one, as a running game hands it off
        var next = new CarriedSnapshot(Hero.Id, "world-a", 2, 2, [snapshot.Id], 0x1234, entries);
        var nextBytes = CarriedCodec.Encode(next);
        var nextUpdate = new CarriedUpdate(Hero.Id, hello.Visit, next.Id, nextBytes, false);
        var tickThread = Environment.CurrentManagedThreadId;
        var fileOps = 0;                                                 // on the tick thread
        var hook = WorldStore.IoHook;
        WorldStore.IoHook = _ => { if (Environment.CurrentManagedThreadId == tickThread) fileOps++; };
        System.Diagnostics.Stopwatch tick;
        long allocated;
        try
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            tick = System.Diagnostics.Stopwatch.StartNew();
            Assert.True(CarriedSync.ClientUpdate(nextUpdate));
            tick.Stop();
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Written();
        }
        finally
        {
            WorldStore.IoHook = hook;
        }
        Assert.Equal(next.Id, Assert.Single(CarriedSync.ClientAcks()).Id);
        var decode = System.Diagnostics.Stopwatch.StartNew();
        Assert.NotNull(CarriedCodec.Decode(bytes, Hero.Id, out _, out _));
        decode.Stop();
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"carried update {bytes.Length} bytes: tick hand-off {tick.Elapsed.TotalMilliseconds:F3} ms (first call of the process " +
            $"{cold.Elapsed.TotalMilliseconds:F2} ms), writer decode+check+write through {writer.Elapsed.TotalMilliseconds:F1} ms " +
            $"(decode alone {decode.Elapsed.TotalMilliseconds:F1} ms)");
        // the tick's part is its hand-off: no file of its own, and no decode or copy of the snapshot (either allocates more
        // than its size). What it allocates says so on a busy machine too; how long it took does not.
        Assert.Equal(0, fileOps);
        Assert.True(allocated < bytes.Length / 16, $"the tick thread allocated {allocated} bytes for a {nextBytes.Length}-byte update");
    }

    [Fact]
    public void CarriedReviewEmptyDisputeSurvivesRestart()
    {
        var (player, s) = FirstVisit();
        var empty = new CarriedSnapshot(Hero.Id, "world-z", 1, 1, [], s.Witness, []);
        var bytes = CarriedCodec.Encode(empty);
        Assert.True(Store.Carried.Park(Hero, bytes, empty.Entries, 1, "conflict", "test").Kept);
        Save(player, 2);
        Enter(_h.Root, "world-a", 2);
        Assert.Null(RecordHere().Unreadable);
        var p = Assert.Single(RecordHere().Parked);
        Assert.Equal(bytes, p.Opaque);
        Assert.True(Store.Carried.DiscardOpaque(Hero, p.Id, "admin chose local"));
    }

    [Fact]
    public void CarriedReviewSameWorldRejoinNeverPushesTheOldCommitOverADescendant()
    {
        var (a, s) = FirstVisit();
        _h.World.Leave(a);
        _h.Tick();
        Step();
        var next = new CarriedSnapshot(Hero.Id, "world-z", 5, 2, [s.Id], s.Witness, Dispute(s, 82).Entries);
        Assert.True(CarriedCompanion.Write(Hero.Id, CarriedCodec.Encode(next), out _));
        var b = Join(_h.World);
        var link = new TestLink(b);
        Step((b, link));
        Assert.Equal(CarriedVerdict.Accept, CarriedSync.VisitOf(b)!.Verdict);
        Assert.Equal(82, Travels(_h.World.At(b, 3)));
        Assert.Empty(link.Of<CarriedUpdate>());
        Assert.Equal(next.Id, Copy()!.Id);
    }

    [Fact]
    public void CarriedReviewDelayedCommitIsOnlyForItsOriginalVisit()
    {
        var (a, _) = FirstVisit();
        SetTravels(_h.World.At(a, 3), 10);
        Save(a, 2, commit: false);
        Written();
        _h.World.Leave(a);
        _h.Tick();
        Step();
        File.Delete(CarriedCompanion.PathOf(Hero.Id));
        var b = Join(_h.World);
        var link = new TestLink(b);
        Step((b, link));
        Store.Commit(2, 1002, SaveReason.Request);
        Written();
        Store.Carried.PollWrites();
        Assert.Empty(link.Of<CarriedUpdate>());
        Assert.Null(Copy());
    }

    [Fact]
    public void CarriedReviewImportCallbackCannotRedirectToChest()
    {
        FirstVisit();
        var w = Enter(_rootB, "world-b", null);
        var b = Join(w);
        var chest = w.Chest(ChestTemplate, A);
        var sword = w.At(b, 3);
        using (Events.On<CarriedItemsImportingEvent>(_ => w.Move(sword, chest, 1)))
            Step((b, new TestLink(b)));
        Assert.Equal(-1, Travels(sword));
        Assert.Equal(7, Assert.Single(KeptHere()).Value!.Count);
    }

    [Fact]
    public void CarriedReviewClaimRechecksSelectionAfterCallback()
    {
        var (a, s) = FirstVisit();
        var d = Dispute(s, 100);
        Assert.True(Store.Carried.Park(Hero, CarriedCodec.Encode(d), d.Entries, 1, "conflict", "test").Kept);
        var kept = Assert.Single(KeptHere());
        var sword = _h.World.At(a, 3);
        TestMods.As(_h.Mod, () => sword.Remove(_travels));
        using (Events.On<CarriedItemsImportingEvent>(_ => SetTravels(sword, 99)))
            Assert.False(TestMods.As(_h.Mod, () => InstanceData.Claim(kept, sword)).Ok);
        Assert.Equal(99, Travels(sword));
        Assert.Single(KeptHere());
    }

    [Fact]
    public void CarriedReviewSeparateOffersAndWorldBudgetsSurviveReload()
    {
        var (a, s) = FirstVisit();
        var entries = Enumerable.Range(0, 248).Select(i => s.Entries[0] with { Index = (uint)i }).ToArray();
        var d = new CarriedSnapshot(Hero.Id, "world-z", 1, 1, [], s.Witness, entries);
        Assert.True(Store.Carried.Park(Hero, CarriedCodec.Encode(d), d.Entries, 1, "conflict", "test").Kept);
        for (int slot = 10; slot < 30; ++slot) _h.Tag(_h.World.Give(a, slot, Rec.Of(Rec.Ring)), slot);
        Save(a, 2);
        var b = Join(Enter(_h.Root, "world-a", 2));
        Step((b, new TestLink(b)));
        Assert.Equal(248, KeptHere().Count);
        for (int slot = 10; slot < 30; ++slot) Assert.Equal(slot, _h.Count(_h.World.At(b, slot)));
    }

    [Fact]
    public void CarriedReviewParkingAndResolvingTwoModsOnOneItem()
    {
        var (a, s) = FirstVisit();
        var d = Dispute(s, 100);
        var other = TestMods.Create("second-mod");
        other.BuiltForApi = new Version(1, 0, 0);
        var second = _h.Declare<Kills>("travels", CarriedOptions, other);
        var both = new CarriedSnapshot(Hero.Id, "world-z", 1, 1, [], s.Witness,
            [d.Entries[0], d.Entries[0] with { Mod = other.Info.Id }]);
        var bytes = CarriedCodec.Encode(both);
        var obj = Store.Carried.Park(Hero, bytes, both.Entries, 1, "conflict", "test");
        Assert.True(obj.Kept);
        Assert.True(Store.Carried.Park(Hero, bytes, both.Entries, 1, "again", "test").Kept);
        var mine = Assert.Single(KeptHere());
        var sword = _h.World.At(a, 3);
        TestMods.As(_h.Mod, () => sword.Remove(_travels));
        Assert.True(TestMods.As(_h.Mod, () => InstanceData.Claim(mine, sword)).Ok);
        Assert.Equal(100, Travels(sword));
        Assert.Single(RecordHere().Parked);
        Save(a, 2);
        var b = Join(Enter(_h.Root, "world-a", 2));
        Step((b, new TestLink(b)));
        second = _h.Declare<Kills>("travels", CarriedOptions, other);
        var theirs = TestMods.As(other, () => Assert.Single(InstanceData.Parked(second)));
        Assert.Equal(mine.RecordId, theirs.RecordId);
        Assert.True(TestMods.As(other, () => InstanceData.Discard(theirs)));
        Assert.Empty(RecordHere().Parked);
        Assert.Equal(100, Travels(_h.World.At(b, 3)));
        Assert.Equal(2, _h.Events.OfType<InstanceDataParkedEvent>().Count(e => e.Detail.Contains(obj.Offer!.Id)));
    }

    [Fact]
    public void CarriedReviewNoSnapshotOfUnserializableNewValue()
    {
        var (a, s) = FirstVisit();
        var key = _h.Declare<Kills>("other", CarriedOptions);
        _h.Get(_h.World.At(a, 3), key).Tag = new string('x', InstanceStore.MaxValueBytes);
        _h.Get(_h.World.At(a, 3), _travels).Count = 99;
        Save(a, 2);
        Assert.Equal(s.Id, Copy()!.Id);
        Assert.NotNull(RecordHere().Degraded);
    }

    [Fact]
    public void CarriedReviewAllAndSyncRespectVisitAndKeyScope()
    {
        var (_, _) = FirstVisit();
        var b = Join(Enter(_h.Root, "world-a", 1));
        var link = new TestLink(b) { HoldOffers = true };
        Step((b, link));
        Assert.Throws<KilnUnavailableException>(() => TestMods.As(_h.Mod, () => InstanceData.All(_travels)));
    }

    [Fact]
    public void CarriedReviewReusedSlotNewVisitNeedsANewOffer()
    {
        var (a, _) = FirstVisit();
        var old = CarriedSync.VisitOf(a)!;
        _h.World.Leave(a);
        _h.World.Join(Hero, "Hero", reuseId: a);
        _fake.JoinRead(0, Hero.Account, Hero.Id, WitnessOf(_h.World, a));
        _fake.JoinApply(0, a.Value);
        _h.Tick();
        var next = new TestLink(a) { HoldOffers = true };
        Step((a, next));
        Assert.NotEqual(old.Token, CarriedSync.VisitOf(a)!.Token);
        Assert.Single(next.Offers);
        Assert.False(CarriedSync.VisitOf(a)!.Decided);
    }

    [Fact]
    public void CarriedReviewStartupWithRefusedJoinCannotApplyEmptyOffer()
    {
        var (_, s) = FirstVisit();
        var empty = new CarriedSnapshot(Hero.Id, "world-z", 1, 2, [s.Id], s.Witness, []);
        Assert.True(CarriedCompanion.Write(Hero.Id, CarriedCodec.Encode(empty), out _));
        _fake.CarriedRefuse = 8;
        var b = Join(Enter(_h.Root, "world-a", 1));
        Step((b, new TestLink(b)));
        Assert.False(CarriedSync.VisitOf(b)!.Participates);
        Assert.Equal(s.Id, RecordHere().Last!.Id);
    }

    [Fact]
    public void CarriedReviewReadsPhysicalJoinWhileStorageIsSettling()
    {
        FirstVisit();
        var w = Enter(_rootB, "world-b", null);
        var b = Join(w);
        Store.Instances.World = new StorageInstanceWorld(w, p => p, p => [p], _ => false);
        Step((b, new TestLink(b)));
        Assert.Equal(7, Travels(w.At(b, 3)));
        Assert.Empty(KeptHere());
    }

    [Fact]
    public void CarriedReviewRetriesUninitializedPhysicalJoin()
    {
        FirstVisit();
        var w = Enter(_rootB, "world-b", null);
        var b = Join(w);
        var link = new TestLink(b);
        w.Holders[b.Value].Initialized = false;
        Step((b, link));
        Assert.False(CarriedSync.VisitOf(b)!.Decided);
        w.Holders[b.Value].Initialized = true;
        Step((b, link));
        Assert.Equal(7, Travels(w.At(b, 3)));
        Assert.Empty(KeptHere());
    }

    [Fact]
    public void CarriedReviewHostedFinalPublicationSurvivesClose()
    {
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        Step((a, null));
        Written();
        Step((a, null));
        SetTravels(_h.World.At(a, 3), 10);
        Save(a, 1, commit: false);
        Written();
        CarriedSync.OnWorldClosing();
        Store.Commit(1, 1001, SaveReason.Shutdown);
        Store.CloseWorld();
        Written();
        Assert.Contains("t10", Assert.Single(Copy()!.Entries).Json);
    }

    [Fact]
    public void CarriedReviewWithheldSnapshotStaysOnClient()
    {
        var (_, s) = FirstVisit();
        var hello = new CarriedHello(Hero.Id, Guid.NewGuid(), CarriedSync.Format, 0, false);
        Assert.NotNull(AnswerHello(hello, 0).Withheld);
        var replacement = Dispute(s, 100);
        Assert.False(CarriedSync.ClientUpdate(new CarriedUpdate(Hero.Id, hello.Visit, replacement.Id, CarriedCodec.Encode(replacement), false)));
        Written();
        Assert.Equal(s.Id, Copy()!.Id);
    }

    [Fact]
    public void CarriedReviewReplacementStagingCannotPublishEarlierCaptures()
    {
        var (a, s) = FirstVisit();
        SetTravels(_h.World.At(a, 3), 10);
        Save(a, 2, commit: false);
        Written();
        Store.Stage(2, SaveReason.Request, late: false);
        Store.Commit(2, 1002, SaveReason.Request);
        Written();
        Store.Carried.PollWrites();
        Assert.Equal(s.Id, Copy()!.Id);
    }

    [Fact]
    public void CarriedReviewSameGenerationWrongSequenceDoesNotPublish()
    {
        var (a, s) = FirstVisit();
        SetTravels(_h.World.At(a, 3), 10);
        Save(a, 2, commit: false);
        Written();
        Store.Commit(2, 1002, SaveReason.Request, carriedSequence: 19);
        Written();
        Store.Carried.PollWrites();
        Assert.Equal(s.Id, Copy()!.Id);
        Save(a, 3, commit: false);
        Store.Commit(3, 1003, SaveReason.Request, carriedSequence: 30);
        Written();
        Store.Carried.PollWrites();
        Assert.Contains("t10", Assert.Single(Copy()!.Entries).Json);
    }

    [Fact]
    public void CarriedReviewGuardAccountOnlyHolder()
    {
        var a = _h.World.Join(new CharacterKey(Hero.Account, Guid.Empty), "unknown");
        var sword = _h.World.Give(a, 3, Rec.Of(Rec.Sword));
        Assert.Throws<KilnUnavailableException>(() => SetTravels(sword, 8));
        _h.Tag(sword, 9);
        Assert.Equal(9, _h.Count(sword));
    }

    [Fact]
    public void CarriedReviewForeignSelectionCannotResolveAnotherModsOffer()
    {
        var (a, s) = FirstVisit();
        var d = Dispute(s, 100);
        Assert.True(Store.Carried.Park(Hero, CarriedCodec.Encode(d), d.Entries, 1, "conflict", "test").Kept);
        var mine = Assert.Single(KeptHere());
        var other = TestMods.Create("second-mod");
        var sword = _h.World.At(a, 3);
        TestMods.As(_h.Mod, () => sword.Remove(_travels));
        Assert.Throws<ArgumentException>(() => TestMods.As(other, () => InstanceData.Claim(mine, sword)));
        Assert.Throws<ArgumentException>(() => TestMods.As(other, () => InstanceData.Discard(mine)));
        Assert.Equal(mine.RecordId, Assert.Single(KeptHere()).RecordId);
    }

    [Fact]
    public void CarriedReviewLegacyParkedBytesRemainInspectableAcrossSave()
    {
        var (a, s) = FirstVisit();
        var slot = Store.GetBundleRaw(CarriedStore.Scope(Hero), CarriedStore.Mod).Keys[CarriedStore.Key];
        var record = JsonNode.Parse(slot.Json!)!.AsObject();
        var bytes = CarriedCodec.Encode(Dispute(s, 51));
        record["parked"] = new JsonArray(new JsonObject
        {
            ["bytes"] = Encoding.UTF8.GetString(bytes), ["source"] = "player", ["reason"] = "old dispute", ["unixMs"] = 1,
        });
        slot.Json = record.ToJsonString();
        Store.Carried.Clear();
        var kept = Assert.Single(RecordHere().Parked);
        Assert.Equal(bytes, kept.Opaque);
        Assert.Empty(KeptHere());
        Save(a, 2);
        Enter(_h.Root, "world-a", 2);
        Assert.Equal(bytes, Assert.Single(RecordHere().Parked).Opaque);
        Assert.True(Store.Carried.DiscardOpaque(Hero, kept.Id, "review"));
    }

    [Theory]
    [InlineData("character")]
    [InlineData("snapshot")]
    [InlineData("revision")]
    public void CarriedReviewInconsistentStartupKeepsRecordIntact(string fault)
    {
        var (a, _) = FirstVisit();
        var slot = Store.GetBundleRaw(CarriedStore.Scope(Hero), CarriedStore.Mod).Keys[CarriedStore.Key];
        var record = JsonNode.Parse(slot.Json!)!.AsObject();
        if (fault == "character") record[fault] = Guid.NewGuid().ToString("D");
        else if (fault == "snapshot") record.Remove(fault);
        else record["ledger"]![fault] = 99;
        var original = slot.Json = record.ToJsonString();
        Store.Carried.Clear();
        Assert.Equal(original, RecordHere().Unreadable);
        Save(a, 2);
        Assert.Equal(original, slot.Json);
    }

    [Fact]
    public void CarriedRoundTwoLateRetryCannotRollBackTheLandedCopy()
    {
        var (a, first) = FirstVisit();
        var token = CarriedSync.VisitOf(a)!.Token;
        SetTravels(_h.World.At(a, 3), 41);
        Save(a, 2);
        var latest = Copy()!;
        Assert.True(latest.Revision > first.Revision);
        Assert.True(CarriedSync.ClientUpdate(new(Hero.Id, token, first.Id, CarriedCodec.Encode(first), false)));
        Written();
        Assert.Equal(latest.Id, Copy()!.Id);
        Assert.Empty(CarriedSync.ClientAcks());

        // A different world can legitimately replace the player's file with its own earlier revision.
        var visit = Guid.NewGuid();
        AnswerHello(new(Hero.Id, visit, CarriedSync.Format, 0, true), 0);
        Assert.True(CarriedSync.ClientUpdate(new(Hero.Id, visit, first.Id, CarriedCodec.Encode(first), false)));
        Written();
        Assert.Equal(first.Id, Assert.Single(CarriedSync.ClientAcks()).Id);
        Assert.Equal(first.Id, Copy()!.Id);
    }

    [Fact]
    public void CarriedRoundTwoAnUncheckedPendingUpdateIsNotAnOffer()
    {
        var (a, first) = FirstVisit();
        var other = Dispute(first, 19);
        Assert.True(CarriedSync.ClientUpdate(new(Hero.Id, CarriedSync.VisitOf(a)!.Token, first.Id, CarriedCodec.Encode(other), false)));
        var offer = AnswerHello(new(Hero.Id, Guid.NewGuid(), CarriedSync.Format, 0, true), 0);
        Assert.Equal(CarriedCodec.Encode(first), offer.Snapshot);
        Written();
        Assert.Empty(CarriedSync.ClientAcks());
    }

    [Fact]
    public void CarriedRoundTwoAnUnreadableDiskDoesNotMeanNoCopy()
    {
        var (_, first) = FirstVisit();
        WorldStore.IoHook = op => { if (op == "read") throw new IOException("temporarily inaccessible"); };
        var visit = Guid.NewGuid();
        var offer = AnswerHello(new(Hero.Id, visit, CarriedSync.Format, 0, true), 0);
        Assert.NotNull(offer.Withheld);
        Assert.Null(offer.Snapshot);
        var other = Dispute(first, 19);
        Assert.False(CarriedSync.ClientUpdate(new(Hero.Id, visit, other.Id, CarriedCodec.Encode(other), false)));
        Assert.False(CarriedCompanion.Write(Hero.Id, CarriedCodec.Encode(other), out _));
        WorldStore.IoHook = _hook;
        Assert.Equal(first.Id, Copy()!.Id);
    }

    [Fact]
    public void CarriedRoundTwoDamagedCurrentFormatCannotReplaceTheBackup()
    {
        var (_, first) = FirstVisit();
        var path = CarriedCompanion.PathOf(Hero.Id);
        File.Copy(path, path + ".prev");
        var broken = JsonNode.Parse(CarriedCodec.Encode(first))!;
        broken["revision"] = 88;
        File.WriteAllText(path, broken.ToJsonString());
        Assert.Equal(CarriedCodec.Encode(first), CarriedCompanion.Load(Hero.Id).Bytes);
        Assert.True(CarriedCompanion.Write(Hero.Id, CarriedCodec.Encode(Dispute(first, 19)), out _));
        Assert.Equal(CarriedCodec.Encode(first), File.ReadAllBytes(path + ".prev"));
        Assert.Equal(broken.ToJsonString(), File.ReadAllText(Assert.Single(Directory.GetFiles(CarriedCompanion.Dir, "*.corrupt-*"))));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("false")]
    [InlineData("[null]")]
    [InlineData("[\"unknown\"]")]
    [InlineData("[\"travels\",\"travels\"]")]
    public void CarriedRoundTwoInvalidScopeCannotBecomeWorldOrDropTheHolder(string value)
    {
        FirstVisit();
        var scope = $"{InstanceStore.CharacterPrefix}{Hero.Text}/sword-mod";
        var doc = _h.Bundle(1, scope)!;
        InstanceStore.ValidateHolders(scope, doc);
        var record = doc["holders"]![0]!["records"]![0]!;
        Assert.Equal("travels", record["carried"]![0]!.GetValue<string>());
        record["carried"] = JsonNode.Parse(value);
        Assert.Throws<InvalidDataException>(() => InstanceStore.ValidateHolders(scope, doc));
    }

    [Fact]
    public void CarriedRoundTwoAClaimCannotOutliveItsDeclaration()
    {
        var (a, first) = FirstVisit();
        var d = Dispute(first, 100);
        Assert.True(Store.Carried.Park(Hero, CarriedCodec.Encode(d), d.Entries, 1, "conflict", "test").Kept);
        var kept = Assert.Single(KeptHere());
        var sword = _h.World.At(a, 3);
        TestMods.As(_h.Mod, () => sword.Remove(_travels));
        using (Events.On<CarriedItemsImportingEvent>(_ => TestMods.Retire(_h.Mod)))
            Assert.False(TestMods.As(_h.Mod, () => InstanceData.Claim(kept, sword)).Ok);
        Assert.Empty(Store.Instances.CarriedKeysOf(sword));
        Assert.Single(RecordHere().Parked);
        RegisterCommand();
        var result = Commands.Execute(CommandSource.Console, $"/instances claim {kept.RecordId} {a.Value} 3 restore");
        Assert.Contains("no current declaration", string.Join("\n", result.Output));
        Assert.Empty(Store.Instances.CarriedKeysOf(sword));
        Assert.Single(RecordHere().Parked);
    }

    [Fact]
    public void CarriedRoundTwoInvalidParkedIndexSurvivesRestaging()
    {
        var (a, _) = FirstVisit();
        var slot = Store.GetBundleRaw(CarriedStore.Scope(Hero), CarriedStore.Mod).Keys[CarriedStore.Key];
        var record = JsonNode.Parse(slot.Json!)!.AsObject();
        record["parked"] = new JsonObject { ["bytes"] = "recover me" };
        var original = slot.Json = record.ToJsonString();
        Store.Carried.Clear();
        Assert.Equal(original, RecordHere().Unreadable);
        SetTravels(_h.World.At(a, 3), 12);
        Save(a, 2);
        Enter(_h.Root, "world-a", 2);
        Assert.Equal(original, RecordHere().Unreadable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CarriedRoundTwoACompleteRemovalCannotReappearOnALaterLookalike(bool mixed)
    {
        var (original, _) = FirstVisit();
        if (mixed)
        {
            _h.Tag(_h.World.At(original, 3), 53);
            Save(original, 2);
        }
        var w = Enter(_rootB, "world-b", null);
        var b = Join(w);
        Step((b, new TestLink(b)));
        var sword = w.At(b, 3);
        w.Move(sword, w.Chest(ChestTemplate, A), 0);
        Save(b, 1);
        Assert.Empty(Copy()!.Entries);
        Assert.Equal(7, Travels(sword));

        var a = Join(Enter(_h.Root, "world-a", mixed ? 2u : 1u));
        Step((a, new TestLink(a)));
        Assert.Equal(CarriedVerdict.Accept, CarriedSync.VisitOf(a)!.Verdict);
        Assert.Equal(ParkedState.SetAside, Assert.Single(KeptHere()).State);
        Save(a, 3);
        Assert.Empty(Copy()!.Entries);
        w = Enter(_h.Root, "world-a", 3);
        w.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword)), (5, Rec.Of(Rec.Bow))];
        a = Join(w);
        Step((a, new TestLink(a) { HasChannel = false }));
        Assert.Equal(-1, Travels(w.At(a, 3)));
        Assert.Equal(7, Assert.Single(KeptHere()).Value!.Count);
        if (mixed) Assert.Equal(53, _h.Count(w.At(a, 3)));
    }

    // A copy is a file on the player's machine, and any server they join writes it: its revision can be any number. The worlds
    // that take it go on, start the numbers again, and still know each other's snapshots.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void CarriedRoundNineACharacterIsNeverStuckAtTheLastRevision(uint below)
    {
        var (_, s) = FirstVisit();
        uint a = 1, b = 0;
        var last = new CarriedSnapshot(Hero.Id, "world-x", 1, ulong.MaxValue - below, [s.Id], s.Witness, s.Entries);
        Assert.True(CarriedCompanion.Write(Hero.Id, CarriedCodec.Encode(last), out _));
        var onB = Visit(_rootB, "world-b", null, CarriedVerdict.Accept);
        Stay(onB, ref b, 20, 5);  // every save of the one visit reaches the player
        Assert.Null(RecordHere().Degraded);
        Assert.Equal((CarriedVerdict.Same, 24), (CarriedSync.VisitOf(onB = Visit(_rootB, "world-b", b, CarriedVerdict.Same))!.Verdict, Travels(_h.World.At(onB, 3))));
        Stay(onB, ref b, 30, 2);
        var onA = Visit(_h.Root, "world-a", a, CarriedVerdict.Accept);
        Assert.Equal(31, Travels(_h.World.At(onA, 3)));
        Stay(onA, ref a, 40, 2);
        onB = Visit(_rootB, "world-b", b, CarriedVerdict.Accept);
        Assert.Equal(41, Travels(_h.World.At(onB, 3)));
        // the copy with the large number is known for what it is
        Assert.True(CarriedCompanion.Write(Hero.Id, CarriedCodec.Encode(last), out _));
        Expect(Come(_rootB, "world-b", b), CarriedVerdict.Stale, true, 31);
    }

    // Claiming or discarding a copy with such a revision decides for both worlds as any other does.
    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(2, false)]
    public void CarriedRoundNineASettledOfferWithTheLastRevisionGoesOn(uint below, bool claim)
    {
        var (_, s) = FirstVisit();
        uint a = 1;
        var theirs = new CarriedSnapshot(Hero.Id, "world-z", 1, ulong.MaxValue - below, [], s.Witness, [s.Entries[0] with { Json = """{"Count":50,"Tag":null}""" }]);
        Assert.True(CarriedCompanion.Write(Hero.Id, theirs.Wire, out _));
        var home = Come(_h.Root, "world-a", a);
        Expect(home, CarriedVerdict.Parked, false, 7);
        if (claim)
        {
            var sword = _h.World.At(home, 3);
            var kept = Assert.Single(KeptHere());
            TestMods.As(_h.Mod, () => sword.Remove(_travels));
            Assert.True(TestMods.As(_h.Mod, () => InstanceData.Claim(kept, sword)).Ok);
        }
        else Discard();
        Save(home, ++a);
        Assert.Contains(theirs.Id, Copy()!.Ancestry);
        Assert.Equal(claim ? 50 : 7, JsonNode.Parse(Assert.Single(Copy()!.Entries).Json)!["Count"]!.GetValue<int>());
        Stay(home, ref a, 60, 3);
        Assert.Equal(CarriedVerdict.Accept, There(theirs).Decide(Copy()!, Hero.Id, s.Witness).Verdict);

        static CarriedLedger There(CarriedSnapshot last)
        {
            var ledger = new CarriedLedger();
            ledger.Take(last);
            return ledger;
        }
    }

    [Fact]
    public void CarriedRoundTwoServerConnectionMustStillBeCurrentWhenAnUpdateArrives()
    {
        var (a, first) = FirstVisit();
        var second = new CarriedSnapshot(Hero.Id, "world-a", 2, 2, [first.Id], first.Witness, []);
        var update = new CarriedUpdate(Hero.Id, CarriedSync.VisitOf(a)!.Token, second.Id, CarriedCodec.Encode(second), false);
        var peer = (NetPeer)Activator.CreateInstance(typeof(NetPeer), Hidden, null, [uint.MaxValue], null)!;
        var ctx = (NetContext)Activator.CreateInstance(typeof(NetContext), Hidden, null, [null, peer, NetDirection.ToClient], null)!;
        const BindingFlags shared = BindingFlags.NonPublic | BindingFlags.Static;
        var server = typeof(Network).Assembly.GetType("Kiln.NetEngine")!.GetField("_link", shared)!;
        var saved = server.GetValue(null);
        var handler = typeof(CarriedSync).GetMethod("OnUpdate", shared)!;
        try
        {
            typeof(CarriedSync).GetField("_clientServer", shared)!.SetValue(null, peer);
            server.SetValue(null, Activator.CreateInstance(typeof(NetPeer), Hidden, null, [uint.MaxValue], null));
            handler.Invoke(null, [update, ctx]);
            Written();
            Assert.Equal(first.Id, Copy()!.Id);
            Assert.Empty(CarriedSync.ClientAcks());
            server.SetValue(null, peer);
            handler.Invoke(null, [update, ctx]);
            Written();
            Assert.Equal(second.Id, Assert.Single(CarriedSync.ClientAcks()).Id);
        }
        finally { server.SetValue(null, saved); }
    }

    [Fact]
    public void CarriedRoundTwoServerRouteBindsAccountAsWellAsEntityAndConnection()
    {
        var (a, _) = FirstVisit();
        var peers = typeof(Network).Assembly.GetType("Kiln.NetEngine")!.GetField("_serverSnapshot", BindingFlags.NonPublic | BindingFlags.Static)!;
        var saved = peers.GetValue(null);
        var peer = (NetPeer)Activator.CreateInstance(typeof(NetPeer), Hidden, null, [22u], null)!;
        typeof(NetPeer).GetProperty(nameof(NetPeer.Player))!.SetValue(peer, a);
        typeof(NetPeer).GetProperty(nameof(NetPeer.State))!.SetValue(peer, NetPeerState.Ready);
        var account = typeof(NetPeer).GetProperty(nameof(NetPeer.AccountId))!;
        var type = typeof(CarriedSync).GetNestedType("PeerLink", BindingFlags.NonPublic)!;
        var link = (ICarriedLink)Activator.CreateInstance(type, Hidden | BindingFlags.Public, null, [null, a, Hero.Account, peer], null)!;
        try
        {
            peers.SetValue(null, new[] { peer });
            Assert.False(link.Ready);
            account.SetValue(peer, Hero.Account + 1);
            Assert.False(link.Ready);
            account.SetValue(peer, Hero.Account);
            Assert.True(link.Ready);
            peers.SetValue(null, Array.Empty<NetPeer>());
            Assert.False(link.Ready);
            var visit = CarriedSync.VisitOf(a)!;
            visit.Link = link;
            var gone = (ICarriedLink)Activator.CreateInstance(type, AnyHidden, null, [null, a, Hero.Account, null], null)!;
            Step((a, gone));
            Assert.Same(visit, CarriedSync.VisitOf(a));  // a lost peer cannot reopen an already decided visit
        }
        finally { peers.SetValue(null, saved); }
    }

    [Fact]
    public void CarriedRoundTwoPartiallyMissingKeptOfferIsNotAResolution()
    {
        var (a, s) = FirstVisit();
        var d = new CarriedSnapshot(Hero.Id, "world-z", 1, 1, [], s.Witness,
            [s.Entries[0], s.Entries[0] with { Index = 5 }]);
        Assert.True(Store.Carried.Park(Hero, CarriedCodec.Encode(d), d.Entries, 1, "conflict", "test").Kept);
        var kept = KeptHere().First();
        Assert.True(kept.Entry!.Records.Remove(kept.Record!));
        Assert.False(Store.Carried.OffersIntact(Hero, RecordHere()));
        kept.Entry.Records.Add(kept.Record!);
        Assert.True(TestMods.As(_h.Mod, () => InstanceData.Discard(kept)));
        var remaining = Assert.Single(Assert.Single(RecordHere().Parked).Records);
        Save(a, 2);
        var back = Join(Enter(_h.Root, "world-a", 2));
        Step((back, new TestLink(back)));
        Assert.True(Store.Carried.OffersIntact(Hero, RecordHere()));
        Assert.Equal(remaining, Assert.Single(KeptHere()).RecordId);
        Assert.Equal(7, Travels(_h.World.At(back, 3)));
    }

    [Fact]
    public void CarriedRoundTwoClaimRechecksIndexWhenACallbackDiscardsAnotherRecord()
    {
        var (a, s) = FirstVisit();
        var d = new CarriedSnapshot(Hero.Id, "world-z", 1, 1, [], s.Witness,
            [s.Entries[0], s.Entries[0] with { Index = 5 }]);
        Assert.True(Store.Carried.Park(Hero, CarriedCodec.Encode(d), d.Entries, 1, "conflict", "test").Kept);
        var kept = KeptHere();
        var sword = _h.World.At(a, 3);
        TestMods.As(_h.Mod, () => sword.Remove(_travels));
        using (Events.On<CarriedItemsImportingEvent>(_ => TestMods.As(_h.Mod, () => InstanceData.Discard(kept[1]))))
            Assert.False(TestMods.As(_h.Mod, () => InstanceData.Claim(kept[0], sword)).Ok);
        Assert.True(Store.Carried.OffersIntact(Hero, RecordHere()));
        Assert.Equal(kept[0].RecordId, Assert.Single(KeptHere()).RecordId);
        Assert.Equal(-1, Travels(sword));
    }

    [Fact]
    public void CarriedRoundTwoPaidReplacementAfterFailedSerializationCanTravel()
    {
        var (a, s) = FirstVisit();
        var values = Store.Instances.LiveOf(_h.World.At(a, 3))!.Values;
        var slot = values.ByMod[_travels.Mod][_travels.Name];
        slot.SerializationFailed = true;
        InstanceStore.PutJson(values, _travels.Mod, _travels.Name, """{"Count":27,"Tag":null}""", carried: true);
        Save(a, 2);
        Assert.NotEqual(s.Id, Copy()!.Id);
        Assert.Contains("27", Assert.Single(Copy()!.Entries).Json);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(16383)]
    [InlineData(16384)]
    [InlineData(2097152)]
    public void CarriedRoundTwoWireSizeIncludesExactlyTheLengthPrefixAndEnvelope(int length)
    {
        var data = new byte[length];
        var visit = Guid.NewGuid();
        var update = new CarriedUpdate(Hero.Id, visit, new string('a', 64), data, true);
        var offer = new CarriedOffer(Hero.Id, visit, CarriedSync.Format, 0, data, null);
        var writer = new NetWriter();
        update.Encode(writer);
        Assert.Equal(writer.Length, update.EncodedSize);
        writer.Clear();
        offer.Encode(writer);
        Assert.Equal(writer.Length, offer.EncodedSize);
    }

    [Theory]
    [InlineData(4, 256 * 1024)]
    [InlineData(255, CarriedCodec.MaxBytes)]
    public void CarriedReviewMeasuresServerTransferAndReload(int count, int limit)
    {
        var (_, s) = FirstVisit();
        var sample = s.Entries[0];
        var json = "{\"Count\":12,\"Tag\":\"" + new string('x', 63 * 1024) + "\"}";
        var source = new CarriedSnapshot(Hero.Id, "world-a", 2, 2, [s.Id], s.Witness,
            Enumerable.Range(0, count).Select(i => sample with { Key = $"entry-{i:D3}", Json = json }));
        var bytes = CarriedCodec.Encode(source);
        Assert.True(bytes.Length < limit);
        Assert.True(CarriedCompanion.Write(Hero.Id, bytes, out _));
        var w = Enter(_rootB, "world-b", null);
        var b = Join(w);
        var link = new TestLink(b) { Limit = limit, HoldOffers = true };
        CarriedCompanion.ResetForTests();
        var cold = System.Diagnostics.Stopwatch.StartNew();
        var read = CarriedCompanion.LoadLater(Hero.Id);
        var handOff = cold.Elapsed.TotalMilliseconds;
        Written();
        cold.Stop();
        Assert.Equal(CarriedCompanion.State.Ok, read.Result!.State);
        var hello = System.Diagnostics.Stopwatch.StartNew();
        Step((b, link));
        hello.Stop();
        Assert.Equal(bytes.Length, link.Offers[0].Snapshot!.Length);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var measured = link.Offers[0].EncodedSize;
        var sizing = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(measured > bytes.Length);
        Assert.True(sizing < bytes.Length);
        link.Deliver();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var beforeAdmit = GC.GetAllocatedBytesForCurrentThread();
        Step((b, link));
        var admit = sw.Elapsed.TotalMilliseconds;
        var admitBytes = GC.GetAllocatedBytesForCurrentThread() - beforeAdmit;
        Assert.Equal(CarriedVerdict.Accept, CarriedSync.VisitOf(b)!.Verdict);
        SetTravels(w.At(b, 3), 16);
        using var native = new FakeSavesTable();
        sw.Restart();
        Save(b, 1, commit: false);
        var stages = sw.Elapsed.TotalMilliseconds;
        Written();
        var durable = sw.Elapsed.TotalMilliseconds;
        Assert.True(FakeSavesTable.Issued > 0);
        // Finish wakes Drain after the file work, before it reports the ticket to the world writer.
        FakeSavesTable.WaitLikeTheWorldWrite(SaveWriter.DrainLimit);
        Assert.Equal(FakeSavesTable.Issued, FakeSavesTable.Done);
        link.HoldWrites = true;
        sw.Restart();
        Store.Commit(1, 1001, SaveReason.Request);
        var publish = sw.Elapsed.TotalMilliseconds;
        link.Land();
        Assert.Equal(count + 1, Copy()!.Entries.Count);
        sw.Restart();
        var beforeReload = GC.GetAllocatedBytesForCurrentThread();
        Enter(_rootB, "world-b", 1);
        var open = sw.Elapsed.TotalMilliseconds;
        var beforeLedger = GC.GetAllocatedBytesForCurrentThread();
        var loaded = RecordHere().Last;
        var reload = sw.Elapsed.TotalMilliseconds;
        var ledgerBytes = GC.GetAllocatedBytesForCurrentThread() - beforeLedger;
        Assert.Equal(count + 1, loaded!.Entries.Count);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"carry timing bytes={bytes.Length} admission={admit:F2}ms stages={stages:F2}ms stages+drain={durable:F2}ms publication+loopback={publish:F2}ms reload={reload:F2}ms " +
            $"open={open:F2}ms ledger={reload - open:F2}ms admission-alloc={admitBytes}B open-alloc={beforeLedger - beforeReload}B ledger-alloc={ledgerBytes}B " +
            $"read-hand-off={handOff:F3}ms cold-read={cold.Elapsed.TotalMilliseconds:F2}ms hello+loopback={hello.Elapsed.TotalMilliseconds:F2}ms size-check={sizing}B");
    }

    [Fact]
    public void CarriedReviewConfiguredAccountBudgetAppliesAcrossCharacterIds()
    {
        FirstVisit();
        var b = Join(Enter(_rootB, "world-b", null));
        Directory.CreateDirectory(KilnPaths.Config);
        File.WriteAllText(Path.Combine(KilnPaths.Config, "characters.json"), """{"maxCharactersPerAccount":1}""");
        var other = new CharacterKey(Hero.Account, Guid.NewGuid());
        Store.GetBundleRaw(CarriedStore.Scope(other), CarriedStore.Mod).Keys[CarriedStore.Key] = new WorldStore.Slot { Json = "{}" };
        Step((b, new TestLink(b)));
        Assert.Equal(CarriedVerdict.Refused, CarriedSync.VisitOf(b)!.Verdict);
        Assert.False(CarriedSync.VisitOf(b)!.Participates);
        Assert.Equal(-1, Travels(_h.World.At(b, 3)));
    }

    [Fact]
    public void CarriedReviewMissingParkedRecordDoesNotFreeOrAuthorizeAnOffer()
    {
        var (a, s) = FirstVisit();
        var d = Dispute(s, 100);
        Assert.True(Store.Carried.Park(Hero, CarriedCodec.Encode(d), d.Entries, 1, "conflict", "test").Kept);
        var kept = Assert.Single(KeptHere());
        kept.Entry!.Records.Remove(kept.Record!);
        Assert.False(Store.Carried.OffersIntact(Hero, RecordHere()));
        Assert.Equal(1, Store.Carried.UnresolvedOf(Hero.Account));
        SetTravels(_h.World.At(a, 3), 10);
        Save(a, 2);
        Assert.Equal(s.Id, Copy()!.Id);
    }

    [Fact]
    public void CarriedReviewTransferOfOwnershipUpdatesOnlyTheTwoProvenInventories()
    {
        var w = _h.World;
        var other = new CharacterKey(Hero.Account + 1, Guid.NewGuid());
        w.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(w);
        var b = w.Join(other, "Other");
        _fake.CarriedPairs[1] = PairsOf(w, b);
        _fake.JoinRead(1, other.Account, other.Id, WitnessOf(w, b));
        _fake.JoinApply(1, b.Value);
        _h.Tick();
        var remote = new TestLink(b);
        CarriedSync.Step([new(a, Hero, "Hero", true, null), new(b, other, "Other", false, remote)]);
        Written();
        CarriedSync.Step([new(a, Hero, "Hero", true, null), new(b, other, "Other", false, remote)]);
        var sword = w.At(a, 3);
        SetTravels(sword, 11);
        _h.Tag(sword, 4);
        Save(a, 1);
        Written();
        Assert.Single(Copy()!.Entries);
        w.Move(sword, b, 7);
        _h.Tick();
        _fake.CarriedPairs[0] = PairsOf(w, a);
        _fake.CarriedPairs[1] = PairsOf(w, b);
        w.SendCharacter(a);
        w.SendCharacter(b);
        Store.Stage(2, SaveReason.Request, late: false);
        Store.Stage(2, SaveReason.Request, late: false, snapshot: true);
        _fake.SaveRevision = 2;
        _fake.SavesSeq = 20;
        _fake.CaptureOf(0, WitnessOf(w, a));
        _fake.CaptureOf(1, WitnessOf(w, b));
        _fake.CapturesDone();
        Written();
        Store.Commit(2, 1002, SaveReason.Request, carriedSequence: 20);
        Written();
        Store.Carried.PollWrites();
        Assert.Empty(Copy()!.Entries);
        var update = Assert.Single(remote.Of<CarriedUpdate>());
        Assert.Equal(other.Id, update.Character);
        var entry = Assert.Single(CarriedCodec.Decode(update.Snapshot, other.Id, out _, out _)!.Entries);
        Assert.Equal("travels", entry.Key);
        Assert.Contains("t11", entry.Json);
        Assert.Equal(4, _h.Count(sword));
    }

    [Fact]
    public void CarriedReviewFinalStageHonorsOriginalVisitAcrossWorldEpoch()
    {
        var (a, s) = FirstVisit();
        var previous = CarriedSync.VisitOf(a)!;
        SetTravels(_h.World.At(a, 3), 19);
        Save(a, 2, commit: false);
        Written();
        var b = Join(Enter(_rootB, "world-b", null));
        var link = new TestLink(b);
        Step((b, link));
        Assert.False(CarriedSync.Current(previous));
        Store.Carried.Committed(2, 20);
        Assert.Empty(link.Of<CarriedUpdate>());
        Assert.Equal(s.Id, Copy()!.Id);
        Assert.Equal(7, Travels(_h.World.At(b, 3)));
    }

    [Fact]
    public void CarriedReviewWorldWriteCannotPublishWhileStagingIsBlocked()
    {
        var (a, first) = FirstVisit();
        SetTravels(_h.World.At(a, 3), 21);
        using var native = new FakeSavesTable();
        var hold = new WriterOrderTests.Freeze("create");
        try
        {
            Save(a, 2, commit: false);
            Store.Commit(2, 1002, SaveReason.Request, carriedSequence: 20);
            hold.Reached();
            Store.Carried.PollWrites();
            Assert.Equal(first.Id, Copy()!.Id);
        }
        finally
        {
            hold.Release();
            WorldStore.IoHook = _hook;
            Written();
        }
        Store.Carried.PollWrites();
        Assert.Contains("t21", Assert.Single(Copy()!.Entries).Json);
    }

    [Fact]
    public void CarriedReviewRecheckSameIdStillNeedsTheJoinedInventory()
    {
        var (_, first) = FirstVisit();
        var again = Join(Enter(_h.Root, "world-a", 1), witness: first.Witness ^ 1);
        Step((again, new TestLink(again)));
        Assert.Equal(CarriedVerdict.Parked, CarriedSync.VisitOf(again)!.Verdict);
        Assert.Equal(7, Assert.Single(KeptHere()).Value!.Count);
        Assert.Equal(first.Id, Copy()!.Id);
    }

    [Fact]
    public void CarriedReviewRecheckMissingScopeOnKeptRecordCannotCreateAWorldValue()
    {
        var (a, s) = FirstVisit();
        var d = Dispute(s, 300);
        Assert.True(Store.Carried.Park(Hero, CarriedCodec.Encode(d), d.Entries, 1, "conflict", "test").Kept);
        var parked = Assert.Single(KeptHere());
        parked.Record!.Values.ByMod[_travels.Mod][_travels.Name].Carried = false;
        var sword = _h.World.At(a, 3);
        TestMods.As(_h.Mod, () => sword.Remove(_travels));
        Assert.False(TestMods.As(_h.Mod, () => InstanceData.Claim(parked, sword)).Ok);
        Assert.Equal(parked.RecordId, Assert.Single(KeptHere()).RecordId);
        Assert.Equal(-1, Travels(sword));
    }

    [Fact]
    public void CarriedRoundThreeParkedHandlerSeesTheDecisionAndCanClaim()
    {
        var (_, first) = FirstVisit();
        Assert.True(CarriedCompanion.Write(Hero.Id, CarriedCodec.Encode(Dispute(first, 44)), out _));
        var b = Join(Enter(_h.Root, "world-a", 1));
        var sword = _h.World.At(b, 3);
        bool? decided = null;
        bool claimed = false;
        using (Events.On<InstanceDataParkedEvent>(e =>
        {
            if (!e.Detail.Contains("carried offer")) return;
            decided = CarriedSync.VisitOf(b)!.Decided;
            TestMods.As(_h.Mod, () =>
            {
                sword.Remove(_travels);
                claimed = InstanceData.Claim(Assert.Single(KeptHere()), sword).Ok;
            });
        }))
            Step((b, new TestLink(b)));
        Assert.True(decided);
        Assert.True(claimed);
        Assert.Equal(44, Travels(sword));
        Assert.Empty(RecordHere().Parked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CarriedRoundThreeOfferNeedsItsPeerAtApplication(bool duringCallback)
    {
        FirstVisit();
        var b = Join(Enter(_rootB, "world-b", null));
        var link = new TestLink(b) { HoldOffers = true };
        Step((b, link));
        link.Deliver();
        if (!duringCallback) link.IsReady = false;
        using (Events.On<CarriedItemsImportingEvent>(_ => link.IsReady = false))
            Step((b, link));
        Assert.False(CarriedSync.VisitOf(b)!.Participates);
        Assert.Empty(Store.Instances.CarriedKeysOf(_h.World.At(b, 3)));
        Assert.Null(RecordHere().Last);
    }

    [Fact]
    public void CarriedRoundThreeStatusFollowsTheBoundPeer()
    {
        var (a, _) = FirstVisit();
        var visit = CarriedSync.VisitOf(a)!;
        var link = Assert.IsType<TestLink>(visit.Link);
        Assert.True(InstanceData.CarriedStatus(a).CanTravel);
        link.IsReady = false;
        Assert.False(InstanceData.CarriedStatus(a).CanTravel);
        Assert.False(string.IsNullOrWhiteSpace(InstanceData.CarriedStatus(a).Reason));
        Assert.Same(visit, CarriedSync.VisitOf(a));
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(262144)]
    public void CarriedRoundThreeLongVetoStillDeliversTheVerdict(int limit)
    {
        FirstVisit();
        var b = Join(Enter(_rootB, "world-b", null));
        var link = new TestLink(b) { Limit = limit };
        var reason = string.Concat(Enumerable.Repeat("保留🧭", 500));
        using (Events.On<CarriedItemsImportingEvent>(e => { e.Reason = reason; e.Cancel(); }))
            Step((b, link));
        var result = Assert.Single(link.Of<CarriedResult>());
        Assert.Equal(CarriedVerdict.Parked, result.Verdict);
        var writer = new NetWriter();
        result.Encode(writer);
        Assert.True(writer.Length <= limit);
        Assert.DoesNotContain("\ufffd", result.Reason);
        Assert.Contains(reason, Assert.Single(RecordHere().Parked).Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CarriedRoundThreeOldRepeatedOffersHaveIndependentSelections(bool rewritten)
    {
        var (a, _) = FirstVisit();
        var slot = Store.GetBundleRaw(CarriedStore.Scope(Hero), CarriedStore.Mod).Keys[CarriedStore.Key];
        var record = JsonNode.Parse(slot.Json!)!.AsObject();
        var offer = new JsonObject { ["bytes"] = "{}", ["source"] = "player", ["reason"] = "old dispute", ["unixMs"] = 1 };
        if (rewritten) offer["id"] = CarriedStore.HashOf("{}"u8)[..16];  // the previous reader persisted this on rewrite
        record["parked"] = new JsonArray(offer, offer.DeepClone());
        slot.Json = record.ToJsonString();
        Store.Carried.Clear();
        var first = RecordHere().Parked[0].Id;
        var other = RecordHere().Parked[1].Id;
        Assert.True(Store.Carried.DiscardOpaque(Hero, first, "review"));
        Assert.False(Store.Carried.DiscardOpaque(Hero, first, "stale choice"));
        Assert.Null(Store.Carried.FindOffer(first));
        Save(a, 2);
        Enter(_h.Root, "world-a", 2);
        Assert.Equal(other, Assert.Single(RecordHere().Parked).Id);
        Assert.True(Store.Carried.DiscardOpaque(Hero, other, "review"));
    }

    [Fact]
    public void CarriedRoundThreeNoCopyInADifferentFormatDoesNotEnableDelivery()
    {
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(_h.World);
        var link = new TestLink(a) { HoldOffers = true };
        Step((a, link));
        var offer = Assert.Single(link.Offers);
        Assert.Null(offer.Snapshot);
        CarriedSync.Offered(a, offer with { Format = CarriedSync.Format + 1 });
        Step((a, link));
        Assert.False(CarriedSync.VisitOf(a)!.Participates);
        SetTravels(_h.World.At(a, 3), 10);
        Save(a, 1);
        Assert.Empty(link.Of<CarriedUpdate>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CarriedRoundThreeQueuedRetryDoesNotDisplaceANewerUpdate(bool landed)
    {
        var (a, s) = FirstVisit();
        var next = new CarriedSnapshot(Hero.Id, "world-a", 2, 2, [s.Id], s.Witness, []);
        var visit = CarriedSync.VisitOf(a)!.Token;
        if (!landed)
        {
            s = next;
            next = new CarriedSnapshot(Hero.Id, "world-a", 3, 3, [s.Id], s.Witness, []);
        }
        using var native = new FakeSavesTable();
        var hold = new WriterOrderTests.Freeze("create");
        try
        {
            Store.Stage(2, SaveReason.Request, late: false, snapshot: true);
            hold.Reached();
            Assert.True(CarriedSync.ClientUpdate(new(Hero.Id, visit, next.Id, CarriedCodec.Encode(next), false)));
            Assert.True(CarriedSync.ClientUpdate(new(Hero.Id, visit, s.Id, CarriedCodec.Encode(s), false)));
        }
        finally
        {
            hold.Release();
            WorldStore.IoHook = _hook;
            Written();
        }
        Assert.Equal(next.Id, Copy()!.Id);
        Assert.Equal(next.Id, Assert.Single(CarriedSync.ClientAcks()).Id);
    }

    [Fact]
    public void CarriedRoundThreeHostedColdReadIsOffTheTick()
    {
        FirstVisit();
        var b = Join(Enter(_rootB, "world-b", null));
        CarriedCompanion.ResetForTests();  // discard the in-process verified fingerprint
        var tick = Environment.CurrentManagedThreadId;
        int readThread = 0;
        WorldStore.IoHook = op => { if (op == "read") readThread = Environment.CurrentManagedThreadId; };
        Step((b, null));
        Written();
        WorldStore.IoHook = _hook;
        Assert.NotEqual(0, readThread);
        Assert.NotEqual(tick, readThread);
        Step((b, null));
        Assert.Equal(7, Travels(_h.World.At(b, 3)));
    }


    [Fact]
    public void CarriedRoundThreeClientColdReadBelongsToTheRequestingConnection()
    {
        var (_, first) = FirstVisit();
        const BindingFlags shared = BindingFlags.NonPublic | BindingFlags.Static;
        var server = typeof(Network).Assembly.GetType("Kiln.NetEngine")!.GetField("_link", shared)!;
        var saved = server.GetValue(null);
        var peer = (NetPeer)Activator.CreateInstance(typeof(NetPeer), Hidden, null, [uint.MaxValue], null)!;
        typeof(NetPeer).GetProperty(nameof(NetPeer.State))!.SetValue(peer, NetPeerState.Ready);
        var ctx = (NetContext)Activator.CreateInstance(typeof(NetContext), Hidden, null, [null, peer, NetDirection.ToClient], null)!;
        var hello = new CarriedHello(Hero.Id, Guid.NewGuid(), CarriedSync.Format, 0, true);
        CarriedCompanion.ResetForTests();  // discard the in-process verified fingerprint
        var tick = Environment.CurrentManagedThreadId;
        int readThread = 0;
        WorldStore.IoHook = op => { if (op == "read") readThread = Environment.CurrentManagedThreadId; };
        try
        {
            server.SetValue(null, peer);
            typeof(CarriedSync).GetMethod("OnHello", shared)!.Invoke(null, [hello, ctx]);
            var update = new CarriedUpdate(Hero.Id, hello.Visit, first.Id, CarriedCodec.Encode(first), false);
            Assert.False(CarriedSync.ClientUpdate(update));
            Written();
            Assert.NotEqual(0, readThread);
            Assert.NotEqual(tick, readThread);
            server.SetValue(null, Activator.CreateInstance(typeof(NetPeer), Hidden, null, [uint.MaxValue], null));
            CarriedSync.SendOffer(0, _ => throw new Exception("stale offer sent"));
            server.SetValue(null, peer);
            CarriedSync.SendOffer(0, _ => throw new Exception("stale offer retained"));
            Assert.False(CarriedSync.ClientUpdate(update));
        }
        finally
        {
            WorldStore.IoHook = _hook;
            server.SetValue(null, saved);
        }
    }

    [Fact]
    public void CarriedRoundThreeOnlyTheLatestSuccessfulReplyEnablesUpdates()
    {
        var (_, first) = FirstVisit();
        var hello = new CarriedHello(Hero.Id, Guid.NewGuid(), CarriedSync.Format, 0, true);
        var latest = hello with { Visit = Guid.NewGuid() };
        CarriedSync.ClientHello(hello, null);
        CarriedSync.ClientHello(latest, null);
        Written();
        CarriedOffer? tried = null;
        CarriedSync.SendOffer(0, o => { tried = o; return false; });
        Assert.Equal(latest.Visit, tried!.Visit);
        Assert.Equal(CarriedCodec.Encode(first), tried.Snapshot);
        Assert.False(CarriedSync.ClientUpdate(new(Hero.Id, latest.Visit, first.Id, CarriedCodec.Encode(first), false)));
        CarriedSync.SendOffer(0, _ => throw new Exception("duplicate offer"));
    }

    [Fact]
    public void CarriedRoundThreeLateHostedReadCannotReopenAVisit()
    {
        FirstVisit();
        var b = Join(Enter(_rootB, "world-b", null));
        var hold = new WriterOrderTests.Freeze("read");
        try
        {
            Step((b, null));
            hold.Reached();
            for (var i = 0; i < CarriedSync.OfferSteps; i++) Step((b, null));
            Assert.True(CarriedSync.VisitOf(b)!.TimedOut);
        }
        finally
        {
            hold.Release();
            WorldStore.IoHook = _hook;
            Written();
        }
        Step((b, null));
        Assert.False(CarriedSync.VisitOf(b)!.Participates);
        Assert.Null(RecordHere().Last);
        Assert.Empty(Store.Instances.CarriedKeysOf(_h.World.At(b, 3)));
    }

    [Theory]
    [InlineData("read", false)]
    [InlineData("rename", false)]
    [InlineData("rename", true)]
    public unsafe void CarriedRoundFourFinalHostWriteRetriesABoundedNumberOfTimesBeforeExit(string operation, bool permanent)
    {
        var (_, first) = FirstVisit();
        var world = Guid.NewGuid();
        var host = Join(Enter(_rootB, world.ToString(), null));
        Step((host, null));
        Written();
        Step((host, null));
        SetTravels(_h.World.At(host, 3), 42);
        using var native = new FakeSavesTable();
        void Dispatch(uint kind, ulong seq)
        {
            var ev = new SavesNative.Event
            {
                Kind = kind, Seq = seq, Revision = 1, SaveSeq = kind == SavesNative.EvSaving ? 0UL : 10UL, WorldUnix = 1001,
                Reason = (uint)SaveReason.Shutdown, Flags = SavesNative.FlagHasGuid,
            };
            Assert.True(world.TryWriteBytes(new Span<byte>(ev.Guid, 16)));
            typeof(SavesRuntime).GetMethod("Dispatch", AnyHidden)!.Invoke(null, [ev]);
        }
        _fake.WorldGuid = world;
        _fake.SaveRevision = 1;
        _fake.SavesSeq = 10;
        _fake.CarriedPairs[0] = PairsOf(_h.World, host);
        _h.World.SendCharacter(host);
        Dispatch(SavesNative.EvSaving, 10);
        Dispatch(SavesNative.EvSnapshot, 11);
        _fake.CaptureOf(0, WitnessOf(_h.World, host));
        _fake.CapturesDone();
        Written();
        // OnServerStopping closes the visits before draining a queued Written event.
        CarriedSync.OnWorldClosing();
        SaveFailures.Reset();
        PackageFileNotices.Pending.Clear();
        int calls = 0;
        WorldStore.IoHook = op =>
        {
            if (op == operation && Environment.StackTrace.Contains(nameof(CarriedCompanion)) && (++calls == 1 || permanent))
                throw new IOException("file lock");
        };
        try
        {
            Dispatch(SavesNative.EvWritten, 12);
            Assert.True(SaveWriter.Shared.Idle);
            Store.CloseWorld();
        }
        finally { WorldStore.IoHook = _hook; }
        CarriedCompanion.ResetForTests();  // a new process only sees the durable bytes
        Assert.Equal(permanent ? SidecarFiles.WriteAttempts : 2, calls);
        if (permanent) Assert.Contains("Kiln could not save some mod data; kiln.log says which.", PackageFileNotices.Pending);
        Assert.Contains(permanent ? "t7" : "t42", Assert.Single(Copy()!.Entries).Json);
        Assert.Equal(first.Wire, File.ReadAllBytes(CarriedCompanion.PathOf(Hero.Id) + (permanent ? "" : ".prev")));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(null, false)]
    [InlineData("{}", true)]
    [InlineData("null", true)]
    [InlineData("[]", false)]
    [InlineData("""{"format":2,"future":[7]}""", true)]
    public void CarriedRoundFourAPresentBundleWithNoUsableRecordSurvivesTwoRestarts(string? record, bool otherKey)
    {
        var (_, first) = FirstVisit();
        var descendant = new CarriedSnapshot(Hero.Id, "world-b", 2, 2, [first.Id], first.Witness, Dispute(first, 44).Entries);
        Assert.True(CarriedCompanion.Write(Hero.Id, descendant.Wire, out _));
        var home = Join(Enter(_h.Root, "world-a", 1));
        var scope = CarriedStore.Scope(Hero);
        var bundle = Store.FindBundle(scope)!;
        if (record is null) bundle.Keys.Remove(CarriedStore.Key);
        else bundle.Keys[CarriedStore.Key].Json = record;
        if (otherKey) bundle.Keys["other"] = new WorldStore.Slot { Json = "123" };
        Store.Carried.Clear();
        for (uint revision = 2; revision <= 3; ++revision)
        {
            var link = new TestLink(home);
            Step((home, link));
            Assert.False(CarriedSync.VisitOf(home)!.Participates);
            Assert.NotNull(RecordHere().Unreadable);
            Assert.Equal(7, Travels(_h.World.At(home, 3)));
            Save(home, revision);
            Assert.Empty(link.Of<CarriedUpdate>());
            Assert.Equal(descendant.Id, Copy()!.Id);
            home = Join(Enter(_h.Root, "world-a", revision));
            Assert.NotNull(RecordHere().Unreadable);
            var preserved = Store.FindBundle(scope)!;
            if (record is null) Assert.False(preserved.Keys.ContainsKey(CarriedStore.Key));
            else Assert.Equal(record, preserved.Keys[CarriedStore.Key].Json);
            if (otherKey) Assert.Equal("123", preserved.Keys["other"].Json);
        }
    }

    [Fact]
    public void CarriedRoundFourLegacyWorldCanTakeAValueAndPublishAnEmptySnapshot()
    {
        FirstVisit();
        Enter(_rootB, "world-b", null);
        _h.Save(1);
        var b = Join(Enter(_rootB, "world-b", 1));
        Assert.Null(Store.FindBundle(CarriedStore.Scope(Hero)));
        Step((b, new TestLink(b)));
        var sword = _h.World.At(b, 3);
        Assert.Equal(7, Travels(sword));
        Assert.True(TestMods.As(_h.Mod, () => sword.Remove(_travels)));
        Save(b, 2);
        Assert.Empty(Copy()!.Entries);
        for (uint revision = 1; revision <= 2; ++revision)
        {
            var a = Join(Enter(_h.Root, "world-a", revision));
            Step((a, new TestLink(a)));
            Assert.True(CarriedSync.VisitOf(a)!.Participates);
            Assert.Equal(-1, Travels(_h.World.At(a, 3)));
            Save(a, revision + 1);
            Assert.Empty(Copy()!.Entries);
        }
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("known")]
    [InlineData("ancestry")]
    public void CarriedRoundFourAnIncompleteLedgerCannotAdmitAnOffer(string fault)
    {
        var (_, first) = FirstVisit();
        var next = new CarriedSnapshot(Hero.Id, "world-b", 2, 2, [first.Id], first.Witness, Dispute(first, 44).Entries);
        Assert.True(CarriedCompanion.Write(Hero.Id, next.Wire, out _));
        var a = Join(Enter(_h.Root, "world-a", 1));
        var slot = Store.FindBundle(CarriedStore.Scope(Hero))!.Keys[CarriedStore.Key];
        var doc = JsonNode.Parse(slot.Json!)!.AsObject();
        if (fault == "empty")
        {
            doc.Remove("snapshot");
            doc["ledger"] = new JsonObject();
        }
        else doc["ledger"]![fault] = false;
        var original = slot.Json = doc.ToJsonString();
        Store.Carried.Clear();
        Step((a, new TestLink(a)));
        Assert.Equal(original, RecordHere().Unreadable);
        Assert.Equal(7, Travels(_h.World.At(a, 3)));
        Save(a, 2);
        Enter(_h.Root, "world-a", 2);
        Assert.Equal(original, RecordHere().Unreadable);
        Assert.Equal(next.Id, Copy()!.Id);
    }

    [Theory]
    [InlineData("last", 63)]
    [InlineData("last", 65)]
    [InlineData("known", 63)]
    [InlineData("ancestry", 65)]
    [InlineData("known", -1)]
    [InlineData("ancestry", -1)]
    [InlineData("known", 0)]
    [InlineData("ancestry", 0)]
    [InlineData("revision", 0)]
    [InlineData("last", 0)]
    public void CarriedRoundFourLedgerReadsExactlyWhatWasSaved(string member, int length)
    {
        var empty = new CarriedLedger().Write();
        Assert.True(JsonNode.DeepEquals(empty, CarriedLedger.Read(empty).Write()));
        var ledger = new CarriedLedger();
        ledger.Take(FirstVisit().S1);
        var doc = ledger.Write();
        if (length == 0) doc.Remove(member);
        else if (member == "last") doc[member] = new string('a', length);
        else if (length > 0) doc[member]!.AsArray().Add(new string('a', length));
        else
        {
            var ids = doc[member]!.AsArray();
            int limit = member == "known" ? CarriedLedger.MaxKnown : CarriedCodec.MaxAncestry;
            for (int i = 0; i < limit; ++i) ids.Add(i.ToString("x64"));
            Assert.True(JsonNode.DeepEquals(doc, CarriedLedger.Read(doc).Write()));
            ids.Add(limit.ToString("x64"));
        }
        Assert.Throws<FormatException>(() => CarriedLedger.Read(doc));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void CarriedRoundFourCompactInputMustFitAfterCanonicalEncoding(int excess)
    {
        var (_, first) = FirstVisit();
        // Measure the frame, then distribute the padding so that each individual value fits.
        CarriedSnapshot Make(int padding) => new(Hero.Id, "world-b", 2, 2, [first.Id], first.Witness,
            Enumerable.Range(0, 256).Select(i => first.Entries[0] with
            {
                Key = $"entry-{i:D3}", Json = "\"é" + new string('x', padding / 256 + (i < padding % 256 ? 1 : 0)) + "\"",
            }));
        var source = Make(CarriedCodec.MaxBytes + excess - Make(0).Wire.Length);
        Assert.Equal(CarriedCodec.MaxBytes + excess, source.Wire.Length);
        var compact = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(source.Wire).Replace("\\u00E9", "é"));
        Assert.True(compact.Length < CarriedCodec.MaxBytes);
        var decoded = CarriedCodec.Decode(compact, Hero.Id, out var why, out _);
        if (excess == 0)
        {
            Assert.Equal(source.Id, decoded?.Id);
            return;
        }
        Assert.Null(decoded);
        Assert.Contains(CarriedCodec.MaxBytes.ToString(), why);
    }

    [Fact]
    public void CarriedRoundFourARefusedHostedWriteCannotHideANewerFormatOnTheNextVisit()
    {
        var (_, first) = FirstVisit();
        var path = CarriedCompanion.PathOf(Hero.Id);
        const string newer = """{"schema":2}""";
        File.WriteAllText(path, newer);
        int reads = 0;
        WorldStore.IoHook = op => { if (op == "read") reads++; };
        try
        {
            CarriedCompanion.WriteLater(Hero.Id, first.Wire, first.Id, "world-a");
            Written();
            Assert.False(Assert.Single(CarriedCompanion.Landed()).Ok);
            CarriedCompanion.RetryPending();
            Written();
        }
        finally { WorldStore.IoHook = _hook; }
        Assert.Equal(newer, File.ReadAllText(path));
        Assert.Equal(CarriedCompanion.State.Unknown, CarriedCompanion.Load(Hero.Id).State);
        Assert.Equal(1, reads);
        var visit = Guid.NewGuid();
        var reply = AnswerHello(new(Hero.Id, visit, CarriedSync.Format, 0, true), 0);
        Assert.Null(reply.Snapshot);
        Assert.Contains("schema 2", reply.Withheld);
        Assert.False(CarriedSync.ClientUpdate(new(Hero.Id, visit, first.Id, first.Wire, false)));
        Assert.Equal(newer, File.ReadAllText(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CarriedRoundFourAnEarlierListenerCannotHideCandidatesFromAVeto(bool claim)
    {
        var (a, first) = FirstVisit();
        var player = claim ? a : Join(Enter(_rootB, "world-b", null));
        var sword = _h.World.At(player, 3);
        int observed = -1;
        using var earlier = Events.On<CarriedItemsImportingEvent>(e =>
        {
            if (e.Values is IList<CarriedItemValue> { IsReadOnly: false } editable) editable.Clear();
        }, EventPriority.Highest);
        using var check = Events.On<CarriedItemsImportingEvent>(e =>
        {
            observed = e.Values.Count;
            if (e.Values.Any(c => c.Mod == _travels.Mod && c.Key == _travels.Name)) e.Cancel();
        }, EventPriority.Lowest);
        if (claim)
        {
            var d = Dispute(first, 77);
            Assert.True(Store.Carried.Park(Hero, d.Wire, d.Entries, 1, "conflict", "test").Kept);
            TestMods.As(_h.Mod, () => sword.Remove(_travels));
            var kept = Assert.Single(KeptHere());
            Assert.False(TestMods.As(_h.Mod, () => InstanceData.Claim(kept, sword)).Ok);
        }
        else Step((player, new TestLink(player)));
        Assert.Equal(1, observed);
        Assert.Equal(-1, Travels(sword));
        Assert.Single(KeptHere());
        Assert.Equal(first.Id, Copy()!.Id);
    }

    [Fact]
    public void CarriedRoundFourResultListenersSeeTheSameAppliedValues()
    {
        FirstVisit();
        var b = Join(Enter(_rootB, "world-b", null));
        IReadOnlyList<CarriedItemValue>? observed = null;
        using var earlier = Events.On<CarriedItemsImportedEvent>(e =>
        {
            if (e.Applied is IList<CarriedItemValue> { IsReadOnly: false } editable) editable.Clear();
        }, EventPriority.Highest);
        using var check = Events.On<CarriedItemsImportedEvent>(e => observed = e.Applied, EventPriority.Lowest);
        Step((b, new TestLink(b)));
        var sword = _h.World.At(b, 3);
        Assert.Equal(7, Travels(sword));
        Assert.Equal(sword, Assert.Single(observed!).Item);
    }

    [Fact]
    public void CarriedRoundFiveServerHeldVisitDoesNotReadThePersonalLedger()
    {
        var (_, first) = FirstVisit();
        ServerCharacterState.SetValue(null, new ServerCharactersStatus(true, true, null));
        var host = Join(Enter(_h.Root, "world-a", 1));
        var link = new TestLink(host);
        Step((host, link));
        var status = TestMods.As(_h.Mod, () => InstanceData.CarriedStatus(host));
        Assert.False(status.CanTravel);
        Assert.Equal(0ul, status.Revision);
        Assert.Equal(0, status.ParkedCount);
        SetTravels(_h.World.At(host, 3), 41);
        Save(host, 2);
        Assert.Empty(link.Sent);
        Assert.Equal(first.Wire, File.ReadAllBytes(CarriedCompanion.PathOf(Hero.Id)));
        ServerCharacterState.SetValue(null, _serverCharacters);
        var personal = Join(Enter(_h.Root, "world-a", 2));
        Step((personal, new TestLink(personal)));
        Assert.Equal(CarriedVerdict.Same, CarriedSync.VisitOf(personal)!.Verdict);
        Assert.Equal(7, Travels(_h.World.At(personal, 3)));
    }

    [Theory]
    [InlineData("large")]
    [InlineData("deep")]
    [InlineData("wide-version")]
    [InlineData("deep-first")]
    public void CarriedRoundFiveFutureFileSurvivesEvenWhenTheCurrentReaderCannotParseItsBody(string kind)
    {
        var (a, first) = FirstVisit();
        var path = CarriedCompanion.PathOf(Hero.Id);
        File.Copy(path, path + ".prev");
        var newer = kind switch
        {
            "large" => "{\"schema\":2,\"future\":\"" + new string('x', CarriedCodec.MaxBytes) + "\"}",
            "deep" => "{\"schema\":2,\"future\":" + new string('[', 80) + "1" + new string(']', 80) + "}",
            "deep-first" => "{\"future\":" + new string('[', 80) + "1" + new string(']', 80) + ",\"schema\":2}",
            _ => """{"schema":2147483648,"future":true}""",
        };
        File.WriteAllText(path, newer);
        var next = new CarriedSnapshot(Hero.Id, "world-a", 2, 2, [first.Id], first.Witness, []);
        var visit = CarriedSync.VisitOf(a)!.Token;
        Assert.True(CarriedSync.ClientUpdate(new(Hero.Id, visit, next.Id, next.Wire, false)));
        Written();
        Assert.Empty(CarriedSync.ClientAcks());
        Assert.Equal(newer, File.ReadAllText(path));
        Assert.Equal(first.Wire, File.ReadAllBytes(path + ".prev"));
        var offer = AnswerHello(new(Hero.Id, Guid.NewGuid(), CarriedSync.Format, 0, true), 0);
        Assert.NotNull(offer.Withheld);
        Assert.Null(offer.Snapshot);
    }

    [Theory]
    [InlineData("bytes")]
    [InlineData("duplicate-id")]
    [InlineData("invalid-id")]
    public void CarriedRoundFiveDamagedOpaqueIndexCannotAuthorizeReplacement(string fault)
    {
        var (a, first) = FirstVisit();
        Assert.True(Store.Carried.Park(Hero, "original"u8.ToArray(), null, 0, "invalid", "test").Kept);
        var slot = Store.FindBundle(CarriedStore.Scope(Hero))!.Keys[CarriedStore.Key];
        var record = JsonNode.Parse(slot.Json!)!.AsObject();
        var kept = record["parked"]!.AsArray();
        if (fault == "bytes") kept[0]!["bytes"] = "changed";
        else if (fault == "duplicate-id") kept.Add(kept[0]!.DeepClone());
        else kept[0]!["id"] = "";
        var damaged = slot.Json = record.ToJsonString();
        Store.Carried.Clear();
        Save(a, 2);
        var descendant = new CarriedSnapshot(Hero.Id, "world-b", 2, 2, [first.Id], first.Witness, []);
        Assert.True(CarriedCompanion.Write(Hero.Id, descendant.Wire, out _));
        var back = Join(Enter(_h.Root, "world-a", 2));
        var link = new TestLink(back);
        Step((back, link));
        Assert.False(CarriedSync.VisitOf(back)!.Participates);
        Assert.Equal(7, Travels(_h.World.At(back, 3)));
        Save(back, 3);
        Assert.Empty(link.Of<CarriedUpdate>());
        Enter(_h.Root, "world-a", 3);
        Assert.Equal(damaged, RecordHere().Unreadable);
        Assert.Equal(descendant.Wire, File.ReadAllBytes(CarriedCompanion.PathOf(Hero.Id)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CarriedRoundFiveAConflictingRetryCannotDisplaceAWaitingWrite(bool wrongId)
    {
        var (a, first) = FirstVisit();
        var next = new CarriedSnapshot(Hero.Id, "world-a", 2, 2, [first.Id], first.Witness, []);
        var conflict = new CarriedSnapshot(Hero.Id, "world-a", 2, 2, [first.Id], first.Witness, first.Entries);
        var visit = CarriedSync.VisitOf(a)!.Token;
        using var native = new FakeSavesTable();
        var hold = new WriterOrderTests.Freeze("create");
        try
        {
            Store.Stage(2, SaveReason.Request, late: false, snapshot: true);
            hold.Reached();
            Assert.True(CarriedSync.ClientUpdate(new(Hero.Id, visit, next.Id, next.Wire, false)));
            Assert.True(CarriedSync.ClientUpdate(new(Hero.Id, visit, wrongId ? next.Id : conflict.Id, conflict.Wire, false)));
        }
        finally
        {
            hold.Release();
            WorldStore.IoHook = _hook;
            Written();
        }
        Assert.Equal(next.Id, Assert.Single(CarriedSync.ClientAcks()).Id);
        Assert.Equal(next.Wire, File.ReadAllBytes(CarriedCompanion.PathOf(Hero.Id)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CarriedRoundFiveRetryAfterHostIoFailureCannotOfferOverAnUnknownFile(bool backup)
    {
        var (_, first) = FirstVisit();
        var path = CarriedCompanion.PathOf(Hero.Id);
        var next = new CarriedSnapshot(Hero.Id, "world-a", 2, 2, [first.Id], first.Witness, []);
        WorldStore.IoHook = op => { if (op == "rename") throw new IOException("busy"); };
        try
        {
            CarriedCompanion.WriteLater(Hero.Id, next.Wire, next.Id, "world-a");
            Written();
            Assert.False(Assert.Single(CarriedCompanion.Landed()).Ok);
        }
        finally { WorldStore.IoHook = _hook; }
        Assert.Equal(first.Wire, File.ReadAllBytes(path));
        Assert.Equal(next.Wire, CarriedCompanion.Load(Hero.Id).Bytes);  // still pending
        if (backup)
        {
            File.Delete(path);
            path += ".prev";
        }
        const string newer = """{"schema":2,"future":true}""";
        File.WriteAllText(path, newer);
        var offer = AnswerHello(new(Hero.Id, Guid.NewGuid(), CarriedSync.Format, 0, true), 0);
        Assert.Null(offer.Snapshot);
        Assert.Contains("schema 2", offer.Withheld);
        CarriedCompanion.RetryPending();
        Written();
        Assert.False(Assert.Single(CarriedCompanion.Landed()).Ok);
        Assert.Equal(newer, File.ReadAllText(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CarriedRoundFiveReplacementProtectsAnUnknownBackup(bool primary)
    {
        var (a, first) = FirstVisit();
        var path = CarriedCompanion.PathOf(Hero.Id);
        const string newer = """{"schema":2,"future":true}""";
        File.WriteAllText(path + ".prev", newer);
        if (!primary) File.Delete(path);
        var next = new CarriedSnapshot(Hero.Id, "world-a", 2, 2, [first.Id], first.Witness, []);
        var visit = CarriedSync.VisitOf(a)!.Token;
        Assert.True(CarriedSync.ClientUpdate(new(Hero.Id, visit, next.Id, next.Wire, false)));
        Written();
        Assert.Empty(CarriedSync.ClientAcks());
        Assert.Equal(newer, File.ReadAllText(path + ".prev"));
        if (primary) Assert.Equal(first.Wire, File.ReadAllBytes(path));
        else Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CarriedRoundFiveFutureOfferKeptWholeCannotAuthorizeDelivery(bool deep)
    {
        var (_, first) = FirstVisit();
        var player = Join(Enter(_h.Root, "world-a", 1));
        var link = new TestLink(player) { HoldOffers = true };
        Step((player, link));
        var future = Encoding.UTF8.GetBytes(deep
            ? "{\"future\":" + new string('[', 80) + "1" + new string(']', 80) + ",\"schema\":2}"
            : """{"schema":2147483648,"future":true}""");
        var message = Assert.Single(link.Offers) with { Snapshot = future };
        CarriedSync.Offered(player, Wire(message, (x, w) => x.Encode(w), CarriedOffer.Decode));
        Step((player, link));
        Assert.False(CarriedSync.VisitOf(player)!.Participates);
        Assert.Equal(future, Assert.Single(RecordHere().Parked).Opaque);
        SetTravels(_h.World.At(player, 3), 19);
        Save(player, 2);
        Assert.Empty(link.Of<CarriedUpdate>());
        Assert.Equal(first.Wire, File.ReadAllBytes(CarriedCompanion.PathOf(Hero.Id)));
        Enter(_h.Root, "world-a", 2);
        Assert.Equal(future, Assert.Single(RecordHere().Parked).Opaque);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CarriedRoundSixSessionOnlyItemsAllowUpdatesAndExplicitRemovals(bool remove)
    {
        var (a, first) = FirstVisit();
        var sword = _h.World.At(a, 3);
        var temporary = _h.Declare<Kills>("temporary", new InstanceKeyOptions { Persist = Persist.Session });
        var sessionItem = remove ? sword : _h.World.At(a, 5);
        _h.Get(sessionItem, temporary).Count = 123;
        if (remove) Assert.True(TestMods.As(_h.Mod, () => sword.Remove(_travels)));
        else SetTravels(sword, 42);

        Save(a, 2);
        Assert.Null(RecordHere().Degraded);
        var next = Copy()!;
        Assert.Equal(first.Revision + 1, next.Revision);
        Assert.Equal(first.Id, next.Ancestry[0]);
        Assert.Equal(123, _h.Get(sessionItem, temporary).Count);
        if (remove) Assert.Empty(next.Entries);
        else Assert.Equal("travels", Assert.Single(next.Entries).Key);

        var b = Join(Enter(_rootB, "world-b", null));
        Step((b, new TestLink(b)));
        Assert.Equal(CarriedVerdict.Accept, CarriedSync.VisitOf(b)!.Verdict);
        Assert.Equal(remove ? -1 : 42, Travels(_h.World.At(b, 3)));
        Assert.Equal(-1, Travels(_h.World.At(b, 5)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CarriedRoundSixFutureFileWithUtf8PreambleIsPreserved(bool backup)
    {
        var (player, first) = FirstVisit();
        var path = CarriedCompanion.PathOf(Hero.Id);
        var future = backup ? path + ".prev" : path;
        File.WriteAllText(future, """{"schema":2,"next":true}""", Encoding.UTF8);
        var original = File.ReadAllBytes(future);
        Assert.True(original.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        var next = new CarriedSnapshot(Hero.Id, "world-a", 2, 2, [first.Id], first.Witness, []);
        var visit = CarriedSync.VisitOf(player)!.Token;
        Assert.True(CarriedSync.ClientUpdate(new(Hero.Id, visit, next.Id, next.Wire, false)));
        Written();
        Assert.Equal(original, File.ReadAllBytes(future));
        Assert.Empty(CarriedSync.ClientAcks());
        if (backup) Assert.Equal(first.Wire, File.ReadAllBytes(path));
        else Assert.Equal(CarriedCompanion.State.Unknown, CarriedCompanion.Load(Hero.Id).State);
    }

    [Theory]
    [InlineData("before capture")]
    [InlineData("before publication")]
    [InlineData("old presence")]
    [InlineData("wrong stamp")]
    [InlineData("wrong account")]
    [InlineData("old sequence")]
    [InlineData("slot reused")]
    [InlineData("rejoined before commit")]
    public void CarriedRoundSixLeaveBetweenScans(string when)
    {
        var w = _h.World;
        w.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var last = new Player { State = PlayerState.InGame, AccountId = Hero.Account, Handle = 64, JoinedStep = 31 };
        var a = Join(w, entity =>
        {
            last = last with { Entity = entity };
            var holder = w.Holders[entity.Value];
            holder.Identity = holder.Identity with { Visit = ((PlayerRef)last).Entity.Serial };
            return PairsOf(w, entity);
        });
        var link = new TestLink(a);
        Step((a, link));
        SetTravels(w.At(a, 3), 7);
        Save(a, 1);
        var first = Copy()!;
        SetTravels(w.At(a, 3), 42);

        void Leave()
        {
            // PlayerLeft carries the last in-game snapshot. A holder read now gives an offline PlayerRef.
            w.BeginLeave(a);
            var holder = w.Holders[a.Value];
            holder.Identity = holder.Identity with { Visit = 0 };
            if (when == "wrong stamp") last = last with { JoinedStep = 30 };
            if (when == "wrong account") last = last with { AccountId = Hero.Account + 1 };
            if (when == "slot reused")
            {
                w.Crash(a);
                w.Join(Hero, "Hero", reuseId: a);
            }
            var left = new PlayerEvent(when == "old sequence" ? 0ul : 2ul, false, 56, last);
            Events.Post((PlayerLeftEvent)Activator.CreateInstance(typeof(PlayerLeftEvent), Hidden, null, [left], null)!);
            if (when == "old presence") Step((a, link)); // CharacterSync has not polled the roster again yet
            if (when == "rejoined before commit")
            {
                Step();
                w.Crash(a);
                w.Join(Hero, "Hero", reuseId: a);
            }
        }

        var staged = when is "before publication" or "slot reused" or "rejoined before commit";
        if (!staged) Leave();
        Save(a, 2, beforeCommit: staged ? Leave : null);
        if (when is "wrong stamp" or "wrong account" or "old sequence" or "slot reused" or "rejoined before commit")
        {
            Assert.Single(link.Of<CarriedUpdate>());
            Assert.Equal(first.Id, Copy()!.Id);
            return;
        }
        Assert.True(link.Of<CarriedUpdate>().Last().Final);
        Assert.Contains("t42", Assert.Single(Copy()!.Entries).Json);
        Assert.Equal(2, link.Acks);
    }

    [Fact]
    public void CarriedRoundSixHostedRejoinBeforeTheNextScanCannotPublishTheOldSave()
    {
        var w = _h.World;
        w.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword))];
        var a = Join(w);
        Step((a, null));
        Written();
        Step((a, null));
        SetTravels(w.At(a, 3), 7);
        Save(a, 1);
        Written();
        var first = Copy()!;
        SetTravels(w.At(a, 3), 42);
        Save(a, 2, beforeCommit: () =>
        {
            w.BeginLeave(a);
            Step();
            w.Crash(a);
            w.Join(Hero, "Hero", reuseId: a);
        });
        Written();
        Assert.Equal(first.Id, Copy()!.Id);
    }

    // The player's game can close before a world's last update arrives (a lost connection, a crash). The next visit then
    // brings an older snapshot of this same world. Any number of them leaves delivery working and the archive usable.
    [Fact]
    public void CarriedRoundSevenLostUpdatesNeverStopDelivery()
    {
        var (_, last) = FirstVisit();
        var revision = 1u;
        for (var i = 1; i <= CarriedStore.MaxParked + 2; i++)
        {
            var again = Join(Enter(_h.Root, "world-a", revision));
            var link = new TestLink(again);
            Step((again, link));
            var v = CarriedSync.VisitOf(again)!;
            Assert.Equal(i == 1 ? CarriedVerdict.Same : CarriedVerdict.Stale, v.Verdict);
            Assert.True(v.Participates, $"visit {i}: {v.Reason}");
            var sword = _h.World.At(again, 3);
            Assert.Equal(i == 1 ? 7 : 200 + i - 1, Travels(sword));  // never rolled back
            SetTravels(sword, 100 + i);
            Save(again, ++revision);
            Assert.NotEqual(last.Id, Copy()!.Id);
            last = Copy()!;
            Assert.Contains($"\"Count\":{100 + i}", Assert.Single(last.Entries).Json);
            SetTravels(sword, 200 + i);
            link.DropUpdates = true;
            Save(again, ++revision);
            Assert.Equal(last.Id, Copy()!.Id);
        }
        ADisputeIsStillKept(revision);
    }

    // The character plays where Kiln is not: its inventory changes, the copy does not. This world's own last snapshot
    // comes back with another inventory, visit after visit.
    [Fact]
    public void CarriedRoundSevenVisitsToWorldsWithoutKilnNeverStopDelivery()
    {
        FirstVisit();
        var revision = 1u;
        for (var i = 1; i <= CarriedStore.MaxParked + 2; i++)
        {
            _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword)), (9 + i, Rec.Of(Rec.Ring))];
            var again = Join(Enter(_h.Root, "world-a", revision));
            Step((again, new TestLink(again)));
            var v = CarriedSync.VisitOf(again)!;
            Assert.Equal(CarriedVerdict.Parked, v.Verdict);
            Assert.True(v.Participates, $"visit {i}: {v.Reason}");
            var sword = _h.World.At(again, 3);
            Assert.Equal(i == 1 ? 7 : 100 + i - 1, Travels(sword));
            SetTravels(sword, 100 + i);
            Save(again, ++revision);
            Assert.Contains($"\"Count\":{100 + i}", Assert.Single(Copy()!.Entries).Json);
        }
        ADisputeIsStillKept(revision);
    }

    // Another world's branch is not this world's to drop: it still finds room here, and stays the player's copy.
    private void ADisputeIsStillKept(uint revision)
    {
        Assert.Single(RecordHere().Parked);  // one of this world's own copies for an admin, not one a visit
        var other = Dispute(RecordHere().Last!, 900);
        Assert.True(CarriedCompanion.Write(Hero.Id, CarriedCodec.Encode(other), out var why), why);
        var b = Join(Enter(_h.Root, "world-a", revision), witness: other.Witness);
        var link = new TestLink(b);
        Step((b, link));
        var v = CarriedSync.VisitOf(b)!;
        Assert.Equal((CarriedVerdict.Parked, false), (v.Verdict, v.Participates));
        Assert.DoesNotContain("not kept", v.Reason);
        Assert.Contains(KeptHere(), p => p.Value!.Count == 900);
        SetTravels(_h.World.At(b, 3), 901);
        Save(b, revision + 1);
        Assert.Empty(link.Of<CarriedUpdate>());
        Assert.Equal(other.Id, Copy()!.Id);
    }

    // ------------------------------------------------------------------------ long stays and many visits (review 7) ----

    /// <summary>A visit with <paramref name="saves"/> saves, each with another value (the game saves about every 30 s, and
    /// an inventory in play changes between any two). Returns the last value.</summary>
    private int Stay(EntityId player, ref uint revision, int from, int saves)
    {
        var sword = _h.World.At(player, 3);
        for (var i = 0; i < saves; i++)
        {
            SetTravels(sword, from + i);
            Save(player, ++revision);
        }
        Assert.Contains($"\"Count\":{from + saves - 1}", Assert.Single(Copy()!.Entries).Json);
        return from + saves - 1;
    }

    private EntityId Visit(string root, string id, uint? load, CarriedVerdict verdict)
    {
        var e = Join(Enter(root, id, load));
        Step((e, new TestLink(e)));
        var v = CarriedSync.VisitOf(e)!;
        Assert.True(v.Verdict == verdict, $"{id}: {v.Verdict}: {v.Reason}");
        Assert.True(v.Participates, $"{id}: {v.Reason}");
        return e;
    }

    [Fact]
    public void CarriedRoundSevenALongStayElsewhereStillComesBack()
    {
        FirstVisit();
        uint a = 1, b = 0;
        var onB = Visit(_rootB, "world-b", null, CarriedVerdict.Accept);
        var last = Stay(onB, ref b, 100, 40);  // about 20 minutes of play
        var onA = Visit(_h.Root, "world-a", a, CarriedVerdict.Accept);
        Assert.Equal(last, Travels(_h.World.At(onA, 3)));
        last = Stay(onA, ref a, 200, 40);
        onB = Visit(_rootB, "world-b", b, CarriedVerdict.Accept);
        Assert.Equal(last, Travels(_h.World.At(onB, 3)));
        Assert.Empty(RecordHere().Parked);
    }

    [Fact]
    public void CarriedRoundSevenAWorldOnlyLookedAtTakesTheCharacterAgainAfterALongStay()
    {
        FirstVisit();
        uint b = 0;
        var last = Stay(Visit(_rootB, "world-b", null, CarriedVerdict.Accept), ref b, 100, 3);
        // C takes the copy and changes nothing: its last is B's snapshot, and the player comes back to B with it
        var onC = Visit(_rootC, "world-c", null, CarriedVerdict.Accept);
        var looked = Copy()!.Id;
        Save(onC, 1);
        Assert.Equal(looked, Copy()!.Id);
        last = Stay(Visit(_rootB, "world-b", b, CarriedVerdict.Same), ref b, 200, 40);
        onC = Visit(_rootC, "world-c", 1, CarriedVerdict.Accept);
        Assert.Equal(last, Travels(_h.World.At(onC, 3)));
        Assert.Empty(RecordHere().Parked);
    }

    [Fact]
    public void CarriedRoundSevenManyVisitsElsewhereStillComeBack()
    {
        FirstVisit();
        uint b = 0;
        var last = Stay(Visit(_rootB, "world-b", null, CarriedVerdict.Accept), ref b, 100, 2);
        for (var i = 1; i <= 20; i++) last = Stay(Visit(_rootB, "world-b", b, CarriedVerdict.Same), ref b, 100 + 10 * i, 2);
        var onA = Visit(_h.Root, "world-a", 1, CarriedVerdict.Accept);
        Assert.Equal(last, Travels(_h.World.At(onA, 3)));
        Assert.Empty(RecordHere().Parked);
    }

    [Fact]
    public void CarriedRoundSevenALostLastUpdateStillLeadsToTheWorldThatTookTheCopyBeforeIt()
    {
        FirstVisit();
        uint b = 0;
        var onB = Visit(_rootB, "world-b", null, CarriedVerdict.Accept);
        Stay(onB, ref b, 100, 3);
        var had = Copy()!.Id;
        var link = (TestLink)CarriedSync.VisitOf(onB)!.Link!;
        link.DropUpdates = true;
        SetTravels(_h.World.At(onB, 3), 150);
        Save(onB, ++b);
        Assert.Equal(had, Copy()!.Id);
        Save(Visit(_rootC, "world-c", null, CarriedVerdict.Accept), 1);  // C takes the copy B sent before
        var last = Stay(Visit(_rootB, "world-b", b, CarriedVerdict.Stale), ref b, 200, 40);
        var onC = Visit(_rootC, "world-c", 1, CarriedVerdict.Accept);
        Assert.Equal(last, Travels(_h.World.At(onC, 3)));
    }

    [Fact]
    public void CarriedRoundSevenARestartAndALostCopyDoNotForgetTheWorldBefore()
    {
        var s1 = FirstVisit().S1;
        uint b = 0;
        Save(Visit(_rootB, "world-b", null, CarriedVerdict.Accept), ++b);
        Assert.Equal(s1.Id, Copy()!.Id);  // nothing changed: B's last is the copy it took
        CarriedCompanion.ResetForTests();
        File.Delete(CarriedCompanion.PathOf(Hero.Id));
        File.Delete(CarriedCompanion.PathOf(Hero.Id) + ".prev");
        var last = Stay(Visit(_rootB, "world-b", b, CarriedVerdict.Missing), ref b, 100, 40);
        var onA = Visit(_h.Root, "world-a", 1, CarriedVerdict.Accept);
        Assert.Equal(last, Travels(_h.World.At(onA, 3)));
    }

    // C has A's last snapshot as its own last. The next visit to A does not bring that copy (the player's file is gone, or it
    // is another world's and is not taken), and A goes on from its last all the same: C still takes what comes from there.
    [Theory]
    [InlineData("gone")]
    [InlineData("other")]
    public void CarriedRoundEightAVisitWithoutTheLastCopyDoesNotForgetWhereItWent(string copy)
    {
        FirstVisit();
        uint a = 1, b = 0, c = 0;
        Save(Visit(_rootC, "world-c", null, CarriedVerdict.Accept), ++c);
        if (copy == "other")
        {
            Stay(Visit(_rootB, "world-b", null, CarriedVerdict.Accept), ref b, 20, 1);
            _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword)), (6, Rec.Of(Rec.Bow))];  // played where no Kiln is
        }
        else
        {
            CarriedCompanion.ResetForTests();
            File.Delete(CarriedCompanion.PathOf(Hero.Id));
            File.Delete(CarriedCompanion.PathOf(Hero.Id) + ".prev");
        }
        var last = Stay(Visit(_h.Root, "world-a", a, copy == "other" ? CarriedVerdict.Parked : CarriedVerdict.Missing), ref a, 100, 40);
        var onC = Visit(_rootC, "world-c", c, CarriedVerdict.Accept);
        Assert.Equal(last, Travels(_h.World.At(onC, 3)));
    }

    // A world restored from a backup a few minutes old takes the copy it sent since, as before.
    [Fact]
    public void CarriedRoundSevenAWorldRestoredFromABackupTakesItsOwnLaterCopy()
    {
        FirstVisit();
        uint b = 0;
        var last = Stay(Visit(_rootB, "world-b", null, CarriedVerdict.Accept), ref b, 100, 50);
        var restored = Visit(_rootB, "world-b", b - 20, CarriedVerdict.Accept);
        Assert.Equal(last, Travels(_h.World.At(restored, 3)));
    }

    // ------------------------------------------------------- values past this world's last snapshot (review 8) ----

    /// <summary>A save whose generation is not the staging with the game's captures. That one never comes (kiln.items turned its
    /// storage off) or is refused; or the process ended before it was on the disk (killed, or the disk stayed full), with the
    /// game's world file complete; or nothing was staged before the world file.</summary>
    private void SaveWithoutCaptures(string how, EntityId player, uint revision)
    {
        if (how != "late")
        {
            Store.Stage(revision, SaveReason.Request, late: false);
            Store.Stage(revision, SaveReason.Request, late: false, snapshot: true);
        }
        if (how == "killed")
        {
            Written();
            return;
        }
        if (how == "refused")
        {
            _fake.WorldGuid = Guid.NewGuid();
            _fake.CarriedPairs[0] = PairsOf(_h.World, player);
            _h.World.SendCharacter(player);
            (_fake.SaveRevision, _fake.SavesSeq) = (revision, revision * 10);
            _fake.CaptureOf(0, WitnessOf(_h.World, player));
            _fake.CapturesDone();
            _fake.WorldGuid = Guid.Empty;
        }
        Store.Commit(revision, 1000 + revision, SaveReason.Request);
        Written();
        Store.Carried.PollWrites();
    }

    private static bool WithoutCaptures(string how) => how is "none" or "refused" or "killed" or "late";

    /// <summary>A visit on A whose saves all make no snapshot: kiln.items refuses the captures' pairs, or gave none for the
    /// join, or a value cannot be written, or kiln.items gives no pairs at all, from the start or from now on; or the saves
    /// are <see cref="SaveWithoutCaptures"/>.</summary>
    private void AVisitWithoutSnapshots(string how, int? count, ref uint revision)
    {
        if (how == "join") _fake.CarriedRefuse = 8;
        if (how == "off") _fake.CarriedOn = false;
        var w = Enter(_h.Root, "world-a", revision);
        var a = Join(w);
        _fake.CarriedRefuse = null;
        Step((a, new TestLink(a)));
        var sword = _h.World.At(a, 3);
        Assert.Equal(7, Travels(sword));
        if (count is { } n && n >= 0) SetTravels(sword, n);
        else if (count is not null) Assert.True(TestMods.As(_h.Mod, () => sword.Remove(_travels)));
        if (how == "value") _h.Get(sword, _h.Declare<Kills>("other", CarriedOptions)).Tag = new string('x', InstanceStore.MaxValueBytes);
        var last = RecordHere().Ledger.LastId;
        if (how == "captures") _fake.CarriedRefuse = 1;
        if (how == "later") _fake.CarriedOn = false;
        for (var i = 0; i < 2; i++)
            if (WithoutCaptures(how)) SaveWithoutCaptures(how, a, ++revision);
            else Save(a, ++revision);
        Assert.Equal((last, last), (RecordHere().Ledger.LastId, Copy()!.Id));
        _fake.CarriedRefuse = null;
        _fake.CarriedOn = true;
    }

    // The player goes on elsewhere from the last snapshot A did make. That copy descends from it, and still lacks what A's
    // items carry since: it is kept beside them, never taken over them.
    [Theory]
    [InlineData("captures", 8)]
    [InlineData("captures", -1)]
    [InlineData("join", 8)]
    [InlineData("join", -1)]
    [InlineData("value", 8)]
    [InlineData("off", 8)]
    [InlineData("off", -1)]
    [InlineData("later", 8)]
    [InlineData("later", -1)]
    [InlineData("none", 8)]
    [InlineData("none", -1)]
    [InlineData("refused", 8)]
    [InlineData("refused", -1)]
    [InlineData("killed", 8)]
    [InlineData("killed", -1)]
    [InlineData("late", 8)]
    [InlineData("late", -1)]
    public void CarriedRoundEightACopyIsNotTakenOverValuesNoSnapshotHolds(string how, int count)
    {
        FirstVisit();
        uint a = 1, b = 0;
        AVisitWithoutSnapshots(how, count, ref a);
        Stay(Visit(_rootB, "world-b", null, CarriedVerdict.Accept), ref b, 20, 1);
        var fromB = Copy()!;

        var home = Join(Enter(_h.Root, "world-a", a));  // from A's save: the mark is in it
        Step((home, new TestLink(home)));
        var v = CarriedSync.VisitOf(home)!;
        Assert.Equal(count, Travels(_h.World.At(home, 3)));
        Assert.Equal((CarriedVerdict.Parked, false), (v.Verdict, v.Participates));
        Assert.Contains("changed the character's carried values after its last snapshot", v.Reason);
        Assert.Contains(KeptHere(), k => k.Value!.Count == 20);
        Assert.Equal(fromB.Id, Copy()!.Id);
        if (how == "value") return;  // still too big to write
        Save(home, ++a);
        Assert.Null(RecordHere().ChangedHere);
        Assert.Equal(count < 0 ? 0 : 1, RecordHere().Last!.Entries.Count);
    }

    // A kept offer and its record disagree (the world's data lost one of them): the saves make no snapshot until an admin
    // discards what is left. What the items got meanwhile stays, whatever copy comes next.
    [Fact]
    public void CarriedRoundEightSavesBesideADamagedOfferStillCount()
    {
        var (home, s1) = FirstVisit();
        uint a = 1, b = 0;
        var d = Dispute(s1, 100);
        Assert.True(Store.Carried.Park(Hero, CarriedCodec.Encode(d), d.Entries, 1, "conflict", "test").Kept);
        Save(home, ++a);
        RecordHere().Parked.Clear();
        Store.GetBundleRaw(CarriedStore.Scope(Hero), CarriedStore.Mod).Keys[CarriedStore.Key] = new WorldStore.Slot { Json = CarriedStore.Text(Hero, RecordHere()) };
        SetTravels(_h.World.At(home, 3), 8);
        Save(home, ++a);
        Assert.Equal((s1.Id, s1.Id), (RecordHere().Last!.Id, Copy()!.Id));

        Enter(_h.Root, "world-a", a);
        Assert.False(Store.Carried.OffersIntact(Hero, RecordHere()));
        Assert.True(TestMods.As(_h.Mod, () => InstanceData.Discard(Assert.Single(InstanceData.Parked(_travels), k => k.State == ParkedState.SetAside))));
        Store.Stage(++a, SaveReason.Request, late: false);
        Store.Commit(a, 1000 + a, SaveReason.Request);
        Written();
        Stay(Visit(_rootB, "world-b", null, CarriedVerdict.Accept), ref b, 20, 1);
        home = Join(Enter(_h.Root, "world-a", a));
        Step((home, new TestLink(home)));
        Assert.Equal((CarriedVerdict.Parked, false), (CarriedSync.VisitOf(home)!.Verdict, CarriedSync.VisitOf(home)!.Participates));
        Assert.Equal(8, Travels(_h.World.At(home, 3)));
        Assert.Equal(20, Assert.Single(KeptHere()).Value!.Count);
    }

    // Nothing changed in the saves that made no snapshot: the copy from elsewhere is taken as always.
    [Theory]
    [InlineData("captures")]
    [InlineData("join")]
    [InlineData("off")]
    [InlineData("later")]
    [InlineData("none")]
    [InlineData("refused")]
    [InlineData("killed")]
    [InlineData("late")]
    public void CarriedRoundEightSavesWithoutASnapshotAndWithoutAChangeCostNothing(string how)
    {
        FirstVisit();
        uint a = 1, b = 0;
        AVisitWithoutSnapshots(how, null, ref a);
        Assert.Null(RecordHere().ChangedHere);
        var last = Stay(Visit(_rootB, "world-b", null, CarriedVerdict.Accept), ref b, 20, 1);
        var home = Visit(_h.Root, "world-a", a, CarriedVerdict.Accept);
        Assert.Equal(last, Travels(_h.World.At(home, 3)));
    }

    // The account had no room for another character here: no record was kept of it, so nothing says what its items got. Once
    // there is room, the copy from elsewhere looks like a first visit's.
    [Theory]
    [InlineData(8)]
    [InlineData(null)]
    public void CarriedRoundNineACharacterThatHadNoRoomKeepsWhatItsItemsGotHere(int? count)
    {
        uint b = 0;
        _h.World.CharacterFiles[Hero] = [(3, Rec.Of(Rec.Sword)), (5, Rec.Of(Rec.Bow))];
        var config = Path.Combine(KilnPaths.Config, "characters.json");
        Directory.CreateDirectory(KilnPaths.Config);
        File.WriteAllText(config, """{"maxCharactersPerAccount":1}""");
        var other = new CharacterKey(Hero.Account, Guid.NewGuid());
        Store.GetBundleRaw(CarriedStore.Scope(other), CarriedStore.Mod).Keys[CarriedStore.Key] =
            new WorldStore.Slot { Json = CarriedStore.Text(other, new CarriedStore.Record()) };
        var a = Join(_h.World);
        Step((a, new TestLink(a)));
        Assert.Equal(CarriedVerdict.Refused, CarriedSync.VisitOf(a)!.Verdict);
        if (count is { } n) SetTravels(_h.World.At(a, 3), n);
        Save(a, 1);
        Assert.Null(Store.FindBundle(CarriedStore.Scope(Hero)));

        File.Delete(config);
        var onB = Join(Enter(_rootB, "world-b", null));
        Step((onB, new TestLink(onB)));
        Stay(onB, ref b, 20, 1);
        var home = Come(_h.Root, "world-a", 1);
        if (count is null)
        {
            Expect(home, CarriedVerdict.Accept, true, 20);
            return;
        }
        Expect(home, CarriedVerdict.Parked, false, 8);
        Assert.Equal(20, Assert.Single(KeptHere()).Value!.Count);
        Discard();
        Save(home, 2);
        Expect(Come(_rootB, "world-b", b), CarriedVerdict.Accept, true, 8);
    }

    // Each save of changed values has stagings before the one with its snapshot. kiln.log warns only about a save that made none.
    [Fact]
    public void CarriedRoundNineTheLogNamesValuesPastTheLastSnapshotOnce()
    {
        var (a, _) = FirstVisit();
        var backend = Backend.Current;
        var tap = new LogTap(backend);
        Backend.Current = tap;
        int Past() => tap.Lines.Count(l => l.Contains("its values here are past its last snapshot"));
        try
        {
            SetTravels(_h.World.At(a, 3), 8);
            Save(a, 2);
            Assert.Null(RecordHere().ChangedHere);
            Assert.Equal(0, Past());
            SetTravels(_h.World.At(a, 3), 9);
            for (uint r = 3; r < 8; r++) SaveWithoutCaptures("none", a, r);
            Assert.NotNull(RecordHere().ChangedHere);
            Assert.Equal(1, Past());
            Save(a, 8);
            Assert.Null(RecordHere().ChangedHere);
            Assert.Equal(9, JsonNode.Parse(Assert.Single(Copy()!.Entries).Json)!["Count"]!.GetValue<int>());
            Assert.Equal(1, Past());
        }
        finally { Backend.Current = backend; }
    }

    // A visit whose join gave no pairs takes nothing. This world's own copy that came with it is not another world's offer.
    [Fact]
    public void CarriedRoundEightOwnCopiesOfVisitsWithoutPairsLeaveTheRoomToOtherWorlds()
    {
        FirstVisit();
        var revision = 1u;
        for (var i = 1; i <= CarriedStore.MaxParked + 1; i++)
        {
            _fake.CarriedRefuse = 8;
            var again = Join(Enter(_h.Root, "world-a", revision));
            _fake.CarriedRefuse = null;
            Step((again, new TestLink(again)));
            Assert.Contains("no carried pairs of the join", CarriedSync.VisitOf(again)!.Reason);
            Save(again, ++revision);
            Stay(Visit(_h.Root, "world-a", revision, CarriedVerdict.Same), ref revision, 100 + 10 * i, 2);
        }
        ADisputeIsStillKept(revision);
    }

    private sealed class LogTap(IKilnBackend inner) : IKilnBackend
    {
        public readonly List<string> Lines = [];
        public string Version => inner.Version;
        public bool IsTickThread => inner.IsTickThread;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public nint Service(string name, uint minVersion) => inner.Service(name, minVersion);

        public void Log(ulong owner, LogLevel level, string text)
        {
            lock (Lines) Lines.Add(text);
            inner.Log(owner, level, text);
        }
    }

    // The leave save's update races the end of the player's connection. kiln.log tells which one won.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CarriedRoundEightTheLogSaysWhetherTheLastUpdateOfAVisitArrived(bool lost)
    {
        FirstVisit();
        var backend = Backend.Current;
        var tap = new LogTap(backend);
        Backend.Current = tap;
        try
        {
            var a = Visit(_h.Root, "world-a", 1, CarriedVerdict.Same);
            var link = new TestLink(a) { DropUpdates = lost };
            CarriedSync.VisitOf(a)!.Link = link;
            SetTravels(_h.World.At(a, 3), 8);
            Save(a, 2);
            Assert.DoesNotContain(tap.Lines, l => l.Contains(" of the leave "));  // only the last one is worth a line
            SetTravels(_h.World.At(a, 3), 9);
            _h.World.BeginLeave(a);
            Save(a, 3, beforeCommit: () => Step());
            var id = RecordHere().Ledger.LastId![..12];
            Assert.Single(tap.Lines, l => l.Contains($"snapshot {id} of the leave sent (try 1 of 6)"));
            Assert.Equal(lost ? 0 : 1, tap.Lines.Count(l => l.Contains($"snapshot {id} of the leave is the player's copy now")));
            Assert.Equal(lost, Copy()!.Id[..12] != id);
        }
        finally { Backend.Current = backend; }
    }

    // -------------------------------------------------- the last revision number and quick rejoins (review 10) ----

    /// <summary>A snapshot of world A with the last revision number there is, and the one after it (revision 1, which names it).</summary>
    private static (CarriedSnapshot Top, CarriedSnapshot After) AroundTheLastNumber(CarriedSnapshot s)
    {
        var top = new CarriedSnapshot(Hero.Id, "world-a", 2, ulong.MaxValue - 1, [s.Id], s.Witness, s.Entries);
        return (top, new CarriedSnapshot(Hero.Id, "world-a", 3, 1, [top.Id, s.Id], s.Witness, []));
    }

    // Two updates of one visit wait for the player's writer. After the last number the count starts again (CarriedLedger.Next):
    // which of the two is newer is said by their history, as at a join, and only the newer one is written.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CarriedRoundTenTheUpdateAfterTheLastNumberIsWrittenOverOneStillWaiting(bool inOrder)
    {
        var (a, s) = FirstVisit();
        var (top, after) = AroundTheLastNumber(s);
        var visit = CarriedSync.VisitOf(a)!.Token;
        using var native = new FakeSavesTable();
        var hold = new WriterOrderTests.Freeze("create");
        try
        {
            Store.Stage(2, SaveReason.Request, late: false, snapshot: true);
            hold.Reached();
            foreach (var u in inOrder ? new[] { top, after } : [after, top])
                Assert.True(CarriedSync.ClientUpdate(new(Hero.Id, visit, u.Id, u.Wire, false)));
        }
        finally
        {
            hold.Release();
            WorldStore.IoHook = _hook;
            Written();
        }
        Assert.Equal(after.Id, Copy()!.Id);
        Assert.Equal(after.Id, Assert.Single(CarriedSync.ClientAcks()).Id);
    }

    // The hint that orders two waiting updates reads the ancestry only: an id in a value or the snapshot's own id is no ancestor.
    [Fact]
    public void CarriedRoundTenTheHistoryHintReadsOnlyTheAncestry()
    {
        var (_, s) = FirstVisit();
        var (top, after) = AroundTheLastNumber(s);
        Assert.True(CarriedCodec.NamesAncestor(after.Wire, top.Id));
        Assert.True(CarriedCodec.NamesAncestor(after.Wire, s.Id));
        Assert.False(CarriedCodec.NamesAncestor(top.Wire, after.Id));
        Assert.False(CarriedCodec.NamesAncestor(after.Wire, after.Id));
        var inValue = new CarriedSnapshot(Hero.Id, "world-a", 4, 2, [], s.Witness, [s.Entries[0] with { Json = $"\"{top.Id}\"" }]);
        Assert.False(CarriedCodec.NamesAncestor(inValue.Wire, top.Id));
        Assert.False(CarriedCodec.NamesAncestor("{\"ancestry\":[\""u8, top.Id));
        Assert.False(CarriedCodec.NamesAncestor([], top.Id));
    }

    // A late retry of the update before the numbers started again never rolls the player's copy back.
    [Fact]
    public void CarriedRoundTenALateRetryFromBeforeTheNumbersStartedAgainCannotRollBackTheCopy()
    {
        var (a, s) = FirstVisit();
        var token = CarriedSync.VisitOf(a)!.Token;
        var (top, after) = AroundTheLastNumber(s);
        foreach (var u in new[] { top, after })
        {
            Assert.True(CarriedSync.ClientUpdate(new(Hero.Id, token, u.Id, u.Wire, false)));
            Written();
            Assert.Equal(u.Id, Assert.Single(CarriedSync.ClientAcks()).Id);
        }
        Assert.True(CarriedSync.ClientUpdate(new(Hero.Id, token, top.Id, top.Wire, false)));
        Written();
        Assert.Equal(after.Id, Copy()!.Id);
        Assert.Empty(CarriedSync.ClientAcks());
    }

    // The player leaves and is back before the save of the leave. That save writes what the last visit changed, while no visit
    // of the character is decided, so it marks nothing: the process ends before another save, or the player leaves again before
    // their copy was decided. A value this world removed is gone here: a copy that descends from the last snapshot, which still
    // has it, is kept for a decision and does not bring it back.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CarriedRoundTenAValueRemovedBeforeAQuickRejoinIsNotBroughtBackByTheNextCopy(bool leavesAgain)
    {
        var (a, s1) = FirstVisit();
        var w = _h.World;
        TestMods.As(_h.Mod, () => w.At(a, 3).Remove(_travels));
        w.Leave(a);
        _h.Tick();
        Step();
        var back = Join(w);
        Step((back, new TestLink(back) { HoldOffers = true }));
        Assert.False(CarriedSync.VisitOf(back)!.Decided);
        if (leavesAgain)
        {
            w.Leave(back);
            _h.Tick();
            Step();
            SaveWithoutThePlayer(2);
        }
        else Save(back, 2);
        Assert.Equal((s1.Id, null), (RecordHere().Last!.Id, RecordHere().ChangedHere));

        // the player plays on B with the copy they have
        uint b = 0;
        var onB = Visit(_rootB, "world-b", null, CarriedVerdict.Accept);
        SetTravels(_h.World.At(onB, 5), 3);
        Save(onB, ++b);
        Assert.Contains(s1.Id, Copy()!.Ancestry);
        var home = Come(_h.Root, "world-a", 2);
        Assert.Contains("gone here", Expect(home, CarriedVerdict.Parked, false, -1).Reason);
        Assert.Equal(7, KeptHere().Single(k => k.Reason.Contains("(main 3)")).Value!.Count);
    }

    // Values this world still has, wherever they are now, are not gone: the usual trip goes on.
    [Fact]
    public void CarriedRoundTenValuesThatWaitOrWereDroppedSinceTheJoinAreNotGone()
    {
        var (a, s1) = FirstVisit();
        SetTravels(_h.World.At(a, 5), 4);
        Save(a, 2);
        uint b = 0;
        var onB = Visit(_rootB, "world-b", null, CarriedVerdict.Accept);
        // on B the bow is gone from the character (its record waits on A), and the sword's value changed
        _h.World.Destroy(_h.World.At(onB, 5));
        SetTravels(_h.World.At(onB, 3), 30);
        Save(onB, ++b);
        var w = Enter(_h.Root, "world-a", 2);
        var home = Join(w);
        // the player drops the sword before the copy is decided: its value is still this world's
        var link = new TestLink(home) { HoldOffers = true };
        Step((home, link));
        w.Move(w.At(home, 3), w.Chest(Guid.NewGuid(), default), 0);
        link.Deliver();
        Step((home, link));
        var v = CarriedSync.VisitOf(home)!;
        Assert.True(v.Verdict == CarriedVerdict.Accept, $"{v.Verdict}: {v.Reason}");
    }

    // ------------------------------------------------------------------------------------ look-alikes (review 11) ----

    // The last check counts what is left of the last snapshot here: the join's own items, wherever they are now, and the
    // records of the inventory. The same item with the same value anywhere else is a look-alike, not the value this world
    // removed: it never hides the removal. Here it comes out of a chest after the join: into the inventory (slot 8), or into
    // extra storage, which no snapshot holds.
    [Theory]
    [InlineData(8)]
    [InlineData(PlayerStorageStore.BandBase)]
    public void CarriedRoundElevenALookAlikeOutsideTheJoinDoesNotHideARemovedValue(int slot)
    {
        var (a, s1) = FirstVisit();
        var w = _h.World;
        TestMods.As(_h.Mod, () => w.At(a, 3).Remove(_travels));
        w.Leave(a);
        _h.Tick();
        Step();
        var back = Join(w);
        Step((back, new TestLink(back) { HoldOffers = true }));
        Save(back, 2);
        Assert.Equal((s1.Id, null), (RecordHere().Last!.Id, RecordHere().ChangedHere));
        uint b = 0;
        var onB = Visit(_rootB, "world-b", null, CarriedVerdict.Accept);
        SetTravels(_h.World.At(onB, 5), 3);
        Save(onB, ++b);
        var onA = Enter(_h.Root, "world-a", 2);
        var lookAlike = onA.Give(onA.Chest(Guid.NewGuid(), default), 0, Rec.Of(Rec.Sword));
        SetTravels(lookAlike, 7);
        var home = Join(onA);
        var link = new TestLink(home) { HoldOffers = true };
        Step((home, link));
        onA.Move(lookAlike, home, slot);
        Assert.Equal((home, Hero), (Store.Instances.LiveOf(lookAlike)!.Place.Holder, Store.Instances.LiveOf(lookAlike)!.Holder.Character));
        link.Deliver();
        Step((home, link));
        Assert.Contains("gone here", Expect(home, CarriedVerdict.Parked, false, -1).Reason);
        Assert.Equal(7, KeptHere().Single(k => k.Reason.Contains("(main 3)")).Value!.Count);
    }

    // A look-alike that waits in a record of extra storage: the player had it there when they left again before their copy
    // was decided. Extra storage is not the game's character file, which stays as the snapshot was made with.
    private void ALookAlikeWaitsInExtraStorage()
    {
        var (a, s1) = FirstVisit();
        var w = _h.World;
        var file = w.CharacterFiles[Hero].ToList();
        var lookAlike = w.Give(w.Chest(Guid.NewGuid(), default), 0, Rec.Of(Rec.Sword));
        SetTravels(lookAlike, 7);
        TestMods.As(_h.Mod, () => w.At(a, 3).Remove(_travels));
        w.Leave(a);
        _h.Tick();
        Step();
        var back = Join(w);
        Step((back, new TestLink(back) { HoldOffers = true }));
        w.Move(lookAlike, back, PlayerStorageStore.BandBase);
        w.Leave(back);
        w.CharacterFiles[Hero] = file;
        _h.Tick();
        Step();
        SaveWithoutThePlayer(2);
        Assert.Equal((s1.Id, null), (RecordHere().Last!.Id, RecordHere().ChangedHere));
    }

    private static void ALookAlikeWaitsHere() =>
        Assert.Contains(Store.Instances.Holders.Single(h => h.Key.Kind == HolderKind.Player && h.Key.Character == Hero).Records,
            r => r.Slot == PlayerStorageStore.BandBase && r.Values.ByMod.Count > 0);

    // ...and does not hide the removal from the last check when the next copy comes from another world.
    [Fact]
    public void CarriedRoundElevenALookAlikeWaitingInExtraStorageDoesNotHideARemovedValue()
    {
        ALookAlikeWaitsInExtraStorage();
        uint b = 0;
        var onB = Visit(_rootB, "world-b", null, CarriedVerdict.Accept);
        SetTravels(_h.World.At(onB, 5), 3);
        Save(onB, ++b);
        var home = Come(_h.Root, "world-a", 2);
        ALookAlikeWaitsHere();
        Assert.Contains("gone here", Expect(home, CarriedVerdict.Parked, false, -1).Reason);
    }

    // ...nor from the marks: the player comes back with the same copy, and the next save without a snapshot marks the removal.
    [Fact]
    public void CarriedRoundElevenTheMarksDoNotCountALookAlikeWaitingInExtraStorage()
    {
        ALookAlikeWaitsInExtraStorage();
        var again = Join(_h.World);
        Step((again, new TestLink(again)));
        Assert.Equal(CarriedVerdict.Same, CarriedSync.VisitOf(again)!.Verdict);
        ALookAlikeWaitsHere();
        SaveWithoutCaptures("none", again, 3);
        Assert.Contains("is gone here", RecordHere().ChangedHere);
    }

    // ------------------------------------------------------------------------------------ look-alikes (review 12) ----

    private static IEnumerable<SavedRecord> RecordsOfHero() =>
        Store.Instances.Holders.Single(h => h.Key.Kind == HolderKind.Player && h.Key.Character == Hero).Records;

    // A look-alike that a save read in the inventory, then put into extra storage before the player left again: its record
    // waits with the slot that save read. Only the session that parked it knew it was last in extra storage; the session
    // that reads the record from the disk (a restart, or the world's next session) does not hide the removal either.
    [Fact]
    public void CarriedRoundTwelveALookAlikeReadInTheInventoryThenPutInExtraStorageDoesNotHideARemovedValueAfterARestart()
    {
        var (a, s1) = FirstVisit();
        var w = _h.World;
        var file = w.CharacterFiles[Hero].ToList();
        var lookAlike = w.Give(w.Chest(Guid.NewGuid(), default), 0, Rec.Of(Rec.Sword));
        SetTravels(lookAlike, 7);
        TestMods.As(_h.Mod, () => w.At(a, 3).Remove(_travels));
        w.Leave(a);
        _h.Tick();
        Step();
        var back = Join(w);
        Step((back, new TestLink(back) { HoldOffers = true }));
        w.Move(lookAlike, back, 8);
        Save(back, 2);
        w.Move(lookAlike, back, PlayerStorageStore.BandBase);
        w.Leave(back);
        w.CharacterFiles[Hero] = file;
        _h.Tick();
        Step();
        SaveWithoutThePlayer(3);
        Assert.Equal((s1.Id, null), (RecordHere().Last!.Id, RecordHere().ChangedHere));
        Assert.Contains(RecordsOfHero(), r => r.Slot == 8 && r.Values.ByMod.Count > 0);
        uint b = 0;
        var onB = Visit(_rootB, "world-b", null, CarriedVerdict.Accept);
        SetTravels(_h.World.At(onB, 5), 3);
        Save(onB, ++b);
        var home = Come(_h.Root, "world-a", 3);
        Assert.Contains("gone here", Expect(home, CarriedVerdict.Parked, false, -1).Reason);
    }

    // A record set aside when a copy was taken holds the values of an item that did not come back then. No later snapshot
    // holds it, so it is not what is left of the last one: the same item with the same value there hides no removal.
    [Fact]
    public void CarriedRoundTwelveARecordSetAsideWhenAnEarlierCopyWasTakenDoesNotHideARemovedValue()
    {
        var (a, _) = FirstVisit();
        SetTravels(_h.World.At(a, 5), 4);
        Save(a, 2);
        uint b = 0;
        var onB = Visit(_rootB, "world-b", null, CarriedVerdict.Accept);
        _h.World.Destroy(_h.World.At(onB, 5));
        Save(onB, ++b);
        var home = Visit(_h.Root, "world-a", 2, CarriedVerdict.Accept);
        Assert.Contains(RecordsOfHero(), r => r.Aside && r.Fields.Item == Rec.Bow && r.Values.ByMod.Count > 0);
        var w = _h.World;
        var bow = w.Give(home, 6, Rec.Of(Rec.Bow));
        SetTravels(bow, 4);
        Save(home, 3);
        var s3 = RecordHere().Last!;
        TestMods.As(_h.Mod, () => bow.Remove(_travels));
        w.Leave(home);
        _h.Tick();
        Step();
        var back = Join(w);
        Step((back, new TestLink(back) { HoldOffers = true }));
        Save(back, 4);
        Assert.Equal((s3.Id, null), (RecordHere().Last!.Id, RecordHere().ChangedHere));
        var onB2 = Visit(_rootB, "world-b", b, CarriedVerdict.Accept);
        SetTravels(_h.World.At(onB2, 3), 3);
        Save(onB2, ++b);
        var again = Come(_h.Root, "world-a", 4);
        Assert.Contains("gone here", Expect(again, CarriedVerdict.Parked, false, 7).Reason);
    }

    // A look-alike picked up while the copy waits, then the connection is lost before any save sent the character: the
    // player's file never had it, and its record waits here. It is not one of the items the last snapshot was made of.
    [Fact]
    public void CarriedRoundTwelveALookAlikeTheConnectionLostBeforeTheFileHadItDoesNotHideARemovedValue()
    {
        var (a, s1) = FirstVisit();
        var w = _h.World;
        var lookAlike = w.Give(w.Chest(Guid.NewGuid(), default), 0, Rec.Of(Rec.Sword));
        SetTravels(lookAlike, 7);
        TestMods.As(_h.Mod, () => w.At(a, 3).Remove(_travels));
        w.Leave(a);
        _h.Tick();
        Step();
        var back = Join(w);
        Step((back, new TestLink(back) { HoldOffers = true }));
        w.Move(lookAlike, back, 8);
        w.Crash(back);
        _h.Tick();
        Step();
        SaveWithoutThePlayer(2);
        Assert.Equal((s1.Id, null), (RecordHere().Last!.Id, RecordHere().ChangedHere));
        Assert.Contains(RecordsOfHero(), r => !r.Aside && r.Values.ByMod.Count > 0);
        uint b = 0;
        var onB = Visit(_rootB, "world-b", null, CarriedVerdict.Accept);
        SetTravels(_h.World.At(onB, 5), 3);
        Save(onB, ++b);
        var home = Come(_h.Root, "world-a", 2);
        Assert.Contains("gone here", Expect(home, CarriedVerdict.Parked, false, -1).Reason);
    }

    // A mod moves a value from one sword onto another sword of the player's (both in the last snapshot, only the first with
    // the value), then comes A's window. The value is on another item now: the copy is kept, so neither the move is undone
    // (the value back on the first sword) nor the value the mod set on the second one lost.
    [Fact]
    public void CarriedRoundTwelveAValueAModMovedOntoAnotherItemOfTheSameKindIsNotUndoneByTheNextCopy()
    {
        var (a, _) = FirstVisit();
        var w = _h.World;
        var second = w.Give(a, 6, Rec.Of(Rec.Sword));
        Save(a, 2);
        var s2 = RecordHere().Last!;
        TestMods.As(_h.Mod, () => w.At(a, 3).Remove(_travels));
        SetTravels(second, 7);
        w.Leave(a);
        _h.Tick();
        Step();
        var back = Join(w);
        Step((back, new TestLink(back) { HoldOffers = true }));
        Save(back, 3);
        Assert.Equal((s2.Id, null), (RecordHere().Last!.Id, RecordHere().ChangedHere));
        uint b = 0;
        var onB = Visit(_rootB, "world-b", null, CarriedVerdict.Accept);
        SetTravels(_h.World.At(onB, 5), 3);
        Save(onB, ++b);
        var home = Come(_h.Root, "world-a", 3);
        Assert.Contains("no snapshot of this world holds", Expect(home, CarriedVerdict.Parked, false, -1).Reason);
        Assert.Equal(7, Travels(_h.World.At(home, 6)));
    }

    // ...and a save without a snapshot marks that move.
    [Fact]
    public void CarriedRoundTwelveTheMarksSeeAValueAModMovedOntoAnotherItemOfTheSameKind()
    {
        var (a, _) = FirstVisit();
        var w = _h.World;
        var second = w.Give(a, 6, Rec.Of(Rec.Sword));
        Save(a, 2);
        TestMods.As(_h.Mod, () => w.At(a, 3).Remove(_travels));
        SetTravels(second, 7);
        SaveWithoutCaptures("none", a, 3);
        Assert.Contains("is not as that snapshot has it", RecordHere().ChangedHere);
    }

    // The usual trip, with two swords of one kind that carry the same value: each is its own item, on B and back, and the
    // copy is taken.
    [Fact]
    public void CarriedRoundTwelveTwoItemsWithTheSameValueMakeTheUsualTripAndTheCopyIsTaken()
    {
        var (a, _) = FirstVisit();
        var w = _h.World;
        SetTravels(w.Give(a, 6, Rec.Of(Rec.Sword)), 7);
        Save(a, 2);
        uint b = 0;
        var onB = Visit(_rootB, "world-b", null, CarriedVerdict.Accept);
        Assert.Equal((7, 7), (Travels(_h.World.At(onB, 3)), Travels(_h.World.At(onB, 6))));
        _h.World.Destroy(_h.World.At(onB, 6));
        SetTravels(_h.World.At(onB, 3), 30);
        Save(onB, ++b);
        var home = Visit(_h.Root, "world-a", 2, CarriedVerdict.Accept);
        Assert.Equal(30, Travels(_h.World.At(home, 3)));
        SetTravels(_h.World.At(home, 3), 31);
        Save(home, 3);
        var onB2 = Visit(_rootB, "world-b", b, CarriedVerdict.Accept);
        Assert.Equal(31, Travels(_h.World.At(onB2, 3)));
    }

    // A mod that removes its value and sets the same value again on the same item changes nothing: the item stays the item
    // the last snapshot was made of. The save without a snapshot marks nothing, the world's next session (read from that
    // save) knows the item too, and the trip goes on.
    [Fact]
    public void CarriedRoundTwelveAModThatRemovesItsValueAndSetsItAgainChangesNothingTheMarksSee()
    {
        var (a, _) = FirstVisit();
        var sword = _h.World.At(a, 3);
        TestMods.As(_h.Mod, () => sword.Remove(_travels));
        SetTravels(sword, 7);
        SaveWithoutCaptures("none", a, 2);
        Assert.Null(RecordHere().ChangedHere);
        uint b = 0;
        var onB = Visit(_rootB, "world-b", null, CarriedVerdict.Accept);
        SetTravels(_h.World.At(onB, 3), 8);
        Save(onB, ++b);
        var home = Visit(_h.Root, "world-a", 2, CarriedVerdict.Accept);
        Assert.Equal(8, Travels(_h.World.At(home, 3)));
    }

    // Review 13: the same when a claim onto the emptied item is refused in between. The claim makes the item's data for a
    // moment and lets it go again; the item still keeps its Kiln record, so the mod's value set again is on the item the
    // last snapshot was made of: nothing is marked, and the trip goes on.
    [Fact]
    public void CarriedRoundThirteenARefusedClaimOnAnEmptiedItemLeavesItTheItemTheLastSnapshotWasMadeOf()
    {
        var (a, s) = FirstVisit();
        var d = new CarriedSnapshot(Hero.Id, "world-z", 1, 1, [], s.Witness, [s.Entries[0]]);
        Assert.True(Store.Carried.Park(Hero, CarriedCodec.Encode(d), d.Entries, 1, "conflict", "test").Kept);
        var sword = _h.World.At(a, 3);
        TestMods.As(_h.Mod, () => sword.Remove(_travels));
        using (Events.On<CarriedItemsImportingEvent>(e => e.Cancel()))
            Assert.False(TestMods.As(_h.Mod, () => InstanceData.Claim(Assert.Single(KeptHere()), sword)).Ok);
        Assert.Null(Store.Instances.LiveOf(sword));
        SetTravels(sword, 7);
        SaveWithoutCaptures("none", a, 2);
        Assert.Null(RecordHere().ChangedHere);
        uint b = 0;
        var onB = Visit(_rootB, "world-b", null, CarriedVerdict.Accept);
        SetTravels(_h.World.At(onB, 3), 8);
        Save(onB, ++b);
        var home = Visit(_h.Root, "world-a", 2, CarriedVerdict.Accept);
        Assert.Equal(8, Travels(_h.World.At(home, 3)));
    }

    // Most hosted worlds end like this: quit from the pause menu, which stops an offline world's steps. The leave save and
    // the shutdown save run at one step, so no tick and no scan of the players comes between the leave save's capture and the
    // close. The host's copy must still be its leave save's.
    [Fact]
    public unsafe void CarriedRoundEightAQuitFromThePauseMenuLeavesTheHostItsLastValues()
    {
        FirstVisit();
        var world = Guid.NewGuid();
        var host = Join(Enter(_rootB, world.ToString(), null));
        Step((host, null));
        Written();
        Step((host, null));
        Assert.True(CarriedSync.VisitOf(host)!.Participates);
        SetTravels(_h.World.At(host, 3), 42);
        using var native = new FakeSavesTable();
        void Dispatch(uint kind, ulong seq, uint revision, ulong save, SaveReason reason)
        {
            var ev = new SavesNative.Event
            {
                Kind = kind, Seq = seq, Revision = revision, SaveSeq = kind == SavesNative.EvSaving ? 0UL : save, WorldUnix = 1000 + revision,
                Reason = (uint)reason, Flags = SavesNative.FlagHasGuid,
            };
            Assert.True(world.TryWriteBytes(new Span<byte>(ev.Guid, 16)));
            typeof(SavesRuntime).GetMethod("Dispatch", AnyHidden)!.Invoke(null, [ev]);
        }
        _fake.WorldGuid = world;
        Dispatch(SavesNative.EvSaving, 10, 1, 10, SaveReason.PlayerLeft);
        (_fake.SaveRevision, _fake.SavesSeq) = (1, 10);
        _fake.CarriedPairs[0] = PairsOf(_h.World, host);
        _h.World.SendCharacter(host);
        _fake.CaptureOf(0, WitnessOf(_h.World, host));
        _fake.CapturesDone();
        _h.World.DestroyPlayerEntityListed(host);
        // nothing pumps until the shutdown's request: the leave save's confirmation waits in the queue until then
        Dispatch(SavesNative.EvWritten, 11, 1, 10, SaveReason.PlayerLeft);
        Dispatch(SavesNative.EvSaving, 12, 2, 12, SaveReason.Shutdown);
        (_fake.SaveRevision, _fake.SavesSeq) = (2, 12);
        _fake.CapturesDone();
        CarriedSync.OnWorldClosing();
        Dispatch(SavesNative.EvWritten, 13, 2, 12, SaveReason.Shutdown);
        Store.CloseWorld();
        CarriedCompanion.ResetForTests();  // a new process only sees the durable bytes
        Assert.Contains("t42", Assert.Single(Copy()!.Entries).Json);
        var copy = Copy()!;
        var back = Join(Enter(_rootB, world.ToString(), 2));
        Step((back, null));
        Written();
        Step((back, null));
        Assert.Equal((CarriedVerdict.Same, copy.Id), (CarriedSync.VisitOf(back)!.Verdict, RecordHere().Ledger.LastId));
        Assert.Equal(42, Travels(_h.World.At(back, 3)));
    }

    // ---------------------------------------------------------- a settled offer joins the two lines (review 8) ----

    private EntityId Come(string root, string id, uint load)
    {
        var e = Join(Enter(root, id, load));
        Step((e, new TestLink(e)));
        return e;
    }

    private CarriedSync.Visit Expect(EntityId player, CarriedVerdict verdict, bool participates, int count)
    {
        var v = CarriedSync.VisitOf(player)!;
        Assert.True((verdict, participates) == (v.Verdict, v.Participates), $"{v.Verdict}, updates {v.Participates}: {v.Reason}");
        Assert.Equal(count, Travels(_h.World.At(player, 3)));
        return v;
    }

    /// <summary>One lost leave update and two worlds each have a line of their own: A's last is 39, B's is 50, which is also the
    /// player's copy. The player is back on A, where the copy is kept as an offer, on disk.</summary>
    private EntityId TwoLines(ref uint a, ref uint b)
    {
        FirstVisit();
        a = 1;
        Stay(Visit(_rootB, "world-b", null, CarriedVerdict.Accept), ref b, 20, 1);
        var onA = Visit(_h.Root, "world-a", a, CarriedVerdict.Accept);
        Stay(onA, ref a, 30, 1);
        ((TestLink)CarriedSync.VisitOf(onA)!.Link!).DropUpdates = true;
        SetTravels(_h.World.At(onA, 3), 39);
        Save(onA, ++a);
        Stay(Visit(_rootB, "world-b", b, CarriedVerdict.Accept), ref b, 50, 1);
        var home = Come(_h.Root, "world-a", a);
        Expect(home, CarriedVerdict.Parked, false, 39);
        Save(home, ++a);
        Assert.Equal(50, Assert.Single(KeptHere()).Value!.Count);
        Assert.Equal("world-b", Copy()!.World);
        return home;
    }

    private CarriedEntry OnTheBow(EntityId player, CarriedEntry entry)
    {
        var bow = PairsOf(_h.World, player).Single(p => p.Slot == 5);
        return entry with { Index = bow.Index, Item = bow.Item, Record = bow.Record };
    }

    private void Discard() => Assert.True(TestMods.As(_h.Mod, () => InstanceData.Discard(
        Assert.Single(InstanceData.Parked(_travels), k => k.State == ParkedState.SetAside))));

    // Claim: the offered value wins. Discard: this world's wins. Both also where the copy was made, as long as that world's
    // last is still that copy.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CarriedRoundEightASettledOfferGoesOnInTheOtherWorldToo(bool claim)
    {
        uint a = 0, b = 0;
        var home = TwoLines(ref a, ref b);
        var sword = _h.World.At(home, 3);
        if (claim)
        {
            var kept = Assert.Single(KeptHere());
            TestMods.As(_h.Mod, () => sword.Remove(_travels));
            Assert.True(TestMods.As(_h.Mod, () => InstanceData.Claim(kept, sword)).Ok);
        }
        else Discard();
        var last = claim ? 50 : 39;
        Expect(home, CarriedVerdict.Parked, true, last);
        Assert.True(TestMods.As(_h.Mod, () => InstanceData.CarriedStatus(home)).CanTravel);
        Save(home, ++a);
        Assert.Equal("world-a", Copy()!.World);

        Expect(Come(_rootB, "world-b", b), CarriedVerdict.Accept, true, last);
        Assert.Empty(KeptHere());
        Expect(Come(_h.Root, "world-a", a), CarriedVerdict.Same, true, last);
        Assert.Empty(KeptHere());
    }

    // The offer is discarded after the player left. What they bring back is the copy somebody decided about.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CarriedRoundEightAnOfferDiscardedWhileThePlayerIsAwayIsNotAskedAgain(bool unpaired)
    {
        uint a = 0, b = 0;
        TwoLines(ref a, ref b);
        Enter(_h.Root, "world-a", a);
        Discard();
        Store.Stage(++a, SaveReason.Request, late: false);  // a save without the character makes no snapshot of it
        Store.Commit(a, 1000 + a, SaveReason.Request);
        Written();
        if (unpaired)
        {
            _fake.CarriedRefuse = 8;
            var refused = Join(Enter(_h.Root, "world-a", a));
            _fake.CarriedRefuse = null;
            Step((refused, new TestLink(refused)));
            Expect(refused, CarriedVerdict.Stale, false, 39);
            Assert.Empty(RecordHere().Parked);
            Save(refused, ++a);
        }
        var home = Come(_h.Root, "world-a", a);
        Expect(home, CarriedVerdict.Stale, true, 39);
        Assert.Empty(RecordHere().Parked);
        Save(home, ++a);
        Assert.Equal("world-a", Copy()!.World);
        Expect(Come(_rootB, "world-b", b), CarriedVerdict.Accept, true, 39);
    }

    // The other world was played on since the copy that was settled: that is a dispute of its own, and nothing of it goes.
    [Theory]
    [InlineData(false)]  // its newer copy comes to this world
    [InlineData(true)]   // this world's comes there
    public void CarriedRoundEightAWorldPlayedOnSinceKeepsItsOwn(bool there)
    {
        uint a = 0, b = 0;
        if (there)
        {
            var home = TwoLines(ref a, ref b);
            // B's line went on once more, and that update never arrived either
            var copy = File.ReadAllBytes(CarriedCompanion.PathOf(Hero.Id));
            Stay(Visit(_rootB, "world-b", b, CarriedVerdict.Same), ref b, 60, 1);
            CarriedCompanion.ResetForTests();
            File.WriteAllBytes(CarriedCompanion.PathOf(Hero.Id), copy);
            home = Come(_h.Root, "world-a", a);
            Expect(home, CarriedVerdict.Parked, false, 39);
            Discard();
            Save(home, ++a);
            Assert.Equal("world-a", Copy()!.World);
            var onB = Come(_rootB, "world-b", b);
            Assert.NotEqual(CarriedVerdict.Accept, CarriedSync.VisitOf(onB)!.Verdict);
            Assert.Equal(60, Travels(_h.World.At(onB, 3)));
            Assert.Equal(39, Assert.Single(KeptHere()).Value!.Count);
            return;
        }
        TwoLines(ref a, ref b);
        Stay(Visit(_rootB, "world-b", b, CarriedVerdict.Same), ref b, 60, 1);
        Enter(_h.Root, "world-a", a);
        Discard();
        Store.Stage(++a, SaveReason.Request, late: false);
        Store.Commit(a, 1000 + a, SaveReason.Request);
        Written();
        var back = Come(_h.Root, "world-a", a);
        Expect(back, CarriedVerdict.Parked, false, 39);
        Assert.Equal(60, Assert.Single(KeptHere()).Value!.Count);
        Save(back, ++a);
        Assert.Equal("world-b", Copy()!.World);  // still theirs
    }

    // Nothing of the offer may be open: not another item's record, not another mod's part of one.
    [Theory]
    [InlineData("item")]
    [InlineData("mod")]
    public void CarriedRoundEightAnOfferWithAnOpenPartJoinsNothing(string part)
    {
        var (player, s) = FirstVisit();
        uint a = 1;
        var entry = s.Entries[0] with { Json = """{"Count":50,"Tag":null}""" };
        var other = TestMods.Create("second-mod");
        other.BuiltForApi = new Version(1, 0, 0);
        var open = part == "mod" ? entry with { Mod = other.Info.Id } : OnTheBow(player, entry);
        var theirs = new CarriedSnapshot(Hero.Id, "world-z", 1, 5, [], s.Witness, [entry, open]);
        Assert.True(CarriedCompanion.Write(Hero.Id, theirs.Wire, out _));
        var home = Come(_h.Root, "world-a", a);
        Expect(home, CarriedVerdict.Parked, false, 7);
        var second = part == "mod" ? _h.Declare<Kills>("travels", CarriedOptions, other) : _travels;
        var mod = part == "mod" ? other : _h.Mod;
        Assert.True(TestMods.As(_h.Mod, () => InstanceData.Discard(InstanceData.Parked(_travels)[0])));
        SetTravels(_h.World.At(home, 3), 8);
        Save(home, ++a);
        Assert.False(CarriedSync.VisitOf(home)!.Participates);
        Assert.Equal(theirs.Id, Copy()!.Id);
        Assert.DoesNotContain(theirs.Id, RecordHere().Last!.Ancestry);

        Assert.True(TestMods.As(mod, () => InstanceData.Discard(Assert.Single(InstanceData.Parked(second)))));
        Save(home, ++a);  // the values are the last snapshot's, and there is still a new one
        Assert.Contains(theirs.Id, Copy()!.Ancestry);
        Assert.True(Copy()!.Revision > theirs.Revision);
    }

    // One copy can be kept twice: whole, and later the values of it that did not go on their items.
    [Fact]
    public void CarriedRoundEightACopyKeptTwiceJoinsWhenBothAreSettled()
    {
        RegisterCommand();
        var (player, s) = FirstVisit();
        var entry = s.Entries[0] with { Json = """{"Count":50,"Tag":null}""" };
        var theirs = new CarriedSnapshot(Hero.Id, "world-z", 1, 5, [], s.Witness, [entry, OnTheBow(player, entry)]);
        Assert.True(CarriedCompanion.Write(Hero.Id, theirs.Wire, out _));
        var home = Come(_h.Root, "world-a", 1);
        Assert.True(Store.Carried.Park(Hero, theirs.Wire, [theirs.Entries[0]], 5, "not attached", "test", partial: true, snapshot: theirs.Id).Kept);
        var (whole, part) = (RecordHere().Parked[0], RecordHere().Parked[1]);
        string Last() => Commands.Execute(CommandSource.Console, $"/instances discard {RecordHere().Parked[0].Records[0]} not here").Output[^1];
        Assert.Contains($"kept offer {whole.Id} still has record(s) {whole.Records[1]}: nothing changes", Last());
        Assert.Contains($"kept offer {part.Id} still has record(s) {part.Records[0]}: nothing changes", Last());
        Assert.False(CarriedSync.VisitOf(home)!.Participates);
        Assert.Contains($"kept offer {part.Id} is settled", Last());
        Assert.True(CarriedSync.VisitOf(home)!.Participates);
        Save(home, 2);
        Assert.Contains(theirs.Id, Copy()!.Ancestry);
    }

    // Both worlds keep their own line for good without it: every visit brings the other's copy, and four offers fill the room.
    [Fact]
    public void CarriedRoundEightTwoLinesMeetAgainAfterOneDecision()
    {
        uint a = 0, b = 0;
        var home = TwoLines(ref a, ref b);
        Discard();
        Stay(home, ref a, 70, 1);
        var last = 70;
        for (var i = 1; i <= 2 * CarriedStore.MaxParked + 2; i++)
        {
            var toB = i % 2 == 1;
            var e = Come(toB ? _rootB : _h.Root, toB ? "world-b" : "world-a", toB ? b : a);
            Expect(e, CarriedVerdict.Accept, true, last);
            Assert.Empty(RecordHere().Parked);
            last = toB ? Stay(e, ref b, 100 * i, 2) : Stay(e, ref a, 100 * i, 2);
        }
    }

    // The decision and what it means elsewhere are in one save, or in none.
    [Theory]
    [InlineData("no save")]
    [InlineData("failed save")]
    [InlineData("no snapshot")]
    public void CarriedRoundEightACrashAfterTheDecisionNeverHalvesIt(string then)
    {
        uint a = 0, b = 0;
        var home = TwoLines(ref a, ref b);
        var copy = Copy()!.Id;
        Discard();
        if (then == "failed save")
        {
            WorldStore.IoHook = op => { if (op is "create" or "rename") throw new IOException("disk full"); };
            Save(home, a + 1, commit: false);
            Written();
            WorldStore.IoHook = _hook;
            Store.Commit(a + 1, 1001 + a, SaveReason.Request);
            Written();
            Store.Carried.PollWrites();
        }
        if (then == "no snapshot")
        {
            _fake.CarriedRefuse = 1;
            Save(home, ++a);
            _fake.CarriedRefuse = null;
        }
        Assert.Equal(copy, Copy()!.Id);

        home = Come(_h.Root, "world-a", a);
        if (then != "no snapshot")
        {
            // as if nobody had decided
            Expect(home, CarriedVerdict.Parked, false, 39);
            Assert.Equal(50, Assert.Single(KeptHere()).Value!.Count);
            Save(home, ++a);
            Assert.Equal(copy, Copy()!.Id);
            Expect(Come(_rootB, "world-b", b), CarriedVerdict.Same, true, 50);
            return;
        }
        Expect(home, CarriedVerdict.Stale, true, 39);
        Save(home, ++a);
        Expect(Come(_rootB, "world-b", b), CarriedVerdict.Accept, true, 39);
    }

    // What nobody could read decides nothing, and neither does an offer whose snapshot is not known.
    [Theory]
    [InlineData("unreadable")]
    [InlineData("kept before")]
    [InlineData("damaged id")]
    [InlineData("empty")]
    public void CarriedRoundEightOnlyAnOfferThatReadJoins(string kind)
    {
        RegisterCommand();
        var (_, s) = FirstVisit();
        uint a = 1;
        var entries = kind == "empty" ? [] : new[] { s.Entries[0] with { Json = """{"Count":50,"Tag":null}""" } };
        var theirs = new CarriedSnapshot(Hero.Id, "world-z", 1, 5, [], s.Witness, entries);
        EntityId home;
        if (kind == "unreadable")
        {
            home = Come(_h.Root, "world-a", a);
            Assert.True(Store.Carried.Park(Hero, "original"u8.ToArray(), null, 0, "invalid", "test").Kept);
        }
        else
        {
            Assert.True(CarriedCompanion.Write(Hero.Id, theirs.Wire, out _));
            home = Come(_h.Root, "world-a", a);
            Expect(home, CarriedVerdict.Parked, false, 7);
        }
        Save(home, ++a);
        if (kind is "kept before" or "damaged id")
        {
            // a record of a development build from before this field, and one whose field is not an id
            var slot = Store.FindBundle(CarriedStore.Scope(Hero))!.Keys[CarriedStore.Key];
            var record = JsonNode.Parse(slot.Json!)!.AsObject();
            var kept = record["parked"]![0]!.AsObject();
            if (kind == "kept before") kept.Remove("snapshot");
            else kept["snapshot"] = new JsonArray("x");
            slot.Json = record.ToJsonString();
            Store.Carried.Clear();
            Assert.Null(RecordHere().Unreadable);
        }
        var before = RecordHere().Last!;
        var offer = Assert.Single(RecordHere().Parked);
        var reply = Commands.Execute(CommandSource.Console, $"/instances discard {(offer.Records.Count > 0 ? offer.Records[0] : offer.Id)} this world's are right");
        Assert.True(reply.Ok, reply.Error);
        Assert.Empty(RecordHere().Parked);
        Save(home, ++a);
        var joined = kind == "empty";
        Assert.Contains(joined ? "is settled" : "nothing changes in another world", reply.Output[^1]);
        Assert.Equal(joined, RecordHere().Last!.Ancestry.Contains(theirs.Id));
        Assert.Equal(joined, RecordHere().Last!.Id != before.Id);
    }

    // The admin is told what happens in the other world, and when nothing does yet.
    [Fact]
    public void CarriedRoundEightTheCommandSaysWhatASettledOfferMeansElsewhere()
    {
        RegisterCommand();
        var (player, s) = FirstVisit();
        var entry = s.Entries[0] with { Json = """{"Count":50,"Tag":null}""" };
        var theirs = new CarriedSnapshot(Hero.Id, "world-z", 1, 5, [], s.Witness, [entry, OnTheBow(player, entry)]);
        Assert.True(CarriedCompanion.Write(Hero.Id, theirs.Wire, out _));
        var home = Come(_h.Root, "world-a", 1);
        var offer = Assert.Single(RecordHere().Parked);
        var sword = KeptHere().Single(k => k.Reason.Contains("(main 3)"));
        var other = KeptHere().Single(k => k.RecordId != sword.RecordId);
        var first = Commands.Execute(CommandSource.Console, $"/instances discard {other.RecordId} not here").Output;
        Assert.Contains($"kept offer {offer.Id} still has record(s) {sword.RecordId}: nothing changes in another world until", first[^1]);
        // a refused claim promises nothing
        var refused = Commands.Execute(CommandSource.Console, $"/instances claim {sword.RecordId} {home.Value} 3 the better one").Output;
        Assert.Contains("already has", Assert.Single(refused));
        TestMods.As(_h.Mod, () => _h.World.At(home, 3).Remove(_travels));
        var claimed = Commands.Execute(CommandSource.Console, $"/instances claim {sword.RecordId} {home.Value} 3 the better one").Output;
        Assert.Equal(2, claimed.Count);
        Assert.Contains($"kept offer {offer.Id} is settled: from the next save on, the player takes this world's values along", claimed[1]);
        Assert.Contains("A world that was played on since keeps its own and shows a new offer", claimed[1]);
    }

    // -------------------------------------------------------------------------------------- a brand-new character ----

    /// <summary>A brand-new character is in game without a join: the game reads no save of it, so there is no
    /// characters/JoinApply.</summary>
    private EntityId EnterNew(FakeInstanceWorld w)
    {
        var e = w.Join(Hero, "Hero");
        _h.Tick();
        return e;
    }

    /// <summary>What kiln.items does in the first world save that captures a certain new character: it joins it, with an
    /// empty and complete carried join, as it brought nothing (native/services/items/storage.cpp, join_unsaved).</summary>
    private void JoinFromTheFirstSave(EntityId player)
    {
        var pairs = _fake.CarriedPairs.GetValueOrDefault(0u) ?? [];
        _fake.CarriedPairs[0] = [];
        _fake.JoinRead(0, Hero.Account, Hero.Id, WitnessOf(_h.World, player));
        _fake.JoinApply(0, player.Value);
        _fake.CarriedPairs[0] = pairs;
    }

    /// <summary>The visit's first answer (null link: a hosted world's own player, whose file is read off the tick).</summary>
    private static TestLink? Arrive(EntityId player, bool local)
    {
        var link = local ? null : new TestLink(player);
        Step((player, link));
        Written();
        Step((player, link));
        return link;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANewCharactersFirstSessionTravelsToTheNextWorld(bool local)
    {
        var a = EnterNew(_h.World);
        var link = Arrive(a, local);
        var visit = CarriedSync.VisitOf(a)!;
        Assert.True(visit.Decided);
        if (link is not null)
        {
            var offer = Assert.Single(link.Offers);  // no file yet: no copy, and nothing kept back
            Assert.Equal((null, null), (offer.Snapshot, offer.Withheld));
        }
        // picked up, and given a value by a mod, before the first world save
        _h.World.Give(a, 3, Rec.Of(Rec.Sword));
        var sword = _h.World.At(a, 3);
        SetTravels(sword, 7);
        Save(a, 1, beforeCapture: () => JoinFromTheFirstSave(a));
        Written();
        Step((a, link));
        Assert.NotNull(Copy());  // the joining save carries already
        Assert.Contains("\"Count\":7", Assert.Single(Copy()!.Entries).Json);
        Assert.Equal((true, CarriedVerdict.Missing), (visit.Participates, visit.Verdict));
        Assert.Empty(RecordHere().Parked);  // a file that did not exist is no dispute and no older copy
        var status = TestMods.As(_h.Mod, () => InstanceData.CarriedStatus(a));
        Assert.Equal((true, "", 1ul), (status.CanTravel, status.Reason, status.Revision));
        if (link is not null) Assert.Equal(CarriedVerdict.Missing, link.Of<CarriedResult>().Last().Verdict);

        SetTravels(sword, 8);  // and on as usual
        Save(a, 2);
        Written();
        Step((a, link));

        var w = Enter(_rootB, "world-b", load: null);
        var b = Join(w);
        Arrive(b, local);
        Assert.Equal(CarriedVerdict.Accept, CarriedSync.VisitOf(b)!.Verdict);
        Assert.Equal(8, Travels(w.At(b, 3)));
        Assert.Empty(KeptHere());
    }

    [Fact]
    public void ANewCharactersJoiningSaveCarriesWhileItsStorageIsStillSettling()
    {
        // as in the game: the player's inventory reads as not ready from the join until kiln.saves restored its storage
        var w = _h.World;
        Store.Instances.World = new StorageInstanceWorld(w, p => p, p => [p], Store.Storage.InstancesReady);
        var a = EnterNew(w);
        Arrive(a, local: false);
        w.Give(a, 3, Rec.Of(Rec.Sword));
        SetTravels(w.At(a, 3), 7);
        Save(a, 1, beforeCapture: () => JoinFromTheFirstSave(a));
        Assert.False(Store.Storage.InstancesReady(a));
        Assert.Null(Store.Carried.Failure);
        Assert.Contains("\"Count\":7", Assert.Single(Copy()!.Entries).Json);
    }

    [Fact]
    public void ANewCharactersVisitTakesPartAsSoonAsItsJoinIsThere()
    {
        var a = EnterNew(_h.World);
        var link = Arrive(a, local: false)!;
        Assert.False(CarriedSync.VisitOf(a)!.Participates);  // before the first save: as any visit without a join
        JoinFromTheFirstSave(a);
        Step((a, link));
        Assert.True(CarriedSync.VisitOf(a)!.Participates);
        Assert.True(TestMods.As(_h.Mod, () => InstanceData.CarriedStatus(a)).CanTravel);
    }

    [Fact]
    public void ANewCharactersValueSetAfterTheFirstSaveLeavesWithTheLeaveSave()
    {
        var a = EnterNew(_h.World);
        Arrive(a, local: false);
        _h.World.Give(a, 3, Rec.Of(Rec.Sword));
        Save(a, 1, beforeCapture: () => JoinFromTheFirstSave(a));
        SetTravels(_h.World.At(a, 3), 5);
        _h.World.BeginLeave(a);
        Step();
        _h.Tick();
        Save(a, 2);
        Assert.Contains("\"Count\":5", Assert.Single(Copy()!.Entries).Json);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUncertainLoginStaysAsItWas(bool local)
    {
        // kiln.items cannot tell this login from a saved character's: it never joins it, and its saves capture no character
        var a = EnterNew(_h.World);
        var link = Arrive(a, local);
        _h.World.Give(a, 3, Rec.Of(Rec.Sword));
        var sword = _h.World.At(a, 3);
        SetTravels(sword, 7);
        for (uint revision = 1; revision <= 3; revision++)
        {
            Step((a, link));
            Save(a, revision, captured: false);
        }
        var visit = CarriedSync.VisitOf(a)!;
        Assert.Equal((CarriedVerdict.Missing, false), (visit.Verdict, visit.Participates));
        Assert.Contains("first world save", visit.Reason);
        Assert.Equal(0ul, RecordHere().Ledger.LastRevision);
        Assert.Null(Copy());
        if (link is not null) Assert.Empty(link.Of<CarriedUpdate>());
        Assert.Equal(7, Travels(sword));
    }

    [Fact]
    public void ACrashBeforeTheFirstSaveLosesNothing()
    {
        var a = EnterNew(_h.World);
        var link = Arrive(a, local: false)!;
        _h.World.Give(a, 3, Rec.Of(Rec.Sword));
        SetTravels(_h.World.At(a, 3), 7);
        Assert.Null(Copy());
        Assert.Empty(link.Of<CarriedUpdate>());

        var w = Enter(_h.Root, "world-a", load: null);  // nothing was written: the character is still new
        var b = EnterNew(w);
        var again = Arrive(b, local: false)!;
        Assert.Null(Assert.Single(again.Offers).Snapshot);
        w.Give(b, 3, Rec.Of(Rec.Sword));
        SetTravels(w.At(b, 3), 4);
        Save(b, 1, beforeCapture: () => JoinFromTheFirstSave(b));
        Assert.Empty(RecordHere().Parked);
        Assert.Contains("\"Count\":4", Assert.Single(Copy()!.Entries).Json);
    }

    [Fact]
    public void ANewCharacterThatBringsACopyStaysAsItWas()
    {
        var (_, s1) = FirstVisit();
        var w = Enter(_rootB, "world-b", load: null);
        w.CharacterFiles.Remove(Hero);  // the game has no save of the character
        var b = EnterNew(w);
        var link = Arrive(b, local: false)!;
        var visit = CarriedSync.VisitOf(b)!;
        Assert.Equal((CarriedVerdict.Parked, false), (visit.Verdict, visit.Participates));
        JoinFromTheFirstSave(b);
        Step((b, link));
        Save(b, 1);
        Assert.False(visit.Participates);
        Assert.Empty(link.Of<CarriedUpdate>());
        Assert.Equal(s1.Id, Copy()!.Id);
    }

    [Fact]
    public void ANewCharacterWhereImportsAreOffStaysOut()
    {
        Directory.CreateDirectory(KilnPaths.Config);
        File.WriteAllText(Path.Combine(KilnPaths.Config, "characters.json"), "{\"importProgress\":false}");
        var a = EnterNew(_h.World);
        var link = Arrive(a, local: false)!;
        JoinFromTheFirstSave(a);
        Step((a, link));
        Save(a, 1);
        Assert.False(CarriedSync.VisitOf(a)!.Participates);
        Assert.Empty(link.Of<CarriedUpdate>());
    }
}
