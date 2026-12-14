// SPDX-License-Identifier: MIT
// The gameplay veto of Players.SetRespawnAltar (dev.33 api-movement Q2): the protections a player's own "Set as preferred
// spawn altar" meets apply to Kiln's change too. Kiln.Players cannot reference Kiln.Gameplay (Kiln.Gameplay references it),
// so this assembly connects the veto when it loads; Kiln.Players refuses changes without this check.
//
// Order as for the game's own altar action (Gameplay.cs, GameplayNative.Altar): a protected object, then the zones, cancel
// the event before any handler; handlers of AltarActionEvent (Action SetAsSpawn, Injected: sent by Kiln) see it next, and
// one that subscribed with receiveCanceled may un-cancel it.
using System.Runtime.CompilerServices;

namespace Kiln;

internal static unsafe class RespawnChoiceVeto
{
#pragma warning disable CA2255 // the seam has to be in place before any mod calls Players.SetRespawnAltar
    [ModuleInitializer]
    internal static void Connect()
    {
        Players.RespawnProtectionReady = Ready;
        Players.RespawnChoiceVeto = Check;
    }
#pragma warning restore CA2255

    private static bool Ready()
    {
        var t = ProtectNative.T;
        return t != null && ProtectNative.Has(t, &t->HostDenies) && t->HostDenies != null;
    }

    /// <summary>Null to go ahead, else why the change is refused. Tick thread.</summary>
    internal static string? Check(EntityId player, EntityId altar, WorldPosition? at)
    {
        if (at is not { } p || !double.IsFinite(p.X) || !double.IsFinite(p.Y) || !double.IsFinite(p.Z))
            return "the altar's position is unavailable for the protection check";
        // host_denies already checks both the protected object and zones filtered by the host's kind.
        var denied = Gameplay.HostDenied(player, altar, GameplayActions.Altar, out var objectId, out var zoneId);
        if (!Events.HasSubscribers<AltarActionEvent>()) return denied ? Denial(objectId, zoneId) : null;
        var ev = Events.Post(new AltarActionEvent
        {
            Step = ServiceTick.Step, DeniedByZone = zoneId, DeniedByObject = objectId, Canceled = denied, Injected = true,
            Player = player, Altar = altar, Action = AltarAction.SetAsSpawn, Position = at,
        });
        if (!ev.Canceled) return null;
        return denied ? Denial(objectId, zoneId) : "an AltarActionEvent handler canceled it";
    }

    internal static string Denial(uint objectId, uint zoneId)
    {
        if (objectId != 0)
            return Named("the protected object", Gameplay.ObjectName(objectId), objectId) + " denies altar actions to this player";
        if (zoneId != 0) return Named("the protection zone", Gameplay.ZoneName(zoneId), zoneId) + " denies altar actions to this player";
        return "kiln.gameplay's protections deny altar actions to this player";
    }

    private static string Named(string what, string name, uint id) => name.Length == 0 ? $"{what} {id}" : $"{what} \"{name}\" ({id})";
}
