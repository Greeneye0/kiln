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
- There is no count limit when staging; the graph's room is the merge's, state by state, with the reason: 34 ways in per
  machine, nested machines for full-body machines (on two levels since 0.2.0-dev.33.31), and 255 state machines and saved
  poses in the whole graph ([animations.md](../modding/animations.md#player-states-states-of-your-own-in-the-players-graph)).

## kiln.log
```
playeranim: 3 state(s) of 1 mod(s) merged into the player's graph: 3 machine(s), 437260 -> 438620 bytes, 67 ms (types 4.7, clip facts 0.1, merge 62.4, put 0.1), hash b92020749983197c
playeranim: no player state could be merged (1 refused): the game's graph is untouched
playeranim: mod <id> was reloaded: its player states stay as they were at this start; a change to them applies from the next start
```
Refused states get warning lines: one for all those refused for one and the same thing (no room in a machine, clips that
are not served), with how many, of which mods and the first few names; any other state has its own line with its reason.
Each state's own reason is in `status.json` and in what a mod reads about its states.
```
playeranim: 269 player states refused (mod alpha: 200, mod beta: 69; first alpha/a0, ...): machine SM_Main is full: .... Each has its own reason in kiln/data/playeranim/status.json
```

## The villager graph (since 0.2.0-dev.31.33)
In a start with villager combat bodies (`villagers.combat.body`), or with a mod's states for villagers (`"villagers": true`,
since 0.2.0-dev.33.33), the service also merges the player's combat machines (and, since 0.2.0-dev.33.3, the tools' harvest swing)
into the villager graph `402df515`, then the mods' villager states into that, before the player merge and from the served graphs,
and serves it pinned. Capability `anim.villager_states`; the table's appended `villager_state`, `villager_graph_hash`,
`villager_enters`, and since 0.2.0-dev.33.33 `graph_info` and `graph_enters` (any graph resource), with each state's
`villagers`, `villager_status` and `villager_reason`. The whole story is [villager-moves.md](villager-moves.md).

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
- Every state costs memory in each player's body. Since 1.0 the service tells `kiln.bodies` how many states a mod brings (a
  villager merge and `kiln.assets`' animation graphs too), and Kiln then adds room when the game's own is full:
  [Room for animated bodies](../modding/animations.md#room-for-animated-bodies-since-10). C#: `AnimatedBodies`.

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

Since mod API 0.2.80 (0.2.0-dev.33.37) `ActorAnimations.FindSequence(mod, name)` reads a declaration back: `ActorSequenceInfo {Mod, Name, State,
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
the first live request. Native actions have priority over playback requests. A request waits for them, also when the game begins one in the very step in which yours was to start. A sequence can complete or end when its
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
Since mod API 0.2.80 (0.2.0-dev.33.37) `TimeOf` (server) and `ScreenTimeOf` (client) say how far into its clip a creature is, from 0 to 1
([where in its clip a creature is](../modding/animations.md#where-in-its-clip-a-creature-is)).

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
`"kind": "pose"` and name a plain full-body neighbour in `SM_Main`, for example `Parry_FullBody`. The graph loops the clip; a
pose can also [play once](#a-pose-that-plays-once). Inspect the boot result with `PlayerAnimStates.Find(mod, name)`. A missing or refused state gives that reason on the pose request.
The graph signature used at join includes only poses with a served animation sequence.

A native hit, an emote or aiming can interrupt the pose. It resumes after the native action ends if the request is still live
and has the highest priority. Releasing during the interruption prevents re-entry. A pose does not change movement,
damage or boarding rules.

Since 0.2.0-dev.33.27 the cancel key does not stop a pose. It shares the right mouse button with aiming, and it used to stop the
pose without starting the aim. A pose ends for good when the mod releases its lease, or when the player dies or leaves. A player who
hangs on a wall can't let go with the cancel key while a pose plays, so release the pose when a player climbs.

## A pose that follows numbers

Since 0.2.0-dev.33.28 a pose can mix several clips by numbers that your mod sets while the pose runs: a rider who sways with
a bucking horse, somebody who leans into a turn. The pose goes on, nothing begins again, and every player sees it. The blend
is written as in a [creature's graph](../modding/animations.md#graph): an input, and a clip at each of its values. A value can
have a blend of its own on a second input.

```csharp
public sealed class Rodeo : Mod
{
    private readonly Dictionary<EntityId, AnimationLease> _riders = new();

    public override void OnBoot(BootContext boot)
    {
        var sway = PlayerAnimStates.DefinePlayerPose(boot, new PlayerAnimPose("sway")
        {
            BlendIn = 0.2f,
            Blend = new PlayerAnimBlend
            {
                Input = "side",
                Clips = { ["-1"] = "lean-left", ["1"] = "lean-right" },
                Nested =
                {
                    ["0"] = new PlayerAnimBlend
                    {
                        Input = "ahead",
                        Clips = { ["-1"] = "lean-back", ["0"] = "sit", ["1"] = "lean-ahead" },
                    },
                },
            },
        });
        if (sway.Status == PlayerAnimStateStatus.Refused) throw new InvalidOperationException(sway.Reason);
    }

    // On the server tick: the horse begins to buck.
    public void Begin(EntityId rider)
    {
        var pose = PlayerAnimStates.RequestPose(rider, "sway", priority: 20);
        if (pose.Lease is { } lease) _riders[rider] = lease;
        else Log.Warn($"Pose refused: {pose.Reason}");
    }

    // On the server tick, every step if you like: side and ahead from -1 to 1.
    public void Sway(EntityId rider, float side, float ahead)
    {
        if (!_riders.TryGetValue(rider, out var pose)) return;
        PlayerAnimStates.SetPoseInput(pose, "side", side);
        PlayerAnimStates.SetPoseInput(pose, "ahead", ahead);
    }

    public void End(EntityId rider)
    {
        if (_riders.Remove(rider, out var pose)) ActorAnimations.Release(pose);
    }
}
```

The mod has `"boot": true` in its `kiln.mod.json`. The same blend in `assets/player-states.json`:

```json
{ "format": 1, "states": {
  "sway": { "kind": "pose", "like": "SM_Main/Parry_FullBody", "blendIn": 0.2,
    "blend": { "input": "side", "clips": {
      "-1": "lean-left",
      "0": { "blend": { "input": "ahead", "clips": { "-1": "lean-back", "0": "sit", "1": "lean-ahead" } } },
      "1": "lean-right" } } } } }
```

- An input is a name of your mod's own, two in one pose at most, or a number the game fills (`leanYaw`, `lookPitch`,
  `groundSpeed`, ...), which you don't set. `PoseInputOf(lease, input)` reads back what you set.
- An input starts at 0. Set it right after `RequestPose`, and the pose begins with it. It keeps its value while a hit or an
  emote interrupts the pose, and ends with the pose.
- Clips of one blend play at one pace, so make them equally long. Beyond the outermost values the outermost clip stays.
- `smoothing` (0.2 without it) is the engine's: a jump from -1 to 1 becomes a quick move. `-1` turns it off.
  `circular` (false without it; a creature's graph has true) is for directions, where -180 is 180.

**Who sees what.** The numbers travel in the game's own data.

| Player | Sees |
|---|---|
| Everybody near, with the mod | the pose with its numbers, a new value with each snapshot of the server's |
| The player in the pose | the same, on their own screen, one trip to the server later |
| A client whose Kiln could not make room for the numbers (kiln.log there says so) | the pose with its numbers all the same; the game's own log gets a line about animation inputs in each step |
| A client with other states in the graph, or an older Kiln | nothing: it can't join, as before |

So use it for what the server decides, such as a horse that bucks. It is not for a lean by the player's own keys on a distant
server: that would follow the keys one round trip late.

`Capabilities.Get("anim.pose_numbers")` says whether this game build takes the numbers. Where it doesn't, the pose plays with
each at 0, and `SetPoseInput` returns false. The game goes first: a sequence of its own keeps the places it needs, and yours
come back after it. If another mod's state makes the player's graph read one of the numbers whose places Kiln uses for this
(`targetLookYaw`, `ledgeHeight`, `hitDirection`), kiln.log says at boot that a pose with two numbers may miss one of them.

## A pose that plays once

Since 0.2.0-dev.33.28 a pose can play its clip once and stay at the last frame until your mod releases it: a rider who is
thrown off and stays down.

```csharp
public sealed class Thrown : Mod
{
    private readonly Dictionary<EntityId, AnimationLease> _down = new();

    public override void OnBoot(BootContext boot)
    {
        var fall = PlayerAnimStates.DefinePlayerPose(boot, new PlayerAnimPose("fall") { Clip = "thrown-off", Loop = false });
        if (fall.Status == PlayerAnimStateStatus.Refused) throw new InvalidOperationException(fall.Reason);
    }

    // On the server tick: the rider falls, and lies there with the clip's last frame.
    public void ThrowOff(EntityId rider)
    {
        if (PlayerAnimStates.RequestPose(rider, "fall", priority: 30).Lease is { } lease) _down[rider] = lease;
    }

    // On the server tick: the game's own states blend in again.
    public void GetUp(EntityId rider)
    {
        if (_down.Remove(rider, out var lease)) ActorAnimations.Release(lease);
    }
}
```

In `assets/player-states.json`: `"fall": { "clip": "thrown-off", "kind": "pose", "like": "SM_Main/Parry_FullBody", "loop": false }`.

- The pose carries the moment it began, on the server's clock, and every screen shows the clip where it is by then. A
  message that comes late or twice, a hit in between, or a player who walks up a minute later never shows the fall a second
  time. A new request plays it anew.
- Its lease stays `Playing` while the last frame is held. When it ends, the clip keeps its place for half a second: let what comes next blend in within that, in a longer fade the clip jumps to its first picture. The same goes for a creature's `timed` state.
- `Timed = true` (`"timed": true`) gives a looping pose the same clock, so that everybody sees two dancers in the same step.
  Without it each screen begins the clip when it first sees the pose, as before.
- In the file, a timed clip plays at its cooked speed. To change that, [choose a part in code](#playing-part-of-a-clip).
  A whole clip can be a [blend](#a-pose-that-follows-numbers) too, with its
  two inputs.
- The place in the clip is exact to a millisecond, however long the server has been up, and a client moves the clip with each of
  its pictures. (The game's own node for this rounds the server's clock: it would move a pose in steps of 31 ms after four days
  and of half a second after three months.) Only a loop that itself plays on for more than a day and a half moves in steps of
  8 ms: start it again now and then, or `SetStart` it on by some whole lengths of its clip.
- `RequestPoseFrom(player, name, start)` begins it elsewhere: `AnimationStart.Ago(TimeSpan.FromSeconds(2))` is two seconds in,
  `AnimationStart.In(TimeSpan.FromSeconds(0.15))` begins in a moment, with the clip's first picture until then.
  `ActorAnimations.SetStart(lease, start)` moves a pose that plays, on, back, or once more from the start
  (`AnimationStart.Now`), and `ActorAnimations.StartOf(lease)` reads it back.
- Every screen hears of a pose a little late and joins in there: a clip that begins at once can lose its first pictures on
  the way. For a beginning that all should see, start it `In` 0.1 to 0.2 seconds.
- Where Kiln finds at boot that it cannot count this time on a machine, kiln.log says so and the clip plays by itself there, from
  the moment the pose comes. Where `anim.pose_numbers` turns unavailable later, such a pose stands at its first frame.

## A pose that keeps the step

With `Sync = true` (`"sync": true`), since 0.2.0-dev.33.31, a pose takes over the place in the stride: it begins as far
through its clip as the pose before it was through its own, instead of at its first picture. **It has no fade unless you
give it one with `BlendIn`,** because while two poses are being faded neither moves on: the legs stand still that long.
Kiln says so in kiln.log for one over 0.1 s, which is six pictures at 60 a second. For gaits that change while the body
keeps running, put them into one pose and blend them by a number
([a pose that follows numbers](#a-pose-that-follows-numbers)): that has no fade to stand still in.

What it is good for is the same steps with other arms: walking with the hands free and walking with a load.

```csharp
public sealed class Riding : Mod
{
    public override void OnBoot(BootContext boot)
    {
        var walk = PlayerAnimStates.DefinePlayerPose(boot, new PlayerAnimPose("walk") { Clip = "walk", Sync = true });
        var carry = PlayerAnimStates.DefinePlayerPose(boot, new PlayerAnimPose("carry") { Clip = "walk-carrying", Sync = true });
        if (walk.Status == PlayerAnimStateStatus.Refused || carry.Status == PlayerAnimStateStatus.Refused)
            throw new InvalidOperationException(walk.Reason ?? carry.Reason);
    }
}
```

The mod has `"boot": true` in its `kiln.mod.json`. The same in `assets/player-states.json`:

```json
{ "format": 1, "states": {
  "walk": { "kind": "pose", "like": "SM_Main/Parry_FullBody", "clip": "walk", "sync": true },
  "carry": { "kind": "pose", "like": "SM_Main/Parry_FullBody", "clip": "walk-carrying", "sync": true } } }
```

- Only the pose that begins says whether it keeps the step. The one before it needs nothing, and can be any state: your own
  pose, another mod's, or a state of the game's. So a pose with `sync` that follows a hit, a roll or a pose that played once
  begins wherever that one was: anywhere in its clip.
- Request the new pose and release the old one in the same server step. Release the old one earlier, and the player falls
  back into the game's own stance for a moment, and the new pose takes over the place in that one.
- A gait that should sometimes start at its first picture and sometimes keep the step goes in twice, under two names with
  the same clip: one with `sync` and one without. Request the one you mean.
- It goes by shares of the length, not seconds, so the clips may differ in length. Cut them so that the same foot lands at
  the same share. A blend has one share for all its clips: with its number on one of them, that clip's share; between two,
  the share of their mixed length. The pose that begins goes on at it by its own length.
- With seven or more states of all mods together in `SM_Main`, Kiln puts them into sub-machines, up to 34 each, and the poses
  with `sync` into ones of their own. A change into such a sub-machine from outside takes the shortest `BlendIn` of the poses
  in it, of other mods too: yours can fade for less time than you said there, never for more. A pose without `sync` keeps the
  rule it had ([limits](../modding/animations.md#limits)).
- Only for a clip that repeats at each screen's own time: with `timed` or `"loop": false` the pose is refused, because the
  server's clock already says where in its clip it is. A blend keeps the step too.
- `PlayerAnimStates.Find(mod, name)` says `Sync` for a pose that has it.
- A mod that uses it asks for `"dependencies": { "kiln": ">=0.2.0-dev.33.31" }` in its `kiln.mod.json`: an older Kiln
  refuses a pose with a key it does not know.

## Two bodies from one moment

Since 0.2.0-dev.33.28 a creature's sequence can begin at a moment of the server's clock, as a pose can. Give both the same
`AnimationStart`, and every screen draws them from the same moment: the horse kicks out, and in the same picture its rider
leaves the saddle.

In the creature's animations the state is `timed` (`"states": { "buck": { "clip": "Buck", "timed": true } }`, in C#
`new Clip("Buck") { Timed = true }`), and its sequence is declared with `DefineTimedSequence`. The mod has `"boot": true`.

```csharp
public sealed class Bucking : Mod
{
    public override void OnBoot(BootContext boot)
    {
        var buck = BlockIds.Derive(boot.ModId, "state", "buck");
        if (!ActorAnimations.DefineTimedSequence(boot, "buck", buck, TimeSpan.FromSeconds(1.8)))
            throw new InvalidOperationException("Could not declare the buck");
        var fall = PlayerAnimStates.DefinePlayerPose(boot, new PlayerAnimPose("fall") { Clip = "thrown-off", Loop = false });
        if (fall.Status == PlayerAnimStateStatus.Refused) throw new InvalidOperationException(fall.Reason);
    }

    // On the server tick: both begin 0.15 seconds from now.
    public void Throw(EntityId horse, EntityId rider)
    {
        var start = AnimationStart.In(TimeSpan.FromSeconds(0.15));
        var buck = ActorAnimations.PlayFrom(horse, "buck", start, priority: 30);
        var fall = PlayerAnimStates.RequestPoseFrom(rider, "fall", start, priority: 30);
        if (!buck.Ok || !fall.Ok) Log.Warn($"Throw refused: {buck.Reason ?? fall.Reason}");
    }
}
```

- What is the same is the place in both clips, on each screen by itself. Two screens show it as far apart as their pictures
  of the server's world are, as with everything else.
- The 0.15 seconds are for the way: until the start both show the first picture of their clip, so nobody misses it. Without
  them (`AnimationStart.Now`) both are still at the same place, once a screen has heard of them.
- The rider's own screen hears of the pose from the server too, like all others.
- The sequence's duration counts from the step in which the creature takes it up. Make it longer than the clip by the wait, and by as
  much as the creature should stay at its last picture (a clip that doesn't loop).
- `ActorAnimations.SetStart` and `StartOf` work on the creature's lease as on the pose's.
- A `timed` state is one clip, without `speed`, `then`, a blend or root motion, and only such a sequence plays it. Shown another
  way (`OverrideLocomotionStates`), it has no start and stands at the first picture of its clip. It needs one of the four places a creature's
  graph has for inputs of its own, two of them when the graph has more than one timed state; the cook counts them.
- `Capabilities.Get("anim.pose_numbers")` covers this too. The game's action goes first, as with every sequence: a horse that
  staggers from a hit bucks after that, from the place in the clip where it is by then.

## Playing part of a clip

Since mod API 0.2.80 (0.2.0-dev.33.37), a pose can use the middle second of a three-second clip at half speed. It takes two seconds to get
there and holds the picture at second 2 until you release the pose. Use the existing clip without cooking a copy.

```csharp
public sealed class Middle : Mod
{
    public override void OnBoot(BootContext boot)
    {
        var pose = new PlayerAnimPose("middle")
        {
            Clip = "three-seconds", From = 1, To = 2, Speed = 0.5f, Loop = false,
        };
        var result = PlayerAnimStates.DefinePlayerPose(boot, pose);
        if (result.Status == PlayerAnimStateStatus.Refused) throw new InvalidOperationException(result.Reason);
    }
}
```

Request `"middle"` with `PlayerAnimStates.RequestPose` as usual. With `Loop = true` it returns to second 1 at
the two-second mark. A part always uses the server clock, even for a loop. `AnimationStart.Ago` and `SetStart`
count real time since the pose began. One second in, this pose is at clip second 1.5. Before a future start it holds
`From`. `ActorAnimations.TimeOf` and `ScreenTimeOf` read the position and length of the original clip.

- `From` defaults to zero, `To` to the end and `Speed` to one clip second per second. To run backwards give a higher
  `From` than `To`. The game stops at zero or negative speed, so Kiln refuses those values. It also refuses equal or
  negative seconds. Nonfinite numbers throw at the call. A second beyond the clip draws a warning and uses the end.
- Choose a single clip. A blend mixes clips of different lengths. `Sync` takes its position from the preceding stride.
  Kiln refuses either with a part. A whole untimed loop can still use `Sync` and change its speed.
- Choose the part in `OnBoot`. Each state has just one clock. For a different part declare a second pose using the
  same clip. `PlayerAnimStates.Find(mod, name)` gives the local `From`, fitted `To`, `Speed`, `Loop` and `Timed`.
- For a creature's existing timed state use `ActorAnimations.DefineSequencePart(boot, name, state, duration, part)`.
  Give `new AnimationClipPart(clipGuid, 1, 2, 0.5f)` with the GUID of that state's clip. Without
  the last second (`new AnimationClipPart(clipGuid, 1)`) it goes to the end of the clip and holds the last picture, also when
  the state's own clip repeats. `Loop` is the part's own; `ActorAnimationTime.Loops` keeps saying what the state's clip does.
  The sequence still ends after `duration`. All timed sequences for this state must agree on the part.
  When the state is a timed pose of your own that villagers share, the pose plays this part too, unless it chose one itself.
  `ActorAnimations.FindSequence(mod, name)?.Part` reads back the request.
- Every screen needs the same definition. Only the usual start time travels. Check `Network.PeerOf(player)?.KilnVersion`
  for another player. Before 33.37 that clock still plays the whole clip. A newer screen applies its own definition even
  with an older server. The usual graph compatibility checks still apply. Without the clock the same fallback as for
  any timed pose applies. Nobody has seen the loop seam, reverse playback or a held part in a game yet.

### A piece of a clip without a state of its own

The game has room for a limited number of player states. To show many short pieces of one long clip, declare a single pose for
the whole clip, with `Loop = false` or `Timed = true`, begin it that far in and let it go when the piece is over. This
plays seconds 4.13 to 4.73:

```csharp
public sealed class Pieces : Mod
{
    public override void OnBoot(BootContext boot)
    {
        var all = PlayerAnimStates.DefinePlayerPose(boot, new PlayerAnimPose("all-moves") { Clip = "long-clip", Loop = false, BlendIn = 0.1f });
        if (all.Status == PlayerAnimStateStatus.Refused) Log.Warn($"No pieces: {all.Reason}");
    }

    public async Task Wave(EntityId player)   // server tick thread
    {
        var request = PlayerAnimStates.RequestPoseFrom(player, "all-moves", AnimationStart.Ago(TimeSpan.FromSeconds(4.13)));
        if (request.Lease is not { } lease) return;
        await Task.Delay(TimeSpan.FromSeconds(0.6));
        ActorAnimations.Release(lease);
    }
}
```

`Ago` fixes a moment on the server's clock. The server, the player's own prediction and every other screen work out the same
second of the clip from it, with or without a blend. What to know when you cut the clip:

- **The end is not a picture.** After `Release` the pose fades out, and for that time the clip goes on past the end of the
  piece, up to half a second. The end also reaches each screen as late as the beginning did. Leave quiet pictures after a
  piece, or use `To` in a pose of its own, which holds the last picture.
- **The beginning can lose a tenth or two** on other screens, as with any pose, because the clock starts at the call. Take the
  start a little earlier: `Ago(3.98 s)` for a piece at 4.13 with 0.15 seconds to spare.
- **One state has one clock.** A new piece of the same pose while the last one plays or fades jumps, because the fading
  picture gets the new time too. For pieces that blend into each other declare the pose twice and take turns.
