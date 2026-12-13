# Creature attack speed

`Kiln.CreatureAttackSpeed` (Kiln.Combat, since Kiln 0.2.0-dev.33) lets a mod speed up or slow down a creature's attacks
without touching how it walks, turns, flinches or dies. Nothing changes in a game until a mod sets a value. How to use it
in a mod: [../modding/creature-attack-speed.md](../modding/creature-attack-speed.md). Players' attacks are
`Kiln.ActionSpeed`'s ([combat.md](combat.md#action-speed)); the two never read each other.

## Contract

| Member | Side, thread | What it does |
|---|---|---|
| `Set(EntityRef creature, double multiplier)` | server or host, tick thread | sets this mod's multiplier for the creature's body; replaces this mod's earlier value for it |
| `Clear(EntityRef creature)` | server or host, tick thread | removes this mod's value (the other mods' stay); nothing to clear is fine, also on a joined client |
| `Get(EntityRef creature)` | any thread | the effective multiplier of the creature's body now (1.0 when none, for a player, a gone body, and on a joined client) |
| `Available` | any thread | this process can scale creature attacks now (`combat.creature_speed`) |
| `PresentationAvailable` | any thread | this game client plays a scaled attack at the server's rate (`combat.creature_speed.client`) |
| `Reason` | any thread | why one of the two is off, or null |
| `DisplayName` | any thread | "Creature attack speed" |

- **Multiplier.** Finite and above 0: 1.0 is the game's timing, 2.0 twice as fast, 0.5 half as fast. Kiln sets no range
  of its own. The product of all mods is kept inside the clock's arithmetic (1e-6 to 1e6); a product of exactly 1 is no
  change.
- **Several mods.** Each mod has one value per creature; the values of all mods multiply. A mod's `Set` replaces only its
  own value; its `Clear` removes only its own.
- **What is scaled.** On the authority (a dedicated server, or the host of a local or co-op game): the sequence clock and
  the animation graph delta of the creature's current sequence while it is one of the attacks its arsenal lists
  (wind-up, hit events, recovery, combo follow-ups; attacks a mod added through Kiln's arsenals count too). Hit reactions,
  stuns, deaths, emotes, other sequences and the creature's movement keep the game's timing. A `Set` or `Clear` applies
  from the authority's next clock step, also to a swing already under way. The attack's hit events run on the scaled
  clock, so they fire when the scaled swing reaches them. Kiln's melee contact sampler (`combat.melee_sampling`) covers
  players only: a very fast creature swing is checked for contact at the game's own frames.
- **Who sees it.** A joined game client with this Kiln plays the same swing at the server's rate: the server sends the
  attacks it plays at a rate over `kiln:speed`. A vanilla client, or one with an older Kiln, plays the game's timing;
  the server's hits still land on the server's time, so it can look early or late there. Presentation never decides a
  hit.

## Capability rows

| Row | Side | Available when |
|---|---|---|
| `combat.creature_speed` | server, host | kiln.combat.speed's sequence and graph sites and kiln.world's wraps are on, the game's reflection names the action sequence's runtime id and trigger, kiln.creatures has arsenals (`creatures.attacks`), and kiln.world's lifetime ledger covers the server world (`world.entity_incarnation`). Pending (`session`) until a server world runs; `wrong-side` on a joined client |
| `combat.creature_speed.client` | game client | the presentation sites of action speed (`combat.action_speed.client`) and the same reflection; `wrong-side` on a dedicated server |

`Set` throws `KilnUnavailableException` naming `combat.creature_speed` while it is off; `Reason` and `kiln.log`
(`speed: creature attack speed: authority …`) say why.

## Refusals

| Call | Result |
|---|---|
| multiplier 0, negative, NaN or infinite | `ArgumentOutOfRangeException`; nothing changes |
| `EntityRef.None` or a player (ids 1 to 1023) | `ArgumentException` |
| `Set` on a joined client | `InvalidOperationException`: the host or server sets creature speeds (`Clear` there does nothing) |
| off the tick thread | `InvalidOperationException` |
| the row is off, no server world, or the lifetime ledger has no answer this tick | `KilnUnavailableException` |
| a creature Kiln cannot follow (no body in the lifetime ledger), or an `EntityRef` whose spawn is gone | ignored (logged at debug) |

## Lifetime

A value belongs to the creature's **body** when it was set (kiln.world's lifetime ledger incarnation), not to its id. When
the creature dies or despawns and its id comes back for another creature, the old value does not carry over: `Get` reads
1.0 at once and Kiln drops the value at its next body check (every 30 steps). Every value of a mod goes when the mod
unloads. Every value goes when the server world stops, and when another server world starts in the same process (back
to the menu, host another world, join someone, host again). Nothing is saved.

## Native table (for Kiln's own code)

kiln.combat.speed v1 (`native/core/abi/services/kiln_action_speed.h`) has five members appended after
`registry_item_rates` (the table version stays 1; check `header.size`): `set_creature_rates` (the effective rows: entity,
incarnation, rate; at most 1024, rows at 1 left out, tick thread, never inside a program run), `creature_incarnation`,
`creature_instances` (the attack instances the authority plays at a rate), `set_remote_creature_instances` (what a client
may play, from the relay) and `creature_status` (parts, counters and a reason). The attack index and the sequence
classification stay inside kiln-combat.dll. No second detour: the creature path rides action speed's `speed/SeqClock`,
`speed/GraphBind` and `speed/GraphEval`.

## Wire

`kiln:speed` v1 message 7, `CreatureInstances` (optional; an older Kiln drops it). Server to client only: the session
(per server world, salted per process), a sequence number, snapshot or changes, and rows of entity id, sequence id, trigger
time and rate (at most 4096). A client gets a snapshot when its Kiln handshake is done (also on its loading screen) and
every 50 steps while any exist; in between, numbered changes (a row at rate 1 is an attack that ended). A client applies a
change only right after the one before it and otherwise waits for the next snapshot; a new session drops what it kept,
and leaving the server clears it. A host plays its own server world's attacks in process and ignores its own copies.
Local serials and incarnations never cross the wire.

## Not built

No haste or slow presets, no balance values, no AI attack frequency rules and no new mod effects: those are a mod's.
