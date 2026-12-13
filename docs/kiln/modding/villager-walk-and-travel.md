# Walking a villager and choosing the world's preferred altar

Both APIs run on a server tick, including the server side of a hosted world. A joined client can observe ordinary
game changes. A menu or client tick has no authority to start a walk or change the preference.

## Walk a villager to a player

Call this method from your server command or interaction handler. It uses the player's position at the time of the call.
Use this example for a free worker or a calm Watch. A moving player needs a Follow order instead.

```csharp
using System.Threading.Tasks;
using Kiln;

public static class VillagerCalls
{
    public static async Task<VillagerWalkResult?> CallOver(Villager villager, EntityId player)
    {
        if (!Capabilities.Is(Villagers.WalkCapability)) return null;
        if (!World.TryGetPosition(player, out var at)) return null;
        using var walk = villager.WalkTo(at, arriveRadius: 3);
        return await walk.Completion;
    }
}
```

Only `Arrived` gives `Ok`. Kiln checks the villager's actual distance in 3D. The default radius is 1 m.
A worker may stop a few metres short, so this example allows 3 m. Neither a path answer nor a queued command
confirms movement. Use `walk.State.DisplayName()` for a label and the result's `Reason` for details.

| Result | What happened |
|---|---|
| `NoGrid` | The game found no path node at the starting position. |
| `Unreachable` | No walking route reaches the point, or it is over 200 m away. |
| `Stalled` | The villager repeatedly failed to make progress. |
| `Busy` | Another mod has control, the worker has a task, or the fighter is downed, engaged or following Escort or Attack. |
| `Canceled` | The caller canceled or disposed the walk, or its mod unloaded. |
| `Superseded` | A new command or order took over. |
| `Interrupted` | A fight, a Watch transition, another task, loss of a Follow target, a teleport or a world change interrupted the walk. |
| `Gone` | The villager left the world or the entity ID was reused. |
| `Unavailable` | A required service, movement check or reliable path answer was unavailable. |

A second walk from your mod replaces the first. A walk from another mod gets `Busy`. Keep the handle to call
`Cancel()` early. Disposing it after completion is harmless. Cancellation off the server thread takes effect on
the next server step. A queued destination can be withdrawn. Once the game starts moving the worker, stopping
is best effort. If an event fires inside an order change, wait for the command to finish before requesting a walk.
The in-progress change returns `Busy`. A completion handler can issue a new command for a live villager.

The walk never teleports the villager. It leaves the saved home, bed and order options alone. A surviving
Follow, Stay or HoldAt resumes. A timed order can expire during a walk. A Hold or an alarmed Watch without
a target also needs `villagers.walk.fighting`. Pass the order's exact post to observe its return. The order
keeps steering, even after cancellation. The order's walk home stops once he is within 1.5 m of the post, so pass
`arriveRadius: 2` or more: the default 1 m usually ends `Stalled`. A detour
gives `Busy` unless the fighter is already in range. The fighter must be idle, waiting at home or returning
home with the order's post as the current home. Another task, home override or pending corrective move gives
`Busy`. If the worker queue cannot withdraw pending moves, the walk capability is unavailable.

## Choose the preferred Flame Altar

The world has **one shared preference**. Every player's menu refers to it. Call the change after the player's
action is accepted, with a live Flame Altar and the player who requested it. Do not start a second change from
the injected altar event.

```csharp
using System.Threading.Tasks;
using Kiln;

public static class AltarChoice
{
    public static RespawnAltar? Current() =>
        Capabilities.Is("players.preferred_altar") ? Players.PreferredRespawnAltar() : null;

    public static Task<RespawnChoiceResult>? Choose(EntityId player, EntityId altar) =>
        Capabilities.Is("players.respawn_choice") ? Players.SetRespawnAltar(player, altar) : null;
}
```

The player's character must be known and their user group must have permission to extend bases. Protected objects,
zones and `AltarActionEvent` handlers can veto the change. The event has `Action` set to `SetAsSpawn` and
`Injected` set to true.

A successful write confirms the server value. If `Uncertain` is true, read it again before deciding whether to retry.
Unloading the mod does not undo a completed choice. A preferred base can still be known while its altar is unloaded.
In that case `InWorld` is false.

For a character's recorded checkpoint, use `Players.RespawnPointOf(player)`. This reads the scene. A base-only
record can appear as the start location. Changing the shared preference leaves the character's record alone.

## Offline tests and travel

With TestKit, add a villager through `kiln.VillagerCombat.AddVillager` and use `kiln.SetVillagerPosition` to
simulate progress across steps. Use `kiln.AddRespawnAltar` for an in-memory altar, optionally with `denyChanges: true`
to simulate a veto. The harness has no real navigation, save round trip or protection map.

The game's own teleport cast remains unavailable. `Teleport.To` applies a move directly. A mod can add its own
presentation with `Abilities.PlaySequence` or `Vfx.PlayOn`. WalkTo never falls back to teleportation.
