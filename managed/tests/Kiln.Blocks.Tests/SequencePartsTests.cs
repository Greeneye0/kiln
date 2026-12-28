// SPDX-License-Identifier: MIT
// A change to the first part of a sequence with several, in the content sync: a game with an older Kiln takes its key for every part and reports what a later
// part lacks. The server knows those errors, and no other, as a whole apply. Over a made-up export (kiln.content's own: gd_sequence_parts_test.cpp).
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class SequencePartsTests
{
    private const string Combo = "8ed80490-d28b-4118-935a-dedd55d2dd4a", Other = "11111111-2222-3333-4444-555555555555";

    private static string Error(string part, int i) => $"sequences {part}: events: no ApplyImpulseEvent #{i} (0 of that type)";
    private static string Path(int i) => $"events.ApplyImpulseEvent#{i}.impulse";

    // kiln.content gd_export: Combo's first part with changes a later part has no place for, one that fits, and a value of the second part's own
    private static JsonObject Export(int errors)
    {
        var first = new JsonObject { ["@name"] = "Move", ["duration"] = 2 };
        var says = new JsonObject();
        for (var i = 0; i < errors; i++) (first[Path(i)], says[Path(i)]) = (i, new JsonArray(Error("Move#1", i)));
        return new JsonObject
        {
            ["format"] = 1, ["@fields"] = errors + 4,
            ["sequences"] = new JsonObject
            {
                [Combo + "#1"] = new JsonObject { ["@name"] = "Move#1", ["duration"] = 3 },
                [Combo] = first,
                [Other] = new JsonObject { ["@name"] = "Single", ["duration"] = 4 },
            },
            ["templates"] = new JsonObject { ["0x1f2e3d4c"] = new JsonObject { ["@name"] = "Enemy", ["Health.max"] = 5 } },
            ["@parts"] = new JsonObject { [Combo] = says },
        };
    }

    private static IReadOnlyList<IReadOnlyList<string>> Older(JsonObject export, out JsonObject sent)
    {
        sent = JsonNode.Parse(SequenceParts.Apart(export.ToJsonString(), out var older))!.AsObject();
        return older;
    }

    private static bool Explain(IReadOnlyList<IReadOnlyList<string>> older, uint errors, string detail, bool programs = false, byte result = 1) =>
        SequenceParts.Explain(new ContentSync.AckMsg(1, result, 40, 0, errors, 3, detail), older, programs);

    private static string Shown(int from, int count) => string.Join("; ", Enumerable.Range(from, count).Select(i => Error("Move#1", i)));

    [Fact]
    public void A_state_with_none_is_sent_byte_for_byte()
    {
        Assert.Same(SyncDocumentGoldenTests.ServerExport, SequenceParts.Apart(SyncDocumentGoldenTests.ServerExport, out var older));
        Assert.Empty(older);
        Assert.False(Explain(older, 1, Error("Move#1", 0)));
        Assert.False(Explain(older, 0, ""));
    }

    [Fact]
    public void The_list_is_not_sent_and_every_value_is()
    {
        var export = Export(3);
        Older(export, out var sent);
        export.Remove("@parts");
        Assert.True(JsonNode.DeepEquals(export, sent), sent.ToJsonString());
        // what an older game reports errors for comes last, so another error is among the first ones it shows; a later part's own values after the first part's
        Assert.Equal(["format", "@fields", "templates", "sequences"], sent.Select(x => x.Key));
        Assert.Equal([Other, Combo, Combo + "#1"], sent["sequences"]!.AsObject().Select(x => x.Key));
    }

    [Theory]
    [InlineData(1, 1u, 1)]
    [InlineData(3, 3u, 3)]
    [InlineData(4, 4u, 4)]
    [InlineData(6, 6u, 4)]    // more than an answer shows
    [InlineData(8, 8u, 4)]
    [InlineData(12, 8u, 4)]   // more than a report has
    [InlineData(12, 12u, 4)]  // before 0.2.0-dev.29 it had them all
    public void An_answer_with_exactly_the_known_errors_counts_as_applied(int errors, uint reported, int shown)
    {
        var older = Older(Export(errors), out _);
        Assert.True(Explain(older, reported, Shown(0, shown)));
        Assert.False(Explain(older, reported + 1, Shown(0, shown)));  // one that is not shown
        Assert.False(Explain(older, reported - 1, Shown(0, shown)));  // fewer: not the answer to this state
        Assert.False(Explain(older, reported, Shown(0, shown), result: 3));  // a refusal
        Assert.False(Explain(older, reported, Shown(0, shown - 1)));
        Assert.False(Explain(older, reported, Shown(0, shown) + "; more"));
    }

    [Fact]
    public void Any_other_error_among_them_does_not()
    {
        var older = Older(Export(6), out _);
        Assert.False(Explain(older, 6, "items 0x00000111: no field \"x\"; " + Shown(0, 3)));
        Assert.False(Explain(older, 6, Shown(0, 3) + "; items 0x00000111: no field \"x\""));
        Assert.False(Explain(older, 6, Shown(0, 3) + "; " + Error("Move#1", 0)));  // one of them twice
        Assert.False(Explain(older, 6, Shown(0, 3) + "; " + Error("Move#1", 9)));  // the same words for another event
        Assert.False(Explain(older, 6, Shown(0, 3) + "; " + Error("Single#1", 0)));
        Assert.False(Explain(older, 1, "items 0x00000111: no field \"x\""));
    }

    [Fact]
    public void With_the_programs_error_of_a_game_that_reports_it_too()
    {
        const string programs = ContentSync.OlderClientProgramRefresh + "; ";
        var older = Older(Export(6), out _);
        Assert.True(Explain(older, 7, programs + Shown(0, 3), programs: true));
        Assert.False(Explain(older, 7, programs + Shown(0, 3)));  // a game that does not report it wrongly
        Assert.False(Explain(older, 6, programs + Shown(0, 3), programs: true));
        Assert.False(Explain(older, 7, programs + Shown(0, 2) + "; definition essai.rage: refused", programs: true));
        Assert.True(Explain(older, 6, Shown(0, 4), programs: true));  // without that error it is the plain answer
        Assert.True(Explain(Older(Export(1), out _), 2, programs + Shown(0, 1), programs: true));
        Assert.True(Explain(Older(Export(12), out _), 9, programs + Shown(0, 3), programs: true));
    }

    [Fact]
    public void Three_parts_and_two_sequences_add_up_with_one_line_for_what_a_sequence_has_past_twenty()
    {
        var export = Export(11);
        var says = export["@parts"]![Combo]!.AsObject();
        for (var i = 0; i < 11; i++) says[Path(i)]!.AsArray().Add(Error("Move#2", i));
        export["sequences"]![Other]![Path(0)] = 7;
        export["@parts"]![Other] = new JsonObject { [Path(0)] = new JsonArray(Error("Single#1", 0)) };
        var older = Assert.Single(Older(export, out _));
        Assert.Equal(22, older.Count);  // twenty of 22, the line for the other two, and Other's one
        Assert.Equal("... and 2 more", older[20]);
        Assert.Contains(Error("Single#1", 0), older);
        Assert.Equal(older.Distinct(), older);
    }

    [Fact]
    public void A_reference_sent_apart_is_an_error_only_in_a_game_that_puts_it_back()
    {
        // 0.2.0-dev.33.33 to 33.41 put "@unchecked" values back in their place, older ones never look there
        var export = Export(2);
        export["@unchecked"] = new JsonObject { ["sequences"] = new JsonObject { [Combo] = new JsonArray(Path(1)) } };
        var sent = UncheckedReferences.Apart(export.ToJsonString());
        sent = SequenceParts.Apart(sent, out var older);
        Assert.DoesNotContain("@parts", sent);
        Assert.Contains("@unchecked", sent);
        Assert.True(Explain(older, 1, Shown(0, 1)));
        Assert.True(Explain(older, 2, Shown(0, 2)));
        Assert.False(Explain(older, 1, Shown(1, 1)));

        // nothing of the sequences left in the place an older game looks
        export = Export(1);
        export["sequences"] = new JsonObject { [Combo] = new JsonObject { ["@name"] = "Move", [Path(0)] = 1 } };
        export["@unchecked"] = new JsonObject { ["sequences"] = new JsonObject { [Combo] = new JsonArray(Path(0)) } };
        SequenceParts.Apart(UncheckedReferences.Apart(export.ToJsonString()), out older);
        Assert.True(Explain(older, 1, Shown(0, 1)));
    }
}
