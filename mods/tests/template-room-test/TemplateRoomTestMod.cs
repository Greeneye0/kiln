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
}

/// <summary>
/// The template room in a real server: <c>Clones</c> clones of a barrel defined in OnLoad. A server makes its world before the
/// mods load, so its first start with them has the game's 13,000 places (<c>Places</c> 13000), and the next one the larger
/// table. Every clone is registered or, past the table's places, refused by name. In the larger table two
/// more clones (a barrel and an animal) are then defined while the world runs, which puts them at the end of the table, past
/// place 13,000; one of each is spawned. On the next boot of the same world (the marker file in the mod's data folder) they
/// are defined in OnLoad, before the save is read, and looked for.
/// </summary>
public sealed class TemplateRoomTestMod : Mod
{
    private const string Barrel = "Prop_Deco_Steppeprops_Barrel_01";
    private static readonly string[] Animals =
        ["Animal_Wildlife_T1_Goat_AG2", "Animal_Wildlife_T2_Bunny_AG2", "Animal_Wildlife_T2_Catdeer_AG2", "Animal_Farm_Goat"];
    private static readonly Guid BarrelWitness = Guid.Parse("7e57ab1e-7e40-4d1a-8c00-ffffffff0001");
    private static readonly Guid AnimalWitness = Guid.Parse("7e57ab1e-7e40-4d1a-8c00-ffffffff0002");
    private static readonly WorldPosition Pos = new(3865.8, 833.0, 1433.8);

    private ModConfig<TemplateRoomTestConfig>? _config;
    private bool _restart;
    private string _animal = "";
    private int _pass, _fail;

    private static Guid GuidOf(int i) => Guid.Parse($"7e57ab1e-7e40-4d1a-8c00-{i:x12}");
    private string Marker => Path.Combine(Context.DataDirectory, "witness.txt");

    public override void OnLoad()
    {
        _config = Config.Register<TemplateRoomTestConfig>();
        var count = _config.Value.Clones;
        _restart = File.Exists(Marker);
        Log.Info($"template-room-test: OnLoad, boot {(_restart ? 2 : 1)}, {count} clones, {_config.Value.Places} places expected " +
                 $"(gamedata {(Content.GameDataAvailable ? "available" : "MISSING")})");
        if (!Content.GameDataAvailable) return;
        if (_restart)
        {
            var saved = File.ReadAllLines(Marker);
            _animal = saved.Length > 0 ? saved[0] : "";
            DefineWitnesses(_animal);
        }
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
        Log.Info($"template-room-test: defined {count} template clones ({refused} refused at Define)");
        Content.OnReady(e => { _ = Check(); });
    }

    private static void DefineWitnesses(string animal)
    {
        Content.Templates.Define(new GameDataClone { Guid = BarrelWitness, Name = "Kiln_TemplateRoom_Barrel", Base = Barrel });
        if (animal.Length > 0)
            Content.Templates.Define(new GameDataClone { Guid = AnimalWitness, Name = "Kiln_TemplateRoom_Animal", Base = animal });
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
        var witnesses = _restart ? (_animal.Length > 0 ? 2 : 1) : 0;
        if (count + witnesses <= free)
        {
            Expect(registered == count, $"every clone registered ({states})");
            var found = mine.Count(g => Spawn.Template(g) is { LoadedByGame: true });
            Log.Info($"template-room-test: kiln.spawn knows {found} of {count} clones as loaded by the game");
        }
        else
        {
            Expect(registered == free - witnesses, $"{free - witnesses} of {count} clones registered, the table's room ({registered})");
            var full = defs.Count(d => d.State == "error" && (d.Error?.Contains("template table is full") ?? false));
            Expect(full == count - registered, $"the other {count - registered} are refused, the table being full ({full})");
            foreach (var d in defs.Where(d => d.State == "error").Take(2)) Log.Info($"template-room-test: {d.Name}: {d.Error}");
            return;  // no room for the witnesses: this run is about what does not fit
        }

        if (_restart) await LookForWitnesses(places);
        else await MakeWitnesses(places);
    }

    private async Task MakeWitnesses(int places)
    {
        if (!await Until(() => Spawn.WorldRunning, 3000))
        {
            Expect(false, "the world runs");
            return;
        }
        var before = Content.Templates.GetCreatureBudget().Budget;
        var used = before.GameUsed + before.KilnUsed + before.Reserved;
        // a clone the game saves: an animal without the DoNotSave tag
        _animal = Animals.FirstOrDefault(n => Spawn.Lookup(n) is { LoadedByGame: true, NeverSaved: not true }) ?? "";
        DefineWitnesses(_animal);
        var wanted = _animal.Length > 0 ? new[] { BarrelWitness, AnimalWitness } : [BarrelWitness];
        if (_animal.Length == 0) Log.Info("template-room-test: no animal template this build saves: the barrel alone is the witness");
        List<GameDataDefinition> made = [];
        await Until(() =>
        {
            made = Content.GameDataDefinitions().Where(d => wanted.Contains(d.Guid)).ToList();
            return made.Count == wanted.Length && made.All(Settled);
        }, 600);
        var fit = used + (uint)wanted.Length <= (uint)places;
        Expect(made.Count == wanted.Length && made.All(d => d.State == "registered") == fit,
            $"the witnesses {(fit ? "registered" : "were refused")} ({string.Join(", ", made.Select(d => $"{d.Name} {d.State} {d.Error}"))})");
        if (!made.All(d => d.State == "registered")) return;
        // the table held `used` templates before: these sit behind them
        Expect(used >= 13000, $"their places are past the game's 13000 ({used + 1} and on)");

        var spawned = 0;
        foreach (var (guid, dx) in wanted.Select((g, i) => (g, 3.0 * (i + 1))))
        {
            var entity = await Spawn.Entity(guid, Pos with { X = Pos.X + dx }, 0, new SpawnOptions { Tag = "template-room-test" });
            await Until(() => false, 30);
            var there = !entity.IsNone && Spawn.Exists(entity);
            Expect(there, $"an entity of {Spawn.Template(guid)?.Name ?? guid.ToString()} is in the world ({entity})");
            if (there) spawned++;
        }
        if (spawned != wanted.Length) return;
        Directory.CreateDirectory(Context.DataDirectory);
        File.WriteAllLines(Marker, [_animal]);
        Log.Info("template-room-test: witnesses spawned; let the server save (30 s), stop it and start the same world again");
    }

    private async Task LookForWitnesses(int places)
    {
        await Until(() => Spawn.WorldRunning, 3000);
        var wanted = _animal.Length > 0 ? new[] { BarrelWitness, AnimalWitness } : [BarrelWitness];
        foreach (var guid in wanted)
        {
            var name = guid == BarrelWitness ? "barrel" : $"animal ({_animal})";
            var there = await Until(() => Spawn.Find(guid).Count > 0, 900);
            Expect(there, $"the {name} witness of boot 1 is still there ({Spawn.Find(guid).Count} of its template)");
        }
        Log.Info($"template-room-test: boot 2 done with {places} places");
    }
}
