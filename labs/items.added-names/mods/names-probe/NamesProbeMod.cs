// Lab probe: does an added item answer with its own name and description at the first ask, and by its new state at the next ask
// after a change? Items: one added here through the registry (names-probe:lance), two of the data mod names-pack (a registry add,
// names-pack:lamp, and an items add, Kiln_Lab_Names_Jar), and one of the game's. It renames names-pack's items in the pack's own
// files, reloads the pack and then unloads it. Lines: "names-probe: ASK|RELOAD|UNLOAD|DONE|FAILED ...". It judges nothing.
using System.Text.Json.Nodes;
using Kiln;
using Kiln.Registry;
using DataRegistry = Kiln.Registry.Registry;

namespace NamesProbe;

public sealed class NamesProbeMod : Mod
{
    private const string Wood = "game:material_t1_wood_logs";
    private const string Lance = "names-probe:lance", Lamp = "names-pack:lamp", Jar = "Kiln_Lab_Names_Jar", Logs = "Material_T1_Wood_Logs";

    private void Say(string kind, JsonObject data) => Log.Info($"names-probe: {kind} {data.ToJsonString()}");

    public override void OnRegistry(RegistryContext context) => DataRegistry.For(context).Add(view =>
        view.Items.AddLike(new(Lance), new(Wood),
            new RegistryTexts
            {
                Name = new("Probe Lance") { ["de"] = "Probelanze" },
                Description = new("A lance of the probe.") { ["de"] = "Eine Lanze zur Probe." },
            }, item => item.MaxStack = 3));

    private ulong _readyGen;

    public override void OnLoad()
    {
        Content.OnReady(ev => { if (ev.Generation > _readyGen) _readyGen = ev.Generation; });
        _ = Run();
    }

    private static bool Running => Content.Ready && Saves.WorldDataReady && Saves.Status?.State == "running";

    private static ContentDefinition? Def(string item)
    {
        if (item == Logs) return null;
        foreach (var d in NewContent.Definitions())
        {
            if (d.Kind != ContentKind.Items) continue;
            if (d.Name == item) return d;
            if (d.DefinitionJson is { } json && JsonNode.Parse(json)?["registryId"]?.GetValue<string>() == item) return d;
        }
        return null;
    }

    private static uint Id(string item) => item == Logs ? (Content.Items.Get(Logs)?.Id ?? 0) : (Def(item)?.Id ?? 0);

    // the id of the first listing is kept: a later ask is about the item a player already holds, listed or not
    private readonly Dictionary<string, uint> _ids = [];

    private void Ask(string when, string item, uint id)
    {
        var def = Def(item);
        Say("ASK", new JsonObject
        {
            ["when"] = when, ["item"] = item, ["listed"] = Id(item) != 0, ["before"] = !Running,
            ["state"] = def?.State,
            ["name"] = id == 0 ? null : Items.DisplayName(new ItemId(id)),
            ["nameDe"] = id == 0 ? null : Items.DisplayNameIn(new ItemId(id), "de"),
            ["desc"] = id == 0 ? null : Items.DescriptionIn(new ItemId(id), null),
            ["descDe"] = id == 0 ? null : Items.DescriptionIn(new ItemId(id), "de"),
        });
    }

    private void AskAll(string when)
    {
        foreach (var item in new[] { Lance, Lamp, Jar, Logs }) Ask(when, item, _ids[item]);
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private ulong CurrentGen() => Math.Max(Content.Status()?.Generation ?? 0, _readyGen);

    private async Task WaitForPackApply(ulong beforeGen)
    {
        for (var i = 0; i < 600; i++)
        {
            if (CurrentGen() > beforeGen) return;
            await Context.Scheduler.NextTick();
        }
        throw new InvalidOperationException($"content generation stayed at {CurrentGen()} (wanted > {beforeGen})");
    }

    private async Task Run()
    {
        var savedFiles = new List<(string Path, byte[] Bytes)>();
        try
        {
            try
            {
                // each item's first ask is at the first moment it is listed
                var waiting = new List<string> { Lance, Lamp, Jar, Logs };
                for (var tick = 0; waiting.Count > 0; tick++)
                {
                    foreach (var item in waiting.ToArray())
                    {
                        var id = Id(item);
                        if (id == 0) continue;
                        _ids[item] = id;
                        Ask("first", item, id);
                        waiting.Remove(item);
                    }
                    if (waiting.Count == 0) break;
                    if (tick > 3000) throw new InvalidOperationException($"never listed: {string.Join(", ", waiting)}");
                    await Context.Scheduler.NextTick();
                }
                while (!Running) await Context.Scheduler.NextTick();
                await Steps(2);
                AskAll("world");

                var folder = Mods.Get("names-pack")?.Directory ?? throw new InvalidOperationException("names-pack is not loaded");
                foreach (var file in Directory.GetFiles(Path.Combine(folder, "content"), "*.json"))
                {
                    savedFiles.Add((file, File.ReadAllBytes(file)));
                    File.WriteAllText(file, File.ReadAllText(file).Replace("Pack Jar", "Renamed Jar").Replace("Pack Lamp", "Renamed Lamp")
                        .Replace("Packlampe", "Neue Lampe"));
                }
                var genBeforeReload = CurrentGen();
                var reload = await Mods.ReloadAsync("names-pack");
                Say("RELOAD", new JsonObject { ["ok"] = reload.Ok, ["message"] = reload.Message });
                if (reload.Ok) await WaitForPackApply(genBeforeReload);
                AskAll("reloaded");
                await Steps(100);
                AskAll("reloaded-later");

                var genBeforeUnload = CurrentGen();
                var unload = await Mods.UnloadAsync("names-pack");
                Say("UNLOAD", new JsonObject { ["ok"] = unload.Ok, ["message"] = unload.Message });
                if (unload.Ok) await WaitForPackApply(genBeforeUnload);
                AskAll("removed");
                await Steps(100);
                AskAll("removed-later");
            }
            finally
            {
                foreach (var (path, bytes) in savedFiles)
                    File.WriteAllBytes(path, bytes);
            }
            Log.Info("names-probe: DONE");
        }
        catch (Exception e) { Log.Error($"names-probe: FAILED {e}"); }
    }
}
