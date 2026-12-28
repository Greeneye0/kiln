# kiln.progression: levels, experience, skill tree, skill points

| Layer | File |
|---|---|
| C table | `native/services/players/kiln_progression.h` (`kiln.progression` v1, published by kiln-players.dll) |
| Native | `native/services/players/progression.cpp` (next to kiln.players) |
| Symbols | `sigdb/symbols/server.d/progression.json` (features `players.progression`, `players.skills`, `players.skill_knowledge`, `players.progression_events`, `players.xp_gained`) |
| Managed | `managed/services/Kiln.Players/Progression.cs`, `ProgressionEvents.cs` (`Kiln.Progression`, `Player.Progression`) |
| Admin | `mods/Kiln.Admin/Ops.Progression.cs` (ops + `/level`, `/xp`, `/skillpoints`, `/skill`), launcher Players page |
| Test mod | `mods/tests/progression-test/` |
| Evidence | `docs/re/progression.md` |

## What the game has, in short
- **Level** and **experience** are attributes of the player entity. Experience has three values: experience into the
  level, *granted* experience the game counts in the next step, and what the level *needs*. The game's `player_level`
  counts granted experience every step and raises the level by one per step while the experience reaches what is
  needed, up to the **level cap 50** (balancing table). At the cap, new experience is discarded.
- **Skill points are not stored.** Total = 2 × (level − 1) + the player's **skill-point knowledge** (Elixir wells +3,
  "additional skill point" rewards +1; 114 points in all on this build); unspent = total − the costs of the unlocked
  nodes, shadow nodes included (skills.md). A native tree that costs more than the total, or has nodes not linked to a root, is
  reset (free) by the game when the player logs in next.
- **The tree**: 243 nodes (12 roots, 65 attributes, 43 active skills, 123 passives), 91 with levels. A node can be
  unlocked when a linked node is unlocked (or a root is next to it) and the points suffice.
- Characters live on the player's machine: the server sends the changed character back to the client, which saves it.

**The primary attributes** (Constitution, Strength, ...) are attributes of their own: `<Primary>_Base` holds the points a
player put in (the skill tree's Attribute nodes add +1 there), `<Primary>_Flame_Base` the Flame blessing, and the primary
itself their sum. Read them with `player.Attribute(GameAttributes.Strength_Base)` on the server, or all of the Attributes
screen with `player.Attributes()` on any side; change them for a time with `Stat.Strength` (the `_Base`) in a status, perk or
talent: [attributes.md](attributes.md).

**On a joined client** (no server world: kiln.progression answers nothing there) the local player's tree, levels and skill
points as the client holds them are `ClientSkills` (Kiln.Skills, since 0.2.0-dev.31.13, read-only):
[skills.md](skills.md#on-a-joined-client-the-local-players-tree).

## C#
Reference Kiln.Players as for `Players` (docs/kiln/services/players.md).

```csharp
using Kiln;

[Subscribe] private void OnLevel(PlayerLevelChangedEvent e) => Log.Info($"{e.Player?.Name} {e.OldLevel} -> {e.NewLevel}");

async Task Reward(Player p)
{
    var prog = p.Progression;                    // PlayerProgression for this player
    Log.Info($"{p.Name}: {prog.Read()}");        // level 12/50, experience 3000/7437, skill points 4 of 30 (11 nodes)
    var r = await prog.AddExperience(5000, ExperienceSource.Quest);   // the game levels them up
    if (!r.Ok) Log.Warn(r.Reason);               // e.g. "level 50 is the level cap: the game discards new experience"
    await prog.GiveSkillPoints(2);               // unlocks whole reward flags, up to two points
    await prog.Unlock(0xffd5f940);               // the double jump node, if linked and affordable
}
```

| Member | Threads | Notes |
|---|---|---|
| `Progression.Available`, `Status` | any | what works on this build (`Levels`, `Skills`, `SkillKnowledge`, `ExperienceEvents`, `Program`, since 0.2.0-dev.32.13 `ExperienceGains`), counters, `Reason` |
| `Progression.Get(EntityId)` / `player.Progression.Read()` | tick thread: live; elsewhere: the snapshot taken every 8 steps (`IsSnapshot`) | `ProgressionSnapshot`: `Level`, `LevelCap`, `Experience`, `ExperienceNeeded`, `ExperiencePending`, `SkillPoints` (unspent), `SkillPointsTotal/Spent/FromLevel/FromKnowledge/PerLevel`, `UnlockedNodes`, `GivableSkillPoints`, `AtLevelCap`, `OverBudget`; null for a player not in game, and in the snapshot until the character was sampled for the first time |
| `player.Progression.Level`, `Experience`, `ExperienceNeeded`, `SkillPoints`, `UnlockedNodes` | as `Read()` | shortcuts |
| `SetLevel(level)` | any (completes on the tick thread) | 1..cap (clamped, `Reason` says so). As the game's admin command: experience 0, granted 0; needed as for a level reached by playing |
| `AddExperience(amount, source)` | any | granted += amount like a quest reward, `XPGainedEvent` to the client (source shown there). One level-up per step: big amounts settle over several steps |
| `SetExperience(n)` | any | experience into the level; at or above what is needed the game levels up next step |
| `GiveSkillPoints(n)` | any | unlocks whole, unowned knowledge rewards, applying the greatest fitting amount up to `n` and `GivableSkillPoints`; more points: raise the level |
| `Unlock(node, force)` / `Lock(node, force)` | any | one node, or one level of a node with levels, also a shadow node. Without force as in the game's tree: linked and affordable / the rest stays connected. Since 0.2.0-dev.32.11 `Unlock` without force charges what the game's own unlock charges: the `PlayerRules.SkillCost` price, recorded as paid, and no cost check under the world's free-skills flag (see [Unlock's price](#unlocks-price)). Lock is free (no cost item). A force that breaks the game's rules still applies and says so in `Reason`: "forced: this tree is not linked to a root, so at this character's next join Kiln's login guard takes out what no root reaches (without it the game resets the whole tree)", or its cost |
| `Respec()` | any | every node back, free (the game's own reset), and the shadow table: kiln.log `(respec)` per node |
| `Progression.Tree`, `FindNode(id)`, `ParseNode("0x…")` | any (after the world's first step) | `SkillNode`: `Id`, `Type`, `Cost`, `MaxLevel`, `ClassAlignment` (0 Warrior, 1 Mage, 2 Ranger, 3 Neutral: not the numbers of an item's `ItemClass`, which `ItemClassNames.FromSkillNode` gives, since Kiln 1.0), `ActiveSkillItem`, links, UI position. Since 0.2.0-dev.32 `Cost` is the skills registry's value where a mod changed it (`skills.cost` of `game:skill_<id>`: registry edits, data packs), and the tree is read again when the registry's values change (before: kept from the first read for the whole process) |
| `Progression.UnlockedNodes(EntityId)` | tick thread | `UnlockedSkillNode`: `Id`, `Level`, `MaxLevel`, `Cost` (now), native and shadow nodes |
| `Progression.CheckBuild(EntityId, build)` | tick thread | since 0.2.0-dev.32.11: can the player's tree be raised to a build (`SkillBuildNode(Id, Level)` list) with `Unlock` without force, and in which order. Read-only. `SkillBuildCheck`: `Ok`, `Problem`, `Node`, `Level`, `CurrentLevel`, `MaxLevel`, `PointsNeeded`, `PointsHave`, `Order`, `Reason`. See [Restoring a build](#restoring-a-build-checkbuild) |
| `Progression.CheckBuildAfterReset(EntityId, build)` | tick thread | since 0.2.0-dev.33.2: the same check against an **empty tree** with all the player's points, as after a reset: "would this build be valid after a reset", whatever the player has unlocked now. `NeedsReset` never comes back; `Order` is the `Unlock` order *after* the reset; `SkillBuildCheck.AssumedReset` is true. Read-only. See [Checking a build against an empty tree](#checking-a-build-against-an-empty-tree-checkbuildafterreset) |
| `PlayerLevelChangedEvent`, `PlayerSkillsChangedEvent` | posted on the tick thread | seen in the snapshots (every 8 steps) and after Kiln's changes (`Request` = its id, 0 = the game). Not cancelable. Several level-ups between two snapshots are one event |
| `PlayerExperienceGainedEvent {Entity, Player, Amount, Source, Step, QuestEntryId, Withheld}` | posted on the tick thread, server only | since 0.2.0-dev.32.13: the game's own XP-gained event, which every source sends (knowledge such as lore and exploration, quests, combat, mining, item sets, `AddExperience`), read by the host-only program `kiln_players_xp_gained`; one event per gain, a step or two after the game paid it. `QuestEntryId`: the journal quest whose reward it is (`JournalQuest.EntryId`), 0 for other XP. The game's event has no knowledge id; kiln.knowledge sees the quest when `trigger_quest_rewards` pays it (capability `quests.quest_rewards`) and the announcement is matched by player, amount and source. `Withheld`: a quest reward `KnowledgeScope.WithholdExperience` kept back; `Amount` is what the game would have paid, and the game paid and showed nothing. Observe only (to keep a knowledge object's or a quest's XP from being paid: `KnowledgeScope.WithholdExperience`, [knowledge.md](knowledge.md#shared-progression-since-020-dev3213); what it kept, per id and for knowledge XP too: `ExperienceWithheldEvent`, since 0.2.0-dev.32.17, [knowledge.md](knowledge.md#what-the-guard-held-since-020-dev3217)). Needs `Status.ExperienceGains` (capability `players.xp_gained`) |
| `Progression.Diagnostics` | tick thread | `ExperienceForLevel(level)` (the game's table and cap), `Simulate(steps)` (the game's skill functions on a scratch tree), `ProbeAttributes(...)` (attribute lookup + formulas on a scratch component) |

Changes return `Task<ProgressionResult>` (`Ok`, `Status`, `Applied`, `Reason`, `Before`, `After`). The change is applied
in the next server-world step and the task completes two steps later (~80 ms) with what the game made of it; game
reasons (player left, cap, unknown or unlinked node, nothing left to give) come back as `Ok = false`, never as an
exception. Arguments out of range throw `ArgumentException`; an unavailable part completes with `Status
"unavailable"`.

A request belongs to the character that plays the entity when it is made. If that player leaves first, it completes with
`Ok = false` ("the player left before the change"), also when another character gets the same entity right after. If the
player leaves or the world closes after the game made the change, the result stays `Ok`; what nobody could read any more is
missing: `After` is null, and `Reason` says so unless it already says something about the change (a level set to the cap, for
example).

### Unlock's price
Since 0.2.0-dev.32.11 (owner 12-02: "the way the game does") `Progression.Unlock` without force, the admin `skill_unlock`
op and `/skill <player> unlock <node>` charge what the game's own unlock (its skill screen) charges, through the same rule:
- **`PlayerRules.SkillCost`:** the price is the node's price times the player's factor, rounded up, exactly what the
  game's unlock is charged under the rule (kiln.skills `cost_unlock`, the rule its Reachable hook applies), and the level
  is recorded as paid at that price, so the player's points (`SkillPointsSpent`, the join check's budget, the respec's
  price) count what was paid, as for a level taken on the skill screen. `Reason` on a refusal names that price ("needs
  1 skill point(s), 0 available").
- **Free skills:** while the world's free-skills flag is on (read with the game's own function, sigdb `respec/FreeSkills`;
  off in every shipped build) there is no cost check, as in the game; the level still counts in the points. A build where
  the function does not resolve keeps the check (kiln.log says so once).
- **A node of price 0** is not cost-checked (the game's rule): an over-budget tree may still take it.
- **Unchanged:** no rule gives the game's price; `force` skips the link and cost checks and pays the game's price,
  unrecorded, as before. Without kiln.skills' cost hooks (shadow hooks off) there is no rule for the game's unlock either:
  the game's price.
- **Behaviour change for mods:** a mod that unlocks for players under a `SkillCost` rule now spends their points at the
  rule's price (before: the game's price, so a factor below 1 made Kiln's unlock dearer than the skill screen). A mod that
  needs the game's price regardless calls it with `force` after its own check.
- **A former shadow node becoming native:** `GameShadow` restores it through non-force `Unlock`, one level at a time,
  at the **current** rule's price, not its old saved price. The node stops counting in the shadow table before this
  starts; old discount rows do not count until the native level exists, and each restored level replaces its old row.
  It is therefore not charged twice. With cost checks on, each level must fit the current budget; a level that does not
  fit is refused, not forced back. As with any game unlock, free skills bypasses the budget check and can leave a tree
  over budget; a zero-price node does not add spent points but may be taken in a tree already over budget.

### Restoring a build (`CheckBuild`)
Since 0.2.0-dev.32.11. For respec and loadout mods: a supported, cheap, read-only check instead of
`GameTree.Simulate` (KILNX001, lab only).

```csharp
// tick thread, server side: restore a saved build (node id + level pairs)
var check = Progression.CheckBuild(player, saved.Select(n => new SkillBuildNode(n.Id, n.Level)).ToList());
if (check.Problem == SkillBuildProblem.NeedsReset) return Say("Reset your skills at a Flame Altar first.");
if (!check.Ok) return Say(check.Reason);    // "Shield Wall (0x...) is not linked to ...", "the build needs 40 skill points; ..."
foreach (var node in check.Order)
{
    var r = await Progression.Unlock(player, node);   // completes on the tick thread two steps later
    if (!r.Ok) return Say($"stopped: {r.Reason}");    // the player changed the tree meanwhile: check again
}
```

- **Answer:** OK with `Order` (one `Unlock` per entry, a node with levels once per level, each passing without force when
  the ones before it ran), or the first problem found, in this order: `NotAPlayer`, `Unavailable` (the game has not set
  the tree up yet, a read failed), `UnknownNode`, `DuplicateNode`, `BadLevel` (a plain node needs 1, a node with levels
  1..`MaxLevel`), `NeedsReset` (the player has `Node` at `CurrentLevel` and the build has it lower, `Level` 0 = not at
  all: unlocks only add), `ShadowNode`, `NotConnected` or `ListFull` (while planning), `NotEnoughPoints` (`PointsNeeded`
  of `PointsHave`).
  Root nodes may be listed; they need nothing. `SkillBuildNode` and `SkillBuildCheck` have never-empty `DisplayName`
  and `DisplayNameSource` properties; the check names the problem node, or `Skill build` when it names no node.
- **The game's own link rule:** kiln.progression copies the player's node list and runs the game's link check
  (`SkillReachable`) and node setter on the copy, one level of every reachable node per pass, then the game's
  whole-tree connectivity check (`SkillTreeConnected`) on the result. Nothing re-implements the links. The player's own
  list is never written (host test: `progression_refresh_runtime_test` compares it byte for byte).
- **Points:** exactly `Unlock`'s check, step by step in the order: what the player has spent by then (from
  `SkillPointsSpent` now: Kiln shadow nodes and skill-cost discounts counted as paid) plus the step's price under the
  player's rules (see [Unlock's price](#unlocks-price)) must not pass the player's total; a node of price 0, and every
  step while the world's free-skills flag is on, is not checked (as in the game). `PointsNeeded` is what the player's spent
  points reach once the whole order ran, `NotEnoughPoints` the first step the check would refuse (since 0.2.0-dev.32.11;
  before, the plan and `Unlock` counted the game's price). When the build needs no steps, unreadable points do not
  prevent an OK answer: no `Unlock` cost check has to pass. In that case unreadable `PointsNeeded` and `PointsHave` are
  both 0; this is not a check that the existing tree is within budget.
- **Bounds:** tick thread, one copy of the list, one rebuild and one link check per pending node per pass (passes = the
  tree's depth from what the player has). The host test plans a 240-node, 20-deep tree in 21 passes; a pathological
  255-node chain takes 255 passes and about 32,000 link checks.
- **Not planned:** Kiln shadow nodes (a mod's nodes past the game's 256) the build raises (`ShadowNode`); a shadow node
  the player already has at the build's level is fine.
- An older kiln-players.dll without the member: `KilnUnavailableException` naming `kiln.progression`. Native:
  `KilnProgressionApi.plan` (appended; check `header.size`), `KilnSkillPlanResult`, `KILN_PLAN_*`.

### Checking a build against an empty tree (`CheckBuildAfterReset`)
Since 0.2.0-dev.33.2. `CheckBuild(player, build)` plans on top of the tree the player has now, so a build that leaves out
a node the player has stops at `NeedsReset`, before the links and the points are looked at. A respec or loadout mod that
wants to know whether the build is valid *after* a reset (to say so before it charges the Flame Altar's price, or lets
the player pick it) calls `CheckBuildAfterReset` instead. No `GameTree.Simulate` (KILNX001, 256 steps at most) is needed.
(A name of its own, not a third `CheckBuild` argument: a new `CheckBuild` overload would break code that takes
`Progression.CheckBuild` as a method group.)

```csharp
// tick thread, server side: is this saved build valid for a player who has reset? Then, and only then, reset and restore.
var check = Progression.CheckBuildAfterReset(player, saved.Select(n => new SkillBuildNode(n.Id, n.Level)).ToList());
if (!check.Ok) return Say(check.Reason);       // "... is not linked to a root through the rest of the build", "the build needs 40 skill points; ..."
// ... charge the reset (SkillRespec.Price), then Progression.Respec(player) or the Flame Altar, then:
foreach (var node in check.Order)               // the Unlock order for the EMPTY tree, so run it only after the reset
{
    var r = await Progression.Unlock(player, node);
    if (!r.Ok) return Say($"stopped: {r.Reason}");
}
```

- **What is assumed:** every point refunded and every node but the roots locked. The player's total points
  (`PointsHave`: level and knowledge points, spent or not) are the budget; `PointsNeeded` is what the whole `Order` costs,
  counted from 0 under the player's `PlayerRules.SkillCost` rule, exactly `Unlock`'s check step by step (free skills and a
  node of price 0 are not checked, as in the game).
- **The links are still the game's own:** kiln.progression runs the game's link check and node setter on a copy of the node
  list that starts empty (as `GameTree.Simulate` does), then the game's whole-tree check on the result. The player's own
  list is never written. Nothing is re-implemented in managed code, so a data pack's changed links and costs count.
- **Answers:** the same as `CheckBuild`'s, except `NeedsReset` (the reset is the assumption). A node the build
  lists that nothing in the build links to a root says `NotConnected`; a build that costs more than all the points says
  `NotEnoughPoints`; a Kiln shadow node the build raises says `ShadowNode`, also when the player has it now.
- **It does not reset anything.** `Order` is good for an empty tree: if the player still has nodes, an `Unlock` of a node
  they already have is refused, and a step may be unreachable. Reset first, check again if the tree may have changed in
  between, and run the order at once.
- A kiln-players.dll older than 0.2.0-dev.33.2 would answer for the tree as it is, so the call throws
  `KilnUnavailableException` naming `kiln.progression` instead. Native: `KilnSkillPlanResult.flags` (was reserved) with
  `KILN_PLAN_F_ASSUME_RESET`, which the plan hands back when it honoured it. Host tests:
  `native/services/players/tests/progression_refresh_runtime_test.cpp` (`plan_assume_reset_starts_from_an_empty_tree`),
  `managed/tests/Kiln.Players.Tests/ProgressionCheckBuildTests.cs`.

## C
```c
#include "kiln_progression.h"   /* native/services/players/ */
const KilnProgressionApi* pr = api->service((KilnStr){KILN_PROGRESSION_SERVICE, 16}, 1);
KilnProgression p = {sizeof p};
if (pr && pr->get(entity, &p) == KILN_OK) { /* p.level, p.experience, p.points_available ... */ }
KilnProgressionRequest rq = {sizeof rq, KILN_PROG_OP_ADD_EXPERIENCE, entity, 500};
rq.source = 3; rq.callback = &done; uint64_t id; pr->submit(owner, &rq, &id);   /* done(result) on the tick thread */
```
`result(id, &out)` polls instead of a callback (the last 64 are kept); `events(after, ...)` reads the event ring (1,024
since 0.2.0-dev.32.13; `KILN_PROG_EVENT_EXPERIENCE`: `old_value` = the amount, `new_value` = the source, `request` = the
quest's entry id for a quest reward (else 0), with `status.xp_gained`; `KILN_PROG_EVENT_EXPERIENCE_WITHHELD` (4): a quest
reward kiln.knowledge's experience guard kept back, the same fields, nothing paid).

## How it works
- **Reads** go through the game's own code: the attribute lookup (`AttrFind`) on the player's Level / Experience,
  `SkillPointsTotal` and `SkillPointsSpent`, the knowledge blocks the game's sum reads. `SkillPointsSpent` runs on the
  player's own `PlayerSkillsUi`, as in the game's own calls, so another mod's hook on it can tell whose points it counts.
  Kiln rebuilds the masks on a copy of its own only while that component is behind the unlock list: their `changeCount`
  differ, the game has not set the tree up yet, or a mod changed the list and left its count alone (the game keeps its old
  masks then; Kiln counts the list).
- **The regular sample asks the sums only after a change** (0.2.0-dev.33.28). Every 8 steps it compares what the answers
  depend on: the learned nodes and levels and the game's masks of them, the tree's nodes (a price another mod wrote in place
  too), the shadow nodes and cost records, the level, the points per level, the player's knowledge and the skill-point
  rewards. Equal: the last answer stands and no sum runs. Level and experience are read every time. A mod that adds points
  only in a hook on these sums changes nothing Kiln can compare, so each player is asked again at least every 320 steps
  (about 5 s at 60 steps a second), players in turn: in the snapshot and in `PlayerSkillsChangedEvent` such points can come up to
  that much later.
- **A read somebody asks for always asks the game**: `Progression.Get` on the tick thread, a request's result and a plan. A mod
  that changed something, also points from its own hook, reads the new value back in the same step, and the next sample tells it.
- When a world ends, kiln.log says how often the players were sampled and how often the game was asked, and on how many copies.
- **Changes** are queued and applied by Kiln's program `kiln_players_progression` (kiln.world; writes Experience,
  Level, UnlockedSkillNodes; with PlayerState; host only) for that player, after MarkWritten, so they replicate
  (`NetworkPlayerAttributes`, `NetworkLevel`) and go into the character like the game's own writes:
  - experience: granted += n, formulas re-run, `XPGainedEvent` (exactly the quest reward path);
  - level: level, experience 0, granted 0, needed = the table's value, formulas re-run;
  - nodes: the game's `SkillNodeSet`, then `changeCount + 1` so the game's `player_skilltree` re-derives the masks and
    `handle_skill_impacts` adds or removes the node effects;
  - points: `{knowledge id, Bool, 1}` + the player's context pushed into `KnowledgeTriggerQueue`, the queue the game's
    quest rewards and the client's knowledge input use.
- **Fail soft**: each part is a sigdb feature with runtime checks (singletons found, the tree's 243 nodes match the
  game's lookup, the level cap and table read). A missing part answers `unavailable`; with nothing working the service
  is not published. Every call into the game is guarded.

## Shadow nodes (kiln.skills)
Nodes past the game's caps live in kiln.skills' table, not in `UnlockedSkillNodes`. The service looks kiln.skills up at first use, and
every read and change goes through it: `SkillPointsSpent`, `SkillPoints` and `UnlockedNodes` count them (the sums run
under `shadow_scope`, so the shadow hooks know whose they are on a scratch copy too), Unlock and Lock act on the table through the game's NodeSet, a
lock is refused while another shadow node hangs on it, Respec clears the table. Without kiln.skills or its shadow hooks nothing changes.

**On a real client in tests: no `/level`, `/xp` or `/skillpoints`.** Real Steam achievements fire, even on LOCAL copies.

## Kiln.Admin
| Op | Args | Answer |
|---|---|---|
| `progression_status` | | what works, cap, points per level, counters |
| `players_progression` / `players_progression_get` | `entity?` | `{entity, name, progression{level, levelCap, experience, experienceNeeded, experiencePending, skillPoints, skillPointsTotal, skillPointsSpent, skillPointsFromLevel, skillPointsFromKnowledge, givableSkillPoints, unlockedNodes, atLevelCap, overBudget, ...}}`, all players without `entity` |
| `players_progression_set` | `entity`, any of `level`, `experience`, `skillPoints` (give), `respec: true` | `{steps: [result...], progression}` (applied in that order) |
| `give_xp` | `entity`, `amount`, `source?` (`Quest`, `Combat`, ...) | result `{ok, op, status, applied, steps, reason, before, after}` |
| `give_skill_points` | `entity`, `amount` | result |
| `skill_unlock` / `skill_lock` | `entity`, `node` (`"0x…"` or a number), `force?` | result |
| `skill_respec` | `entity` | result |
| `skill_nodes` | `entity` | `[{id, name, level, maxLevel, cost}]` |
| `skill_tree` | | `[{id, name, type, class, cost, maxLevel, x, y}]` (names: the ability item of active nodes, else type and class) |

Chat (permission level Admin, nodes `kiln-admin.command.<name>`): `/level <player> [level]`, `/xp <player> <amount>`,
`/skillpoints <player> [amount]`, `/skill <player> list | unlock <node> [force] | lock <node> [force] | respec`.
The launcher's admin Players page shows level, experience and skill points per player with Set level, Give XP, Give
points and Respec.

## Testing
```sh
export KILN_OUT=<build dir>
dotnet build mods/tests/progression-test -c Release -o $KILN_OUT/mods/progression-test --artifacts-path $KILN_OUT/dotnet
tools/deploy-server.sh ~/srv/enshrouded/labs/<lab> --policy any; tools/lab/lab.sh start <lab>
grep progression-test ~/srv/enshrouded/labs/<lab>/kiln/logs/kiln.log      # 45 PASS, 0 FAIL without a player
touch ~/srv/enshrouded/labs/<lab>/kiln/control/progression-test.live       # with a player in game: the live run
```
Without a player the mod checks the service, the program, the game's experience table against the balancing
resource, the tree against kiln.gamedata, the game's skill functions on a scratch tree, the attribute layout, the
knowledge list, refusals and argument checks. The live run (throwaway character only) adds experience, sets the level
and experience, unlocks and locks a node, gives one skill point, respecs and puts level, experience and nodes back
(the given skill-point knowledge stays). Leak check: `reload-test progression-test 3` (0 leaked contexts).

## In a vanilla client joined to a lab as Admin
All seen in the game's own UI (details in docs/re/progression.md section 6): the XP bar follows grants at once; a
Combat grant shows "Enemy slain XP +300"; a grant across a level shows "LEVEL UP!" with +2 skill points; set level,
given skill points, unlock / lock / respec show in the skill tree at once (attribute effects follow); an over-budget
tree shows Available 0; after leaving and rejoining, Kiln's writes (experience, the knowledge point, nodes) were still
in the character. Scripted live run: 59 PASS, 0 FAIL.

Still open: the label the client shows for `None` / `Quest` grants; whether the world grants an
`additional_skillpoint_*` flag again after Kiln gave it (it does not, by design of knowledge flags); the launcher's
Players-page row against a live server (typechecked, not clicked through).

## The Gate: playerState (since 0.2.0-dev.32)

kiln-players.dll is the binder of the Gate's `playerState[c:<character>]` (docs/kiln/modding/registries/playerState.md): level
and experience as kiln.progression requests, skill points read-only, nodes and knowledge as list fields (each mod's own
unlocks and grants are its layer, put back at its removal), Kiln's per-player rules, and the character's creature values as
aliases of creatureState (one stack). submit keeps its behaviour and tells the Gate once the game ran a request: SetLevel and
SetExperience are the caller's ONCE values, the other operations its noted actions. Keys: Kiln.Gate's `PlayerKeys.Of(PlayerRef)`; Kiln.Gate's statics are `CharacterState.<Field>` (Kiln.Players' `PlayerState` enum keeps its name).
The binder's answers carry only values that were read: a `level` or `experience` write the game made just before the
character left or the world closed is `APPLIED` with no value after it (never `CLAMPED` to a value nobody read), and an
action's receipt then leaves out what was not read (`addExperience` without `level` and `experience`).
