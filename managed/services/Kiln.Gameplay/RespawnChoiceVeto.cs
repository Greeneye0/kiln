// SPDX-License-Identifier: MIT
// The gameplay veto of Players.SetRespawnAltar (dev.33 api-movement Q2): the protections a player's own "Set as preferred
// spawn altar" meets apply to Kiln's change too. Kiln.Players cannot reference Kiln.Gameplay (Kiln.Gameplay references it),
// so this assembly connects the veto when it loads; without it, Kiln.Players refuses while kiln.gameplay is loaded.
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
    internal static void Connect() => Players.RespawnChoiceVeto = Check;
#pragma warning restore CA2255

    /// <summary>Null to go ahead, else why the change is refused. Tick thread.</summary>
    internal static string? Check(EntityId player, EntityId altar, WorldPosition? at)
    {
        var denied = Gameplay.HostDenied(player, altar, GameplayActions.Altar, out var objectId, out var zoneId);
        // a native side without host_denies: the zones at the altar still apply
        if (!denied && at is { } p && GameplayNative.T != null && Gameplay.IsDenied(player, p, GameplayActions.Altar, out var z))
            (denied, zoneId) = (true, z);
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
