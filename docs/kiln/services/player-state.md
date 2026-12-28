# Player state and actions

What a player is doing right now, and an event for anything that changes. Part of Kiln.Players.

| Layer | File |
|---|---|
| Managed | `managed/services/Kiln.Players/PlayerStates.cs`, `PlayerStateEvents.cs`, `PlayerStateIds.g.cs` (generated) |
| Native | `native/services/players/playerstate.cpp`, `native/core/abi/services/kiln_playerstate.h` (in the SDK at `native/include/services/kiln_playerstate.h`), service `kiln.playerstate` in `kiln-players.dll` |
| Symbols | `sigdb/symbols/server.d/players.json` (features `players.reflection`, `players.action_cancel`, `players.sequence_names`) |
| Test mod | `mods/tests/playerstate-test` |
| Evidence | `docs/re/player-state.md` |
| Every state | [../modding/player-states.md](../modding/player-states.md) |
| Generator | `tools/typegen/playerstates.py` |

## Reading
```csharp
foreach (var p in Players.All)
{
    if (p.IsGliding) Log.Info($"{p.Name} is gliding");
    if (p.Is(PlayerStateId.Soaked)) Log.Info($"{p.Name} is soaked");
    Log.Info($"{p.Name}: {p.Health}/{p.HealthMax}, holding {p.HeldItem}");
}
```

| Member | What |
|---|---|
| `player.Is(state)` | true or false. False too when it cannot be read |
| `player.Check(state)` | true, false, or null when it cannot be read here |
| `player.IsGliding`, `IsAirborne`, `IsGrounded`, `IsJumping`, `IsFalling`, `IsSwimming`, `IsDiving`, `IsUnderwater`, `IsClimbing`, `IsSprinting`, `IsCrouching`, `IsGrappling`, `IsBlocking`, `IsDodging`, `IsAttacking`, `IsCasting`, `IsUsingItem`, `IsSitting`, `IsSleeping`, `IsDead`, `IsInBase`, `IsInShroud`, `IsInCombat` | shortcuts for `Is` |
| `player.EnemiesNearby`, `player.EnemiesNear(reach)`, `PlayerStates.EnemiesNear(entity, reach)` (since 1.0) | whether an enemy is within 20 m, asleep or awake, and which ones (`NearbyEnemy`: `Entity`, `Position`, `Distance`); null when unknown. A look through the world: not every frame. Which of this, `HasAggro` and `InCombat` to take: [player-states.md](../modding/player-states.md#in-a-fight-noticed-or-only-near) |
| `player.Snapshot()` | one read of everything: `Is`, `Check`, `Active`, `Action`, `RawValue(source)`, `Health`, `HealthMax`, `Stamina`, `Mana`, `BodyHeat`, `SpecialAbility`, `ShroudResistance` and `ShroudTimeLeft` (the timer the game shows), `Oxygen` and their maximums, `Level`, `Comfort`, `JumpCount`, `WaterDepth`, `CanSwim`, `CanDive` |
| `player.Health`, `HealthMax`, `Mana`, `ManaMax`, `Stamina`, `StaminaMax`, `ShroudTimeLeft` | null when unknown. Each is a full read: take a `Snapshot()` for several |
| `player.Equipment` | `[PlayerEquipSlot.Glider]`, `Held`, `HotbarIndex` |
| `player.HeldItem`, `player.Buffs`, `player.CurrentAction` | |
| `player.Aim`, `PlayerStates.AimOf(entity)` (dev.27) | where the player's camera is and where it looks (`PlayerAim`: `Origin`, `Direction`, `Rotation`, `Distance`, `FieldOfView`, `YawDegrees`, `PitchDegrees`, `At(metres)`); see "Aim" below |
| `PlayerStates.All` | every state the running game has, from its own reflection |
| `PlayerStates.NameOf(state)`, `InfoOf`, `Find(gameName)`, `Raw(source, n)`, `SourceOf` | the table |
| `PlayerStates.Read(entity)`, `Is`, `Check`, `BuffsOf`, `EquipmentOf`, `BuffsGivenBy(item)` | by entity id |
| `PlayerStates.ClientActions` | the commands a client can send, by the game's field names |
| `PlayerStates.Available`, `Status` | what works on this build |
| `player.Attributes()` (since 0.2.0-dev.32.37) | every row of the game's Attributes screen (`PlayerAttributeSheet`: the left panel, Basics, Damage, Protection), from `keen::ecs::NetworkPlayerAttributes`, with each number and its text as the screen shows it. Any side: on a joined client it is the only attribute data there is. [attributes.md](attributes.md#reading-the-attributes-screen-playerattributes) |
| `player.Attribute(GameAttributes.CritChance)` (since 0.2.0-dev.32.37) | any of the game's 307 attributes, effective value, through the game's registry. Server world only (null on a joined client). [attributes.md](attributes.md#reading-an-attribute-playerattribute) |

**Threads.** Live on the world's own thread: the tick thread on a server or host, the main thread on a joined client. That is where `OnTick` and event handlers run. From any other thread, `Read`, `Is` and `Check` give the copy from the last tick, and null the first time: an off-thread read starts the scan for a minute. `Equipment`, `Buffs` and item names are for the world's thread.

**Expanded buff slots (since 0.2.0-dev.33.38).** On a server or hosting game, `PlayerStates.BuffsOf` and `player.Buffs`
return both the game's physical `BuffContainer` rows (indices `0..15` for `Buff`) and Kiln's expanded bank rows
(indices `16..127`), up to 150 rows across all five slot groups, and `KilnPlayerSnapshot.buffs` counts both. When
expanded buff slots are off or the bank is empty, the list is unchanged. Use `Content.Buffs.GetSlotBudget` for window,
bank and saved counts ([gamedata.md](gamedata.md#player-buff-slots-since-020-dev3338)).

**Unknown is never a guess.** If a field or enum did not resolve on a build, `Check` is null and `Is` is false. kiln.log says what is missing: `playerstate: source 2: keen::ecs::DynamicLocomotion.state is not in the game's reflection on this build: its states read unknown`.

## Aim (dev.27)
```csharp
if (player.Aim is { } aim)
    Abilities.RunImpact("Explosion_Player_Spell_Fireball_1", aim.At(12));   // 12 m out along the view
```
`PlayerStates.AimOf(entity)` reads `PlayerInput.fromClient.camera` (`keen::ecs::ClientCamera`), the camera the player's
client sends with its input every step, through kiln.playerstate's `aim()` (appended to its table in dev.27; status
byte `aim`). The convention:
- **The ray starts at the camera.** Enshrouded's camera is third person: `Origin` is the camera, behind and above the
  character (about `Distance` metres, the boom setting), not the character's eyes. "What the player looks at" is the ray
  from `Origin` along `Direction`; a target between the camera and the character is in front of the ray's start.
- `Direction` is `Rotation` applied to (0, 0, 1), the game's forward axis; the game's own `QuatRotate` gives the same
  (lab). `YawDegrees` counts as `EntityTransform.YawDegrees` (0 = +Z, 90 = +X, 0..360), `PitchDegrees` is positive up.
- `Origin` is the camera's `WorldPosition` (32.32 fixed point), in world metres like every Kiln position.
- Server (dedicated or host): any player. A joined client: its own player only (the prediction world).
- Null: not a player, or no camera sent yet (a player entity starts with its camera at the world's origin, unrotated;
  `aim()` treats that, and a zero orientation, as "none").
- It is what the client sent for the step: as fresh as the player's input, and as trustworthy (a modified client can
  send any camera).
- Capability `players.aim`; off (older kiln-players.dll, no camera field in this build's reflection) throws
  `KilnUnavailableException`. World's thread.
- Lab (`mods/tests/playerstate-test`, a camera written into a spawned `1_Player`'s PlayerInput as a client's would be):
  `PlayerStates.AimOf reads the camera: origin (3841.8, 837.8, 1479.2) (wrote (3841.8, 837.8, 1479.2)), direction
  <0.9396926, -0.34202015, ...>`, `the game's QuatRotate(camera, (0,0,1)) gives the same direction`, `a player entity no
  client ever drove has no aim`. A real client's camera: guided check `players.aim`.

## Aim point (since 0.2.0-dev.32.37)
`Players.AimPoint(player, maxRange = 50)` is the point a player aims at, as a ground-target spell picks it: what the
camera's view ray meets first. It returns an `AimTarget` or null.

For placement, use **`Players.GroundAimPoint(player, maxRange = 50)`** (since dev.32.38, API 0.2.57). When the
player holds a ground-aimed spell, this returns the ring the server accepted, including the usual 2 m range
tolerance. A creature standing on or in front of the ring never moves the target. If the ring is absent,
rejected or out of range, the same voxel ray and downward check apply. No creatures or players are scanned.
`Entity` is always `EntityId.None`, and `EntityHit` and `EntityFeet` are null. A refused query, including a
ray too short to represent at game precision, returns null. A wall can still be a `Surface`. For teleports,
[check footing, clearance and sight](queries.md). For [zones](../modding/blocks.md#ground-placement-for-zones), use `At = PlaceAt.Aim` with `GroundAim = true`.

Use the regular `AimPoint` when a creature in the way should take priority.
```csharp
if (Capabilities.Is("players.aim") && Capabilities.Is("players.positions")
    && Capabilities.Is("queries.voxel_ray") && Capabilities.Is("queries.ground")
    && Players.AimPoint(player, 30) is { OnGround: true } aim)
    Log.Info($"{player} aims at {aim.Position}, {aim.Distance:F1} m away");   // e.g. Explosions.Explode(aim.Position, ...)
```
- **The ray.** It goes from the camera along `Direction` (see "Aim"), starting where it passes the player's chest
  (1.5 m above where they stand). A wall behind the player is never the point, and `maxRange` (more than 0, at most
  `Players.MaxAimRange` = 200) is counted from there.
- **The answer** (`AimTarget.Kind`):
  - `Surface`: the first voxel surface (terrain or a building) within the range;
  - `Ground`: the ray met nothing, so the point is the ground below the ray's end;
  - `Air`: there is no ground within 100 m below the end either, so the point is the ray's end;
  - `Reticle`: the ground ring of a ground-aimed spell in hand (Blocks' `cast.aim: "ground"`), as the player's game marks it;
  - `Entity` (since the aim-entities fix of 0.2.0-dev.32.37): the ray met a creature or another player before any surface.
    The point is where it met their body, or, while the player holds a ground-aimed spell, where they stand, so a ground
    spell lands on the creature, not on the ground behind it.
- **Creatures stop combat aim.** With `AimPoint`, `AimTarget.Entity` is who the aim is on (`EntityId.None` when no one), `EntityHit` where the
  ray met their body and `EntityFeet` where they stand (their origin: the feet, or a flying creature's body). A ground ring
  that lies behind a creature the view meets first gives way to that creature (`Entity`, at its feet); a ring on a creature
  stays the ring's point, `Kind = Reticle`, with `Entity` set. A body is a capsule on the creature's origin, sized from its
  template's movement collider (`MovementColliderConfig` width and height, times its scale; about a Vukah's, 1 m across and
  2 m tall, when the template cannot be read): the game's own hit shapes can be larger, so a ray that grazes a big
  creature's edge may pass it. Weak spots and limb zones (child entities) count as their creature's body; a dead
  creature does not stop the aim. A mount the
  player rides (the ray starts inside it) is never the aim. This costs no ray: one pass over the world's creatures (the
  entities with a `Faction`) a call, and at most 12 bodies looked at closely. `kiln.AimPoint`'s cache makes that pass
  five times a second and reads where the creatures near a view stand in every step it casts, so a creature that just
  appeared can take up to 0.2 s to stop a view there.
- `OnGround` is true for all but `Air`. `Distance` is metres from the chest, `From` is the chest, `Aim` is the camera,
  and `YawDegrees` is the heading from the player to the point. `DisplayName` says it in words ("Surface, 12.1 m away").
- **Null** means not known now. Either the entity is no player in game, its client sent no camera yet, or the ray
  was refused (`NotLoaded`, or the step's ray budget is spent). Ask again next step.
- **Trust.** The camera is the one the player's client sends every step. A modified client can send any camera, so
  the point can be one the player can't see, behind a wall from where they stand (the ray starts where the camera's line
  passes nearest the chest). Where that matters, check the way yourself:
  `Queries.VoxelLineOfSightBetween(aim.From, aim.Position)` ([queries.md](queries.md)). Blocks' `teleport` does that
  by default (`sight: true`); a dig, a zone or a spawn at the aim does not.
- **Limits.** Voxel rays see no props; creatures and players are found apart from them, as above (before the
  aim-entities fix, a player who aimed at a wolf got the ground behind it). The rays are the overworld's (realm 0): in a place apart from it, such as the Cinder Vault a new character starts in,
  they answer `NotLoaded` and the point is null (lab, 0.2.0-dev.32.37).
- **Lab** (`mods/tests/aim-effects-test`, server 27235125, a lab bot's camera written as a client's): the point is the
  first surface on the camera's own ray (an independent ray from the camera meets the same point), 12.1 m from the
  chest. With a 5 m reach, the ray met nothing and the point is the ground below its end. The
  call casts one ray, and a second when the first meets nothing. Both come from the step's shared budget of 64
  ([queries.md](queries.md#the-budget)).
- Server, tick thread. Capabilities `players.aim`, `players.positions`, `queries.voxel_ray` and `queries.ground`;
  `KilnUnavailableException` when one is off.
- Impact programs keep the combat behavior through the native `kiln.AimPoint`
  ([abilities.md](abilities.md#kilnaimpoint-since-020-dev3237)). Blocks place effects, zones and summons there with
  `at: "aim"` ([blocks.md](../modding/blocks.md)).

## Respawn point (since 0.2.0-dev.32.37)
`Players.RespawnPointOf(player)` says where a player respawns. It returns a `RespawnPoint` or null, and is meant for a
recall teleport: `Teleport.ToSpawnPoint(player, point.SpawnPoint)` lands on the spawn point's pads, as a respawn does.
Blocks have `teleport: { to: "respawn" }` ([blocks.md](../modding/blocks.md)).
- **Where it comes from.** The game keeps a character's respawn point in the player record as a scene id, next to the
  CharacterId: record + 0x70, the world's `KnownCharacter.lastRespawnPoint` ([docs/re/characters.md](../../re/characters.md),
  [players.md](../../re/players.md)). kiln.characters reads it every step (`KilnCharacterInfo.respawn`, since
  0.2.0-dev.32.37). The spawn point is the entity with the game's `PlayerSpawnPoint` whose `StoredSceneId` is that id.
- **Kinds** (`RespawnPoint.Kind`, the game's `PlayerSpawnType`): `StartLocation`, `SavePoint`, `Base` (a Flame
  Altar) and `NoRespawn`. `DisplayName` names the kind in words.
- **No respawn point of its own.** Scene id 0 means the player returns to the world's start location. Kiln picks the
  nearest start location, and `IsDefault` is true.
- `SceneId` is the record's id, `SpawnPoint` the entity, and `Position` where it stands.
- **Null** means not known: no player in game with that entity, the record was not read (an older kiln.characters, a
  build without the record offset), or the spawn point is not in the server world now and was never seen there.
- **A game update.** The record offset is Kiln's (not captured from the game's code by sigdb): after an update that
  moves it, the id read names no spawn point and the answer is null, so a recall does nothing rather than land
  somewhere wrong. An offset that reads 0 would answer the start location.
- **Cost.** One pass over the world's spawn points every 5 s at most (once a second for a scene id not seen yet). Spawn points seen once are remembered by scene
  id, so a far altar whose entity went away is still found.
- Server, tick thread.
- **Lab** (`mods/tests/aim-effects-test`, server 27235125, a new lab bot, 22 PASS):
  - a new character's record reads 0, so the answer is the start location: the world's one `StartLocation` among 417
    spawn points (415 save points, 1 no-respawn);
  - the bot was moved next to a save point, and the game set it as its respawn point (scene 0xf471947c). The record
    read it back, and `RespawnPointOf` named that save point;
  - a recall (`teleport: { to: "respawn" }`) from 40 m away landed on it.
  - A Flame Altar (a base's) is not lab-checked.

## Changing the jump type

Since 0.2.0-dev.32.2, `Players.OnJumpSelecting` changes the game's **candidate** jump type before the caller consumes it.
For example, keep a normal jump when the game selects `Mountain` on steep ground:

```csharp
public sealed class SteepGroundJump : Mod
{
    private IDisposable? _jump;

    public override void OnLoad()
    {
        if (!Capabilities.Is("players.jump_selection")) return;
        _jump = Players.OnJumpSelecting((ref JumpSelection jump) =>
        {
            if (jump.Chosen == JumpType.Mountain)
                jump.Chosen = JumpType.Default;
        });
    }

    public override void OnUnload() => _jump?.Dispose();
}
```

- `Entity` is the current entity. `World` is `JumpWorld.Server` or `JumpWorld.Prediction`; **a host runs both**.
- `Original` is the game's original choice. `Chosen` starts as that choice and carries each previous handler's accepted
  answer, in registration order. Only `Chosen` is writable. Values outside 0..19 throw `ArgumentOutOfRangeException`.
- `JumpType` uses stable Kiln ids: `Default = 1`, `Mountain = 14`. These are **not** `PlayerStateId` values.
  Since 0.2.0-dev.32.15, Kiln translates the game's incoming and outgoing bytes by the names in
  `keen::actor::JumpType`, once when registering a handler, not on the job thread. A missing, ambiguous or invalid
  name refuses only `players.jump_selection`, with the name in the reason; it never guesses the old number.
  The native v1 listener still requires its original candidate range; a reflected value outside that range is refused.
  The example replaces every selected `Mountain`, including the game's sliding-jump branches; it leaves `DoubleMountain` alone.
- This is **synchronous on the game's job thread**, not the next-Pre `PlayerJumpEvent`. Be fast, deterministic and
  replay-safe. Do not block, await, call tick-thread-only APIs or unconditionally spend items, send messages or update
  persistent counters: prediction can revisit the choice during replay.
- A throwing handler keeps the incoming choice; Kiln logs the exception once per mod and continues to the next handler.
  Dispose unlistens, and mod unload removes its subscriptions automatically. An already-running callback may finish.
- This changes a candidate, **not permission**. The game's result status, costs, validation and later fallback remain intact.
- The mod must be on **server AND clients**, with the same version and configuration (`"side": "both"`, normally
  `"clients": "mod"`). Kiln does not synchronize handler policy for you. A server-only change can disagree with client
  prediction; the exact visible correction behavior has not been measured.
- Capability `players.jump_selection` is true only when `kiln.jump status()` says its hook is installed and its
  reflected jump names are valid. `OnJumpSelecting` throws `NotSupportedException` with the reason when it is
  unavailable, never a silent no-op. The native hook's reason takes precedence over a missing reflected name.

The hook is `players/JumpTypeChosen`, in `sigdb/symbols/{server,client}.d/player-jump.json`; native ABI
`native/core/abi/services/kiln_jump.h`, managed API `managed/services/Kiln.Players/JumpSelection.cs`.
The signature and register contract are checked statically on both pinned builds, and the native/managed listener paths
are host-tested. Live hook execution and joined-client/hosted prediction behavior have not yet been verified in game.

## Holding player actions

A server mod can hold actions for an in-game player during a scripted interaction or crowd-control effect. Check
`player.GetActionHoldAvailability(actions)` before starting an interaction that requires a hold. The availability
result gives the supported subset and a refusal reason. `player.HoldActions(actions)` acquires the full set at
once and lets any already-running action finish (`PlayerActionHoldInProgress.LetFinish`). Since 1.0.0,
`player.HoldActionsWith(actions, options)` also lets a mod choose `PlayerActionHoldInProgress.Cut` to interrupt
an already-running action of the held kind. Call all three methods in server Pre or Post. Keep the handle with
that player's interaction across ticks. A `using` block around acquisition alone would release the hold before a
joined client could confirm it.

```csharp
// One instance per interaction. Call TryBegin once on the server tick.
private PlayerActionHold? hold;

private bool TryBegin(Player player)
{
    var required = PlayerActions.Movement | PlayerActions.Glider;
    if (hold != null || player.GetActionHoldAvailability(required).Available != required) return false;
    try
    {
        hold = player.HoldActions(required);
        return true;
    }
    catch (KilnUnavailableException e) { Log.Warn(e.Message); return false; }
    catch (InvalidOperationException e) { Log.Warn(e.Message); return false; }
}

// Check on subsequent server ticks, both before starting and while running.
private bool Ready() => hold?.IsInstalled == true;

private void Finish()
{
    hold?.Dispose();
    hold = null;
}
```

A successful `TryBegin` means you acquired the handle. Wait for `Ready()` before acting. Set a timeout for
confirmation and stop if installation is lost. Call `Finish()` on completion, cancellation and timeout.
Availability reserves no space. Acquisition can still fail if the player leaves, a gate closes or the server
reaches its hold limit. Leave the interaction inactive when `TryBegin` returns false.

Read back what a handle holds with `hold.Actions` and `hold.InProgress`.

### Supported actions

- **`Movement`** suppresses movement axes, jump and speed controls. Movement axes resume on release; a held Jump
  needs a fresh press after release.
- **`Glider`** suppresses deployment and the game's eligibility flag for its prompt. Acquiring a glider hold
  while already gliding leaves the active glide to the game's own rules. A held Glider input needs a fresh press
  after release.
- **`Dodge`** suppresses the stock dodge action before it starts or spends stamina. A held Dodge needs a fresh
  press after release.
- **`Building`** guards stock prop and blueprint placement, dismantling and undo before world changes or inventory
  updates. Placement and contextual dismantling share their controls with other player actions; Kiln suppresses
  those controls when the game has a building item or dismantle target. Building inputs held across release
  require a fresh press. Building is available only when all four native action rows are installed.
- **`Attack`** (since 1.0.0) stops melee swings, unarmed attacks, tool swings (a pickaxe too), bows and weapon
  special abilities.
- **`Cast`** (since 1.0.0) stops staff and wand casts.
- **`Block`** (since 1.0.0) stops blocking and parrying. The game uses the same input to aim with the right mouse
  button, so aiming a bow or a staff that way can stop too.
- **`UseItem`** (since 1.0.0) stops using consumables (food, potions, bandages), from the hotbar, quick use or the
  inventory.
- **`All`** (since 1.0.0) is all eight actions together.

Bows and staffs sit in the same equipment slot, and so do wands and thrown weapons. For these, Kiln goes by the last
bow, staff or wand the game handled for that player. Right after a weapon swap, one press can be counted as the
other kind. A hold on both `Attack` and `Cast` is not affected.

Raw input stays readable throughout, including the separate Jump and Glider inputs that Space can produce together.

### Actions already in progress (`LetFinish` vs `Cut`, since 1.0.0)

Pass `new PlayerActionHoldOptions { InProgress = PlayerActionHoldInProgress.Cut }` to `player.HoldActionsWith`:

```csharp
using var stun = player.HoldActionsWith(
    PlayerActions.All,
    new PlayerActionHoldOptions { InProgress = PlayerActionHoldInProgress.Cut });
```

- **`LetFinish`** (default, and what `HoldActions` always uses) blocks new actions of the held kind from starting
  while letting an action that was already running finish naturally.
- **`Cut`** also ends an action of a held kind that is already running: a swing, cast, block, dodge or item use is
  cancelled the way the game cancels one, a bow or staff that is drawn or charging is put away, and a glide ends
  (the player falls). Hit reactions (a stun's own stagger too), death, respawn, jumping, climbing, sitting and
  interactions are never cut.
- When multiple mods overlap on the same action bit, `Cut` wins for that bit as long as at least one active hold
  on that bit asks for `Cut`. Releasing that hold returns the bit to `LetFinish` if another hold still covers it.

### Overlap, lifecycle and client compatibility

Holds from different mods overlap. Releasing one handle, including repeated disposal, releases that handle only.
The hold also ends on mod unload, player departure or world stop. Rejoining always starts free.

- **`Movement`, `Glider`, `Dodge` and `Building`** need a ready action-hold channel and matching local gates on a
  joined player's game. Kiln sends the current aggregate to that player's client for prediction. Check
  `hold.IsInstalled` in server Pre or Post before starting an interaction that depends on them: it is immediately
  true on the host and in local lab simulations, and becomes true on a joined game once the client confirms the
  projection.
- **`Attack`, `Cast`, `Block` and `UseItem`** are enforced authoritatively on the server. On a 1.0 Kiln client
  (which advertises both the wider action mask and `"playerHoldsCut": "1"`), Kiln sends the full mask and cut mask
  over the hold channel so client prediction suppresses new swings, casts, blocks and item uses immediately without
  starting them on screen. On an older 33.x Kiln client or a vanilla client without Kiln, the server still enforces
  those holds, so no attack, cast, block or item use takes effect, though the client may briefly predict the start
  of a swing or cast before reconciling with the server. An older 33.x server talking to a 1.0 client continues to
  use the original four-action snapshot.
  A player whose game is still connecting is held by the server at once, and their own game gets the hold as soon as
  its Kiln is ready.

Static signatures for the 1.0 action gates are verified across pinned server and client builds (including
27410843 / 27410447) and host-tested with fakes; live in-game client/server execution has not yet been verified.

## Events
```csharp
public sealed class MyMod : Mod
{
    [Subscribe]
    private void OnEat(PlayerConsumeEvent e)
    {
        if (e.Item == GameItems.Food_T1_raw_mushroom_Mushroom_brown) DoX(e.Player);
        else DoY(e.Player);
    }

    [Subscribe]
    private void OnState(PlayerStateChangedEvent e)
    {
        if (e.State == PlayerStateId.Swimming && e.Entered) Log.Info($"{e.Player.Name} is in the water");
    }

    [Subscribe]
    private void OnAction(PlayerActionEvent e)
    {
        if (e.Trigger == PlayerStateId.ActionGlider && NoGlidingHere(e.Player)) e.Cancel();
    }
}
```

| Event | When | Cancel |
|---|---|---|
| `PlayerStateChangedEvent` | any state in the table entered or left: `State`, `Entered`, `Left`, `Name`, `Source`, `Snapshot` | no |
| `PlayerActionEvent` | anything the game runs as an action sequence starts: `Trigger`, `Input`, `Item`, `SequenceName`, `Action` | **yes**: see below |
| `PlayerConsumeEvent` : `PlayerActionEvent` | eating, drinking, a potion, a scroll: `Kind`, `Buffs`, `IsFood`, `IsDrink`. Before the item is used up | **yes**: item stays, no buff |
| `PlayerConsumedEvent` | the stack really went down: `Item`, `Kind`, `Buffs`, `Left` | no |
| `PlayerActionEndedEvent` | an action finished or was replaced: `Duration`, `Canceled` | no |
| `PlayerClientActionEvent` | a client sent a versioned command: `Name`, `Payload`, `Version`. Held one step, so the game has not run it yet | **yes** where `CanCancel`: it never runs |
| `PlayerJumpEvent` | `Type`, `Count`, `IsDoubleJump` | no |
| `PlayerGlideEvent` | `Started`, `Ended`, `Glider` (worn, it flies), `ShownGlider` (the one everybody sees, since 1.0: [worn or shown](visuals.md#worn-or-shown)), `Duration` | no: cancel `ActionGlider` |
| `PlayerEquipmentChangedEvent` | `Slot`, `Before`, `Now`, `Equipped`. Within 4 steps. Worn only: a cosmetic glider's slot tells with `ExtraEquipmentChangedEvent` | no |
| `PlayerHotbarChangedEvent` | `Before`, `Now`, `HeldBefore`, `Held`. Within 4 steps | no |
| `PlayerEnemiesNearbyEvent` (since 1.0) | the first enemy came within 20 m, or the last one is gone: `Nearby`, `Enemies`. Seen within about half a second | no |
| `PlayerSelectingAmmoEvent` (Kiln.Items, since 0.2.0-dev.33.23) | the player's game chose an arrow, a spell or bait: `Kind`, `Item` (the client's), `ItemName`, `Carried` (the server's count of it), `Previous`. Held one step, before the game equips it ([below](#choosing-ammunition-since-020-dev3323)) | **yes** where `CanCancel`: the slot keeps `Previous` |

All are posted in Pre of the step after the change, on the tick thread. A `PlayerActionEvent` handler also receives `PlayerConsumeEvent`s.

A use started by a mod with `Abilities.UseItem` (0.2.0-dev.30.3) runs the same path as a hand use (the lab's
`lab_use_item`, made public with its checks: [kiln.abilities, Using an item](abilities.md#using-an-item-since-020-dev303-mod-api-0213)),
so it raises `PlayerConsumeEvent` and `PlayerConsumedEvent` and a cancel stops it.

Use what exists for the rest: fall damage `EntityFallEvent`, death `EntityDeathEvent`, respawn `PlayerRespawnEvent` (Kiln.Combat), parry and hit results `EntityHurtEvent`, all actors' sequences `SequenceStartedEvent` (Kiln.Abilities).

| You want | Write |
|---|---|
| Glide, swim, dive, climb, grapple, dodge, sit, sleep, sprint, crouch | `PlayerStateChangedEvent` with `Gliding`, `Swimming`, `Diving`, `Climbing`, `Grappling`, `Dodging`, `Sitting`, `Sleeping`, `Sprinting`, `Sneaking` |
| Shroud, shelter, base, safe zone | `InShroud`, `Sheltered`, `InBase`, `InSafeZone` |
| Wet, cold, exhausted, out of breath | `Wet`, `Soaked`, `Cold`, `Freezing`, `Exhausted`, `Suffocating` |
| Weapon swing, spell, block, parry, dodge | `PlayerActionEvent` with `ActionPrimary`, `ActionHeavy`, `ActionSpecialAbility`, `ActionBlock`, `ActionParry`, `ActionEvade`; or the states `Attacking`, `Casting`, `Blocking` |
| Item use | `PlayerActionEvent`, `e.Item`; or the state `UsingItem` |
| An input | `InputJump`, `InputEvade`, `InputQuickUse0`... (replicated from the client) |

### What Cancel does
**A client action.** A client's input reaches the server world inside the sim step: the game copies it into `PlayerInput` after Pre, and the action's program runs it in that same step. So no Pre ever sees a client's action before it ran. While a handler subscribes to `PlayerClientActionEvent`, Kiln therefore holds each new client action for one step, right before the game's programs (the start of `DeliverEvents`), and posts it in the next Pre:
- Not canceled, the game runs it in that step: one step late, about 17 ms with a client joined.
- Canceled, its version is marked consumed, the way the game ignores an old version. It never runs, then or later.
- Its player left in between (another player can take the same entity id), or the world stopped: the held action is
  dropped and runs for nobody; kiln.log counts it (since 0.2.0-dev.29: a held action keeps its holder, the world and the
  player's connection, and only that holder's input is ever put back or marked consumed).

The client is not told. What it shows depends on the program. An equip (`equipment_actions`) runs on the server only, so the client shows the server's equipment. An inventory move (`inventory_actions`) is predicted by the client, which has to take the server's state back. Both are manual tests.

`CanCancel` is false where Kiln cannot hold: a joined client, or a build where the hold point did not resolve (`PlayerStates.Status.ClientActionCancel` false, and kiln.log says so). There a cancel changes nothing, and a client's action has already run when the event comes.

**A player action.** A `PlayerActionEvent` cancel calls the game's own reset of a running sequence, what it does when a sequence's keep-alive fails. It stops everything the sequence has not done yet. Three limits:
- **Events in its first step have run.** A sequence starts inside a step and Kiln sees it in the next Pre. Of the consumables only `UseItem_Scroll_Meteor` consumes at time 0, so that item is gone either way. Costs at time 0 (the glider's stamina) are paid too.
- **It stops the sequence, not the input.** A held button can start the action again next step: cancel that one too.
- **The player's own client has started the action.** It predicted the animation, and sees the server stop it. What that looks like is a manual test.

Only the server world can cancel: dedicated server and host. `e.CanCancel` is false elsewhere.

### What it costs
One scan per tick while a handler subscribes to any of these events, and none otherwise (the check is a few memory reads). It reads only what those handlers need. No hook, no job-thread work.

| Subscribed to | Components read per player per tick | One step's scan and comparison, 16 players, median over three runs |
|---|---|---|
| nothing | none | no scan at all |
| `PlayerActionEvent`, `PlayerConsumeEvent`, `PlayerGlideEvent` and the like | `Actor`, about 0.2 us | 13 to 15 us |
| also `PlayerJumpEvent` | also `DynamicLocomotion`, `PlayerState`, about 0.3 us | 13 to 20 us |
| also `PlayerStateChangedEvent` or `PlayerClientActionEvent` | also `PlayerInput`, `ActorInput`, about 0.5 us; every 6th tick everything else, about 1 us | 19 to 22 us (p99 about 50 us) |

`PlayerEnemiesNearbyEvent` is not part of that scan: while a handler subscribes to it, one look through the world's entities for one player a step, each player about twice a second.

So about 1.4 us per player per step at most (lab under Wine, 16 spawned characters, no state changing), of a step that takes 16 to 40 ms. Each change adds one event object and its handlers.

While a handler subscribes to `PlayerClientActionEvent`, the hold also reads `PlayerInput` and `ServerConsumedPlayerInput` of each player once per step, right before the programs, and every client action runs one step later.

## Choosing ammunition (since 0.2.0-dev.33.23)
`PlayerSelectingAmmoEvent` (Kiln.Items, server only) is the server's half of a choice of ammunition: the player's spell
wheel, number keys, HUD list or a client mod's `play.SelectAmmo`. The game's client sends it as the client action
`inventoryStockCycleAction` (`keen::ecs::InventoryStockCycleAction`: the version and `selectedItemId`); the game's
consumer finds the item, maps its equipment slot type to a stock, and equips a stack of that item the player carries
into that slot ([the game side](../../re/game-input.md#the-servers-side-of-a-choice-since-020-dev3323)).

- **Read:** `Player`, `Kind` (`AmmoKinds.Arrow`, `Spell` or `FishingBait` from the game's client; `None` when the item
  takes no list, and the game then ignores it), `Item`, `ItemName`, `Carried`, `Previous` (what the slot holds before;
  null when not known) and `CanCancel`.
- **What is checked, and what isn't:** `Item` is what the player's game sent. Kiln posts it as sent and checks nothing
  about it, so don't give, take or allow anything on the strength of `Item` alone. `Carried` is the server's own count
  of that item in the player's inventories (`Items.Read`, the inventories the game searches; null when kiln.items can't
  read them). The game checks the item after the handlers: it equips only a stack of it the player carries (a count
  above 0), and with none it equips nothing (its code clears that slot instead). So `Carried == 0` is a stale choice,
  or a game that sent an item its player doesn't have. Only the item's id is read from the action (4 bytes at the field
  the game's reflection names); an id of 0, or bytes too short to hold one, post nothing.
- **Cancel:** while a handler listens, Kiln.Players holds this one action of every player for one step, as for
  `PlayerClientActionEvent`, and a `Cancel()` marks it consumed: the game skips it and the slot keeps `Previous`. The
  player's game is not told; its HUD shows the pick until the game builds its list again from the equipped item. Where
  Kiln.Players cannot hold one action alone, the event follows `PlayerClientActionEvent` after the game ran it:
  `CanCancel` false, `Previous` null.
- **The server sees an item, never a place:** the order of the client's list is the client's (read it there with
  `GameInput.Ammo`, [client game input](client-game-input.md)). After the choice: `PlayerStates.EquipmentOf(player)` and
  `PlayerEquipmentChangedEvent` (`PlayerEquipSlot.Arrow`, `Spell`, `FishingBait`).
- **Not covered:** a building tool's materials, which the game's client sends in another action
  (`buildingStockCycleAction`, four materials at once).
- **Row** `players.reflection`; subscribing throws `KilnUnavailableException` when it is off or the build's type
  reflection does not name `selectedItemId`. An example with `Combat.OnRelease` and `Combat.OnDamageCalculated`:
  [game input, Read the ammunition list](../modding/game-input.md#read-the-ammunition-list-and-pick-by-item-since-020-dev3323).

## Server input samples

Pass the player's `EntityId` to `PlayerStates.InputSessionOf`. It returns null if Kiln cannot capture an
in-game connection in the running server world. When `PlayerStates.InputSessionOf(playerId) is { } session`,
keep that token while the player drives and pass it to `PlayerStates.InputOf(session)` each server step. A
disconnect or world replacement expires the token, including when another connection takes the same entity ID.
Both calls run on the world's thread. A joined client's prediction world has no server input session.

The sample carries local move (`X` right, `Y` forward), world-space camera forward, held jump, sprint and sneak, and
since mod API 0.2.80 (0.2.0-dev.33.37) the second button (`PlayerInputButtons.SecondaryButton`): the right mouse button with keyboard and mouse
(the input of the game's `Block` binding) or the controller's aim trigger, whatever is in the hand. The server picks
the two by the device the player's own game sent with the sample, so a 33.x client is read the same way. A press the
game has used to cancel an action reads as up until the next press. Check `Fields` before using each value. A
`Fresh` sample with `Move` present and a zero move vector is neutral. `Stale` means the session has no recent input
or has expired. `Unavailable` means the reader or every field is unavailable. Stale and unavailable samples carry
zero controls. The `players.input` capability and its `.move`, `.look`, `.jump`, `.sprint`, `.sneak`, and
`.secondary_button` rows describe the build's reader. `InputFields` returns the same field support as a mask.
`Source` identifies game-replicated input and the dedicated test lab's synthetic samples.

In Pre, read the latest completed input sample. In Post, a packet accepted during the step can already be visible.
`SampleStep` is the server step that observed it, `ReadStep` is the step of the read, and `AgeSteps` is their
difference. Replicated input older than eight 60 Hz game-clock ticks or eight server steps is stale. The reader
checks the clock of each accepted copy and rejects out-of-order and duplicate packets. The synthetic lab reader
requires a producer write in the current or previous server step. Stop applying commands as soon as input is
stale or unavailable.

`Pressed` and `Released` describe observed up/down changes. Each edge stays visible for the sample's step and
the following Pre, so deduplicate by `SampleStep` when reading from multiple phases. Each button must be observed
up before its first hold after a join, stale gap or unknown field. Loss of availability clears the held state
immediately without emitting a release. A key press and release between observed packets can be missed.

## Per-slot gear visibility

Read the current hide flags with `player.GearVisibility` or `PlayerStates.GearVisibilityOf(entity)` on the
world's thread. A missing snapshot means the state could not be read. Check `Source` to distinguish a
server read from client prediction or a replicated copy. A flag describes a requested appearance. It
doesn't tell you whether an item is equipped or a model is visible.

Server mods can request changes to `Helmet`, `UpperBody`, `LowerBody`, `Feet` and `Gloves`. Call
`HideGear`, `ShowGear` or `SetGearVisibility` on the server tick thread. A mixed request selects the
slots to change in the first mask and the ones to hide in the second. This example hides the helmet
and shows the gloves in one tracked update.

```csharp
if (Capabilities.Is(PlayerStates.GearVisibilityCapability))
{
    var result = await player.SetGearVisibility(
        PlayerGearSlots.Helmet | PlayerGearSlots.Gloves, PlayerGearSlots.Helmet);
    if (!result.Ok) return; // result.Reason explains why the flags were not confirmed
}
```

`PlayerStates.SetGearVisibility` accepts a `Player`, `PlayerRef` or `EntityId`. A bare ID selects the
current occupant. A player snapshot or session reference must match the live connection. If a reference
names a character, that character must be known and match. Kiln compares the connection captured at
submission with its latest server tick snapshot before changing any flags and checks the live session
again at readback. The native write preserves other slots and unrelated flags.

### Reading the result

- `Status`, `Changed`, `BeforeHidden` and `AfterHidden` describe application. A write can change the flags
  and still fail confirmation. Even an `Unchanged` request waits for another game update.
- `Ok` requires confirmation of every requested slot in the same session. `Kept` is false for a mismatch
  at readback and null when unchecked. A later edit can supersede part of a batch. Inspect `Reason`
  on failure. `ReplicationTracked` and `SaveTracked` describe the engine's component tracking.
- `Persisted == true` means Kiln recorded all requested slots in memory for the next world save. A
  completed save containing those changes is required for recovery after a restart. A false value means
  the full request wasn't recorded. A null value means there was no applicable result.

### Save scope and replay

The stock character records examined at revisions 5 and 6 have no dedicated gear visibility fields.
Kiln uses this world's character sidecar, keyed by game account and character ID. Without both IDs and
an available world store, a confirmed change is session-only. It does not travel to other worlds.

On join, Kiln waits for the character, world data and readable server state. New edits take precedence
for their selected slots. A replay that loses its flags on the next update gets one more attempt.
Save staging captures later server flag changes only for confirmed slots without pending edits. Spawn
defaults and failed replay attempts cannot replace the stored choices for untouched slots.

### A player with a game client (since 0.2.0-dev.33.4)

A player's game client sends its own Hide settings (the Hide Helmet menu and its four siblings) with every
input, and every step the game copies them into the flags above (`player_control_not_predicted`; the
[engine notes](../../re/player-state.md) have the addresses). Before 0.2.0-dev.33.4 a write reached only the
flags, so on a hosted world the game put it back at once and `Kept` came back false (V-Astra, 33.1). Now Kiln
also holds the slots you wrote in the server's copy of the player's settings, right after the game's input
copy and before any program. The game's own copy then keeps your request, and the flags the server
replicates to other players are the held ones. This is read from the game's code and tested with fakes. It has
not been seen on a real player's client yet.

- **The player's own menu loses for those slots.** While a slot is held, the player's Hide menu for it
  changes nothing on the server. The hold lasts until `ReleaseGear` hands the slot back (below), the player
  leaves or the world stops, and Kiln sets it again on the next join from the saved choice (`Persisted`). A
  later `HideGear` or `ShowGear` for a slot replaces its earlier request. A hold does not end when the mod
  that asked unloads, as the saved choice does not.
- **A request that fails holds nothing.** When the world turns a request down (`Refused`, `Dropped`,
  `Faulted`, `OutOfRange`, `StaleSession`), its slots leave the hold again, except those a later request
  holds now.
- **A vanilla client is treated the same.** The hold is only in the server, so no client mod is needed
  and the game does not tell one client from the other here.
- **Slots you did not write are the player's own.** Kiln changes only the five Hide bits of the settings and
  only the slots held.
- **`Kept` is the check, and it is honest.** It is true when the flags still matched after another game
  update. If it is false and the build cannot hold the slots (the point after the game's input copy did not
  resolve; the same one `players.client_action_hold` needs), `Reason` says that the player's own Hide settings
  put it back. A spawned test character has no client, so its flags stay as written either way.
- **What no server check can show.** Whether a player's own screen draws the held state. The server
  readback and the replicated flags are the held ones, so other players should see them. But the owner's
  own client runs the same copy in its prediction world from its own settings, so its own screen may keep
  following its own Hide menu; which copy it draws for its own character is not established. A hosted
  world's host plays through a client of its own and is the same case. If a player's own armour does not
  follow while others see it, use a [visual override](visuals.md)
  (`Visuals.Set(entity, VisualOverride.Hide(VisualSlot.Head))`), which draws over the game's flags on every
  Kiln client and lasts until the mod clears it or the player leaves. Players without Kiln see only what the
  flags say.

### Handing slots back (since 0.2.0-dev.33.4)

`player.ReleaseGear(slots)` or `PlayerStates.ReleaseGear(entity or player, slots)` gives slots back to the
player. Kiln stops holding them, takes them out of the character's saved choice so the next join does not
restore them, and a request for them still in flight no longer saves them (its result says a slot was
superseded). From the next step the player's own Hide settings decide those slots again. Nothing is written
now, and a slot that was never written is fine. Call it on the server tick thread.

```csharp
// The mod no longer decides the helmet: the player's own Hide Helmet setting does again.
if (Capabilities.Is(PlayerStates.GearVisibilityCapability) && !player.ReleaseGear(PlayerGearSlots.Helmet))
    Log.Warn("helmet not handed back"); // not in game, or the saved choice could not be changed (kiln.log)
```

It returns false when the player is not in game (a snapshot of a session that ended), or when the saved choice
could not be changed: the character data is not ready or is in a form this Kiln does not know. The slots are
still handed back for this session then.

## What has been run
With no client, on spawned `1_Player` characters (`mods/tests/playerstate-test`): every read; the state table against the running game; every event; `Cancel` on an emote, on eating, on a glide from input and on an equip action, also one written right after the game's own input copy, where a joined client's arrives (the ring stays, the same equip not canceled goes through); 5 mushrooms to 4 through the game's own consume code with a real used item, and drink and potion likewise; a glide, a jump and a dodge from input bits through the game's own control programs; fail-safe with the signatures broken on purpose. Item use from a key press, and everything on a real client, is a manual test: nothing here has seen a real player yet. The hold on a player's Hide settings (above) has run only against fakes: the copy it works against was read from the decompiled server and client builds 27235125 / 27234833, and a joined or hosted client has not seen it.

## Sides
| Where | `Is`, `Snapshot` | Events | Players |
|---|---|---|---|
| Dedicated server | server world, authoritative | all, for every player | `Players.All` |
| Host (single player, co-op host) | server world, authoritative | all, for every player | `Players.All` |
| Joined client | the local player from the prediction world (`Origin == ClientPrediction`), with `HasAggro` and `InCombat` from the copy the server sent (the prediction has no enemies); other players from the replicated `NetworkActor` (`Replicated`): actor flags and the running action only | the local player's, on the main thread; `CanCancel` false | `PlayerStates.Read(Client.LocalPlayer)`. Handlers get a `Player` with only `Entity` set |

`EnemiesNearby` and `EnemiesNear`: any player on a dedicated server and a host. On a joined client its own player and those it has loaded, from the creatures its game has loaded, so it needs no Kiln on the server; `PlayerEnemiesNearbyEvent` comes there for its own player.

`PlayerStateSource.ClientUi` and `Input` come from the client's replicated input, on any side: a modified client can send anything there. Everything else on a server is the server's own simulation.

Health and the other vitals are `NetworkPlayerAttributes`, updated once per step, so they are one step old.

**`IsReadyForGameplay` is the server's verdict, not the client's "area loaded" byte** (checked statically for
0.2.0-dev.32.12 on every pinned build; [evidence](../../re/player-state.md#ready-for-gameplay-and-the-clients-area-latch-020-dev3212-dis-refl)).
It is on while the server has the terrain at the character, the client's input says the client has its area (the byte
Greeneye's Hollow Halls waits for), and no `Teleport` is pending. After `Teleport.To` it drops at once (the client's byte
drops only when the teleport reaches it) and comes back no earlier than the client's byte, about one input round trip
later. On the server or a host, that rise is a safe "the player has arrived" signal; a mod that needs it in its client part
sends it over its own channel. On a joined client the local player's bit comes from the prediction world, whose input copy
was not traced: unproven there. Kiln has no read of the client's byte itself (it needs the game client object, not
captured).

## A new game build
- Offsets and names come from the running game, so moved fields keep working.
- A state a new build adds fires `PlayerStateChangedEvent` with a raw id: `(PlayerStateId)0x0140` and `e.Name` the game's name. `PlayerStates.All` lists it with `NamedByKiln == false`.
- A state a new build drops reads as unknown.
- Regenerate the constants: `python3 tools/typegen/playerstates.py --exe <enshrouded.exe> managed/services/Kiln.Players/PlayerStateIds.g.cs`. `--check` lists what changed first.

## For native code

`kiln.playerstate` is published to native mods (`api->service("kiln.playerstate", 1)`). The header is in the SDK. A station button is one of the game's client actions (`client_action_info` names it; the crafting screen's is `playerCraftingAction`). Its payload is the game's `PlayerCraftingAction` (68 bytes, from the game's reflection; [docs/re/stations.md](../../re/stations.md) section 2.3):

| Offset | Field |
|---|---|
| `+0x00` | `u32 craftingStationId`: the station's entity (a `KilnEntity`) |
| `+0x04` | `u32 recipeId` |
| `+0x0C` | `u16 amount` |
| `+0x18` | ingredient selections (4 x 8 bytes) |
| `+0x3C` | `u32 version` |
| `+0x40` | `u8 type`: 0 craft at a workbench, 1 fill from chests, 2 select a recipe (also the button that starts a stopped station), 3 "use all ingredient options", 4 stop, 5 pour water |

Holding and canceling the fill, select and stop buttons of one station:

```c
#include <stddef.h>
#include <string.h>
#include "services/kiln_playerstate.h"

/* playerCraftingAction's client_action_info index on this build; UINT32_MAX when it has none or Kiln cannot hold it. */
static uint32_t crafting_action_index(const KilnPlayerStateApi* ps) {
    KilnPlayerClientAction a;
    for (uint32_t i = 0;; i++) {
        a.size = sizeof a;
        if (ps->client_action_info(i, &a) != KILN_OK) return UINT32_MAX; /* KILN_ERR_NOT_FOUND past the last one */
        if (strcmp(a.name, "playerCraftingAction") == 0) return a.cancelable ? i : UINT32_MAX;
    }
}

/* Fill (1), select (2) or stop (4) at `station`. Type 0 (a craft at a workbench) and the others are left alone. */
static int is_station_button(const KilnPlayerHeldAction* h, uint32_t crafting_index, KilnEntity station) {
    if (h->index != crafting_index || h->bytes < 0x41 || h->bytes > sizeof h->payload) return 0;
    uint32_t id;
    memcpy(&id, h->payload + 0x00, sizeof id); /* craftingStationId */
    uint8_t type = h->payload[0x40];
    return id == station && (type == 1 || type == 2 || type == 4);
}

/* Every server-world Pre, while you want the next press held (8 steps without a call ends it). */
static void hold_station_buttons(const KilnApi* api, KilnOwner owner, KilnEntity player, KilnEntity station) {
    const KilnPlayerStateApi* ps = (const KilnPlayerStateApi*)api->service(
        (KilnStr){KILN_PLAYERSTATE_SERVICE, sizeof KILN_PLAYERSTATE_SERVICE - 1}, 1);
    /* client_action_interest is after aim. A check that stops at client_action_decide does not cover it. */
    if (!ps || ps->header.size < offsetof(KilnPlayerStateApi, client_action_interest) + sizeof(void*)) return;
    KilnPlayerStateStatus st;
    st.size = sizeof st;
    if (ps->status(&st) != KILN_OK || !st.client_hold) return; /* status writes the struct; it does not return it */
    uint32_t crafting = crafting_action_index(ps); /* the index is fixed for the process: look it up once */
    if (crafting == UINT32_MAX) return;
    ps->client_action_interest(owner, &player, 1, &crafting, 1); /* only playerCraftingAction waits a step */
    KilnPlayerHeldAction held[8];
    for (;;) {
        for (int i = 0; i < 8; i++) held[i].size = sizeof held[i];
        uint32_t n = 0;
        KilnResult rc = ps->client_action_held(held, 8, &n);
        /* the entries that fit are already written on KILN_OK and on KILN_ERR_BUFFER_TOO_SMALL */
        if (rc != KILN_OK && rc != KILN_ERR_BUFFER_TOO_SMALL) break;
        for (uint32_t i = 0; i < n; i++)
            if (is_station_button(&held[i], crafting, station))
                ps->client_action_decide(held[i].entity, held[i].index, held[i].version, 1); /* 1 cancels; 0 lets it run */
        if (rc == KILN_OK) break; /* call again until every held action has been listed. One nobody answers runs. */
    }
}
```

`st.client_hold` is 0 when this build cannot hold (then `client_action_interest` and `client_action_hold` return `KILN_ERR_UNAVAILABLE` and a cancel changes nothing). Call these on the server world's thread in Pre, with the owner from your `KilnNativeContext`. `client_action_interest` holds only the actions you name; `client_action_hold` holds every client action of those players for a step. `client_action_held` lists each held action once, to the first caller in that step, and an unanswered held action runs. The example cancels only types 1, 2 and 4: type 0 is a craft at a workbench (`craftingStationId` is then the workbench), and canceling it would stop the player crafting there. Types 3 and 5 are the "use all ingredient options" switch and pouring water.

## One verdict with the typed equipment event (since 0.2.0-dev.29)
For `changeEquipmentAction` and `swapEquipmentSetAction`, while a `PlayerEquippingEvent` handler (Kiln.Items) listens,
`PlayerClientActionEvent.DecisionId` names the decision the input is part of: the typed event follows with the same id,
starts with this event's vote, and the input is canceled when either canceled (answered to the game once). A typed
listener alone holds only those two inputs (kiln.playerstate `client_action_interest`), so the player's other client
actions do not wait a step for it. [decisions.md](decisions.md#equipment).

## Kiln's own checks on client actions (since 0.2.0-dev.32.17)
Kiln's services hold only the client actions they check, and only while something needs the check, each through one
lease of Kiln.Players (kiln.playerstate `client_action_interest`): a production station's buttons for base protection
(Kiln.Blocks, since 0.2.0-dev.32.17, [stations.md](stations.md#base-protection-of-a-stations-buttons-since-020-dev3217)),
and item moves, item menu actions, container and Flame Altar actions while an object or zone denies them or a handler
listens for their events (Kiln.Gameplay, since 0.2.0-dev.32.18,
[gameplay.md](gameplay.md#held-for-one-step-since-020-dev3218)). Such an action runs one step late, as above; a
`PlayerClientActionEvent` handler sees it first, and it is canceled when the handler or the check canceled it.
