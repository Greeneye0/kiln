// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

public sealed class PlayerStorageDocumentTests
{
    internal static readonly Guid Character = Guid.Parse("00000000-0000-4000-8000-000000000128");
    internal static JsonObject Record(int slot = 0) => new() { ["s"] = slot, ["b64"] = Convert.ToBase64String([(byte)slot, 1, 0, 0, 0, 1, 0, 0]), ["item"] = 1, ["n"] = 1 };
    internal static JsonObject Bag(int slot = 0) => new() { ["slots"] = 8, ["records"] = new JsonArray(Record(slot)), ["refs"] = new JsonObject { ["arrow"] = slot } };
    internal static JsonObject Storages(int slot = 0) => new() { ["mod:bag"] = Bag(slot) };
    internal static PlayerStorageDocument Doc(string witness, long revision, int slot = 0) => PlayerStorageDocument.Read(new JsonObject
    {
        ["v"] = 1, ["character"] = Character.ToString(), ["revision"] = revision,
        ["current"] = new JsonObject { ["witness"] = witness, ["worldRev"] = 3, ["storages"] = Storages(slot), ["parked"] = new JsonObject() },
        ["history"] = new JsonArray(), ["quarantine"] = new JsonArray(),
    }.ToJsonString(), Character);

    [Theory]
    [InlineData(false, false, "old", 1)]
    [InlineData(true, false, "old", 1)]
    [InlineData(false, true, "new", 2)]
    [InlineData(true, true, "new", 2)]
    public void Every_crash_order_selects_pair_for_character_file(bool sidecarWritten, bool fileWritten, string expectedWitness, long expectedRevision)
    {
        var server = Doc("old", 1);
        server.Capture("new", 4, Storages(1), new());
        var client = sidecarWritten ? PlayerStorageDocument.Read(server.Write(8), Character) : Doc("old", 1);
        var chosen = PlayerStorageDocument.Choose(fileWritten ? "new" : "old", server, client)!;
        Assert.True(chosen.Paired);
        Assert.Equal(expectedWitness, chosen.Pair["witness"]!.GetValue<string>());
        Assert.Equal(expectedRevision, chosen.Revision);
    }

    [Theory]
    [InlineData("server", 2, "client", 100, "server", true, "server")]
    [InlineData("server", 100, "client", 2, "client", true, "client")]
    [InlineData("same", 2, "same", 3, "same", true, "client")]
    [InlineData("same", 3, "same", 3, "same", true, "server")]
    [InlineData("a", 2, "b", 3, "vanilla", false, "client")]
    public void Pairing_travel_vanilla_and_ties(string sw, long sr, string cw, long cr, string arriving, bool paired, string source)
    {
        var result = PlayerStorageDocument.Choose(arriving, Doc(sw, sr), Doc(cw, cr))!;
        Assert.Equal(paired, result.Paired);
        Assert.Equal(source, result.Source);
    }

    [Fact]
    public void Trust_false_ignores_even_paired_newer_client()
    {
        var choice = PlayerStorageDocument.Choose("client", Doc("server", 1), Doc("client", 100), false)!;
        Assert.Equal("server", choice.Source);
        Assert.False(choice.Paired);
        Assert.Null(PlayerStorageDocument.Choose("client", null, Doc("client", 100), false));
    }

    [Fact]
    public void Offline_return_new_current_pair_beats_old_server_and_cannot_restore_returned_records()
    {
        var client = Doc("before", 8);
        client.Capture("returned", 3, new(), new());
        var result = PlayerStorageDocument.Choose("returned", Doc("before", 8), client)!;
        Assert.Equal(9, result.Revision);
        Assert.Empty(result.Pair["storages"]!.AsObject());
        Assert.True(result.Paired);
    }

    [Fact]
    public void Offline_return_sidecar_ahead_of_character_uses_full_history_pair()
    {
        var sidecar = Doc("before-return", 8);
        sidecar.Capture("after-return", 4, new(), new());
        var chosen = PlayerStorageDocument.Choose("before-return", null, PlayerStorageDocument.Read(sidecar.Write(8), Character))!;
        Assert.True(chosen.Paired);
        Assert.Equal(8, chosen.Revision);
        Assert.Single(chosen.Pair["storages"]!.AsObject());
    }

    [Fact]
    public void Match_on_nonfirst_alias_uses_that_alias_revision()
    {
        var doc = Doc("first", 1);
        doc.Capture("second", 4, Storages(), new());
        doc.Capture("third", 5, Storages(), new());
        var selected = PlayerStorageDocument.Choose("first", PlayerStorageDocument.Read(doc.Write(8), Character), null)!;
        Assert.True(selected.Paired);
        Assert.Equal(1, selected.Revision);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(32)]
    public void History_is_bounded_and_retains_matching_witnesses_when_contents_equal(int limit)
    {
        var doc = Doc("w0", 1);
        for (var i = 1; i < 40; i++) doc.Capture("w" + i, 3, Storages(i % 8), new());
        var read = PlayerStorageDocument.Read(doc.Write(limit), Character);
        Assert.Equal(limit, read.Data["history"]!.AsArray().Count);
        Assert.True(PlayerStorageDocument.Choose("w38", read, null)!.Paired);
    }

    [Fact]
    public void Consecutive_equal_storages_share_history_entry_without_losing_witness_pairing()
    {
        var doc = Doc("a", 1);
        doc.Capture("b", 4, Storages(), new());
        doc.Capture("c", 5, Storages(), new());
        Assert.True(doc.Data["history"]!.AsArray().Count <= 1);
        var reread = PlayerStorageDocument.Read(doc.Write(8), Character);
        Assert.True(PlayerStorageDocument.Choose("a", reread, null)!.Paired);
        Assert.True(PlayerStorageDocument.Choose("b", reread, null)!.Paired);
    }

    [Fact]
    public void Unchanged_post_return_capture_preserves_exact_revision_acknowledgement()
    {
        var doc = Doc("same", 5);
        doc.Data["returns"] = new JsonArray(new JsonObject { ["revision"] = 4L, ["fromWitness"] = "before", ["toWitness"] = "same" });
        var known = PlayerStorageDocument.Choose("same", doc, null)!;
        doc.Capture("same", 4, Storages(), new());
        var carried = PlayerStorageDocument.Read(doc.Write(8), Character);
        Assert.True(carried.AcknowledgesAfterReturn(known));
    }

    [Fact]
    public void Higher_version_is_parked_whole_readonly_and_not_chosen()
    {
        const string raw = "{\"v\":99,\"future\":{\"keep\":true}}";
        var doc = PlayerStorageDocument.Read(raw, Character);
        Assert.True(doc.ReadOnly);
        Assert.Equal(raw, doc.Write(8));
        Assert.Null(PlayerStorageDocument.Choose("x", doc, null));
    }

    [Fact]
    public void Lower_version_migrates_and_wrong_character_is_rejected()
    {
        var raw = Doc("a", 1).Data;
        raw["v"] = 0;
        Assert.Equal(1, PlayerStorageDocument.Read(raw.ToJsonString(), Character).Data["v"]!.GetValue<int>());
        Assert.Throws<InvalidDataException>(() => PlayerStorageDocument.Read(raw.ToJsonString(), Guid.NewGuid()));
    }

    [Fact]
    public void Game_record_bytes_drive_every_optional_mirror_field()
    {
        var bytes = new byte[] { 0, 1, 0, 0, 0, 1, 0, 63, 9,
            10, 0, 0, 0, 20, 0, 0, 0, 30, 0, 0, 0, 40, 0, 0, 0,
            0x12, 0x34, 0x56, 0x78, 4, 2, 0x11, 0x22, 0x33, 0x44, 5 };
        var raw = Doc("a", 1).Data;
        raw["current"]!["storages"]!["mod:bag"]!["records"]![0]!["b64"] = Convert.ToBase64String(bytes);
        var read = PlayerStorageDocument.Read(raw.ToJsonString(), Character);
        var record = read.Data["current"]!["storages"]!["mod:bag"]!["records"]![0]!;
        Assert.Equal(9, record["level"]!.GetValue<int>());
        Assert.Equal(10u, record["durability"]!.GetValue<uint>());
        Assert.Equal(20u, record["maxDurability"]!.GetValue<uint>());
        Assert.Equal(30u, record["liquid"]!.GetValue<uint>());
        Assert.Equal(40u, record["maxLiquid"]!.GetValue<uint>());
        Assert.Equal("12345678", record["appearance"]!.GetValue<string>());
        Assert.Equal(4, record["maxUpgrades"]!.GetValue<int>());
        Assert.Equal(2, record["upgrades"]!.GetValue<int>());
        Assert.Equal("1122334405", record["socket"]!.GetValue<string>());
    }

    [Fact]
    public void Bad_storage_record_and_history_are_isolated_with_original_bytes_and_reason()
    {
        var raw = Doc("a", 1).Data;
        raw["current"]!["storages"]!["bad:bag"] = "broken";
        raw["current"]!["storages"]!["mod:bag"]!["records"]!.AsArray().Add(new JsonObject { ["s"] = 1, ["b64"] = "not-base64" });
        raw["history"]!.AsArray().Add("broken-history");
        var doc = PlayerStorageDocument.Read(raw.ToJsonString(), Character);
        Assert.Single(doc.Data["current"]!["storages"]!["mod:bag"]!["records"]!.AsArray());
        Assert.Equal(3, doc.Data["quarantine"]!.AsArray().Count);
        Assert.All(doc.Data["quarantine"]!.AsArray(), q => { Assert.NotEmpty(q!["record"]!.GetValue<string>()); Assert.NotEmpty(q["reason"]!.GetValue<string>()); });
    }

    [Theory]
    [InlineData("storages")]
    [InlineData("parked")]
    public void Rejecting_the_last_record_during_read_cannot_publish_a_winning_empty_pair(string group)
    {
        var doc = Doc("bad", 77);
        var pair = doc.Data["current"]!;
        if (group == "parked")
        {
            pair["parked"] = pair["storages"]!.DeepClone();
            pair["storages"] = new JsonObject();
        }
        pair[group]!["mod:bag"]!["records"]![0]!["b64"] = "truncated";
        var offer = PlayerStorageDocument.Read(doc.Write(8), Character);
        Assert.Single(offer.Data["quarantine"]!.AsArray());
        var chosen = PlayerStorageDocument.Choose("bad", Doc("good", 1), offer)!;
        Assert.Equal("server", chosen.Source);
        Assert.False(chosen.Paired);
        Assert.True(PlayerStorageDocument.Choose("bad", null, PlayerStorageDocument.Read(offer.Write(8), Character))!.EmptyFallback);
    }

    [Fact]
    public void Legacy_empty_with_old_quarantine_is_not_reclassified_and_flags_on_nonempty_pairs_are_ignored()
    {
        var legacy = Doc("legacy", 5);
        legacy.Data["current"]!["storages"] = new JsonObject();
        legacy.Quarantine("mod:bag", Record(), "native: unknown item");
        var client = PlayerStorageDocument.Read(legacy.Write(8), Character);
        var chosen = PlayerStorageDocument.Choose("legacy", Doc("other", 4), client)!;
        Assert.Equal("client", chosen.Source);
        Assert.False(chosen.EmptyFallback);
        var equipped = Doc("present", 6);
        equipped.Data["current"]!["emptyFallback"] = true;
        Assert.False(PlayerStorageDocument.Choose("present", null, PlayerStorageDocument.Read(equipped.Write(8), Character))!.EmptyFallback);
    }

    [Fact]
    public void Bad_current_pair_does_not_hide_good_history()
    {
        var raw = Doc("good", 1).Data;
        var history = (JsonObject)raw["current"]!.DeepClone();
        history["revision"] = 1L;
        raw["history"]!.AsArray().Add(history);
        raw["current"]!["witness"] = new JsonObject();
        var read = PlayerStorageDocument.Read(raw.ToJsonString(), Character);
        Assert.True(PlayerStorageDocument.Choose("good", read, null)!.Paired);
        Assert.Single(read.Data["quarantine"]!.AsArray());
    }

    [Fact]
    public void Byte_and_structure_limits_are_checked_before_record_decode()
    {
        Assert.Throws<InvalidDataException>(() => PlayerStorageDocument.Read(new string(' ', PlayerStorageDocument.MaxBytes + 1), Character));
        var raw = Doc("a", 1).Data;
        var bags = raw["current"]!["storages"]!.AsObject();
        for (var i = 0; i < PlayerStorageDocument.MaxStorages; i++) bags["mod:b" + i] = Bag();
        var doc = PlayerStorageDocument.Read(raw.ToJsonString(), Character);
        Assert.Empty(doc.Data["current"]!["storages"]!.AsObject());
        Assert.Single(doc.Data["quarantine"]!.AsArray());
        raw = Doc("a", 1).Data;
        raw["current"]!["storages"]!["mod:bag"]!["slots"] = 0;
        var invalid = PlayerStorageDocument.Read(raw.ToJsonString(), Character);
        Assert.Empty(invalid.Data["current"]!["storages"]!.AsObject());
    }

    [Fact]
    public void Existing_documents_and_expanded_storage_budgets_round_trip_cleanly()
    {
        // Legacy pre-expansion document (1 storage, small size) remains 100% compatible.
        var legacyJson = Doc("legacy-w", 7).Write(8);
        var legacy = PlayerStorageDocument.Read(legacyJson, Character);
        Assert.Equal(7, legacy.Revision);
        Assert.Single(legacy.Data["current"]!["storages"]!.AsObject());

        // Expanded budget: 40 storages (> old 32 cap) and 400 records (> old 256 cap) round-trip in carried & server docs.
        var expanded = PlayerStorageDocument.Empty(Character);
        var storages = new JsonObject();
        for (var s = 0; s < 40; s++)
        {
            var records = new JsonArray();
            for (var slot = 0; slot < 10; slot++) records.Add(Record(slot));
            storages[$"mod{s / 10}:bag{s}"] = new JsonObject { ["slots"] = 16, ["records"] = records, ["refs"] = new JsonObject() };
        }
        expanded.Capture("expanded-w", 10, storages, new());
        var carriedJson = expanded.Write(8);
        var carried = PlayerStorageDocument.Read(carriedJson, Character);
        Assert.Empty(carried.Data["quarantine"]!.AsArray());
        Assert.Equal(40, carried.Data["current"]!["storages"]!.AsObject().Count);
        Assert.Equal(400, carried.Data["current"]!["storages"]!.AsObject().Sum(kv => kv.Value!["records"]!.AsArray().Count));

        // Server copy handles up to 128 storages and 1024 records cleanly within ServerMaxBytes.
        var maxDoc = PlayerStorageDocument.Empty(Character);
        var maxStorages = new JsonObject();
        for (var s = 0; s < PlayerStorageDocument.MaxStorages; s++)
        {
            var records = new JsonArray();
            for (var slot = 0; slot < 8; slot++) records.Add(Record(slot));
            maxStorages[$"m{s / 32}:s{s}"] = new JsonObject { ["slots"] = 8, ["records"] = records, ["refs"] = new JsonObject() };
        }
        maxDoc.Capture("max-w", 11, maxStorages, new());
        var serverJson = maxDoc.Write(32, PlayerStorageDocument.ServerMaxBytes);
        var server = PlayerStorageDocument.Read(serverJson, Character, PlayerStorageDocument.ServerMaxBytes);
        Assert.Empty(server.Data["quarantine"]!.AsArray());
        Assert.Equal(PlayerStorageDocument.MaxStorages, server.Data["current"]!["storages"]!.AsObject().Count);
        Assert.Equal(1024, server.Data["current"]!["storages"]!.AsObject().Sum(kv => kv.Value!["records"]!.AsArray().Count));
    }

    [Fact]
    public void Byte_budget_trims_old_pairs_but_keeps_newest_offline_return_history()
    {
        var doc = Doc("w0", 1);
        var pad = PlayerStorageDocument.MaxBytes / 3;
        for (var i = 1; i <= 6; i++)
        {
            var bags = Storages();
            bags["mod:bag"]!["opaque"] = new string((char)('a' + i), pad);
            doc.Capture("w" + i, (uint)i, bags, new());
        }
        doc.Data["returns"] = new JsonArray(new JsonObject { ["revision"] = doc.Revision, ["fromWitness"] = "w5", ["toWitness"] = "w6" });
        var json = doc.Write(8);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(json) <= PlayerStorageDocument.MaxBytes);
        var read = PlayerStorageDocument.Read(json, Character);
        Assert.True(PlayerStorageDocument.Choose("w5", read, null)!.Paired);
        Assert.False(PlayerStorageDocument.Choose("w0", read, null)!.Paired);
        Assert.NotEmpty(read.Data["history"]!.AsArray());
        Assert.Equal("w6", Assert.Single(read.Data["returns"]!.AsArray())!["toWitness"]!.GetValue<string>());
    }

    [Fact]
    public void Return_markers_are_bounded_newest_first_and_bad_entries_are_quarantined()
    {
        var doc = Doc("current", 100);
        var markers = new JsonArray();
        for (var i = 1; i <= 12; i++) markers.Add(new JsonObject { ["revision"] = (long)i, ["fromWitness"] = "from-" + i, ["toWitness"] = "to-" + i });
        markers.Add(new JsonObject { ["revision"] = 0L, ["fromWitness"] = "same", ["toWitness"] = "same" });
        doc.Data["returns"] = markers;
        var read = PlayerStorageDocument.Read(doc.Data.ToJsonString(), Character);
        Assert.Equal(8, read.Data["returns"]!.AsArray().Count);
        Assert.Equal(12L, read.Data["returns"]![0]!["revision"]!.GetValue<long>());
        Assert.Single(read.Data["quarantine"]!.AsArray());
    }

    [Fact]
    public void Current_plus_pinned_history_over_budget_refuses_without_mutating_document()
    {
        var halfOver = PlayerStorageDocument.MaxBytes / 2 + 4096;
        var doc = Doc("before", 1);
        doc.Data["current"]!["storages"]!["mod:bag"]!["opaque"] = new string('a', halfOver);
        var returned = Storages(1);
        returned["mod:bag"]!["opaque"] = new string('b', halfOver);
        doc.Capture("after", 2, returned, new());
        var before = doc.Data.ToJsonString();
        Assert.Throws<InvalidDataException>(() => doc.Write(8));
        Assert.Equal(before, doc.Data.ToJsonString());
    }

    [Fact]
    public void Current_reference_wins_over_older_parked_reference_on_registration()
    {
        var active = Storages();
        var older = new JsonObject { ["mod:bag"] = Bag(7) };
        var (restored, parked) = PlayerStorageDocument.Partition(active, older, new Dictionary<string, int> { ["mod:bag"] = 8 });
        Assert.Equal(0, restored["mod:bag"]!["refs"]!["arrow"]!.GetValue<int>());
        Assert.Empty(parked);
    }

    [Fact]
    public void Unregistered_and_overflow_records_ride_unchanged_then_registration_restores_them()
    {
        var bag = Bag(7);
        var original = bag.ToJsonString();
        var (active, parked) = PlayerStorageDocument.Partition(new() { ["mod:bag"] = bag }, new(), new Dictionary<string, int>());
        Assert.Empty(active);
        Assert.Equal(original, parked["mod:bag"]!.ToJsonString());
        (active, parked) = PlayerStorageDocument.Partition(active, parked, new Dictionary<string, int> { ["mod:bag"] = 4 });
        Assert.Empty(active["mod:bag"]!["records"]!.AsArray());
        Assert.Single(parked["mod:bag"]!["records"]!.AsArray());
        (active, parked) = PlayerStorageDocument.Partition(active, parked, new Dictionary<string, int> { ["mod:bag"] = 8 });
        Assert.Single(active["mod:bag"]!["records"]!.AsArray());
        Assert.Empty(parked);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_reused_missing_item_slot_survives_a_world_without_that_key_or_with_fewer_slots(bool shrunk)
    {
        // The holder remained usable while its old item was missing. Both copies now refer to cell 7.
        var live = Storages(7);
        var parked = Storages(7);
        var missing = new byte[] { 7, 0xe1, 0x3f, 0xa5, 0xe4, 1, 0, 1, 5 };
        parked["mod:bag"]!["records"]![0]!["b64"] = Convert.ToBase64String(missing);
        parked["mod:bag"]!["nativeParkReason"] = 1;
        var keys = new Dictionary<string, int>();
        if (shrunk) keys["mod:bag"] = 4;
        var (active, waiting) = PlayerStorageDocument.Partition(live, parked, keys, new());
        var doc = PlayerStorageDocument.Empty(Character);
        doc.Capture("away", 5, active, waiting);
        var copy = PlayerStorageDocument.Read(doc.Write(8), Character);
        Assert.Empty(copy.Data["quarantine"]!.AsArray());
        var rows = copy.Data["current"]!["parked"]!["mod:bag"]!["records"]!.AsArray();
        Assert.Equal(2, rows.Count);
        Assert.Equal(7, rows[0]!["s"]!.GetValue<int>());
        Assert.Equal(0, rows[1]!["s"]!.GetValue<int>());
        missing[0] = 0; // only the reassigned cell may change
        Assert.Equal(Convert.ToBase64String(missing), rows[1]!["b64"]!.GetValue<string>());
        var pair = copy.Data["current"]!;
        Assert.Equal(1, PlayerStorageDocument.ParkReason(pair["parked"]!["mod:bag"]!.AsObject()));
        keys["mod:bag"] = 8;
        var (back, rest) = PlayerStorageDocument.Partition(pair["storages"]!.AsObject(), pair["parked"]!.AsObject(), keys);
        Assert.Empty(rest);
        Assert.Equal(2, back["mod:bag"]!["records"]!.AsArray().Count);
    }

    [Fact]
    public void A_legacy_numeric_hold_is_not_released_by_a_missing_item_retry()
    {
        var held = Storages(3);
        held["mod:bag"]!["nativeParkReason"] = 17;
        var keys = new Dictionary<string, int> { ["mod:bag"] = 8 };
        foreach (var live in new[] { new JsonObject(), Storages() })
        {
            var (usable, waiting) = PlayerStorageDocument.Partition(live, held, keys, new());
            Assert.Equal(live.Count, usable.Count);
            Assert.Single(waiting["mod:bag"]!["records"]!.AsArray());
            Assert.Equal(17, PlayerStorageDocument.ParkReason(waiting["mod:bag"]!.AsObject()));
        }
    }

    [Fact]
    public void Empty_ready_storage_does_not_release_the_same_keys_held_records()
    {
        var live = Storages();
        live["mod:bag"]!["records"] = new JsonArray();
        var parked = Storages();
        parked["mod:bag"]!["parkReason"] = "returned outside Kiln";
        var (active, held) = PlayerStorageDocument.Partition(live, parked, new Dictionary<string, int> { ["mod:bag"] = 8 });
        Assert.Empty(active["mod:bag"]!["records"]!.AsArray());
        Assert.Single(held["mod:bag"]!["records"]!.AsArray());
        Assert.Equal("returned outside Kiln", held["mod:bag"]!["parkReason"]!.GetValue<string>());
    }


    [Fact]
    public void A_parked_record_whose_slot_is_taken_stays_parked_instead_of_colliding_with_a_live_record()
    {
        // Native rebuilds a LIVE record only into its own slot (an occupied one quarantines it) but finds a free slot for
        // a PARKED one. A record parked by the filter or the slot count must therefore not join the live entry on a
        // slot a live record holds.
        var live = new JsonObject { ["mod:bag"] = Bag(0) };
        var other = new JsonObject { ["s"] = 0, ["b64"] = Convert.ToBase64String([0, 2, 0, 0, 0, 1, 0, 0]), ["item"] = 2, ["n"] = 1 };
        var free = new JsonObject { ["s"] = 3, ["b64"] = Convert.ToBase64String([3, 4, 0, 0, 0, 1, 0, 0]), ["item"] = 4, ["n"] = 1 };
        var parked = new JsonObject { ["mod:bag"] = new JsonObject { ["slots"] = 8, ["records"] = new JsonArray(other, free), ["nativeParkReason"] = 3 } };
        var (active, waiting) = PlayerStorageDocument.Partition(live, parked, new Dictionary<string, int> { ["mod:bag"] = 8 }, new JsonArray());
        var usable = active["mod:bag"]!["records"]!.AsArray().Select(r => r!["s"]!.GetValue<int>()).ToArray();
        Assert.Equal(usable.Distinct().Count(), usable.Length);
        Assert.Equal([0, 3], usable.Order().ToArray());
        var kept = Assert.Single(waiting["mod:bag"]!["records"]!.AsArray());
        Assert.Equal(2, kept!["item"]!.GetValue<int>());
    }

    [Fact]
    public void ExtraEquipmentKeepsTheCharacterPairAndTheExactRecordAcrossRemovalAndReturn()
    {
        const string key = "mod:_e1.ring";
        var bag = Bag();
        bag["slots"] = 1;
        bag["refs"] = new JsonObject();
        var original = bag.ToJsonString();
        var doc = Doc("before", 1);
        doc.Capture("worn", 4, new JsonObject { [key] = bag }, new());
        var carried = PlayerStorageDocument.Read(doc.Write(8), Character);
        var pair = PlayerStorageDocument.Choose("worn", null, carried)!;
        Assert.True(pair.Paired);
        var (active, parked) = PlayerStorageDocument.Partition(pair.Pair["storages"]!.AsObject(), new(), new Dictionary<string, int>());
        Assert.Empty(active);
        Assert.Equal(original, parked[key]!.ToJsonString());
        carried.Capture("full", 5, active, parked);
        carried.Capture("backpack", 6, new(), new());
        var saved = PlayerStorageDocument.Read(carried.Write(8), Character);
        var returned = PlayerStorageDocument.Choose("backpack", saved, null)!;
        Assert.True(returned.Paired);
        Assert.Empty(returned.Pair["storages"]!.AsObject());
        Assert.Empty(returned.Pair["parked"]!.AsObject());
        var old = PlayerStorageDocument.Choose("full", saved, null)!;
        Assert.Equal(original, old.Pair["parked"]![key]!.ToJsonString());
    }
}
