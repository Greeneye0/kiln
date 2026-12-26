// SPDX-License-Identifier: MIT
// What a release must never lose: a chest in the world and a player's extra storage. A bot runs these commands, one or several in a row
// ("keep chest, ready, put 0 6, save"). Each writes what it did as one line "KIND {json}"; after the last one comes DONE, or FAILED and why one
// could not be done.
//   keep chest             founds a base when there is none, puts the game's small chest there and fills it         CHEST { at }
//   keep fill <item> <n>   that much more into the chest                                                           FILL { item, count }
//   keep ready             waits until the extra storage takes items (a new character's: from a world save on)      READY { saves }
//   keep put <from> <n>    n stacks into the extra storage, each another item: the pool's numbers from .. from+n-1  PUT { items, ids }
//   keep take <from> <n>   the same out of it again, gone; `items` are those that were there                       TAKE { items }
//   keep save              saves the world                                                                         SAVED { world, revision }
//   keep look              what is there now                                                                       LOOK { world, revision, chest, storage, ready, backpack }
// Items stand there by name with their count. The pool is every material that stacks, in the order of its id, so number 7 is the same item in
// each start; its count is 1 + number % 4.
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Kiln;

namespace GateKeeper;

public sealed class GateKeeperMod : Mod
{
    private const string Chest = "Prop_Decoration_T1_Storage_24";
    private static readonly (string Item, int Count)[] Fill = [("Material_T1_Wood_Logs", 23), ("Material_T1_Metal_Scraps", 3)];
    private const double LongestS = 40;  // Kiln waits up to 15 s for a player's own game before it gives the storage back
    private static readonly BuildOptions InBases = new() { Flags = BuildFlags.InBases };
    private PlayerStorage? _storage;
    private bool _busy;

    public override void OnLoad()
    {
        _storage = Items.RegisterPlayerStorage("kept", 64, StorageFilter.Any);
        Commands.Register("keep", Run, CommandPermission.Everyone, "chest|fill|ready|put|take|save|look", "lab: keeps things and says what is there");
    }

    private string ChestFile => Path.Combine(Context.DataDirectory, "chest.json");

    private void Say(string kind, JsonObject what) => Log.Info($"{kind} {what.ToJsonString()}");

    private void Run(CommandContext c)
    {
        var player = c.Source.IsPlayer ? c.Source.Player : throw new CommandException("a player's command");
        var asked = string.Join(' ', c.Args).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => x.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToList();
        if (asked.Count == 0) throw new CommandException("keep what?");
        if (_busy) throw new CommandException("the last command still runs");
        _busy = true;
        _ = Finish(async () =>
        {
            for (var n = 0; n < 600 && Items.All.Count == 0; n++) await Steps(1);  // a world that just began has no names of items yet
            foreach (var words in asked) await Do(player, words);
        });
    }

    private Task Do(EntityId player, string[] words) => words[0] switch
    {
        "chest" => PlaceChest(),
        "fill" => Into(words[1], int.Parse(words[2], CultureInfo.InvariantCulture)),
        "ready" => Ready(player),
        "put" => Move(player, words, true),
        "take" => Move(player, words, false),
        "save" => Save(),
        "look" => Look(player),
        _ => throw new ArgumentException($"keep {words[0]}: there is no such command"),
    };

    private async Task Finish(Func<Task> work)
    {
        try
        {
            await work();
            Log.Info("DONE");
        }
        catch (Exception e) { Log.Info($"FAILED {e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}"); }
        finally { _busy = false; }
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    // ---- the chest ----
    private async Task PlaceChest()
    {
        var at = await Base();
        var guid = (Content.Templates.Get(Chest) ?? throw new InvalidOperationException($"no template {Chest}")).Guid;
        var e = Build.PlaceProp(guid, new WorldPosition(at.X + 1, at.Y, at.Z + 5), null, 0, InBases);
        await Steps(30);
        var p = World.Position(e) ?? throw new InvalidOperationException("the chest was not placed");
        Directory.CreateDirectory(Context.DataDirectory);
        File.WriteAllText(ChestFile, new JsonObject { ["at"] = new JsonArray(p.X, p.Y, p.Z) }.ToJsonString());
        foreach (var (item, count) in Fill) await Give(e, item, count);
        Say("CHEST", new() { ["at"] = new JsonArray(p.X, p.Y, p.Z) });
    }

    private async Task Into(string item, int count)
    {
        await Give(TheChest() ?? throw new InvalidOperationException("the chest is not there"), item, count);
        Say("FILL", new() { ["item"] = item, ["count"] = count });
    }

    private static async Task Give(EntityId to, string item, int count)
    {
        var r = await Items.Give(to, item, count);
        if (r.Status != ItemsStatus.Done || r.Done != count) throw new InvalidOperationException($"{count} {item}: {r.Status}, {r.Done} came, {r.Message}");
    }

    /// <summary>The chest where it was put, or null.</summary>
    private EntityId? TheChest()
    {
        if (!File.Exists(ChestFile)) return null;
        var at = JsonNode.Parse(File.ReadAllText(ChestFile))!["at"]!;
        var guid = Content.Templates.Get(Chest)!.Guid;
        var found = Spawn.Find(guid, new WorldPosition((double)at[0]!, (double)at[1]!, (double)at[2]!), 0.5, 4).ToList();
        return found.Count == 1 ? found[0] : null;
    }

    private async Task<WorldPosition> Base()
    {
        if (!Build.Bases.Any(b => !b.Abandoned))
        {
            static bool IsBase(GameDataEntry t)
            {
                try { return t.GetJson("BaseIdComponent") != null; }
                catch (KeyNotFoundException) { return false; }
            }
            var altar = Content.Templates.Where(t => t.Name.Contains("Altar", StringComparison.OrdinalIgnoreCase) && IsBase(t)).OrderBy(t => t.Name, StringComparer.Ordinal).First();
            var e = Build.PlaceProp(altar.Guid, await Ground(3800, 1434), null, 0, new BuildOptions { Flags = BuildFlags.AllowAltars | BuildFlags.InBases });
            for (var n = 0; n < 600 && !Build.Bases.Any(b => b.Altar == e && !b.Abandoned); n++) await Steps(1);
        }
        var home = Build.Bases.First(b => !b.Abandoned);
        for (var n = 0; n < 600 && World.Position(home.Altar) is null; n++) await Steps(1);
        return World.Position(home.Altar) ?? throw new InvalidOperationException("the base's altar has no position");
    }

    private static async Task<WorldPosition> Ground(double x, double z)
    {
        var box = Build.BoxBetween(new WorldPosition(x, 700, z), new WorldPosition(x, 1100, z));
        var cells = await Build.ReadAsync(box);
        for (var y = box.SizeY - 1; y >= 0; y--)
            if (cells[box.Index(0, y, 0)] is { Fill: > 0, Material: > 0 and < 128 } c)
                return new WorldPosition(x, Build.CornerOf(new CellPos(box.X, box.Y + y, box.Z)).Y + c.Fill / 255.0 * 0.5 + 0.05, z);
        throw new InvalidOperationException($"no ground at {x}, {z}");
    }

    // ---- the extra storage ----
    private EntityId Holder(EntityId player)
    {
        var holder = _storage!.EntityOf(player);
        return holder.IsNone ? throw new InvalidOperationException($"the extra storage is not ready: {_storage.Status(player)}") : holder;
    }

    private async Task Ready(EntityId player)
    {
        var watch = Stopwatch.StartNew();
        for (var saves = 0; watch.Elapsed.TotalSeconds < LongestS; saves++)
        {
            for (var n = 0; n < 60 && !_storage!.IsReady(player); n++) await Steps(1);
            if (_storage!.IsReady(player))
            {
                Say("READY", new() { ["saves"] = saves });
                return;
            }
            await Saves.Request();
        }
        throw new InvalidOperationException($"the extra storage never got ready: {_storage!.Status(player)}");
    }

    private async Task Move(EntityId player, string[] words, bool into)
    {
        int from = int.Parse(words[1], CultureInfo.InvariantCulture), n = int.Parse(words[2], CultureInfo.InvariantCulture);
        var pool = Items.All.Where(i => i.MaxStack >= 4 && !i.IsGear && !i.IsBlueprint && i.Name.StartsWith("Material_", StringComparison.Ordinal)).OrderBy(i => i.Id.Value).ToList();
        if (pool.Count < from + n) throw new InvalidOperationException($"there are only {pool.Count} materials");
        var holder = Holder(player);
        JsonObject items = [], ids = [];
        for (var k = from; k < from + n; k++)
        {
            var count = 1 + k % 4;
            if (into)
            {
                var r = await Items.Give(holder, pool[k].Id, count, options: GiveOptions.AllOrNothing);
                if (!r.Succeeded) throw new InvalidOperationException($"{count} {pool[k].Name}: {r}");
            }
            else
            {
                var r = await Items.Take(holder, pool[k].Id, count);
                if (!r.Succeeded || r.Done != count) continue;  // it was not there: that is Kiln's answer and no failure of this mod
            }
            items[pool[k].Name] = count;
            ids[pool[k].Name] = pool[k].Id.Value;
        }
        Say(into ? "PUT" : "TAKE", new() { ["items"] = items, ["ids"] = ids });
    }

    // ---- what is there ----
    private async Task Save()
    {
        var r = await Saves.Request();
        if (!r.Success) throw new InvalidOperationException($"revision {r.Revision}: {r.Error}");
        Say("SAVED", new() { ["world"] = Saves.WorldId, ["revision"] = r.Revision });
    }

    private async Task Look(EntityId player)
    {
        await Steps(30);  // what was given a moment ago has arrived
        var ready = _storage!.IsReady(player);
        Say("LOOK", new()
        {
            ["world"] = Saves.WorldId, ["revision"] = Saves.Status?.Revision, ["chest"] = TheChest() is { } e ? Count(Items.Read(e)) : null,
            ["ready"] = ready, ["storage"] = ready ? Count(_storage.Read(player)) : null, ["backpack"] = Count(Items.Read(player)),
        });
    }

    private static JsonObject? Count(InventoryContents? at)
    {
        if (at is null) return null;
        var names = Items.All.GroupBy(i => i.Id.Value).ToDictionary(g => g.Key, g => g.First().Name);
        var found = new JsonObject();
        foreach (var s in at.Slots.Where(s => s.Count > 0))
        {
            var name = names.GetValueOrDefault(s.Item.Value, $"0x{s.Item.Value:x8}");
            found[name] = ((int?)found[name] ?? 0) + s.Count;
        }
        return found;
    }
}
