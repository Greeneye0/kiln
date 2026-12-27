// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LabBotTest;
using Xunit;

namespace Kiln.Network.Tests;

/// <summary>The parts of mods/tests/lab-agent that need no game: a bot's buttons as a player's game turns them into input
/// bits, the hits out of the game's records, and the events a script waits for.</summary>
public sealed class LabAgentTests
{
    // the bits of the game's PlayerInputType the buttons use (the mod reads them from the running game)
    private static readonly Dictionary<string, int> Bits = new()
    {
        ["MainhandAction"] = 0, ["MainhandAction_Tap"] = 1, ["MainhandAction_Hold"] = 2, ["MainhandAction_Release"] = 3,
        ["SpecialAbility"] = 9, ["SpecialAbility_Tap"] = 10, ["SpecialAbility_Hold"] = 11, ["Block"] = 30,
        ["RangedCombatArm"] = 51, ["RangedCombatShoot"] = 52, ["RangedCombatShoot_Tap"] = 53,
    };

    private const double Step = 1 / 60.0;

    private static Buttons New() => new(name => Bits.TryGetValue(name, out var bit) ? bit : null);

    private static bool Has(ulong bits, string name) => (bits >> Bits[name] & 1) != 0;

    private static List<ulong> Run(Buttons b, double seconds, double step = Step) =>
        Enumerable.Range(0, (int)Math.Round(seconds / step)).Select(_ => b.Next(step)).ToList();

    [Fact]
    public void ATapGivesItsTapBitOnlyAfterTheButtonIsUp()
    {
        var b = New();
        b.Press(Button.Attack);
        var down = Run(b, 0.1);
        Assert.All(down, x => Assert.True(Has(x, "MainhandAction") && Has(x, "RangedCombatShoot")));
        Assert.All(down, x => Assert.False(Has(x, "MainhandAction_Tap") || Has(x, "MainhandAction_Hold") || Has(x, "MainhandAction_Release")));
        b.Release(Button.Attack);
        var up = Run(b, 0.5);
        Assert.False(Has(up[0], "MainhandAction"));
        Assert.True(Has(up[0], "MainhandAction_Tap") && Has(up[0], "MainhandAction_Release"));
        Assert.InRange(up.Count(x => Has(x, "MainhandAction_Tap")), 14, 16);  // 0.25 s of 60 steps a second
        Assert.Equal(0UL, up[^1]);
        Assert.True(b.Quiet);
    }

    [Fact]
    public void AHeldButtonGivesItsHoldBitAndNoTap()
    {
        var b = New();
        b.Press(Button.Attack);
        var down = Run(b, 0.6);
        Assert.InRange(down.FindIndex(x => Has(x, "MainhandAction_Hold")), 15, 17);  // after 0.25 s
        Assert.True(Has(down[^1], "MainhandAction_Hold"));
        b.Release(Button.Attack);
        var up = Run(b, 0.3);
        Assert.True(Has(up[0], "MainhandAction_Release"));
        Assert.DoesNotContain(up, x => Has(x, "MainhandAction_Tap") || Has(x, "MainhandAction_Hold"));
    }

    [Fact]
    public void TheSkillButtonHasItsOwnTime()
    {
        var b = New();
        b.Press(Button.Special);
        Assert.DoesNotContain(Run(b, 0.5), x => Has(x, "SpecialAbility_Hold"));
        b.Release(Button.Special);
        Assert.True(Has(b.Next(Step), "SpecialAbility_Tap"));
    }

    [Theory]
    [InlineData(1 / 17.0)]  // a rented lab server
    [InlineData(1.5)]       // a server that stands still for a moment
    public void ATapStaysATapOnASlowServer(double step)
    {
        var b = New();
        b.Press(Button.Attack);
        b.Release(Button.Attack);  // both before the next step: the press is still seen
        Assert.True(Has(b.Next(step), "MainhandAction"));
        var up = b.Next(step);
        Assert.True(Has(up, "MainhandAction_Tap"));
        Assert.True(Has(b.Next(step), "MainhandAction_Tap"));
    }

    [Fact]
    public void OnlyTheButtonsOwnBitsAreTheirs()
    {
        var b = New();
        Assert.Equal(Bits.Values.Aggregate(0UL, (all, bit) => all | 1UL << bit), b.All);
        b.Press(Button.Guard);
        Assert.Equal(1UL << Bits["Block"], b.Next(Step));
    }

    [Fact]
    public void ABuildWithoutABitIsNamed()
    {
        var e = Assert.Throws<InvalidOperationException>(() => new Buttons(name => name == "MainhandAction_Tap" ? null : Bits[name]));
        Assert.Contains("MainhandAction_Tap", e.Message);
    }

    // ---- hits ----

    private static readonly HitLayout Layout = HitLayout.Of(
        name => new Dictionary<string, int?> { ["rootSourceId"] = 0, ["rootTargetId"] = 4, ["impactId"] = 8, ["healthChange"] = 12, ["staminaChange"] = 16, ["flags"] = 20, ["targetId"] = 24 }
            .GetValueOrDefault(name),
        name => new Dictionary<string, int?> { ["WasBlocked"] = 0, ["WasKillingBlow"] = 13, ["WasHealing"] = 14, ["WasTerrain"] = 15, ["WasBuilding"] = 16 }
            .GetValueOrDefault(name));

    private static byte[] Record(uint by, uint target, uint impact, int health, uint flags = 0, int stamina = 0, uint part = 0)
    {
        var data = new byte[28];
        var i = 0;
        foreach (var v in new[] { by, target, impact, (uint)health, (uint)stamina, flags, part }) BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4 * i++), v);
        return data;
    }

    [Fact]
    public void AHitIsWhatItTookFromItsTarget()
    {
        Assert.Equal(new Hit(16, 5021, 9, 31, 0, false, false), Hit.Read(Record(16, 5021, 9, -31), Layout));
        var guarded = Hit.Read(Record(5021, 16, 9, 0, flags: 1, stamina: -12), Layout)!.Value;
        Assert.True(guarded is { Blocked: true, Damage: 0, Stamina: 12 });
    }

    [Fact]
    public void AHitCountsForTheCreatureAndForWhatItLandedOnWhenThatHasNoRoot()
    {
        Assert.Equal(5021u, Hit.Read(Record(16, 5021, 9, -31, part: 5030), Layout)!.Value.Target);
        Assert.Equal(5030u, Hit.Read(Record(16, 0, 9, -31, part: 5030), Layout)!.Value.Target);
    }

    [Theory]
    [InlineData(14)]  // a heal
    [InlineData(15)]  // terrain
    [InlineData(16)]  // a building
    public void WhatIsNoBlowOnACreatureIsNoHit(int flag) => Assert.Null(Hit.Read(Record(16, 5021, 9, -31, 1u << flag), Layout));

    [Fact]
    public void AWeakSpotAndItsCreatureAreOneHitAndTwoCreaturesAreTwo()
    {
        Hit[] step = [new(16, 5021, 9, 10, 0, false, false), new(16, 5021, 9, 31, 0, false, false), new(16, 5022, 9, 31, 0, false, false), new(16, 5021, 10, 5, 0, false, false)];
        Assert.Equal([31, 31, 5], Hit.PerBlow(step).Select(h => h.Damage));
    }

    [Fact]
    public void ABuildWithoutAHitFieldIsNamed()
    {
        var e = Assert.Throws<InvalidOperationException>(() => HitLayout.Of(name => name == "healthChange" ? null : 0, _ => 1));
        Assert.Contains("healthChange", e.Message);
    }

    // ---- events ----

    private static (EventLog Log, List<string> Lines) NewLog()
    {
        var lines = new List<string>();
        return (new EventLog(lines.Add, () => new DateTime(2026, 12, 25, 4, 15, 51, 120, DateTimeKind.Utc)) { Step = 18234 }, lines);
    }

    [Fact]
    public void AnEventIsOneLineWithItsStepAndTime()
    {
        var (log, lines) = NewLog();
        Assert.Equal(1, log.Add("hit.done", new() { ["by"] = 16, ["damage"] = 31 }));
        Assert.Equal("""{"event":"hit.done","step":18234,"utc":"2026-12-25T04:15:51.120Z","by":16,"damage":31}""" + "\n", Assert.Single(lines));
    }

    [Theory]
    [InlineData("done", null)]
    [InlineData("Part.Done", null)]
    [InlineData("part-moves.done", "step")]
    public void AnEventNoScenarioCouldUseIsRefused(string name, string? field)
    {
        var (log, lines) = NewLog();
        Assert.Throws<ArgumentException>(() => log.Add(name, field is null ? null : new() { [field] = 1 }));
        Assert.Empty(lines);
    }

    // a refused name throws in the step that raises it, and five such steps end the mod
    [Fact]
    public void EveryEventTheAgentRaisesHasANameTheLogTakes()
    {
        var names = Directory.GetFiles(AgentSources(), "*.cs").SelectMany(f => Regex.Matches(File.ReadAllText(f), "Raise\\(\"([^\"]+)\"")).Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Superset(new HashSet<string> { "mark", "fault", "hit.done", "swing.done", "bot.left" }, names);
        var (log, lines) = NewLog();
        foreach (var name in names) log.Add(name);
        Assert.Equal(names.Count, lines.Count);
    }

    private static string AgentSources([CallerFilePath] string self = "") =>
        Path.Combine(Path.GetDirectoryName(self)!, "..", "..", "..", "mods", "tests", "lab-agent");

    [Fact]
    public void AWaitCountsWhatCameBeforeItWasAskedAndNothingOlder()
    {
        var (log, _) = NewLog();
        log.Add("hit.done", new() { ["target"] = 5021u });
        log.Add("hit.done", new() { ["target"] = 5021u });
        log.Add("hit.done", new() { ["target"] = 7u });
        var wait = new EventWait(["hit.done"], (JsonObject)JsonNode.Parse("""{"target": 5021}""")!, 2, since: 1, within: 10);
        Assert.Null(wait.Look(log, 0));
        log.Add("hit.done", new() { ["target"] = 5021.0 });
        var answer = wait.Look(log, 1)!;
        Assert.Equal([2, 4], answer["events"]!.AsArray().Select(e => (long)e!["n"]!));
        Assert.Equal(4, (long)answer["last"]!);
    }

    [Fact]
    public void AWaitTakesTheFirstOfSeveralNames()
    {
        var (log, _) = NewLog();
        log.Add("bot.left", new() { ["bot"] = 1 });
        var wait = new EventWait(["bot.spawned", "bot.left"], new() { ["bot"] = 1 }, 1, since: 0, within: 10);
        Assert.Equal("bot.left", (string)wait.Look(log, 0)!["events"]![0]!["event"]!);
    }

    [Fact]
    public void AWaitInVainSaysWhatCameInstead()
    {
        var (log, _) = NewLog();
        log.Add("swing.done", new() { ["hits"] = 0 });
        var wait = new EventWait(["hit.done"], null, 3, since: 0, within: 2);
        Assert.Null(wait.Look(log, 1));
        var answer = wait.Look(log, 1)!;
        Assert.False((bool)answer["ok"]!);
        Assert.True((bool)answer["timeout"]!);
        Assert.Contains("0 of 3", (string)answer["error"]!);
        Assert.Contains("swing.done (step 18234)", (string)answer["error"]!);
    }

    [Fact]
    public void ALongLabForgetsTheOldestEventsAndKeepsTheirNumbers()
    {
        var (log, lines) = NewLog();
        for (var i = 0; i <= EventLog.Kept; i++) log.Add("mark.one");
        Assert.Equal(EventLog.Kept + 1, log.Last);
        Assert.Equal(EventLog.Kept + 1, lines.Count);
        Assert.Equal(EventLog.Kept / 10 + 1, log.After(0).First().N);
        Assert.Equal(EventLog.Kept + 1, log.After(EventLog.Kept).Single().N);
        Assert.Equal(EventLog.Kept / 10, log.Forgotten(0));
        Assert.Null(log.Forgotten(EventLog.Kept / 10));
        var error = (string)new EventWait(["bot.spawned"], null, 1, since: 0, within: 0).Look(log, 0)!["error"]!;
        Assert.Contains($"up to event {EventLog.Kept / 10} are only in events.jsonl", error);
    }

    [Fact]
    public void ALogThatGoesOnInItsFileGoesOnCounting()
    {
        var log = new EventLog(_ => { }, () => default, before: 7);
        Assert.Equal(8, log.Add("world.running"));
        Assert.Equal(8, log.After(0).Single().N);
        Assert.Null(log.Forgotten(0));  // nothing of this start is gone
    }

    [Fact]
    public void ANumberNoEventHasHadYetIsRefused()
    {
        var (log, _) = NewLog();
        log.Add("hit.done");
        Assert.Equal(1, log.Known(1));
        Assert.Contains("the last is 1", Assert.Throws<ArgumentException>(() => log.Known(2)).Message);
    }

    // ---- the action bar ----

    private static (int, bool)? Place(uint item, uint[] bars, params (uint Bar, int Index, uint Item)[] held) =>
        ActionBar.PlaceFor(item, bars, (bar, index) => held.FirstOrDefault(h => h.Bar == bar && h.Index == index).Item);

    [Fact]
    public void AWeaponGoesToTheFirstEmptySlotAndIsFoundAgainOnTheSecondBar()
    {
        Assert.Equal((2, false), Place(7, [40, 41], (40, 0, 1), (40, 1, 2)));
        Assert.Equal((11, true), Place(7, [40, 41], (40, 0, 1), (41, 3, 7)));
        Assert.Equal((8, false), Place(7, [0, 41]));  // a character without the first bar
    }

    [Fact]
    public void AFullActionBarHasNoPlace()
    {
        var full = Enumerable.Range(0, 8).Select(i => (40u, i, 1u)).ToArray();
        Assert.Null(Place(7, [40, 0], full));
        Assert.Null(Place(7, [0, 0]));
        Assert.Equal((5, true), Place(7, [40, 0], [.. full.Where(f => f.i != 5), (40u, 5, 7u)]));
    }
}
