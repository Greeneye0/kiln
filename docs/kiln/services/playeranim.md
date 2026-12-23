# kiln.playeranim / PlayerAnimStates: mods' states in the player's animation graph

The player's animation graph is one game resource for every player, so two mods cannot each override it.
kiln.playeranim reads it once at boot, adds states from `assets/player-states.json` and `OnBoot` beside the game states
they name (`like`), and serves the result through kiln.assets before the game reads it, for the whole process. The
modder's guide is [modding/animations.md](../modding/animations.md), "Player states"; evidence:
[docs/re/models.md](../../re/models.md) 7.5.

| Layer | Where |
|---|---|
| C table | `native/core/abi/services/kiln_playeranim.h` (`kiln.playeranim` v1) |
| Native | `native/services/playeranim/` → `kiln/services/kiln-playeranim.dll`. `merge.cpp`, `states.cpp`, `blob.cpp`, `typedb.cpp` are portable; host tests `tests/run.sh` |
| Reference | `tools/animcook/anicook/playergraph.py`, `playerstates.py`: the same bytes for the same inputs (the host tests compare them) |
| Managed | `managed/services/Kiln.PlayerAnim/` → `kiln/host/Kiln.PlayerAnim.dll` (`PlayerAnimStates`) |
| Capability | `anim.player_states`, reported by the native service before the mods load and never pending, so a manifest's `features` may require it ([caps.md](caps.md)) |
| Needs | kiln.assets (`when_resources_ready`, resource reads and puts) and kiln.types (the game's type table); without either the merge is off |
| Join | `Kiln.Network`'s player-graph check ([sync.md](../sync.md), "Limits and open points") |
| Test | `mods/tests/player-anim-test/` (`run.py` drives a lab server through its scenarios); sample `mods/samples/PlayerStates/` |

## When
- `on_ready`: read `assets/player-states.json` and `kiln.mod.json` of every enabled mod folder. Open the window for
  C# state and pose declarations from `OnBoot` (`PlayerAnimStates.Define`, `DefinePose`); the merge closes it. The graph
  is `untouched` when no enabled mod declares a state.
- When the game's resource service comes up (kiln.assets' `when_resources_ready`, on the game's thread, before its
  first read): read the player's graph and the clips' facts through kiln.assets, the type layouts from the game's
  reflection table (kiln.types), merge, and put the result once, pinned for the process.
- A mod that takes part in `OnBoot` must commit before its files or declarations can enter that merge. Excluding it
  also removes its clip manifest from the checks. Mods without `OnBoot` can still supply files.
- Never again. A player graph put while a player's graph instance is live ends the game. A mod with player states that
  is unloaded or reloaded keeps its states and their clips until the next start; kiln.log says so.

## It fails closed
- A listed clip must be readable through kiln.assets at merge time. Its joint animation header must agree with
  the declared files, and kiln.assets must also serve any listed root motion and sequence resources.
- A wrong definition refuses that state, with its reason; the others load.
- A merge that cannot be proven on the installed game (the game's graph does not re-encode to its own bytes, a field the
  merge writes is gone, the merged graph fails its checks, kiln.assets refuses it) serves nothing: the game's graph
  stays, the state is `off`, and `anim.player_states` is unavailable. A state already refused for its own definition
  keeps that reason; only the remaining states become unavailable, with the service's reason.
- A mod's player states load only when its `kiln.mod.json` states `"side": "both"` and `"clients": "mod"`.
- The player's graph is reserved: no other put of its key goes through ([assets.md](assets.md), "Limits").

## C#
```csharp
string hash = PlayerAnimStates.GraphHash;                         // 16 hex digits; zeros for the game's own graph
PlayerAnimGraphState g = PlayerAnimStates.Graph;                  // Off, Waiting, Untouched, Merged
PlayerAnimStateInfo? s = PlayerAnimStates.Find("my-mod", "cinder-slash-1");   // status Live, Refused or Unavailable
IReadOnlyList<PlayerAnimGameState> game = PlayerAnimStates.FindGameStates("Attack_Sword_Shield_01");
```
The lookups work on any thread. `Available` says whether the service is here. Declare ordinary states in
`assets/player-states.json`, or in the mod's `OnBoot` with `Define` (below). A full-body pose can also be declared with
`DefinePose` from `OnBoot`.

## A state from OnBoot
`PlayerAnimStates.Define` takes the same definition as one entry of `assets/player-states.json`, in the defining mod's
own `OnBoot` (`"boot": true`; like the file, the mod needs `"side": "both"` and `"clients": "mod"`):

```csharp
public override void OnBoot(BootContext boot)
{
    var lunge = PlayerAnimStates.Define(new("lunge", "lunge", "SM_Main/Parry_FullBody") { BlendIn = 0.25f, Speed = 1.5f });
    if (lunge.Status == PlayerAnimStateStatus.Refused) Log.Warn($"player state {lunge.Name}: {lunge.Reason}");
}
```
- The file's reader checks it at once. A wrong definition answers `Refused` with the reader's reason and keeps nothing.
- Otherwise it answers `Pending` ("staged for this boot's graph merge"), never `Live`: the merge takes it with the files'
  states when the game's resources come up, if the mod's boot generation commits. `Find` after the merge says whether it
  is live or why it was refused (a neighbour the graph lacks, a clip the game does not serve, no room in the machine).
- A name is declared once per start: the same definition again is the same declaration, another is refused. A state of
  the same name in the mod's `player-states.json` wins (`playeranim: <mod>/<name>: OnBoot state shadowed by
  player-states.json`).
- Outside the mod's own open `OnBoot` (another mod's, after it returned, in `OnLoad` or a tick, or with `mods.boot`
  off) it answers `Refused` and nothing reaches the service. After the merge the service refuses it: the game reads the
  player's graph once per process.
- There is no count limit when staging; the graph's room (34 ways in per machine, nested machines for full-body
  machines) is the merge's, state by state, with the reason.

## kiln.log
```
playeranim: 3 state(s) of 1 mod(s) merged into the player's graph: 3 machine(s), 437260 -> 438620 bytes, 67 ms (types 4.7, clip facts 0.1, merge 62.4, put 0.1), hash b92020749983197c
playeranim: no player state could be merged (1 refused): the game's graph is untouched
playeranim: mod <id> was reloaded: its player states stay as they were at this start; a change to them applies from the next start
```
One warning line per refused state.

## The villager graph (since 0.2.0-dev.31.33)
In a start with villager combat bodies (`villagers.combat.body`) the service also merges the player's combat machines (and, since 0.2.0-dev.33.3, the tools' harvest swing) into the
villager graph `402df515` (villager combat), before the player merge and from the game's own two graphs, and serves it pinned.
Capability `anim.villager_states`; the table's appended `villager_state`, `villager_graph_hash`, `villager_enters`. The whole
story is [villager-moves.md](villager-moves.md).

## Files
- `kiln/config/playeranim.json`: `"enabled"` (default true; off turns off both merges), `"villager"` (default true: the villager
  graph's merge). `"testMissingField"` and `"testVillagerMissingField"` are lab switches.
- `kiln/data/playeranim/status.json`: the state, the hash, the capability row, every state with its status and reason,
  the machines touched, the bytes before and after, the times in milliseconds; `"villager"`: the villager graph's merge.

## Limits
- No hot reload, on purpose (above).
- A state whose clip is not served (the mod's clips not cooked on this machine) is refused. A dedicated server that has
  not cooked a mod's clips therefore merges fewer states than a client that has, the graph hashes differ, and the join
  check refuses that client: a mod with player states needs its cook on the server too.
- The boot authoring frame is the only window for declaring a pose in code. A mod reload leaves the served graph in place.
- The neighbours a state may be `like` are a fixed list (the modder's guide has it); anything else is refused by name.
- Cost: the merge takes 50 to 90 ms of a boot when a mod has states (lab, a loaded machine: mean 80 ms, worst 167 ms
  over ten boots), nothing when none has.

## Server actor animation

An animation sequence is declared in the mod's `OnBoot` and available once that boot generation has committed and
the game has loaded its resources. Set `"boot": true` and supply the state GUID from the actor's authored
animation as `rearState`. Its graph transitions determine the blend. Keep the returned lease with the actor.
Releasing it in the same callback can cancel the request before the next step runs.

```csharp
public override void OnBoot(BootContext boot)
{
    if (!ActorAnimations.DefineSequence(boot, "rear", rearState, TimeSpan.FromSeconds(1.6)))
        throw new InvalidOperationException("Could not declare the rear sequence");
}

// Call once on the server tick. The caller keeps the lease to inspect Status on later ticks.
private AnimationLease? Rear(EntityId horse)
{
    var request = ActorAnimations.Play(horse, "rear", priority: 10);
    if (!request.Ok) Log.Warn($"Rear refused: {request.Reason}");
    return request.Lease;
}
```

Since 1.0 `ActorAnimations.FindSequence(mod, name)` reads a declaration back: `ActorSequenceInfo {Mod, Name, State,
Duration, Served, Reason, DisplayName}`, the state and duration as `DefineSequence` took them, or null when the mod
declared no such sequence in this process (a refused declaration is not kept; a later declaration of the name that
differs from the first is refused, so the first answers). Kiln keeps what `DefineSequence` staged, the
first declaration of a name as kiln.playeranim does, for the whole process, past the mod's unload. `Served` is the
game's answer, as `Play` asks it: true when the running server world serves the sequence, false with `Play`'s refusal
words in `Reason` ("the animation sequence is absent from this boot generation": the boot generation did not commit
or the game could not take the sequence). It is read on the authoritative server tick while a server world runs;
elsewhere (a client, another thread, before the world runs, inside a world program) `Served` is null and `Reason` says
so. Any mod's sequence can be read, both sides, any thread.

Each actor has one action-sequence winner. Higher priority interrupts a lower request, and equal priority preserves
the first live request. Native actions have priority over playback requests. A sequence can complete or end when its
actor is replaced, dies, or takes a different native action. To stop early, call `ActorAnimations.Release(lease)`
on the server tick. Unloading the requesting mod releases its requests.

A creature on the ground stands still for as long as the sequence plays: the game gives it no walking speed until the clip ends
(measured with a horse at a 12 m/s gallop: a 0.67 s clip held it for 0.66 s). In the air it flies on. For a clip on a creature
that keeps moving, use a locomotion state instead (`OverrideLocomotionStates`, below): it shows the same clip and holds nothing.

The generated sequence contains a single animation event. Its release checks the actor's exact pending or active
sequence instance before touching the animation. Use gameplay APIs for ability, cost, and damage cancellation.

For gaits, `ActorAnimations.OverrideLocomotion(actor, idleState, movingState, priority)` owns the idle and moving
fields separately from action-sequence playback. Update the winning pair with `SetLocomotion`. A null field passes
through the game's value. Releasing a winning layer returns its fields to the next request or to the engine's values.
`OverrideLocomotionStates` and `SetLocomotionStates` take the named state IDs from `CreatureHandle.States`.
The game still chooses between idle and moving by speed. The runtime refuses the affected operation when its verified
layout, world identity, or program contract is absent.

For non-player actors, check `anim.nonplayer_identity` on the server tick before requesting playback or gait
overrides. The engine's generation field holds a parent ID. To distinguish successive actors with the same ID,
`kiln.playeranim` uses the `world.entity_incarnation` ledger. It covers the hosted server world on client build
27234833 and dedicated server builds 27054986 and 27235125. A joining client has no server world. Kiln refuses
writes, including cleanup, if it loses coverage or cannot confirm the actor's identity. Player poses use the
login incarnation from the server's player records.


Since 0.2.0-dev.33.28 `ActorAnimations` also sets and reads the numbers a creature's animation graph blends by
(`HoldGraphInput`, `SetGraphInput`, `GraphInputOf`, `GraphStateOf`; capability `creatures.animation`):
[a creature's numbers from C#](../modding/animations.md#a-creatures-numbers-from-c).
`ActorAnimations.Restart` begins the look a creature shows again from its first picture
([the same look again](../modding/animations.md#the-same-look-again)).
On a game client, `ShowGraphInput`, `HideGraphInput` and `ScreenGraphOf` give a number to this screen's copy of a
creature's graph only, and read what it is doing ([what this screen shows](../modding/animations.md#what-this-screen-shows)).

## Looping player poses

A player pose plays an authored clip for as long as the owning request remains active. The clip uses the player
skeleton and must be in place. The server and each joining client need the mod and the same boot graph.

```csharp
public override void OnBoot(BootContext boot)
{
    var state = PlayerAnimStates.DefinePose(boot, "saddle", "mounted-loop", blendIn: 0.2f);
    if (state.Status == PlayerAnimStateStatus.Refused)
        throw new InvalidOperationException(state.Reason);
}

// Call once for each active ride on the server tick. Store the result with that ride.
private AnimationLease? OnSeated(EntityId rider)
{
    var pose = PlayerAnimStates.RequestPose(rider, "saddle", priority: 10);
    if (!pose.Ok) Log.Warn($"Pose refused: {pose.Reason}");
    return pose.Lease;
}

// Call on the server tick when that ride ends.
private void OnDismount(AnimationLease? lease)
{
    if (lease != null) ActorAnimations.Release(lease);
}
```

Set `"boot": true`, `"side": "both"`, and `"clients": "mod"` in the manifest. A file definition may instead set
`"kind": "pose"` and name a plain full-body neighbour in `SM_Main`, for example `Parry_FullBody`. The graph loops the clip and refuses an explicit
`"loop": false`. Inspect the boot result with `PlayerAnimStates.Find(mod, name)`. A missing or refused state gives that reason on the pose request.
The graph signature used at join includes only poses with a served animation sequence.

A native hit, an emote or aiming can interrupt the pose. It resumes after the native action ends if the request is still live
and has the highest priority. Releasing during the interruption prevents re-entry. A pose does not change movement,
damage or boarding rules.

Since 0.2.0-dev.33.27 the cancel key does not stop a pose. It shares the right mouse button with aiming, and it used to stop the
pose without starting the aim. A pose ends for good when the mod releases its lease, or when the player dies or leaves. A player who
hangs on a wall can't let go with the cancel key while a pose plays, so release the pose when a player climbs.
