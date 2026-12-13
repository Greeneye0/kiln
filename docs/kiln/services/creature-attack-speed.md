# Creature attack speed

`Kiln.CreatureAttackSpeed` in Kiln.Combat lets a mod set an attack multiplier for one creature. It is available
since Kiln 0.2.0-dev.33. The [mod example](../modding/creature-attack-speed.md) shows how to apply and clear it.
Use [ActionSpeed](combat.md#action-speed) for players.

## Contract

| Member | Side and thread | Behavior |
|---|---|---|
| `Set(EntityRef creature, double multiplier)` | Server or host, server tick | Replaces this mod's value for this body |
| `Clear(EntityRef creature)` | Server or host, server tick | Removes only this mod's value. Safe when unset or on a joined client |
| `Get(EntityRef creature)` | Any thread | Returns the effective multiplier, or 1 for no override, a player, an unconfirmed body or a joined client |
| `Available` | Any thread | Reports whether this process can accept a server override now |
| `PresentationAvailable` | Any thread | Reports local support for presenting matching attack instances |
| `Reason` | Any thread | Reports a missing part or returns null |
| `DisplayName` | Any thread | Returns “Creature attack speed” |

Each mod can set one finite, positive multiplier per body. A value of 1 removes the mod's contribution.
For example, if two mods set 2 and 0.75, the product is 1.5. Kiln limits the final product to the clock's
arithmetic range of 1e-6 to 1e6. A product of 1 leaves the clock unchanged.

## Attack timing

On the server or host, Kiln checks the body and matches the current sequence against the attacks in its arsenal.
This includes attacks defined by mods. The trigger must also identify a primary attack, heavy attack, secondary
attack, special ability or external launch. An unknown trigger, movement, parry, hit reaction or death retains
game timing even if it reuses an attack ID. A match scales the sequence clock and the animation graph delta.
Kiln leaves movement settings alone. During an attack, **the whole actor graph advances together**,
so motion blended into the swing can also advance at the new rate.

The server checks the arsenal each simulation step. It reuses unchanged stock attack lists and reads each distinct
arsenal again while mod layers can replace its contents. A missing arsenal leaves the creature at game timing.

Only the server or host decides hits. Attack events follow the server's sequence clock. Kiln's additional melee
contact samples cover players only. Fast creature attacks can pass a target between the game's contact samples.
Real creature sequence matching, contact timing and joined playback still need live confirmation.

## Capability rows

| Row | Side | Requirements |
|---|---|---|
| `combat.creature_speed` | Server or host | Action speed clocks, graph, world callbacks, reflected runtime fields and triggers, arsenal lookup and attack support, and a running server world covered by the lifetime ledger |
| `combat.creature_speed.client` | Game client | Client action speed sites, the same reflection, and replica tracking on a joined client |

Both rows currently have `guess` confidence. The authority row is pending until a server world runs.
A joined client has no authority. A dedicated server has no presentation. Local presentation support cannot
guarantee the server will send a matching attack. Both clocks wait for the simulation and graph callbacks to
activate. A refused callback disables that direction and drops its native table.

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

## Wire

The optional `kiln:speed` v1 channel carries server-to-client message 7, `CreatureInstances`. Each message has a
world session, a change number, a snapshot flag and up to 4096 rows. Each row carries the entity, sequence ID,
trigger time, rate and **that peer's replicated create tick**. Kiln keeps local serials and incarnations off the wire.

A ready peer receives a snapshot even while loading. Kiln sends numbered changes, a snapshot when a relevant
replica appears or loses tracking, periodic snapshots every 50 steps while attacks are active, and a final
recovery snapshot. A failed final send is retried on the same cadence. A rate of 1 ends an attack and allows
up to three seconds for delayed playback. A complete snapshot retires omitted swings, including ended ones.
Zero revokes the rate immediately.
A numbering gap discards the incomplete view until a current snapshot arrives. Leaving a server or changing
sessions clears the old view.

The host uses its own authority records once and ignores its network echo. Delayed host playback stays bound
to the original local body. For joined viewers, `kiln.repl.net` tracks the server's accepted creates and the
client's stored creates. The server checks the body it recorded at that peer's create before sending a swing.
Only a matching generation and sequence instance can change playback. Missing tracking, a lost create or an older peer leaves the affected replica at
game timing. Vanilla and older Kiln clients can see a swing at a different time from the server's hit.
