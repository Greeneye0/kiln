// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

[Collection("instance data")]
public sealed class OwnedEntityRecordsTests : IDisposable
{
    private static readonly CharacterKey Hero = InstanceHarness.Hero;
    private static readonly CharacterKey Other = new(Hero.Account, Guid.NewGuid());
    private readonly InstanceHarness _h = new();
    private readonly FakeSavesTable _native = new(barrier: false);

    private T AsMod<T>(Func<T> body) => TestMods.As(_h.Mod, body);

    private OwnedEntityChange Create(CharacterKey owner, string name = "Ash", string payload = "{\"coat\":\"grey\"}") =>
        AsMod(() => OwnedEntityRecords.Create(owner, "sword-mod:horse", name, 1, payload, desiredPresence: true));

    private OwnedEntityRecord? Find(CharacterKey owner, Guid id) => AsMod(() => OwnedEntityRecords.Find(owner, id));

    private static OwnedEntityReceipt? Receipt(OwnedEntityChange change)
    {
        Assert.True(change.Receipt.IsCompleted);
        return change.Receipt.GetAwaiter().GetResult();
    }

    private OwnedEntityChange Delete(OwnedEntityRecord record) => AsMod(() => OwnedEntityRecords.Delete(record))!;

    public void Dispose()
    {
        _h.Dispose();
        _native.Dispose();
    }

    [Fact]
    public void A_record_never_has_a_null_or_blank_display_name()
    {
        // sweep s6: the public constructor took any name; a null or blank one becomes one made from the definition.
        var id = Guid.NewGuid();
        var unnamed = new OwnedEntityRecord(id, Hero, "sword-mod:war_horse", null!, 1, "{}", true, 1);
        Assert.Equal("War Horse", unnamed.DisplayName);
        Assert.Equal("War Horse", (unnamed with { DisplayName = " \t" }).DisplayName);
        Assert.Equal("Ash", (unnamed with { DisplayName = "Ash" }).DisplayName);
        Assert.Equal(" Ash ", new OwnedEntityRecord(id, Hero, "sword-mod:war_horse", " Ash ", 1, "{}", true, 1).DisplayName);
        Assert.False(string.IsNullOrWhiteSpace(new OwnedEntityRecord(id, Hero, "", "", 1, "{}", true, 1).DisplayName));
        Assert.Equal(unnamed, new OwnedEntityRecord(id, Hero, "sword-mod:war_horse", "", 1, "{}", true, 1));
        var (_, _, _, name, _, _, _, _) = unnamed;
        Assert.Equal("War Horse", name);
    }

    [Fact]
    public void Active_lookups_reuse_the_decoded_record_only_while_the_slot_and_session_match()
    {
        var horse = Create(Hero).Record;
        var active = new OwnedRecordStore.ActiveRecord(new(Hero, horse.Id), horse.Definition);
        OwnedEntityRecord? Read() => active.Current(InstanceHarness.Store, "sword-mod");
        var first = Read();
        Assert.NotNull(first);
        Assert.Same(first, Read());
        Assert.Null(active.Current(InstanceHarness.Store, "other-mod"));
        _h.Save(1);
        Assert.Equal(DataMatch.Exact, _h.Restart(1, new FakeInstanceWorld(), tick: false));
        var reopened = Read();
        Assert.NotNull(reopened);
        Assert.NotSame(first, reopened);
        Assert.Equal(InstanceHarness.Store.Session, reopened.Session);
        var changed = AsMod(() => OwnedEntityRecords.Update(reopened, "Storm", 2, "{}", false));
        Assert.NotNull(changed);
        Assert.Equal(changed.Record, Read());
        Delete(changed.Record);
        Assert.Null(Read());
    }

    [Fact]
    public void Character_mod_and_world_scope_survive_the_same_save()
    {
        var horse = Create(Hero);
        var other = Create(Other, "Bramble");
        Assert.Null(Find(Other, horse.Record.Id));
        Assert.Empty(TestMods.As(TestMods.Create("other-mod"), () => OwnedEntityRecords.For(Hero)));
        Assert.Throws<ArgumentException>(() => TestMods.As(TestMods.Create("other-mod"),
            () => OwnedEntityRecords.Create(Hero, "sword-mod:horse", "Ash", 1, "{}", true)));
        _h.Save(1);
        var receipt = Receipt(horse);
        Assert.NotNull(receipt);
        Assert.Equal(("instances-unit", Hero, horse.Record.Id, 1ul, 1u, 1001u, false),
            (receipt.WorldId, receipt.Owner, receipt.Id, receipt.RecordRevision, receipt.WorldRevision, receipt.WorldUnix, receipt.Deleted));
        Assert.NotEqual(horse.Record.Id, other.Record.Id);
        Assert.Equal(DataMatch.Exact, _h.Restart(1, new FakeInstanceWorld(), tick: false));
        Assert.Equivalent(horse.Record, Find(Hero, horse.Record.Id));
        Assert.Equivalent(other.Record, Find(Other, other.Record.Id));

        SavesRuntime.EndSession();
        InstanceHarness.OpenFolder(Path.Combine(_h.Root, "different-world"), "another-world");
        Assert.Empty(AsMod(() => OwnedEntityRecords.For(Hero)));
        Assert.Null(AsMod(() => OwnedEntityRecords.Delete(horse.Record)));
    }

    [Fact]
    public void Deleting_during_a_world_write_acknowledges_only_the_staged_revision()
    {
        var horse = Create(Hero);
        _h.StageOnly(1);
        var deletion = Delete(horse.Record);
        Assert.Null(Find(Hero, horse.Record.Id));
        Assert.Null(AsMod(() => OwnedEntityRecords.Delete(horse.Record)));

        InstanceHarness.Store.Commit(1, 1001, SaveReason.Request);
        InstanceHarness.Written();
        Assert.Equal(1ul, Receipt(horse)!.RecordRevision);
        Assert.False(deletion.Receipt.IsCompleted);

        _h.Save(2);
        Assert.Equal(2ul, Receipt(deletion)!.RecordRevision);
        Assert.True(Receipt(deletion)!.Deleted);
        var tombstone = _h.Bundle(2, ServiceCharacters.Scope("kiln.owned-entities", Hero))!["keys"]![horse.Record.Id.ToString("N")]!;
        Assert.True(tombstone["deleted"]!.GetValue<bool>());

        Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        Assert.Null(Find(Hero, horse.Record.Id));
        Assert.Equal(DataMatch.Exact, _h.Restart(1, new FakeInstanceWorld(), tick: false));
        Assert.Equivalent(horse.Record, Find(Hero, horse.Record.Id));
    }

    [Fact]
    public void Crashes_before_game_write_and_before_acknowledgement_choose_the_world_file()
    {
        _h.Save(1);
        var horse = Create(Hero);
        _h.StageOnly(2);
        InstanceHarness.Written();
        Assert.False(horse.Receipt.IsCompleted);
        Assert.Equal(DataMatch.Exact, _h.Restart(1, new FakeInstanceWorld(), tick: false));
        Assert.Null(Find(Hero, horse.Record.Id));
        Assert.Null(Receipt(horse));
        Assert.Equal(DataMatch.Staged, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        Assert.Equivalent(horse.Record, Find(Hero, horse.Record.Id));
    }

    [Fact]
    public void Final_snapshot_supersedes_the_save_requests_earlier_bytes()
    {
        var horse = Create(Hero);
        InstanceHarness.Store.Stage(1, SaveReason.Request, late: false);
        var deletion = Delete(horse.Record);
        Assert.False(horse.Receipt.IsCompleted);
        InstanceHarness.Store.Stage(1, SaveReason.Request, late: false, snapshot: true);
        InstanceHarness.Store.Commit(1, 1001, SaveReason.Request);
        InstanceHarness.Written();

        Assert.Null(Receipt(horse));
        Assert.True(Receipt(deletion)!.Deleted);
    }

    [Fact]
    public void An_older_sidecar_refuses_mutations_even_after_the_next_save()
    {
        var horse = Create(Hero);
        _h.Save(1);
        Assert.Equal(DataMatch.Older, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        Assert.Equivalent(horse.Record, Find(Hero, horse.Record.Id));
        Assert.Throws<InvalidOperationException>(() => Create(Hero));

        _h.Save(3);
        Assert.Equal(DataMatch.Exact, _h.Restart(3, new FakeInstanceWorld(), tick: false));
        Assert.True(InstanceHarness.Store.OwnedRecords.Unmatched);
        Assert.Throws<InvalidOperationException>(() => Create(Hero));
    }

    [Fact]
    public void An_older_fallback_can_predate_the_first_owned_record()
    {
        _h.Save(1);
        Create(Hero);
        _h.StageOnly(2);
        InstanceHarness.Written();

        Assert.Equal(DataMatch.Older, _h.Restart(3, new FakeInstanceWorld(), tick: false));
        Assert.Empty(AsMod(() => OwnedEntityRecords.For(Hero)));
        Assert.Throws<InvalidOperationException>(() => Create(Hero));

        _h.Save(4);
        Assert.Equal(DataMatch.Exact, _h.Restart(4, new FakeInstanceWorld(), tick: false));
        Assert.Throws<InvalidOperationException>(() => Create(Hero));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Hosted_switch_opens_only_the_matching_sidecar_even_without_load_events(bool load)
    {
        using var native = new FakeSavesTable(hosted: true, load: load);
        FakeSavesTable.Paths[SavesNative.PathData] = _h.Root;
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        SavesRuntime.LabCloseWorld();
        foreach (var (world, seq, rev) in new[] { (first, 10ul, 1u), (second, 20ul, 1u), (first, 30ul, 2u) })
        {
            Assert.Null(InstanceHarness.Store.WorldId);
            Assert.False(SavesRuntime.WorldDataReady);
            if (load) Dispatch(SavesNative.EvLoaded, seq - 1, rev - 1, world, unix: rev > 1 ? 1001u : 0);
            Dispatch(SavesNative.EvSaving, seq, rev, world);
            Assert.Equal(world.ToString(), InstanceHarness.Store.WorldId);
            Assert.True(SavesRuntime.WorldDataReady);
            var bundle = InstanceHarness.Store.GetBundleRaw("world/unit", "unit");
            if (rev == 1) Assert.Empty(bundle.Keys);
            else Assert.Equal("10", bundle.Keys["seq"].Json);
            bundle.Keys["seq"] = new WorldStore.Slot { Json = seq.ToString() };
            Dispatch(SavesNative.EvSnapshot, seq + 1, rev, world, saveSeq: seq);
            Dispatch(SavesNative.EvWritten, seq + 2, rev, world, saveSeq: seq, unix: 1000 + rev);
            SavesRuntime.LabCloseWorld();
        }
    }

    [Fact]
    public void A_late_hosted_pump_opens_the_previous_revision_if_the_load_event_was_missed()
    {
        using var native = new FakeSavesTable(hosted: true);
        FakeSavesTable.Paths[SavesNative.PathData] = _h.Root;
        var world = Guid.NewGuid();
        SavesRuntime.LabCloseWorld();
        Dispatch(SavesNative.EvLoaded, 9, 0, world);
        Dispatch(SavesNative.EvSaving, 10, 1, world);
        InstanceHarness.Store.GetBundleRaw("world/unit", "unit").Keys["seq"] = new WorldStore.Slot { Json = "10" };
        Dispatch(SavesNative.EvSnapshot, 11, 1, world, saveSeq: 10);
        Dispatch(SavesNative.EvWritten, 12, 1, world, saveSeq: 10, unix: 1001);
        SavesRuntime.LabCloseWorld();
        // SetPump starts after the most recent event, including LOADED.
        Dispatch(SavesNative.EvSaving, 20, 2, world);
        Assert.Equal("10", InstanceHarness.Store.FindBundle("world/unit")?.Keys["seq"].Json);
        Assert.True(SavesRuntime.WorldDataReady);
        Dispatch(SavesNative.EvWritten, 21, 2, world, saveSeq: 20, unix: 1002);
        SavesRuntime.LabCloseWorld();
        Dispatch(SavesNative.EvLoaded, 30, 2, world, unix: 1002);
        Assert.Equal("10", InstanceHarness.Store.FindBundle("world/unit")?.Keys["seq"].Json);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALateHostedIdentityUsesTheMatchingWorldFileDate(bool unidentifiedLoad)
    {
        using var native = new FakeSavesTable(hosted: true);
        FakeSavesTable.Paths[SavesNative.PathData] = _h.Root;
        var world = Guid.NewGuid();
        var file = Path.Combine(_h.Root, "savegame", "world0.ksd");
        FakeSavesTable.Paths[SavesNative.PathWorldFile] = file;
        FakeSavesTable.WriteWorldHeader(file, world, 1, 1001);
        SavesRuntime.LabCloseWorld();
        Dispatch(SavesNative.EvLoaded, 9, 0, world);
        var key = InstanceHarness.Store.GetBundleRaw("world/unit", "unit").Keys["seq"] = new WorldStore.Slot { Json = "10" };
        _h.Save(1);
        key.Json = "20";
        _h.StageOnly(1);
        InstanceHarness.Store.Commit(1, 900, SaveReason.Request);
        InstanceHarness.Written();
        SavesRuntime.LabCloseWorld();
        if (unidentifiedLoad) Dispatch(SavesNative.EvLoaded, 19, 1, Guid.Empty);
        Assert.False(SavesRuntime.WorldDataReady);
        Dispatch(SavesNative.EvSaving, 20, 2, world);
        Assert.Equal("10", InstanceHarness.Store.FindBundle("world/unit")?.Keys["seq"].Json);
        Assert.True(SavesRuntime.WorldDataReady);
    }

    [Theory]
    [InlineData(10ul)]
    [InlineData(0ul)]
    public void A_delayed_write_from_a_previous_visit_cannot_replace_the_reopened_world(ulong oldSeq)
    {
        using var native = new FakeSavesTable(hosted: true);
        FakeSavesTable.Paths[SavesNative.PathData] = _h.Root;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        SavesRuntime.LabCloseWorld();
        Dispatch(SavesNative.EvLoaded, 9, 0, a);
        Dispatch(SavesNative.EvSaving, 10, 1, a);
        SavesRuntime.LabCloseWorld();
        Dispatch(SavesNative.EvLoaded, 15, 0, b);
        SavesRuntime.LabCloseWorld();
        Dispatch(SavesNative.EvLoaded, 19, 0, a);
        Dispatch(SavesNative.EvWritten, 20, 1, a, saveSeq: oldSeq, unix: 1001);
        InstanceHarness.Written();
        Assert.False(File.Exists(WorldStore.CommittedPath(InstanceHarness.Store.Root!, 1, 1001)));
        Assert.Equal(0u, InstanceHarness.Store.Generation);
    }

    [Fact]
    public void Receipt_requires_the_matching_game_save_and_world()
    {
        var world = Guid.NewGuid();
        InstanceHarness.OpenFolder(_h.Root, world.ToString());
        var horse = Create(Hero);

        Dispatch(SavesNative.EvSaving, 10, 1, world);
        Dispatch(SavesNative.EvWritten, 11, 1, world, saveSeq: 9, unix: 1001);
        Assert.False(horse.Receipt.IsCompleted);
        InstanceHarness.Written();
        Assert.False(File.Exists(WorldStore.CommittedPath(_h.Root, 1, 1001)));
        Assert.True(File.Exists(WorldStore.PendingPath(_h.Root, 1)));

        Dispatch(SavesNative.EvSaving, 20, 2, world);
        Dispatch(SavesNative.EvWritten, 21, 2, Guid.NewGuid(), saveSeq: 20, unix: 1002);
        Assert.False(horse.Receipt.IsCompleted);
        InstanceHarness.Written();
        Assert.False(File.Exists(WorldStore.CommittedPath(_h.Root, 2, 1002)));
        Assert.True(File.Exists(WorldStore.PendingPath(_h.Root, 2)));

        Dispatch(SavesNative.EvSaving, 30, 3, world);
        Dispatch(SavesNative.EvWritten, 31, 3, world, saveSeq: 30, unix: 1003);
        Assert.Equal(3u, Receipt(horse)!.WorldRevision);
    }

    [Fact]
    public void A_foreign_header_cannot_confirm_or_discard_the_staged_records()
    {
        var world = Guid.NewGuid();
        InstanceHarness.OpenFolder(_h.Root, world.ToString());
        var file = Path.Combine(_h.Root, "world0.ksd");
        FakeSavesTable.Paths[SavesNative.PathWorldFile] = file;
        var horse = Create(Hero);

        Dispatch(SavesNative.EvSaving, 10, 1, world);
        FakeSavesTable.WriteWorldHeader(file, Guid.NewGuid(), 1, 1501);
        Dispatch(SavesNative.EvWritten, 11, 1, world, saveSeq: 10);
        Assert.False(horse.Receipt.IsCompleted);
        Assert.False(File.Exists(WorldStore.CommittedPath(_h.Root, 1, 1501)));
        Assert.True(File.Exists(WorldStore.PendingPath(_h.Root, 1)));

        Dispatch(SavesNative.EvSaving, 20, 2, world);
        FakeSavesTable.WriteWorldHeader(file, world, 2, 1002);
        Dispatch(SavesNative.EvWritten, 21, 2, world, saveSeq: 20);
        Assert.Equal(1002u, Receipt(horse)!.WorldUnix);
    }

    private static unsafe void Dispatch(uint kind, ulong seq, uint revision, Guid world, ulong saveSeq = 0, uint unix = 0)
    {
        var ev = new SavesNative.Event
        {
            Kind = kind, Seq = seq, Revision = revision, SaveSeq = saveSeq, WorldUnix = unix,
            Reason = (uint)SaveReason.Request, Flags = SavesNative.FlagHasGuid,
        };
        Assert.True(world.TryWriteBytes(new Span<byte>(ev.Guid, 16)));
        typeof(SavesRuntime).GetMethod("Dispatch", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [ev]);
    }

    [Fact]
    public void A_damaged_staged_blob_cannot_get_an_owned_receipt()
    {
        var change = Create(Hero);
        _h.StageOnly(1);
        InstanceHarness.Written();
        var store = InstanceHarness.Store;
        var pending = WorldStore.PendingPath(_h.Root, 1);
        var blob = Assert.Single(store.BlobsOf(pending));
        File.WriteAllBytes(blob, new byte[new FileInfo(blob).Length]);
        store.Commit(1, 1001, SaveReason.Request);
        InstanceHarness.Written();
        Assert.False(change.Receipt.IsCompleted);
        Assert.True(File.Exists(pending));
        _h.Save(2);
        Assert.Equal(2u, Receipt(change)!.WorldRevision);
        Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        Assert.NotNull(Find(Hero, change.Record.Id));
    }

    [Fact]
    public void A_failed_confirmation_never_acknowledges_and_the_next_real_save_can_retry()
    {
        var horse = Create(Hero);
        _h.StageOnly(1);
        WorldStore.IoHook = op =>
        {
            if (op == "rename") throw new IOException("test confirmation failure");
        };
        try { InstanceHarness.Store.Commit(1, 1001, SaveReason.Request); }
        finally { WorldStore.IoHook = null; }

        Assert.False(horse.Receipt.IsCompleted);
        _h.Save(2);
        Assert.Equal(2u, Receipt(horse)!.WorldRevision);
    }

    [Fact]
    public void Opaque_newer_records_and_the_existing_pet_document_survive_other_changes()
    {
        const string pet = "{\"schema\":1,\"pets\":[{\"id\":\"11111111111111111111111111111111\",\"definition\":\"sword-mod:cat\",\"life\":1}]}";
        const string future = "{\"schema\":2,\"definition\":\"sword-mod:horse\",\"displayName\":\"Ash\",\"future\":{\"x\":[7,true]}}";
        var id = Guid.NewGuid();
        var scope = ServiceCharacters.Scope("kiln.owned-entities", Hero);
        ServiceCharacters.Set("kiln.pets", Hero, pet);
        InstanceHarness.Store.GetBundleRaw(scope, "kiln:owned-entities").Keys[id.ToString("N")] = new WorldStore.Slot { Json = future };
        _h.Save(1);
        Assert.Equal(DataMatch.Exact, _h.Restart(1, new FakeInstanceWorld(), tick: false));

        var horse = Create(Hero);
        Assert.Null(Find(Hero, id));
        Assert.Equal(horse.Record, Assert.Single(AsMod(() => OwnedEntityRecords.For(Hero))));
        _h.Save(2);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(future), _h.Bundle(2, scope)!["keys"]![id.ToString("N")]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(pet), _h.Bundle(2, ServiceCharacters.Scope("kiln.pets", Hero))!["keys"]!["record"]));
    }

    [Fact]
    public void A_saved_utf8_payload_at_the_limit_is_readable_after_two_restarts()
    {
        var payload = "\"" + new string('é', 4095) + "\"";
        var change = Create(Hero, payload: payload);
        for (uint gen = 1; gen <= 2; ++gen)
        {
            _h.Save(gen);
            Assert.NotNull(Receipt(change));
            Assert.Equal(DataMatch.Exact, _h.Restart(gen, new FakeInstanceWorld(), tick: false));
            Assert.Equal(payload, Find(Hero, change.Record.Id)?.PayloadJson);
        }
    }

    [Fact]
    public void A_duplicate_payload_property_cannot_invalidate_the_entire_world_save()
    {
        Assert.Throws<ArgumentException>(() => Create(Hero, payload: """{"data":{"k":1,"k":2}}"""));
    }

    [Fact]
    public void Only_valid_payloads_and_current_revisions_update_records()
    {
        Assert.Throws<ArgumentException>(() => Create(Hero, "  "));
        Assert.Throws<ArgumentException>(() => Create(Hero, payload: "\""+ new string('é', 4096) + "\""));
        Assert.Throws<ArgumentException>(() => Create(Hero, payload: "{oops}"));

        var horse = Create(Hero, "  Ash  ");
        var changed = AsMod(() => OwnedEntityRecords.Update(horse.Record, "Storm", 2, "{}", false));
        Assert.NotNull(changed);
        Assert.Equal("Ash", horse.Record.DisplayName);
        Assert.Equal("Storm", changed.Record.DisplayName);
        Assert.False(changed.Record.DesiredPresence);
        Assert.Null(Receipt(horse));
        Assert.Null(AsMod(() => OwnedEntityRecords.Update(horse.Record, "Older", 2, "{}", false)));
        Assert.Null(AsMod(() => OwnedEntityRecords.Update(changed.Record, "Older", 1, "{}", false)));
    }
}
