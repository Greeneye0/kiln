// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Kiln;

namespace PerkRoomTest;

/// <summary>
/// The perk room in a real server (0.2.0-dev.33): 600 perk clones defined in OnLoad, so they register at world load,
/// where the game's perk list (372 perks, room for 512) must grow. At OnReady it waits for every one to settle, then checks
/// that all 600 registered, that the game finds them (<c>Content.Perks.Get</c>), and that the status shows the grown list; a few
/// steps later it checks that the table the growth replaced was freed by the game's own destroy and every perk is still found.
/// </summary>
public sealed class PerkRoomTestMod : Mod
{
    private const int Count = 600;
    private const string Base = "Perk_OnDamage_Dealt_Debuff_Poisoned_T2";
    private int _pass, _fail;

    private static Guid GuidOf(int i) => Guid.Parse($"7e57ab1e-9e4c-4d1a-8b00-{i:x12}");

    public override void OnLoad()
    {
        Log.Info($"perk-room-test: OnLoad (gamedata {(Content.GameDataAvailable ? "available" : "MISSING")})");
        if (!Content.GameDataAvailable) return;
        var refused = 0;
        for (var i = 0; i < Count; i++)
        {
            try
            {
                Content.Perks.Define(new GameDataClone { Guid = GuidOf(i), Name = $"Kiln_PerkRoom_{i:000}", Base = Base });
            }
            catch (ArgumentException e)
            {
                if (refused++ < 3) Log.Warn($"perk-room-test: perk {i} refused at Define: {e.Message}");
            }
        }
        Log.Info($"perk-room-test: defined {Count} perk clones ({refused} refused at Define)");
        Content.OnReady(e => { _ = Check(); });
    }

    private void Expect(bool ok, string what)
    {
        if (ok) _pass++; else _fail++;
        Log.Info($"perk-room-test: {(ok ? "PASS" : "FAIL")} {what}");
    }

    private async Task Check()
    {
        var mine = Enumerable.Range(0, Count).Select(GuidOf).ToHashSet();
        List<GameDataDefinition> defs = [];
        for (var t = 0; t < 600; t++)
        {
            defs = Content.GameDataDefinitions().Where(d => mine.Contains(d.Guid)).ToList();
            if (defs.Count == Count && defs.All(d => d.State is "registered" or "error")) break;
            await Context.Scheduler.NextTick();
        }
        var states = string.Join(", ", defs.GroupBy(d => d.State).Select(g => $"{g.Key} {g.Count()}"));
        Expect(defs.Count == Count, $"all {Count} definitions are listed ({defs.Count})");
        Expect(defs.All(d => d.State == "registered"), $"every perk registered ({states})");
        foreach (var d in defs.Where(d => d.State != "registered").Take(3)) Log.Warn($"perk-room-test: {d.Name}: {d.State}: {d.Error}");
        var found = mine.Count(g => Content.Perks.Get(g) != null);
        Expect(found == Count, $"the perks registry finds all {Count} ({found})");
        try
        {
            var room = JsonNode.Parse(Content.GameDataStatus())?["clones"]?["perkRoom"];
            Log.Info($"perk-room-test: perk room {room?.ToJsonString()}");
            var server = room?["worlds"]?.AsArray().FirstOrDefault(w => (string?)w?["world"] == "server");
            Expect(room?["canGrow"]?.GetValue<bool>() == true, "the perk list can grow on this build");
            var slots = server?["slots"]?.GetValue<long>() ?? 0;
            var used = server?["used"]?.GetValue<long>() ?? 0;
            var gameSlots = server?["gameSlots"]?.GetValue<long>() ?? 0;
            Expect(server != null && slots > gameSlots && used <= slots / 2 && used >= Count,
                   $"the server world's perk list grew past the game's {gameSlots} slots ({slots} slots, {used} used, load factor kept)");
        }
        catch (Exception e)
        {
            Expect(false, $"the status reads: {e.GetType().Name}: {e.Message}");
        }
        await CheckFreed(mine);
        Log.Info($"perk-room-test done: {_pass} PASS, {_fail} FAIL");
    }

    /// <summary>
    /// The table the growth replaced is freed by the game's own destroy at the world's next step: a few steps on, the status
    /// shows it freed (nothing kept), every perk is still found, and the server goes on (the bot of --bot-smoke joins after this).
    /// </summary>
    private async Task CheckFreed(HashSet<Guid> mine)
    {
        for (var t = 0; t < 50; t++) await Context.Scheduler.NextTick();
        try
        {
            var room = JsonNode.Parse(Content.GameDataStatus())?["clones"]?["perkRoom"];
            Log.Info($"perk-room-test: perk room after the free {room?.ToJsonString()}");
            var server = room?["worlds"]?.AsArray().FirstOrDefault(w => (string?)w?["world"] == "server");
            Expect(room?["canFree"]?.GetValue<bool>() == true, $"the replaced table can be freed on this build ({room?["freeWhy"]})");
            var kept = server?["keptBytes"]?.GetValue<long>() ?? -1;
            var freed = server?["freedBytes"]?.GetValue<long>() ?? 0;
            Expect(server != null && kept == 0 && freed > 0, $"the replaced table is freed by the game's own destroy ({freed} bytes freed, {kept} kept)");
        }
        catch (Exception e)
        {
            Expect(false, $"the status after the free reads: {e.GetType().Name}: {e.Message}");
        }
        var found = mine.Count(g => Content.Perks.Get(g) != null);
        Expect(found == Count, $"the perks registry still finds all {Count} after the free ({found})");
    }
}
