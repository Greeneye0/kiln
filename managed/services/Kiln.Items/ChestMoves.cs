// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>What <see cref="Items.MayAccessChest"/> found. Only <see cref="Allowed"/> grants access.</summary>
public enum ChestAccessAnswer
{
    /// <summary>The login, right, storage or requested lock could not be checked.</summary>
    Unknown = 0,
    /// <summary>The requested checks passed.</summary>
    Allowed = 1,
    /// <summary>No initialized storage container here, or a player, NPC, player storage holder or production station.</summary>
    NotStorage = 2,
    /// <summary>The interaction lock has an unmet condition, including an unpaid item.</summary>
    Locked = 3,
    /// <summary>The player's group lacks <see cref="PlayerPermissions.AccessInventories"/>.</summary>
    NoGroupRight = 4, // kiln-game-value: not a game value: Kiln's own answer for a missing inventory right
}

/// <summary>A server tick's answer about one chest. It reserves neither the chest nor the right.</summary>
public sealed class ChestAccessCheck
{
    internal ChestAccessCheck(ChestAccessAnswer answer, EntityId chest)
    {
        Answer = answer;
        // A tracked spawn can have a different stamp in EntityRef.Of. Keep the world's own stamp for the move.
        if (Allowed) Chest = new(chest, IdentitySources.Incarnations?.StampOf(chest) ?? 0);
    }

    /// <summary>The answer to test in code.</summary>
    public ChestAccessAnswer Answer { get; }
    /// <summary>True only when all requested checks passed.</summary>
    public bool Allowed => Answer == ChestAccessAnswer.Allowed;
    /// <summary>On success the storage owner for <see cref="Items.MoveChestItem"/>, otherwise <see cref="EntityRef.None"/>.
    /// A successful read without a world serial still cannot authorize a move.</summary>
    public EntityRef Chest { get; }
    /// <summary>The reason in words.</summary>
    public string Reason => Answer switch
    {
        ChestAccessAnswer.Allowed => "The player can use this storage.",
        ChestAccessAnswer.NoGroupRight => "The player's group cannot access inventories.",
        ChestAccessAnswer.NotStorage => "This is not an initialized storage container.",
        ChestAccessAnswer.Locked => "The player does not meet the interaction lock's conditions.",
        _ => "Kiln could not verify the login, inventory right, storage or lock.",
    };
    /// <summary>The answer in words.</summary>
    public string DisplayName => Reason;
}

public static unsafe partial class Items
{
    internal static bool? InventoryRight(Player player) =>
        player.PermissionsKnown ? player.Can(PlayerPermissions.AccessInventories) : null;

    /// <summary>Checks this login's inventory right and the storage owner, for taking or putting.
    /// Pass true for <paramref name="checkLocks"/> to also require the interaction lock now, without paying it.
    /// No distance, health, base membership or build check. Since 1.0.</summary>
    /// <remarks>Use the returned <see cref="ChestAccessCheck.Chest"/> with slots read in this tick.
    /// <see cref="MoveChestItem"/> checks the right and identities again, but leaves lock policy to the caller.</remarks>
    [ServerOnly, TickThreadOnly, RequiresCapability(InventoryKindsCapability)]
    public static ChestAccessCheck MayAccessChest(Player player, EntityId chest, bool checkLocks)
    {
        ArgumentNullException.ThrowIfNull(player);
        Services.RequireTickThread("Items.MayAccessChest");
        Player? current = null;
        try
        {
            if (player.Entity.IsPlayer && Players.Available) current = Players.Find(player.Entity);
        }
        catch (NotSupportedException) { /* No current roster. */ }
        return CheckChest(player, current, chest, checkLocks, ReadChest);
    }

    internal static ChestAccessCheck CheckChest(Player player, Player? current, EntityId chest, bool checkLocks,
        Func<Player, EntityId, bool, ChestAccessAnswer> read)
    {
        if (!player.InGame || !player.Entity.IsPlayer || player.Handle == 0 || current is not { InGame: true } ||
            current.Entity != player.Entity || current.Handle != player.Handle || current.JoinedStep != player.JoinedStep)
            return new(ChestAccessAnswer.Unknown, chest);
        return new(InventoryRight(current) switch
        {
            null => ChestAccessAnswer.Unknown,
            false => ChestAccessAnswer.NoGroupRight,
            true when chest.IsNone || chest.IsPlayer => ChestAccessAnswer.NotStorage,
            true => read(current, chest, checkLocks),
        }, chest);
    }

    internal static ChestAccessAnswer ReadChest(Player player, EntityId chest, bool checkLocks)
    {
        var t = (InventoryKindsNative.ChestTable*)InventoryKindsNative.T;
        uint answer = 0;
        if (t == null || t->Base.Header.Size < sizeof(InventoryKindsNative.ChestTable) || t->CheckChest == null ||
            t->CheckChest(player.Entity.Value, chest.Value, (uint)player.Permissions, checkLocks ? 1u : 0u, &answer) != ItemsNative.Ok)
            return ChestAccessAnswer.Unknown;
        return answer is >= 1 and <= 3 ? (ChestAccessAnswer)answer : ChestAccessAnswer.Unknown;
    }

    /// <summary>Whether kiln.items accepts moves with both owners and a login. The move still needs live records and
    /// a chest serial in this world. Since 1.0.</summary>
    public static bool ChestMovesAvailable => Can(Caps.Move) && CheckedMovesReported(ItemsNative.HasChestMove);

    /// <summary>Moves exactly one item between this player's own inventory and one storage chest, in either direction.
    /// Checks login, group right, storage, owner lives and both slot contents in the inventory transaction. Since 1.0.</summary>
    /// <remarks>Keep the player's <see cref="PlayerRef.Entity"/> and <see cref="ChestAccessCheck.Chest"/> from the
    /// tick you read the slots. The destination is required, even when empty. No alternate slot, partial move, lock,
    /// range or base check. See <see cref="MoveResult.Message"/> for a refusal.</remarks>
    [ServerOnly, TickThreadOnly, RequiresCapability(Caps.Move)]
    public static Task<MoveResult> MoveChestItem(Player player, EntityRef from, InventorySlot expected,
        EntityRef to, InventorySlot destination)
    {
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(destination);
        Services.RequireTickThread("Items.MoveChestItem");
        Task<MoveResult> Unavailable(string why) =>
            Task.FromResult(MoveResult.Fail(ItemsStatus.Unavailable, MoveKind.Stack, from.Id, to.Id, why));
        if (!ChestMovesAvailable) return Unavailable("Items.MoveChestItem needs items.move and kiln.items with chest checks");
        var (actor, chest) = from.Id.IsPlayer ? (from, to) : (to, from);
        if (!actor.Id.IsPlayer || !player.InGame || player.Handle == 0 || actor != ((PlayerRef)player).Entity)
            return MoveInvalid(MoveKind.Stack, from.Id, to.Id, "the player does not match this login");
        if (chest.Id.IsNone || chest.Id.IsPlayer || !IdentitySources.IsIncarnationStamp(chest.Serial))
            return MoveInvalid(MoveKind.Stack, from.Id, to.Id, "use the chest with a world serial from Items.MayAccessChest");
        if (expected.IsEmpty || expected.Count < 1 || expected.Slot.IsNone || destination.Slot.IsNone)
            return MoveInvalid(MoveKind.Stack, from.Id, to.Id, "select an item and an exact destination slot");
        var request = new ItemsNative.ChestMoveRequest
        {
            Base = NewMove(MoveKind.Stack, from.Id, to.Id, MoveOptions.None),
            Player = actor.Id.Value, Handle = player.Handle, JoinedStep = player.JoinedStep, ChestSerial = chest.Serial,
        };
        request.Base.Size = (uint)sizeof(ItemsNative.ChestMoveRequest);
        request.Base.Flags = ItemsNative.MoveChecked | ItemsNative.MoveChest;
        request.Base.Count = 1;
        request.Base.Slot = expected.Slot.Value;
        request.Base.ToSlot = destination.Slot.Value;
        if (!Witness(expected, out request.Base.Source) || !Witness(destination, out request.Base.Destination))
            return Can(Caps.Instances)
                ? MoveInvalid(MoveKind.Stack, from.Id, to.Id, "the selected item has no usable instance stamp")
                : Unavailable("Items.MoveChestItem needs items.instances to check gear");
        return SubmitMoveCore(&request.Base, "Items.MoveChestItem");
    }
}
