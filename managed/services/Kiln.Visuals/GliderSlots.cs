// SPDX-License-Identifier: MIT
// Kiln's own extra equipment slot for a glider that is only looked at (1.0): one for all mods (SharedSlots.cs). Mods ask with
// Visuals.AddGliderSlot or by having a cosmetic glider of their own, and its item is shown as the player's glider.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

public static partial class Visuals
{
    /// <summary>Give players a slot for a glider that is only looked at: the wing they see is this one, while flight, stamina
    /// and stats stay those of the glider they wear. There is one slot for all mods, so call it without checking whether
    /// another mod did. Call in OnLoad on the server. Since 1.0.</summary>
    /// <remarks>It takes any glider: the game's, a mod's, or a <c>CosmeticBlock</c> for <c>CosmeticSlot.Glider</c> (a mod with
    /// one of those gets the slot without this call). A glider must be worn to glide, and a change counts from the next glide
    /// on. After the last requester unloads Kiln waits 1,800 server steps for a reload, then tries to return eligible
    /// items to the backpack. If the backpack is full the record waits for space.</remarks>
    /// <returns>The slot, or null while this game can't keep one (logged once with the reason; Kiln keeps trying). After your
    /// mod unloaded or on a client joined to another server, the call does nothing and returns null.</returns>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static ExtraEquipmentSlot? AddGliderSlot()
    {
        if (!ModContext.TryCaller("Visuals.AddGliderSlot", Assembly.GetCallingAssembly(), out var mod) || mod is null || VisualsRuntime.JoinedClient) return null;
        GliderSlots.Ask(mod);
        return GliderSlots.Slot;
    }

    /// <summary>The local registration for a cosmetic glider, including during the reload grace period, or null
    /// if absent (<see cref="AddGliderSlot"/>). Read <c>Equipped</c> on the server for the glider a player chose.
    /// On a joined client read <see cref="Items.LocalExtraEquipment"/> for the player's own sheet. Since 1.0.</summary>
    [AnyThread]
    public static ExtraEquipmentSlot? GliderSlot => GliderSlots.Slot;
}

internal static class GliderSlots
{
    // the game's first glider: the picture of the empty slot, and what tells which equipment slot type a glider has
    internal const string GameGlider = "Tool_Glider_T1";
    internal const int GraceSteps = SharedSlot.GraceSteps;
    private static volatile byte _gliderType;

    private static readonly SharedSlot Shared = new("cosmetic glider", "glider_slot", CosmeticGliderSlot.Id, CosmeticGliderSlot.Name,
        CosmeticGliderSlot.Group, order: 0, GameGlider, VisualSlot.Glider, IsGlider);

    internal static ExtraEquipmentSlot? Slot => Shared.Slot;

    internal static void Reset()
    {
        Shared.Reset();
        _gliderType = 0;
    }

    internal static void Ask(ModContext mod) => Shared.Ask(mod);

    /// <summary>A mod's cosmetic glider (Kiln.Blocks): the item fits the slot, and the slot is there while
    /// <paramref name="asker"/> is (until <see cref="Forget"/>).</summary>
    internal static void AskFor(object asker, ItemId look) => Shared.AskFor(asker, look);

    internal static void Forget(object asker) => Shared.Forget(asker);

    internal static void Pump() => Shared.Pump();

    internal static bool IsGlider(ItemId item) => Items.Get(item) is { } info ? IsGlider(info) : Shared.Has(item);

    // The type by the game's own glider, never by a number: an update may renumber the types.
    private static bool IsGlider(ItemInfo item)
    {
        if (Shared.Has(item.Id)) return true;
        if (item.EquipSlot == 0) return false;
        // The equipment type is fixed for this build. Avoid a registry lookup per equippable item
        // while storage compiles the predicate. A missing starter is retried once the catalog loads.
        if (_gliderType == 0 && Items.Lookup(GameGlider) is { } game) _gliderType = game.EquipSlot;
        return item.EquipSlot == _gliderType;
    }
}
