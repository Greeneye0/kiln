// SPDX-License-Identifier: MIT
// Persist.Carried's scope in the real store (InstanceHarness): written with each value ("carried" list of a record), read
// back, kept through a frozen save and Build's journal, never reinterpreted by a key declared with another Persist, refused
// in paid changes, and closed to mods until delivery exists. Declaration stays refused (InstanceApiTests): these tests
// declare through the store and open the usage gate (InstanceData.CarriedOpen) themselves.
using System.Text.Json.Nodes;
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public sealed unsafe class CarriedScopeTests : IDisposable
{
    private readonly InstanceHarness _h = new();
    private readonly bool? _open = InstanceData.CarriedOpen;

    public void Dispose()
    {
        InstanceData.CarriedOpen = _open;
        _h.Dispose();
    }

    private InstanceKey<Kills> DeclareCarried(string name = "travels", ModContext? mod = null) =>
        TestMods.As(mod ?? _h.Mod, () => Store.Instances.Declare<Kills>(mod ?? _h.Mod, name, new InstanceKeyOptions { Persist = Persist.Carried }));

    [Fact]
    public void ACarriedKeyIsClosedToModsUntilDeliveryExists()
    {
        var travels = DeclareCarried();
        var chest = _h.World.Chest(ChestTemplate, A);
        var item = _h.World.Give(chest, 1, Rec.Of(Rec.Sword));
        var e = Assert.Throws<KilnUnavailableException>(() => _h.Get(item, travels));
        Assert.Equal(InstanceData.CarriedCapability, e.Capability);
        Assert.Throws<KilnUnavailableException>(() => TestMods.As(_h.Mod, () => InstanceData.All(travels)));
        _h.Tag(item, 3);  // World keys go on
        Assert.Equal(3, _h.Count(item));
    }

    [Fact]
    public void TheScopeIsWrittenWithEachValueAndReadBack()
    {
        InstanceData.CarriedOpen = true;
        var travels = DeclareCarried();
        var w = _h.World;
        var chest = w.Chest(ChestTemplate, A);
        var item = w.Give(chest, 1, Rec.Of(Rec.Sword));
        _h.Tag(item, 5);
        _h.Get(item, travels).Count = 8;
        _h.Save(1);

        var record = _h.Bundle(1, InstanceStore.WorldPrefix + "sword-mod")!["holders"]![0]!["records"]![0]!.AsObject();
        Assert.Equal(["travels"], record["carried"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.NotNull(record["keys"]!["kills"]);  // a World key beside it, not in the list

        _h.Restart(1, FakeInstanceWorld.Load(w.SaveGame()));
        w = _h.World;
        item = w.At(w.HolderAt(ChestTemplate, A), 1);
        Assert.Equal(8, _h.Get(item, travels).Count);
        Assert.Equal(5, _h.Count(item));
        var live = Store.Instances.LiveOf(item)!;
        Assert.True(live.Values.ByMod["sword-mod"]["travels"].Carried);
        Assert.False(live.Values.ByMod["sword-mod"]["kills"].Carried);
    }

    [Fact]
    public void AnOldWorldValueIsNotReadByACarriedKeyOfTheSameName()
    {
        InstanceData.CarriedOpen = true;
        var w = _h.World;
        var chest = w.Chest(ChestTemplate, A);
        var item = w.Give(chest, 1, Rec.Of(Rec.Sword));
        _h.Tag(item, 5);  // "kills", Persist.World, in an older record without a "carried" list
        _h.Save(1);
        Assert.Null(_h.Bundle(1, InstanceStore.WorldPrefix + "sword-mod")!["holders"]![0]!["records"]![0]!["carried"]);

        _h.Restart(1, FakeInstanceWorld.Load(w.SaveGame()));
        w = _h.World;
        item = w.At(w.HolderAt(ChestTemplate, A), 1);
        TestMods.Retire(_h.Mod);
        var next = TestMods.Create("sword-mod");  // the mod comes back declaring "kills" Carried
        var kills = DeclareCarried("kills", next);
        var e = Assert.Throws<InvalidDataException>(() => TestMods.As(next, () => item.Get(kills)));
        Assert.Contains("stored as Persist.World", e.Message);
        Assert.Throws<InvalidDataException>(() => TestMods.As(next, () => item.Set(kills, new Kills { Count = 1 })));
        _h.Save(2);  // the bytes stay as they were, World
        var record = _h.Bundle(2, InstanceStore.WorldPrefix + "sword-mod")!["holders"]![0]!["records"]![0]!.AsObject();
        Assert.Equal(5, record["keys"]!["kills"]!["Count"]!.GetValue<int>());
        Assert.Null(record["carried"]);
        Assert.True(TestMods.As(next, () => item.Remove(kills)));  // removing it is the mod's explicit choice
    }

    /// <summary>What Kiln 33.x makes of a saved generation: it reads the members of a record it knows and writes those again. The
    /// record's "carried" list is new in 1.0.0, so it is gone; everything in "keys" is kept, of any mod and any name.</summary>
    private void SaveAsAnOlderKiln(uint revision, string scope, Action<JsonObject>? change = null)
    {
        Written();
        var file = Directory.EnumerateFiles(Path.Combine(_h.Root, "manifests"), $"{revision:D10}*.json").Single();
        var manifest = JsonNode.Parse(File.ReadAllText(file))!;
        var doc = _h.Bundle(revision, scope)!;
        foreach (var holder in doc["holders"]!.AsArray())
            foreach (var record in holder!["records"]!.AsArray())
            {
                record!.AsObject().Remove("carried");
                change?.Invoke(record.AsObject());
            }
        var bytes = System.Text.Encoding.UTF8.GetBytes(doc.ToJsonString());
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        Directory.CreateDirectory(Path.GetDirectoryName(Store.BlobPath(sha))!);
        File.WriteAllBytes(Store.BlobPath(sha), bytes);
        var entry = manifest["bundles"]![scope]!.AsObject();
        entry["sha256"] = sha;
        if (entry.ContainsKey("bytes")) entry["bytes"] = bytes.Length;
        if (entry.ContainsKey("size")) entry["size"] = bytes.Length;
        File.WriteAllText(file, manifest.ToJsonString());
    }

    [Fact]
    public void ACarriedValueIsStillCarriedAfterAnOlderKilnSavedTheWorld()
    {
        InstanceData.CarriedOpen = true;
        var travels = DeclareCarried();
        var w = _h.World;
        var item = w.Give(w.Chest(ChestTemplate, A), 1, Rec.Of(Rec.Sword));
        _h.Tag(item, 5);
        _h.Get(item, travels).Count = 8;
        _h.Save(1);
        SaveAsAnOlderKiln(1, InstanceStore.WorldPrefix + "sword-mod");

        _h.Restart(1, FakeInstanceWorld.Load(w.SaveGame()));
        w = _h.World;
        item = w.At(w.HolderAt(ChestTemplate, A), 1);
        Assert.Equal(8, _h.Get(item, travels).Count);
        Assert.Equal(5, _h.Count(item));
        var values = Store.Instances.LiveOf(item)!.Values.ByMod["sword-mod"];
        Assert.Equal(["kills", "travels"], values.Keys);  // what tells the two apart is no value of the mod
        Assert.Equal((false, true), (values["kills"].Carried, values["travels"].Carried));

        _h.Save(2);
        var record = _h.Bundle(2, InstanceStore.WorldPrefix + "sword-mod")!["holders"]![0]!["records"]![0]!;
        Assert.Equal(["travels"], record["carried"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public void AValueTheModMadeOrdinaryAgainStaysSoAfterAnOlderKilnSavedTheWorld()
    {
        InstanceData.CarriedOpen = true;
        var travels = DeclareCarried();
        var w = _h.World;
        _h.Get(w.Give(w.Chest(ChestTemplate, A), 1, Rec.Of(Rec.Sword)), travels).Count = 8;
        _h.Save(1);
        SaveAsAnOlderKiln(1, InstanceStore.WorldPrefix + "sword-mod");

        _h.Restart(1, FakeInstanceWorld.Load(w.SaveGame()));
        w = _h.World;
        var item = w.At(w.HolderAt(ChestTemplate, A), 1);
        TestMods.Retire(_h.Mod);
        var next = TestMods.Create("sword-mod");  // an update of the mod keeps "travels" with the world
        var stays = TestMods.As(next, () => InstanceData.Key<Kills>("travels"));
        Assert.True(TestMods.As(next, () => item.Remove(stays)));
        TestMods.As(next, () => item.Set(stays, new Kills { Count = 3 }));
        _h.Save(2);
        var record = _h.Bundle(2, InstanceStore.WorldPrefix + "sword-mod")!["holders"]![0]!["records"]![0]!;
        Assert.Equal(["travels"], record["keys"]!.AsObject().Select(k => k.Key));  // the mark went with the value it was for
        SaveAsAnOlderKiln(2, InstanceStore.WorldPrefix + "sword-mod");

        _h.Restart(2, FakeInstanceWorld.Load(w.SaveGame()));
        w = _h.World;
        var value = Store.Instances.LiveOf(w.At(w.HolderAt(ChestTemplate, A), 1))!.Values.ByMod["sword-mod"]["travels"];
        Assert.False(value.Carried);
        Assert.Contains("3", value.Json);
    }

    [Fact]
    public void ANameThatKilnUsesItselfIsNoKeyOfAMod() =>
        Assert.Throws<ArgumentException>(() => TestMods.As(_h.Mod, () => InstanceData.Key<Kills>(InstanceStore.CarriedMark + "travels")));

    [Fact]
    public void AnItemWhoseValuesAnOlderKilnRemovedHasNothingLeft()
    {
        InstanceData.CarriedOpen = true;
        var travels = DeclareCarried();
        var w = _h.World;
        var item = w.Give(w.Chest(ChestTemplate, A), 1, Rec.Of(Rec.Sword));
        _h.Get(item, travels).Count = 8;
        _h.Save(1);
        SaveAsAnOlderKiln(1, InstanceStore.WorldPrefix + "sword-mod", r => r["keys"]!.AsObject().Remove("travels"));  // by a mod that ran there

        _h.Restart(1, FakeInstanceWorld.Load(w.SaveGame()));
        w = _h.World;
        item = w.At(w.HolderAt(ChestTemplate, A), 1);
        Assert.Null(Store.Instances.LiveOf(item));
        Assert.Empty(TestMods.As(_h.Mod, () => InstanceData.Parked(travels)));
        Assert.Empty(_h.Of<InstanceDataParkedEvent>());
        Assert.Empty(_h.Of<InstanceDataLostEvent>());
    }

    [Fact]
    public void BuildsJournalKeepsTheScope()
    {
        InstanceData.CarriedOpen = true;
        var travels = DeclareCarried();
        var w = _h.World;
        var chest = w.Chest(ChestTemplate, A);
        var item = w.Give(chest, 1, Rec.Of(Rec.Sword));
        _h.Get(item, travels).Count = 4;
        var data = Store.Instances.CaptureJournal(item)!;
        Assert.Contains(data.Values, v => v is { Key: "travels", Carried: true });
        w.Destroy(item);
        var again = w.Give(chest, 1, Rec.Of(Rec.Sword));
        Assert.Null(Store.Instances.RestoreJournal(data, again));
        Assert.True(Store.Instances.LiveOf(again)!.Values.ByMod["sword-mod"]["travels"].Carried);
        Assert.Equal(4, _h.Get(again, travels).Count);
    }

    [Fact]
    public void APaidChangeTakesACarriedKeyAndStillRefusesASessionOne()
    {
        // since 1.0.0 the intent keeps each key's scope (PaidChangesTests: the round trip through a crash and the load)
        var travels = DeclareCarried();
        Assert.Equal(1, new InstanceChanges().Set(travels, new Kills()).Count);
        Assert.Equal(1, new InstanceChanges().Remove(travels).Count);
        var session = TestMods.As(_h.Mod, () => Store.Instances.Declare<Kills>(_h.Mod, "now", new InstanceKeyOptions { Persist = Persist.Session }));
        Assert.Contains("Persist.Session", Assert.Throws<ArgumentException>(() => new InstanceChanges().Set(session, new Kills())).Message);
    }

    [Fact]
    public void CarriedStatusSaysWhyNothingTravels()
    {
        var none = InstanceData.CarriedStatus(EntityId.None);
        Assert.False(none.CanTravel);
        Assert.False(none.Pending);
        Assert.False(string.IsNullOrWhiteSpace(none.DisplayName));
        Assert.Equal(DisplayNameSource.Derived, none.DisplayNameSource);
        Assert.Contains("not a player", none.Reason);
        Assert.Equal((0ul, 0), (none.Revision, none.ParkedCount));
    }

    // ---------------------------------------------------------------------------------------------- the native row ----

    private static StorageNative.CarriedMap _map;
    private static StorageNative.CarriedPair[] _pairs = [];
    private static int _rc;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int Row(ulong owner, uint kind, ulong id, StorageNative.CarriedMap* map, StorageNative.CarriedPair* pairs, uint capacity)
    {
        if (_rc != StorageNative.Ok) return _rc;
        if (pairs[0].Size != (uint)sizeof(StorageNative.CarriedPair) || capacity < _pairs.Length) return StorageNative.InvalidArgument;
        *map = _map;
        for (var i = 0; i < _pairs.Length; i++) pairs[i] = _pairs[i];
        return StorageNative.Ok;
    }

    [Fact]
    public void TheNativeRowIsReadIntoACopyAndAnOlderTableHasNone()
    {
        var t = (StorageNative.Table*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(136);
        try
        {
            // no table, or a table without the row: off as a whole, and always a reason
            Assert.Null(CarriedNative.Read(null, StorageNative.CarriedJoin, 78, out var why, out var off));
            Assert.True(off);
            Assert.False(string.IsNullOrEmpty(why));
            t->Header.Size = 128;
            Assert.Null(CarriedNative.Read(t, StorageNative.CarriedJoin, 78, out why, out off));
            Assert.True(off);
            Assert.False(string.IsNullOrEmpty(why));
            Assert.Contains("older than 1.0.0", why);

            t->Header.Size = 136;
            *(delegate* unmanaged[Cdecl]<ulong, uint, ulong, StorageNative.CarriedMap*, StorageNative.CarriedPair*, uint, int>*)((byte*)t + 128) = &Row;
            var character = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-000000000001");
            _map = new StorageNative.CarriedMap
            {
                Size = 88, Kind = StorageNative.CarriedJoin, Flags = StorageNative.MapComplete, Join = 78, Witness = 0x1234, Account = 9,
                Player = 4, PairCount = 2,
            };
            fixed (byte* c = _map.Character) character.TryWriteBytes(new Span<byte>(c, 16));
            _pairs =
            [
                new StorageNative.CarriedPair { Size = 40, Place = StorageNative.PlaceWorn, Index = 2, Flags = StorageNative.PairAmbiguous, Item = 5, Entity = 601, Record = 0xaa },
                new StorageNative.CarriedPair { Size = 40, Place = StorageNative.PlaceMain, Index = 3, Item = 6, Count = 1, Entity = 801, Slot = 3, Record = 0xbb },
            ];
            _rc = StorageNative.Ok;
            var map = CarriedNative.Read(t, StorageNative.CarriedJoin, 78, out why)!;
            Assert.True(map is not null, why);
            Assert.True(map.Join && map.Complete);
            Assert.Equal((character, 0x1234ul, 78ul, 4u), (map.Character, map.Witness, map.JoinId, map.Player));
            Assert.Equal([new CarriedPair(CarriedPlace.Worn, 2, true, 5, 0, 601, 0, 0xaa), new CarriedPair(CarriedPlace.Main, 3, false, 6, 1, 801, 3, 0xbb)], map.Pairs);

            _map.Kind = StorageNative.CarriedCapture;  // an answer for another kind is no answer
            Assert.Null(CarriedNative.Read(t, StorageNative.CarriedJoin, 78, out why));
            _map.Kind = StorageNative.CarriedJoin;
            _map.Flags = StorageNative.MapRefused;
            _map.Reason = 8;
            Assert.False(CarriedNative.Read(t, StorageNative.CarriedJoin, 78, out _)!.Complete);
            _rc = StorageNative.NotFound;
            Assert.Null(CarriedNative.Read(t, StorageNative.CarriedJoin, 78, out why));
            Assert.Contains("no carried pairs", why);
        }
        finally
        {
            _rc = StorageNative.Ok;
            System.Runtime.InteropServices.NativeMemory.Free(t);
        }
    }
}
