// SPDX-License-Identifier: MIT
// ItemCosts.Give (0.2.0-dev.33.28): an item given to a player under a request id. The give is kiln.item_costs' give-back
// (KILN_COST_STACK_REFUND with no slot: the game picks it), each try under a native request id of its own, so a number that
// gave nothing can be asked again. The number is kept twice: with the world's save (the receipt, ItemCostsDurable) and with
// the character (Gives.ICharacters, which Kiln.Saves fills: it travels with the bag, which can come back older than the
// world). Where the two disagree, or nothing can be known, the answer is CannotTell and asking again gives: a player rather
// has an item twice than loses it.
namespace Kiln;

/// <summary>Whether what <see cref="ItemCosts.Give"/> gave under a request id is in the player's bag
/// (<see cref="ItemCosts.Arrival"/>). Since 0.2.0-dev.33.28.</summary>
public enum ItemArrival
{
    /// <summary>It is not: nothing was given under the number, or the last try gave nothing. <see cref="ItemCosts.Give"/>
    /// with the number gives.</summary>
    NotArrived = 0,
    /// <summary>It is. <see cref="ItemCosts.Give"/> with the number gives nothing more.</summary>
    Arrived = 1,
    /// <summary>Not known: the world says it was given and the player's character does not (a bag that came back older than
    /// the world), how the give ended is not known, it still runs, the player's own copy of their character is not here yet,
    /// or the player is not in game. <see cref="ItemCosts.Give"/> with the number gives in the first two cases (a player
    /// rather has an item twice than loses it: a mod that would rather lose one does not call it) and answers with the
    /// running give or a refusal in the others, to be asked again.</summary>
    CannotTell = 2,
}

public static partial class ItemCosts
{
    /// <summary>Gives <paramref name="count"/> of a plain stack item to <paramref name="player"/> under a request id, and keeps
    /// the id with the world's save and with the player's character: the same id never gives twice, also after a crash or a
    /// restart, and <see cref="Arrival"/> says whether it arrived. A try that gave nothing (no room, the player away, their
    /// character not here yet) may be made again with the same id. Since 0.2.0-dev.33.28.</summary>
    /// <param name="player">The player's entity, in game.</param>
    /// <param name="item">A plain stack item (no durability).</param>
    /// <param name="count">1 to 100000.</param>
    /// <param name="requestId">The number of this one present: make it once, keep it with what you owe, ask with it until it
    /// has arrived.</param>
    /// <returns>A receipt as <see cref="Take"/>'s, completing on the tick thread in the step after the give ran.
    /// <see cref="CostReceipt.Committed"/>: given (<see cref="CostReceipt.Taken"/> says how many; also the answer when the id
    /// has arrived already). <see cref="CostRefusal.NoRoom"/>: the bag has room for none of it, nothing was given. With room
    /// for a part the receipt is committed and <see cref="CostDisposition.Partial"/>, and the id gives no more: give the rest
    /// under a new one. <see cref="CostRefusal.Busy"/> and <see cref="CostRefusal.StaleSession"/>: not now, ask again.
    /// <see cref="CostRefusal.RequestConflict"/>: the id was used for something else.</returns>
    /// <remarks>
    /// The item goes where the game puts a give (it merges into stacks); the game shows no pickup notice. A give is not
    /// refunded: take the items back with <see cref="Take"/>.
    /// <para>Where it is not certain, a player rather has an item twice than loses it. What can still go wrong:</para>
    /// <list type="bullet">
    /// <item><description>A server that dies in the moment it sends a character back (at a world save) can leave the
    /// character's Kiln file and the game's own copy of the character apart: that one item can then be doubled or
    /// lost.</description></item>
    /// <item><description>Of a player without Kiln (or on a server that takes nothing from their character's file) only the
    /// world's copy of the number exists: a bag that comes back older than the world is not seen, and the item is not given
    /// again.</description></item>
    /// <item><description>Plain stacks only: an item with durability (a weapon, a tool) is refused
    /// (<see cref="CostRefusal.NotAStack"/>).</description></item>
    /// </list>
    /// <para>A character keeps its newest 256 numbers, the world its newest 4096 costs and gives.</para>
    /// </remarks>
    /// <exception cref="ArgumentException">No player, no item or an empty request id.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is outside 1..100000.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or the calling mod is unloading.</exception>
    /// <exception cref="KilnUnavailableException">The capability <c>items.costs.exact</c> is off.</exception>
    /// <example><code>
    /// var who = EntityRef.Of(player.Entity);
    /// if (ItemCosts.Arrival(who, owed) != ItemArrival.Arrived)
    /// {
    ///     CostReceipt got = await ItemCosts.Give(who, barding, 1, owed);    // owed: a Guid you saved with the debt
    ///     if (!got.Committed) { Log.Info($"not yet: {got.Refusal}"); return; }  // ask again later, same number
    /// }
    /// // it is in their bag: forget the debt
    /// </code></example>
    [TickThreadOnly]
    [RequiresCapability(StacksCapability)]
    public static Task<CostReceipt> Give(EntityRef player, ItemId item, int count, Guid requestId)
    {
        Services.RequireTickThread("ItemCosts.Give");
        if (player.IsNone) throw new ArgumentException("no player", nameof(player));
        if (item.IsNone) throw new ArgumentException("no item", nameof(item));
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, MaxCount);
        if (requestId == Guid.Empty) throw new ArgumentException("an empty request id: give each present its own", nameof(requestId));
        var selection = new ItemSelection(player, default, item, count, ItemInstanceRef.None);  // no slot: the game picks it
        var ask = new Ask(CostKind.StackGive, selection, item, count, requestId, null);
        Durable.EnsureOpen();  // the world's saved receipts are back before the number is looked up (kiln#248)
        if (Durable.Waiting?.Invoke() == true) return Refused(ask, CostRefusal.Busy, "the world's saved receipts are not read yet: ask again later");
        Done? done;
        lock (Gate)
        {
            if (ByRequest.TryGetValue(requestId, out var running))
                return running.Ask.Kind == CostKind.StackGive && running.Ask.Item == item && running.Ask.Amount == count
                    ? running.Tcs.Task : Refused(ask, CostRefusal.RequestConflict, "the request id is held by another cost");
            if (Settled.TryGetValue(requestId, out done) && !(done.Receipt.Kind == CostKind.StackGive && done.Receipt.Item == item && done.Receipt.Requested == count))
                return Refused(ask, CostRefusal.RequestConflict, "the request id was used by another cost");
        }
        var (isPlayer, inGame, _) = Runtime.SessionOf(player.Id);
        if (!isPlayer || !inGame) return Refused(ask, CostRefusal.StaleSession, "the player is not in game");
        var holder = Gives.Characters?.Of(player.Id);
        if (holder is { Awaited: true })
            return Refused(ask, CostRefusal.Busy, "the player's own copy of their character is not here yet: ask again in a moment");
        if (InTheBag(holder, done, requestId) is { } has)
            return Task.FromResult(done is { Receipt.Committed: true } ? done.Receipt : new CostReceipt(item, count, has, true)
            {
                RequestId = requestId, Kind = CostKind.StackGive, Selection = selection, Reason = "the player's character says it arrived",
                Disposition = has < count ? CostDisposition.Partial : CostDisposition.Exact,
            });
        var native = Native(ItemCostsNative.StackRefund, selection, item, 0, (uint)count, false, Guid.NewGuid());
        return Submit(native, ask with { To = holder }, "ItemCosts.Give");
    }

    /// <summary>Whether what <see cref="Give"/> gave <paramref name="player"/> under <paramref name="requestId"/> is in their
    /// bag: ask after a crash or a restart, once they are back. A read only. Since 0.2.0-dev.33.28.</summary>
    /// <param name="player">The player's entity.</param>
    /// <param name="requestId">The give's id.</param>
    /// <returns><see cref="ItemArrival.CannotTell"/> wherever it is not certain; see there and <see cref="Give"/>'s remarks.</returns>
    /// <exception cref="ArgumentException">No player or an empty request id.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    public static ItemArrival Arrival(EntityRef player, Guid requestId)
    {
        Services.RequireTickThread("ItemCosts.Arrival");
        if (player.IsNone) throw new ArgumentException("no player", nameof(player));
        if (requestId == Guid.Empty) throw new ArgumentException("an empty request id", nameof(requestId));
        Durable.EnsureOpen();
        if (Durable.Waiting?.Invoke() == true) return ItemArrival.CannotTell;
        var (isPlayer, inGame, _) = Runtime.SessionOf(player.Id);
        if (!isPlayer || !inGame) return ItemArrival.CannotTell;
        Done? done;
        lock (Gate)
        {
            if (ByRequest.ContainsKey(requestId)) return ItemArrival.CannotTell;
            Settled.TryGetValue(requestId, out done);
        }
        if (done is not null && done.Receipt.Kind != CostKind.StackGive) return ItemArrival.NotArrived;  // no give's number
        var holder = Gives.Characters?.Of(player.Id);
        if (holder is { Awaited: true }) return ItemArrival.CannotTell;
        if (InTheBag(holder, done, requestId) is not null) return ItemArrival.Arrived;
        return done is { Receipt.Committed: true } or { Receipt.Uncertain: true } ? ItemArrival.CannotTell : ItemArrival.NotArrived;
    }

    // how many the bag has of a number, as far as it is certain: the character's own copy says so where it travels, else
    // the world's receipt
    private static int? InTheBag(Gives.Holder? holder, Done? done, Guid requestId) =>
        holder is { } h ? Gives.Characters!.Read(h, requestId) : done is { Receipt.Committed: true } ? done.Receipt.Taken : null;

    /// <summary>The character's side of a give (Kiln.Saves fills it): the numbers that travel with a player's bag.</summary>
    internal static class Gives
    {
        /// <summary>A player's character. <paramref name="Awaited"/>: the player's own copy of it is still on its way.</summary>
        internal readonly record struct Holder(ulong Account, Guid Character, bool Awaited);

        internal interface ICharacters
        {
            /// <summary>Null: nothing travels with this player (no character id); the world's receipts are all there is.</summary>
            Holder? Of(EntityId player);

            /// <summary>How many the character says it got under the number; null: none.</summary>
            int? Read(Holder holder, Guid request);

            /// <summary>The character got <paramref name="taken"/> under the number (the world save that follows keeps it).</summary>
            void Write(Holder holder, Guid request, int taken);
        }

        internal static ICharacters? Characters;
    }
}
