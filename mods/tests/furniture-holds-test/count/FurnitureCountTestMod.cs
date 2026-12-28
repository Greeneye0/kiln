// SPDX-License-Identifier: MIT
// Lab test: places furniture, puts items in, takes them out and counts them. task.json in this mod's data folder is one start: { "start": 1, "do": ["place full
// Prop_...", "fill full 0", "look a", "save"] }; the words are in Do. Its last deed is told-<start>.json: what every look saw and what each word came to. It
// judges nothing: ../drive.py does. It uses nothing that the last 0.2 release hasn't got.
using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Kiln;

namespace FurnitureCountTest;

public sealed class FurnitureCountTestMod : Mod
{
    private static readonly BuildOptions InBases = new() { Flags = BuildFlags.InBases };
    private readonly JsonObject _told = new();
    private readonly List<string> _accepted = [];
    private JsonObject _placed = new();
    private int _start;

    private string At(string file) => Path.Combine(Context.DataDirectory, file);

    public override void OnLoad()
    {
        var task = JsonNode.Parse(File.ReadAllText(At("task.json")))!;
        _start = (int)task["start"]!;
        if (File.Exists(At("placed.json"))) _placed = JsonNode.Parse(File.ReadAllText(At("placed.json")))!.AsObject();
        _ = Run(task["do"]!.AsArray().Select(w => (string)w!).ToArray());
    }

    [Subscribe]
    private void OnInteractionResult(InteractionResultEvent e)
    {
        if (e.Accepted) _accepted.Add($"{e.Guest.Value}>{e.Host.Value}");
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private void Write(string file, string text)
    {
        File.WriteAllText(At(file + ".new"), text);
        File.Move(At(file + ".new"), At(file), true);
    }

    private async Task Run(string[] words)
    {
        try
        {
            while (!(Spawn.WorldRunning && Build.Available && Build.Grid is not null && Content.Ready && Items.All.Count > 0)) await Steps(1);
            await Steps(150);  // the pieces have come out of the save, and what a mod gives them is on them
            foreach (var word in words)
            {
                try { await Do(word, word.Split(' ')); }
                catch (Exception e) when (e is not OperationCanceledException) { throw new InvalidOperationException($"{word}: {e.Message}", e); }
            }
        }
        catch (Exception e) { _told["error"] = e.ToString(); }
        Write($"told-{_start}.json", _told.ToJsonString());
        Log.Info($"furniture-count-test: DONE {_start}");
    }

    private Task Do(string word, string[] w) => w[0] switch
    {
        "place" => Place(w[1], w[2]),
        "fill" => Fill(w[1], int.Parse(w[2], CultureInfo.InvariantCulture)),
        "empty" => Empty(w[1], w.Length > 2 ? int.Parse(w[2], CultureInfo.InvariantCulture) : 0),
        "rename" => Rename(w[1], string.Join(' ', w[2..])),
        "look" => Look(w[1]),
        "save" => Save(word),
        "save-and-die" => SaveAndDie(),
        "use" => Use(w[1]),
        "carry" => Carry(w[1]),
        "remove" => Remove(w[1]),
        "undo" => Undo(w[1]),
        "copy" => Copy(w[1]),
        "wait" => Steps(int.Parse(w[1], CultureInfo.InvariantCulture)),
        _ => throw new ArgumentException("unknown word"),
    };

    // ---- things in the world --------------------------------------------------------------------------------------------

    private static string NameOf(EntityId e) => Spawn.Inspect(e) is { Template: { } t } ? Content.Templates.Get(t)?.Name ?? t.ToString() : "?";
    private static uint UsedItem(EntityId e) => World.TryRead<uint>(e, "UsedItem", out var item) ? item : 0;

    // Everything an item placed that stands where the piece was placed: a second one there would be a doubled piece.
    private List<EntityId> There(string name)
    {
        var at = _placed[name]?.AsArray() ?? throw new InvalidOperationException($"{name} was never placed");
        var here = new WorldPosition((double)at[0]!, (double)at[1]!, (double)at[2]!);
        return [.. World.Find("UsedItem").Where(e => UsedItem(e) != 0 && World.Position(e) is { } p && Math.Abs(p.X - here.X) < 0.3 && Math.Abs(p.Y - here.Y) < 0.3 && Math.Abs(p.Z - here.Z) < 0.3)
            .OrderBy(e => e.Value)];
    }

    private EntityId One(string name) => There(name) is [var e] ? e : throw new InvalidOperationException($"{There(name).Count} pieces stand where {name} was placed");

    private async Task Place(string name, string item)
    {
        var at = await Base();
        var n = _placed.Count;
        var data = Content.ItemData.Get(item) ?? throw new InvalidOperationException("no such item");
        // three in a row, well apart: the largest is over two metres wide
        var e = Build.PlaceProp(data.Get("equipment.placedEntity").Guid, new WorldPosition(at.X - 6 + n % 4 * 4, at.Y, at.Z + 5 + n / 4 * 4), null, data.Id, InBases);
        await Steps(40);
        var p = World.Position(e) ?? throw new InvalidOperationException("it was not placed");
        _placed[name] = new JsonArray(p.X, p.Y, p.Z);
        Write("placed.json", _placed.ToJsonString());
    }

    // A stack of another item in each of the first n empty slots (0: all), gear with levels among them. Which items: by the piece's name, so no two pieces share a row.
    private async Task Fill(string name, int n)
    {
        var e = One(name);
        for (var i = 0; i < 200 && Items.Read(e) is not { Initialized: true }; i++) await Steps(1);
        var free = (Items.Read(e) ?? throw new InvalidOperationException("it holds nothing")).Slots.Count(s => s.IsEmpty);
        var want = n == 0 ? free : Math.Min(n, free);
        var salt = name.Aggregate(17u, (h, c) => h * 31 + c) | 1;
        var before = Items.Read(e)!.UsedSlots;
        foreach (var item in Items.All.Where(i => !i.IsBlueprint).OrderBy(i => i.Id.Value * (2654435761u ^ (salt << 1))))
        {
            var used = Items.Read(e)!.UsedSlots;
            if (used - before >= want) break;
            await Items.Give(e, item.Id, Math.Min(item.MaxStack, 1 + used % 7), options: GiveOptions.NoMerge);
        }
        var got = Items.Read(e)!.UsedSlots - before;
        if (got != want) throw new InvalidOperationException($"{got} of {want} stacks went in");
        await Steps(10);
    }

    // Takes everything out but the last n stacks.
    private async Task Empty(string name, int keep)
    {
        var e = One(name);
        foreach (var s in Items.Read(e)!.Slots.Where(s => !s.IsEmpty).SkipLast(keep).ToList())
            if ((await Items.TakeSlot(e, s)).Status != ItemsStatus.Done) throw new InvalidOperationException($"slot {s.Slot} stayed full");
        await Steps(10);
    }

    private async Task Rename(string name, string title)
    {
        _told[$"rename {name}"] = await Items.SetContainerName(One(name), title);
        await Steps(10);
    }

    private Task Look(string label)
    {
        var all = new JsonObject();
        foreach (var name in _placed.Select(p => p.Key).ToList())
        {
            var there = new JsonArray();
            foreach (var e in There(name))
            {
                var held = Items.Read(e);
                var stacks = new JsonArray();
                for (var i = 0; held != null && i < held.Slots.Count; i++)
                    if (held.Slots[i] is { IsEmpty: false } s)
                        stacks.Add(new JsonArray(i, s.Item.Value, s.Count, s.Level, s.Rarity?.ToString(), s.ItemState, s.IsGear));
                var data = Content.ItemData.Get(UsedItem(e));
                there.Add(new JsonObject
                {
                    ["entity"] = e.Value, ["template"] = NameOf(e), ["used_item"] = data?.Name, ["slots"] = held?.Slots.Count, ["ready"] = held?.Initialized,
                    ["title"] = held != null ? Items.ContainerName(e) : null, ["prompt"] = Offer(e) != 0, ["stacks"] = stacks,
                });
            }
            all[name] = there;
        }
        _told["look " + label] = all;
        return Task.CompletedTask;
    }

    private async Task Save(string word)
    {
        var r = await Saves.Request();
        _told[word] = r.Success ? r.Revision : throw new InvalidOperationException($"not saved: {r.Error}");
        await Steps(30);
    }

    // The driver kills the server a moment after dying-<start> appears.
    private async Task SaveAndDie()
    {
        Write($"told-{_start}.json", _told.ToJsonString());
        var save = Saves.Request();
        Write($"dying-{_start}", "");
        await save;
        while (true) await Steps(100);
    }

    // ---- as an admin's tools do -----------------------------------------------------------------------------------------

    private async Task Remove(string name)
    {
        var e = One(name);
        var kept = Build.TryRemoveProp(e, new BuildOptions { Flags = BuildFlags.InBases, KeepFilledContainers = true });
        var gone = kept.Refusal == PropRemoveRefusal.HoldsItems && Build.TryRemoveProp(e, InBases).Ok;
        await Steps(20);
        _told[$"remove {name}"] = new JsonObject { ["kept"] = kept.Refusal.ToString(), ["filled"] = kept.FilledSlots, ["gone"] = gone, ["left"] = There(name).Count };
    }

    private async Task Undo(string name)
    {
        var r = await Build.Undo();
        await Steps(60);
        _told[$"undo {name}"] = new JsonObject { ["props"] = r?.PropsRestored, ["complete"] = r?.Complete, ["reason"] = r?.Reason };
    }

    // A schematic of the piece, pasted 12 metres on: a copy of the piece, never of what is in it.
    private async Task Copy(string name)
    {
        var p = World.Position(One(name))!.Value;
        var from = new WorldPosition(p.X - 1, p.Y - 0.5, p.Z - 1);
        var s = await Schematic.CaptureAsync(Build.BoxBetween(from, new WorldPosition(p.X + 1, p.Y + 2.5, p.Z + 1)));
        // whole cells on, so the copy stands just as far from where the piece does
        var cells = (int)Math.Round(12 / Build.Grid!.CellSize);
        var low = Build.CellOf(from);
        var r = await s.PasteAt(new CellPos(low.X, low.Y, low.Z + cells), new PasteOptions { Flags = BuildFlags.InBases });
        await Steps(60);
        _placed[name + "-copy"] = new JsonArray(p.X, p.Y, p.Z + cells * Build.Grid.CellSize);
        Write("placed.json", _placed.ToJsonString());
        _told[$"copy {name}"] = new JsonObject { ["props"] = r.PropsPlaced, ["reason"] = r.Reason };
    }

    // ---- as a player does -----------------------------------------------------------------------------------------------

    private static uint Offer(EntityId target) =>
        World.Has(target, "InteractionOfferRuntime") && Reflected.Component(target, "InteractionOfferRuntime") is { } o && o.Get<bool>("isOffered") ? o.Get<uint>("offerId") : 0u;

    private async Task<LabBotInfo> Bot()
    {
        if (LabBots.All().FirstOrDefault(b => b.InGame) is { } here) return here;
        var id = LabBots.Join("Ada");
        for (var i = 0; i < 3000 && LabBots.Info(id) is not { InGame: true }; i++) await Steps(1);
        var bot = LabBots.Info(id) is { InGame: true } b2 ? b2 : throw new InvalidOperationException($"the bot did not come: {LabBots.Info(id)?.Reason}");
        LabBots.SetReady(id);
        await Steps(1300);  // the game's first arrival takes 18 seconds
        return bot;
    }

    // Stands before the piece, looks at it and presses its prompt.
    private async Task Use(string name)
    {
        var bot = await Bot();
        var e = One(name);
        var at = World.Position(e)!.Value;
        await Teleport.To(bot.Entity, new WorldPosition(at.X, at.Y, at.Z + 1.3), new TeleportOptions { FindGround = false });
        await Steps(10);
        var feet = World.Position(bot.Entity) ?? at;
        var eye = new WorldPosition(feet.X, feet.Y + 1.7, feet.Z);
        double dx = at.X - eye.X, dy = at.Y + 0.5 - eye.Y, dz = at.Z - eye.Z;
        LabBots.SetCamera(bot.Id, eye, Quaternion.CreateFromYawPitchRoll((float)Math.Atan2(dx, dz), (float)Math.Atan2(-dy, Math.Sqrt(dx * dx + dz * dz)), 0));
        uint offer = 0;
        for (var i = 0; i < 180 && (offer = Offer(e)) == 0; i++) await Steps(1);
        _accepted.Clear();
        double moved = 0;
        if (offer != 0)
        {
            Gameplay.Inject.Interact(bot.Entity, e, offer);
            for (var i = 0; i < 60; i++)
            {
                await Steps(1);
                if (World.Position(bot.Entity) is { } now) moved = Math.Max(moved, Math.Sqrt((now.X - feet.X) * (now.X - feet.X) + (now.Z - feet.Z) * (now.Z - feet.Z)));
            }
        }
        _told[$"use {name}"] = new JsonObject { ["offered"] = offer != 0, ["accepted"] = _accepted.Contains($"{bot.Entity.Value}>{e.Value}"), ["moved"] = Math.Round(moved, 2) };
        await Teleport.To(bot.Entity, new WorldPosition(at.X, at.Y, at.Z + 2.5), new TeleportOptions { FindGround = false });
        await Steps(30);
    }

    // The player takes the piece's first stack out and puts it back, through the game's own moves.
    private async Task Carry(string name)
    {
        var bot = await Bot();
        var e = One(name);
        var s = Items.Read(e)!.Slots.First(s => !s.IsEmpty);
        var had = Items.Read(bot.Entity)!.Count(s.Item);
        var taken = await Items.Move(e, s.Slot, bot.Entity, s.Count);
        await Steps(10);
        var carried = Items.Read(bot.Entity)!.Count(s.Item) - had;
        var mine = Items.Read(bot.Entity)!.Slots.FirstOrDefault(x => !x.IsEmpty && x.Item == s.Item && x.Count >= s.Count);
        var back = carried > 0 && mine is not null && (await Items.Move(bot.Entity, mine.Slot, e, s.Count, MoveOptions.None, s.Slot)).Succeeded;
        await Steps(10);
        _told[$"carry {name}"] = new JsonObject { ["taken"] = taken.Succeeded, ["carried"] = carried, ["count"] = s.Count, ["back"] = back };
    }

    // ---- the base ----------------------------------------------------------------------------------------------------------

    private async Task<WorldPosition> Base()
    {
        static bool IsBase(GameDataEntry t)
        {
            try { return t.GetJson("BaseIdComponent") != null; }
            catch (KeyNotFoundException) { return false; }
        }
        if (!Build.Bases.Any(b => !b.Abandoned))
        {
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
}
