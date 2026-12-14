# Creature attack speed

`Kiln.CreatureAttackSpeed` in Kiln.Combat lets a mod set an attack multiplier for one creature. It is available
since Kiln 0.2.0-dev.33.3. The [mod example](../modding/creature-attack-speed.md) shows how to apply and clear it.
Use [ActionSpeed](combat.md#action-speed) for players.

## Contract

| Member | Side and thread | Behavior |
|---|---|---|
| `Set(EntityRef creature, double multiplier)` | Server or host, server tick | Replaces this mod's value for this body |
| `Clear(EntityRef creature)` | Server or host, server tick | Removes only this mod's value. Safe when unset, on a joined client or after server stop |
| `Get(EntityRef creature)` | Any thread | Returns the effective multiplier, or 1 for no override, a player, an unconfirmed body or a joined client |
| `Available` | Any thread | Reports whether this process can accept a server override now |
| `PresentationAvailable` | Any thread | True on a host with both clock paths and a live server ledger |
| `Reason` | Any thread | Reports a missing part or returns null |
| `DisplayName` | Any thread | Returns “Creature attack speed” |

Each mod can set one finite, positive multiplier per body. A value of 1 removes the mod's contribution.
For example, if two mods set 2 and 0.75, the product is 1.5. Kiln limits the final product to the clock's
arithmetic range of 1e-6 to 1e6. A product of 1 leaves the clock unchanged.

## Attack timing

On the server or host, Kiln checks the body and matches the current sequence against the attacks in its arsenal.
This includes attacks defined by mods. The trigger must also identify a primary attack, heavy attack, secondary
attack, special ability or external launch. An unknown trigger, movement, parry, hit reaction or death retains
game timing even if it reuses an attack ID. A match scales the sequence clock.
The first graph pass follows that rate when its binding still matches the same step and body.
Kiln leaves movement settings alone. During an attack, **the whole actor graph advances together**,
so motion blended into the swing can also advance at the new rate.

The server checks the arsenal each simulation step. It reuses unchanged stock attack lists and reads each distinct
arsenal again while mod layers can replace its contents. A missing arsenal leaves the creature at game timing.

Only the server or host decides hits. Attack events follow the server's sequence clock. Kiln's additional melee
contact samples cover players only. Fast creature attacks can pass a target between the game's contact samples.
Real creature sequence matching, contact timing and host playback still need live confirmation.

## Capability rows

| Row | Side | Requirements |
|---|---|---|
| `combat.creature_speed` | Server or host | Action speed clocks, graph, world callbacks, reflected runtime fields and triggers, arsenal lookup and attack support, and a running server world covered by the lifetime ledger |
| `combat.creature_speed.client` | Hosting client | The authority row, client action speed sites, client world callbacks and the same reflection |

Both rows currently have `guess` confidence. The authority row is pending until a server world runs.
A dedicated server has no presentation. The clocks wait for both simulation and graph callbacks in their respective worlds.
Availability indicates support. If a queued callback fails to install, the affected clocks return to game
timing and availability changes. The server can still scale attacks if only client presentation fails.

## Refusals and lifetime

| Call | Result |
|---|---|
| `Set` with zero, a negative value, NaN or infinity | `ArgumentOutOfRangeException` |
| `Set` with `EntityRef.None` or a player | `ArgumentException` |
| `Set` on a joined client | `InvalidOperationException` |
| `Set` or `Clear` from the wrong thread with authority | `InvalidOperationException` |
| `Set` without the capability, with a busy ledger, a refused native update or a full table | `KilnUnavailableException` |
| `Set` for an expired spawn or a body the ledger cannot identify | Ignored |

An override belongs to the current body. A new body reusing its ID starts at 1. Kiln checks identity on each
scaled step and removes retired contributions during its periodic check every 30 steps. A mod's values expire
on unload. All values expire when the server world stops or another one starts. Nothing is saved.

## Native table

`kiln.combat.speed` v1 appends five members after `registry_item_rates` in `kiln_action_speed.h`.
Check the table size before using `set_creature_rates`, `creature_incarnation`, `creature_instances`,
`set_remote_creature_instances` and `creature_status`. The table reserves space for up to 1024 distinct
bodies, including contributions that currently cancel. Kiln reuses the existing `speed/SeqClock`,
`speed/GraphBind` and `speed/GraphEval` hooks. Player and creature graph bindings have separate storage.

The remote instance setter accepts empty cleanup. A nonempty list returns `KILN_ERR_UNAVAILABLE`.

## Host and joined playback

A host's client clock reads the live server attack directly. The entity, body, sequence and trigger
time must match. Authority records without a final clock call expire after a missed server step.
Kiln keeps no separate copy for delayed playback. A graph needs its own sequence step for the current
frame. A missing match or a changed rate table leaves game timing until a fresh sequence step.

**Joined clients use game timing.** Every player on a dedicated server is a joined client: there, hits and any
movement the swing drives follow the server's rate while every player sees the swing at game timing.
The replica tracker delivers a create on a later step. By then the
same ID can belong to a different creature, and the tracker cannot prove which body produced the create.
`PresentationAvailable` is false and `Reason` explains the limitation. Kiln sends no creature timing
packets, including to late joiners. The server still decides hits, so the visible swing can run ahead
of or behind the hit. The player action speed channel is unchanged.
