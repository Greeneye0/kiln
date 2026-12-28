// SPDX-License-Identifier: MIT
// A pet, as a block (19d §5.1): PetBlock and ReviveBlock, in C# and in blocks/*.json ("pets" section). It compiles to the
// immutable Kiln.Pets PetDefinition, the same record Pets.Define takes, so C# and JSON lower to one thing. The policy
// records (level, movement, targets, downed, limits, HUD) are Kiln.Pets' own, reused here as they are. Every choice in it is
// the mod's; Kiln's defaults are only what a block that says nothing gets (players protected, a bodyless recovery anchor).
// docs/kiln/modding/pets.md.
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>What a revive costs: so many of a plain stack item. Since 0.2.0-dev.32.</summary>
/// <remarks>The item is checked once the game's content is ready (an item the game lacks, or gear, is an error in kiln.log and
/// that pet's revives are refused with <c>CostUnavailable</c>, nothing taken). The block lowers to
/// <see cref="PetCostDefinition"/>.</remarks>
/// <param name="Item">A plain stack item of the game or of a mod (not gear): an <see cref="ItemRef"/>, or its name as a string
/// (<c>"Material_T1_Twigs"</c>).</param>
/// <param name="Count">How many items: 1..999. Default 1.</param>
public sealed record ReviveCostBlock(ItemRef Item, int Count = 1);

/// <summary>How a downed pet is revived: the owner channels next to its recovery anchor. All of it is the mod's choice. It
/// lowers to <see cref="PetRevivePolicy"/>, field for field. Since 0.2.0-dev.32.</summary>
/// <example><code>
/// var revive = new ReviveBlock { ChannelDuration = TimeSpan.FromSeconds(5), Cost = new ReviveCostBlock("Material_T1_Twigs", 3) };
/// Blocks.Define("duelist", new PetBlock { Creature = "game:enemy_vukah_melee", Revive = revive });
/// </code></example>
/// <seealso cref="PetBlock.Revive"/>
public sealed record ReviveBlock
{
    /// <summary>False: Kiln's revive is off for this pet (the mod releases it, or revives it its own way).</summary>
    public bool Allowed { get; init; } = true;
    /// <summary>How long the owner channels, 0.1..60 s (JSON: <c>channelSeconds</c>, a number of seconds).</summary>
    [JsonPropertyName("channelSeconds"), JsonConverter(typeof(Seconds.Json))]
    public TimeSpan ChannelDuration { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>Metres between owner and anchor while channelling, 1..8.</summary>
    public double RangeMeters { get; init; } = 3;
    /// <summary>The share of its maximum health the pet comes back with, more than 0 and at most 1.</summary>
    public double HealthFraction { get; init; } = 0.5;
    /// <summary>What it costs, taken when the channel completes; null: free.</summary>
    public ReviveCostBlock? Cost { get; init; }
    /// <summary>The owner being hurt during the channel cancels it.</summary>
    public bool CancelOnObservedOwnerDamage { get; init; } = true;
    /// <summary>The owner moving more than <see cref="MaxOwnerDisplacement"/> cancels it.</summary>
    public bool CancelOnMovement { get; init; } = true;
    /// <summary>Metres, 0.1..2.</summary>
    public double MaxOwnerDisplacement { get; init; } = 0.75;

    // the compiler's name, in seconds (internal)
    internal double ChannelSeconds { get => ChannelDuration.TotalSeconds; init => ChannelDuration = Seconds.Of(value); }
}

/// <summary>
/// A pet: a creature an owner keeps, summons, orders and revives. Kiln keeps its record, makes and retires its body, holds
/// its movement and protects it; this block says what it is and every choice about it. Its id is
/// <c>&lt;mod id&gt;:&lt;name&gt;</c>; <see cref="Pets"/> takes it. A pet on a game creature asks nothing of players' games.
/// Since 0.2.0-dev.32.
/// </summary>
/// <remarks>A PetBlock compiles to the immutable <see cref="PetDefinition"/> that <see cref="Pets.Define"/> takes, so C# and
/// JSON (<c>blocks/*.json</c>, section <c>pets</c>, the same fields) lower to one thing. Only <see cref="Creature"/> is
/// required; every policy has a safe default. The policy records (<see cref="PetLevelPolicy"/>, <see cref="PetMovementPolicy"/>,
/// <see cref="PetTargetPolicy"/>, <see cref="PetDownedPolicy"/>, <see cref="PetLimits"/>, <see cref="PetHudPolicy"/>) are
/// Kiln.Pets' own, used as they are. Define pets in <c>OnLoad</c>, through <c>Blocks.Define</c>.</remarks>
/// <example><code>
/// var wolf = Blocks.Define("wolf", new CreatureBlock { Body = Bodies.Vukah });
/// Blocks.Define("wolf-pet", new PetBlock { Creature = wolf, Name = "Companion", Revive = new ReviveBlock { ChannelDuration = TimeSpan.FromSeconds(3) } });
/// Blocks.Define("hound", new PetBlock { Creature = "game:enemy_wildbeast_wolf_earlygame" });   // a game creature, by its creatures-registry id
/// </code>
/// The same pet as JSON (<c>blocks/pets.json</c>):
/// <code>
/// { "pets": { "hound": { "creature": "game:enemy_wildbeast_wolf_earlygame", "name": "Hound" } } }
/// </code></example>
/// <seealso cref="PetDefinition"/>
/// <seealso cref="Pets.Define"/>
/// <seealso cref="TamingBlock"/>
/// <seealso href="https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/pets.md">Pets: the modder's guide</seealso>
[BlockClients(ClientsLevel.None)]
public sealed record PetBlock : IBlock
{
    /// <summary>The creature its body is: a <see cref="CreatureBlock"/> (inline, a handle, or a block's name) or a game
    /// creature by its <c>creatures</c> registry id (<c>"game:enemy_wildbeast_wolf_earlygame"</c>).</summary>
    public required PartRef<CreatureBlock> Creature { get; init; }
    /// <summary>Further creatures whose living body this pet also takes (<see cref="PetDefinition.AlsoTakes"/>), each written
    /// as <see cref="Creature"/> is: a creature block (inline, a handle, or a block's name, <c>"other-mod:name"</c>) or a game
    /// creature (<c>"game:..."</c>). A taken body stays what it is; the next one is made of <see cref="Creature"/>. Default
    /// none. Since 0.2.0-dev.33.28.</summary>
    public IReadOnlyList<PartRef<CreatureBlock>> AlsoTakes { get; init; } = [];
    /// <summary>The name owners read; default: the creature's own (<see cref="PetDefinition.Name"/>).</summary>
    public string? Name { get; init; }
    /// <summary>The name before a rename: the id comes from the oldest name, so records keep their pets.</summary>
    public string? Was { get; init; }
    /// <summary>Its level and size.</summary>
    public PetLevelPolicy Level { get; init; } = new();
    /// <summary>How it follows: distances, catch-up.</summary>
    public PetMovementPolicy Movement { get; init; } = new();
    /// <summary>How it is revived.</summary>
    public ReviveBlock Revive { get; init; } = new();
    /// <summary>Who it may harm and who may harm it. Default: every player protected.</summary>
    public PetTargetPolicy Targets { get; init; } = new();
    /// <summary>What it becomes when it goes down. Default: a bodyless recovery anchor.</summary>
    public PetDownedPolicy Downed { get; init; } = new();
    /// <summary>How many there may be (in JSON: <c>limits</c>).</summary>
    public PetLimits Limits { get; init; } = new();
    /// <summary>What the owner's HUD shows of it.</summary>
    public PetHudPolicy Hud { get; init; } = new();
}

internal static class PetJson
{
    public static readonly (string Section, Func<ModBlocks, string, System.Text.Json.JsonElement, BlockHandle> Make)[] Kinds =
    [
        ("pets", BlockJson.Make<PetBlock>),
    ];
}

internal static partial class Compiler
{
    internal static BlockHandle? DefinePetBlock(BlockContext ctx, Lowered low, string name, IBlock block) =>
        block is PetBlock p ? PetCompiler.Define(ctx, low, name, p) : null;
}

internal static class PetCompiler
{
    public static BlockHandle Define(BlockContext ctx, Lowered low, string name, PetBlock p)
    {
        var mod = ctx.Mod.Id;
        var key = p.Was ?? name;
        var id = $"{mod.ToLowerInvariant()}:{key.ToLowerInvariant()}";
        if (!PetDefinitionRules.ValidId(id)) throw new BlockError(ctx.Block, "name", $"\"{id}\" is not a pet id (lower case letters, digits, '-', '_', '.')");
        if (p.Creature is null) throw new BlockError(ctx.Block, "creature", "a pet needs a creature");

        // the creature: a game creature by its registry id, or a creature block (compiled now when written inline)
        var (creatureId, block) = CreatureOf(ctx, low, p.Creature, $"{name}.creature", "creature");
        if ((p.Movement ?? new()).Mode == PetMovementMode.Brain &&
            (block is null || CreatureHandleOf(ctx, p.Creature, $"{name}.creature", "creature").Info.Brain is null))
            throw new BlockError(ctx.Block, "movement.mode", "brain needs a creature block whose behaviour has a brain (BehaviourBlock.Brain); its brain moves the pet");

        // the creatures it also takes a living body of, named as the creature is
        var also = new List<string>();
        for (var i = 0; i < (p.AlsoTakes?.Count ?? 0); i++)
        {
            var at = $"alsoTakes[{i}]";
            if (p.AlsoTakes![i] is not { } more) throw new BlockError(ctx.Block, at, "a creature is missing");
            try { also.Add(CreatureOf(ctx, low, more, $"{name}.also{i}", at).Id); }
            catch (BlockError e) when (e.Needs != null)
            {
                // it only takes that creature over: without it the pet is still the mod's pet
                ctx.Warnings.Add((at, $"{e.Problem}; this pet doesn't take it over"));
            }
        }

        // the revive cost: an item of the game or of a mod, as a plain stack
        // (an item not readable now is checked once content is ready, as loot tables do: the SDK's bake and a game client's
        // OnLoad compile against a catalog without it)
        PetCostDefinition? cost = null;
        (string Name, string Written)? lateItem = null;
        if (p.Revive.Cost is { } c)
        {
            if (c.Count is < 1 or > 999) throw new BlockError(ctx.Block, "revive.cost.count", $"{c.Count} is outside 1..999");
            var itemName = ctx.ItemName(c.Item, "revive.cost.item");
            var found = FindItem(itemName);
            if (found is { Gear: true }) throw new BlockError(ctx.Block, "revive.cost.item", $"\"{c.Item.Value}\" is gear; a revive costs a plain stack item");
            cost = new PetCostDefinition(found?.Id ?? new ItemId(PendingItem), c.Count);
            if (found is null) lateItem = (itemName, c.Item.Value);
        }

        var def = new PetDefinition
        {
            Id = id, Creature = creatureId, AlsoTakes = also, Name = p.Name, Level = p.Level ?? new(), Movement = p.Movement ?? new(),
            Revive = new PetRevivePolicy
            {
                Allowed = p.Revive.Allowed, ChannelSeconds = p.Revive.ChannelSeconds, RangeMeters = p.Revive.RangeMeters, HealthFraction = p.Revive.HealthFraction,
                Cost = cost, CancelOnObservedOwnerDamage = p.Revive.CancelOnObservedOwnerDamage, CancelOnMovement = p.Revive.CancelOnMovement,
                MaxOwnerDisplacement = p.Revive.MaxOwnerDisplacement,
            },
            Targets = p.Targets ?? new(), Downed = p.Downed ?? new(), Limits = p.Limits ?? new(), Hud = p.Hud ?? new(),
        };
        if (PetDefinitionRules.Check(def, block?.LevelMax is > 0 ? block.LevelMax : null) is { } bad)
            throw new BlockError(ctx.Block, bad.Field == "id" ? "name" : bad.Field, bad.Problem);

        low.Json["pet"] = JsonNode.Parse(PetsRuntime.CanonicalJson(def));
        low.AfterCommit(() =>
        {
            var owner = ctx.Mod.Owner;
            var result = Kiln.Pets.DefineAs(def, mod, owner, pendingCost: lateItem is not null);
            if (!result.Ok) BlocksBridge.Log(LogLevel.Error, $"blocks: {mod}: {ctx.Block}: Pets.Define refused it: {result.Reason}");
            else if (lateItem is { } late && result.Definition is { } pending)
                BlockRuntime.AddReady(ctx.Mod, problem => LateCost(mod, owner, ctx.Block, pending, late.Name, late.Written, problem));
        });
        return new BlockHandle<PetBlock>(mod, name, BlockIds.Derive(mod, "pet", key), id, p);
    }

    /// <summary>A creature a pet or a taming names: a game creature by its creatures registry id (no block info), or a
    /// creature block by <c>&lt;mod&gt;:&lt;name&gt;</c> with what Kiln.Pets registers for it (an inline one is compiled now as
    /// <paramref name="inlineName"/>). Errors name <paramref name="path"/>.</summary>
    internal static (string Id, PetCreatureInfo? Block) CreatureOf(BlockContext ctx, Lowered low, PartRef<CreatureBlock> r, string inlineName, string path)
    {
        if (r.Name is { } named && named.StartsWith("game:", StringComparison.Ordinal))
        {
            if (!PetDefinitionRules.ValidId(named)) throw new BlockError(ctx.Block, path, $"\"{named}\" is not a creatures registry id (game:<name>, lower case)");
            return (named, null);
        }
        var handle = CreatureHandleOf(ctx, r, inlineName, path);
        var id = $"{handle.Mod.ToLowerInvariant()}:{handle.Name.ToLowerInvariant()}";
        var info = handle.Info;
        var catalog = NpcCompiler.GameTemplate(info.Template);
        var template = info.TemplateGuid != Guid.Empty ? info.TemplateGuid : catalog?.Id ?? Guid.Empty;
        var gameMax = catalog?.LevelMax ?? 0;
        var (shown, source) = handle.PlayerName;
        low.AfterCommit(() =>
        {
            var registered = PetCreatures.RegisterBlock(id, info.Variant, template, id, gameMax, shown, source);
            // A host can define pets and tamings in the main menu before the creature catalog is ready.
            // Taming and pet placement need the game template even when the block has its own name.
            if (info.TemplateGuid == Guid.Empty && catalog is null)
                BlockRuntime.AddReady(ctx.Mod, _ =>
                {
                    var ready = NpcCompiler.GameTemplate(info.Template);
                    var name = handle.PlayerName;
                    PetCreatures.RefreshBlock(registered, ready, name.Name, name.Source);
                });
        });
        return (id, new PetCreatureInfo(id, template, info.Variant, gameMax, shown, NameSource: source));
    }

    /// <summary>The handle of the creature block a pet names (an inline one is compiled now as <paramref name="inner"/>).</summary>
    private static CreatureHandle CreatureHandleOf(BlockContext ctx, PartRef<CreatureBlock> r, string inner, string path)
    {
        if (r.Name is null)
        {
            if (ctx.Mod.Handles.TryGetValue(inner, out var known) && known is CreatureHandle same && ReferenceEquals(same.Block, r.Inline)) return same;
            return (CreatureHandle)Compiler.Define(ctx.Mod, inner, r.Inline!);
        }
        var colon = r.Name.IndexOf(':');
        if (colon > 0 && r.Name[..colon] == ctx.Mod.Id && ctx.Mod.Handles.TryGetValue(r.Name[(colon + 1)..], out var own) && own is CreatureHandle oc) return oc;
        var h = ctx.Find(r.Name, path);
        if (h is CreatureHandle ch) return ch;
        if (h is not null) throw new BlockError(ctx.Block, path, $"\"{r.Name}\" is a {h.BlockType.Name.Replace("Block", "").ToLowerInvariant()}, not a creature");
        throw new BlockError(ctx.Block, path, $"no creature block \"{r.Name}\" (a game creature is named by its creatures registry id: \"game:<name>\")");
    }

    /// <summary>A cost item that is not readable yet (a game client's OnLoad, the SDK's bake): resolved at content ready.</summary>
    internal const uint PendingItem = uint.MaxValue;

    /// <summary>An item of the item catalog (kiln.items) by name and whether it is gear; null while the catalog is not
    /// readable or the item is not there. Tests set their own.</summary>
    internal static Func<string, (ItemId Id, bool Gear)?> CatalogItem { get; set; } =
        name => Items.Available && Items.Lookup(name) is { } i ? (i.Id, i.IsGear) : null;

    /// <summary>An item of the game's data (kiln.content) by name; null when it is not there. Tests set their own.</summary>
    internal static Func<string, ItemId?> DataItem { get; set; } = name =>
    {
        try { return Content.Items.Get(name) is { } e ? new ItemId(e.Id) : null; }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException or KeyNotFoundException) { return null; }
    };

    /// <summary>An item by name and whether it is gear; null while items are not readable or it is not there. Tests set
    /// their own. The item catalog first; then the game's data, which a dedicated server has at content ready, before its
    /// world runs and its catalog is readable (as loot tables resolve their items): such an item is taken as a plain stack,
    /// since only the catalog tells gear (the SDK's bake and a game that hosts check it while compiling).</summary>
    internal static Func<string, (ItemId Id, bool Gear)?> FindItem { get; set; } =
        name => CatalogItem(name) ?? (DataItem(name) is { } id ? (id, false) : null);

    /// <summary>At content ready: the cost's item, or the mod's problem (the pending cost then refuses every revive of the
    /// pet as CostUnavailable and takes nothing).</summary>
    private static void LateCost(string mod, ulong owner, string block, PetDefinition d, string itemName, string written, Action<string> problem)
    {
        if (!ReferenceEquals(PetsRuntime.Definition(d.Id), d)) return;
        if (FindItem(itemName) is not { } found)
        {
            problem($"block {block}, revive.cost.item: {RunningGame.NoNamed("item", written)}; its revives are refused as CostUnavailable");
            return;
        }
        if (found.Gear)
        {
            problem($"block {block}, revive.cost.item: \"{written}\" is gear; a revive costs a plain stack item (its revives are refused as CostUnavailable)");
            return;
        }
        var resolved = d with { Revive = d.Revive with { Cost = d.Revive.Cost! with { Item = found.Id } } };
        Kiln.Pets.DefineAs(resolved, mod, owner, expected: d);
    }
}
