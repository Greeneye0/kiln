// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

[Collection("instance data")]
public sealed partial class PlayerStorageStoreTests
{
    private sealed class Persist : IPlayerStoragePersistence
    {
        public JsonObject? Restored, Parked;
        public bool ExtraPages;
        public string JoinWitness = "join";
        public CharacterKey? InSlot;
        public Func<EntityId, CharacterKey?>? Who;  // per entity; null: InSlot for every entity
        public CharacterKey? CharacterOf(EntityId player) => Who is { } who ? who(player) : InSlot;
        public bool ExtraMainPages(EntityId player) => ExtraPages;
        public StorageFreeze? Frozen = new("saved", PlayerStorageDocumentTests.Storages(1));
        public Dictionary<string, int> Definitions = new() { ["mod:bag"] = 8 };
        public readonly List<StorageInstanceHolder> Parts = [];
        public IReadOnlyList<StorageInstanceHolder> InstanceHolders(EntityId player) => Parts;
        public IReadOnlyDictionary<string, int> Registrations => Definitions;
        public StorageFreeze? Freeze(CharacterKey character, EntityId player, uint generation) => Frozen;
        public string? WitnessOf(EntityId player) => JoinWitness;
        public void Restore(EntityId player, JsonObject storages, bool paired, string source, long revision) => Restored = (JsonObject)storages.DeepClone();
        public void Park(EntityId player, JsonObject parked) => Parked = (JsonObject)parked.DeepClone();
    }

    private static JsonObject EmptyBag()
    {
        var bags = PlayerStorageDocumentTests.Storages();
        bags["mod:bag"]!["records"] = new JsonArray();
        bags["mod:bag"]!["refs"] = new JsonObject();
        return bags;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptyFallback_cannot_displace_the_destination_or_promote_stale_client_history(bool paired)
    {
        using var h = new InstanceHarness();
        var store = InstanceHarness.Store.Storage;
        var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
        var player = new EntityId(1);
        var solo = PlayerStorageDocumentTests.Doc("old", 4973);
        var failed = new JsonArray(new JsonObject
        {
            ["storage"] = "mod:bag", ["record"] = PlayerStorageDocumentTests.Record()["b64"]!.DeepClone(),
            ["reason"] = "native: item rebuild failed",
        });
        InstanceHarness.Store.GetBundleRaw(PlayerStorageStore.Scope(character), PlayerStorageStore.Mod)
            .Keys[PlayerStorageStore.Key] = new WorldStore.Slot { Json = solo.Write(32) };
        var persist = new Persist { Frozen = new("first", EmptyBag(), new(), failed) };
        store.Native = persist;
        try
        {
            var arrival = paired ? "old" : "outside";
            Assert.Equal(paired, store.Join(character, player, arrival, null, true, local: true)!.Paired);
            h.Save(1);
            persist.Frozen = new("second", EmptyBag(), new(), failed);
            h.Save(2);
            var offer = PlayerStorageDocument.Read(store.Carried(character)!, character.Id);
            // A previously valid but unrelated client history must never become the fallback.
            offer.KeepAsHistory(PlayerStorageDocumentTests.Doc("elsewhere", 4972, 7));
            var dedicated = PlayerStorageDocumentTests.Doc("dedicated", 30, 4);
            foreach (var witness in new[] { "first", "second", "unmatched" })
            {
                var chosen = PlayerStorageDocument.Choose(witness, dedicated, offer)!;
                Assert.Equal("server", chosen.Source);
                Assert.False(chosen.Paired);
                Assert.Equal(30, chosen.Revision);
            }
            Assert.True(offer.Data["current"]!["emptyFallback"]!.GetValue<bool>());
            Assert.Empty(PlayerStorageDocument.Choose("second", null, offer)!.Pair["storages"]!["mod:bag"]!["records"]!.AsArray());
            Assert.Null(PlayerStorageDocument.Choose("second", null, offer, trustClient: false));
            // Even a failed server save is no authority to import an older unpaired client copy.
            Assert.Equal("server", PlayerStorageDocument.Choose("unmatched", offer, dedicated)!.Source);
            Assert.Equal("client", PlayerStorageDocument.Choose("second", offer, PlayerStorageDocumentTests.Doc("second", 30))!.Source);

            // Native still reports the old failure after a later successful equip and deliberate unequip.
            persist.Frozen = new("equipped", PlayerStorageDocumentTests.Storages(), new(), failed);
            h.Save(3);
            persist.Frozen = new("unequipped", EmptyBag(), new(), failed);
            h.Save(4);
            var removed = PlayerStorageDocument.Read(store.Carried(character)!, character.Id);
            Assert.False(PlayerStorageDocument.Choose("unequipped", dedicated, removed)!.EmptyFallback);
            Assert.Equal("client", PlayerStorageDocument.Choose("unequipped", dedicated, removed)!.Source);
        }
        finally { store.Native = null; }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void A_failed_pair_cannot_revive_an_equipped_history_after_a_real_unequip(bool failureOnServer, bool otherStack)
    {
        using var h = new InstanceHarness();
        var store = InstanceHarness.Store.Storage;
        var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
        var player = new EntityId(1);
        var removed = PlayerStorageDocumentTests.Doc("same-again", 7);
        var latest = EmptyBag();
        if (otherStack) latest["other:bag"] = PlayerStorageDocumentTests.Bag(2);
        removed.Capture("removed", 4, latest, new());
        var failed = PlayerStorageDocumentTests.Doc("other", 15);
        failed.Capture("same-again", 5, EmptyBag(), new(), emptyFallback: true);
        var (server, client) = failureOnServer ? (failed, removed) : (removed, failed);
        InstanceHarness.Store.GetBundleRaw(PlayerStorageStore.Scope(character), PlayerStorageStore.Mod)
            .Keys[PlayerStorageStore.Key] = new WorldStore.Slot { Json = server.Write(32) };
        var persist = new Persist();
        store.Native = persist;
        try
        {
            // A different world's failed capture has the old inventory fingerprint. The newer removal
            // is still the latest good state. The failure must not promote the losing side's history.
            var choice = store.Join(character, player, "same-again", client.Write(8), true)!;
            Assert.Empty(persist.Restored!["mod:bag"]!["records"]!.AsArray());
            Assert.Equal(otherStack && !failureOnServer, persist.Parked!.ContainsKey("other:bag"));
            persist.Frozen = new("next", persist.Restored, persist.Parked);
            Assert.Equal("server", choice.Source);
            Assert.Equal(failureOnServer, choice.Paired);
            h.Save(1);
            var carried = PlayerStorageDocument.Read(store.Carried(character)!, character.Id);
            Assert.Empty(PlayerStorageDocument.Choose("next", server, carried)!.Pair["storages"]!["mod:bag"]!["records"]!.AsArray());
        }
        finally { store.Native = null; }
    }

    [Theory]
    [InlineData(4974, "client")]
    [InlineData(4973, "server")]
    [InlineData(4972, "server")]
    public void UnpairedEmpty_server_against_nonempty_offer_keeps_revision_order(long revision, string winner)
    {
        using var h = new InstanceHarness();
        var store = InstanceHarness.Store.Storage;
        var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
        var player = new EntityId(1);
        var empty = PlayerStorageDocumentTests.Doc("solo", 4973);
        empty.Data["current"]!["storages"] = EmptyBag();
        var client = PlayerStorageDocumentTests.Doc("dedicated", revision);
        InstanceHarness.Store.GetBundleRaw(PlayerStorageStore.Scope(character), PlayerStorageStore.Mod)
            .Keys[PlayerStorageStore.Key] = new WorldStore.Slot { Json = empty.Write(32) };
        var persist = new Persist();
        store.Native = persist;
        try
        {
            var chosen = store.Join(character, player, "unmatched", client.Write(8), true, local: true)!;
            Assert.False(chosen.Paired);
            Assert.Equal(winner, chosen.Source);
            var rows = persist.Restored!["mod:bag"]!["records"]!.AsArray();
            Assert.Equal(winner == "server" ? 0 : 1, rows.Count);
            persist.Frozen = new("back", persist.Restored, new());
            h.Save(1);
            var carried = PlayerStorageDocument.Read(store.Carried(character)!, character.Id);
            var back = PlayerStorageDocument.Choose("back", client, carried)!;
            Assert.True(back.Paired);
            Assert.Equal("client", back.Source);
            Assert.Equal(rows.Count, back.Pair["storages"]!["mod:bag"]!["records"]!.AsArray().Count);
        }
        finally { store.Native = null; }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RealUnequip_wins_after_a_paired_or_unpaired_restore_even_with_old_quarantine(bool paired)
    {
        using var h = new InstanceHarness();
        var store = InstanceHarness.Store.Storage;
        var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
        var equipped = PlayerStorageDocumentTests.Doc("equipped", 7);
        equipped.Data["quarantine"]!.AsArray().Add(new JsonObject { ["storage"] = "mod:bag", ["reason"] = "native: unknown item" });
        InstanceHarness.Store.GetBundleRaw(PlayerStorageStore.Scope(character), PlayerStorageStore.Mod)
            .Keys[PlayerStorageStore.Key] = new WorldStore.Slot { Json = equipped.Write(32) };
        var persist = new Persist { Frozen = new("unequipped", EmptyBag(), new()) };
        store.Native = persist;
        try
        {
            Assert.Equal(paired, store.Join(character, new EntityId(1), paired ? "equipped" : "other", null, true, local: true)!.Paired);
            Assert.Single(persist.Restored!["mod:bag"]!["records"]!.AsArray());
            h.Save(1);
            var offer = PlayerStorageDocument.Read(store.Carried(character)!, character.Id);
            var chosen = PlayerStorageDocument.Choose("unequipped", equipped, offer)!;
            Assert.True(chosen.Paired);
            Assert.Equal("client", chosen.Source);
            Assert.Empty(chosen.Pair["storages"]!["mod:bag"]!["records"]!.AsArray());
            Assert.Empty(chosen.Pair["parked"]!.AsObject());
        }
        finally { store.Native = null; }
    }

    [Fact]
    public void Staged_generation_survives_failure_and_only_written_generation_is_carried()
    {
        using var h = new InstanceHarness();
        var persist = new Persist();
        var store = InstanceHarness.Store.Storage;
        store.Native = persist;
        try
        {
            var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            store.Join(character, new EntityId(1), "join", PlayerStorageDocumentTests.Doc("join", 5).Write(8), true);
            h.StageOnly(1);
            InstanceHarness.Written();
            Assert.NotNull(h.Bundle(1, PlayerStorageStore.Prefix + character.Text));
            Assert.Null(store.Carried(character));
            // No world-written event: pending manifest stays, nothing is published.
            Assert.True(File.Exists(WorldStore.PendingPath(h.Root, 1)));
            InstanceHarness.Store.Commit(1, 1001, SaveReason.Request);
            InstanceHarness.Written();
            Assert.NotNull(store.Carried(character));
            Assert.Equal(DataMatch.Exact, InstanceHarness.Store.Match);
        }
        finally { store.Native = null; }
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    public void Pending_pair_is_candidate_after_crash_before_or_after_world_write(uint worldRevision)
    {
        using var h = new InstanceHarness();
        var store = InstanceHarness.Store.Storage;
        store.Native = new Persist();
        try
        {
            var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            store.Join(character, new EntityId(1), "join", PlayerStorageDocumentTests.Doc("join", 1).Write(8), true);
            h.StageOnly(1);
            InstanceHarness.Written();
            h.Restart(worldRevision, new FakeInstanceWorld(), unix: worldRevision == 0 ? 0u : 1001u, tick: false);
            var chosen = store.Join(character, new EntityId(1), "saved", null, true);
            Assert.NotNull(chosen);
            Assert.True(chosen.Paired);
            Assert.Equal("saved", chosen.Pair["witness"]!.GetValue<string>());
        }
        finally { store.Native = null; }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Pending_pair_read_failure_defers_join_instead_of_starting_empty(int failAt)
    {
        using var h = new InstanceHarness();
        var store = InstanceHarness.Store.Storage;
        var persist = new Persist();
        store.Native = persist;
        var hook = WorldStore.IoHook;
        try
        {
            var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            var player = new EntityId(1);
            store.Join(character, player, "join", PlayerStorageDocumentTests.Doc("join", 1).Write(8), true);
            h.StageOnly(1);
            InstanceHarness.Written();
            h.Restart(0, new FakeInstanceWorld(), unix: 0, tick: false);
            persist.Restored = null;
            var reads = 0;
            WorldStore.IoHook = op =>
            {
                if (op == "list" && failAt == 0) throw new IOException("listing busy");
                if (op != "read" || ++reads != failAt) return;
                if (failAt == 1) throw new UnauthorizedAccessException("manifest busy");
                throw new IOException("blob busy");
            };
            Assert.Throws<StorageRestoreDeferredException>(() => store.Join(character, player, "saved", null, true));
            Assert.Null(persist.Restored);
            WorldStore.IoHook = hook;
            Assert.True(store.Join(character, player, "saved", null, true)!.Paired);
            Assert.NotEmpty(persist.Restored!["mod:bag"]!["records"]!.AsArray());
        }
        finally
        {
            WorldStore.IoHook = hook;
            store.Native = null;
        }
    }

    [Fact]
    public void A_join_while_the_world_load_is_deferred_waits_and_restores_once_after_the_retry()
    {
        using var h = new InstanceHarness();
        var store = InstanceHarness.Store.Storage;
        var persist = new Persist();
        store.Native = persist;
        var hook = WorldStore.IoHook;
        try
        {
            var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            var player = new EntityId(1);
            store.Join(character, player, "join", PlayerStorageDocumentTests.Doc("join", 1).Write(8), true);
            h.Save(1);
            WorldStore.IoHook = op =>
            {
                if (op == "list") throw new IOException("listing busy");
            };
            h.Restart(1, new FakeInstanceWorld(), tick: false);
            Assert.True(InstanceHarness.Store.LoadDeferred);
            persist.Restored = null;
            // CharacterSync marks the session joined after any answer but this one: it must wait for the data.
            Assert.Throws<StorageRestoreDeferredException>(() => store.Join(character, player, "saved", null, false));
            Assert.Null(persist.Restored);
            WorldStore.IoHook = hook;
            Assert.True(InstanceHarness.Store.RetryLoad());
            Assert.True(store.Join(character, player, "saved", null, false)!.Paired);
            Assert.NotEmpty(persist.Restored!["mod:bag"]!["records"]!.AsArray());
        }
        finally
        {
            WorldStore.IoHook = hook;
            store.Native = null;
        }
    }

    [Fact]
    public void Two_saves_first_failed_never_publish_the_wrong_capture()
    {
        using var h = new InstanceHarness();
        var persist = new Persist();
        var store = InstanceHarness.Store.Storage;
        store.Native = persist;
        try
        {
            var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            store.Join(character, new EntityId(1), "join", PlayerStorageDocumentTests.Doc("join", 1).Write(8), true);
            h.StageOnly(1);
            Assert.Null(store.Carried(character));
            persist.Frozen = new("second", PlayerStorageDocumentTests.Storages(2));
            h.Save(2);
            Assert.Equal("second", JsonNode.Parse(store.Carried(character)!)!["current"]!["witness"]!.GetValue<string>());
            var document = PlayerStorageDocument.Read(store.Carried(character)!, character.Id);
            Assert.True(PlayerStorageDocument.Choose("saved", document, null)!.Paired);
        }
        finally { store.Native = null; }
    }

    [Fact]
    public void Last_committed_pair_stays_a_candidate_when_failed_stages_outlive_history_depth()
    {
        using var h = new InstanceHarness();
        var store = InstanceHarness.Store.Storage;
        var persist = new Persist();
        store.Native = persist;
        try
        {
            var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            store.Join(character, new EntityId(1), "join", PlayerStorageDocumentTests.Doc("join", 1).Write(8), true);
            h.Save(1); // last published character and last committed world
            for (var i = 0; i < 34; i++)
            {
                persist.Frozen = new("failed-" + i, PlayerStorageDocumentTests.Storages(i % 8));
                h.StageOnly(2); // repeated failed writes keep the same target world revision
            }
            InstanceHarness.Written();
            var failedRevision = store.Read(character)!.Revision;
            var choice = store.Join(character, new EntityId(1), "saved", null, true)!;
            Assert.True(choice.Paired);
            Assert.Equal("saved", choice.Pair["witness"]!.GetValue<string>());
            persist.Frozen = new("recovered", PlayerStorageDocumentTests.Storages(4));
            h.Save(2);
            Assert.True(store.Read(character)!.Revision > failedRevision);
            var fields = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var pinned = (System.Collections.IDictionary)typeof(PlayerStorageStore).GetField("_committedServer", fields)!.GetValue(store)!;
            var waiting = (System.Collections.IDictionary)typeof(PlayerStorageStore).GetField("_pendingServer", fields)!.GetValue(store)!;
            Assert.Equal(1, pinned.Count);
            Assert.Equal("recovered", JsonNode.Parse((string)pinned[character]!)!["current"]!["witness"]!.GetValue<string>());
            Assert.Equal(0, waiting.Count);
        }
        finally { store.Native = null; }
    }

    [Fact]
    public void Waiting_save_and_leave_cannot_turn_missing_capture_into_empty_storage()
    {
        using var h = new InstanceHarness();
        var persist = new Persist { Frozen = null };
        var store = InstanceHarness.Store.Storage;
        store.Native = persist;
        try
        {
            var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            var old = PlayerStorageDocumentTests.Doc("old", 1).Write(32);
            InstanceHarness.Store.GetBundleRaw(PlayerStorageStore.Prefix + character.Text, "kiln-items").Keys["storage"] = new WorldStore.Slot { Json = old };
            h.StageOnly(1); // no offer/decision yet
            InstanceHarness.Store.Commit(1, 1001, SaveReason.PlayerLeft);
            InstanceHarness.Written();
            Assert.Equal(old, InstanceHarness.Store.FindBundle(PlayerStorageStore.Prefix + character.Text)!.Keys["storage"].Json);
            Assert.Null(store.Carried(character));
        }
        finally { store.Native = null; }
    }

    [Fact]
    public void Instance_bands_keep_registration_order_and_temporary_return_holders_distinct()
    {
        using var h = new InstanceHarness();
        var store = InstanceHarness.Store.Storage;
        var persist = new Persist();
        persist.Parts.Add(new("mod:bag", new EntityId(2000)));
        persist.Parts.Add(new("mod:bag", new EntityId(2001), true));
        store.Native = persist;
        try
        {
            var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            store.Join(character, new EntityId(1), "join", PlayerStorageDocumentTests.Doc("join", 1).Write(8), true);
            var live = store.NormalizeInstance(new(new EntityId(2000), 3));
            var temporary = store.NormalizeInstance(new(new EntityId(2001), 3));
            Assert.Equal(1027, live.FlatSlot);
            Assert.Equal(1091, temporary.FlatSlot);
            Assert.Equal(3, store.InstanceParts(new EntityId(1)).Count);
            persist.Definitions["aaa:bag"] = 8;
            persist.Parts.Add(new("aaa:bag", new EntityId(2002)));
            h.Save(1);
            Assert.Equal(live, store.NormalizeInstance(new(new EntityId(2000), 3)));
            Assert.NotEqual(live.FlatSlot, store.NormalizeInstance(new(new EntityId(2002), 3)).FlatSlot);
            persist.Parts.Clear(); // delayed destruction notices still need the old logical owner and slot
            Assert.Equal(temporary, store.NormalizeInstance(new(new EntityId(2001), 3)));
            Assert.DoesNotContain("instanceBands", store.Carried(character)!);
        }
        finally { store.Native = null; }
    }

    [Fact]
    public void Larger_server_cap_can_keep_pending_pair_when_irreducible_sidecar_is_refused()
    {
        using var h = new InstanceHarness();
        var store = InstanceHarness.Store.Storage;
        var persist = new Persist();
        store.Native = persist;
        try
        {
            var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            var halfOver = PlayerStorageDocument.MaxBytes / 2 + 4096;
            var old = PlayerStorageDocumentTests.Doc("join", 1);
            old.Data["current"]!["storages"]!["mod:bag"]!["opaque"] = new string('a', halfOver);
            store.Join(character, new EntityId(1), "join", old.Write(8), true);
            var next = PlayerStorageDocumentTests.Storages(1);
            next["mod:bag"]!["opaque"] = new string('b', halfOver);
            persist.Frozen = new("new", next);
            h.Save(1);
            Assert.Null(store.Carried(character));
            Assert.NotNull(store.Failure);
            var server = InstanceHarness.Store.FindBundle(PlayerStorageStore.Prefix + character.Text)!.Keys["storage"].Json!;
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(server) > PlayerStorageDocument.MaxBytes);
            Assert.Equal("new", store.Read(character)!.Data["current"]!["witness"]!.GetValue<string>());
        }
        finally { store.Native = null; }
    }

    [Fact]
    public void More_than_64_storage_keys_receive_distinct_InstanceData_bands()
    {
        using var h = new InstanceHarness();
        var store = InstanceHarness.Store.Storage;
        var regs = Enumerable.Range(0, 80).ToDictionary(i => $"m{i / 20}:bag{i}", _ => 8, StringComparer.Ordinal);
        var holders = Enumerable.Range(0, 80).ToDictionary(i => $"m{i / 20}:bag{i}", i => new EntityId((uint)(2000 + i)), StringComparer.Ordinal);
        var persist = new Persist { Definitions = regs };
        foreach (var kv in holders) persist.Parts.Add(new(kv.Key, kv.Value));
        store.Native = persist;
        try
        {
            var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            store.Join(character, new EntityId(1), "join", null, true);
            var slots = holders.Values.Select(holder => store.NormalizeInstance(new(holder, 0)).FlatSlot).ToHashSet();
            Assert.Equal(80, slots.Count);
            Assert.All(slots, s => Assert.True(s >= PlayerStorageStore.BandBase));
        }
        finally { store.Native = null; }
    }

    [Theory]
    [InlineData("join")]
    [InlineData("next")]
    public void Join_then_equal_capture_shares_contents_instead_of_duplicating_history(string capturedWitness)
    {
        using var h = new InstanceHarness();
        var store = InstanceHarness.Store.Storage;
        store.Native = new Persist { Frozen = new(capturedWitness, PlayerStorageDocumentTests.Storages()) };
        try
        {
            var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            store.Join(character, new EntityId(1), "join", PlayerStorageDocumentTests.Doc("join", 1).Write(8), true);
            h.Save(1);
            var carried = PlayerStorageDocument.Read(store.Carried(character)!, character.Id);
            Assert.Empty(carried.Data["history"]!.AsArray());
            Assert.True(PlayerStorageDocument.Choose("join", carried, null)!.Paired);
        }
        finally { store.Native = null; }
    }

    [Fact]
    public void Unchanged_autosaves_keep_distinct_witnesses_without_trimming_the_same_history_on_every_save()
    {
        using var h = new InstanceHarness();
        var store = InstanceHarness.Store.Storage;
        var persist = new Persist { Frozen = new("saved", PlayerStorageDocumentTests.Storages()) };
        store.Native = persist;
        var backend = Backend.Current;
        var tap = new Tap();
        try
        {
            Backend.Current = tap;
            var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            store.Join(character, new EntityId(1), "join", PlayerStorageDocumentTests.Doc("join", 1).Write(8), true, local: true);
            for (uint i = 1; i <= 40; ++i) h.Save(i);
            var server = store.Read(character)!;
            var carried = PlayerStorageDocument.Read(store.Carried(character)!, character.Id);
            foreach (var doc in new[] { server, carried })
            {
                Assert.Equal(40, doc.Data["current"]!["worldRev"]!.GetValue<int>());
                Assert.Equal(41, doc.Revision);
                Assert.Single(doc.Data["current"]!["pairs"]!.AsArray());
                Assert.True(PlayerStorageDocument.Choose("join", doc, null)!.Paired);
            }
            Assert.Empty(tap.With("old history pairs"));
        }
        finally { Backend.Current = backend; store.Native = null; }
    }

    [Fact]
    public void Carried_history_window_does_not_shrink_server_history_or_log_normal_rotation()
    {
        using var h = new InstanceHarness();
        var store = InstanceHarness.Store.Storage;
        var persist = new Persist();
        store.Native = persist;
        var backend = Backend.Current;
        var tap = new Tap();
        try
        {
            Backend.Current = tap;
            var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            store.Join(character, new EntityId(1), "join", PlayerStorageDocumentTests.Doc("join", 1).Write(8), true);
            for (uint i = 1; i <= 40; ++i)
            {
                persist.Frozen = new("saved-" + i, PlayerStorageDocumentTests.Storages());
                h.Save(i);
            }
            var server = store.Read(character)!;
            var carried = PlayerStorageDocument.Read(store.Carried(character)!, character.Id);
            Assert.Equal(32, server.Data["current"]!["pairs"]!.AsArray().Count);
            Assert.Equal(8, carried.Data["current"]!["pairs"]!.AsArray().Count);
            Assert.True(PlayerStorageDocument.Choose("saved-8", server, null)!.Paired);
            Assert.False(PlayerStorageDocument.Choose("saved-8", carried, null)!.Paired);
            Assert.True(PlayerStorageDocument.Choose("saved-32", carried, null)!.Paired);
            Assert.Empty(tap.With("old history pairs"));
        }
        finally { Backend.Current = backend; store.Native = null; }
    }

    [Fact]
    public void New_visit_never_receives_previous_visits_committed_update_before_its_own_save()
    {
        using var h = new InstanceHarness();
        var store = InstanceHarness.Store.Storage;
        store.Native = new Persist();
        try
        {
            var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            store.Join(character, new EntityId(1), "join", PlayerStorageDocumentTests.Doc("join", 1).Write(8), true);
            h.Save(1);
            Assert.NotNull(store.Carried(character));
            store.Join(character, new EntityId(1), "travel", PlayerStorageDocumentTests.Doc("travel", 100, 7).Write(8), true);
            Assert.Null(store.Carried(character));
        }
        finally { store.Native = null; }
    }

    [Fact]
    public void Repeated_write_failure_is_degraded_bounded_and_next_save_retries_fresh_pair()
    {
        using var h = new InstanceHarness();
        var store = InstanceHarness.Store.Storage;
        var persist = new Persist();
        store.Native = persist;
        var oldHook = WorldStore.IoHook;
        try
        {
            var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            store.Join(character, new EntityId(1), "join", PlayerStorageDocumentTests.Doc("join", 1).Write(8), true);
            WorldStore.IoHook = op => { if (op == "create") throw new IOException("injected storage disk failure"); };
            h.Save(1);
            h.Save(2);
            Assert.NotNull(store.Failure);
            Assert.Null(store.Carried(character));
            var pending = (System.Collections.IDictionary)typeof(PlayerStorageStore).GetField("_pending", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(store)!;
            Assert.True(pending.Count <= 2);
            WorldStore.IoHook = oldHook;
            persist.Frozen = new("fresh", PlayerStorageDocumentTests.Storages(3));
            h.Save(3);
            Assert.Null(store.Failure);
            var saved = PlayerStorageDocument.Read(store.Carried(character)!, character.Id);
            Assert.Equal("fresh", saved.Data["current"]!["witness"]!.GetValue<string>());
        }
        finally { WorldStore.IoHook = oldHook; store.Native = null; }
    }

    [Fact]
    public void Captures_done_staging_rearms_barrier_and_timeout_never_publishes_unwritten_storage()
    {
        using var h = new InstanceHarness();
        using var native = new FakeSavesTable();
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var store = InstanceHarness.Store.Storage;
        var persist = new Persist { Frozen = null };
        store.Native = persist;
        var oldHook = WorldStore.IoHook;
        try
        {
            var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            store.Join(character, new EntityId(1), "join", PlayerStorageDocumentTests.Doc("join", 1).Write(8), true);
            h.StageOnly(1); // earlier snapshot has no current frozen capture
            InstanceHarness.Written();
            // The writer reports a staging done (stage_progress) just after its queue says idle: wait for that report.
            FakeSavesTable.WaitLikeTheWorldWrite(TimeSpan.FromSeconds(5));
            Assert.Equal(FakeSavesTable.Issued, FakeSavesTable.Done);
            var tick = Environment.CurrentManagedThreadId;
            WorldStore.IoHook = op =>
            {
                if (op == "create" && Environment.CurrentManagedThreadId != tick)
                { reached.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(20))); }
            };
            persist.Frozen = new("capture", PlayerStorageDocumentTests.Storages(1));
            InstanceHarness.Store.Stage(1, SaveReason.PlayerLeft, late: false, snapshot: true);
            Assert.True(reached.Wait(TimeSpan.FromSeconds(10)));
            Assert.True(FakeSavesTable.Issued > FakeSavesTable.Done);
            Assert.Throws<TimeoutException>(() => FakeSavesTable.WaitLikeTheWorldWrite(TimeSpan.FromMilliseconds(25)));
            // Existing bounded native wait is allowed to expire; world-written must not publish undurable storage.
            InstanceHarness.Store.Commit(1, 1001, SaveReason.PlayerLeft);
            // Since 0.2.0-dev.31.5 a writer that is only slow is a delay, not a fault (PlayerStorageStoreTests.Durability.cs):
            // the generation waits for its staging; a staging that cannot be written is still a failure.
            Assert.Null(store.Failure);
            Assert.True(store.Lag.IsLate(1));
            Assert.Null(store.Carried(character));
            release.Set();
            InstanceHarness.Written();
        }
        finally { release.Set(); WorldStore.IoHook = oldHook; store.Native = null; InstanceHarness.Written(); }
    }

    [Fact]
    public void Parked_keys_survive_save_and_late_registration_restores_overflow()
    {
        using var h = new InstanceHarness();
        var persist = new Persist { Frozen = new("saved", new()) };
        persist.Definitions.Clear();
        var store = InstanceHarness.Store.Storage;
        store.Native = persist;
        try
        {
            var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            store.Join(character, new EntityId(1), "join", PlayerStorageDocumentTests.Doc("join", 5, 7).Write(8), true);
            Assert.Empty(persist.Restored!);
            var original = persist.Parked!["mod:bag"]!.ToJsonString();
            h.Save(1);
            var saved = JsonNode.Parse(store.Carried(character)!)!;
            Assert.Equal(original, saved["current"]!["parked"]!["mod:bag"]!.ToJsonString());
            persist.Definitions["mod:bag"] = 8;
            h.StageOnly(2);
            Assert.Single(persist.Restored!["mod:bag"]!["records"]!.AsArray());
        }
        finally { store.Native = null; }
    }

    [Theory]
    [InlineData("travel", 9)]
    [InlineData("returned", 10)]
    [InlineData("forged", 999999)]
    public void Untrusted_newer_client_can_withhold_but_cannot_add(string witness, long revision)
    {
        using var h = new InstanceHarness();
        var persist = new Persist();
        var store = InstanceHarness.Store.Storage;
        store.Native = persist;
        try
        {
            var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            var old = PlayerStorageDocumentTests.Doc("old", 1).Write(32);
            InstanceHarness.Store.GetBundleRaw(PlayerStorageStore.Prefix + character.Text, "kiln-items").Keys["storage"] = new WorldStore.Slot { Json = old };
            store.Join(character, new EntityId(1), witness, PlayerStorageDocumentTests.Doc(witness, revision, 7).Write(8), false);
            Assert.True(persist.Restored is null || persist.Restored.Count == 0);
            Assert.Equal(0, persist.Parked!["mod:bag"]!["records"]![0]!["s"]!.GetValue<int>());
        }
        finally { store.Native = null; }
    }

    [Fact]
    public void No_client_copy_on_untrusted_server_restores_server_as_before()
    {
        using var h = new InstanceHarness();
        var persist = new Persist();
        var store = InstanceHarness.Store.Storage;
        store.Native = persist;
        try
        {
            var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            InstanceHarness.Store.GetBundleRaw(PlayerStorageStore.Prefix + character.Text, "kiln-items").Keys["storage"] = new WorldStore.Slot { Json = PlayerStorageDocumentTests.Doc("old", 1).Write(32) };
            store.Join(character, new EntityId(1), "vanilla", null, false);
            Assert.Single(persist.Restored!);
        }
        finally { store.Native = null; }
    }

    [Fact]
    public void Future_client_blocks_all_restore_and_save_over_old_server()
    {
        using var h = new InstanceHarness();
        var persist = new Persist();
        var store = InstanceHarness.Store.Storage;
        store.Native = persist;
        try
        {
            var character = new CharacterKey(1, PlayerStorageDocumentTests.Character);
            var original = PlayerStorageDocumentTests.Doc("join", 1).Write(32);
            InstanceHarness.Store.GetBundleRaw(PlayerStorageStore.Prefix + character.Text, "kiln-items").Keys["storage"] = new WorldStore.Slot { Json = original };
            Assert.Null(store.Join(character, new EntityId(1), "join", "{\"v\":99}", true));
            Assert.Null(persist.Restored);
            h.Save(1);
            Assert.Equal(original, InstanceHarness.Store.FindBundle(PlayerStorageStore.Prefix + character.Text)!.Keys["storage"].Json);
            Assert.Null(store.Carried(character));
        }
        finally { store.Native = null; }
    }
}
