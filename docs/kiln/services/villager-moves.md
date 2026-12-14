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
| Managed | PlayerAnimStates' internal VillagerGraph, VillagerGraphHash and VillagerEnters (Kiln.PlayerAnim); `VillagerMoves` (Kiln.Creatures, internal) |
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
inputs become the blend spaces (his own walk and run clips and Run's compare stay in the graph, unused). It is read from the
game's own two graphs, never from a merged player graph, so a mod's player states do not reach villagers. kiln.log:

```
playeranim: villager graph: 505 node(s) of the player's combat machines and harvest swing nested under Main (63 entry ids), 25656 -> 98464 bytes, ... hash 536791f5ed6c647a
playeranim: villager graph: no villager combat bodies in this start: the game's villager graph is untouched
playeranim: villager graph: off: <reason>: the game's villager graph is untouched, villagers fight with no moves of their own
```

**It fails closed.** A state, machine or style the merge names that the game no longer has (or has twice; also `Main/Walk` and
`Main/Run` as one gender selector over two clips each, on the same gender input, each selector used by its own state alone, the
player's `SM_Locomotion_Sprint_FullBody/Sprint_F_FullBody` forward unarmed sprint clip with both male and female animations, and,
while the graph does not enter a state on Sprint, Run entered by one global transition on one compare of the state input), another
skeleton, an id of the copies the villager graph already uses, an entry id the villager graph already compares, no room left in
`Main`, a field the merge writes that the reflection lacks, a graph that does not encode back to its own bytes, a merged graph
that fails its checks, or kiln.assets refusing the put (another owner already overrides the villager graph): no merged graph, the
game's is served, `anim.villager_states` is unavailable with the reason, and villager combat refuses every style.

**Cost:** about 25 ms of a boot (an optimized host build on the game's graphs: 24 ms), once. **Without bodies it costs nothing:** nothing is read, nothing is put, `anim.villager_states` is available ("no villager combat
bodies in this start"). `kiln/config/playeranim.json`: `"villager": false` turns it off (policy), `"enabled": false` turns off
both merges; `"testVillagerMissingField"` is a lab switch. `kiln/data/playeranim/status.json` has a `"villager"` part: the state,
the reason, the hash, the capability row, the merge's report, the number of entry ids and the times.

**Join.** The merged graph is the same bytes on every side with the same game build and the same boot mods. HELLO and WELCOME
carry the villager graph's hash (`kiln.playeranim.villager`). A server with the merge refuses a client that serves the game's own
villager graph or another merge (modSync off: a warning instead), as for the player graph. A server without it (no villager
combat bodies there) lets a client with it in, with a line in its log: Kiln's villager combat never sends a villager a merged
state's id there (a mod that plays a player sequence on a villager itself, a chop for one, does, and then only a client with
the merge shows the move: a look, nothing else), and the villager's own states are the same bytes in both graphs, so a player
with a villager combat mod for his own worlds can still join other servers. Any change to the merge changes the hash: with
the harvest swing, a 0.2.0-dev.33.2 side and a 0.2.0-dev.33.3 side that both have combat bodies refuse each other.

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
machine of his graph) is not merged.

**On a villager** (lab 12-14, server 27235125, `mods/tests/villager-harvest-probe`, reading his `ServerAnimationGraphInput`
every step): `Mine_Chop_Tree_Interaction3` takes his state input to `Mine_Wood_Loop`, then `Mine_Wood_End`, and the served
graph enters both; when the sequence ends (1.8 s) his state input is `Idle` again and `Main`'s own Idle entry takes him out
(`SM_Mine_FullBody` has no transition of its own: it is left only on another entry id). `Mine_Chop_Tree_Interaction1`, the
axe's `HarvestSequenceOf` answer, requires the actor state `Grounded`, which the game did not set on him (standing, idle or
on Hold): it does not start (`PlaySequence` returns `true`); with `Grounded` written on him it runs and reaches the same two
states. The pickaxe swing runs (0.9 s) and his state input stays `Idle`, also with `Mining` written on him: the game does not
write `MineOre` for a villager, so the merged `MineOre` is never reached.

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
| `VillagerMoves.WhyNot(key)` | null when the style's moves can play here (it has moves that land, and the villager graph is merged and enters each one's state), else the reason: refuse the order with it (`NotCombatReady`); greatsword and hammer are refused in this build |
| `VillagerMoves.Arsenal(key)` | tick thread: the style's arsenal GUID, written on the first ask; throws `InvalidOperationException(WhyNot)` when it can't play. Set it as the fighting villager's per-entity arsenal (`CreatureRef.Arsenal`) |
| `VillagerMoves.CarryTags` | the entity tags that let the tagged moves land |
| PlayerAnimStates' internal VillagerGraph, VillagerGraphHash, VillagerEnters(id) | the merge's state, the served graph's hash, whether it enters a state on an id |
| native `kiln.playeranim`: `villager_state`, `villager_graph_hash`, `villager_enters` | the same for native code |

`anim.villager_states` is decided when the resource service comes up, before mods load. A block's `Styles` are the styles a
villager may fight with; the graph holds all five whenever any body was made (it is one graph for every villager on it).

## Not seen in a real game yet

The merge was run on the game's own graphs (Steam 26430253) on the host. Not seen: the moves drawn on a
villager in a client, the gender variants (the player's clips carry female alternatives, which this graph's `hasGenderMapping`
off does not pick: 9 nodes with the harvest swing), the flinch overlay, poses by weapon set, and a hit from a move. The harvest
swing: the lab read the server's state input and the served graph's entries, not a drawn pose; no client watched him chop.
