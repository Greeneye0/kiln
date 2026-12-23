// SPDX-License-Identifier: MIT
using System.Text.Json;
using Kiln;

namespace TemplateRoomTest;

/// <summary>
/// What a restart keeps of a mod's templates, by the place of the template in the world's table. The game writes props and animals
/// into the save only inside a base (docs/re/spawn.md "Persistence"), so the first start founds one with a flame altar and
/// puts everything in it. Three kinds (a barrel, a wild goat, a farm goat), each as the game's own template (the control)
/// and as mod clones: <c>early</c> (defined first in OnLoad, below place 13,000), <c>behind</c> (OnLoad, after the
/// <c>Clones</c>, past 13,000) and <c>running</c> (made while the world runs, past 13,000; in OnLoad from the next start
/// on). A clone must fare as the control of its kind does. Two more, for what the game does by itself: the game's own barrel outside
/// every base, and a clone that is always defined after the world was loaded (<c>late</c>); neither comes back.
/// Start 1 places the control, early and outside; the first start with the larger table places the others; every start looks for
/// all that earlier starts placed.
/// </summary>
public sealed partial class TemplateRoomTestMod
{
    private static readonly (string Name, string Base)[] Kinds =
        [("barrel", Barrel), ("wild goat", "Animal_Wildlife_T1_Goat_AG2"), ("farm goat", "PLACEMENT_HELPER_T1_Animal_Farm_Goat")];
    private const int Early = 1, Behind = 2, Running = 3, Late = 4;
    private static readonly string[] Groups = ["control", "early", "behind", "running", "late"];
    private static readonly WorldPosition BaseAt = new(3800, 835, 1500);
    private static readonly WorldPosition Outside = new(3865.8, 833.0, 1433.8);

    private sealed record Witness(string Group, int Kind, Guid Template, double X, double Y, double Z, int Start);

    private sealed class WitnessFile
    {
        public int Starts { get; set; }
        public bool RunningMade { get; set; }
        public List<Witness> Placed { get; set; } = [];
    }

    private WitnessFile _file = new();
    private string FilePath => Path.Combine(Context.DataDirectory, "witnesses.json");

    private static Guid CloneOf(int group, int kind) => Guid.Parse($"7e57ab1e-7e40-4d1a-8c00-ffffffff{group:x2}{kind:x2}");

    private void ReadWitnesses()
    {
        if (File.Exists(FilePath)) _file = JsonSerializer.Deserialize<WitnessFile>(File.ReadAllText(FilePath)) ?? new();
    }

    private void WriteWitnesses()
    {
        Directory.CreateDirectory(Context.DataDirectory);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(_file));
    }

    private static Guid[] Group(int group) => Enumerable.Range(0, Kinds.Length).Select(k => CloneOf(group, k)).ToArray();

    private static void DefineGroup(int group)
    {
        for (var k = 0; k < Kinds.Length; k++)
            Content.Templates.Define(new GameDataClone
            {
                Guid = CloneOf(group, k), Name = $"Kiln_TemplateRoom_{Groups[group]}_{Kinds[k].Name.Replace(' ', '_')}", Base = Kinds[k].Base,
            });
    }

    private async Task<bool> Registered(IReadOnlyCollection<Guid> wanted, string what)
    {
        List<GameDataDefinition> made = [];
        await Until(() =>
        {
            made = Content.GameDataDefinitions().Where(d => wanted.Contains(d.Guid)).ToList();
            return made.Count == wanted.Count && made.All(Settled);
        }, 600);
        var ok = made.Count == wanted.Count && made.All(d => d.State == "registered");
        Expect(ok, $"{what} registered ({string.Join(", ", made.Select(d => $"{d.Name} {d.State} {d.Error}".TrimEnd()))})");
        return ok;
    }

    private static uint Used()
    {
        var b = Content.Templates.GetCreatureBudget().Budget;
        return b.GameUsed + b.KilnUsed + b.Reserved;
    }

    private async Task Witnesses(int places, int clones)
    {
        if (!await Until(() => Spawn.WorldRunning, 3000))
        {
            Expect(false, "the world runs");
            return;
        }
        var start = ++_file.Starts;
        var home = await Home(start);
        if (home is null) return;
        if (_file.Placed.Any(w => w.Group == "late")) await Registered([DefineLate()], "the clone that is always defined late");
        if (start > 1) await Look(start);

        if (start == 1)
        {
            if (!await Registered(Group(Early), "the early clones")) return;
            await Place("control", Kinds.Select(k => Spawn.Lookup(k.Base)?.Id ?? Guid.Empty).ToArray(), -8, start, home);
            await Place("early", Group(Early), -4, start, home);
            await Put("outside", 0, Spawn.Lookup(Barrel)!.Id, Outside, start, home);
        }
        else if (places > 13000 && !_file.RunningMade)
        {
            // clones register in the order they are defined: the game's own, early, Clones, behind
            if (!await Registered(Group(Behind), "the behind clones")) return;
            var before = Used();
            Expect(before >= 13000 + (uint)Kinds.Length, $"they hold places past the game's 13000 (the last is {before})");
            await Place("behind", Group(Behind), 4, start, home);
            DefineGroup(Running);
            if (await Registered(Group(Running), $"the clones made while the world runs, places {before + 1} and on,"))
            {
                _file.RunningMade = true;
                await Place("running", Group(Running), 8, start, home);
            }
            if (DefineLate() is var late && await Registered([late], "the clone that is always defined late"))
                await Put("late", 0, late, BaseAt with { X = BaseAt.X + 6, Z = BaseAt.Z - 8 }, start, home);
        }

        await Until(() => false, 60);  // the game gathers what changed before a save writes it
        var saved = await Saves.Request();
        Expect(saved.Success, $"start {start}: the world is saved (revision {saved.Revision} {saved.Error})");
        WriteWitnesses();
        Log.Info($"template-room-test: start {start} done with {places} places, {clones} clones, {_file.Placed.Count} witnesses placed so far");
    }

    private static Guid DefineLate()
    {
        var guid = CloneOf(Late, 0);
        Content.Templates.Define(new GameDataClone { Guid = guid, Name = "Kiln_TemplateRoom_late_barrel", Base = Barrel });
        return guid;
    }

    /// <summary>The test's base: a saved flame altar of the first start, later the zone it has after the load.</summary>
    private async Task<PlayerBase?> Home(int start)
    {
        if (start == 1)
        {
            var altar = await Spawn.Entity("Home_Base_FlameAltar", BaseAt, 0, new SpawnOptions { Tag = "template-room-test" });
            Log.Info($"template-room-test: a flame altar at {BaseAt}: {altar}");
        }
        PlayerBase? home = null;
        await Until(() => (home = Build.Bases.FirstOrDefault(b => b.Half.X > 0 && b.Contains(BaseAt))) is not null, 1800);
        Expect(home is { Abandoned: false }, $"start {start}: the flame altar's base is there " +
            $"({(home is null ? $"none, {Build.Bases.Count} zones" : $"altar {home.Altar}, centre {home.Center}, half {home.Half}, abandoned {home.Abandoned}")})");
        return home;
    }

    private async Task Place(string group, Guid[] templates, double dz, int start, PlayerBase home)
    {
        for (var k = 0; k < Kinds.Length; k++)
            await Put(group, k, templates[k], BaseAt with { X = BaseAt.X - 6 + 4 * k, Z = BaseAt.Z + dz }, start, home);
    }

    private async Task Put(string group, int kind, Guid template, WorldPosition at, int start, PlayerBase home)
    {
        var name = $"{group} {Kinds[kind].Name}";
        if (Spawn.Template(template) is not { LoadedByGame: true } t)
        {
            Expect(false, $"the game has the template of the {name} ({template})");
            return;
        }
        var e = await Spawn.Entity(template, at, 0, new SpawnOptions { Tag = "template-room-test" });
        await Until(() => false, 10);
        var there = !e.IsNone && Spawn.Exists(e);
        Expect(there && home.Contains(at) == (group != "outside"), $"placed: {name} {e} ({t.Name} {template}, family {t.Family}, never saved {t.NeverSaved}, " +
            $"expires {t.Expires}) at {at}, in the base: {home.Contains(at)}");
        if (there) _file.Placed.Add(new Witness(group, kind, template, at.X, at.Y, at.Z, start));
    }

    // A goat may have taken some steps; the clones' templates are nobody else's, the game's own are looked for near their place.
    private static int Count(Witness w) =>
        Spawn.Find(w.Template, new WorldPosition(w.X, w.Y, w.Z), w.Kind == 0 ? 1.0 : 12.0).Count;

    private async Task Look(int start)
    {
        await Until(() => _file.Placed.Where(w => w.Group is not ("outside" or "late")).All(w => Count(w) > 0), 300);
        var control = _file.Placed.Where(w => w.Group == "control").ToDictionary(w => w.Kind, w => Count(w) > 0);
        foreach (var w in _file.Placed)
        {
            var back = Count(w) > 0;
            var where = Spawn.Find(w.Template).Select(e => World.Position(e)).OfType<WorldPosition>().Take(3);
            var line = $"start {start}: {w.Group} {Kinds[w.Kind].Name} of start {w.Start} {(back ? "is back" : "is GONE")} " +
                       $"({Spawn.Find(w.Template).Count} of its template in the world{string.Concat(where.Select(p => $", {p}"))})";
            if (w.Group is "outside" or "late") Expect(!back, line + ", as expected");
            else if (w.Group == "control" && w.Kind != 0) Log.Info($"template-room-test: CONTROL {line}");
            else if (w.Group == "control") Expect(back, line);
            else Expect(back == control.GetValueOrDefault(w.Kind), line + $"; the game's own {(control.GetValueOrDefault(w.Kind) ? "is back" : "is GONE")}");
        }
    }
}
