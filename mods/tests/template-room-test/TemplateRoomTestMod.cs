// SPDX-License-Identifier: MIT
using Kiln;

namespace TemplateRoomTest;

/// <summary>kiln/config/template-room-test.json.</summary>
public sealed class TemplateRoomTestConfig
{
    [Comment("Template clones to define at load. 600 fit the larger table; 5000 do not, and the rest are held back."), Range(0, 6000)]
    public int Clones { get; set; } = 600;

    [Comment("The places a world's table should have: 16384 with Kiln's larger table, 13000 with expandedRoom off in content.json and at a server's first start with these mods (its world is made before the mods load).")]
    public int Places { get; set; } = 16384;

    [Comment("Also place entities in a base and look for them after each restart (Witnesses.cs).")]
    public bool Witnesses { get; set; } = true;
}

/// <summary>
/// The template room in a real server: <c>Clones</c> clones of a barrel defined in OnLoad. A server makes its world before the
/// mods load, so its first start with them has the game's 13,000 places (<c>Places</c> 13000), and the next one the larger
/// table. Every clone is registered or, past the table's places, refused by name. Then Witnesses.cs: what a restart keeps
/// of entities whose templates sit below and past place 13,000, against the game's own.
/// </summary>
public sealed partial class TemplateRoomTestMod : Mod
{
    private const string Barrel = "Prop_Deco_Steppeprops_Barrel_01";

    private ModConfig<TemplateRoomTestConfig>? _config;
    private int _pass, _fail;

    private static Guid GuidOf(int i) => Guid.Parse($"7e57ab1e-7e40-4d1a-8c00-{i:x12}");

    public override void OnLoad()
    {
        _config = Config.Register<TemplateRoomTestConfig>();
        var count = _config.Value.Clones;
        ReadWitnesses();
        Log.Info($"template-room-test: OnLoad, start {_file.Starts + 1}, {count} clones, {_config.Value.Places} places expected " +
                 $"(gamedata {(Content.GameDataAvailable ? "available" : "MISSING")})");
        if (!Content.GameDataAvailable) return;
        if (_config.Value.Witnesses) DefineGroup(Early);
        var refused = 0;
        for (var i = 0; i < count; i++)
        {
            try
            {
                Content.Templates.Define(new GameDataClone { Guid = GuidOf(i), Name = $"Kiln_TemplateRoom_{i:00000}", Base = Barrel });
            }
            catch (ArgumentException e)
            {
                if (refused++ < 3) Log.Warn($"template-room-test: clone {i} refused at Define: {e.Message}");
            }
        }
        if (_config.Value.Witnesses) DefineGroup(Behind);
        if (_config.Value.Witnesses && _file.RunningMade) DefineGroup(Running);
        Log.Info($"template-room-test: defined {count} template clones ({refused} refused at Define)");
        Content.OnReady(e => { _ = Check(); });
    }

    private void Expect(bool ok, string what)
    {
        if (ok) _pass++; else _fail++;
        Log.Info($"template-room-test: {(ok ? "PASS" : "FAIL")} {what}");
    }

    private async Task<bool> Until(Func<bool> ok, int ticks)
    {
        for (var t = 0; t < ticks; t++)
        {
            if (ok()) return true;
            await Context.Scheduler.NextTick();
        }
        return ok();
    }

    private static bool Settled(GameDataDefinition d) => d.State is "registered" or "error";

    private async Task Check()
    {
        try { await Run(); }
        catch (Exception e) { Expect(false, $"the test threw {e.GetType().Name}: {e.Message}"); }
        Log.Info($"template-room-test done: {_pass} PASS, {_fail} FAIL");
    }

    private async Task Run()
    {
        var count = _config!.Value.Clones;
        var places = _config.Value.Places;
        var mine = Enumerable.Range(0, count).Select(GuidOf).ToHashSet();
        var witnesses = !_config.Value.Witnesses ? 0 : Kinds.Length * (_file.RunningMade ? 3 : 2);
        List<GameDataDefinition> defs = [];
        await Until(() =>
        {
            defs = Content.GameDataDefinitions().Where(d => mine.Contains(d.Guid)).ToList();
            return defs.Count == count && defs.All(Settled);
        }, 3000);
        var states = string.Join(", ", defs.GroupBy(d => d.State).Select(g => $"{g.Key} {g.Count()}"));
        Expect(defs.Count == count && defs.All(Settled), $"all {count} definitions are listed and settled ({defs.Count}: {states})");

        CapacityQueryResult? room = null;
        await Until(() => (room = Content.Templates.GetCreatureBudget()).Ok && room.Budget.Ready, 600);
        if (room is not { Ok: true } || !room.Budget.Ready)
        {
            Expect(false, $"the template budget is ready ({room?.Reason}, {room?.Budget.Readiness})");
            return;
        }
        var b = room.Budget;
        Log.Info($"template-room-test: the world's table: {b.Capacity} places, {b.GameUsed} the game's, {b.KilnUsed} Kiln mods', expanded {b.Expanded}");
        Expect(b.Capacity == places, $"the table has {places} places ({b.Capacity})");
        Expect(b.Expanded == (places > 13000), $"the budget says whether the table is the larger one ({b.Expanded})");

        var registered = defs.Count(d => d.State == "registered");
        var free = (int)b.Capacity - (int)b.GameUsed;
        if (count + witnesses <= free)
        {
            Expect(registered == count, $"every clone registered ({states})");
            var found = mine.Count(g => Spawn.Template(g) is { LoadedByGame: true });
            Log.Info($"template-room-test: kiln.spawn knows {found} of {count} clones as loaded by the game");
        }
        else
        {
            // in the order they are defined: the early witnesses first, the others after the clones
            var early = witnesses > 0 ? Kinds.Length : 0;
            Expect(registered == Math.Min(count, free - early), $"{Math.Min(count, free - early)} of {count} clones registered, the table's room ({registered})");
            var full = defs.Count(d => d.State == "error" && (d.Error?.Contains("template table is full") ?? false));
            Expect(full == count - registered, $"the other {count - registered} are refused, the table being full ({full})");
            foreach (var d in defs.Where(d => d.State == "error").Take(2)) Log.Info($"template-room-test: {d.Name}: {d.Error}");
        }

        if (witnesses > 0) await Witnesses(places, count);
    }
}
