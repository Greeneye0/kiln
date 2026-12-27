// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>A temporary, rigid item model on a player. Supply one source at most. With neither, follow the
/// item in the player's hand. Since 1.0.</summary>
/// <param name="Joint">One player bone, for example <c>j15_Chest</c>.</param>
/// <param name="Slot">Follow the item equipped here, including changes to it.</param>
/// <param name="Item">Show this item even when the player does not own it.</param>
public sealed record PlayerAttachment(string Joint, EquipmentSlot? Slot = null, ItemId Item = default)
{
    /// <summary>Metres along the joint's local axes.</summary>
    public Vector3 Offset { get; init; }
    /// <summary>Local turn after the joint's own turn. Use a unit quaternion.</summary>
    public Quaternion Rotation { get; init; } = Quaternion.Identity;
    /// <summary>Uniform size of just this copy. Must be finite and positive.</summary>
    public float Scale { get; init; } = 1;
    /// <summary>Hide this copy while the player's ranged weapon is in hand.</summary>
    public bool HideWhenDrawn { get; init; }
    /// <summary>Hide a matching dynamic model attached to the player's back while showing this copy.</summary>
    public bool HideOriginal { get; init; }
}

/// <summary>The latest choice in a place and the item it currently follows. Since 1.0.</summary>
/// <param name="Attachment">How the model follows the player.</param>
/// <param name="Item">The resolved item, or none for an empty slot.</param>
/// <param name="Model">The item's render model, or empty while unavailable.</param>
public sealed record PlayerAttachmentState(PlayerAttachment Attachment, ItemId Item, Guid Model)
{
    /// <summary>The resolved item's name for players, falling back to its number or the joint for an empty place.</summary>
    public string DisplayName => PlayerModels.Label(Item, Attachment.Joint);
}

/// <summary>Show a copy of an item in a registered body place. Nothing is equipped, spawned or saved.
/// Changes take effect together on the next tick. Since 1.0.</summary>
public static class PlayerAttachments
{
    /// <summary>Show this mod's choice to everyone. The last mod to set a place wins until it clears or unloads.
    /// Returns false for an invalid source, place, joint or transform.</summary>
    [ServerOnly, TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool Set(EntityId player, string place, PlayerAttachment attachment) =>
        ModContext.TryCaller("PlayerAttachments.Set", Assembly.GetCallingAssembly(), out var mod) &&
        attachment != null && PlayerModels.Change(mod, player, place, attachment, false);

    /// <summary>Remove this mod's choice on the server, revealing what was underneath it.</summary>
    [ServerOnly, TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool Clear(EntityId player, string place) =>
        ModContext.TryCaller("PlayerAttachments.Clear", Assembly.GetCallingAssembly(), out var mod) &&
        PlayerModels.Change(mod, player, place, null, false);

    /// <summary>The server's choice in this place on either side, or null if there is none.</summary>
    [TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static PlayerAttachmentState? Of(EntityId player, string place) =>
        ModContext.TryReader("PlayerAttachments.Of", Assembly.GetCallingAssembly(), out _) ?
            PlayerModels.Read(player, place, false) : null;

    /// <summary>Show a named item or try a new fit for the server's item source here on this screen only.</summary>
    [ClientOnly, TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool TryOn(EntityId player, string place, PlayerAttachment attachment) =>
        ModContext.TryCaller("PlayerAttachments.TryOn", Assembly.GetCallingAssembly(), out var mod) &&
        attachment != null && PlayerModels.Change(mod, player, place, attachment, true);

    /// <summary>End this mod's local preview and show the previous choice again.</summary>
    [ClientOnly, TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool EndTryOn(EntityId player, string place) =>
        ModContext.TryCaller("PlayerAttachments.EndTryOn", Assembly.GetCallingAssembly(), out var mod) &&
        PlayerModels.Change(mod, player, place, null, true);

    /// <summary>The local choice including previews, or null if empty, unresolved or hidden while drawn.
    /// Use BodyPlaces.StateOf for the renderer's loading state.</summary>
    [ClientOnly, TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static PlayerAttachmentState? Shown(EntityId player, string place) =>
        ModContext.TryReader("PlayerAttachments.Shown", Assembly.GetCallingAssembly(), out _) ?
            PlayerModels.Read(player, place, true) : null;
}

/// <summary>Turn the glider's rigid wing around the hand mount for everyone watching a player. Since 1.0.</summary>
public static class GliderWing
{
    /// <summary>Apply a local turn, for example the roll of a body trick. Returns false for a non-unit rotation.</summary>
    [ServerOnly, TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool Set(EntityId player, Quaternion rotation) =>
        ModContext.TryCaller("GliderWing.Set", Assembly.GetCallingAssembly(), out var mod) &&
        PlayerModels.Turn(mod, player, rotation);

    /// <summary>Remove this mod's turn. Other mods' earlier turns become visible again.</summary>
    [ServerOnly, TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool Clear(EntityId player) =>
        ModContext.TryCaller("GliderWing.Clear", Assembly.GetCallingAssembly(), out var mod) &&
        PlayerModels.Turn(mod, player, null);

    /// <summary>The latest turn on either side, or null when no mod is turning this wing.</summary>
    [TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static Quaternion? Of(EntityId player) =>
        ModContext.TryReader("GliderWing.Of", Assembly.GetCallingAssembly(), out _) ? PlayerModels.Wing(player) : null;
}
