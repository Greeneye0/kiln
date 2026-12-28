// SPDX-License-Identifier: MIT
// What a player's body is made of when something hits it (since Kiln 1.0): the game keeps one material per player in
// keen::ecs::Equipment.bodyMaterialId and picks the sound and sparks of a hit by it. Read when asked, never written.
using System.Buffers.Binary;

namespace Kiln;

public static partial class Combat
{
    /// <summary>What a player's body is made of when something hits it, as the game holds it at this moment: plate, chain mail,
    /// leather or cloth, by the chest piece they are seen in (a vanity piece over real armour counts). A player with none is
    /// leather. The game picks the sound and the sparks of a hit by it; it says nothing about how much the armour protects,
    /// and <c>ItemInfo.Class</c> is the way to a piece's class (Warrior, Mage, Ranger). Read only. Null when it can't be read
    /// now: no such player here, a player who is still loading, or a creature. On a dedicated server and a host for every
    /// player, on a joined client for the players its game has loaded. Call it when you need it, such as in a
    /// <c>PlayerEquipmentChangedEvent</c>, not every step for everybody. Since Kiln 1.0.</summary>
    /// <param name="player">The player's entity.</param>
    /// <example><code>
    /// if (Combat.BodyMaterial(player.Entity)?.IsArmour == true) Vfx.PlayAt(sparks, player.Position);
    /// </code></example>
    public static HitMaterial? BodyMaterial(EntityId player) =>
        player.IsNone ? null : (BodyMaterialSource ?? BodyMaterialReader.Read)(player) is { } id ? HitMaterial.FromId(id) : null;

    /// <summary>The test kit's answer in place of the game's.</summary>
    internal static Func<EntityId, uint?>? BodyMaterialSource;
}

internal static class BodyMaterialReader
{
    /// <summary>The component's size and where the material is in it; null when this build has no such field.</summary>
    internal static (int Size, int At)? Resolve() =>
        GameTypes.Find("keen::ecs::Equipment") is { } type && type.Field("bodyMaterialId") is { Type.Size: 4 } field &&
        field.Offset >= 0 && field.Offset <= type.Size - 4 ? (type.Size, field.Offset) : null;

    private static (int Size, int At)? _layout;
    private static ulong _owner;

    internal static uint? Read(EntityId player)
    {
        if (!GameTypes.Available || (_layout ??= Resolve()) is not { } layout) return null;
        if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.combat.body");
        if (_owner == 0) return null;
        var joined = Client.Available && Client.IsClient && !Client.IsHosting;
        var body = WorldConcurrent.OpenForService(_owner, player, joined ? WorldKind.Client : WorldKind.Server);
        if (!body.IsOk) return null;
        var bytes = new byte[layout.Size];
        var copy = WorldConcurrent.ReadBytesForService(_owner, body.Value, "Equipment", bytes);
        return copy.Status == ReadStatus.Ok && copy.Written == layout.Size ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(layout.At)) : null;
    }
}
