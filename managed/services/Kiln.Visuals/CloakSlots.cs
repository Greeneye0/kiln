// SPDX-License-Identifier: MIT
// Kiln's own extra equipment slot for a cloak (1.0): one for all mods (SharedSlots.cs). The game has no cloak slot: its cloaks
// are chest pieces. Mods ask with Visuals.AddCloakSlot or by having a cloak of their own (Kiln.Blocks), and the item is drawn
// on the back beside the chest piece, in the place kiln:cloak (Looks/CloakLooks.cs).
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

public static partial class Visuals
{
    /// <summary>Give players a slot for a cloak, beside the chest piece they wear. There is one slot for all mods, so call it
    /// without checking whether another mod did. Call in OnLoad on the server. Since 1.0.</summary>
    /// <remarks>It takes the cloaks of the loaded mods: an <c>ArmorBlock</c> for <c>ArmorSlot.Cloak</c> (with stats) or a
    /// <c>CosmeticBlock</c> for <c>CosmeticSlot.Cloak</c> (only a look). A mod with one of those gets the slot without this
    /// call. After the last requester unloads Kiln waits 1,800 server steps for a reload, then tries to return eligible items
    /// to the backpack. If the backpack is full the record waits for space.</remarks>
    /// <returns>The slot, or null while no loaded mod has a cloak (the slot comes with the first one, at the next server step)
    /// or while this game can't keep one (logged once with the reason; Kiln keeps trying). After your
    /// mod unloaded or on a client joined to another server, the call does nothing and returns null.</returns>
    /// <example><code>
    /// ExtraEquipmentSlot? cloaks = Visuals.AddCloakSlot();
    /// </code></example>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static ExtraEquipmentSlot? AddCloakSlot()
    {
        if (!ModContext.TryCaller("Visuals.AddCloakSlot", Assembly.GetCallingAssembly(), out var mod) || mod is null || VisualsRuntime.JoinedClient) return null;
        CloakSlots.Ask(mod);
        return CloakSlots.Slot;
    }

    /// <summary>The local registration for a cloak, including during the reload grace period, or null if absent
    /// (<see cref="AddCloakSlot"/>). Read <c>Equipped</c> on the server for the cloak a player wears, and
    /// <see cref="Effective"/> with <see cref="VisualSlot.Cloak"/> for the one that is seen. On a joined client read
    /// <see cref="Items.LocalExtraEquipment"/> for the player's own sheet. Since 1.0.</summary>
    [AnyThread]
    public static ExtraEquipmentSlot? CloakSlot => CloakSlots.Slot;
}

internal static class CloakSlots
{
    /// <summary>The place on the body a cloak is drawn in.</summary>
    internal const string Place = CloakSlot.FullId;

    // the picture of the empty slot: a chest piece the game itself calls a cloak
    internal const string GameCloak = "Vanity_TX_PactSun_Chest";

    /// <summary>The place's number in kiln:body-parts.</summary>
    internal static readonly uint Number = BodyPlaceCatalog.NumberOf(Place);

    private static readonly SharedSlot Shared = new("cloak", "cloak_slot", CloakSlot.Id, CloakSlot.Name, CloakSlot.Group, order: 1,
        GameCloak, VisualSlot.Cloak, static item => IsCloak(item.Id), needsItem: true, static () => BodyPlaceCatalog.Forget(CloakSlot.Owner));

    internal static ExtraEquipmentSlot? Slot => Shared.Slot;

    internal static void Reset() => Shared.Reset();

    internal static void Ask(ModContext mod)
    {
        if (Shared.Ask(mod)) MakePlace();
    }

    /// <summary>A mod's cloak (Kiln.Blocks): the item fits the slot, and the slot is there while <paramref name="asker"/> is
    /// (until <see cref="Forget"/>).</summary>
    internal static void AskFor(object asker, ItemId cloak)
    {
        MakePlace();
        Shared.AskFor(asker, cloak);
    }

    internal static void Forget(object asker) => Shared.Forget(asker);

    internal static void Pump() => Shared.Pump();

    // The game has no equipment type for a cloak, so only the mods' own cloaks are some.
    internal static bool IsCloak(ItemId item) => Shared.Has(item);

    // Kiln's own place. Only mods and the slot give a cloak: a picker that offered them would hand them out for free.
    private static void MakePlace()
    {
        if (BodyPlaceCatalog.Place(Place) is not null) return;
        if (!BodyPlaceCatalog.TryRegister(new ModPlace(CloakSlot.Owner, CloakSlot.Id, Place, CloakSlot.Name,
                "The cloak on a player's back (Visuals.CloakSlot)", LookUnlock.ModOnly), out var clash))
            Backend.Current.Log(0, LogLevel.Warn, $"visuals: cloaks can't be drawn: the place {clash} has the number of {Place}");
    }
}
