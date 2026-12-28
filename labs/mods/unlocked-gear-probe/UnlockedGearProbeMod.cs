// SPDX-License-Identifier: MIT
// Lab probe: do an item's values (a mod's own and Kiln's per-item perks) come back to gear in a chest, whose level the game counts from its
// type's level range and its unlocked perks? The chests are matched to the save seconds before kiln.items has its item list.
// task.txt in this mod's data folder says what a start does:
//   place   founds a base if the world has none, puts two chests there, fills them, saves, looks
//   look    waits for the item list, looks, saves, looks again
//   give    the same, with one more dagger given first, all perks unlocked
//   touch   the same as look, but asks for the values from the first step on in which the chest can be read
// Lines: TRACE (a chest's gear whenever it reads differently than in the step before), EVENT (the item data's events), LOOK {json}, then DONE. It
// judges nothing.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln;

namespace UnlockedGearProbe;

public sealed class Tag
{
    public string Name { get; set; } = "";
}

public sealed class UnlockedGearProbeMod : Mod
{
    private const string Box = "Prop_Decoration_T1_Storage_24";
    private const string Dagger = "Craft_Weapon_T2_2H_Lore_Daggers_townsfolk_female_02_hint_01";  // Rare, one level: 11
    private const string Single = "Craft_Weapon_T3_2H_Lore_Daggers_townsfolk_female_02_hint_01";  // Rare, 16
    private const string Moved = "Craft_Weapon_T4_2H_Lore_Daggers_townsfolk_female_02_hint_01";   // Rare, 21
    private const string Armour = "Armor_T2_Warrior_Tank_Chest";                                   // Rare, 10
    private const string Boots = "Armor_T2_Warrior_Tank_Boots";                                    // Rare, 10
    private const string Upgraded = "Craft_Weapon_T5_2H_Lore_Daggers_townsfolk_female_02_hint_01"; // Rare, 26
    private const string Fresh = "Craft_Weapon_T6_2H_Lore_Daggers_townsfolk_female_02_hint_01";    // Rare, 36
    private const string Loot = "Weapon_T5_2H_GreatAxe_02";                                        // rolled loot, levels 1 to 55
    private const string Raised = "Weapon_T1_2H_Lore_Daggers_townsfolk_female_02_hint_01";         // Epic, levels 1 to 55
    private static readonly BuildOptions InBases = new() { Flags = BuildFlags.InBases };

    private InstanceKey<Tag> _tag = null!;
    private readonly Dictionary<string, (Guid Template, WorldPosition At)> _chests = new();
    private readonly Dictionary<string, string> _seen = new();
    private readonly JsonArray _events = [];
    private string _task = "";
    private bool _asks;

    private void Say(string s) => Log.Info($"unlocked-gear-probe: {s}");

    private string PlacedFile => Path.Combine(Context.DataDirectory, "placed.json");

    public override void OnLoad()
    {
        _tag = InstanceData.Key<Tag>("tag");
        _task = File.ReadAllText(Path.Combine(Context.DataDirectory, "task.txt")).Trim();
        _asks = _task == "touch";
        if (_task != "place") ReadPlaced();
        Say($"TASK {_task}");
        Events.On<InstanceDataRestoredEvent>(e => Event($"restored {e.Mod}:{e.Key} {e.Match}", e.Item.Item));
        Events.On<InstanceDataParkedEvent>(e => Event($"parked {e.Mod} {string.Join(",", e.Keys)} {e.Reason}", e.Item, e.Detail));
        Events.On<InstanceDataLostEvent>(e => Event($"lost {e.Mod} {string.Join(",", e.Keys)} {e.Reason}", e.Item, e.Detail));
        Events.On<WorldLoadedEvent>(_ => Say($"WORLD loaded, item list {ItemList()}"));
        Context.Tick.Pre += (in TickInfo t) => Trace(t.Step);
        _ = Run();
    }

    private static string ItemList() => Items.Available && Items.All.Count > 0 ? "there" : "not yet";

    private void Event(string what, ItemId item, string detail = "")
    {
        _events.Add(new JsonObject { ["what"] = what, ["item"] = $"0x{item.Value:x8}", ["list"] = ItemList() });
        Say($"EVENT {what} of 0x{item.Value:x8}, item list {ItemList()} {detail}");
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private async Task Run()
    {
        try
        {
            while (!(Spawn.WorldRunning && Build.Available && Build.Grid is not null && Items.All.Count > 0 && Items.GearWriteAvailable && Items.PerkWriteAvailable))
                await Context.Scheduler.NextTick();
            await Steps(120);
            if (_task == "place") await Place();
            if (_task == "give") await Keep(await Give(ChestOf("b"), Fresh, new Gear { Unlocked = 255 }), "fresh", 0);
            await Steps(180);  // the passes that write kept levels and perks run about once a second
            Look("first");
            var r = await Saves.Request();
            Say($"SAVED {JsonSerializer.Serialize(new { r.Success, r.Revision, r.Error })}");
            await Steps(60);
            Look("after the save");
            Say("DONE");
        }
        catch (Exception e) { Log.Error($"unlocked-gear-probe: FAILED {e}"); }
    }

    private async Task Place()
    {
        var at = await Base();
        var guid = (Content.Templates.Get(Box) ?? throw new InvalidOperationException($"no template {Box}")).Guid;
        var placed = new JsonObject();
        foreach (var (chest, dx) in new[] { ("a", -2), ("b", 1) })
        {
            var e = Build.PlaceProp(guid, new WorldPosition(at.X + dx, at.Y, at.Z + 5), null, 0, InBases);
            await Steps(30);
            var p = World.Position(e) ?? throw new InvalidOperationException($"chest {chest} was not placed");
            placed[chest] = new JsonObject { ["template"] = guid.ToString(), ["at"] = new JsonArray(p.X, p.Y, p.Z) };
            _chests[chest] = (guid, p);
        }
        Directory.CreateDirectory(Context.DataDirectory);
        File.WriteAllText(PlacedFile, placed.ToJsonString());
        EntityId a = ChestOf("a"), b = ChestOf("b");
        // three of a kind, each with another perk changed: only their places tell them apart
        await Keep(await Give(a, Dagger, new Gear { Unlocked = 255 }), "d1", 0);
        await Keep(await Give(a, Dagger, new Gear { Unlocked = 255 }), "d2", 1);
        await Keep(await Give(a, Dagger, new Gear { Unlocked = 255 }), "d3", 2);
        await Keep(await Give(a, Dagger, new Gear()), "plain", 0);
        await Keep(await Give(b, Single, new Gear { Unlocked = 255 }), "single", 0);
        var far = await Give(a, Moved, new Gear { Unlocked = 255 });
        await Keep(far, "moved", 1);
        await Steps(5);
        var from = Items.Read(a)!.Slots.First(s => s.Ref == far).Slot;
        var move = await Items.Move(a, from, b);
        Say($"MOVED {move}");
        await Keep(await Level(await Give(b, Armour, new Gear()), 40), "above", null);
        await Keep(await Level(await Give(b, Boots, new Gear()), 5), "below", null);
        await Keep(await Level(await Give(b, Raised, new Gear(Level: 55) { Unlocked = 2 }), 60), "raised", 0);
        var upgraded = await Give(b, Upgraded, new Gear());
        await Steps(3);
        var up = await Items.SetEnhancements(upgraded, 2);
        if (!up.Ok) throw new InvalidOperationException($"two perks unlocked: {up}");
        await Keep(upgraded, "upgraded", 1);
        await Keep(await Give(b, Loot, new Gear(Level: 20, Rarity: ItemRarity.Epic) { Unlocked = 2 }), "loot", 0);
        var top = await Give(b, Loot, new Gear(Level: 55, Rarity: ItemRarity.Epic));
        await Steps(3);
        up = await Items.SetEnhancements(top, 2);
        if (!up.Ok) throw new InvalidOperationException($"two perks unlocked: {up}");
        await Keep(top, "top", 1);
    }

    private static async Task<ItemInstanceRef> Give(EntityId chest, string item, Gear gear)
    {
        var id = (Items.Lookup(item) ?? throw new InvalidOperationException($"no item {item}")).Id;
        var r = await Items.Give(chest, id, 1, gear);
        return r.Status == ItemsStatus.Done && r.Changes.FirstOrDefault(c => !c.Ref.IsNone) is { } c ? c.Ref
            : throw new InvalidOperationException($"give {item}: {r.Status} {r.Message}");
    }

    private async Task<ItemInstanceRef> Level(ItemInstanceRef item, int level)
    {
        await Steps(3);
        var r = await Items.SetLevel(item, level, new GearWriteOptions { AnyLevel = true });
        return r.Ok ? item : throw new InvalidOperationException($"level {level}: {r}");
    }

    private async Task Keep(ItemInstanceRef item, string tag, int? perk)
    {
        item.Set(_tag, new Tag { Name = tag });
        if (perk is not { } slot) return;
        await Steps(3);
        var r = await Items.SetPerk(item, slot, "none");
        if (!r.Ok) throw new InvalidOperationException($"the perk of {tag}: {r}");
    }

    private void ReadPlaced()
    {
        foreach (var (chest, w) in JsonNode.Parse(File.ReadAllText(PlacedFile))!.AsObject())
            _chests[chest] = (Guid.Parse((string)w!["template"]!), new WorldPosition((double)w["at"]![0]!, (double)w["at"]![1]!, (double)w["at"]![2]!));
    }

    private EntityId ChestOf(string chest) => Spawn.Find(_chests[chest].Template, _chests[chest].At, 0.5, 4) is [var e, ..] ? e : EntityId.None;

    // What stands in the chests' slots and in the game's item entities, in each step in which it differs from the step before.
    private void Trace(ulong step)
    {
        if (_chests.Count == 0 || !Spawn.WorldRunning) return;
        foreach (var chest in _chests.Keys.ToArray())
        {
            string now;
            try
            {
                var e = ChestOf(chest);
                var read = e.IsNone ? null : Items.Read(e);
                now = read is null ? "no chest" : !read.Initialized ? "no inventory yet"
                    : string.Join("; ", read.Slots.Select((s, n) => (s, n)).Where(x => !x.s.Ref.IsNone).Select(x => $"{x.n}: level {x.s.Level} {GearText(x.s.Ref)}{ValueText(x.s.Ref)}"));
            }
            catch (Exception e) { now = $"{e.GetType().Name}: {e.Message}"; }
            now = $"item list {ItemList()}, highest item level {TableLevel()} | {now}";
            if (_seen.GetValueOrDefault(chest) == now) continue;
            _seen[chest] = now;
            Say($"TRACE step {step} chest {chest} | {now}");
        }
    }

    // the game's own table, as Kiln.Saves reads it when it matches the chests
    private static string TableLevel()
    {
        try { return ReflectedResources.All("keen::BalancingTable").FirstOrDefault()?.Get<int>("itemLevelCap").ToString(CultureInfo.InvariantCulture) ?? "not yet"; }
        catch (Exception e) { return e.GetType().Name; }
    }

    private static string GearText(ItemInstanceRef item)
    {
        try
        {
            return Items.GearOf(item) is not { } g ? "(no gear)"
                : $"(gear level {g.Level} of at most {Highest(item)}, {g.Unlocked} of {g.Enhancements} perks, type {g.TypeLevelMin} to {g.TypeLevelMax})";
        }
        catch (KilnUnavailableException e) { return $"(gear unreadable: {e.Message})"; }
    }

    // the second value of the item's Level component: the game never lets the level above it
    private static uint? Highest(ItemInstanceRef item) => World.ReadBytes(item.Entity.Id, "Level") is { Length: >= 16 } b ? BitConverter.ToUInt32(b, 12) : null;

    private string ValueText(ItemInstanceRef item)
    {
        if (!_asks) return "";
        try { return item.TryGet(_tag, out var v) ? $" = {v.Name}" : " = none"; }
        catch (KilnUnavailableException) { return " = unavailable"; }
    }

    private void Look(string when)
    {
        var chests = new JsonObject();
        foreach (var chest in _chests.Keys)
        {
            var slots = new JsonArray();
            foreach (var (s, n) in (Items.Read(ChestOf(chest))?.Slots ?? []).Select((s, n) => (s, n)))
            {
                if (s.Ref.IsNone) continue;
                var g = Items.GearOf(s.Ref);
                slots.Add(new JsonObject
                {
                    ["slot"] = n, ["item"] = Items.Get(s.Item)?.Name, ["level"] = g?.Level, ["highest"] = Highest(s.Ref), ["unlocked"] = g?.Unlocked, ["perks"] = g?.Enhancements,
                    ["min"] = g?.TypeLevelMin, ["max"] = g?.TypeLevelMax, ["tag"] = s.Ref.TryGet(_tag, out var t) ? t.Name : null,
                    ["changed"] = new JsonArray([.. (g?.Perks ?? []).Select((p, i) => (p, i)).Where(x => x.p.IsOverridden).Select(x => (JsonNode)x.i)]),
                });
            }
            chests[chest] = slots;
        }
        var parked = new JsonArray([.. InstanceData.Parked(_tag).Select(p => (JsonNode)new JsonObject { ["tag"] = p.Value?.Name, ["state"] = p.State.ToString(), ["why"] = p.Reason })]);
        Say("LOOK " + new JsonObject
        {
            ["when"] = when, ["task"] = _task, ["world"] = Saves.WorldId, ["revision"] = Saves.Status?.Revision, ["chests"] = chests, ["parked"] = parked,
            ["events"] = _events.DeepClone(),
        }.ToJsonString());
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
            Say($"founded a base with {altar.Name}: {e}");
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
        throw new InvalidOperationException($"no ground at {x.ToString(CultureInfo.InvariantCulture)}, {z.ToString(CultureInfo.InvariantCulture)}");
    }
}
