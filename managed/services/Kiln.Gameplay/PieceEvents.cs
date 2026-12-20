// SPDX-License-Identifier: MIT
// Cancelable player piece placement (decision kind 32, events.build.pieces): kiln.decisions holds a player's placement
// attempt at the head of the game's block or prop placement loop, before the program pays for or places anything
// (native/services/decisions/build_core.h), and files a request of kind 32; in the next Pre Kiln.Api's dispatcher hands
// it to PieceDecisions, which posts PiecePlacingEvent. A cancel drops the attempt (nothing was paid, recorded or
// placed); an allow hands it back to the game's own placement, once, at the loop's next visit.
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>
/// A player is about to place a building piece (a block or blueprint piece, or a prop) with the build tool. Posted on the
/// tick thread in Pre, one step after the player's attempt: until the answer the attempt is held, and the game has not
/// paid for it, recorded it for undo, or changed the world. <see cref="CancelableEvent.Cancel"/> drops the attempt:
/// nothing is placed or paid, and the player gets no placement feedback. Not canceling hands the attempt back to the
/// game, once and in the order the player made the attempts: the game then runs every check it always runs (its
/// placement and cursor checks, the cost and the player's item counts, protection zones, protected objects) and places
/// the piece or refuses it, as without Kiln. A piece it places, or refuses at the placement itself (no room, a protection
/// zone), follows as <see cref="BuildEvent"/>; a refusal before that (an invalid spot, missing materials) posts none.
/// Every delivered decision ends in one <see cref="DecisionCompletedEvent"/> with the same <see cref="Id"/>: Allowed
/// there means the attempt was released to the game, not that a piece was placed.
/// </summary>
/// <remarks>
/// <para>A released attempt goes back to the game only while the player still holds the same piece and material and
/// aims at the same spot with the same rotation; otherwise it is dropped (nothing placed, nothing paid). An attempt
/// nobody answers within two steps, or whose listener goes away, is released the same way. The attempt of a player who
/// left, or who is another life by then, is dropped; one the player's placement loop does not come back to within two
/// steps of its release (the build tool put away) is dropped too.</para>
/// <para>The event comes for every placement attempt the game's own placement loop starts, also one the game then
/// refuses at its cursor check (an invalid spot): the game refuses it after the answer with its usual feedback.</para>
/// <para>Which attempts are held: those of the players a handler's filter names
/// (<see cref="EventFilter.ForEntity(EntityId)"/>); a handler without a filter holds every player's placements. With no
/// handler nothing is held and placement is unchanged.</para>
/// <para>Dismantling, picking up props, undo (it puts back what the player last took away) and terraforming are not held
/// here.</para>
/// <para>Capability <c>events.build.pieces</c>: while it is off, <c>Events.On&lt;PiecePlacingEvent&gt;</c> throws
/// <see cref="KilnUnavailableException"/> naming it.</para>
/// </remarks>
[ServerOnly, TickThreadOnly]
public sealed class PiecePlacingEvent : CancelableEvent, IEntityEvent
{
    // The first subscription (or construction) registers the producer: Events.On checks its capability afterwards.
    static PiecePlacingEvent() => PieceDecisions.Ensure();

    /// <summary>Makes the event (Kiln posts it; a mod has no reason to).</summary>
    public PiecePlacingEvent(DecisionId id, EventEntityKey player, BuildKind kind, ItemId item, ItemId material, WorldPosition position,
        Quaternion rotation)
    {
        Id = id;
        PlayerKey = player;
        Player = new EntityId(player.Entity);
        Kind = kind;
        Item = item;
        Material = material;
        Position = position;
        Rotation = rotation;
    }

    /// <summary>The decision; the same id is on its <see cref="DecisionCompletedEvent"/>.</summary>
    public DecisionId Id { get; }

    /// <summary>Which life of the player.</summary>
    public EventEntityKey PlayerKey { get; }

    /// <summary>The player placing the piece.</summary>
    public EntityId Player { get; }

    /// <summary><see cref="BuildKind.PlaceBlock"/> (a block or blueprint piece) or <see cref="BuildKind.PlaceProp"/>.</summary>
    public BuildKind Kind { get; }

    /// <summary>The piece's item (the block or blueprint piece, or the prop).</summary>
    public ItemId Item { get; }

    /// <summary>The material item the block is built from; <see cref="ItemId.None"/> for a prop.</summary>
    public ItemId Material { get; }

    /// <summary>Where the player aims to place the piece (world metres).</summary>
    public WorldPosition Position { get; }

    /// <summary>The piece's rotation as the player aims it.</summary>
    public Quaternion Rotation { get; }

    /// <summary>What players call the piece, never null or empty: the game's text for <see cref="Item"/>, else a name made
    /// from the item. <see cref="DisplayNameSource"/> says which.</summary>
    public string DisplayName => DisplayNames.Item(Item.Value, null).Name;

    /// <summary>Where <see cref="DisplayName"/> comes from.</summary>
    public DisplayNameSource DisplayNameSource => DisplayNames.Item(Item.Value, null).Source;

    /// <summary>Whether the event is about <paramref name="entity"/> (the player).</summary>
    public bool Involves(EntityId entity) => !entity.IsNone && entity == Player;
}

/// <summary>Kind 32 of kiln.decisions for the managed dispatcher: a request becomes a <see cref="PiecePlacingEvent"/>.</summary>
internal sealed class PieceDecisions : DecisionProducer
{
    /// <summary>The capability row of a cancelable piece placement (kiln.decisions reports it from its producer).</summary>
    public const string Row = "events.build.pieces";

    internal static readonly PieceDecisions Instance = new();
    private static int _registered;

    public override uint Kind => DecisionsNative.KindBuildPiece;
    public override string Capability => Row;
    public override IReadOnlyList<Type> EventTypes { get; } = [typeof(PiecePlacingEvent)];

    /// <summary>Registers the producer once (PiecePlacingEvent's static constructor; tests).</summary>
    internal static void Ensure()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 0) DecisionBroker.Register(Instance);
    }

    /// <summary>Test hook: the producer goes away (and comes back with the next <see cref="Ensure"/>).</summary>
    internal static void ResetForTests()
    {
        DecisionBroker.Unregister(Instance);
        Volatile.Write(ref _registered, 0);
    }

    public override DecisionVerdict Decide(DecisionRequest request)
    {
        var p = request.Read<PieceRequest>();
        var kind = p.EditKind == (uint)BuildKind.PlaceProp ? BuildKind.PlaceProp : BuildKind.PlaceBlock;
        var e = Events.Post(new PiecePlacingEvent(request.Id, request.Actor, kind, new ItemId(p.Item), new ItemId(p.Material),
            new WorldPosition(p.X, p.Y, p.Z), new Quaternion(p.Qx, p.Qy, p.Qz, p.Qw)));
        return e.Canceled ? DecisionVerdict.Canceled() : DecisionVerdict.Allowed;
    }

    /// <summary>The fixed part of <c>KilnBuildRequestV1</c> (kiln_decisions.h, 328 bytes with its 256-byte payload, which
    /// kind 32 leaves empty).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct PieceRequest
    {
        public uint EditKind, Item, Material, PlacementFlag;
        public double X, Y, Z;
        public float Qx, Qy, Qz, Qw;
        public ulong LookupKey;
        public uint TargetEntity, PayloadBytes;
    }
}
