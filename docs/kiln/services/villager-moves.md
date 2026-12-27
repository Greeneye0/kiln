# Villager combat: the villager graph and the move sets (since 0.2.0-dev.31.33)

Kiln provides the framework for villager companions that fight: a villager on the player's skeleton plays the player's own
combat moves. This page is the animation side: kiln.playeranim's merge of the player's combat machines into the villager
graph, and the move sets (one arsenal per fight style) Kiln owns. The body and the death guard are
`docs/kiln/services/villager-bodies.md` (lane vc-body); the orders (`VillagerCombat`) are `docs/kiln/services/villager-combat.md` (lane vc-brain); the evidence and the plan are
[docs/re/villager-combat.md](../../re/villager-combat.md) §1.5, §4.2 and §4.5. Asked for by Marshall (Living Legends).

| Layer | Where |
|---|---|
| Reference | `tools/animcook/anicook/villagergraph.py` (tests `tools/animcook/tests/test_villagergraph.py`) |
| Native | `native/services/playeranim/villager.cpp` (portable, the same bytes as the Python: `tests/run.sh`), wired in `playeranim.cpp` |
| C table | `kiln.playeranim` v1, appended: `villager_state`, `villager_graph_hash`, `villager_enters` (`kiln_playeranim.h`) |
| Managed | `PlayerAnimStates.VillagerGraph`, `VillagerGraphHash`, `VillagerEnters`, `AnimationGraph` (Kiln.PlayerAnim; public since 0.2.0-dev.33.33); `Villager.AnimationGraph`; `VillagerMoves` (Kiln.Creatures, internal) |
| Join | `VillagerGraphGate` (Kiln.Network): a client must serve the server's villager graph |
| Capability | `anim.villager_states` |
| Tests | `native/services/playeranim/tests/test_villager.cpp`, `test_service.cpp`; `managed/tests/Kiln.PlayerAnim.Tests/VillagerTableTests.cs`, `Kiln.Blocks.Tests/VillagerMovesTests.cs`, `Kiln.Network.Tests/VillagerGraphGateTests.cs` |

## The villager graph

39 of the game's 58 villager templates use one animation graph, `402df515-5965-4b01-a17b-17d482a91af4`, on the player's
skeleton (`87b29df6`). It has no combat states. In a start where a mod's `VillagerCombatBlock` gives at least one villager a
combat body (`villagers.combat.body`), kiln.playeranim merges, once, when the game's resource service comes up and before
the game reads the graph:

- the player's `Idle_Combat_FullBody` (from `SM_Idle_FullBody`), and of `SM_Main`: `Melee_Attack_FullBody` (the melee machine with
  every style: unarmed, sword and shield, greatsword, hammer, dual daggers), `Block_FullBody`, `Hit_FullBody`, `Stun_FullBody`,
  `Die_FullBody` and `Die_Idle_Fullbody`, and the tools' harvest swing, `Mine` of `SM_Use_Tools_Items_FullBody` (since
  0.2.0-dev.33.3, [below](#the-harvest-swing)), with every node they reach, and the player's hit flinch overlay `SM_Overlay`;
- as one nested machine, `kiln.villager.Combat`, in a state of the villager's `Main` entered on one list of every id those
  states are entered on (63 on server 27235125, whose two graphs are Steam 26430253's bytes; 60 before the harvest swing), the
  flinch overlay layered over it;
- the graph's inputs the player's graph declares and the villager's does not (12 floats, 9 bools, 2 ids), `usedInputIds` by the
  game's own rule, the player's sync pairs between two copied nodes;
- his locomotion follows his speed across Walk, Run and Sprint: `Main/Walk`'s male and female clips become two 3-item blend
  spaces (`kiln.villager.walkrun.a`, `.b`) on the game's smoothed ground speed (float input `0x251ea4f4`), blending his own walk
  at 2.625 m/s (1.0x speed, so vanilla 2.3 m/s walking stays 100% Walk) to his own run at 4.5 m/s (1.125x speed, 0.593 s cycle)
  to the player's forward unarmed Sprint clip from `SM_Locomotion_Sprint_FullBody/Sprint_F_FullBody` at 6.75 m/s (1.0x speed,
  0.517 s cycle, matching the villager's 7.5 m/s chase speed; its male or female animation goes to the side the gender
  selector takes for that gender); `Main/Run`'s male and female clips become two 2-item blend spaces
  (`kiln.villager.run.a`, `.b`) from his own run at 4.5 m/s (1.125x) to the same player Sprint clip at 6.75 m/s (1.0x), paired
  with `walkrun.a`/`.b` in `syncNodes` so `Main/Walk` <-> `Main/Run` transitions stay foot-phase locked; and `Main/Run` is also
  entered on Sprint (`0x25369c6d`, the game's state above his sprint threshold, which his graph has no state for) through one
  list (`kiln.villager.run.list`). A game graph that already enters a state on Sprint keeps its own Run entry.

The copies keep the player's node ids and every field, the transplanted states and the overlay machine get their new parent.
The villager's own nodes stay byte for byte, but `Main`, whose states and global transitions only grow (28 of 34 global
transitions become 29) and whose Run entry becomes the Run-or-Sprint list, and `Walk`'s and `Run`'s gender selectors, whose
inputs become the blend spaces (his own walk and run clips and Run's compare stay in the graph, unused). The player's graph it
reads is the game's own, never a merged one: a mod's state reaches villagers only when it says so (below). kiln.log:

```
playeranim: villager graph: 505 node(s) of the player's combat machines and harvest swing nested under Main (63 entry ids), 25656 -> 98464 bytes, ... hash 536791f5ed6c647a
playeranim: villager graph: no villager combat bodies in this start: the game's villager graph is untouched
playeranim: villager graph: no villager combat bodies in this start and none of the mods' villager states could be merged: the game's villager graph is served
playeranim: villager graph: off: <reason>: the game's villager graph is untouched, villagers fight with no moves of their own
```

**It fails closed.** A state, machine or style the merge names that the game no longer has (or has twice; also `Main/Walk` and
`Main/Run` as one gender selector over two clips each, on the same gender input, each selector used by its own state alone, the
player's `SM_Locomotion_Sprint_FullBody/Sprint_F_FullBody` forward unarmed sprint clip with both male and female animations, and,
while the graph does not enter a state on Sprint, Run entered by one global transition on one compare of the state input), another
skeleton, an id of the copies the villager graph already uses, an entry id the villager graph already compares, no room left in
`Main`, a field the merge writes that the reflection lacks, a graph that does not encode back to its own bytes, a merged graph
that fails its checks, or kiln.assets refusing the put: no merged graph, the served one stays as it is,
`anim.villager_states` is unavailable with the reason, and villager combat refuses every style.

**A mod's own villager graph** (since 0.2.0-dev.33.33). When a mod serves its own copy of `402df515`, the merge is made
into that copy: it is read as served, merged where all the checks above hold for it, and pinned right above the mod's copy
(taken because it was made from the copy served then, [assets.md](assets.md#limits)). kiln.log names the mod once. Where the merge does not fit the copy, the
mod's graph is served and the reason says which mod and why. `Main/Walk` and `Main/Run` are what a copy most easily loses: with
either renamed, or no longer the game's choice between two clips, Kiln's moves stay out. Other blend times, other clips and other
states of the mod's stay as the mod made them.

A copy that has Kiln's moves in it already (a cook's copy of the game's villagers' graph has them, and so has a dump of the graph
a game serves) is served with its own bytes, and mods' villager states still go into it. Kiln's combat machine, its entry list with
every id and the player's nodes have to be in it as Kiln made them; blend times, the walk and further states are the copy's own.
Where a part is gone the reason is "the graph holds Kiln's moves already, but not whole: ...".

The merged graph is settled once per start. A mod that is reloaded, updated or switched off while the game runs changes nothing
until the next start: its new copy is refused with "pinned for this process" in kiln.log, and what was merged stays served. When
two mods serve a copy, the one kiln.assets would serve (a new-SDK mod's before an old one's, then the later registration) gets
the moves, and Registry Conflicts names the two.

```
playeranim: villager graph: mod <id> replaces the villagers' graph (402df515): Kiln's moves are merged into that copy, which is served with them
playeranim: villager graph: mod <id> replaces the villagers' graph (402df515): Kiln's moves are in that copy already
playeranim: villager graph: a copy with Kiln's moves in it (63 entry ids), 98464 -> 98464 bytes, ... hash <hash>
playeranim: villager graph: off: mod <id> replaces the villagers' graph (402df515) and Kiln's moves don't fit it: <reason>: mod <id>'s graph is served as it is, villagers fight with no moves of their own
```

**Mods' states for villagers** (since 0.2.0-dev.33.33). A state with `"villagers": true` in `player-states.json` (or
`Villagers = true` in `PlayerAnimStates.Define` and `DefinePlayerPose`) is merged into the graph above, after the combat merge and
with the player merge's own rules (`playergraph.py`, `merge.cpp`), judged on this graph: neighbours include the five
melee machines, the supported ranged machines present in the graph since 1.0, and `Block_FullBody` (`SM_Main/...` names the combat machine), and a pose like `Parry_FullBody` goes beside the
villagers' `Hit_FullBody`. With such a state the merge runs also without a combat body; when every one is refused and no body
was made, nothing is put. Each state's status in this graph is its own (`VillagerStatus`, `VillagerReason`), the refusals are
in kiln.log as `playeranim: villager graph: ...` lines, and the graph's room is given out in mod and name order. If this part
fails as a whole, the combat merge is served without it and the states are unavailable with the reason. The modder's guide:
[animations.md](../modding/animations.md#for-villagers-too).

**Cost:** about 25 ms of a boot (an optimized host build on the game's graphs: 24 ms), once. **Without bodies and
without villager states it costs nothing:** nothing is read, nothing is put, `anim.villager_states` is available ("no villager
combat bodies in this start"). `kiln/config/playeranim.json`: `"villager": false` turns it off (policy), `"enabled": false` turns off
both merges; `"testVillagerMissingField"` is a lab switch. `kiln/data/playeranim/status.json` has a `"villager"` part: the state,
the reason, the hash, the capability row, the merge's report, the number of entry ids and the times.

**Join.** The merge is the same on every side with the same game build and the same boot mods (their villager states
included), whatever the load order. HELLO and WELCOME carry its hash (`kiln.playeranim.villager`). A side that cannot count
the server's clock serves a timed pose's clip so that it plays by itself, which is other bytes, but the hash is of the merge
before that, so it can still join. A server with the merge refuses a client that serves the game's own
villager graph or another merge (modSync off: a warning instead), as for the player graph. A server without it (no villager
combat bodies there) lets a client with it in, with a line in its log: Kiln's villager combat never sends a villager a merged
state's id there (a mod that plays a player sequence on a villager itself, a chop for one, does, and then only a client with
the merge shows the move: a look, nothing else), and the villager's own states are the same bytes in both graphs, so a player
with a villager combat mod for his own worlds can still join other servers. Any change to the merge changes the hash: with
the harvest swing, a 0.2.0-dev.33.2 side and a 0.2.0-dev.33.3 side that both have combat bodies refuse each other.

### The eight crafters

Since 1.0, name one of these villagers in a combat block or use the template for an NPC clone.
The same fight orders and style limits as for the townsfolk apply. Use unarmed,
sword and shield, or dual daggers. The game's greatsword and hammer hits still require weapon tags.

| Villager | Registry id | What changes |
|---|---|---|
| Oswald | `game:npc_workshop_blacksmith01` | Uses his own 168 joints |
| Balthazar | `game:npc_workshop_alchemist01` | Uses his own hands for the two empty weapon slots |
| Cade | `game:npc_workshop_carpenter01` | Uses a separate mapping for his arms, legs, spine, head and hips. His fingers keep their resting pose. |
| Emily | `game:npc_workshop_farmer01` | Keeps her own model and walk |
| Athalan | `game:npc_workshop_hunter01` | Keeps her own model and walk |
| Valory | `game:npc_workshop_bard01` | Keeps her own model and walk |
| Elio | `game:npc_workshop_barber01` | Keeps his own model and walk |
| The Collector | `game:npc_workshop_cryptkeeper01` | Keeps the original model and walk |

At startup Kiln converts the built-in combat clips and masks once per requested skeleton. A crafter keeps
the original graph's civilian states, walk, bindings and model. Run and Sprint share a speed blend. Templates
that share this graph, including older high-resolution variants, can use the extra states too. Only the requested
templates get combat bodies. No new ragdoll, equipment renderer or inventory is supplied. A style alone
does not put a weapon in the crafter's hand. Shots that consume items still need an inventory.
Clothing and joints without a matching player bone follow their parents in their resting pose.
Grip, clothing, foot contact and weapon alignment still need checking on a client.

Use `Villager.AnimationGraph` and its `Enters(id)` for that villager. `PlayerAnimStates.VillagerGraph`
describes the shared graph on the player skeleton. In `data/playeranim/status.json`, look under
`villager.merge.crafters` for the converted graph hash or a reason the original graph was kept.
Both sides need 1.0 to request a combat body on one of these skeletons. A 33.x installation rejects that
body at startup. The normal checks for matching bodies still apply. A 1.0 server also compares the
converted resources for the requested crafters.

### Playing across versions

Since 1.0, Kiln appends the player's grounded ranged state to Main. The additive ranged layer and the
upper-body override sit over the villager's existing movement. They can play a shot while he stands or walks.

With the same files and mods, the following applies to both hosted worlds and dedicated servers.
The 33.x rows describe 0.2.0-dev.33.33 through 33.36.

| Server | Client | What the client sees |
|---|---|---|
| 1.0 | 1.0 | Ranged poses, the game's projectiles and the tool swings |
| 1.0 | 33.x | The game can still show the projectile and the old tool states. For an unknown ranged input the old graph keeps its existing pose. |
| 33.x | 1.0 | The client can show the new poses when the server sends their inputs. Targeting and swing triggers follow the old server's rules. |
| 33.x | 33.x | The old poses and trigger rules on both sides |

Kiln builds the older graph hash from the same game files and mods. The old handshake key carries that hash
when available, and a second key carries the full hash. Two new sides compare both. A different mod graph
or a missing state still fails the check. See [how the client handles an unknown input](../../re/villager-ranged.md#8-targeting-and-poses-in-10).

### The harvest swing

`Abilities.HarvestSequenceOf` answers one swing per tool kind, the same at every tier: `Mine_Chop_Tree_Interaction1` for the 8
axes, `Mine_Terraforming_Ore_Interaction_StoneMining` for the 8 pickaxes ([abilities.md](abilities.md#a-tools-harvest-swing-since-020-dev332)).
On a player both end in states of his `SM_Use_Tools_Items_FullBody/Mine`, which holds `SM_Mine_FullBody`, so that one
state is merged:

| The player's state | Set by |
|---|---|
| `Mine_Wood_Loop` (`0xE62F5023`), `Mine_Wood_End` (`0x2003695A`) | the chops' own `SetAnimationEvent`s: `Mine_Chop_Tree_Interaction1` at 0 s and 1.40 s, `Mine_Chop_Tree_Interaction3` at 0 s and 0.85 s |
| `MineOre` (`0x6390DE69`) | no event: the game's `locomotion_animation` writes it while the actor has `Mining` and not `InRangeCombat` [RE: server, the state-id chain that also writes Idle, Walk, Run and Sprint]; the pickaxe swing (`0x6BC5D8B1`) sets no state of its own |

`MineOre` picks by the moving bool (`0x0D5E0B74`): standing, the full-body ore swing (`SM_Mining/Mine`); moving, the tools'
lower-body walk. The player's upper-body ore swing for a moving player (`SM_UpperBodyOverride/MineOre_Overlay`, a root
machine of his graph) is included since 1.0.

**On a villager**: `Mine_Chop_Tree_Interaction3` takes his state input to `Mine_Wood_Loop`, then `Mine_Wood_End`, and the served
graph enters both; when the sequence ends his state input returns to `Idle`. Since 1.0, `PlaySequence` / `TryPlaySequence`
also handles the tool swings returned directly by `Abilities.HarvestSequenceOf`: for `Mine_Chop_Tree_Interaction1` (and
`Interaction2`), Kiln temporarily grants `Grounded` to the villager. For
`Mine_Terraforming_Ore_Interaction_StoneMining`, Kiln holds animation state `MineOre` (`0x6390DE69`, with retrigger) via
`kiln.creatures` for the duration of the swing and releases it when the swing finishes, drops, or is replaced.

Only `Mine`: the machine's other states (`Sleep`, `Sit` and the rest) are entered on ids the villager's own states already
compare, which the merge refuses. Not merged either: `Mine_Chop_Tree_Interaction2` (a `SM_Main` state of its own) and the
skill swings `Mine_Wood_Heavy` and `Mine_Ore_Heavy`, which `HarvestSequenceOf` never answers.

## The move sets

`VillagerMoves` (Kiln.Creatures, internal) holds one arsenal per style, made of the player's own attack sequences, owned by Kiln
(`kiln:villager-moves`), GUID `UUIDv5(kiln:arsenal:villager-<key>)`, written the first time a style is asked for in a process and
never removed (one source per style, `kiln:villager-moves/<key>`, so writing one style keeps the others). Each move is the player's
sequence for one attack state; light moves in Normal, Retaliate and CounterAttack with threat 3, the heavy one in Normal with
threat 5 and half a metre more reach. Only the moves whose hits land on a villager go in (below). No rules: the brain's tuning
premade does the rest.

| Style (`VillagerFightStyle`) | Key | Moves | Reach | In this build |
|---|---|---|---|---|
| Unarmed | `unarmed` | `Attack_Unarmed_01`, `_02` | 1.8 m | both moves |
| SwordAndShield | `swordAndShield` | `Attack_Sword_Shield_01`, `_02`, `_03`, `Attack_Heavy` | 2.5 m | the three slashes; the heavy one is left out (it needs a tag) |
| Greatsword | `greatsword` | `Attack_Greatsword_01`, `_02`, `_03`, `Attack_Greatsword_Heavy` | 3 m | **refused** (every hit needs a tag) |
| Hammer | `hammer` | `Attack_Hammer_OverHead_01`, `_02`, `Attack_Hammer_Whirl_01`, `Attack_Heavy_01` | 3 m | **refused** (every hit needs a tag) |
| DualDaggers | `dualDaggers` | `Attack_Dual_Daggers_01`, `_02`, `_03`, `Attack_Heavy` | 2 m | all four |

The sequence of each state: among the player's sequences that enter only that state, those with an impact that needs no skill,
then those whose impacts need no entity tag, then the fewest tagged events, then the lowest GUID (the script that picked them:
`out/vc-anim/scripts/pick_moves.py`, on a lab's own server files). The sword's first slash is `112a4431`, the research's.

**Tags.** The greatsword's, the hammer's and the sword's heavy hits spawn their impact only on an entity that carries an item
sequence tag (`keen::ItemSequence.sequenceEntityTag`: the player's weapon sets it while its sequences play). A villager has
none, so those moves would swing and never land. They are not in the arsenals (`Style.Landing`), and a style with no other move
(greatsword, hammer) is refused: `WhyNot` gives the reason and `Arsenal` throws it, so `VillagerCombat` refuses the order
(`NotCombatReady`). `VillagerMoves.CarryTags` (`f4e499fe-…` and `20106134-…`) are the two tags that make each of them land once;
putting them on a body (its template's `EntityTagContainer`, lane vc-body) and proving it in a lab is what lifts this, a later build.

**Poses by weapon.** The player's hit, block, die, stun and combat idle poses are picked by the weapon set input `0x6287fe46`,
which the game writes from `EquipmentAnimationSets.primaryAnimationSet` (`locomotion_animation`; `equipment_visuals` keeps it,
for players only). `VillagerMoves.Style.PrimaryAnimationSet` and `AnimationSetId` say what each style needs. A villager has no
such component: the poses take the select's default (the first, unarmed) until a body or an order sets it [hyp].

## The internal contract (for `VillagerCombat`)

| Member | Says |
|---|---|
| `VillagerMoves.Keys` | the styles in `VillagerFightStyle`'s order, camelCase: `Keys[(int)style]` |
| `VillagerMoves.Find(key)`, `At(index)` | the `Style`: `Key`, `Index`, `Reach`, `PrimaryAnimationSet`, `AnimationSetId`, `Moves`, `Landing` (the moves its arsenal holds), `Arsenal` (its fixed GUID), `Plain` |
| `VillagerMoves.WhyNot(key, graph)` | null when the style's moves can play here (it has moves that land, and the villagers' graph is merged and enters each one's state), else the reason: refuse the order with it (`NotCombatReady`); greatsword and hammer are refused in this build. With the graph one villager really uses (`Villager.AnimationGraph`) it judges that one, and names the state it does not enter. `WhyNotOn(villager, key)` is the question for one villager: a template without a graph is a reason too. Where the graph cannot be told or read nothing is refused and kiln.log says so once (since 0.2.0-dev.33.33) |
| `VillagerMoves.Arsenal(key)` | tick thread: the style's arsenal GUID, written on the first ask; throws `InvalidOperationException(WhyNot)` when it can't play. Set it as the fighting villager's per-entity arsenal (`CreatureRef.Arsenal`) |
| `VillagerMoves.CarryTags` | the entity tags that let the tagged moves land |
| `PlayerAnimStates.VillagerGraph`, `VillagerGraphHash`, `VillagerEnters(id)` | the merge's state, the served graph's hash, whether it enters a state on an id |
| native `kiln.playeranim`: `villager_state`, `villager_graph_hash`, `villager_enters` | the same for native code |

`anim.villager_states` is decided when the resource service comes up, before mods load. A block's `Styles` are the styles a
villager may fight with; the graph holds all five whenever any body was made (it is one graph for every villager on it).

## Not seen in a real game yet

The merge was run on the game's own graphs (Steam 26430253) on the host. Not seen: the moves drawn on a
villager in a client, the gender variants (the player's clips carry female alternatives, which this graph's `hasGenderMapping`
off does not pick: 9 nodes with the harvest swing), the flinch overlay, poses by weapon set, and a hit from a move. The harvest
swing: the lab read the server's state input and the served graph's entries, not a drawn pose; no client watched him chop.
