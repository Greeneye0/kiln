// SPDX-License-Identifier: MIT
// Furniture the game already has, made useful: a block names pieces of the game (or of another mod) and says they hold items, can be sat on or have a
// prompt. It counts for every such piece a player placed, the ones standing in old worlds too. Nothing is converted, moved or placed anew, and the piece's
// template stays the game's: the parts go on each placed piece while a server world runs (GameFurnitureRuntime). docs/kiln/modding/world-blocks.md,
// "Furniture the game already has".
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>
/// Pieces of furniture the game already has, and what they can do from now on: hold items (<see cref="Holds"/>), be sat on (<see cref="Sits"/>), or show a
/// prompt (<see cref="OnInteract"/>). It counts for every such piece a player placed, also the ones that stood there before your mod came. A block: in C#, or
/// in the <c>gameFurniture</c> section of <c>blocks/*.json</c>.
/// <code>
/// var mirrors = Blocks.Define("mirrors", new GameFurnitureBlock
/// {
///     Pieces = ["Prop_Decoration_*Mirror*"],
///     OnInteract = new InteractBlock { Prompt = "Look closer" },
/// });
/// GameFurniture.OnUse(mirrors, use => Greet(use.Player));
/// </code>
/// Server; asks nothing of players' games. A piece that has a prompt of the game's own (a chair, a bed, a workbench, a chest) keeps it and is left as it is;
/// <see cref="GameFurniture.Of"/> says so. One piece has one prompt: of two blocks that name the same piece, the later one counts.
/// </summary>
[Experimental("KILNX002")]
[BlockClients(ClientsLevel.None)]
public sealed record GameFurnitureBlock : IBlock
{
    /// <summary>The pieces, by the item that places them: <c>GameItems</c> constants, <c>"other-mod:name"</c>, or a pattern with <c>*</c> over the game's item
    /// names (<c>"Prop_Decoration_T1_Cabinet_*"</c>). At least one.</summary>
    public required IReadOnlyList<ItemRef> Pieces { get; init; }

    /// <summary>The pieces hold items, as a chest does. Not together with <see cref="Sits"/>: a piece has one prompt.
    /// <para>In the world's save a piece that holds something is one of the game's own storage boxes, and itself again when the world loads with your mod.
    /// Without your mod, or without Kiln, players find that box in its place with everything in it.</para></summary>
    public FurnitureStorage? Holds { get; init; }

    /// <summary>The pieces can be sat on: where the player sits, in the piece's own axes, and which way they face. One player at a time.</summary>
    public SpotBlock? Sits { get; init; }

    /// <summary>The pieces' prompt and what a use does: its word, the player's movement, what it takes and what follows. With <see cref="Sits"/> it says what
    /// else sitting down does (a bath that heals). Not here: <see cref="InteractBlock.Toggle"/> and <see cref="RequiresBlock.Uses"/>, which the game reads from
    /// a piece's template only.</summary>
    public PartRef<InteractBlock>? OnInteract { get; init; }
}

/// <summary>What a piece of furniture holds, for <see cref="GameFurnitureBlock.Holds"/>. <see cref="Containers"/> reads and changes a single piece, as with every
/// container.</summary>
[Experimental("KILNX002")]
public sealed record FurnitureStorage
{
    /// <summary>Inventory slots: whole rows of 8, up to 128. Another number is rounded up to the next row, with a warning. The game's largest box has 72: with more,
    /// a player without your mod may not see every slot of the box that is left, and nothing in it is lost. A piece that holds items when the number changes gets
    /// the new one when the world is loaded the next time, and never fewer rows than it has items in.</summary>
    public int Slots { get; init; } = 24;

    /// <summary>The window's title until a player renames the piece. Null: the game's word for a chest. At most 48 characters.</summary>
    public string? WindowTitle { get; init; }

    /// <summary>The items players may put in, as <see cref="ContainerBlock.Accepts"/>. Null: every item.</summary>
    public ItemSelector? Accepts { get; init; }

    /// <summary>What is in it counts as its base's crafting stock, as with a Magic chest.</summary>
    public bool CraftingStock { get; init; }

    /// <summary>The area deposit puts items into it, as into a Magic chest. It is crafting stock too then.</summary>
    public bool AreaDeposit { get; init; }

    /// <summary>What the piece looks like by what is in it, as <see cref="ContainerBlock.Looks"/>. Null: always itself.</summary>
    public IReadOnlyList<ContainerLook>? Looks { get; init; }

    /// <summary>The area deposit reaches crafting stock only.</summary>
    internal bool Stock => CraftingStock || AreaDeposit;
}

/// <summary>Where a placed piece stands with its <see cref="GameFurnitureBlock"/>.</summary>
[Experimental("KILNX002")]
public enum GameFurnitureStatus
{
    /// <summary>What the block gives it is on its way: a step or two, longer while a large world loads.</summary>
    Waiting = 0,
    /// <summary>Players can use it.</summary>
    Ready = 1,
    /// <summary>It stays as the game made it; <see cref="GameFurnitureInfo.Why"/> says why.</summary>
    Refused = 2,
}

/// <summary>A placed piece of furniture and what a <see cref="GameFurnitureBlock"/> makes of it.</summary>
/// <param name="Entity">The piece.</param>
/// <param name="Block">The block that counts for it: <c>"mod:name"</c>.</param>
/// <param name="Item">The item that placed it, which taking it down gives back.</param>
/// <param name="Settings">The block as it was defined.</param>
/// <param name="Interaction">Its interaction, also when the block names one of another block. Null: it has none of its own.</param>
/// <param name="Status">Where the piece stands.</param>
/// <param name="Why">Why it is refused, in words; null otherwise.</param>
[Experimental("KILNX002")]
public sealed record GameFurnitureInfo(EntityId Entity, string Block, ItemId Item, GameFurnitureBlock Settings, InteractBlock? Interaction,
    GameFurnitureStatus Status, string? Why)
{
    /// <summary>The piece's name as players see it, never null or empty.</summary>
    public string DisplayName => DisplayNames.Item(Item.Value, null).Name;
}

/// <summary>A player used a piece of furniture, or sat down on it.</summary>
/// <param name="Player">The player's entity.</param>
/// <param name="Entity">The piece.</param>
/// <param name="Block">The block that gave it the prompt: <c>"mod:name"</c>.</param>
/// <param name="Item">The item that placed the piece.</param>
[Experimental("KILNX002")]
public readonly record struct GameFurnitureUse(EntityId Player, EntityId Entity, string Block, ItemId Item);

/// <summary>The placed pieces of <see cref="GameFurnitureBlock"/>s: who uses them, which there are, and how each one stands. On the server world (a dedicated
/// server, or the game of a player who hosts).</summary>
[Experimental("KILNX002")]
[ServerOnly]
public static class GameFurniture
{
    /// <summary>The capability this needs: <c>blocks.game_furniture</c>.</summary>
    public const string Capability = "blocks.game_furniture";

    /// <summary>True while a server world runs whose placed pieces can get a prompt.</summary>
    [TickThreadOnly]
    public static bool Available => Offers.Available;

    /// <summary>Calls <paramref name="handler"/> (tick thread, as your mod) each time a player uses a piece of <paramref name="block"/>, or sits down on it, once
    /// the game has accepted that. Dispose it to end it; it ends with your mod. A block of a data file: <c>Blocks.Find("mirrors")</c>, cast to
    /// <c>BlockHandle&lt;GameFurnitureBlock&gt;</c>.</summary>
    [AnyThread]
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable OnUse(BlockHandle<GameFurnitureBlock> block, Action<GameFurnitureUse> handler)
    {
        ArgumentNullException.ThrowIfNull(block);
        ArgumentNullException.ThrowIfNull(handler);
        // late: nothing is added and nothing thrown
        if (!ModContext.TryCallerOrRetired("GameFurniture.OnUse", System.Reflection.Assembly.GetCallingAssembly(), out var mod, handler)) return GameFurnitureRuntime.NoUse;
        return GameFurnitureRuntime.AddUse(mod, $"{block.Mod}:{block.Name}", handler);
    }

    /// <summary>What a block makes of this placed piece, or null when no block names it.</summary>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    public static GameFurnitureInfo? Of(EntityId entity)
    {
        Services.RequireTickThread("GameFurniture.Of");
        return GameFurnitureRuntime.Of(entity);
    }

    /// <summary>The pieces of <paramref name="block"/> that stand in the world now.</summary>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    public static IReadOnlyList<GameFurnitureInfo> Placed(BlockHandle<GameFurnitureBlock> block)
    {
        ArgumentNullException.ThrowIfNull(block);
        Services.RequireTickThread("GameFurniture.Placed");
        return GameFurnitureRuntime.Placed($"{block.Mod}:{block.Name}");
    }
}

internal static partial class Compiler
{
    private static BlockHandle DefineGameFurniture(BlockContext ctx, Lowered low, string name, GameFurnitureBlock b)
    {
        if (b.Pieces is not { Count: >= 1 and <= 1024 }) throw new BlockError(ctx.Block, "pieces", "names 1 to 1024 pieces or patterns");
        for (var n = 0; n < b.Pieces.Count; n++)
            if (string.IsNullOrWhiteSpace(b.Pieces[n].Value)) throw new BlockError(ctx.Block, $"pieces[{n}]", "the name of the item that places the piece, not empty");
        var i = b.OnInteract != null ? ctx.Part(b.OnInteract, "onInteract") : null;
        if (b.Holds == null && b.Sits == null && i == null)
            throw new BlockError(ctx.Block, null, "gives the pieces nothing to do: say holds, sits or onInteract");
        if (b.Holds != null && b.Sits != null) throw new BlockError(ctx.Block, "sits", "holds and sits: a piece has one prompt, so it is a chest or a seat, not both");
        if (b.Holds != null && i != null) throw new BlockError(ctx.Block, "onInteract", "holds and onInteract: a piece has one prompt, and the chest's opens its window");

        var id = $"{ctx.Mod.Id}:{name}";
        var json = new JsonObject { ["id"] = id, ["pieces"] = new JsonArray(b.Pieces.Select(p => (JsonNode?)JsonValue.Create(p.Value)).ToArray()) };
        if (b.Sits is { } sits)
        {
            CheckSpot(ctx, sits, "sits");
            json["sits"] = new JsonObject { ["at"] = new JsonArray(sits.At.X, sits.At.Y, sits.At.Z), ["facing"] = sits.Facing };
        }
        var plan = new GameFurniturePlan(id, ctx.Mod.Id, name, b, i);
        if (b.Holds is { } holds) json["holds"] = FurnitureHolds(ctx, holds, plan);
        if (i != null) json["onInteract"] = FurnitureUse(ctx, low, name, i, plan);
        plan.Verb = i?.Verb?.Id ?? (b.Holds != null ? InteractVerb.Open.Id : b.Sits != null ? InteractVerb.Sit.Id : InteractVerb.Use.Id);
        plan.Sequence = i?.Plays?.Id ?? (b.Holds != null ? InteractPlay.Chest.Id : b.Sits != null ? InteractPlay.Sit.Id : OfferSequences.Touch);
        low.Json["gameFurniture"] = json;
        low.AfterCommit(() => GameFurnitureRuntime.Register(plan));
        return new BlockHandle<GameFurnitureBlock>(ctx.Mod.Id, name, BlockIds.Derive(ctx.Mod.Id, "game-furniture", name), id, b);
    }

    private static JsonObject FurnitureHolds(BlockContext ctx, FurnitureStorage holds, GameFurniturePlan plan)
    {
        var slots = ContainerSlots(holds.Slots);
        if (slots != holds.Slots) ctx.Warn("holds.slots", SlotsSaid(holds.Slots, slots));
        try { plan.Title = ResolveWindowTitle(ctx, holds.WindowTitle); }
        catch (BlockError e) when (e.Field == "windowTitle") { throw new BlockError(ctx.Block, "holds.windowTitle", e.Problem); }
        if (slots > GameFurnitureParts.LargestBox)
            ctx.Warn("holds.slots", $"{slots} slots are more than the game's largest box has ({GameFurnitureParts.LargestBox}): without this mod the game keeps what is in them, in a box with more slots than it was made for");
        plan.Slots = slots;
        var json = new JsonObject { ["slots"] = slots, ["craftingStock"] = holds.Stock };
        if (holds.AreaDeposit) json["areaDeposit"] = true;
        if (plan.Title != null) json["windowTitle"] = plan.Title;
        if (holds.Accepts is { } accepts) json["accepts"] = JsonNode.Parse(accepts.ToJson());
        if (holds.Looks is { Count: > 0 } looks)
        {
            plan.Looks = CompileLooks(ctx, looks, "holds.looks", starter: null, animated: false);
            json["looks"] = LooksJson(plan.Looks);
        }
        return json;
    }

    // As a prop's spot (FurnitureCompiler.Spot), for a piece whose template stays the game's.
    private static void CheckSpot(BlockContext ctx, SpotBlock s, string path)
    {
        if (!float.IsFinite(s.At.X) || !float.IsFinite(s.At.Y) || !float.IsFinite(s.At.Z) || Math.Abs(s.At.X) > 10 || Math.Abs(s.At.Y) > 10 || Math.Abs(s.At.Z) > 10)
            throw new BlockError(ctx.Block, $"{path}.at", $"[{s.At.X}, {s.At.Y}, {s.At.Z}]: metres from the piece's origin, within 10 each way");
        if (!double.IsFinite(s.Facing)) throw new BlockError(ctx.Block, $"{path}.facing", $"{s.Facing} is not a number of degrees");
    }

    /// <summary>The use of a piece whose template stays the game's: the prompt and the movement go on the piece, every check and effect is Kiln's on the server.</summary>
    private static JsonObject FurnitureUse(BlockContext ctx, Lowered low, string name, InteractBlock i, GameFurniturePlan plan)
    {
        const string path = "onInteract.";
        // the game's lock takes nothing here, so a refusal by item or time is Kiln's too and may have effects
        CheckInteract(ctx, i with { OnRefused = null }, path);
        if (i.Toggle != null)
            throw new BlockError(ctx.Block, $"{path}toggle", "the game reads a toggle from a piece's template, which stays the game's: a prop of your own (props) can have one");
        if (i.Requires is { Uses: true })
            throw new BlockError(ctx.Block, $"{path}requires.uses", "the game's lock takes the item, and it reads that from a piece's template, which stays the game's: take it in your OnUse handler, or use a prop of your own (props)");
        if (i.OnRefused is { Count: > 0 } && i.Requires == null) throw new BlockError(ctx.Block, $"{path}onRefused", "nothing refuses: say what it takes in requires");
        var json = new JsonObject();
        if (i.Prompt is { } prompt)
        {
            try { Offers.SpecOf(prompt, 0, null); }
            catch (ArgumentException) { throw new BlockError(ctx.Block, $"{path}prompt", "a prompt is 1 to 63 bytes of text (UTF-8)"); }
            plan.Prompt = prompt;
            json["prompt"] = prompt;
        }
        if (i.Verb is { } verb) json["verb"] = verb.Key;
        if (i.Plays is { } plays) json["plays"] = plays.Sequence.ToString();
        if (i.Requires is { } r)
        {
            var req = new JsonObject();
            if (r.Item is { } item)
            {
                plan.NeedsItem = ctx.ItemName(item, $"{path}requires.item");
                (req["item"], req["count"]) = (plan.NeedsItem, r.Count);
            }
            if (r.Time is { } time) req["time"] = time == DayPart.Day ? "day" : "night";
            plan.When = States(r.When, "when");
            plan.Unless = States(r.Unless, "unless");
            if (r.If != null) req["if"] = "code";
            json["requires"] = req;

            PlayerStateId[]? States(IReadOnlyList<PlayerStateRef>? states, string field)
            {
                if (states is not { Count: > 0 }) return null;
                var ids = states.Select((s, n) => PlayerTriggers.Resolve(ctx, s, $"{path}requires.{field}[{n}]")).ToArray();
                req[field] = new JsonArray(ids.Select(s => (JsonNode?)JsonValue.Create(PlayerStates.NameOf(s) is { Length: > 0 } known ? known : $"0x{(ushort)s:x4}")).ToArray());
                return ids;
            }
        }
        plan.Effects = Program(i.Effects, "effects");
        plan.Refused = Program(i.OnRefused, "onRefused");
        if (i.Upgrade is { } up)
        {
            plan.Upgrade = UpgradeStations.StationOf(up, ctx.Mod.Id, ctx.Block, i.Prompt ?? "Rarity upgrade", null);  // its mod: Register
            json["upgrade"] = new JsonObject { ["rule"] = plan.Upgrade.Rule, ["target"] = up.Target == UpgradeTarget.Choose ? "choose" : "held", ["range"] = up.Range };
            // the rule is a block too, maybe of another mod or of a data file compiled later: looked up once the mods' pass is over
            var (rule, block, mod) = (plan.Upgrade.Rule, ctx.Block, ctx.Mod);
            low.AfterCommit(() => BlockRuntime.AddReady(mod, problem =>
            {
                if (ItemUpgrades.Find(rule, null) == null)
                    problem($"block {block}, {path}upgrade.rule: no loaded mod defines the rarity upgrade \"{rule}\" (rarityUpgrades)");
            }));
        }
        return json;

        Guid? Program(IReadOnlyList<EffectRef>? effects, string field)
        {
            if (effects is not { Count: > 0 }) return null;
            var key = $"{name}.furniture.{field}";
            var (program, blob, _, listing) = EffectEmitter.SelfProgram(ctx, key, effects, $"{path}{field}");
            low.Program(program, key, blob, listing);
            json[field] = program.ToString();
            return program;
        }
    }
}
