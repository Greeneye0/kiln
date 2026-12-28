// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

// The actual write through these selectors is covered by gd_sequence_parts_test.cpp.
public sealed class SequencePartsTests
{
    private const string Combo = "8ed80490-d28b-4118-935a-dedd55d2dd4a", Other = "11111111-2222-3333-4444-555555555555";
    private const string Event = "events[ApplyImpulseEvent#0].time";

    private static JsonObject Export() => new()
    {
        ["format"] = 1, ["@fields"] = 5,
        ["sequences"] = new JsonObject
        {
            ["add"] = new JsonArray(new JsonObject { ["name"] = "Move", ["guid"] = Combo }),
            [Combo + "#1"] = new JsonObject { ["@name"] = "Move#1", ["length"] = 3 },
            [Combo] = new JsonObject { ["@name"] = "Move", ["@parts"] = 2, ["length"] = 2, [Event] = 1 },
            [Other] = new JsonObject { ["@name"] = "Single", ["length"] = 4 },
        },
        ["buffs"] = new JsonObject { ["0x1f2e3d4c"] = new JsonObject { ["@name"] = "Effect", ["defaultLifeTime"] = 5 } },
    };

    private static JsonObject Sent(JsonObject export) =>
        JsonNode.Parse(SequenceParts.ForOlderGames(UncheckedReferences.Apart(export.ToJsonString())))!.AsObject();

    private static void CheckPair(JsonObject doc, string id, JsonObject expected)
    {
        var entries = doc["sequences"]!.AsObject();
        var writing = entries[id + "#0"]!.AsObject();
        var plain = entries[id]!.AsObject();
        Assert.True(JsonNode.DeepEquals(expected, writing));
        Assert.Empty(plain["@where"]!["length"]!.AsArray());
        var copy = plain.DeepClone().AsObject();
        copy.Remove("@where");
        Assert.True(JsonNode.DeepEquals(expected, copy));
    }

    [Fact]
    public void An_export_without_marked_parts_is_sent_byte_for_byte() =>
        Assert.Same(SyncDocumentGoldenTests.ServerExport, SequenceParts.ForOlderGames(SyncDocumentGoldenTests.ServerExport));

    [Fact]
    public void Only_the_first_part_gets_a_second_key_and_its_values_are_counted_once()
    {
        var export = Export();
        var sent = Sent(export);
        export["sequences"]![Combo]!.AsObject().Remove("@parts");
        CheckPair(sent, Combo, export["sequences"]![Combo]!.AsObject());
        Assert.DoesNotContain("@parts", sent.ToJsonString());
        sent["sequences"]!.AsObject().Remove(Combo + "#0");
        sent["sequences"]![Combo]!.AsObject().Remove("@where");
        Assert.True(JsonNode.DeepEquals(export, sent));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void With_or_without_the_local_pack_neither_game_resets_a_sent_value(bool installed)
    {
        var old = Export();
        old["sequences"]![Combo]!.AsObject().Remove("@parts");
        var local = installed ? old : new JsonObject();
        Assert.Equal(0, ContentSync.AddResets(Sent(Export()), local));
        Assert.Equal(0, ContentSync.AddResets(old, installed ? Export() : new JsonObject()));
        var putBack = new JsonObject();
        Assert.Equal(0, ContentSync.AddResets(Sent(Export()), installed ? Export() : new JsonObject(), into: putBack));
        Assert.Empty(putBack);
    }

    [Fact]
    public void After_a_reload_only_removed_fields_go_back_under_their_original_keys()
    {
        var local = Export();
        var host = Export();
        host["sequences"]![Combo]!.AsObject().Remove(Event);
        host["sequences"]!.AsObject().Remove(Combo + "#1");
        var reset = new JsonObject();
        Assert.Equal(2, ContentSync.AddResets(Sent(host), local, into: reset));
        Assert.Equal(1, (int)reset["sequences"]![Combo]![Event]!["mul"]!);
        Assert.Equal(1, (int)reset["sequences"]![Combo + "#1"]!["length"]!["mul"]!);
        Assert.Null(reset["sequences"]![Combo + "#0"]);
        Assert.Null(reset["sequences"]![Combo]!["length"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void References_travelling_apart_stay_apart_in_both_keys(bool all)
    {
        var export = Export();
        var body = export["sequences"]![Combo]!.AsObject();
        if (all) body.Remove("length");
        export["@unchecked"] = new JsonObject { ["sequences"] = new JsonObject { [Combo] = new JsonArray(Event) } };
        var sent = Sent(export);
        Assert.Null(sent["sequences"]![Combo]?[Event]);
        Assert.Null(sent["sequences"]![Combo + "#0"]?[Event]);
        Assert.DoesNotContain("@parts", sent.ToJsonString());
        UncheckedReferences.Back(sent);
        body.Remove("@parts");
        CheckPair(sent, Combo, body);
        Assert.Equal(0, ContentSync.AddResets(sent, export));
    }

    [Fact]
    public void Many_copies_from_two_mods_keep_their_keys_even_with_the_same_display_name()
    {
        var export = Export();
        var entries = export["sequences"]!.AsObject();
        for (int i = 0; i < 256; i++)
            entries.Add($"{i:x8}-2222-3333-4444-555555555555", new JsonObject
                { ["@parts"] = 3, ["@name"] = i % 2 == 0 ? "One" : "Two", [Event] = i });
        var sent = Sent(export);
        Assert.Equal(0, ContentSync.AddResets(sent, export));
        for (int i = 0; i < 256; i++)
            CheckPair(sent, $"{i:x8}-2222-3333-4444-555555555555",
                new JsonObject { ["@name"] = i % 2 == 0 ? "One" : "Two", [Event] = i });
    }
}
