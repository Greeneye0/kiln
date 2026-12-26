// SPDX-License-Identifier: MIT
// Items.GiveOrDrop (since 0.2.0-dev.32.37, More Spells): a give whose rest, when the inventory is full, drops at the holder's
// feet as the game's own loose pickup (Spawn.Item). Docs: docs/kiln/services/items.md, "Give or drop".
namespace Kiln;

/// <summary>What <see cref="Items.GiveOrDrop"/> did. Since 0.2.0-dev.32.37.</summary>
/// <param name="Given">The give into the inventory.</param>
/// <param name="Dropped">How many dropped at the holder's feet because they did not fit.</param>
/// <param name="Drop">The pickup that dropped; none when nothing dropped.</param>
/// <param name="Reason">Why some were neither given nor dropped; null when all arrived.</param>
public sealed record GiveOrDropResult(ItemsResult Given, int Dropped, EntityId Drop, string? Reason) : IKilnResult
{
    /// <summary>Every one requested arrived: given, or dropped.</summary>
    public bool Ok => Reason is null;

    /// <summary>The item's name, never null or empty (the game's name, or Kiln's name for an item it does not know).</summary>
    public string DisplayName => Given.Item.IsNone ? DisplayNames.NoItem : ItemNames.Of(Given.Item).Name;
}

public static partial class Items
{
    /// <summary>Gives <paramref name="count"/> x <paramref name="item"/> to <paramref name="target"/> as
    /// <see cref="Give(EntityId, ItemId, int, Gear?, GiveOptions, SlotId?)"/> does; what does not fit (a full inventory) drops at
    /// the target's feet as the game's own loose pickup (<c>Spawn.Item</c>, collected like loot, not saved by the game).
    /// Whatever the count, one call drops at most one pickup entity (it holds the whole rest, at most 65535), so a call
    /// never floods the world with entities; a mod that calls it every step makes one pickup a step.
    /// Since 0.2.0-dev.32.37. Tick thread; the task completes on the tick thread.</summary>
    /// <param name="target">Whose inventory receives it: a player, a chest, a villager.</param>
    /// <param name="item">The item.</param>
    /// <param name="count">How many, 1 to 65535.</param>
    /// <param name="gear">For gear: as Give's; a dropped piece takes only its level.</param>
    /// <param name="options">As Give's (<see cref="GiveOptions.Notify"/> pops the game's message up); a dry run drops nothing.</param>
    /// <returns>What was given and what dropped; <see cref="GiveOrDropResult.Reason"/> says why some did neither (an unknown
    /// item, no position to drop at, the give refused for another reason than room).</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is not 1 to 65535.</exception>
    /// <exception cref="KilnUnavailableException">The capability <c>kiln.items</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <example><code>
    /// var r = await Items.GiveOrDrop(player, logsId, 20);
    /// if (r.Dropped > 0) Chat.Tell(player, $"{r.Dropped} fell at your feet");
    /// </code></example>
    [RequiresCapability(Caps.Service)]
    [TickThreadOnly]
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static Task<GiveOrDropResult> GiveOrDrop(EntityId target, ItemId item, int count = 1, Gear? gear = null,
        GiveOptions options = GiveOptions.None) =>
        ModContext.TryCallerOrRetired("Items.GiveOrDrop", System.Reflection.Assembly.GetCallingAssembly(), out var mod)
            ? GiveOrDropAs(mod, target, item, count, gear, options)
            : Task.FromResult(new GiveOrDropResult(ItemsResult.Fail(ItemsStatus.Unavailable, target, item, count, Unloaded), 0,
                EntityId.None, Unloaded));

    // Not in the public member: an async method's frames are not the caller's (GetCallingAssembly would name Kiln.Items).
    private static async Task<GiveOrDropResult> GiveOrDropAs(ModContext? mod, EntityId target, ItemId item, int count, Gear? gear,
        GiveOptions options)
    {
        if (count is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(count), count, "Items.GiveOrDrop: 1 to 65535");
        var given = await GiveAs(mod, target, item, count, gear, options & ~GiveOptions.AllOrNothing, null);
        if (SkillPointItems.IsSkillPoint(item))
            return new GiveOrDropResult(given, 0, EntityId.None, given.Ok ? null : (given.Message.Length > 0 ? given.Message : given.Reason));
        var rest = RestOf(given, count);
        if (rest == 0) return new GiveOrDropResult(given, 0, EntityId.None, null);
        if (rest < 0 || options.HasFlag(GiveOptions.DryRun))
            return new GiveOrDropResult(given, 0, EntityId.None, $"not given: {given.Status} {given.Message}".TrimEnd());
        if (Spawn.Inspect(target) is not { } at)
            return new GiveOrDropResult(given, 0, EntityId.None, $"{rest} did not fit and {target} has no position to drop them at");
        var drop = await Spawn.Item(item.Value, rest, at.Position with { Y = at.Position.Y + 0.5 }, gear?.Level ?? 0);
        return new GiveOrDropResult(given, rest, drop, null);
    }

    /// <summary>How many of a give's <paramref name="count"/> still have to drop: 0 when all were given, the rest when there
    /// was no room for them, -1 when the give failed for another reason (nothing drops then). Pure.</summary>
    internal static int RestOf(ItemsResult given, int count) => SkillPointItems.IsSkillPoint(given.Item)
        ? (given.Status == ItemsStatus.Done ? 0 : -1)
        : given.Status switch
        {
            ItemsStatus.Done => 0,
            ItemsStatus.Partial or ItemsStatus.NoRoom => Math.Max(0, count - Math.Max(0, given.Done)),
            _ => -1,
        };
}
