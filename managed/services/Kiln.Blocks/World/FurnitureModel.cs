// SPDX-License-Identifier: MIT
// Things a player uses: what happens when they do (InteractBlock), and the furniture that has a use of its own: a container, a door, a bed, a seat. C# records, and the same shape in
// blocks/*.json. Each starts from a game item of its kind, chosen here; Visual.Like names another. docs/kiln/modding/world-blocks.md.
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>What happens when a player uses a placed thing. A field left out is what its starter does: a door opens and closes, a bed is slept in. The game's own interaction does the work
/// (its prompt, what the player plays, a lock the game checks); <see cref="Effects"/> and the player checks in <see cref="Requires"/> are Kiln's, on the server.</summary>
public sealed record InteractBlock : IBlock
{
    /// <summary>The prompt's word: one of the game's (<see cref="InteractVerb.Open"/>, <see cref="InteractVerb.Sit"/>, ...), so every language has it.</summary>
    public InteractVerb? Verb { get; init; }

    /// <summary>A prompt of your own instead: the same text in every language.</summary>
    public string? Prompt { get; init; }

    /// <summary>What the player plays when they use it: one of the game's (<see cref="InteractPlay.Sit"/>, <see cref="InteractPlay.Sleep"/>, ...), or a sequence's GUID.</summary>
    public InteractPlay? Plays { get; init; }

    /// <summary>Two states, and each use flips it: the game's toggle, as a door's. The guest's sequence flips it, so a toggle with <see cref="Plays"/> plays one that does.</summary>
    public ToggleBlock? Toggle { get; init; }

    /// <summary>What it takes to use it. Refused, the game's interaction is declined and the player's sequence stops.</summary>
    public RequiresBlock? Requires { get; init; }

    /// <summary>What happens to the player once the game has accepted the use.</summary>
    public IReadOnlyList<EffectRef>? Effects { get; init; }

    /// <summary>What happens to the player when <see cref="Requires"/> refuses them.</summary>
    public IReadOnlyList<EffectRef>? OnRefused { get; init; }

    /// <summary>The use raises an item's rarity by one step of a rarity upgrade rule (<c>RarityUpgradeBlock</c>), on the server
    /// once the game has accepted it: the item in the player's hand, or (<see cref="UpgradeTarget.Choose"/>) the one they pick
    /// in a window on a Kiln player's game. The player is told the outcome. Without <see cref="Plays"/> the player plays the
    /// hand on it (<see cref="InteractPlay.Toggle"/>), which replaces what the starter's own use did (a station's menu).
    /// Capability <c>blocks.upgrade_station</c>.</summary>
    public UpgradeAction? Upgrade { get; init; }

    /// <summary>The use opens the text window for the player, with the text of this place (a name in the block's
    /// <see cref="PropBlock.Texts"/>; a place without a name is <c>"text"</c>), and what they confirm stands on the thing.
    /// The place says who may (<see cref="TextPlace.Writers"/>). Without <see cref="Plays"/> the player plays the hand on it.
    /// From code: <see cref="PlacedTexts.Ask"/>. Since 1.0.</summary>
    public string? Write { get; init; }
}

/// <summary>A toggle's prompts, and how it starts. A prompt left out is its starter's: a door's open and close.</summary>
public sealed record ToggleBlock
{
    /// <summary>The prompt while it is off: one of the game's words.</summary>
    public InteractVerb? On { get; init; }
    /// <summary>The prompt while it is on: one of the game's words.</summary>
    public InteractVerb? Off { get; init; }
    /// <summary>A prompt of your own while it is off, the same in every language. Wins over <see cref="On"/>.</summary>
    public string? OnPrompt { get; init; }
    /// <summary>A prompt of your own while it is on. Wins over <see cref="Off"/>.</summary>
    public string? OffPrompt { get; init; }
    /// <summary>It is on when placed: a door stands open.</summary>
    public bool StartsOn { get; init; }
}

/// <summary>When a player may use it. <see cref="Item"/>, <see cref="Uses"/> and <see cref="Time"/> are the game's own lock, so a player's game shows it locked; <see cref="When"/>,
/// <see cref="Unless"/> and <see cref="If"/> are checked by Kiln on the server, which declines the use the way the game does.</summary>
public sealed record RequiresBlock
{
    /// <summary>An item in the player's bag: a <c>GameItems</c> constant or an item of this mod.</summary>
    public ItemRef? Item { get; init; }
    /// <summary>How many of <see cref="Item"/>.</summary>
    public int Count { get; init; } = 1;
    /// <summary>The use takes <see cref="Item"/> from the bag, as a lockpick goes.</summary>
    public bool Uses { get; init; }
    /// <summary>Only by day, or only by night.</summary>
    [JsonConverter(typeof(NamedNullableConverter<DayPart>))]
    public DayPart? Time { get; init; }
    /// <summary>Only while the player is in one of these states.</summary>
    public IReadOnlyList<PlayerStateRef>? When { get; init; }
    /// <summary>Not while the player is in any of these.</summary>
    public IReadOnlyList<PlayerStateRef>? Unless { get; init; }
    /// <summary>From code: your own check, on the tick thread.</summary>
    [JsonIgnore]
    public Func<Player, bool>? If { get; init; }
}

/// <summary>Day (the game's day phase, from 06:00 by default) or night.</summary>
public enum DayPart
{
    /// <summary>Only by day: the game's day phase.</summary>
    Day,
    /// <summary>Only by night.</summary>
    Night,
}

/// <summary>A prompt's word: the game's own, so every language has it. <see cref="Id"/> is the game's loca tag; <see cref="Reference"/> its GUID, where the game keeps one.</summary>
/// <param name="Key">The name JSON uses for it, such as <c>"open"</c>.</param>
/// <param name="Id">The game's loca tag.</param>
/// <param name="Reference">The game's GUID of the word, or null where the game keeps none.</param>
[JsonConverter(typeof(PremadeConverter<InteractVerb>))]
public sealed record InteractVerb(string Key, uint Id, string? Reference = null) : IPremade
{
    /// <summary>The game's <c>open</c> prompt.</summary>
    public static readonly InteractVerb Open = new("open", 0x4e82e309, "0af70198-e619-46df-a6ce-65fb60878a59");
    /// <summary>The game's <c>close</c> prompt.</summary>
    public static readonly InteractVerb Close = new("close", 0x3959a87f, "da5990c2-f8f0-413c-bb4d-fe057f4b4ca1");
    /// <summary>The game's <c>use</c> prompt.</summary>
    public static readonly InteractVerb Use = new("use", 0xc22a47e8, "6f9f9f8b-b23a-48e2-a684-86f41cebddf1");
    /// <summary>The game's <c>activate</c> prompt.</summary>
    public static readonly InteractVerb Activate = new("activate", 0xc3d944f7, "b7a2ef75-8469-4c5e-8268-b009016713a0");
    /// <summary>The game's <c>deactivate</c> prompt.</summary>
    public static readonly InteractVerb Deactivate = new("deactivate", 0x4ac71b17, "2442f0e9-f3b8-4a68-bf0a-2abdbe57dd50");
    /// <summary>The game's <c>flip</c> prompt.</summary>
    public static readonly InteractVerb Flip = new("flip", 0x65bbaf0f, "4ebf2d0d-a845-4d04-8049-39212ece043a");
    /// <summary>The game's <c>read</c> prompt.</summary>
    public static readonly InteractVerb Read = new("read", 0x631937dc, "b6287321-1aa4-4eb9-a7e6-85cfa241e1c9");
    /// <summary>The game's <c>sit</c> prompt.</summary>
    public static readonly InteractVerb Sit = new("sit", 0xdfb7e778);
    /// <summary>The game's <c>sleep</c> prompt.</summary>
    public static readonly InteractVerb Sleep = new("sleep", 0xc4e0f1cb);
    /// <summary>The game's <c>search</c> prompt.</summary>
    public static readonly InteractVerb Search = new("search", 0x9a599d0b);
    /// <summary>The game's <c>inspect</c> prompt.</summary>
    public static readonly InteractVerb Inspect = new("inspect", 0x260798eb);
    /// <summary>The game's <c>talk</c> prompt.</summary>
    public static readonly InteractVerb Talk = new("talk", 0xd9861c4b);
    /// <summary>The game's <c>craft</c> prompt.</summary>
    public static readonly InteractVerb Craft = new("craft", 0xe0a9e31d);
    /// <summary>The game's <c>collect</c> prompt.</summary>
    public static readonly InteractVerb Collect = new("collect", 0x9095e8bd);
    /// <summary>The game's <c>harvest</c> prompt.</summary>
    public static readonly InteractVerb Harvest = new("harvest", 0x5e09f8d2);
    /// <summary>The game's <c>drink</c> prompt.</summary>
    public static readonly InteractVerb Drink = new("drink", 0xc2f79d24);
    internal static readonly InteractVerb[] All = [Open, Close, Use, Activate, Deactivate, Flip, Read, Sit, Sleep, Search, Inspect, Talk, Craft, Collect, Harvest, Drink];
}

/// <summary>What a player plays when they use something: one of the game's sequences, or any sequence by GUID (<c>new InteractPlay("mine", guid)</c>; in JSON the GUID).</summary>
/// <param name="Key">The name JSON uses for it, such as <c>"sit"</c>.</param>
/// <param name="Sequence">The GUID of the sequence that plays.</param>
[JsonConverter(typeof(InteractPlayConverter))]
public sealed record InteractPlay(string Key, Guid Sequence) : IPremade
{
    /// <summary>Sits down on the spot the seat says: <c>Interaction_Sit</c>.</summary>
    public static readonly InteractPlay Sit = new("sit", new("b5e65ebc-c1fc-4fef-a127-d133512fa701"));
    /// <summary>Lies down and sleeps, the game's rest: <c>Interaction_Sleep</c>.</summary>
    public static readonly InteractPlay Sleep = new("sleep", new("5bd75f9b-d11f-428c-be3a-3c84653953cf"));
    /// <summary>A hand on it: <c>Interaction_Toggle</c>, a door's.</summary>
    public static readonly InteractPlay Toggle = new("toggle", new("241feba6-9ea8-43b2-b10f-e93f3573a697"));
    /// <summary>Opens a chest and its inventory screen: <c>Interaction_InventoryUi_StorageChest</c>.</summary>
    public static readonly InteractPlay Chest = new("chest", new("18078bb8-3071-421c-bce6-43ac7a77b67c"));
    /// <summary>Opens the inventory screen: <c>Interaction_InventoryUi</c>.</summary>
    public static readonly InteractPlay Inventory = new("inventory", new("982133d3-39f4-45ca-a333-14b88556fb42"));
    /// <summary><c>Interaction_Read_Lore</c>.</summary>
    public static readonly InteractPlay Read = new("read", new("de1779b3-7bf7-4c9a-97da-54f97c52ca9c"));
    /// <summary><c>Interaction_Talk</c>.</summary>
    public static readonly InteractPlay Talk = new("talk", new("76b18061-d903-44fd-8401-8e4b58c6ff25"));
    /// <summary><c>Interaction_Drink_from_Container</c>, a well's.</summary>
    public static readonly InteractPlay Drink = new("drink", new("65d657c8-66e9-43b5-af5a-d0c80739dcdc"));
    internal static readonly InteractPlay[] All = [Sit, Sleep, Toggle, Chest, Inventory, Read, Talk, Drink];

    /// <summary>The game's id of the sequence: FNV-1a of its GUID.</summary>
    public uint Id => BlockIds.Fnv(Sequence);
}

/// <summary>Where on the thing the player sits or lies, in its own axes: metres from its origin, and which way they face, in degrees about the vertical (0: its +z).</summary>
public sealed record SpotBlock
{
    /// <summary>Metres from the thing's origin, in its own axes.</summary>
    public Vector3 At { get; init; }
    /// <summary>Degrees about the vertical, which way the player faces. 0 is its +z.</summary>
    public double Facing { get; init; }
}

/// <summary>What a container is made into from its storage window, and what that costs (<see cref="ContainerBlock.Upgrade"/>,
/// <see cref="ContainerBlock.StockUpgrade"/>).</summary>
public sealed record ContainerUpgrade
{
    /// <summary>The <see cref="ContainerBlock"/> it becomes: one of this mod's by name, <c>"other-mod:name"</c>, or the handle <see cref="Blocks.Define{T}"/>
    /// returned. For <see cref="ContainerBlock.Upgrade"/> only; <see cref="ContainerBlock.StockUpgrade"/> keeps the piece.</summary>
    public ItemRef? To { get; init; }

    /// <summary>What it costs. More than eight kinds of item is untested and says so. The game takes them from the player's bag and their base's crafting stock, and shows the button once the
    /// player knows one of them.</summary>
    public IDictionary<ItemRef, int> Needs { get; init; } = new Dictionary<ItemRef, int>();

    /// <summary>Two are the same when they become the same for the same price.</summary>
    /// <param name="other">The other one.</param>
    public bool Equals(ContainerUpgrade? other) => other is not null && To == other.To && Needs.Count == other.Needs.Count && Needs.All(n => other.Needs.TryGetValue(n.Key, out var c) && c == n.Value);
    /// <summary>The hash code that goes with <see cref="Equals(ContainerUpgrade)"/>.</summary>
    public override int GetHashCode() => HashCode.Combine(To, Needs.Count);
    /// <summary>The upgrade in a few words, for a log.</summary>
    public override string ToString() => $"{(To is { } to ? $"{to} for " : "")}{string.Join(", ", Needs.Select(n => $"{n.Value} {n.Key}"))}";
}

/// <summary>Something that holds items, as the game's chests do. It starts from the game's small chest with its lid and sounds. The game's own upgrade is
/// not offered on it, it would turn it into one of the game's chests: <see cref="Upgrade"/> and <see cref="StockUpgrade"/> are its own. An
/// <c>UpgradeStorage</c> field in <see cref="PropBlock.TweakPlaced"/> keeps the game's.</summary>
public sealed record ContainerBlock : PropBlock
{
    /// <summary>Inventory slots: 8, 16, 24 and so on up to 128, because the game counts them in rows of 8. Another number gets the next whole row
    /// (30 gives 32), one above 128 gets 128, and Kiln warns with both numbers. Null: the starter's.</summary>
    public int? Slots { get; init; }

    /// <summary>True: the container counts as its base's crafting stock (linked storage: stations and crafting from base storage draw from it, as Magic chests do).
    /// False: takes crafting stock off even if the starter (<see cref="VisualBlock.Like"/>) is a Magic chest. Null: the starter's.</summary>
    public bool? CraftingStock { get; init; }

    /// <summary>True: quick-stack area deposits into base storage can deposit into this container (also enables <see cref="CraftingStock"/> when <see cref="CraftingStock"/> is null;
    /// refused when <see cref="CraftingStock"/> is false). False: turns area deposits off while keeping crafting stock. Null: the starter's (or false when <see cref="CraftingStock"/>
    /// is added to a non-Magic starter).</summary>
    public bool? AreaDeposit { get; init; }

    /// <summary>A title for the chest's screen (in place of the game's "Storage Chest"), given as the container's name: opt-in. Null or empty
    /// (the default): no title, and nothing is renamed or searched for. Set it to any text within the game's Rename limits (48 characters,
    /// 64 UTF-8 bytes, no control characters other than tab), the block's own name included (<c>WindowTitle = "Icebox"</c> beside
    /// <c>Name = "Icebox"</c>). Kiln gives it on the server once for each placed container (by its template and spot, kept in the world's
    /// data), within a few seconds, and only to one without a name: a player's Rename or a mod's <see cref="Items.SetContainerName"/> is
    /// never overwritten, and a name cleared later stays cleared. Placed containers in an existing save are titled too (if unnamed).</summary>
    public string? WindowTitle { get; init; }

    /// <summary>What it holds when it is placed: a <see cref="LootTableBlock"/> of this mod by name (<c>"other-mod:name"</c> for another's), or one written here. Kiln rolls it on the server
    /// and gives the stacks into the container once for each container it finds: after a restart, or when the container is placed again on the same spot, it is not filled again, and what
    /// a player took out stays out. Take care with a container a player can make: each new spot is a new fill.</summary>
    public PartRef<LootTableBlock>? DefaultLoot { get; init; }

    /// <summary>The items players may put in (<c>"game:*_food_*"</c>, <c>ItemSelector.Where("category", "food")</c>), by hand or with one of the game's buttons:
    /// a drag, a part of a stack, a swap, Move All, Quick Stack, the area deposit. A player who tries another item keeps it and reads why. Null: every item.
    /// <para>It takes nothing out: what is inside when the setting comes or changes stays and can always be taken out. <see cref="DefaultLoot"/> and a mod's own
    /// calls are not refused: ask <see cref="Containers.Accepts"/> first. One placed container can have its own (<see cref="Containers.SetAccepts"/>). Kiln's, on the
    /// server: in a game without Kiln the item goes back to where it was.</para></summary>
    public ItemSelector? Accepts { get; init; }

    /// <summary>What it looks like by what is in it: the first look whose conditions are met shows, to every player; when none is met, its own
    /// (<see cref="PropBlock.Visual"/>). Only the picture changes. Null: always its own. Since 1.0.
    /// <para>Twenty stacks moved in one go are one change: it is worked out when the contents have been still for a moment, at most once a second. A mod's own
    /// <see cref="PropModels.Set"/> for a placed one shows instead, for as long as it is set. The container's own model and these must go together: a container
    /// with a lid that moves takes only models with the same skeleton (<see cref="LidBlock.Moves"/>).</para></summary>
    public IReadOnlyList<ContainerLook>? Looks { get; init; }

    /// <summary>Another container of a mod that players can make of this one, with the upgrade button of the game's storage window: it takes this one's place with its look and
    /// its slots, and every item stays where it was. Null: no such button.
    /// <para>A target with fewer slots is omitted with a warning. What was set on this one container (<see cref="Containers"/>) goes
    /// over; it is a new entity, so what a mod keeps by <see cref="EntityId"/> does not (<see cref="ContainerUpgradedEvent"/> says both). A mod can refuse it:
    /// <c>ContainerActionEvent</c> with the action <c>Upgrade</c>.</para></summary>
    public ContainerUpgrade? Upgrade { get; init; }

    /// <summary>What players pay, in the same window, to make this one container their base's crafting stock, as a Magic chest is. The piece stays what it is, with its look, its
    /// slots and its items (<see cref="Containers.SetCraftingStock"/>, kept with the world). Null: no such button. Outside a base it is refused and nothing is paid.
    /// <para>Taking it down returns its own item and spends the upgrade price permanently. To let the player move it with its upgrade,
    /// use <see cref="Upgrade"/> to a second <see cref="ContainerBlock"/> with <see cref="CraftingStock"/> set to true.</para></summary>
    public ContainerUpgrade? StockUpgrade { get; init; }

    /// <summary>How its lid moves. Null: the starter's.</summary>
    public LidBlock? Lid { get; init; }
}

/// <summary>One look of a container by its contents (<see cref="ContainerBlock.Looks"/>): a model, and when it shows. Every condition that is
/// written must be met; one without any always is, so it goes last.</summary>
public sealed record ContainerLook
{
    /// <summary>The model: a .glb or .gltf in the mod's folder (<c>kiln cook</c> finds it in blocks/*.json), <c>item:&lt;name&gt;</c> for the model of an item of the game or
    /// of a mod, <c>prop:&lt;template name&gt;</c> for a placed piece's, or a model's GUID. A model of the mod's own needs <c>clients: mod</c>.</summary>
    [ClientsModWhen(WornLook.OwnModel)]
    public required string Model { get; init; }

    /// <summary>At least this share of its slots holds something: 0.5 is half of them, 1 all. How many items are in a slot doesn't count. Null: any.</summary>
    public double? FullAtLeast { get; init; }

    /// <summary>At most this share of its slots holds something: 0 is an empty container. Null: any.</summary>
    public double? FullAtMost { get; init; }

    /// <summary>It holds at least one of these items (<c>"game:*_food_*"</c>, <c>ItemSelector.Where("category", "food")</c>). Null: whatever it holds.</summary>
    public ItemSelector? Holds { get; init; }
}

/// <summary>A container's lid: the game's toggle animation, which the container's use flips. A field left out is the starter's. The lid is a client sight: the server only carries the toggle,
/// so a player's game has to be where its movement is checked (docs/kiln/modding/world-blocks.md, "What players' games need").</summary>
public sealed record LidBlock
{
    /// <summary>False: nothing moves (a barrel, a pile of sacks, a model of yours with no lid): the toggle animation is taken off. The container still opens its screen.</summary>
    public bool Moves { get; init; } = true;

    /// <summary>The animation graph that moves it, by GUID: a game graph (<c>kiln catalog graphs</c> lists them, with their states) or one your assets serve. Null: the starter's.</summary>
    public Guid? Graph { get; init; }

    /// <summary>The graph's state while the lid is open, by GUID. Null: the game's open state, which every game lid has (<see cref="Open"/>).</summary>
    public Guid? OpenState { get; init; }

    /// <summary>The graph's state while the lid is shut, by GUID. Null: the game's shut state (<see cref="Shut"/>).</summary>
    public Guid? ShutState { get; init; }

    /// <summary>The state the game's lids and doors play while open.</summary>
    public static readonly Guid Open = new("bcf39dc8-d81e-450a-a77d-3b626d4106c4");

    /// <summary>The state the game's lids and doors play while shut.</summary>
    public static readonly Guid Shut = new("48775f5b-13ed-442a-9c6e-cec65ae16342");
}

/// <summary>A door: it opens and closes for whoever uses it, and paths and water follow it, as the game's doors do. It starts from the game's wooden door.</summary>
public sealed record DoorBlock : PropBlock
{
    /// <summary>Which way it swings. <see cref="DoorSide.Both"/>: away from whoever uses it, as the game's wooden door. <see cref="DoorSide.Front"/> or <see cref="DoorSide.Back"/>: always the front way or the back way,
    /// whichever side the player stands on, as the game's doors that swing one way only. The angle is in the animation, and a door with a model of yours has none of its own yet. Null: the starter's.</summary>
    [JsonConverter(typeof(NamedNullableConverter<DoorSide>))]
    public DoorSide? Opens { get; init; }

    /// <summary>Which side a player can use it from. <see cref="DoorSide.Both"/> (the default): either. <see cref="DoorSide.Front"/> or <see cref="DoorSide.Back"/>: a player on the other side is declined, the way
    /// Kiln's other checks decline (<see cref="InteractBlock.Requires"/>), so a door that is a wall from one side. Kiln's, on the server. Front is the side the game calls its front: the side its
    /// swing, <see cref="Opens"/>, calls the front way.</summary>
    [JsonConverter(typeof(NamedNullableConverter<DoorSide>))]
    public DoorSide? Sides { get; init; }
}

/// <summary>A door's side: its front, its back, or both.</summary>
public enum DoorSide
{
    /// <summary>Either side. For <see cref="DoorBlock.Opens"/>, away from whoever uses it; for <see cref="DoorBlock.Sides"/>, a player may use it from either side.</summary>
    Both,
    /// <summary>The front side: for <see cref="DoorBlock.Opens"/> always the front way, for <see cref="DoorBlock.Sides"/> only a player on the front side may use it.</summary>
    Front,
    /// <summary>The back side: for <see cref="DoorBlock.Opens"/> always the back way, for <see cref="DoorBlock.Sides"/> only a player on the back side may use it.</summary>
    Back,
}

/// <summary>A bed: the game's sleep and rest (a player who sleeps in it gets the game's rested status, by the comfort around them), and comfort of the bed category. It starts from the game's wooden bed.
/// <see cref="SpawnPoint"/> and <see cref="SkipsNight"/> are Kiln's, on the server: the game's beds do neither.</summary>
public sealed record BedBlock : PropBlock
{
    /// <summary>Where the player lies. Null: the starter's spot, which fits its model.</summary>
    public SpotBlock? Lies { get; init; }
    /// <summary>A player who dies comes back at the last of these beds they used in this world, if it still stands.</summary>
    public bool SpawnPoint { get; init; }
    /// <summary>When every player in the world sleeps at night, in beds that say this, the morning comes.</summary>
    public bool SkipsNight { get; init; }
}

/// <summary>A seat: the game's sitting, and comfort of the chair category. It starts from the game's wooden chair.</summary>
public sealed record SeatBlock : PropBlock
{
    /// <summary>Where the player sits. Null: the starter's spot, which fits its model.</summary>
    public SpotBlock? Sits { get; init; }
}

internal sealed class InteractPlayConverter : JsonConverter<InteractPlay>
{
    public override InteractPlay? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        var text = r.GetString();
        if (InteractPlay.All.FirstOrDefault(x => x.Key == text) is { } premade) return premade;
        if (Guid.TryParse(text, out var g)) return new InteractPlay(text!, g);
        throw new JsonException($"\"{text}\" is not an InteractPlay; there are {string.Join(", ", InteractPlay.All.Select(x => x.Key))}, or a sequence's GUID");
    }

    public override void Write(Utf8JsonWriter w, InteractPlay v, JsonSerializerOptions o) => w.WriteStringValue(InteractPlay.All.Contains(v) ? v.Key : v.Sequence.ToString());
}

/// <summary>An optional enum by its camel-case name; a mistake lists the names.</summary>
internal sealed class NamedNullableConverter<T> : JsonConverter<T?> where T : struct, Enum
{
    public override T? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => r.TokenType == JsonTokenType.Null ? null : new NamedEnumConverter<T>().Read(ref r, typeof(T), o);

    public override void Write(Utf8JsonWriter w, T? v, JsonSerializerOptions o)
    {
        if (v is { } x) w.WriteStringValue(NamedEnumConverter<T>.Name(x));
        else w.WriteNullValue();
    }
}

internal static class FurnitureJson
{
    public static readonly (string Section, Func<ModBlocks, string, JsonElement, BlockHandle> Make)[] Kinds =
    [
        ("containers", BlockJson.Make<ContainerBlock>), ("doors", BlockJson.Make<DoorBlock>), ("beds", BlockJson.Make<BedBlock>), ("seats", BlockJson.Make<SeatBlock>),
        ("interactions", BlockJson.Make<InteractBlock>), ("blueprints", BlockJson.Make<BlueprintBlock>), ("scaledShapes", BlockJson.Make<ScaledShapeBlock>), ("bodyPlaces", BlockJson.Make<BodyPlaceBlock>), ("bodyRegions", BlockJson.Make<BodyRegionBlock>), ("hair", BlockJson.Make<HairBlock>), ("beards", BlockJson.Make<BeardBlock>), ("bodyParts", BlockJson.Make<BodyPartBlock>),
        ("boneSets", BlockJson.Make<BoneSetBlock>), ("boneClips", BlockJson.Make<BoneClipBlock>),
    ];
}
