// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Kiln;

namespace SequenceRoomTest;

/// <summary>
/// The sequence room in a real server (0.2.0-dev.33.29). 2,400 sequence clones defined in OnLoad register at world load,
/// where the game's list (2,170 sequences, room for 4,096) must grow; 4,000 more defined when content is ready have to wait
/// for the world's next step and grow it again. A Vukah clone's hurt and death sequences are clones defined after all of
/// them; the Vukah is spawned, hurt and killed. Checked: every definition registered, the list grown, the sequence budget,
/// and the server going on. What a creature plays is only seen in a client.
/// </summary>
public sealed class SequenceRoomTestMod : Mod
{
    private const int AtLoad = 2400, Later = 4000;
    private const string Base = "Attack_Player_Staff_FixedAnim_Fireball_fast";
    private const string Vukah = "Enemy_Vukah_Melee";
    private static readonly Guid CloneTemplate = Guid.Parse("7e57ab1e-5e9a-4d1a-8b01-000000000001");
    private static readonly WorldPosition Pos = new(3865.8, 833.0, 1433.8);
    private readonly List<Guid> _sequences = [];
    private readonly List<Guid> _deaths = [];
    private readonly List<EntityId> _died = [];
    private int _pass, _fail;

    private static Guid GuidOf(int i) => Guid.Parse($"7e57ab1e-5e9a-4d1a-8b00-{i:x12}");

    public override void OnLoad()
    {
        Log.Info($"sequence-room-test: OnLoad (gamedata {(Content.GameDataAvailable ? "available" : "MISSING")})");
        if (!Content.GameDataAvailable) return;
        Events.On<EntityDeathEvent>(e => _died.Add(e.Victim));
        for (var i = 0; i < AtLoad; i++) Clone(i, Base);
        Log.Info($"sequence-room-test: defined {AtLoad} sequence clones for world load");
        Content.OnReady(e => { _ = Run(); });
    }

    private void Clone(int i, string from)
    {
        try
        {
            Content.Sequences.Define(new GameDataClone { Guid = GuidOf(i), Name = $"Kiln_SeqRoom_{i:0000}", Base = from });
            _sequences.Add(GuidOf(i));
        }
        catch (ArgumentException e)
        {
            Log.Warn($"sequence-room-test: sequence {i} refused at Define: {e.Message}");
        }
    }

    private void Expect(bool ok, string what)
    {
        if (ok) _pass++; else _fail++;
        Log.Info($"sequence-room-test: {(ok ? "PASS" : "FAIL")} {what}");
    }

    private async Task Run()
    {
        try
        {
            for (var i = 0; i < Later; i++) Clone(AtLoad + i, Base);
            var creature = DefineCreature();
            await Settled();
            var mine = _sequences.ToHashSet();
            var defs = Content.GameDataDefinitions().Where(d => mine.Contains(d.Guid)).ToList();
            var states = string.Join(", ", defs.GroupBy(d => d.State).Select(g => $"{g.Key} {g.Count()}"));
            Expect(defs.Count == mine.Count && defs.Count >= AtLoad + Later, $"all {mine.Count} sequence definitions are listed ({defs.Count})");
            Expect(defs.All(d => d.State == "registered"), $"every sequence registered ({states})");
            foreach (var d in defs.Where(d => d.State != "registered").Take(3)) Log.Warn($"sequence-room-test: {d.Name}: {d.State}: {d.Error}");
            Expect(Content.Sequences.Get(_sequences[^1].ToString()) != null, "the sequences registry finds the last one");
            CheckList();
            await CheckBudget();
            if (creature) await CheckCreature();
        }
        catch (Exception e)
        {
            Expect(false, $"the test ran through: {e.GetType().Name}: {e.Message}");
        }
        Log.Info($"sequence-room-test done: {_pass} PASS, {_fail} FAIL");
    }

    /// <summary>A Vukah clone whose hit reactions and death are sequence clones of its own, defined after the thousands.</summary>
    private bool DefineCreature()
    {
        var t = Content.Templates.Get(Vukah);
        if (t == null)
        {
            Expect(false, $"the template {Vukah} reads");
            return false;
        }
        var paths = new List<string> { "Actor.deathSequence" };
        if (Value(t.GetJson("HitReactionBehavior")) is JsonObject hits)
            paths.AddRange(hits.Where(h => h.Value is JsonObject o && o.ContainsKey("hitSequence")).Select(h => $"HitReactionBehavior.{h.Key}.hitSequence"));
        var clones = new Dictionary<Guid, Guid>();
        var clone = new GameDataClone { Guid = CloneTemplate, Name = "Kiln_SeqRoom_Vukah", Base = Vukah };
        foreach (var path in paths)
        {
            if (!Guid.TryParse(t.Get(path).ToString(), out var from) || from == Guid.Empty) continue;
            if (!clones.TryGetValue(from, out var own))
            {
                var i = AtLoad + Later + clones.Count;
                Clone(i, from.ToString());
                own = clones[from] = GuidOf(i);
            }
            clone.Fields[path] = JsonValue.Create(own.ToString());
            if (path == "Actor.deathSequence") _deaths.Add(own);
        }
        Expect(_deaths.Count == 1 && clone.Fields.Count > 1, $"the Vukah names a death and {clone.Fields.Count - 1} hit sequence(s)");
        Content.Templates.Define(clone);
        return true;
    }

    private static JsonNode? Value(JsonNode? j) => j is JsonObject o && o.ContainsKey("value") && o.ContainsKey("path") ? o["value"] : j;

    private async Task Settled()
    {
        var mine = _sequences.ToHashSet();
        for (var t = 0; t < 900; t++)
        {
            var defs = Content.GameDataDefinitions().Where(d => mine.Contains(d.Guid) || d.Guid == CloneTemplate).ToList();
            if (defs.Count > mine.Count && defs.All(d => d.State is "registered" or "error")) return;
            await Context.Scheduler.NextTick();
        }
    }

    private void CheckList()
    {
        var room = JsonNode.Parse(Content.GameDataStatus())?["clones"]?["sequenceRoom"];
        Log.Info($"sequence-room-test: sequence room {room?.ToJsonString()}");
        var server = room?["worlds"]?.AsArray().FirstOrDefault(w => (string?)w?["world"] == "server");
        Expect(room?["canGrow"]?.GetValue<bool>() == true, $"the action sequence list can grow on this build ({room?["why"]})");
        var slots = server?["slots"]?.GetValue<long>() ?? 0;
        var used = server?["used"]?.GetValue<long>() ?? 0;
        var gameSlots = server?["gameSlots"]?.GetValue<long>() ?? 0;
        var grows = server?["grows"]?.GetValue<long>() ?? 0;
        Expect(server != null && slots > gameSlots && used <= slots / 2 && used >= _sequences.Count,
               $"the server world's list grew past the game's {gameSlots} slots ({slots} slots, {used} used, {grows} growths, load factor kept)");
    }

    private async Task CheckBudget()
    {
        CapacityQueryResult? b = null;
        for (var t = 0; t < 200; t++)
        {
            b = Content.Sequences.GetCreatureBudget();
            if (b.Ok && b.Budget.KilnUsed >= _sequences.Count) break;
            await Context.Scheduler.NextTick();
        }
        Expect(b is { Ok: true } && b.Budget.Capacity == 8388608 && b.Budget.Expanded && b.Budget.KilnUsed >= _sequences.Count,
               $"the sequence budget: {b?.Budget.Capacity} places, {b?.Budget.GameUsed} the game's, {b?.Budget.KilnUsed} mods', expanded {b?.Budget.Expanded} ({b?.Reason})");
    }

    private async Task CheckCreature()
    {
        var def = Content.GameDataDefinitions().FirstOrDefault(d => d.Guid == CloneTemplate);
        Expect(def?.State == "registered", $"the Vukah clone registered ({def?.State}: {def?.Error})");
        for (var t = 0; t < 3000 && !Spawn.WorldRunning; t++) await Context.Scheduler.NextTick();  // its save loads first
        var e = await Spawn.Entity("Kiln_SeqRoom_Vukah", Pos, 0, new SpawnOptions { Tag = "sequence-room-test", Flags = SpawnFlags.Transient });
        for (var t = 0; t < 100; t++) await Context.Scheduler.NextTick();
        var hurt = await Combat.Damage(e, 5);
        Expect(hurt.Applied, $"the creature takes a hit ({hurt.State}, health {hurt.HealthBefore} -> {hurt.HealthAfter})");
        for (var t = 0; t < 100; t++) await Context.Scheduler.NextTick();
        var killed = await Combat.Kill(e);
        Expect(killed.Applied, $"and a killing blow ({killed.State}, health {killed.HealthBefore} -> {killed.HealthAfter})");
        for (var t = 0; t < 200; t++) await Context.Scheduler.NextTick();
        Expect(_died.Contains(e), "it died");
        Expect(Content.Sequences.Get(_deaths[0].ToString()) != null, "its death sequence is still registered; the server goes on");
    }
}
