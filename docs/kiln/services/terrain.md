# Kiln.Terrain: bounded terrain overlays

A mod declares a bounded patch of ground (an ore vein, a mound, a tunnel, a small dungeon shell) and Kiln applies it
**once per world**, over several ticks, remembers who owns it and at which version, and protects recorded plans against writing over what
players changed afterwards. Without history it uses a presence heuristic, with the limits below. The cells are ordinary world edits made through [kiln.build](build.md): the game saves
them and sends them to every client like a player's own digging, so vanilla clients follow.

| Layer | File |
|---|---|
| Managed | `managed/services/Kiln.Terrain/` → `kiln/host/Kiln.Terrain.dll` (`Terrain`, `TerrainPatch`, events) |
| Native | none: the library calls `Kiln.Build` and `Kiln.Saves` and adds no engine entry |
| Sample | `mods/samples/OreVein` |
| Test | `mods/tests/terrain-overlay-test` (four boots), `managed/tests/Kiln.Terrain.Tests` |
| Evidence | `docs/re/build.md` |

## Using it

```csharp
// a 3 m mound, added on top of the ground, once per world
var heights = new float[16 * 16];
for (var z = 0; z < 16; z++)
for (var x = 0; x < 16; x++)
    heights[z * 16 + x] = MathF.Max(0, 6f - MathF.Sqrt((x - 7.5f) * (x - 7.5f) + (z - 7.5f) * (z - 7.5f)));
var corner = Build.CellOf(position);
var mound = new TerrainPatch("mound", 1, new CellBox(corner.X, corner.Y, corner.Z, 16, 6, 16),
    new TerrainHeightfield(heights, Fill: 1, Mode: TerrainHeightMode.AddOnTop), [new TerrainPaletteEntry(1)]);

var report = await Terrain.Inspect(mound);          // what would happen; writes nothing
var result = await Terrain.Apply(mound);            // bounded units across ticks; may need adoption
if (!result.Ok) Log.Warn($"mound: {result.State}, {result.Reason}");
```

Call it from mod code on the tick thread, on the server side (a dedicated server, or the world a player hosts; both are on since
0.2.0-dev.29, with hosted behavior still unconfirmed). `Apply` waits for the world to run, so a mod may call it from `OnLoad`. The sample
`mods/samples/OreVein` does both shapes: a heightfield from C# and a voxel volume from `vein.json`.

## The biome of a place (since 0.2.0-dev.31.33)
`Biomes.At(position)` says which of the game's biomes a place is in (`Biome`: `Default`, `Grassland`, `Desert`,
`Wetland`, `Steppes`, `Deepforest`, `ColdHeights`, `TallTrees`, `AncientLand`, the game's own `keen::Biome` names), or
null off the map. It works on a dedicated server, in a hosted world and on a joined client alike: the biome map
(`keen::BiomeMapResource` `509feadb…`, 1280 x 1280 cells of 8 m, [docs/re/build.md](../../re/build.md)) is the same game
data everywhere. `Biomes.Extent` returns the map's corner, cells and cell size (`null` when unavailable), and every
member on `Biomes` may be called from any thread (height does not matter).
Since 0.2.0-dev.32.16, each raw cell is translated through the running game's `keen::Biome` names with a cached mapping, keeping the public `Biome` numbers stable. An unnameable or ambiguous cell throws `KilnUnavailableException` with the reason for that answer only: other named cells, the map and its extent remain available.

**Capability `terrain.biome_map`.** The 1.6 MB biome map is read once per game session through kiln.assets on demand,
only when a mod first calls `Biomes.At`, `Biomes.Available` or `Biomes.Extent`, so sessions that never ask for biomes
do not pay the read. Until that first call, `terrain.biome_map` stays `pending` (`session`: "the game's biome map is
read at the first Biomes call"), and `Capabilities.Is("terrain.biome_map")` is false. Calling `Biomes.Available`,
`Biomes.Extent` or `Biomes.At` triggers the read and flips the row to `available` for the rest of the session, or to
`unavailable` (`service-missing` with the cause — missing kiln.assets, resource not loaded, or an unrecognized layout;
a failed read retries at most once every 10 seconds). Check `Biomes.Available` rather than gating the first read on
`Capabilities.Is("terrain.biome_map")`.

A read only: changing biomes (`terrain.biomes`) is not built. The game's region names (the
map's labels, a dungeon's name) are not biomes: `Places.At(position)` answers those (since 0.2.0-dev.31.35, Kiln.Blocks:
[places.md](places.md)).
```csharp
if (Biomes.At(villager.Position!.Value) == Biome.Wetland) Npcs.Say(villager.Entity, "My boots never dry out here.");
```

## Terrain damage (since 0.2.0-dev.32.37)

`Terrain.Damage(center, radius, strength, options)` blasts the ground once, the way a bomb's crater does: the game's own
terraforming runs on the sphere, so its hardness rules, drops and replication are the game's, and vanilla clients see it
like any crater. It is the crater of [`Explosions.Explode`](abilities.md#explosions-since-020-dev3237) without the explosion. Server side,
tick thread, from mod code.

```csharp
// a 4 m barrel-strength crater of the player's, kept over restarts
TerrainDamageResult r = await Terrain.Damage(pos, 4f, TerrainStrength.Barrel,
    new TerrainDamageOptions { Owner = player, Keep = true });
if (r.Refusal == TerrainRefusal.KilnZone) Chat.Tell(player, "That ground is protected.");
else if (!r.Ran) Log.Warn($"no crater: {r.Refusal}, {r.Reason}");
```

**How.** `Abilities.RunImpact` of the game's `Base_Terraform_Explosion` (program `ea4abbf1`: its own position, then the
`terraforming` native once) with `RangeTerraforming` = the radius, `DamageTerraformingSetup` = the strength and
`TerraformingType` = `Edit` written in before its first run, and `Owner` as the impact's `ImpactHierarchy` root and
permission check. Kiln never writes a voxel itself.

| Step | What | Refusal |
|---|---|---|
| 1 | Kiln's protection zones are asked about the whole sphere (`Gameplay.IsDeniedInSphere(actor, center, radius, Terraform, ...)`; the actor is `Owner` when it is a player, else `Gameplay.Unowned`). `RespectKilnZones = false` skips this and lets the impact through kiln.gameplay's own check until the game's answer is seen (at most 300 steps). | `KilnZone` (`ZoneId`) |
| 2 | The ground under the sphere is loaded (`Build.Load`, `LoadTimeout`, 10 s by default); without kiln.build nothing waits. | `NotLoaded` |
| 3 | The impact runs. With a player `Owner` the game checks that player: the right to terraform, and to build in a base the sphere touches. An unowned blast (no owner, or one that is no player) skips that check, as the game's barrels and mines do: it digs through bases. | `GamePermission` |
| 4 | `Keep`: `Build.Keep` over the sphere's box, so the crater survives a restart outside a base. | |
| 5 | The task ends with the game's answer to the call (`Confirmed`), a step or two later. Without the answer (observing natives is off) `Ran` is true and `Confirmed` false. | `Failed` (another error) |

- **Strength** (`TerrainStrength`): the damage per hardness category a cell takes, as the game's own blasts carry it.
  Presets are the game's: `Tnt` (3000, 2500, 2000, 1500, 25), `TntT3`, `TntT4` (very hard 50, 75), `Barrel` (6000, 5500,
  5000, 4500, 100), `Meteor` (3000, 2500, 2000, 1500, 100), `Mine` (4000, ..., 100), `SoftOnly` (200, 100, 0, 0, 0).
  A cell goes when the damage reaches its health (dirt 2 to 5, stone 5, rough wood 150, rough stone 250, granite 1,000,
  iron 2,000, gold 5,000), times the server's mining factor and the material class's modifier; `Unbreakable` never
  breaks. TNT removes stone and wood walls and barely touches iron or gold. Building blocks keep partial damage as
  cracks. Kiln.Rules' `DigDamage` and `DigRadius` never scale a blast: they are a player's own tools.
- **Kinds** (`TerrainEdit`): `Remove` (a crater, the default), `Flatten`, `FlattenHorizontal`, `OvergrowthAdd` /
  `OvergrowthRemove`, `DecayAdd` / `DecayRemove` (cosmetic paint); the game's own kernels, by its `TerraformingType`
  names. The game's answer says whether its kernel changed anything, and `Reason` passes it on ("Remove done at ..." or
  "... ran at ..., but the game changed nothing there"). Lab (12-11, server 27235125): `Remove` digs and `DecayAdd` is
  answered done; `Flatten`, `FlattenHorizontal` and `OvergrowthAdd` ran, were answered ok and changed nothing, on open
  ground with the centre at the surface over a crater and 1 m under untouched ground (the rake's levelling likely needs
  what a player's tool program gives it); check `Reason` before you rely on them. A `Remove` blast whose five damages
  are all 0 (a `default` strength) could never dig, so it is an `ArgumentException`; the other kinds may carry no
  damage.
- **Limits.** Radius 0.25 to 8 m (`Explosions.MaxRadius`; 16 with `AllowLargeRadius`): the work grows with the cube of the
  radius (2.5 m: about 520 cells, 8 m: about 17,000). Per mod and server step 8 blasts start (`Explosions.TerrainBlastsPerTick`,
  shared with `Explode`'s craters); the rest wait in order, 256 at most (`Explosions.QueueLimit`), then `Budget`.
- **Capability**: `kiln.abilities` (the runner). The zone check needs kiln.gameplay, the loading and keeping kiln.build;
  without them those steps are skipped.
- **Lab** (`mods/tests/explosions-test`, server 27235125): a 2.5 m `Tnt` blast took the sphere's matter from 135,660 to
  9,240 with the game's answer seen; inside a zone that denies terraforming it was refused before anything spawned
  (`KilnZone`), and with `RespectKilnZones = false` it dug; a zone that allows admins let the admin bot's blast dig and
  still refused an unowned one.

## What it cannot do
- **Take ground away again.** `Forget` and removing the mod do not undo the cells; indefinite retention through vanilla saves outside bases has not been established. A plan that should be reversible keeps
  what it replaced itself (`Build.Read` before, `Build.Write` after), or uses `Transient` (gone after the next restart,
  see below).
- **A mod's own materials.** A palette names the game's materials only (1 to 116, 128 to 212). Materials a mod adds
  with Kiln.Blocks get their cell number per world (117 to 127 for terrain, 213 and up for building blocks) and a
  player without the mod has no look for them, so an overlay refuses those numbers with `ArgumentException`. Such
  cells can still be written with `Kiln.Build` directly by a mod that requires itself on clients.
- **See another mod's plan when that mod is not loaded.** The ledger is the owning mod's world data (see "The
  ledger"). Two mods that are both loaded never write one block; a mod added later can write over the ground of a
  mod that was removed.
- **Prove ownership from terrain alone.** Matching cells can be natural or player-made; excavations can erase
  signs of an earlier overlay. Unknown history uses the 25% presence heuristic below. Removing more than 75% of
  the measured overlay can make it look absent and allow a refill; naturally matching cells can require adoption.
- **Large landscapes.** A region is at most 128 m across and 1,048,576 cells; every block it touches is saved in
  full (1 KiB before packing) and sent to every player near it like any edit. Baked terrain (replacing the shipped
  tiles before the world loads) is not built: `terrain.baked` is off. Its offline groundwork is tools and tests only,
  and nothing of it reaches mods: a tile codec, a checker that all 18,964 shipped tiles pass, and a lab-only
  qualification pack (`kfc.py terrain`, [docs/re/build.md](../../re/build.md) section 9).
- Signed-distance sources, a blend of a heightfield with the ground, props and encounters: not in this version.

## Game tests
| Check | What it settles | State |
|---|---|---|
| `19f-overlay-client` | an overlay on a world a player hosts, and as a joined player sees it: appears, collides, digs, survives a reload | unconfirmed real-game check |
| `19f-terrain-client`, `19f-derived-companions` | a cooked terrain tile on a real client (the baked route's qualification) | open on a client; on a dedicated server a Kiln-written tile and a reused shipped tile read back cell for cell (`mods/tests/terrain-tile-test`, 8 PASS in a lab, 2026-11-27); no client fixture yet |
| `19f-base-exposure`, `19f-outer-tile` | removing a saved block; ground outside the shipped extent | deferred: no qualified primitive |

## Contract

This section is the contract of the overlay API. The engine facts behind it: a saved edit is a whole 8x8x8 block of
cells, an edited block hides the base terrain under it for good, and nothing can delete a saved block again.

### What a patch is

```csharp
public sealed record TerrainPatch(string Id, int Version, CellBox Region, TerrainSource Source,
    IReadOnlyList<TerrainPaletteEntry> Palette, TerrainPersistence Persistence = TerrainPersistence.Kept);
```

- `Id`: the plan's name inside the mod: 1 to 64 characters of `a-z`, `0-9`, `.`, `_`, `-`. `Version`: 1 or higher.
- `Region`: the box of cells the patch may touch (cells are 0.5 m; `Build.CellOf` converts a position).
- `Palette`: what the source's numbers mean. Entry `n` of the list is palette number `n + 1`; **number 0 always
  means "leave this cell as it is"**.
  `TerrainPaletteEntry(byte Material, byte Fill = 255)`: `Material` 0 is air (the cell is dug out, `Fill` must be 0
  or 255 and is ignored); 1 to 116 is a terrain material of the game; 128 to 212 a building-block material. 117 to
  127 and 213 to 255 are refused: a vanilla client has no look for them. `Fill` 1 to 255 for matter (255 solid).
- `Source`, one of:
  - `TerrainVoxelVolume(byte[] Cells)`: one palette number per cell of `Region`, x fastest, then y, then z (the order
    of `CellBox.Index`). Length must equal `Region.Count`.
  - `TerrainHeightfield(float[] Heights, byte Fill, TerrainHeightMode Mode = Replace, byte Surface = 0,
    int SurfaceDepth = 0)`: one height per column of `Region` (x fastest, then z; length `SizeX * SizeZ`), in cells
    above the region's floor, 0 to `SizeY`. `Fill` and `Surface` are palette numbers (`Surface` 0 = none); the top
    `SurfaceDepth` cells of a column use `Surface`. A fractional height fills the top cell partly.
    `Replace`: below the height the column becomes matter, above it air, up to the region's top.
    `AddOnTop`: only cells that hold less matter than the patch wants are written; nothing is dug.
  - A signed-distance source is not declared in this version.
- `Persistence`: `Kept` (saved with the world, recorded in the ledger) or `Transient` (no ledger record and no
  save region of its own; it may be applied again whenever the mod asks). A transient overlay is gone after the next
  restart: where the game's save writes its cells anyway (inside a player base, or in a 32-cell chunk another, kept
  edit keeps), kiln.build puts back what was there before at the next start (`BuildFlags.Transient` in
  [build.md](build.md)). A cell someone changed since keeps that change.

The same shape in JSON (`TerrainPatch.FromJson`, `ToJson`); a byte array is base64:

```json
{ "id": "copper-vein", "version": 1,
  "region": { "x": 6040, "y": 1800, "z": 3100, "sizeX": 16, "sizeY": 8, "sizeZ": 16 },
  "palette": [ { "material": 12 }, { "material": 0 } ],
  "source": { "kind": "voxelVolume", "cells": "<base64>" },
  "persistence": "kept" }
```

`"source": { "kind": "heightfield", "heights": [..], "fill": 1, "mode": "replace", "surface": 2, "surfaceDepth": 1 }`.
An unknown `kind`, an unknown property or a wrong length is an `ArgumentException`.

### Limits

| Limit | Value | Why |
|---|---|---|
| Region, per axis | 256 cells (128 m) | "bounded": one tile across at most |
| Region, cells | 1,048,576 | a quarter of kiln.build's largest single write; bounds the ledger |
| Region, position | inside the voxel grid, Y from 0 to 8191 | reads outside the grid report "ready" and return air |
| Palette | 1 to 255 entries | a cell's number is a byte |
| Kept plans per mod and world | 64 | bounds the mod's world data |
| Cells per tick (`TerrainApplyOptions.CellsPerTick`) | default 32,768; 512 to 262,144 | an upper limit for this call; it cannot raise the shared host allowance |
| Shared host allowance per server step | 4,096 write cells; 32,768 read cells; 2 ms of admitted work | every mod's Apply, adoption and Inspect shares the session budget, including conservative allowances for native internal reads and streaming probes |
| Production work unit | at most one 8³-cell block (512 cells) | bounds an indivisible engine call; the per-call limit can only lower work, never raise the host budget |

Terrain work is admitted in FIFO order. Native transient recovery spends the same allowance through the
appended kiln.build budget API. Recovery attempts one 512-cell block on alternate steps, leaving regular
opportunities for queued plans even if a recovery call overruns the time threshold. Large journals therefore
restore gradually; old worlds can take many ticks to settle. When a cell allowance or the elapsed-work limit is exhausted, the operation
continues on a later tick; synchronous tile reads and probes do not let Inspect bypass this. Forget only changes
ownership metadata and uses no cell allowance; restoration is refused because original cells are not stored.
The 2 ms limit is cooperative: it stops further admission after a unit completes and cannot interrupt an engine call.
A single call, source lowering, storage I/O, or user callback can exceed it. The earlier idle-server measurement of
42 ms for 32,768 cells motivated the much smaller 512-cell units; a host frame-time guarantee still requires the
real-game checks. No client benchmark is claimed.

Batches run in a fixed order (z, then y, then x). With the shared host allowance a batch is one work unit (at most 512 cells), and as many run in a server step as the allowance and your own `CellsPerTick` admit (a 32,768-cell patch alone on the host takes about eight steps; in 0.2.0-dev.28 it was one batch in one tick). The same patch gives the same batches and the same
cells on every machine (`AddOnTop` depends on the ground it finds).

### Apply

```csharp
[ServerOnly, TickThreadOnly, RequiresCapability("terrain.overlays")]
public static Task<TerrainResult> Apply(TerrainPatch patch, TerrainApplyOptions? options = null);
```

It waits for the world to run, then for each batch: asks for the tiles, reads the cells, records the intended
fingerprints, loads and writes through `Kiln.Build`'s guarded write (`Build.WriteIfUnchanged`: the cells it writes must
still be what the batch read, compared after the `BuildEditingEvent` handlers and right before the commit), checks
readback availability and raises `Terrain.Changed`. It is **not atomic**:
a patch is spread over ticks, and a cancel or a failure leaves the batches already written in the world. The result
says how many. A world stop or change ends the apply; a mod reload releases its running reservation so an explicit
apply from the new instance can resume the stored record.

`TerrainResult(bool Ok, string? Reason, TerrainState State, string Plan, int Version, long ChangedCells,
int Batches, IReadOnlyList<TerrainConflict> Conflicts)`:

| State | Ok | Meaning |
|---|---|---|
| `Completed` | yes | every batch is written |
| `NeedsAdoption` | no | unknown history and 25% to less than 100% matching addressed cells; no terrain written |
| `Adopted` | yes | current cells recorded without writing; original cells cannot be restored |
| `AlreadyApplied` | yes | this world has this plan at this version: nothing was read or written |
| `Conflict` | no | written except in the blocks listed in `Conflicts`; those were left alone |
| `Partial` | no | stopped (canceled, tiles did not load, a write was refused): `Batches` are in the world |
| `Refused` | no | nothing was written (`Reason` says why) |

`TerrainResult.PresenceShare`, `TerrainPlanInfo.PresenceShare` and `TerrainPlanReport.PresenceShare` are nullable
fractions from 0 to 1: the exact-match share when a decision used sampling. Results and plan info also expose
`InstalledWithoutProof`, retained in the ledger with the share for a below-bound automatic install. A null share
means no sampling decision was used. The result reason and the log give counts, the share and the heuristic limit.

`TerrainApplyOptions`: `InstallChoice` (default `Automatic`), `CellsPerTick`, `InBases` (default false: a block inside a player base's build zone is not
written and is listed as a conflict), `LoadTimeout` (default 20 s per batch; any wait above 0, and since 0.2.0-dev.32.18 one
longer than the clock's dates reach, such as `TimeSpan.MaxValue`, waits without an end: before, the apply failed with
`ArgumentOutOfRangeException`), `Cancel` (checked between batches),
`Progress` (`IProgress<TerrainProgress>`: batches and cells so far; progress is not a change event).

A bad patch (empty, too big, outside the grid, a height that is not a number, a palette number with no entry, a bad
id) throws `ArgumentException` before anything is read. A capability that is off throws `KilnUnavailableException`
naming it. Anything the game or a rule refuses is `Ok = false` with a reason.

### The ledger: ownership, versions and conflicts

For a `Kept` patch the calling mod's world data (`WorldData`, key `kiln.terrain.ledger`) holds one record per plan
id: version, region, a hash of the patch's content, whether the apply is complete, and for **each 8x8x8 block the
patch addresses** two fingerprints: the block's cells inside the region before the write and after it (SHA-256 of
the cell values, first 8 bytes). A block is on the world's 8-cell grid. A patch addresses a cell when its palette
number is not 0 (a heightfield: every cell of the region; added on top: the cells below the height); a block with
no addressed cell is not the plan's. The fingerprint covers all of the block's cells inside the region, so an edit
next to a vein, in the same block and inside the region, also counts as "changed": the rule errs on the side of
the player. Fingerprints for an attempted write are recorded before calling Build, using the intended result;
post-write callbacks cannot become part of the plan's recorded result. WorldData normally stages the ledger with the
world save, as `Build.PlaceOnce` does. An older sidecar generation is refused. A missing ledger is detected by Kiln's
witness of the plans (see "When the ledger is gone"): keep backups of the world and of `kiln/data`.

| Situation | What happens |
|---|---|
| No record, confirmed new-world session/provenance, or a legacy ledger with history | automatic first install; cells are recorded and written |
| No record or history, all addressed cells match | `Adopted`; record current cells without writing |
| No record or history, at least 25% but not all addressed cells match | `NeedsAdoption`; nothing written, one warning per plan/world/session |
| No record or history, less than 25% addressed cells match | install automatically without proof; record the measured share and `InstalledWithoutProof` |
| Explicit `InstallChoice = Adopt` | `Adopted`; current cells become the complete ownership receipt, no terrain writes or Changed events; original terrain cannot be restored |
| Explicit `InstallChoice = InstallAnyway` | install over current cells, accepting refill of player excavations |
| No record, but the witness has the plan from an earlier world file (the ledger was lost) | `Refused`: "ownership lost: …"; nothing is written or recorded (see "When the ledger is gone") |
| No record, and `Forget` left a tombstone for this id | a first install over whatever is there; the tombstone is used up |
| Same id, same version, same content, state `applied` | `AlreadyApplied` |
| Same id and version, other content | `Refused`: "content changed without a new version" |
| Lower version than recorded | `Refused`: a downgrade is never applied |
| Higher version | per block of the old record: the cells still equal its "after" → the block is this plan's and is written; anything else → the block is listed as `PlayerEdit` and left alone, and the plan gives up that block (later versions do not touch it either). Blocks the old version did not address are written as new. The record moves to the new version; the result is `Conflict` when any block was left |
| Record not complete (canceled, stopped, or a save fell between batches before a crash) | resumed: an attempted block that equals "after" is done; any other value is a conflict, including "before" (a player may have restored the original ground). Blocks never attempted may still be written |
| Corrupt or oversized ledger, or an older sidecar generation | refused without replacing stored data; `Applied` returns an empty list and `Forget` returns false, with a warning in the log |
| A block is addressed by a kept plan of **another mod** known in this session (applied, or being applied) | `Refused`, naming that mod and plan; nothing is written |
| The same plan is being applied already | `Refused` |
| A block lies in a player base and `InBases` is off | that block is listed as `BaseZone` and left alone |
| A block's cells change while its batch is being written (another mod's `BuildEditingEvent` handler edits them, or anything between the batch's read and its commit) | kiln.build's guard refuses the write; the batch is then written block by block, and a block whose written cells changed is not written at all: listed as `PlayerEdit` and given up. The batch's other blocks are written. The guard compares the cells the batch writes; a changed cell it does not write (added on top: a cell already full) stays as it is, and the block's recorded "after" then no longer matches, so a later version leaves it alone |

`TerrainConflict(TerrainConflictKind Kind, CellBox Block, string? Owner)`; kinds `PlayerEdit`, `OtherPlan`,
`BaseZone`.

Rules that follow from the engine:
- **Removing a plan does not restore the ground.** `Terrain.Forget(id)` drops the record (the plan no longer owns
  its blocks), takes the plan out of Kiln's witness and leaves a tombstone in the ledger (the id and when), so the next
  `Apply` of that id is a first install over whatever is there, of any version, and not taken for a lost ledger; that
  apply uses the tombstone up. A ledger keeps 64 tombstones per mod and world (past that the oldest goes). The cells
  stay. Nothing can delete
  a saved block through this API; this does not guarantee indefinite retention through vanilla saves outside bases.
- **Removing a mod does not undo its ground.** Later vanilla retention outside bases remains unconfirmed. Its ledger is in its own world data, which
  no other mod can read: another mod's plan over the same blocks is refused only while the owning mod is loaded and
  has used `Kiln.Terrain` in this session. (A ledger shared by all mods needs a world bundle of Kiln's own in
  Kiln.Saves: about half a day, not in this version.)
- A fresh plan with history writes without knowing whether a player dug there before it. Without history it
  samples first; the heuristic can miss a heavily excavated overlay. Upgrades, resumes and edits during a batch
  remain guarded by fingerprints and compare-before-write.
- `Terrain.Applied` lists the calling mod's records in this world. `Forget` returns false while that plan is being
  applied, so it cannot discard the receipts of a running write.

### When the ledger is gone

The ledger is the mod's bundle in `kiln/data/worlds/<world id>/`; the witness is
`kiln/data/kiln.terrain/<world id>/<mod id>.json`. Neither travels inside the game's `.ksd` file. A missing
ledger and witness do **not** prove a first installation. Copying only the save, including Steam Cloud transfer
to a second PC, uses the same presence check as adding Kiln and a new terrain mod to a long-played world.

A confirmed new-world load allows automatic first installation: a known slot whose world file is absent,
corroborated by readable engine identity fields with revision zero and no GUID. An unknown path, unreadable
header/identity, dangling link, or missing Steam mirror for an existing engine identity is not proof. Kiln.Saves
retains the fact through that session's first save; the ledger preserves it for later sessions.

A **legacy ledger** with an **absent provenance field** counts as history of that world: a plan it does not record
installs as in dev.28. Absence is preserved when that ledger is written again. A ledger created by dev.29 is marked
at creation, even if the first call only inspects or needs adoption: `EstablishedInNewWorld: false` means unproven;
`EstablishedInNewWorld: true` means new-world provenance. Explicit false stays unproven on later sessions,
including after another plan was successfully installed. It is never mistaken for the older absent field.
Existing receipts, recorded adoptions and deliberate Forget tombstones keep their existing decisions.

With no history, Automatic reads every addressed target cell **before any terrain write**, through the shared
budget. It counts exact voxel-value matches, excluding explicit **leave padding** (volume index 0, and cells above
an AddOnTop height). Explicitly addressed air still counts. There is no marker that distinguishes other background
cells or a material mound from naturally identical ground, so all remaining addressed cells are measured:

- **100% equal:** already present; adopt current cells without writing, returning `Adopted`.
- **At least 25% and less than 100% equal:** partly present; return `NeedsAdoption`, no write. The result and log
  report the measured share and the choices below.
- **Less than 25% equal:** treat as absent and install, recording the share and `InstalledWithoutProof`.

The **25% bound is conservative evidence, not proof**. A plan can combine carving, material fill and air; counting
only changed-from-original cells is impossible without the lost original terrain. Excluding declared leave cells
avoids dilution by padding. Requiring a majority would miss overlays with half their material excavated, so the
lower quarter bound protects more excavated plans while still allowing an absent ore vein or fill in open air.
A mound of earth on earth or a mostly-air box can naturally meet this bound: naturally matching cells can require
an explicit decision even on a first install. **Removing more than 75% of the measured overlay can make it look
absent and cause it to be written again.** A nine-tenths excavation is explicitly outside this protection.

A surviving older witness still refuses known lost ownership before sampling; an unreadable witness is refused
without replacement. A witness entry at this revision or a newer one does not alone prove a fresh world.
Sampling decisions are logged once per plan/world/session, naming the plan, world, measured share and limit.
Transient patches and the explicit choices are unchanged:

```csharp
// Record what exists now, including excavations; write no cells.
var adopted = await Terrain.Apply(patch, new TerrainApplyOptions {
    InstallChoice = TerrainInstallChoice.Adopt
});
// Or deliberately accept possible refill of player edits.
var installed = await Terrain.Apply(patch, new TerrainApplyOptions {
    InstallChoice = TerrainInstallChoice.InstallAnyway
});
```

Adoption returns `Adopted` with a reason explaining that original terrain cannot be restored. `Applied` exposes
`TerrainPlanInfo.Adopted`; later versions still use normal fingerprint conflict checks. An interrupted adoption
resumes reading, never silently becomes an installation. `Forget(id)` releases ownership and leaves terrain;
`Forget(id, restoreTerrain: true)` returns `Refused` with the missing-original-cells reason and keeps ownership.
This refusal also applies to ordinary overlays: no original-cell restore primitive exists.

Moving a save **with its matching WorldData sidecar generation** preserves the ledger and existing receipts even
if other Kiln data is absent. The sidecar is itself under `kiln/data`; it is not an extra field in the game save.
Moving only the witness/other Kiln data without the ledger refuses known lost ownership; unknown plans use
the presence check. Keep the complete matching `kiln/data` or a Kiln backup with the save: the kept-region list and
transient journal are separate and are needed for retention outside bases and transient restoration. A ledger
alone does not recreate a missing region list. With neither record, sampling may authorize an automatic write
below the bound, with the excavation limit described above.

The first-save witness remains defense in depth, not proof required for automatic installation. If a crash loses
both records, the surviving save uses the presence heuristic and its limits. Actual snapshot/save ordering remains
a real-game check; sampling does not establish crash consistency.

### Inspect

```csharp
[ServerOnly, TickThreadOnly, RequiresCapability("kiln.terrain")]
public static Task<TerrainPlanReport> Inspect(TerrainPatch patch, TerrainApplyOptions? options = null);
```

A dry run: validates, loads the tiles, and reports `Box`, `Cells` (addressed), `Blocks`, `Batches`,
`EstimatedBytes` (what the save grows by at most: 1,024 bytes per block before the game's own packing), what
`Apply` would do (`Would`: a `TerrainState`) and the conflicts it would meet. It writes no cells and no plan receipt; opening missing WorldData creates its provenance-marked empty ledger.
`Ok = false` when the world is not running or the tiles did not load.

### Events

`Terrain.Changed` (`Action<TerrainChangedEvent>`): once per committed batch, on the tick thread, after the write and
the ledger update. `TerrainChangedEvent(string Mod, string Plan, int Version, CellBox Box, long CellsChanged,
int Batch, int BatchCount, bool Last)`. A refusal, a conflict-only batch and an `AlreadyApplied` raise nothing.
Every batch also raises kiln.build's own `BuildEditingEvent` and `BuildEditEvent` (label `terrain <plan> v<version>`,
origin the mod that applies the patch); a handler that cancels the first stops the patch as `Partial`. A handler that
changes cells the batch writes is not written over (the ledger row above); the batch is then written block by block,
so each of its blocks raises the two events once more. Terraforming is not part of the cancelable gameplay events.

### Capability rows

| Row | On when |
|---|---|
| `kiln.terrain` | the library is loaded |
| `terrain.overlays` | kiln.build reads, writes and keeps; kiln.saves actually observes loads and writes (so sidecars belong to the current world); core `world.lifecycle` actually observes stops, Build subscribed successfully, and the shared native budget extension is present. Missing lifecycle makes the row unavailable with that reason. On since dev.29; `19f-overlay-client` remains unconfirmed |
| `terrain.biome_map` | `pending` (`session`) until the first `Biomes.At`, `Available` or `Extent` call reads `keen::BiomeMapResource` through kiln.assets; then `available` for the session, or `unavailable` (`service-missing`) with the cause (retrying after 10 s). Read only ([The biome of a place](#the-biome-of-a-place-since-020-dev3133)) |
| `terrain.baked` | off (baked regions are not built) |
| `terrain.biomes` | off |

Persistent operations require lifecycle observation even with a readable voxel grid. Without kiln.spawn, native
writes additionally require the current core server-world identity and kiln.saves' confirmed loaded state; process
step counts and grid readability never prove Run. Missing state refuses writes. Menu and joined sessions have no
hosted server world: Apply refuses promptly, Applied is empty, and Forget returns false. These are runtime
availability checks, not release holds.
