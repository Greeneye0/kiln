// SPDX-License-Identifier: MIT
// Lab probe for content.kept-over-refusal. It defines a perk, a saved buff and two copies of the daggers' heavy attack, one of them with an event of
// the sword's. kiln/config/kept-content-lab.json {"broken": true} gives the perk and the buff a base the game does not have, as a mistake in a mod does.
//   kcl look    what the registry, the sequences, the player's buffs and the player's armour say
//   kcl give    the buff on the player, and an armour whose first slot has the perk
using System.Text.Json.Nodes;
using Kiln;

namespace KeptContentLab;

public sealed class KeptContentLabMod : Mod
{
    private const string Me = "kept-content-lab";
    private const string Armour = "Armor_T2_Warrior_Tank_Chest";
    private const string PerkName = "KeptContentLab_Perk", BuffName = "KeptContentLab_Buff";
    private const string Daggers = "Attack_Player_Melee_Heavy_Daggers_1_HitFlee", Sword = "Attack_Player_Melee_Heavy_Sword_Diagonal";
    private const string With = "KeptContentLab_With", Without = "KeptContentLab_Without", Added = "RootMotionScaleModifierEvent";
    private const string NoSuchBase = "KeptContentLab_NoSuchBase";

    private static readonly Guid PerkGuid = new("c10e3342-0000-4000-8000-000000000001"), BuffGuid = new("c10e3342-0000-4000-8000-000000000002"),
        WithGuid = new("c10e3342-0000-4000-8000-000000000003"), WithoutGuid = new("c10e3342-0000-4000-8000-000000000004");

    private bool _broken;
    private string? _source;

    public override void OnLoad()
    {
        var file = Path.Combine(Context.Info.Directory, "..", "..", "config", $"{Me}.json");
        _broken = File.Exists(file) && (bool?)JsonNode.Parse(File.ReadAllText(file))?["broken"] == true;
        Define("perk", () => Content.Perks.Define(new GameDataClone
        {
            Guid = PerkGuid, Name = PerkName, DisplayName = "Lab Perk", Base = _broken ? NoSuchBase : "Perk_OnDamage_Dealt_Debuff_Poisoned_T2",
        }));
        Define("buff", () => Content.Buffs.Define(new GameDataClone
        {
            Guid = BuffGuid, Name = BuffName, DisplayName = "Lab Buff", Base = _broken ? NoSuchBase : "0x3cac43b2",  // Flask of the Fell
            Fields = { ["defaultLifeTime"] = 3600, ["isSaved"] = true, ["despawnOnDeath"] = false, ["hideInUi"] = false },
        }));
        Define("without", () => Content.Sequences.Define(new GameDataClone { Guid = WithoutGuid, Name = Without, Base = Daggers }));
        // whose event it is has to be looked up: the page's own example names an attack that has none (seen on 2026-12-28)
        Content.OnReady(_ => Define("with", () =>
        {
            _source = Content.Sequences.Select(e => e.Name).Where(n => n.StartsWith("Attack_Player_Melee_Heavy", StringComparison.Ordinal) && n != Daggers)
                .Order(StringComparer.Ordinal).FirstOrDefault(n => Has(n, Added)) ?? throw new InvalidOperationException($"no heavy attack has a {Added}");
            return Content.Sequences.Define(new GameDataClone
            {
                Guid = WithGuid, Name = With, Base = Daggers,
                AddEvents = { new GameDataEventCopy { Event = Added, From = _source, Time = TimeSpan.FromSeconds(0.2), Fields = { ["scaleMod.z"] = 1.5, ["duration"] = 0.4 } } },
            });
        }));
        Commands.Register("kcl", OnCommand, usage: "<look|give>", description: "Kept content lab");
    }

    private void Define(string what, Func<object> define)
    {
        try { define(); }
        catch (Exception e) { Log.Info($"{Me}: REFUSED {new JsonObject { ["what"] = what, ["why"] = e.Message }.ToJsonString()}"); }
    }

    private void OnCommand(CommandContext ctx) => _ = Run([.. ctx.Args], ctx.Source.Player);

    private async Task Run(string[] args, EntityId player)
    {
        try
        {
            if (player.IsNone) throw new InvalidOperationException("no player asked");
            if (args.FirstOrDefault() == "give") await Give(player);
            else if (args.FirstOrDefault() != "look") throw new ArgumentException($"unknown: {string.Join(' ', args)}");
            await Look(player);
            Log.Info($"{Me}: DONE");
        }
        catch (Exception e)
        {
            Log.Info($"{Me}: FAILED {e.GetType().Name}: {e.Message}");
        }
    }

    private async Task Give(EntityId player)
    {
        var buff = await Abilities.ApplyBuff(player, BuffGuid);
        var type = Items.Lookup(Armour)?.Id ?? throw new InvalidOperationException($"no item {Armour}");
        var given = await Items.Give(player, type, 1, new Gear(Rarity: ItemRarity.Legendary) { Unlocked = 1 }, GiveOptions.NoMerge);
        if (!given.Ok || given.Changes.Count != 1 || given.Changes[0].Ref.IsNone) throw new InvalidOperationException($"no armour: {given.Status} {given.Message}");
        await Context.Scheduler.NextTick();
        var set = await Items.SetPerk(given.Changes[0].Ref, 0, PerkGuid.ToString());  // a clone defined in code goes by its GUID here, not by its name
        if (!set.Ok) throw new InvalidOperationException($"the perk is not on the armour: {set.Status} {set.Reason}");
        Log.Info($"{Me}: GAVE {new JsonObject { ["buff"] = buff.ToString(), ["perk_kept"] = set.Kept }.ToJsonString()}");
    }

    private async Task Look(EntityId player)
    {
        // an item's own choices come back a little after the inventory
        PerkSlot? slot = null;
        for (var i = 0; i < 1800 && slot is not { IsOverridden: true }; i++)
        {
            await Context.Scheduler.NextTick();
            slot = Slot(player);
        }
        var id = Abilities.IdOf(BuffGuid);
        var on = Abilities.BuffsOf(player).FirstOrDefault(b => b.Id == id);
        Log.Info($"{Me}: LOOK {new JsonObject
        {
            ["broken"] = _broken,
            ["perk"] = Entry(PerkGuid), ["buff"] = Entry(BuffGuid), ["with"] = Entry(WithGuid), ["without"] = Entry(WithoutGuid),
            ["base_events"] = Count(Daggers), ["with_events"] = Count(With), ["without_events"] = Count(Without), ["added"] = AddedOne(), ["source"] = _source, ["source_of_the_page"] = Has(Sword, Added),
            ["buff_id"] = id, ["buff_on"] = on is not null, ["buff_left"] = Math.Round(on?.Remaining?.TotalSeconds ?? -1, 1), ["buff_slot"] = on?.Slot,
            ["buff_name"] = on?.DisplayName, ["buff_saved"] = Abilities.IsBuffSaved(id),
            ["armour"] = slot is not null, ["own_perk"] = slot?.IsOverridden, ["armour_perk"] = slot?.Perk?.Value,
        }.ToJsonString()}");
    }

    private static PerkSlot? Slot(EntityId player)
    {
        if (Items.Lookup(Armour)?.Id is not { } type || Items.Read(player) is not { Initialized: true } bag) return null;
        var item = bag.Slots.FirstOrDefault(s => !s.IsEmpty && s.Item == type);
        return item is null || item.Ref.IsNone ? null : Items.GearOf(item.Ref)?.Perks.FirstOrDefault();
    }

    private static JsonObject? Entry(Guid guid) => Content.GameDataDefinitions().FirstOrDefault(d => d.Guid == guid) is { } d
        ? new JsonObject { ["state"] = d.State, ["placeholder"] = d.IsPlaceholder, ["name"] = d.Name, ["base"] = d.Base, ["error"] = d.Error } : null;

    private static JsonArray? EventsOf(string name) => Content.Sequences.Get(name)?.GetJson("events")?["value"]?.AsArray();

    private static bool Has(string name, string type) => EventsOf(name)?.Any(e => ((string?)e?["$type"] ?? "").Contains(type)) == true;

    private static int? Count(string name) => EventsOf(name)?.Count;

    private static JsonNode? AddedOne()
    {
        var list = EventsOf(With);
        var of = EventsOf(Daggers)?.Count(e => ((string?)e?["$type"] ?? "").Contains(Added)) ?? 0;
        var mine = list?.Where(e => ((string?)e?["$type"] ?? "").Contains(Added)).ToArray() ?? [];
        return new JsonObject { ["of_the_kind_in_the_base"] = of, ["of_the_kind"] = mine.Length, ["last"] = mine.LastOrDefault()?.DeepClone() };
    }
}
