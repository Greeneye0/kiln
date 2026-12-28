# kiln.vfx / Kiln.Vfx: play any VFX from code

Play the game's VFX, or a mod's, at a position or attached to an entity and slot. A guard means no VFX GUID can abort the client. Forge:
`Level.addParticle`, `ParticleEngine`. Research: [docs/re/vfx.md](../../re/vfx.md).

| Layer | Where |
|---|---|
| Symbols | `sigdb/symbols/client.d/vfx.json`, features `vfx.guard`, `vfx.play` |
| C table | `native/core/abi/services/kiln_vfx.h` (`kiln.vfx` v1; since 0.2.0-dev.29 `resource_budget`, `define_vfx_result`, `vfx_registration` appended, 136 bytes) |
| Native | `native/services/vfx/` → `kiln/services/kiln-vfx.dll`. Client only. The budget: `ledger.cpp` |
| Managed | `managed/services/Kiln.Vfx/` → `kiln/host/Kiln.Vfx.dll` (namespace `Kiln`: `Vfx`, `VfxId`, `VfxHandle`, `VfxParams`, `Slot`, `Offset`) |
| Network | Kiln channel `kiln:vfx` v1, `required: false` |
| Test | `mods/tests/vfx-test`, `native/services/vfx/tests/run.sh`; the budget: `tests/test_ledger.cpp`, `managed/tests/Kiln.Contract.Tests/VfxBudgetTests.cs`, guided checks `17-vfx-budget.before` / `17-vfx-budget.after` |

## C#
```xml
<ProjectReference Include="…/managed/services/Kiln.Vfx/Kiln.Vfx.csproj" Private="false" ExcludeAssets="runtime" />
```
```csharp
using Kiln;

static readonly VfxId Boom = VfxId.Game("Explosion_Player_Spell_Fireball_1");   // a template that carries it, or a sequence that plays it
static readonly VfxId Mine = VfxId.Named("my-mod", "frost_burst");              // UUIDv5(<mod>:vfx:<name>). What Blocks.Define returns for a VfxBlock works as well

var h = Vfx.PlayAt(Boom, position);                                             // a one-shot
var aura = Vfx.PlayOn(Mine, entity, Slot.HandR, new Offset(new Vector3(0, 0.1f, 0)));   // moves with the entity, ends with it
Vfx.Set(aura, "radius", 4f);                                                    // float, int, Vector3, Color
var glow = Vfx.PlayAt(Mine, position, lifetime: Vfx.UntilStopped);
Vfx.Move(glow, torch.Position);                                                 // since 0.2.0-dev.32.12: no restart; check Vfx.MoveAvailable
Vfx.Stop(aura);                                                                 // Stop(aura, immediate: true) destroys it at the next update
Vfx.PlayAt(Boom, position, parameters: new VfxParams().Set("color", new Color(40, 120, 255)));
Vfx.PlayAt(Boom, position, lifetime: Vfx.UntilStopped);                         // a loop: runs until Stop
Vfx.Preload(Boom);                                                              // its first real play won't start late
```
- **Preload** keeps the VFX loaded for the session while there is room for it; else it loads when it first plays. The effect blocks Kiln preloads itself
  follow the same rule. Room is two things the game limits, both counted since 0.2.0-dev.33.28: its effect texture pool (while the mods' effect textures
  do not all fit it, Kiln holds no reference, so that textures can take turns; [effect textures](../modding/vfx.md#effect-textures)), and its store for
  effect data, which Kiln makes bigger by what the mods' effects bring ([effect data](../modding/vfx.md#effect-data)). Preloads of the game's own
  effects count the same. Without mod effects the store stays as the game made it, and Kiln holds at most 128 KiB of it.
- **Names.** VFX have none of their own. `VfxId.Game` takes a template that carries one (`VfxComponentResource.vfx`), a sequence that plays one (its first
  `VfxNotifierEvent`), or a GUID's text.
- **Client:** any thread. The call returns a handle at once, and the game is called inside its next FxController update. With no world there is no controller:
  the request waits 10 s, then fails. kiln.vfx is tested up to 16,384 live effects at a time, pending or playing (before 0.2.0-dev.33.37, 1,024): past that it warns once per owner and keeps admitting handles ([limits](../modding/limits.md#known-to-work-and-above-it)). The game has its own pool for effects and sounds, which can fill first: that
  play ends `Failed`, with reason `StartFailed`.
- **Server** (a dedicated server, or a hosting client's server-world tick thread): `PlayAt`, `PlayOn`, `PlayFor`, `Stop` and `Set` relay to Kiln clients
  within `radius` metres (0 = 120, negative = all), and a host's own client plays them too, once: it drops the copy the relay sends its own player. The
  handle is remote: it can be stopped, set and moved, and read back as the server sent it: `Vfx.TryGet` its parameters (since 0.2.0-dev.33.28),
  since 1.0 `Vfx.Info` and `Vfx.State` the play, the last move and how it ended ([Reading a play back](#reading-a-play-back-since-10)).
  No game instance of it exists on the server.
  When the mod unloads, the server tells the clients to stop its effects that run until stopped, and those with
  [ground decals](#how-long-an-effect-runs) that still run. Before 0.2.0-dev.33.28 a dedicated server missed
  this and the clients played them on. The stops go out from the next server tick, at most 256 a tick, as Kiln.Audio's do: kiln.net
  holds 8,192 frames for all clients together. When the server stops (or a hosted world closes) no tick follows, so they go out at
  once, with any an earlier unload left waiting. A host's own copies
  stop at once. A late call (code of a mod that has unloaded) relays nothing (since 1.0).
  Vanilla clients see nothing, and a joiner doesn't see what started before, except an effect with [ground decals](#how-long-an-effect-runs). For
  what every player must see, start the effect from data: an entity, a sequence or a buff.
- **A host's new entity** (since 1.0). A hosting player's server world has a new entity, an open wing for example, a few steps before
  their game's world has its copy. `PlayOn` on such an entity stays `Pending` until the copy is there, one second at most, then ends
  with `EntityGone` as an entity in neither world does at once. The host's copy of an effect that lasts and was played by the server
  waits too, then plays at the position; a short one plays there at once.
- **Entity ids.** On a joined client, ids aren't proven to match the server's. `PlayOn` sends id and position, and the client attaches only if its entity of that id
  stands within 10 m of the position, otherwise plays at the position.
- **A body in fast flight** (since 0.2.0-dev.33.31). A client shows a moving body some way from the place the message
  carries. From 20 m/s (by the entity's `Velocity` on the server, counted up to 100) `PlayOn` allows 10 m plus half a
  second of travel (35 m at 50 m/s), and with no `radius` given it also goes to the clients within 120 m plus four
  seconds of travel (320 m at 50 m/s). An effect that lasts (no lifetime, or one) is then attached to the body or not
  played at all, instead of being left where the body was. A client that only comes within reach later still gets
  nothing. Slower and standing bodies are as before. An older client allows 10 m, and gets an effect that lasts only
  within 120 m: it would leave that one where the body was.

## Attachment slot mapping (since 0.2.0-dev.32.15)

`Slot` values and the relay's slot byte are stable Kiln identifiers. Before client playback, all 36 slots
(`Root` through `Generic19`) are looked up by name in the running game's `keen::AttachmentSlot` through `kiln.types`.
A missing, ambiguous, unreadable or out-of-range name refuses that attachment, returns `VfxHandle.None` locally and
logs each distinct refusal reason once per game process; Kiln does not guess a joint from an old number.
Position-only effects do not need this lookup.
The relay keeps Kiln's identifiers, so the receiving client uses its own game's numbers, not the server's.
Generated block programs that ask for a chest or VFX attachment transform also resolve the slot at content readiness.
An unresolved slot leaves that program unregistered and reports the block and missing attachment name.
These are request-local checks, not extra prerequisites of the broad `vfx.play` or `blocks.apply` features: a missing
slot does not disable position-only playback, other resolved slots or unrelated block programs.

## Parameters
Parameters given to a play go into the block the VFX starts with, over its defaults, as the game's own templates and sequences pass them, so a burst
that spawns at once has them. The play line then ends in `N parameter(s) in its start block`. A name or type the VFX doesn't describe goes to the
game's setter once there is an instance, and the game ignores it. `Vfx.Set` on a running VFX also uses the setter: only what spawns or is read
after it changes.

A Kiln VFX (a `VfxBlock`) describes `color`, `size`, `speed`, `brightness` and `count`, factors on what its block says, and `age`
(since 1.0), the seconds into its life it starts ([vfx-cook.md](vfx-cook.md#per-play-parameters)). Colour, size and brightness are read at every draw, so `Vfx.Set` changes them on what is alive;
count and speed apply to what spawns afterwards.

When the FxController makes a new instance of an effect that already had one, the new instance starts from the play's block. In the
code this follows a start the FxController retries ([docs/re/vfx.md](../../re/vfx.md) 4.1: an instance with an end time is destroyed
past its culling distance, one without is only parked there); no client has shown it yet. Since 0.2.0-dev.33.24 kiln.vfx sends the values
`Vfx.Set` gave after the start to the new instance again, as the old one had them. Before that they were lost. The status line counts these
re-sends (`resent`); an effect's first instance, even one that comes late (an attachment resolved later), is not one.

### Reading a parameter back
Since 0.2.0-dev.33.28. `Vfx.TryGet(h, "radius", out float r)` reads a parameter of a playing effect, in any of the eight types `VfxParams` takes. A whole
number reads the VFX's unsigned parameter, else a signed one of that name. `Vfx.ParametersOf(h)` gives the whole 16-word block;
`Vfx.Layout(vfx)` says where each parameter lies in it. Both work on any thread.
- **Client.** kiln.vfx keeps a copy of the block each effect it played starts with: the play's values over the VFX's defaults, which
  it reads from the game at the start. Only Kiln writes that block after the start, so each `Vfx.Set` the VFX takes updates the copy,
  and a read is exact. A name or type the VFX doesn't have reads false, as `Set` ignores it. (Through the C ABI, since 1.0 a
  `set_param` whose size is not the parameter's is refused with `KILN_ERR_INVALID_ARGUMENT` once the effect has started and its
  parameters are known, and one queued before the start is dropped there with a warning in `kiln.log`: the game's setter copies
  the size it is given and would write past the parameter. Where kiln.vfx can't read the VFX's parameters on the build, it goes
  to the game as before. The managed `Set` always sends each type's own size.)
- **Pending.** Before the game's next update starts the effect, `TryGet` reads a value set under that name and type, and false for
  anything else. `ParametersOf` is null: the defaults and the names are known only once the effect starts.
- **Ended.** Once the effect ends or is stopped, `TryGet` reads false and `ParametersOf` null, as `Vfx.State` says.
- **Server.** On a relayed handle `TryGet` reads the last value the server sent under that name, at the play or with `Set`. It keeps
  it until `Stop`, the mod unloads or its hosted world closes for an effect that runs until stopped, for the lifetime the play gave,
  and for 60 s otherwise.
  The server has no VFX, so it knows no defaults and doesn't check names. It keeps at least the 16,384 newest effects it relayed
  (32,768 at most, whatever their lifetime), and 32 names for each effect. `ParametersOf` is null: the server has no instance.
- Without kiln.vfx, with one older than 0.2.0-dev.33.28, or where kiln.vfx can't read the VFX's parameters on this game build, `TryGet` reads
  false and `ParametersOf` null. A late call from a mod that has unloaded reads false too.

### Reading a play back (since 1.0)
`Vfx.Info(h)` gives what the play and the last `Vfx.Move` gave, exactly as given: `Rotation` (`PlayAt`'s, then the last move's
that gave one; null when none was given), `Scale` (`PlayAt`'s; 1 for `PlayFor`), and for `PlayOn` its `Slot` and `Offset`. A play
at a position has no slot or offset, and one on an entity no rotation or scale (null). The game plays them sanitized (a rotation
normalized, a scale of 0 or less as 1, a non-finite offset as 0); `Info` answers what the mod gave.
- **Client.** kiln.vfx keeps the play's own values beside the ones it plays with (`KilnVfxInfo`'s tail, appended in 1.0 at 88:
  a caller of the 88-byte struct of before gets those 88 bytes). A kiln.vfx older than 1.0 answers the 88 bytes, and the four read null.
- **Server.** A relayed handle reads what the server sent: the play, the last move it sent (a relayed `PlayOn` keeps the entity's
  position at the play, as the effect follows the entity), the entity, slot, offset and lifetime. `Vfx.State` is `Playing` until
  `Stop`, its mod unloading (reason `Stopped`), its hosted world closing (reason `WorldEnded`: a mod for both sides stays loaded,
  its effects go with the world) or its lifetime (reason `Finished`; 60 s for a one-shot without one, as the server has no VFX to
  ask its length; a Kiln block with ground decals has its own length, at the `speed` it was played with), then `Stopped` for 60 s, then `None`, as kiln.vfx keeps an ended handle. A `Stop` after the end keeps its reason. The game's side (`FxHandle`, `Instance`, `Thread`, `Attached`, `Unmatched`, `StartDelay`) is
  each client's own: 0, false or null. A one-shot's `Lifetime` is null. The record is the one `TryGet` reads, with the same bound:
  past 32,768 records the ended ones go first, so one may read `None` before its 60 s are up. A late call from a mod that has
  unloaded reads `None` and null; another mod sees its effects stopped. `Info` and `State` work on any thread.

`Vfx.IsPreloaded(vfx)` says kiln.vfx took a `Vfx.Preload` of it in this process. kiln.vfx takes each VFX's preload once and never
releases it (it has no owner), so the answer is every mod's and stays true after the mod that asked unloads. It doesn't say that
the VFX is loaded: one there is no room for (above) loads when it first plays, and reads true too. A request kiln.vfx
didn't take reads false: it couldn't reach the game, or 4,096 VFX already waited for the game's VFX system to be ready (since 1.0
kiln.vfx says so with `KILN_ERR_BUFFER_TOO_SMALL`; before, it answered `KILN_OK` and dropped the request). A VFX the game doesn't
have is ignored at the next update, as a play of it is (`Vfx.IsKnown` says whether the game has it). False on a server, for a
game name not resolved yet (the preload waits for it), and for a late call from a mod that has unloaded. Any thread.

## Parameters on templates and entities
Since 0.2.0-dev.32.37 (K12). A VFX that an entity carries (a projectile, a prop, an effect's carrier, a clone of your own) starts with the
block its template gives, `VfxParametersTemplateComponent` (64 bytes), or with the entity's own `VfxParametersOverwriteComponent` when it has one
(`useVfxDefaultParameters` false); the client program `update_vfx` reads both (`tpl_opt` and `read_opt`, sigdb). A dedicated server has no VFX
resources, so it can't read a VFX's layout: Kiln ships one.

**The catalog.** `Vfx.Layout(vfx)` answers, on any side, what a VFX takes: `VfxLayout.Parameters` (`VfxParameterInfo`: name, hash, type, offset,
size, a never-null `DisplayName`), `Defaults` (16 words), `TintParameter`, `SizeParameter`, `Find(name)`, `Block(values)` and `Apply(start, values)`,
and a never-null `DisplayName` for the VFX (a template that carries it: `"Fireplace Small"`; else `"Game VFX 1a2b3c4d"`). `Vfx.GameLayouts` lists the
game's 1,371 VFX with parameters (8,128 in all); `Vfx.GameLayoutsSource` says which game data. A mod's VFX (`VfxId.Named`, a `VfxBlock`) have Kiln's
six. The table is `managed/services/Kiln.Vfx/Data/game-vfx-params.tsv`, made from the client's `keen::VfxResource`s by
`tools/kfc/kfc.py vfx-params --build <steam build>` (`tools/kfc/kfc/vfxparams.py`, offsets from the game's reflection). Names are recovered by
hashing (about 75 of the 415 distinct ones; the rest are `"#1a2b3c4d"`, which every setter takes too). Types: `float`, `float2`, `float3`, `float4`,
`color` (RGBA8, red low), `int`, `uint`, `bool` (4 bytes), `quaternion`, and the references `model`, `mesh`, `joint-collection`, which Kiln keeps
as the VFX has them (a GUID a client lacks ends its game).

**Checked game builds.** The header lists `svn=1321983,1326332`. Clients 27234833 and 27410447 yielded identical rows.
The corresponding dedicated servers are 27235125 and 27410843. A game update can move a VFX's parameters, and a block laid out from an old layout could put a number where a client reads a model. So in
a game whose data build (from Kiln's build record of the running exe) is not one the header names, or is not known, **no game VFX has a layout**:
`Vfx.Layout` answers null for them, `Vfx.GameLayouts` is empty, `Vfx.GameLayoutsSource` says why, `WithVfxParameters` and `VfxCarried` refuse
with that reason, and a block's game VFX loses its `parameters`, `tint` and `size` with a warning (`Blocks.Warnings`) and plays as the game made it.
Kiln's own VFX are not affected. After a game update, run the tool again; if the rows come out the same, `svn=<old>,<new>` keeps the catalog for both.
Tests and tools (no game) take the catalog as it is.

**Models, meshes, joint collections.** A VFX that takes one has its GUID in the block and its loaded reference beside it, in the game's
`VfxParametersTemplateComponent.vfxResourceReferences`, which a component Kiln adds starts without. What a client does with a block whose
references are missing is not known, so Kiln gives those VFX (44 of the catalog's) no block of its own: `WithVfxParameters` and a block's
parameters, tint and size on them are refused, and a zone's radius leaves them alone. `VfxCarried` on a template or entity that already has the
game's component (its references are its own) still works.

**Where the calls live.** The catalog is on `Vfx` (`Layout`, `GameLayouts`, `GameLayoutsSource`: any thread). The setters are on `VfxCarried`:
`Vfx`'s calls play effects and follow the side (a server relays them to Kiln clients), so by Kiln's contract none of its members is
tick-thread-only, while these change game data and need the tick on every side. `Color` (`Kiln.Color`) is Kiln.Api's since
0.2.0-dev.32.37 (it was Kiln.Ui's, which forwards it): a tint needs only `Vfx` in `KilnServices`, not `Ui` (KILN108).

```csharp
// a clone that carries a game VFX in green, twice as big: every client starts it so, joiners too
var layout = Vfx.Layout(VfxId.Game("VFX_Dummy_Impact"))!;          // radius, lifetime, scaleMultiplier, color
Content.Templates.Define(new GameDataClone { Guid = myGuid, Name = "mymod.green_orb", Base = "VFX_Dummy_Impact" }
    .WithVfxParameters(VfxId.Of(layout.Vfx), new VfxParams().Set("color", new Color(64, 255, 128)).Set("scaleMultiplier", 2f)));
// later, as the calling mod's layer (the content sync takes it to Kiln clients): what spawns after starts so
VfxCarried.Tint(Content.Templates.Get("mymod.green_orb")!, new Color(255, 64, 64));
VfxCarried.SetParameter(Content.Templates.Get("mymod.green_orb")!, "radius", 4f);
// one entity: its VfxParametersOverwriteComponent, a tracked write (list it under "writes" in kiln.mod.json)
await VfxCarried.SetParameter(entity, "radius", 6f);
uint[]? block = VfxCarried.ParametersOf(entity);                            // what it starts with now, server side
```

| Call | Writes | Who sees it |
|---|---|---|
| `GameDataClone.WithVfxParameters(vfx, values)` | the clone's `VfxComponentResource.vfx` and both components (added when the base lacks them) | every client with the clone (Kiln clients get the definition) |
| `VfxCarried.SetParameters / SetParameter / Tint(GameDataEntry template, ...)` | the template's words, as the calling mod's layer; the template needs the component | Kiln clients through the content sync; entities that start after |
| `VfxCarried.SetParameters / SetParameter / Tint(EntityId, ...)` | the entity's `VfxParametersOverwriteComponent` (tracked write; the entity needs the component) | the entity, through the game's write tracking. The server's component registry marks it replicated (lab on server 27235125: `ReplicationBit` true, may be on the client and prediction channels), so the change should reach players' games; **not yet seen in a client**. The per-clone routes are the ones known to reach players |
| a block's `Parameters`, `Tint`, `Size` | the sequence's event, the buff's rows or a status aura, the carrier's or projectile's or prop's template | every client with the effect, joiners too |

An effect's VFX with parameters is a carrier like any other since 0.2.0-dev.32.37 (before, a play the server relayed to Kiln clients near it): one
hidden template per VFX, offset, time and block in the mod, and one short-lived entity per play that the game's `LifeTime` removes (5 s for a game
VFX unless the reference or its template says, at least 1 s), as every effect VFX without parameters already was. Joiners in range see it; the
relay's `Vfx.Status().RelaySent` no longer counts these plays.

Lab (`mods/tests/spells-status-test`, server 27235125, 16 PASS): a clone spawns with its block, `VfxCarried.Tint` on the template changes the next
spawn, `VfxCarried.SetParameter` writes one entity's block and leaves the other's, and a status's VFX with `tint`, `size` and `radius` spawns a
carrier with them, all read back on the server.

Errors name what is wrong: `"radius" of <VFX> is a number, not a colour`, `<VFX> has no parameter "radius"; it has decal_lifetime (number), ...`.

## Status auras

Since 0.2.0-dev.32.38 a looping custom `StatusBlock.Vfx` attaches to the holder identified by the status program. The host draws it locally.
The optional `kiln:status-vfx` channel sends nearby active status IDs and holders to joined Kiln clients. Each viewer needs the same mod
(`clients: mod`) with the status and its `VfxBlock`. The client uses the block's slot, local offset, tint, size and particle parameters.
Game VFX and one-shots still use the buff's own rows.

The server checks range every six steps and sends changes plus a refresh every 150 steps while there are visible auras. It sends up to
128 nearby auras per viewer within 120 m. The smaller of the server and client message limits applies. When the set is too large,
the server prioritizes effects from mods the viewer reports having. A viewer who joins or returns to range gets the current set.
The client checks for the holder within 10 m of the reported position and retries for two seconds while the entity and effect load.
It checks again on fresh snapshots. Removing the status, leaving range or unloading its mod stops the attachment. If updates stop,
the client clears the loops after 20 seconds. A client with an older native VFX service skips custom status loops. Ordinary
`Vfx.PlayOn` calls keep their usual position fallback.

## Moving an effect (since 0.2.0-dev.32.12)
`Vfx.Move(handle, to, rotation)` moves an effect played at a position (`PlayAt`, `PlayFor`) without restarting it: a light that follows
a thrown torch, a marker that slides along a path. `rotation` null keeps its rotation; the scale stays. An effect that has not started yet
starts at the new place. A playing one moves at the game's next FxController update, with the game's own setter of a live effect's
transform (`VfxSetTransform`), and stays there: the FxController applies an entry's own transform only when it marks it changed, and a
new instance it makes of the entry later (a retried start) is moved too. Moves in between updates: the last one wins. Call it as often as
the effect should move (once a frame for a smooth path). The answer is a `VfxMoveResult`, never an exception:

| Result | When |
|---|---|
| `Moved` | Taken (client). |
| `Sent` | Server side: sent to every Kiln client on `kiln:vfx` (message 4), and the host's own copy moved. A client that does not play the effect, or a Kiln older than 0.2.0-dev.32.12, leaves it where it is. |
| `NotFound` | No such effect here, or it has ended or been stopped. |
| `Attached` | It was played on an entity (`PlayOn`) and follows it. A relayed `PlayOn` that played at its position instead (`VfxInfo.Unmatched`) can move. |
| `Invalid` | The position is not finite or outside signed 32.32 metres (each coordinate from -2³¹ inclusive to 2³¹ exclusive), or the rotation is not finite or of length 0. Checked first, before conversion or relay. |
| `Unavailable` | This build has no move (capability `vfx.move`), kiln.vfx is missing or older, or on the server side the relay channel is not open. |

`Vfx.MoveAvailable` is the guard: in the game client the capability `vfx.move` (sigdb feature `vfx.move`, symbol `vfx/SetTransform`, on
every client build Kiln knows), on the server side what `Vfx.Available` says. Without `vfx.move` effects still play; only moves are off.
Native: `KilnVfxApi.move` (appended, check `header.size`) and the status flag `KILN_VFX_HAS_MOVE`; the status JSON has `move` and `moves`.
The game's setter and its reading come from Radiance 1.2.0 by Greeneye0 (MIT), which moves its torch lights this way
([docs/re/vfx.md](../../re/vfx.md), section 4.6).

## How long an effect runs
The game reports no "finished", so Kiln stops a one-shot itself. A [VFX block](vfx-cook.md) stops after its delay, duration and longest particle life. Any other
VFX, and a block that runs until stopped, stops after the length its resource gives: the larger of `killTimeInSeconds` and its `duration` + `lifetime`
parameters, 10 s if it says nothing, 1 to 60 s. Pass `lifetime` to say otherwise, or `Vfx.UntilStopped` for a loop.

After a stop an instance stays for its kill time at most (10 s for almost every game VFX). Measured, it goes well before that, and a stop doesn't remove what's
alive at once: use `immediate` for that. `PlayOn` runs until `Stop` or until the entity is gone. An effect that gets no instance within 5 s (a slot this body
doesn't have, a full pool) ends with `VfxEndReason.NoInstance`.

**Effects with ground decals** (since 1.0). Past its cull distance the game destroys an instance that was started with an end time and only parks one that
wasn't, so kiln.vfx starts an effect of a VFX block with `decals` without one and stops it itself: after the block's length less the `age` it was given,
or after the `lifetime` the play gave. A start whose `age` is past the length ends as finished without reaching the game. While such an effect plays,
kiln.vfx sends its `age` to the instance about four times a second, so an instance that comes back from parking (which runs its modules from the first
tick again) goes on at the point it has reached instead of starting over. `Vfx.TryGet(handle, "age", …)` reads that age; a `Set` of it on a running effect
is refused.

A server's `PlayAt` and `PlayOn` of such an effect also reach the players who come later. While it lasts, the server looks about once a second (every 30
ticks) for Kiln clients within the play's `radius` that don't have it, and sends it to them: where it is now (the last `Move`, or its entity), with the
last values given by `Set`, the `age` it has, and what is left of its `lifetime`. A client gets at most 32 a look, the nearest first, and the rest at the
next one. Not sent later: a `PlayFor` (that one player's), and an effect that was stopped or whose mod unloaded. The server takes the length from the
block, and counts 10 s for a looping block played without a `lifetime`.

A `PlayOn` of such an effect is drawn only while its entity is in that player's game. The server can't know when a player's game loads or drops an
entity, so it sends the effect again one second after the first time and then about every 5 s, within the same limit of 32 a look. A client that plays
it on the entity already keeps it as it is; one whose effect had to start at a position, or ended with the entity, puts it on the entity. The server
forgets an effect whose entity has been gone for 60 s.

## The guard
`VfxResolve` aborts the process on a GUID the VFX system didn't register. Kiln checks three times:

| Where | For | On an unknown GUID |
|---|---|---|
| Kiln's queue | `Vfx.*` | `vfx: #N unknown VFX <guid> ignored`, the game isn't called |
| `FxStart` | everything through the FxController: templates, sequences, buffs | the GUID is emptied, and the game's own path ends the entry |
| `VfxCreateInstance` | the callers without a controller | handle 0, the path an empty instance pool takes |

The two hooks log `vfx: unknown VFX <guid> ignored (guard at …; the game would have aborted)` once per GUID and place, and count every refusal
in `Vfx.Status().Refused`. Emptying at `FxStart` matters: a start that gets handle 0 retries every frame for ever, holding a pool slot that sounds share.

At the first update the guard checks that the map reads as the signatures promise (the occupancy bits add up to the count). If it doesn't, or a read faults, the
guard turns off and the game runs as vanilla, and kiln.vfx plays nothing, since it can't tell a safe GUID from an unsafe one.

## Fail soft
| Case | What happens |
|---|---|
| Guard signatures missing on this build | `vfx: the guard's signatures did not resolve on this game build (sigdb client.d/vfx.json): kiln.vfx is off, mods play nothing`. Nothing hooked. `Vfx.Available` false, calls return `VfxHandle.None`, one warning |
| Play signatures missing | The guard runs: `vfx: feature vfx.play is off on this game build …: the guard runs, mods play nothing` |
| A game call faults | `vfx: … faulted: kiln.vfx plays nothing more this session (the guard stays on)` |
| `kiln/config/vfx.json` `{"expandedRoom": false}` | The VFX table stays the game's own, 2,048 ([the larger table](#the-larger-table-since-020-dev3329)) |
| `kiln/config/vfx.json` `{"enabled": false}` | `vfx: off by kiln/config/vfx.json: nothing hooked, mods play nothing` |
| Dedicated server | No `kiln.vfx`; calls relay |
| The game's particle binding list is not one Kiln knows | `vfx: this game build changed the particle bindings (…): mod particles are off until Kiln is updated; game VFX still work`. Kiln's VFX are treated as unknown; game VFX and the guard are unaffected ([vfx-cook.md](vfx-cook.md#binding-layouts)). Clients 26430625, 27054636, 27063612 and 27093864 are known (since 0.2.0-dev.32.11; 32.10 refused 27054636 and 27063612) |

## The larger table (since 0.2.0-dev.33.29)
The game makes its VFX table for 2,048 resources. When a start needs more than that in all (the VFX in the game's archive, with
what another loader added to it, the resources Kiln admitted and every `vfx` block), kiln.vfx makes it for 4,096 before the
game's entry point: five values of `VfxSystemCreate`, written only over the stock ones, the record memory first and the map's
limit last (`expand.h`; on any failure they are put back and the start goes on with 2,048). Otherwise nothing is written.

An ordinary start (at most 437 mod effects, no other loader that changes the table) hooks nothing for this and reads nothing back:
the table is the one of the game's code. Only where Kiln makes it larger, or where one of the five values in the game's code is not
the game's own (another loader, another exe; looked at when Kiln starts and again when the game's resources start), kiln.vfx hooks
the entry of `VfxInitResources`. There, when the game has built its table and before it lists a VFX (state 0), it reads what the
table really holds: the smallest of its count limit, record capacity, pending bits and map slots less one and, for a table larger
than the game's own, of the records its code allocates and fills. The hook goes in before the five values are written: when it
cannot, they are not written. It stays for the session, because each new renderer's table is read again; every other call returns
at once. kiln.assets lists the mods' VFX to the game only up to that number, by whole mods (a mod the start requires first), with
one line for each mod left out, and the budget reports it.

kiln.log says one of these, once: a start whose table was read says it then, every other one when the game's resources start.

```text
vfx: the game's effect table holds 4096 (2048 without Kiln): 1611 the game's, 2485 for mods
vfx: the game's effect table holds 2048: 1611 the game's, 437 for mods (Kiln makes it 4096 when mods need more)
vfx: the larger effect table is off: <why>; room for 437 mod effects
```

It needs all of: a game client; the build record has `caps.vfx.expansion_sites` qualified (client 27410447); the guard is on; the
hook at `VfxInitResources` can be installed; `"expandedRoom"` in `kiln/config/vfx.json` is not `false`. The capability row
`vfx.expanded_room` says which is missing; the hook is tried, and so missing, only in a start that needs it. No failure here stops the start, and none lets the game register more than its table
holds.

- **Another loader that changes the same values.** Before Kiln: the values are not the stock ones, so Kiln writes nothing, and mods
  keep the room of the game's own table (437) also where that loader's is larger. After Kiln: what the reading finds counts, not
  what Kiln wrote. A larger effect data store has room for as many effects as the table either way, 4,096 at most.
- **Another loader's own VFX.** What it adds to the game's archive counts when Kiln decides on the table. What is left for mods
  is settled when the game's resources start: if its VFX took the last places, the effects put last are refused one by one, each
  with its own line.
- **A dedicated server** has no VFX table and builds no VFX. It takes what the larger table holds: Kiln.Blocks refuses blocks past
  2,485, kiln.assets raw VFX resources past 4,096 with the game's own.
- **A joined client whose table is the smaller one** refuses the mods that don't fit. Their effects don't show there, whoever
  plays them (the guard drops an unknown one); nothing else changes.

With the larger table, what counts loaded effects by table index or by number follows it: a store for effect data that Kiln
makes bigger gets room for 4,096 effects at once (the game's is 2,048; [docs/re/vfx.md](../../re/vfx.md) 11), as many effects can
wait to be held, and the lines about the store (ready, late, no room) cover every index.

`KILN_VFX_TEST_LIVE_LIMIT=<n>` lowers the number read, never raises it, in a start that reads one: for tests of the trimmed list. Not established: an effect
at index 2,048 or above has not been played in a running game ([docs/re/vfx.md](../../re/vfx.md) 4.3.3).

## The resource budget (since 0.2.0-dev.29)
The game's VFX system holds a fixed number of VFX resources: its count limit, 2,048 on the game client 27410447, of which the
game's own 1,611 leave 437 for all mods together, and 2,485 in [the larger table](#the-larger-table-since-020-dev3329). Effect meshes share a fixed memory too: about 20 KB for all mods together there. One more than the limit aborts the game, so Kiln's builder refuses a mod that
would not fit, at the start ([vfx-cook.md](vfx-cook.md)). A mod can read what is left and define a VFX with an answer:

```csharp
var budget = Vfx.ResourceBudget;                     // client, any thread: a CapacityQueryResult
if (budget.Ok) Log.Info($"{budget.Budget.Available} VFX left of {budget.Budget.Capacity}");

var r = Blocks.Define("frost_burst", new VfxBlock { Particles = [ /* ... */ ] },
    new DefinitionRegistrationOptions(DefinitionTiming.AllowNextStart));   // client, tick thread (OnLoad)
// r.State: Registered (in the game now, 1 slot), AcceptedNextStart (stored, there from the next start, 0 slots) or Refused
// (r.Code and r.Reason say why). Blocks.GetVfxRegistration(r.RegistrationId) reads the answer again later.
```

- **The budget.** Its numbers say what fits **from the next start on**: the game lists its VFX once, before mods load, and the
  table is made larger only at a start whose mods need it. `Capacity` is the larger of what the running table takes (the count
  limit kiln.vfx reads from it, `sys + caps/vfx.map + caps/vfx.map_limit_relative`, sigdb `client.d/vfx.json`, and no more than
  kiln.assets lists up to) and 4,096 while the larger table is possible. `Expanded` says the table of the running start is the larger one. `GameUsed` is the game's own
  VFX (counted in its archive at the start), `KilnUsed` Kiln's VFX of loaded mods that the table holds with the bytes Kiln
  served, `Reserved` the rest of the table: Kiln's VFX of a mod that is no longer loaded (they stay until the process ends; back
  to `KilnUsed` when the mod loads again) and other loaders' resources (the table's count less the game's and Kiln's). New VFX accepted for the next start
  and in-flight definition writes also reserve their new GUID's place in `Reserved`, each GUID once; a failed write or unload releases it. An accepted
  definition that loses its place (the larger table turned out off, or the table holds more of another loader's than was known) is refused
  with `CapacityExceeded` and its own reason, the latest first, so `Available` reads 0 and not null. The file I/O holds no snapshot lock, so observation,
  budget reads and world stop can continue. NotReady replies retain the shared zero-count contract. The
  table is read on the FxController update (the thread the game makes its own VFX calls on), at the first update of a client
  world and every 30 updates after; a read of the budget copies that snapshot, never the game's memory. Before the first
  reading (the main menu has no FxController) it is `NotReady` with no counts; `UnknownExternalUsage` when the game's count
  could not be read from its archive; `AccountingMismatch` when the counts do not add up or a Kiln resource cannot be verified. The record walk checks the
  map value against the resource-table capacity and rechecks the table descriptor before copying. A served-size above the
  fixed 1 MiB sanity bound is not copied; this bound is not a measurement of a game allocation's length.
- **Defining with an answer.** The game lists its VFX once, before any mod loads. So a VFX is `Registered` in this process only
  when this start built that block with that content (from the mod's blocks files, its baked file, or a definition stored at an
  earlier start) and kiln.vfx found it in the game's table, by a read of the GUID map (never `vfx/Resolve`, which would acquire
  the resource), with the bytes it served, while the system's state is 2 (ready).
  `RequireRegistered`: otherwise refused, nothing stored: `RegistryClosed` (a new VFX, or a changed one), `NotReady` (built at this
  start, the table not read yet), `GameRefused` (not in the game's table, or other bytes under its GUID), `CapacityExceeded`,
  `OwnerInactive`, `IdCollision`. `AllowNextStart`: when only the moment stands in the way, the block is written whole (a temporary
  file and a rename) to `kiln/data/vfx/pending/<mod>/<name>.json` with its registration id, and the next start builds it before the
  game lists its VFX, checking it against the limit again: `AcceptedNextStart`, 0 slots. A new VFX that would not fit (what the
  table holds now, the new VFX accepted in this process, and this one, over the capacity; before the first reading, the game's own
  and the start's built VFX against that capacity) is `CapacityExceeded` and never stored. The pending folder of
  a mod is read only for mods in the load order, so a stored definition of a mod that is gone or switched off is never built.
  VFX replay inspects at most 16,384 directory entries and 4,096 JSON files (one VFX or one material each) across the pass, with
  64 KiB per file and 32 MiB in total. Encountered excess files are named once in kiln.log and left unread; links/reparse points are refused
  using the cooker's final-handle containment checks. Both definition paths refuse to persist a larger pending file. The
  shared writer's stronger containment and durability work is separate; these bounds do not claim power-loss durability.
- **Receipts.** `RegistrationId` is UUIDv5 over the mod, the kind, the VFX's GUID and the SHA-256 of its definition (keys sorted).
  The same definition again answers the same and writes nothing. `Blocks.GetVfxRegistration(id)` says what became of it since:
  registered once the table was read, `Retained` with `OwnerInactive` for a mod that is no longer loaded (its slot still taken),
  `Superseded` when a later definition of the block replaced the stored one, `NotFound` for an id this process does not know. A
  definition stored at an earlier start is known again at this one, from its file, and says what this start made of it.
- **Events.** `CapacityChangedEvent` (`Quota` `vfx.budget`) and `DefinitionRegistrationChangedEvent`, posted at a later step and
  only while something listens (the receipts a mod's calls of this process made are read again every 25 steps when the budget's
  revision rose).
- **Capabilities.** `vfx.budget` and `blocks.vfx_registration`, reported by kiln.vfx with its table: available when this build
  can read the count limit (and, for the second, compare a resource's bytes); `symbol-missing` when the sigdb constants did not
  resolve; `faulted` when the guard turned off or Kiln's VFX are not built this session (no kiln.assets, the particle layouts
  changed). Without kiln.vfx (a dedicated server has no VFX) the rows read `service-missing`, and a member throws
  `KilnUnavailableException` naming its row; an older kiln.vfx: `service-older`.
- **Not run in a game client.** The ledger runs in host tests and on a simulated game; no real VFX table was read with it. The
  fixture is `vfx-test`. Run `17-vfx-budget.before` at the first start: it requires the exact red/green/blue definitions still
  AcceptedNextStart with zero slots and the fourth definition refused. It records process/receipt identities and the baseline
  Kiln count, then ends as Skip, never Pass. Quit to the desktop and restart with the same profile and fixture. Run
  `17-vfx-budget.after`: missing first-part evidence cannot run the proof; the same process, changed fixture receipts or a count
  other than exactly three more Kiln slots fails it. Each exact definition must now be Registered with one slot, the player
  must judge all three coloured bursts, and the budget must stay unchanged after playing. Both parts have separate catalogue
  entries, so an earlier single-part Pass cannot complete this proof.

## How many effects run (since 0.2.0-dev.33.28)

The resource budget above is about the effects that *exist*. This is about the ones that *run*: three pools on each game
client, which `Vfx.Usage` reads.

| Pool | What is in it | How many | When it is full |
|---|---|---|---|
| `Effects` | effects and sounds that game objects and mods play | 8,192 | nothing more starts |
| `Instances` | visual effects in the world | 8,192 | nothing more starts |
| `Simulating` | the visual effects the graphics card simulates | 1,024 | what matters least to the camera is dropped first |

Each has `Running`, `Max` and `Peak` (the most Kiln read at a frame since this world loaded). The numbers in the table are read
from the game, not written into Kiln. None of the three ends the game when full. `Usage` is null on a dedicated server, at the
main menu and on a game build where Kiln does not find the pools. With pool counting enabled, 600 consecutive failed reads
produce one warning per world in `kiln.log` starting with `vfx: the game's effect pools`.

```csharp
if (Vfx.Usage is { } use && use.Simulating.Running < use.Simulating.Max * 3 / 4)
    Vfx.PlayOn(dust, horse, Slot.FootL);                            // the extra dust only while there is room
if (Vfx.Usage is { } now)
    Log.Info($"effects {now.Effects.Running}/{now.Effects.Max}, at most {now.Effects.Peak}; simulating {now.Simulating.Running}/{now.Simulating.Max}");
```

Where the numbers are was read from the game's code, on every client build Kiln knows. Up to 0.2.0-dev.33.36 `Usage` could stay
null in a running world: Kiln also read the game's own peak of `Effects`, which the game never gives a start value. Kiln counts
that peak itself now. Nobody has reported these numbers from a running game yet.

## Draw distance on this client (since 1.0)

A draw range applies to every instance of one effect, including a copy with its own id.
This example shortens the range of the cloud around a Shroud Root. The effect keeps running.

```csharp
var cloud = VfxId.Of("569d4687-8ca9-4d06-ace8-5b1ee4a52134");
if (Vfx.DrawDistance(cloud) is { } range && range.Game.Max > 1)
{
    bool queued = Vfx.SetDrawDistance(cloud, 0.01f, 0.02f);
    // When the view ends, use Vfx.ClearDrawDistance(cloud).
}
```

Distances are metres. The first is where fading starts and the second is where drawing ends.
A successful set queues the change, even while the resource loads. A read returns null until
the game has loaded it. `Game` is the unmodified pair, `Shown` the current pair, `Wanted`
the most recent request and `OwnHold` your mod's request. The renderer applies the latest
request. Clearing it or unloading that mod reveals the preceding one. Leaving the world
ends all holds. These calls have no effect on the server or other players.

## In the asset registry (0.2.0-dev.32 round 3)

Every VFX resource kiln.vfx serves (a mod's built block, its materials and textures) is a layer of kiln.assets' asset registry
([assets.md](assets.md), "The asset registry"), owned by kiln.vfx for the mod named on it. Each block is
also an asset of its own, `<mod>:vfx/<block>` (kind vfx), declared through kiln.assets `ref_declare` when the boot build serves it
and when `define_json` / `define_vfx_result` answers (state `registered`, or `pending: registered from the next start`); the VFX
resource it is served as lists it in `usedBy`. registry.json's `assets` member shows both. A play (`play`, `stop`, `set_param`,
`bind_guid`) is a per-call effect of its owner (`stop_owner` on the owner's revoke), not a registry entry (owner decision 4);
its client-side Gate kind is the client lane's (G15).

## Threads
`FxUpdate` runs on the client world's thread (measured). The queue runs inside it, with the access rights the game's own FX calls have. Nothing in the VFX path takes a
lock, so a call from anywhere else could corrupt its free lists. Mods never call the game directly.

## Testing
No client needed:
```sh
native/services/vfx/tests/run.sh [real-guids.txt [real-resources.txt]]   # the queue, the guard's logic, on a host compiler
python3 tools/sigport/sigdb_check.py sigdb/symbols/client.json <enshrouded.exe>
# A lab server: relay and the service being absent
mods/tests/vfx-test/fixtures/relay_client.py --port <labPort> --lab <lab dir>   # compares every kiln:vfx message byte by byte
# The same lab with kiln/config/vfx.json {"sim": true}: the whole path from Kiln.Vfx to a simulated game
# {"testFailSoft": true}: the real game layer on an exe where no signature resolves
```

### What else the game draws
`kiln/config/vfx.json` `{"trace": true}` (or a number of seconds, default 3) logs every VFX instance the game creates within that time of a play
from Kiln, at most 400 lines:
`vfx: trace: the game created <guid>, the VFX's own defaults, 12 ms after Kiln's last play, from +1f3c9f5 +2a1c9f …`. `Kiln` or `the game` says whose play
it was, a parameter block shows its first 16 bytes, and the addresses are the game's code that asked for it. For telling an effect of a mod from
something the game draws next to it. Remove the setting afterwards.

### Manual test
`mods/tests/vfx-test` on a client; lines `vfx-test: PASS|FAIL` in `kiln.log`. Each case is on a key and on `/vfxtest <case>`:

| Key | Case | You should see | `kiln.log` |
|---|---|---|---|
| Ctrl+1 | A game VFX 5 m ahead | The explosion | `vfx: #N play … at … -> handle 0x…, instance 0x…`, `PASS case 1: it ended by itself` |
| Ctrl+2 | A GUID nobody registered, through Kiln's check and both guards | Nothing; the game keeps running | `PASS case 2: …` three times, `INFO case 2 done` |
| Ctrl+3 | A flame on the right hand for 5 s | It walks with you, then stops | `… on entity 1 slot 8 …`, `PASS case 3: attached` |
| Ctrl+Shift+3 | Parameters, then a loop stopped immediately | A blue explosion; 3 s later a flame for 3 s, gone at once | `PASS case 3b: …` |
| Ctrl+4 | An effect built from `blocks/vfx.json` | Red squares fly up and fade | `PASS case 4: red_burst plays` |
| Ctrl+Shift+4 | The same effect on a game module | Tells a data fault from a shader fault when Ctrl+4 shows nothing | `PASS case 4b: …` |

## The contract (dev.27)

Kiln.Vfx follows [the API contract](../modding/contract.md) as far as it applies: its play calls never throw for a missing capability
(they return `VfxHandle.None`). Since 0.2.0-dev.29 `Vfx.ResourceBudget` carries `[RequiresCapability("vfx.budget")]`,
`[ClientOnly]` and `[AnyThread]` (above).

- **Capabilities.** In the game client: `kiln.vfx` and `vfx.play` (and `kiln.screen` for screen effects), and since
  0.2.0-dev.32.12 `vfx.move` for `Vfx.Move` (`Vfx.MoveAvailable`). On the server
  side: `vfx.relay` (managed, session, refreshed every 25 steps) says what `Vfx.Available` says there: available while
  a Kiln client with the `kiln:vfx` channel is connected (or this host's own client can play), pending while nobody
  listens, unavailable without the channel (`needs kiln.net`), `wrong-side` in a client that only joined.
  `screen.relay` is the same for `ScreenEffects.Available`, where an open `kiln:screen` channel is enough.
- **Threads.** `State`, `IsPlaying`, `Info`, `Status`, `StatusJson` and `ScreenEffects.IsPlaying` / `Status` are
  `[AnyThread]`. The play, stop, set and move calls carry no thread attribute: any thread in the game client, the tick
  thread on the server side (the relay).
