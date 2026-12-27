// SPDX-License-Identifier: MIT
// Containers as a mod sets them up, one placed container at a time (since 1.0): what a player may put in, and whether it is its
// base's crafting stock. The rules live in
// ContainerRules.cs, the check itself in kiln-items (native/services/items/containers.cpp). docs/kiln/modding/inventory.md.
namespace Kiln;

/// <summary>What one placed container is set to, whichever way it was set.</summary>
/// <param name="Container">The container.</param>
/// <param name="Accepts">The items players may put in; null: every item.</param>
/// <param name="OwnAccepts">True: this one container was given <paramref name="Accepts"/>. False: its block has it, or nothing has.</param>
/// <param name="CraftingStock">This one container's own crafting stock setting; null: it is what its kind is. What its base counts now is <see cref="Bases.Storage"/>.</param>
/// <param name="AreaDeposit">This one container's own area deposit setting; null: as its kind. Which containers of a base take deposits now is <see cref="Bases.Storage"/> with <c>deposit</c>.</param>
/// <param name="Upgrade">The other container its storage window offers to make of it now (<see cref="ContainerBlock.Upgrade"/>), with the cost; null: none.</param>
/// <param name="StockUpgrade">What its storage window asks for making it crafting stock now (<see cref="ContainerBlock.StockUpgrade"/>); null: not offered, also once it is.</param>
public sealed record ContainerSettings(EntityId Container, ItemSelector? Accepts, bool OwnAccepts, bool? CraftingStock, bool? AreaDeposit,
    ContainerUpgrade? Upgrade, ContainerUpgrade? StockUpgrade)
{
    /// <summary>The settings in one line, for a log.</summary>
    public override string ToString() =>
        $"container {Container}: takes {Accepts?.ToJson() ?? "everything"}{(OwnAccepts ? " (its own setting)" : "")}" +
        $"{(CraftingStock is { } s ? $", {(s ? "" : "no ")}crafting stock" : "")}{(AreaDeposit is { } d ? $", {(d ? "" : "no ")}area deposits" : "")}" +
        $"{(Upgrade is { } up ? $", upgrade to {up}" : "")}{(StockUpgrade is { } on ? $", crafting stock for {on}" : "")}";
}

/// <summary>What became of a change to a placed container.</summary>
/// <param name="Done">The change holds now (a filter within a moment: its items are looked up first).</param>
/// <param name="Kept">It is kept with the world and there again after a restart, while the mod that set it is loaded.</param>
/// <param name="Message">What happened, or why nothing did.</param>
public sealed record ContainerChange(bool Done, bool Kept, string Message);

/// <summary>A player tried to put items into a container that does not take them (<see cref="ContainerBlock.Accepts"/>,
/// <see cref="Containers.SetAccepts"/>). Posted once for each try on the server, after the game refused it: nothing moved. The
/// player has been told already.</summary>
[ServerOnly]
public sealed class ContainerRefusedEvent : KilnEvent, IEntityEvent
{
    internal ContainerRefusedEvent(EntityId container, EntityId player, ItemId item, int kinds)
    {
        Container = container;
        Player = player;
        Item = item;
        Kinds = kinds;
    }

    /// <summary>The container that did not take them.</summary>
    public EntityId Container { get; }
    /// <summary>The player who tried; <see cref="EntityId.None"/> when the game names none.</summary>
    public EntityId Player { get; }
    /// <summary>The item, or the first of them.</summary>
    public ItemId Item { get; }
    /// <summary>How many different items this one try left out.</summary>
    public int Kinds { get; }
    /// <summary>True when <paramref name="entity"/> is the container or the player.</summary>
    /// <param name="entity">The entity.</param>
    public bool Involves(EntityId entity) => entity == Container || entity == Player;
    /// <summary>The event in one line, for a log.</summary>
    public override string ToString() => $"container {Container} did not take item {Item} from {Player}{(Kinds > 1 ? $" and {Kinds - 1} more" : "")}";
}

/// <summary>One placed container's own settings, whatever put it there: a mod's block, the game's chest, a piece of furniture
/// with storage. On the server (or in a game that hosts), on the tick thread.</summary>
/// <remarks>
/// <para>A setting is kept with the container in the world's own data. It counts while the mod that made it is loaded; without
/// the mod the container is an ordinary one with everything still in it. It goes with the container when that is picked up or
/// destroyed.</para>
/// <para>A filter is for what players put in, by hand or with one of the game's buttons. It never takes anything out, and what
/// is inside can always be taken out. A mod's own calls (<c>Items.Give</c>, <c>Items.Move</c>, <c>Items.MoveAll</c>) are not
/// refused. The same goes for <see cref="ContainerBlock.DefaultLoot"/>. Ask <see cref="Accepts"/> before putting items in.</para>
/// <para>Crafting stock is what a Magic chest is: the stations of its base and crafting at them take from it. It needs a base;
/// outside one the setting does nothing.</para>
/// </remarks>
/// <example><code>
/// Containers.SetAccepts(chest, ItemSelector.Where("category", "food"));
/// if (Containers.Accepts(chest, item)) Items.Give(chest, item, 5);
/// </code></example>
[ServerOnly]
public static class Containers
{
    /// <summary>True when filters work here. False: this game build or this side has none, and every container takes everything;
    /// <see cref="SetAccepts"/>' message says why.</summary>
    public static bool FiltersAvailable => ModContext.TryCaller("Containers.FiltersAvailable", out _) && ContainerRules.FiltersAvailable;

    private static readonly ContainerChange Unloaded = new(false, false, "the calling mod has unloaded");

    /// <summary>Which items players may put into this one container. It counts instead of its block's
    /// <see cref="ContainerBlock.Accepts"/>.</summary>
    /// <param name="container">The placed container.</param>
    /// <param name="accepts">The items. Null: its own setting goes, and its block's counts again. <see cref="ItemSelector.All"/>:
    /// everything, also when its block takes less.</param>
    /// <returns>Whether it holds, and whether it is kept with the world.</returns>
    [TickThreadOnly]
    public static ContainerChange SetAccepts(EntityId container, ItemSelector? accepts)
    {
        if (!ModContext.TryCaller("Containers.SetAccepts", out var caller)) return Unloaded;
        Services.RequireTickThread("Containers.SetAccepts");
        return ContainerRules.SetAccepts(container, accepts, caller?.Info.Id ?? "", keep: true);
    }

    /// <summary>Whether players may put the item into the container: what a mod asks before it puts one in itself. True where
    /// nothing filters.</summary>
    /// <param name="container">The placed container.</param>
    /// <param name="item">The item.</param>
    [TickThreadOnly]
    public static bool Accepts(EntityId container, ItemId item)
    {
        if (!ModContext.TryCaller("Containers.Accepts", out _)) return false;
        Services.RequireTickThread("Containers.Accepts");
        return ContainerRules.Accepts(container, item);
    }

    /// <summary>Makes this one container its base's crafting stock, as a Magic chest is, or takes it out; its neighbours of the
    /// same kind stay what they are. Nothing moves: what is inside counts from the next frame on, and players of the game with
    /// Kiln see it counted in their crafting menus.</summary>
    /// <param name="container">The placed container.</param>
    /// <param name="on">True or false: its own setting. Null: what its kind says again.</param>
    /// <returns>Whether it holds and is kept. The message also says when the container stands in no base, where the setting does
    /// nothing.</returns>
    [TickThreadOnly]
    public static ContainerChange SetCraftingStock(EntityId container, bool? on)
    {
        if (!ModContext.TryCaller("Containers.SetCraftingStock", out var caller)) return Unloaded;
        Services.RequireTickThread("Containers.SetCraftingStock");
        return ContainerRules.SetStock(container, on, caller?.Info.Id ?? "", keep: true);
    }

    /// <summary>Whether a Quick Stack Station's deposit into the base puts items into this one container. It reaches crafting stock
    /// only (<see cref="SetCraftingStock"/>). A container whose kind has the game's own switch keeps it, and a player who
    /// switched deposits off there still gets none; an ordinary chest has no such switch.</summary>
    /// <param name="container">The placed container.</param>
    /// <param name="on">True or false: its own setting. Null: what its kind says again.</param>
    /// <returns>Whether it holds and is kept, and why it does nothing now.</returns>
    [TickThreadOnly]
    public static ContainerChange SetAreaDeposit(EntityId container, bool? on)
    {
        if (!ModContext.TryCaller("Containers.SetAreaDeposit", out var caller)) return Unloaded;
        Services.RequireTickThread("Containers.SetAreaDeposit");
        return ContainerRules.SetDeposit(container, on, caller?.Info.Id ?? "", keep: true);
    }

    /// <summary>What the container is set to; null when it is no container in this world.</summary>
    /// <param name="container">The placed container.</param>
    [TickThreadOnly]
    public static ContainerSettings? Of(EntityId container)
    {
        if (!ModContext.TryCaller("Containers.Of", out _)) return null;
        Services.RequireTickThread("Containers.Of");
        return ContainerRules.Of(container);
    }
}
