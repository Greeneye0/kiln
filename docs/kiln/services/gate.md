# The Gate (`kiln.gate`)

`native/core/abi/services/kiln_gate.h` (public, v1), `native/core/src/gate_internal.h` (Kiln's binders,
`kiln.internal.gate` v1), `native/core/src/services/gate_core.{h,cpp}` (the core), `gate_service.cpp` (the in-core service),
`gate_host.h` (the core's own seams). Since 0.2.0-dev.32 round 3. Design: `out/gate-design/DESIGN.md` of the wave
(sections 1, 5.1, 9). C#: `Kiln.Gate` (lane G2).

The owner's goal: "all game data, including live, goes through the registries and the registries should be updated live
for live states. Registries should be the only gate that interacts with game data." The Gate is that one path. Every Kiln
service that knows a game area registers a **binder** for it; only binder code dereferences game memory. Mods, plugins,
native mods and hosted loaders read and write through the Gate (directly, through `Kiln.Gate`, or through an old API that
became a front-end of it). The Gate holds the policy: owners, order, the queue, holds, the journal, removal, the report,
budgets and sides. It knows no game layout.

## From C# (`Kiln.Gate`)

A field, a key and a value. Every call answers with a result to check; nothing here throws for a refusal.

```csharp
// write once: the game carries on from the value
var ticket = Gate.Write(CreatureState.Health, GateKey.Of(wolf), 250);
if (!ticket.Ok) Log.Warn($"not written: {ticket.Reason}");

// hold: the Gate applies it again and again until the mod releases it or unloads
var hold = Gate.HoldRange(CreatureState.Attributes.Stamina, GateKey.Of(wolf), 100, 400);
if (!hold.Ok) Log.Warn($"not held: {hold.Reason}");
Log.Info($"{hold.Field} of {hold.Key}: {hold.Value} to {hold.Max}, active: {hold.Active}");
if (!hold.Release()) Log.Info(hold.Reason ?? "the hold was gone already");   // the creature went, or a newer hold replaced it
```

A `GateHold` says what it holds (since 1.0): `Field`, `Key`, `Kind`, `Value`, `Max` (a range's upper end) and `Active`.
`Gate.Hold` pins at a value or holds a floor or a ceiling; `Gate.HoldRange(field, key, min, max)` holds between two
(since 1.0; with `Gate.Hold` and `GateHoldKind.Range`, a number's `max` left out is 0).

`GateField<int>` fields whose schema range spans unsigned 32-bit ids (`ItemState.Gem`, `ItemState.Dye`, `LocalPlayer.Entity`,
`LocalPlayer.Session`, `LocalPlayer.Crosshair.Entity`) return high-bit ids as the same 32 bits: cast the result to `(uint)value`,
or make your own `new GateField<uint>(registry, field)` to read (or write, where writable) as `uint` directly.

Enum fields (`CreatureState.Faction`, `CreatureState.Relations.*`, `PetState.Order`) read as their schema name in JSON quotes
through `Gate.Read` / `read_json`; writable enum fields accept schema names (with or without JSON quotes) in `Gate.Write` and
`Gate.Hold` (unknown names are refused with the valid names).

## Fields and refs

Every value is a field of a space, named by one text form (the report uses it too):

| Space | Ref | Key |
|---|---|---|
| definitions | `items[game:material_t1_wood_logs].maxStack` | a Kiln id (interned by the Gate) |
| instance | `creatureState[e:4711.3].health`, `worldState[world].timeOfDay`, `localTexts[de-de:3].texts` | the registry's key (entity, character, item, holder, world, pet; language: a language and a page of its table, the binder's text, since G3b) |
| frame | `frame[e:4711.3].transform.position` | a live entity |
| event | `event[ImpactStarting].damage` | none (no per-cast key) |
| raw (Advanced) | `raw[addr:0x7ff6...:4]`, `raw[sym:<sigdb name>+0x18:4]`, `raw[game:<view>/<id>/<member path>]` | address and length |
| assets | `assets[game:texture/<guid>].source` | an asset id |
| declared | `<mod>:lootTables[<id>].weight` | the declaring mod's ids |

**Entity keys** (creatureState, frame, and a player's entity through playerState's claim) have three forms, and every path
(a ref's text, Kiln.Gate's binary key) gives the same one:
- `e:<id>` (b 0): the entity alive under the id now (`GateKey.Of(EntityId)`).
- `e:<id>.<generation>` (b 1 to 2^32-1): kiln.world's generation of the id; `gate:stale_key` once the id names another entity.
- `e:<id>.<serial>` (b a Kiln identity stamp, what `GateKey.Of(EntityRef)` sends: the ref's `Serial`, decimal): the entity
  only while it carries that stamp now. A player's stamp is the session playing the slot, so the slot's next session makes the
  old ref stale even under the same entity id and generation. A creature's stamp is kiln.spawn's SpawnTime or tracker serial,
  checked once per generation. A stale ref's writes and holds are DROPPED `gate:stale_key`. An item's stamp, or a number no
  identity source makes, names no entity (`gate:no_key`). The encodings are `native/core/src/entity_stamp.h`'s (since
  dev.32 INT3b's fix).
  A ref whose serial is kiln.world's incarnation (since 1.0 `EntityRef.Of` gives one to an entity no source stamps, a
  prop the save loaded for one) is sent as `e:<id>` (b 0), the key such a ref had before 1.0: the binders check players' and
  spawn stamps only.

`resolve(ref)` gives the field (`KilnGateField`: its handle `id`, space, type, holds, cadence, flags, side, mapping, world and
key kind, and `reason` when it cannot be written here) and the binary key (`KilnGateKey`). A ref without a key
(`creatureState.health`) resolves the field alone. Hot paths keep the handle and pass binary keys. Handles are stable for the
process while the binder is loaded.

**Per-player rules (`playerState[c:...].rules.*`).** All 23 rule fields share one layered store with `Kiln.Rules`
(`Rules.Apply`, presets, data packs) and native `kiln.rules` (`set` / `set_by`), with precedence defaults < `Rules.Apply`
< native `set_by` < Gate, held by `rules.json` and installed native hooks. Reads and writes agree across `Gate.Read`,
`Rules.Of(player)`, native `kiln.rules->get`, and joined clients (`kiln:rules`). Writes that `rules.json` forbids are
refused (`gate:refused`), floats outside `minBuildCost` / `maxDigDamage` clamp (`CLAMPED`), and missing native hooks
refuse (`gate:unmapped`). Gate layers follow the character key across relogs without leaking onto reused entity ids, and
persistent holds save with the world (`save: "world"`) and re-arm when the character joins after a restart.

A definitions field that is a raw map (`buffs[<id>].configs`, the registry's raw tier) reads whole through `read_json` (an object
of its keys' cells) and is read-only at the Gate (`gate:read_only`): the registry edits one key at a time
(`configs.0x<8 hex digits>`, Registries.Change or a data pack), and no Gate ref names a key yet.

## Owners and generations

Every call names its `KilnOwner`. Owner 0 (the core) is refused. The Gate binds an owner to:
- a **mod**: the owner's core id without its kind prefix, lower case (`mod:BigStacks` gives `bigstacks`), as kiln.registry does;
- a **kind**: a Kiln mod (`mod:`), a native mod (`native:`), a plugin (`plugin:`, `early:`), a hosted package
  (`emf:`, `shroudforge:`, `eml:`, `set:`, `shroudtopia:`, `greeneye:`, `enshwick:`, `flame:`, `dllmod:`, `ember:`, `sfi:`), or
  a Kiln service (`service:kiln-<name>` and the core's `kiln.<name>`, labelled `kiln.<name>`);
- a **generation**: 0 for a mod built before the Gate (its relative ops keep the game-value base), 1 for one built for it
  (they stack on the value beneath). The order rows from Kiln.Host (`"gate": 0|1`, passed on through
  `kiln.internal.gate` `set_mod_order`) decide for mods. `declare_generation` decides for plugins and native mods. Hosted
  packages are always 0, Kiln's own services are 1, and anything else is 0.

`bind_foreign(host, loader, package)` gives a hosting plugin one sub-owner per package (reported `emf:big_stacks`,
generation 0). The same three arguments give the same owner, and revoking the host revokes its sub-owners.

## Writes

| Kind | Applies | Re-applied | On the owner's removal |
|---|---|---|---|
| `KILN_GATE_ONCE` | at the next Gate turn of the field's world | never: the game carries on from it | reverted when the field still holds the value Kiln wrote for that mod, else kept and reported `drifted` |
| hold (`hold()`: PIN, MIN, MAX, RANGE) | at the next turn, then at the field's cadence | until released | released; the field gets back the value beneath the holds, if it still holds what the holds left |
| definitions (a `LAYERED` kind) | as the binder's layer (kiln.content's store and live registry) | the binder's recomposition | the binder's (its owner revoke) |
| assets (a `LAYERED`, `NO_SAVE` kind of kiln.assets, lane G12) | `override` as the owner's layer; kiln.assets serves the top one (a mod built for the Gate above older mods' layers, else the last registered) | the binder's (kiln.assets keeps each owner's layers; they come back with their mods at each start, never saved) | the binder's: the owner's layers go and the next one down is served |
| `KILN_GATE_ACTION` | at the next turn, through the game's own code (give, damage, spawn, ...) | never | nothing to revert; reported |
| `KILN_GATE_RAW_WRITE` / `RAW_PATCH` (Advanced) | write: next turn (`KILN_GATE_NOW`: at once, on the world thread); patch: at once | a patch is held by the back-end | write: reverted as a ONCE; patch: restored by the back-end |

`write()` returns `KILN_OK` and a ticket for every write that is well formed. What happened is in `result(ticket)` (and in
notices): `QUEUED`, `APPLIED`, `CLAMPED` (a hold changed it, and the reason names the hold's owner), `REFUSED`, `DROPPED` (the key
went away, the owner was revoked, the transaction was aborted, the world stopped), `PENDING` (the binder answers later, for example an ECS
tracked write), `UNCERTAIN` (a `PENDING` whose binder never answered within 10 minutes). A result is kept 10 minutes, or
until it is read twice, and at most 131,072 finished results are kept per process (the oldest go first; an open one is never
dropped). Return codes are for malformed calls only: `KILN_ERR_INVALID_ARGUMENT` (NULL, a bad size, owner 0),
`KILN_ERR_REVOKED`, `KILN_ERR_BUFFER_TOO_SMALL` (4,096 entries per owner per turn, 65,536 waiting per world:
`gate:queue_full`; 4,096 writes per transaction, 64 open transactions per owner).

**The turn, per field (normative):** generation-0 ONCE writes in submission order, then generation-1 writes in load order
(a mod the order does not name comes after every named one, by mod id), then holds in the same order (a pin sets the value,
a min raises it, a max lowers it, a range clamps it), then one binder write of the result if it differs from memory.
Relative ops (`ADD`, `MUL`) compute on the field's value at the turn. Whole-number fields round a relative result; an
absolute value that is not whole is `gate:not_exact`. Two owners writing one field in one turn is never a refusal: both apply
in that order, both results carry `KILN_GATE_RESULT_SAME_TURN`, and the report's `sameTurn` names winner and loser. They are
journaled as if one came after the other: each owner's revert target is the value beneath its write. The holds compose over
the value beneath them, which the Gate keeps per field (the turn's ONCE result, the game's last change, or the value they
composed over before), never over their own result: a hold that goes takes its clamp with it. A ONCE written while holds
make the field's value is journaled beneath them too (not on `ai.target`, whose rows follow its binder's receipts): its
before is the value they composed over, its after its own result (a SET 500 under a min 900 hold of a field the game has
at 100: 100 and 500, while the field shows 900).

**Transactions:** writes with `txn` set wait for `txn_commit` and then apply in one turn, all or nothing. A refusal refuses
them all. A binder refusal halfway rolls back the cells already written, and the rollback leaves no trace: no journal row,
no published value, one notice per ticket, and an orphan row the batch had taken again is an orphan again, so it still
reverts on time. A field can participate when its binder declares synchronous writes and rollback
with `KILN_GATE_FIELD_TRANSACTIONAL` in its field descriptor (instance registry schema `"transactional": true`).
The Gate refuses the batch before applying any member if a field lacks this capability. Individual writes can still use
deferred binders. At most 4,096 writes per transaction and 64 open transactions per owner.

**Where the turn runs:** in each world's Pre, after its last Pre subscriber, before its sim step (`tick.cpp`): the server
world on the tick thread, and the client and prediction worlds on the game's main thread. Kiln.content's registry pump is a
Pre subscriber, so its recomposition comes first. Writes queued by mods during this Pre land in this step. A turn spends at
most its budget (1.0 ms on the server, 0.5 ms on the client, `kiln.json` `"gate": {"turnBudgetUs": n}`) and leaves the rest
for the next turn, keeping per-field FIFO order.

## Holds

`hold(owner, h, &handle, &ticket)` with `KILN_GATE_PIN`, `MIN`, `MAX` or `RANGE`; `release(owner, handle, removal)`. A hold
the field cannot take is not queued: `KILN_ERR_UNAVAILABLE` or `KILN_ERR_NOT_FOUND`, and the ticket's reason says why. Each mod
has one hold per (field, key): a second hold replaces the first. Bounds are 1,024 holds per mod and 16,384 per world
(`gate:hold_limit`). A definitions field takes no hold (`gate:use_a_layer`). The hold's ticket carries its first
application.

`hold_status(owner, handle)` (since 1.0, any thread) answers `KILN_OK` while the Gate holds it, also while its key is away, and
`KILN_ERR_NOT_FOUND` once it is over: released, replaced, its creature or item gone, the world stopped (`KILN_ERR_REVOKED`: its
owner is gone). In C#, `GateHold.Ok` asks it, so it turns false when the Gate drops a hold or the mod unloads (a Task of the mod
that still runs sees it end), and `GateHold.Reason` says so. It costs two lookups and allocates nothing: ask it each step, on any
thread. The Gate drops holds in its turn, at the start of the world's step, so another thread can read true for the rest of it.

`Gate.Write`, `Hold`, `Act` and `Begin`, `GateActions.Act` and `GateRaw` are called from the mod's callbacks or from the mod's
own threads, Tasks and timers (since 1.0): off a callback the owner is the mod whose code calls. A `GateHold` and a
`GateTransaction` stay the mod's that made them, whoever's code calls them later: a library's hold can be released inside the
mod that uses the library. A Task that outlives its mod gets `Ok` false and `gate:revoked` from its next call; nothing is written.

Cadence (the binder declares the default; a hold may ask STEP of any field but one that is held inside the game's step only,
CHANGE only of a field whose default it is, and INLINE also of a field with `KILN_GATE_F_IN_STEP`):
- **step**: checked every step at the kind's hold point. For plain memory that is the turn. For ECS components
  (`KILN_GATE_POINT_AFTER_PROGRAMS`) it is the binder's own program after the game's programs, which calls `run_holds`.
  Past the 0.5 ms hold budget (`"holdBudgetUs"`) the Gate checks holds round-robin and reports `holdLag` (steps behind);
- **change**: re-applied at the turn after the binder reported a write (`foreign`);
- **inline**: the binder enforces the composed interval in the game's own code path (`BIND_ARM` / `BIND_DISARM`).

A field the game acts on inside one step carries `KILN_GATE_F_HOLD_STEP_LIMIT`. A hold on it is re-applied after the step,
so it cannot prevent what the game did meanwhile: a min health hold does not prevent death, and invulnerability does (owner
answer Q3). The game's own changes between two checks become one coalesced journal entry (count, last value, last step),
never one per hit. The operator's switch `"gate": {"holds": false}` turns re-application off, and the report says so
(`holdsEnabled`).

### Holds inside the game's own step (since 1.0)

A write and an ordinary hold are applied at the Gate's turn, once a step. A few values the game changes and reads again
inside the same step: one action takes stamina and the next looks at what is left, movement makes the velocity anew. For
those, a hold with cadence **inline** is applied inside the game's step, where the game itself reads or writes them.
`Gate.CanHoldInStep(field, key)` says whether a field can (`KILN_GATE_F_IN_STEP` in the field's flags); every other field
refuses an inline hold, and so does one this game build has no place for.

| `playerState` field | where in the step | on a player's own game without Kiln 1.0 |
|---|---|---|
| `attributes.stamina`, `attributes.mana` | between the player's actions, and also written at the turn | the server holds them; that game's bar may flicker |
| `velocity.x`, `velocity.y`, `velocity.z` | before and after the game's movement step, walking, falling and gliding alike | the server holds them; that player's body may be pulled back |
| `outsideCountdown` | just before the game counts it down, only while the character is already outside | the server decides; the seconds that game shows may differ |
| `pendingFallDamage` | where the game checks a fall that is about to hurt | the server decides the damage |
| `rootMotionScale.x`, `.y`, `.z` | while the game's animation step reads it; the game's own number is back before the step ends | the server holds them; that player's body may be pulled back or jump ahead |

Gravity comes after the movement step, so a falling character moves a little faster than a held `velocity.y`. While an
animation moves the body itself, a velocity hold does nothing: `rootMotionScale` is the hold for that
([a push](#a-push-velocity-or-the-animations-own-movement)).

Every row but the first is the game's own value of one step, so those take **holds only**: a write is refused
(`gate:read_only`), and so is a hold at cadence step. Reading them gives the value the character has now.

A server with Kiln 1.0 tells each player's game what it holds on that player (`kiln:player-step`), and their game applies
the same, so that what it predicts agrees with the server. A player on Kiln 33.x or without Kiln gets no message: the
table says what they see.

As with every hold: the holds of two mods combine in load order, so of two pins the later mod's counts, and a minimum and a
maximum both do; when one ends, the other's is what counts. A released hold or an unloaded mod gives the game's own value
back; a character that is away keeps its holds for when it plays again; on a dead character nothing is held until it lives
again. While nobody holds one of these fields, nothing is added to the game's step. Only `rootMotionScale` keeps its place
once it was held, so that the next hold need not wait for it.

If Kiln cannot hook the place in the running game, the hold's result says so (`gate:unmapped`, in C#
`hold.Ticket.Result`): `REFUSED` for the fields only the step holds, `APPLIED` with that reason for stamina and mana, which
the turn still holds. The next hold of the field tries again.

```csharp
// while the mod's effect is on: stamina never under 20, and falls no faster than about 4 m/s, inside the game's own step
var key = PlayerKeys.Of(player);
GateHold? stamina = null, falling = null;
if (Gate.CanHoldInStep(CharacterState.Attributes.Stamina, key))
    stamina = Gate.Hold(CharacterState.Attributes.Stamina, key, GateHoldKind.Min, 20, cadence: GateCadence.Inline);
if (Gate.CanHoldInStep(CharacterState.Velocity.Y, key))
    falling = Gate.Hold(CharacterState.Velocity.Y, key, GateHoldKind.Min, -4, cadence: GateCadence.Inline);

// when the effect ends: the game's own values again
stamina?.Dispose();
falling?.Dispose();

// the mod's own code writes the countdown inside the step: it says so, once
GateDeclaration said = Gate.DeclareInPlace(CharacterState.OutsideCountdown);
if (!said.Ok) throw new InvalidOperationException(said.Reason);
```

The outside-world warning is the game's own: its zone tick sets the character's `IsOutsideSafeZone` flag on leaving the
world's box and clears it on the way back, so a hold or a mod's own write of the countdown needs nothing else.
A minimum hold on `outsideCountdown` keeps the countdown from ever running out. A mod that only wants a longer warning
adds its time once and lets the game count down: its native code wraps `players.outsideZoneTick`, writes after the
original on the first tick outside, and says so with `DeclareInPlace`.

Not yet seen in a running game: every one of these places is read from the game's code and tested against a stand-in.

#### A push: velocity, or the animation's own movement

A character is moved by one of two things, and each has its hold:

| what moves the character | the hold | what a number means |
|---|---|---|
| the game's movement step: standing, walking, falling, gliding | `velocity.x`, `.y`, `.z` | metres a second |
| an animation that carries the body itself, such as an attack that steps forward | `rootMotionScale.x`, `.y`, `.z` | a multiple of what the animation does: 1 as it was made, 0 not at all, 2 twice as far |

`rootMotionScale` is the number the game's own `RootMotionScaleModifierEvent` sets: without a hold it reads 1, or what the
running animation asks for. A pin replaces that, a min or max keeps it within your bounds. The held number is there only
while the game reads it, so a released hold leaves nothing behind.

The two count along different axes. `velocity` goes along the world's: work out `x` and `z` from the way the character
faces. `rootMotionScale` goes along the character's own: `z` is ahead and back, `x` sideways, `y` up and down, so a longer
lunge is a bigger `z` whichever way it goes. (Read from the game's code, both the server's and the client's.) The first
hold of a session takes a step or two longer to start than later ones.

A lunge that works in both cases holds both:

```csharp
// a lunge of a quarter second; `forward` is the way it goes, along the ground
var key = PlayerKeys.Of(player);
if (Capabilities.Is("tasks.pool")) Context.Tasks.Run("lunge", async ctx =>
{
    // nothing animates the body: 12 m/s that way
    using GateHold x = Gate.Hold(CharacterState.Velocity.X, key, GateHoldKind.Pin, 12 * forward.X, cadence: GateCadence.Inline);
    using GateHold z = Gate.Hold(CharacterState.Velocity.Z, key, GateHoldKind.Pin, 12 * forward.Z, cadence: GateCadence.Inline);

    // an attack's animation carries the body, and the velocity hold does nothing then: it goes twice as far ahead
    using GateHold ahead = Gate.Hold(CharacterState.RootMotionScale.Z, key, GateHoldKind.Pin, 2, cadence: GateCadence.Inline);

    foreach (GateHold hold in new[] { x, z, ahead })
        if (!hold.Ok) Log.Warn($"lunge: {hold.Reason}");
    await Task.Delay(TimeSpan.FromMilliseconds(250), ctx.Cancellation);
});   // the holds end with the task's block: the game's own numbers again
```

To give one attack its own scale for good, without code, add the game's event to a clone of its sequence instead
([events added to a sequence clone](gamedata.md#events-added-to-a-sequence-clone)).

### A mod's own code in the step: `declare_in_place` (since 1.0)

A mod that writes a field with its own code inside the game's step (a hook of its own, a native system) does not go
through a write or a hold, so the Gate cannot see it. It says so once: `declare_in_place(owner, ref)`, in C#
`Gate.DeclareInPlace("playerState[*].attributes.stamina")`. The ref is a field with a key, or with the key left open
(`playerState[*]...`). Nothing is applied and nothing is put back. The report names the mod among the field's writers
(kind `inPlace`), the launcher's Conflicts page shows it, and a write or hold of the field by another mod carries
`KILN_GATE_RESULT_IN_PLACE` (`GateResult.InPlace`) with a reason that names the mod. It ends when the mod does. It is a
declaration, never a call per write; one mod may declare 256 fields.

A wrapper on [one named call](hooks.md#wrap-one-call-of-a-function) is such code too: it runs inside the game's step, and
the Gate sees neither the call nor what the wrapper changes. If it writes a field the Gate knows, declare the field the
same way.

## The journal

A record for a (field, key) exists only once a mod has written or held it (D10). It holds the value before the first touch
(`base`), the value Kiln last wrote (`last`), one row per mod (kind, op, value, the value before and after its write, step,
removal choice; under holds that made the field's value, the values beneath them), the last 8 events, and the game's
coalesced changes. `journal_json(ref)` reads it; for a definitions ref it is the binder's own (kiln.content's store slot and layers). Bounds are 262,144 records and 64 MiB per world. When the journal
is full, closed records (no hold, the value no longer the mod's) are compacted, then the oldest are dropped and counted
(`journalDropped`) until an eighth of the bounds is free again (one pass for many new records). A record with a hold is
never dropped. A field the Gate touched but keeps nothing of (its writes were refused or dropped) has no record and no
published value; a world's published values go when it stops.

## Removal: revert, keep, drifted, parked

When an owner is revoked (mod unload, hot reload, failed start), its queued writes are `DROPPED`, its later calls are
`KILN_ERR_REVOKED`, and its live values are removed after a grace of one turn:
- **revert** (the default, D11): a ONCE is put back to the value before that mod's write, but only if the field still holds
  the value Kiln wrote for it (compare-before-write). Otherwise the value stays and the report says `drifted` and who changed
  it if the journal knows. Rows of one field that come due together (mods removed in the same turn, or waiting for the same
  key) are reverted newest write first, so each finds its own value and the field comes back to the game's. A row restored
  from the save is older than every write of this session, also when its key came back after another mod wrote the field
  (the save keeps both, in that order). Under holds that
  stay, the reverted value lands beneath them (they still apply). A hold is
  released; the field gets back the value beneath the holds (a write the hold clamped, the game's last change it undid,
  else the value before it) and the holds that stay are recomposed over it, but only if the field still holds what the
  holds left. A value no hold changed (another mod's write within a max) stays;
- **writes under holds**: after any set of removals in one turn, live or while the key is away, the field ends where the
  holds and ONCE writes that stay put it over the game's own value, as if the removed mods' writes had never happened. With
  the game at 100, mod A's min 900 hold and mod B's SET 500 under it: B removed, 900 (A's hold over 100); A removed, 500;
  both, together or one after the other, 100. The same when B is uninstalled across a restart and A's hold is re-armed
  at that load: 900, then 100 when A goes. A KEEP write or hold keeps its value, and a field the game changed since
  is left as it is (`drifted`). A relative op computes on the field's value at its turn, the held one: B's ADD 50 there
  gives 950, which stays when A alone goes (A's hold never changed it), and goes back to 100 with B. Writes of several
  mods removed in different turns follow compare-before-write: one beneath a newer write that stays is left (`drifted`)
  and comes back when that newer write goes. A save of 33.23 or older journaled a write under a hold at the held value;
  such a record unwinds as it did there while it is the field's newest write (B removed: 900, and 900 stays when A goes).
  Beneath a newer write (of the save or of this session) it is compared beneath the holds as any other row: `drifted`,
  and the newer write's value stays when A goes. Not for `ai.target` (its rows
  follow its binder's receipts): with a write under a pin and both mods removed, together or one after the other, the
  creature can keep the write's target or the pin's until its AI next switches targets;
- **lists** (D11): a list write is put back by its binder (`BIND_REVERT` of the list field for that owner: the binder keeps
  each owner's list ops as its layers). A binder that cannot says why, and the row reads `kept: <reason>`. A binder that puts
  it back later (the game applies it in a later step) answers `PENDING`, and the row reads `pending` until it did. After a
  restart (the binder kept no layer of a mod that is no longer installed), the saved list before the mod's first op is
  put back instead (`BIND_REVERT` with `KILN_GATE_BIND_F_SAVED`, json the whole list), if the list still is the mod's
  (compared as JSON);
- **keep** (`removal` `KEEP`, or `set_removal` later): the value stays as plain game data, reported `kept`;
- **a server stop** is the session's end, not a removal: Kiln.Saves tells the Gate (`session_ending`) before the mods
  unload, and from then on their revokes revert and release nothing; the holds stay armed, and the final save stages every
  record as live. The next start re-arms them (the mod loads) or removes them at that load (the mod was uninstalled: D11);
- **reload grace**: when a new owner of the same mod appears within a turn of the revoke (a hot reload), ONCE and list
  rows are re-owned and not reverted; the new instance writing them again keeps their revert target, the value before the
  mod's first write (so does a mod that loads late and writes over what the save restored for it, and a mod that wrote
  the field in this session before its saved record reached it, its key back late: the row stays this session's write,
  in its place among them, with the value before the saved write as its revert target). Holds the new instance takes
  again replace the old ones with no flicker. The rest are
  released one turn after the new instance appeared. A reload slower than a turn would look like an unload, so Kiln.Host
  calls `mod_reload(mod, BEGIN/END)` around every hot reload of a mod and its dependents (through kiln-content.dll's
  `kiln.internal.registry` v4 `gate_reload`), which keeps everything armed until END; a reload given up (the server stops while
  its unload waits) still sends END. A mod reloaded again before an earlier reload's grace passed keeps what that reload
  left too: its rows and holds wait for the new END, then the grace, as the first reload's did;
- **parked**: at world load, a saved record of a mod that is in the order but failed to load is set aside for the session
  and never reverted (owner answer Q2; lane G1b, `gate_host.h` `park`); a `keep` record of a missing mod on a field whose
  value lives only in Kiln (`KILN_GATE_F_RESTORE`, no game save behind it) is also set aside (`owner_missing`, kept in
  the saves, never a miss) until its mod returns;
- **a key that is away** (`key_alive` answers AWAY: a character not in game) when its mod is removed mid-session (INT3): the
  revert waits for it. The row reads `pending: <ref> is not here now; reverted when it is back`; the record stays in the
  Gate (saved with the world, so a removal at the next load reverts it if the session ends first) and is reverted, with
  compare-before-write, when the key names its thing again (looked at every 32 turns), or `dropped` when it names nothing
  then. The last hold of such a field waits the same way, as the value beneath it (a hold that never changed the value is
  `reverted` at once), also a hold a hot reload's new instance did not take again. A hold that ended is no longer its mod's:
  that value is reverted when the key is back even if the mod has an instance again, and a load after a restart removes it
  whatever the mod's state (saved as `"released"`). `keep` needs no key: `kept` at once. The same mod back before the key:
  a value it wrote (a ONCE, a list) is its own again.

Every outcome is a row of the report's `removed[]`: `reverted`, `kept`, `drifted`, `parked`, `dropped` (the thing is gone),
`restored` (a patch). A revert its binder answers `PENDING` (kiln.assets puts a loaded scalar back off the world thread, a list
may go back in a later step) has a ticket of its own and reads `pending` until the binder's `complete(ticket)`: then
`reverted` (APPLIED), `dropped` (DROPPED), `drifted` (REFUSED with a reason starting `gate:drifted`) or `kept: <reason>`
(another REFUSED); `uncertain` when the binder never answered within the results' keep time. Until then the field keeps the
mod's value in the Gate's records.

A write its binder answers `PENDING` that the game keeps another value of (CLAMPED in `complete()`, its own bounds: a
durability within the maximum) leaves that value as Kiln's in the cell (INT3): the next check sees no game change, a hold
that asks the same value again does not send it at every check while the game keeps it (it asks once more every 64 steps,
so a bound the game raises later, a level cap or a durability maximum, lets the hold through without the field changing
first), and a ONCE's removal compares against the value the field holds. Where no hold changed the value asked, the kept
value is the one beneath the holds; a hold whose bound lies between it and the value asked asks its bound, which the Gate
takes the game to keep the same way (asked again every 64 steps, never at every check). The value a ONCE asked is never
asked again: a hold armed later composes over the kept value too, and one that changes nothing sends nothing (33.23 and
older asked the ONCE's value again when a hold armed or checked the field, so a bound the game raised later let it
through). Without a hold nothing asks it again, as before.

## Reads, frames, events

- `read(owner, field, key)`: on the field's world thread, live through the binder. On another thread: the last turn's
  published value of a field the Gate wrote or held, else `KILN_ERR_WRONG_THREAD` (a binder whose values are its own sets
  `KILN_GATE_KIND_READ_ANY_THREAD`). Off the world's thread a value is found only under the key form it was written, held or
  recorded with: your own write's form, `e:<id>` for kiln.combat's changes, `e:<id>.<generation>` for kiln.creatures'. Lists
  and text: `read_json(ref)`.
- A field's state (`unproven`, `unmapped`, `removed`) is not checked on a read: the read succeeds or fails on its side, thread,
  key and value. A write or a hold finds its field, key and binder first, then names the state (`gate:unproven`) and only then
  `gate:read_only` or the side. So a write or a hold of a read-only unproven field says `gate:unproven` on its ticket.
- **Frame leases** (per-frame state is not a registry, D3): `frame_open` on the world's thread gives a lease, and
  `frame_component(lease, entity, component_hash)` gives a const pointer into the component's own memory, valid until
  `frame_close` or the end of the callback (kiln.world's frame back-end, G10). Reads are counted in the lease, so each read
  costs one decrement. The budget is 20,000 component reads per owner per step. It is soft by default (owner answer Q4:
  counted, with one warning per world), and `"frameBudget": {"reads": n, "hard": true}` makes it a refusal (`KILN_ERR_UNAVAILABLE`).
- **Raw reads** (Advanced): `raw_read(owner, ref or address, out, n)`, SEH-guarded by the back-end, classified (unmapped
  memory is refused), counted against the same budget, never journaled. A read the copy refuses (the memory changed since
  it was classified, or the destination can't be written) is `KILN_ERR_UNAVAILABLE` and is not counted.
- **Events** (D4): `event_write(owner, event_context, field, value)` from inside the event's dispatch only (the event's binder
  checks the context). One counter per (event field, mod) records writes and overrides, and never a record per cast. The
  report's `events[]` shows which mods touch which event.

### How the frame-read budget counts

One model for every path that reads for an owner: lease reads, raw reads and kiln.queries' charges (the full text, with
the reasons, is the header of `gate_core.cpp`).

- **What is counted.** A *charge* is what one call reads for an owner in a world: a raw read is 1, a lease read 1, a ray 1
  (once it is cast), an entity query 1 per origin it read. It counts in the step the world was in when the call began, per
  owner and world.
- **A step's count** = the reads of that step that answered, plus (strict) raw reads and shared-count lease reads still in flight. A raw
  read answers when its copy does, and a lease read answers when the component is found. A refused or failed read never
  counts.
- **Strict** (`"hard": true`): a charge of n reads is admitted only when the count plus n fits the budget. A refused charge
  is in no count, so it never holds a slot: it only adds its n reads to the reads past the budget. A raw read counted
  before its copy that the copy then refuses gives back exactly its one read, in its own step, however long the copy took.
- **Soft** (the default): a read counts once it answered. Nothing is reserved, so nothing is given back.
- **Reads past the budget** (`frameOver`, per owner in `owners[]` and per world in `gate`; the world's is the sum of its
  owners'): the refused reads, plus for every step max(0, answered - budget). One call's refund never takes back what
  another call's reads added. `frameReads` per world: everything counted.
- **No reads are lost, whatever the timing.** A soft raw read waits in its thread's slot (one per thread, kept for the
  process, so the reads of a thread that has ended still count). It is counted at that thread's next locked read (once in
  32 reads, or at another owner, world or step), at the world's next step, or before a report, whichever comes first.
  A step's count is kept while any read of it is still in its copy, so a copy that stalls across many steps still counts,
  or gives back, in its own step. There is no window of recent steps any more.
- **A lease's share is not reserved.** `frame_open` gives the budget minus the count so far. A lease's reads count when it
  settles (`frame_close`, or when the share runs out), in the lease's own step. With strict, another path's charges in
  the same step can then take the count past the budget, and the excess counts as reads past it.

## Per-frame state: the frame kind (lane G10)

kiln.world registers the Gate's frame back-end (frame leases read its component lookup, no copies) and the `frame` kind
(space FRAME, server world, entity keys `e:<id>`, `e:<id>.<generation>` or `e:<id>.<serial>` (see "Entity keys" above); `world` for world-wide fields):

| Field | Type | What it is |
|---|---|---|
| `transform.scale.x` / `.y` / `.z` | float | CurrentTransform's scale; writes and holds (pin, min, max, range) |
| `transform.position.x` / `.y` / `.z` | float (metres) | readable; writes refused `gate:unproven` (the game's movement keeps its own position): use the `teleport` action |
| `ai.target` | entity id (`EntityId`; 0 = none) | a creature's combat target (since 0.2.0-dev.32.2): readable; writes SET only, holds PIN only (see below) |
| `programSlots` | list (read-only) | `frame[world].programSlots`: each declared Kiln program's write slot (program, mod, who, writes, updates) |
| `teleport` | action | `{"to": [x, y, z]}` or `{"spawnPoint": "e:<id>"}`, `yaw`, `findGround` (default true), `checkpoint`; pending, receipt `{"position", "distance", "offTarget"}` |

- **Writes** of a frame field are tracked writes of CurrentTransform: PENDING at the turn, applied inside the next step
  by kiln.world's write program (after the game's programs, marked for the save and replication), then APPLIED with the
  value before and after, in the next Pre. A field is writable only when a loaded mod lists `CurrentTransform`
  in its kiln.mod.json `"writes"` (else `gate:unmapped`, saying so): the Gate never adds a write program of its own.
- **Old paths keep their places.** The Gate's frame writes go into a tracked-write queue of their own, which an update
  runs after the old paths' requests (World.Write, SetTransformScale, a native write_submit) with what they left of its
  512: an old mod's write is never refused, dropped or delayed by the Gate's. The binder keeps at most 512 frame writes
  there at once (kiln.world's queue refuses past 4,096 open and drops a request without an entity generation once 512
  wait); the rest wait in the binder in order and go in as results come back (carried over, nothing refused for room;
  past 65,536 waiting `gate:queue_full`). A burst of thousands of frame writes therefore applies over several steps.
- **Holds** use the after-programs point: kiln.world's write program calls `run_holds` in every update, after the game's
  programs of the step, and writes a field the game moved back there and then. Where that program runs off the world's
  thread (a hosting client's worker), the holds are checked from Pre instead, one step behind a game that writes the field
  every step (kiln.log says so once).
- **Query reads count too.** kiln.queries' `ray_voxels_by`, `entities_by`, `placement_origins_by` and
  `placement_volume_by` (Kiln.Queries uses them) charge what a query read to the asking mod's frame-read budget through
  kiln.internal.gate `frame_charge`: a ray or placement volume as one read, an entity or placement-origin query as one
  read per entity origin it visited. A ray is charged once it is cast. A ray refused before that (bad arguments, no
  world, out of the grid, the shared ray budget spent) charges nothing. Over a strict budget the query answers `ok = 0`,
  reason `FrameBudget`. A ray refused that way spends none of the shared ray budget, and the refused charge holds no
  slot (see "How the frame-read budget counts"). Kiln's own mortal rider-recovery safety queries (`kiln.world`'s
  `rider_landing.cpp`) pass owner 0 to `kiln.queries` so they are exempt from the per-owner frame-read budget (including
  strict mode on worlds above 20,000 entities) while keeping every other safety bound (the 65,536 entity cap, 3 ms scan
  deadline, one-per-step placement quotas, shared ray budget and phase/world-safe checks). Mod-initiated calls pass the
  mod's owner and keep their normal frame-read budget.
- **A declared ECS program is its mod's write slot** (owner answer Q6): its writes inside its update (declared write slots,
  `write_other`, the command buffer) apply in the step as they always did, never queued again; kiln.world counts them per
  program, read through `frame[world].programSlots`.
- **An unmarked write is the same slot's.** `EntityView.WriteUnmarked<T>` (since 0.2.0-dev.32.2) writes a component of a
  program's write list inside a wrap's or a declared program's stage without the game's save and replication mark: the
  kind of write the game's own programs make to components that are neither saved nor sent (`HookShotTargeting`,
  `HookShot`). It is a one-time write in the step like every other write of that stage (decision 9: the game carries on
  from it), with nothing journaled, held or reverted, because nothing of it is saved; `ComponentWrittenEvent` still names
  the mod. Components the game saves or sends take `Write<T>`, which marks them. A wrap's view writes, marked or not, are
  not counted in `frame[world].programSlots` (only a declared program's are).
- **Old paths** keep their behaviour and are told to the Gate under their owner: a tracked write of CurrentTransform (World.Write*,
  World.SetTransformScale, a native write_submit) is noted (ONCE, revertible with compare-before-write) for each typed field
  whose bytes it named and changed; a mod's `teleport()` is a noted action.

### `ai.target`: a creature's combat target (since 0.2.0-dev.32.2)

`frame[e:<creature>].ai.target` (C#: `FrameState.Ai.Target`, a `GateField<EntityId>`) is the entity the creature's AI fights
now, `EntityId.None` (0) when it has none. Its value is an integer id; 0 means none, never "no value".

- **Write** (`Gate.Write`, SET only: `Add` and `Mul` are refused `gate:not_exact` before anything is queued): selects that
  entity once, as the game does when it switches targets, in the next step (after the game's programs); the game goes on
  choosing from there. Writing `EntityId.None` drops the current selection once. It does not make the creature forget its
  threats (it may pick the same target again), and it is not a shield against attacks.
- **Hold** (`Gate.Hold`, PIN only: min, max and range are refused `gate:no_hold`; step cadence): re-selects the entity after
  the game's programs every step and keeps the game from switching away while the hold lasts. It cannot undo what the
  creature did with another target earlier in that step (an attack already started). A pin of `EntityId.None` keeps it
  without a target after each step; it is not a hostility shield either.
- **Lifetimes**: with kiln.world's verified entity reads, a numeric frame generation is the raw game generation plus one
  (raw 0 -> frame 1, raw 1 -> frame 2), because frame 0 is reserved for absence. This also keys the spawn-stamp cache:
  a reused id cannot inherit the first creature's pin or a queued preference. Raw `UINT32_MAX` cannot fit that encoding
  and is refused, never wrapped to an old lifetime. An unversioned `e:<id>` still means the entity under that id now.
- **Several mods**: pins compose as every Gate hold does, in load order (the last pin sets the selection); they share one
  hold of the game's target switching, and releasing one never lets go of another's. Release and removal follow the
  hold's removal choice: REVERT puts the selection back when nobody changed it since, KEEP leaves it; either way the
  target switching is let go only when no pin (and no `CreatureRef.PreferTarget`) still holds it. A known limit: a write
  under another mod's pin is journaled from the binder's receipts, not beneath the pin as on other fields. With both
  mods removed, together or one after the other, the creature can keep the write's target or the pin's until its AI
  next switches targets.
- **Kiln's own writers** go through the same binder and are journaled under this field: `CreatureRef.PreferTarget` (its
  selection and its hold of the target switching, noted under the calling mod; its expiry, release or the mod's removal
  lets the switching go and keeps the selection), and `Kiln.Combat`'s shelter (an enemy forgets a sheltered player: the
  threat it had of them and a selection of them; one effect per enemy shared by every mod sheltering that player, noted
  under each, never restored when sheltering ends). Their notes are KEEP: the service ends them itself.
  `CreatureRef.PreferTarget` now selects and reasserts after the game's programs, normally one step later than the
  former direct Pre write (a busy tracked-write queue can defer it further). Its public timer and expiry are unchanged;
  the managed call still sends `Command.Attack(target, threat)` before asking for the preference. A Gate pin wins the
  selection while both share the hold of target switching.
- **KEEP note side effect**: these internal notes use `set_removal(KEEP)` for the same mod on the same cell
  (`frame[e:<creature>].ai.target`). That also changes that mod's other ONCE rows and active Gate pins on that cell to
  KEEP, not only the service's note; their default release/removal will therefore leave the selection. Other mods and
  other keys/fields are unaffected. This is a cell-wide removal policy, not a separate policy per writer API.
- **Availability**: the field is writable only where kiln.world could declare tracked writes of the two components it
  changes when it loaded, and where the build's own reflection (kiln.types) describes every field the binder writes:
  where each lies in DynamicAggro and SelectedTargets is read by name per build (server 27054986 laid DynamicAggro out
  anew), never compiled in. Else `gate:unmapped`, with that reason (`ai.target: no layout for this build: ...` when
  kiln.types is missing or a field is gone or not what the binder writes); `CreatureRef.PreferTarget` is then
  unavailable and `Kiln.Combat`'s shelter reports `aggro: false` with the same reason. Transform fields are unaffected.
  Shown in Kiln's lab on servers 26430253 and 27054986 (0.2.0-dev.32.4, a lab bot player: `mods/tests/aitarget-lab`'s
  PreferTarget, once write and pin, and `shelter-test`'s forget); not yet with a game client. The `aitarget-lab` probe
  is excluded from non-lab deploys and release binaries; it registers no command without `kiln/data/aitarget-lab/enable`.

## Actions (lane G10: `kiln.gate.actions`, `kiln.internal.gate.actions`)

An action is a per-call change through the game's own code (give, take, damage, heal, kill, spawn, teleport, apply a buff,
unlock a node, a chat line, a system switch): one `KILN_GATE_F_ACTION` field of a registry, asked with `write()` kind
`KILN_GATE_ACTION` and its arguments as one JSON object (`KilnGateWrite.json`). It runs once at the Gate's next turn of its
world, is recorded with the mod that asked, and is never reverted.

- **Declaring** (instance registries): the schema's `"actions": {"<name>": {"doc", "arguments": {"<arg>": {"type": number |
  int | bool | string | id | key | vec3 | enum | json, "required" (default true), "min", "max", "values", "doc"}},
  "receipt": {"<field>": "<type>"}, "pending": bool, "state": "proven" | "unproven", "reason"}}`. registrygen appends one action
  field per action after the value fields (`gate_schema.g.h`: `k<Type>Field<Name>`, `k<Type>Act<Name>`, `k<Type>Actions`) and
  writes typed builders into Kiln.Gate (`CreatureState.Damage(key, amount, kind = null)`). An unproven action is refused
  `gate:unproven`, as fields are. An action whose builder was published taking the key only (its request `{}`) keeps that
  builder as it is and gets its arguments through a second builder named by `"csBuilder"` (`LocalAudio.Voiceover(key)` and
  `LocalAudio.PlayVoiceover(key, line, speaker = null, at = null)`): another signature under the old name would break
  `var f = LocalAudio.Voiceover;` (CS8917). Every argument of such an action is `"required": false` (its new ones are
  appended), so the wire still takes the old `{}`, and `"csRequired": true` marks one the typed builder takes as a required
  parameter. The binder refuses a request that lacks one (`gate:range`). registrygen checks both keys (a `csBuilder` is a C#
  member name, never null or empty), the C# names against the class's other members, and every builder's parameters: one
  C# name per argument (`key` is `keyArgument`), none named after the builder's local `a`.
- **Serving** (binders): `kiln::gate::actions::Table` (native/core/src/gate_actions.h) over the generated descriptors, one
  handler per action. The kind's `action` callback forwards to `Table::dispatch`, which checks the arguments before any
  handler runs (types, required, ranges, enum names, unknown names: `gate:range`), runs the handler (applied with a receipt,
  refused, dropped, or pending; a pending call answers with `Table::complete`), and records the call. `Table::attach` gives
  the catalog to `kiln.internal.gate.actions` after `register_kind`.
- **Old APIs** that run an action at once for their caller (Combat.Damage, Chat.Say, a system switch) keep doing so and
  record it with `Table::noted` under the caller's owner (the old member without an owner: the service's own): counted,
  never queued, numbers and timing as today (D5).
- **Reading** (`kiln.gate.actions` v1): `catalog_json` (every action: ref, key, side, arguments, receipt, pending, doc, and
  its `state` on this build: proven, or unmapped / unproven / removed with the `reason` a call is refused with), `find`,
  `receipt_json(ticket)` (kept 10 minutes, at most 16,384), `records_json` (per (action, mod): calls, noted, refused,
  pending, last step, `slow` and `maxUs`; and the last 256 calls with key, arguments, receipt, outcome and `source`, the
  label: an old API's name for a noted call). A pending call's answer finds its call by ticket however many calls came
  in between. Managed: `GateActions` (Of, Act, Catalog, Find, Receipt, Records), `GateActionInfo.State/Reason/Proven`,
  `GateArgs`, `ticket.ResultWithReceipt()`.
- **Handlers run inside the turn.** The Gate turn's budget (1.0 ms on a server) is checked between writes and actions, so
  past it the rest waits for the next turn; one handler cannot be cut short. A handler that runs longer than the whole
  budget is named once in kiln.log and counted (`slow`, `maxUs`): it must not search, load or wait in the turn; it answers
  `pending()` and finishes later with `Table::complete`.
- Kiln's own action kinds so far: `frame[e:<id>].teleport` (kiln.world), `chat[world].send / say / inject` (kiln.chat),
  `ecs[world].systemEnabled / postEvent` (kiln.types), `repl[world].inject {peer, channel, bytes}` (kiln.repl.net's
  message_inject; `message_inject_by` records it for the calling mod, Replication.Inject uses it).

## Event writers (lane G10: `kiln::gate::events`)

Events stay events (D4). A service's event kind (`kiln::gate::events::Kind`, native/core/src/gate_events.h) is registered
as `event:<Kind>` with its writable fields; a handler's write enters the Gate as `event_write(owner, context, field, value)`
from inside the dispatch (the kind's binder accepts only a context of the dispatch running on that thread) and the service
applies the value as before. The Gate counts per (event field, mod), with who overrode whom in one cast, never a record per
cast. One cast is one context inside one dispatch: every `Dispatch` (and `Kind::flush`) has a serial its binder answers
with the write, so a service that reuses its buffer for the next dispatch (a batch, a record on its stack) never reports a
later cast at the same address as an override. Hot paths on worker threads bump a lock-free `kiln::gate::UseCounter` (gate_counter.h) per owner and flush it into the
kind at the turn (`Kind::flush`).

| Kind | Fields | Who writes |
|---|---|---|
| `event:ImpactStarting` | `cancel`, `variable` | a handler of ImpactStartingEvent (Kiln.Abilities): its variable writes and its cancel (`Cancel()`, the base `CancelableEvent.Cancel()` of mods built before it, or the `Canceled` setter: the bus knows whose handler set it) |
| `event:Decision` | `allow`, `survivalHealth` | a decision's answer (kiln.decisions), for the mod whose handler decided it (`answer_by`; Kiln.Api's broker passes the owner of the handler that last changed the outcome), else the dispatcher |
| `event:ReplMessage` | `drop`, `rewrite` | a replication message hook's answer (kiln.repl) |
| `event:ServerWait` | `waitNs` | the pacing receiver changing a server pass's wait (kiln.pacing) |
| `event:ToolWear` | `debit` | each per-use wear debit a toolwear rule (or the items.toolWear registry band) applied, under its owner |
| `event:ToolAction` | `stroke` | each tool stroke a tool family's binding ran, under the family's owner |

## The raw tier (Native tier, D7)

The Native tier's back-end (G5a, over kiln.hooks) registers with `register_raw`: classify, resolve, read, write, patch,
unpatch, covered. The Gate classifies every raw write. Game data takes writes, and game code and read-only data take
patches. Kiln's image and unmapped memory take nothing (`gate:raw_unsafe`). A write inside memory a mapped Kiln field covers
is `gate:raw_covered:<field>`. **Generation 0 is never refused for class or coverage**: its writes work as today and are
labelled in the report (risk R3). Generation 1 is refused. A raw write is journaled with its bytes before and after, and
reverted with compare-before-write. A patch is restored by the back-end when its owner is revoked (the kiln.hooks owner-cleanup rule).

The back-end is `native/core/src/services/hooks_gate.cpp` (lane G5a; [hooks.md](hooks.md), "Memory through the Gate"). Its
`resolve` takes `sym:<sigdb name>[+|-<offset>]:<bytes>` (Kiln's definitions, then the mod fragment the name's prefix
names); a game path (`game:<view>/<id>/<member path>`) is a definitions edit, the registry IR's raw form, and resolves to
nothing here. A raw row keeps the ref its caller gave: `report_json`'s `raw[]` names a symbol ref by it (`"ref":
"sym:..."`, `"at": "addr:..."`) and carries `"source"`. kiln.hooks' old members keep their immediacy: a write or patch
lands when it is made, on any thread, and the back-end tells the Gate with the in-core seam `note_raw` (gate_host.h; a
queue push, never the turn lock), which records it at the raw world's next turn as the owner's raw row (classified and
covered, labelled, never refused; reverted at the owner's removal, or kept: removal KEEP); `raw_closed` closes a patch's
row when the back-end restored it (an old `unpatch`, `revoke`, `revoke_owner`). Raw rows belong to the raw world's session
and go when it stops, as the other rows of a world do.

## Multiplayer seams (lane G1b)

A server-owned field written on a joined client becomes a request (`request()`, or `write()` itself). G1b's channel sends it
(`gate_host.h` `set_request_sink`), and the server applies it only when a server-side mod accepts it (`apply_request`, under
the accepting mod's owner, with source `client:<steam id> via <mod>`). Without a channel the write is refused
`gate:server_owned`. A client-owned kind (camera, UI, local visuals) exists only in the client's Gate and is refused
`gate:client_owned` on a server. Client views of the server's holds come in through `set_view`. An action of a client
world's kind asked while no client world runs (the main menu) is refused at once, `gate:no_world` (INT3), never queued for
the next world; the old front-ends (`Sound.Play2D`, `Sound.PlayAt`, `Screen.*`, ...) keep working in menus as before and are only recorded.

## Binders (`kiln.internal.gate`, Kiln's services only)

`register_kind(service, desc, &kind, &first_field)`: one registry of one space, its fields (`KilnGateFieldDesc`: name,
type, applies, holds mask, default cadence, flags, save, mapping, ids.lock id, schema range), its key kind, world, side, hold
point and callbacks (`resolve_key`, `format_key`, `key_alive`, `read`, `read_json`, `write`, `action`, `persist_key`,
`match_key`, `journal_json`). Field `i` gets handle `first_field + i`. The Gate calls `write` with one `KilnGateBindWrite`
whose `bind` says why: ONCE (the turn's composed absolute value of ONCE writes), HOLD (a hold's value: at a hold check, or
the turn's when only holds changed it), REVERT (for a list field: put back that owner's list
ops), ARM/DISARM (inline), LAYER (definitions: op, value and the owner's generation as asked), EVENT, RAW, ACTION. Rules:
- `key_alive` answers `KILN_GATE_KEY_ALIVE` (1), `GONE` (0: the thing is gone, its holds are dropped) or `AWAY` (2: not
  here now, back later under the same key, e.g. a character not in game). An away key's holds stay armed and unchecked,
  are saved as live, and apply again when it is back; writes to it are dropped meanwhile, and a removal at a load waits.
  An item key (`KILN_GATE_KEY_ITEM`) the binder answers GONE for is also away while Kiln.Saves keeps the item's instance
  record waiting for it (its player left with it, or its chest's area unloaded): Kiln.Saves says so through the records
  table (`key_away`), and when the record is matched to the item's new entity (the player or the chest is back) the Gate
  moves the item's cells there (`rekey`: holds keep their handles, journal rows their values) before its next hold check.
  An item named by its saved record (`i:<record id>`, `GateKey.ItemRecord`) resolves to the item that carries the record
  now, on the server's tick thread (elsewhere `gate:wrong_thread`; `gate:stale_key` while its item is away, `gate:no_key`
  when no item carries it);
- a list field's `read_json` gives the list as a JSON array. For a field saved with the world, the Gate reads it before an
  owner's first list op and after each, and the gate/ bundles save both (kiln.saves, "The Gate's records");
- a field whose value the binder keeps itself (no game memory behind it, nothing the game saves: a taming refund, a pet's
  order) sets `KILN_GATE_F_RESTORE`: at a world's load a loaded mod's saved ONCE value comes back to the binder as
  `BIND_ONCE` with `KILN_GATE_BIND_F_SAVED` (a list: json is the whole list, not list ops), at the turn that takes the
  restore, before that turn's writes of the cell. A `keep` record of such a field whose mod is not installed stays set
  aside (`owner_missing`) in the saves until the mod returns instead of being dropped (a `released` record is still
  removed). Fields the game saves itself get only their journal row back;
- callbacks run on the kind's world thread at the turn or the hold point, under the core's fault guard. A binder that
  faults has its fields refused `gate:no_binder` from then on, and kiln.log says so;
- `resolve_key` and `format_key` may run on any thread (pure parsing, or a table the binder owns); `format_key` also runs
  inside `report_json` under the turn lock, so it takes no lock that waits for a turn;
- a binder never calls the Gate's `write`/`hold`/report members while holding its own lock. It tells the Gate about a write
  it made itself (an old API for a generation-0 caller, an action's effect, a hosted loader's diff) with `note`, and about
  another writer's change of a journaled or held field with `foreign`. Both may be called from any thread and are queued;
- a write the binder makes later answers `PENDING`, then `complete(ticket, result)`;
- `set_mapping` changes a field's mapping after a proof; `set_mod_order` takes Kiln.Host's order rows
  (`[{"mod", "gate", "state"}]`); `register_frame` registers the per-frame back-end.

**Aliases** (`register_alias`, appended to v1 by lane G8; check `header.size`): a binder may declare one of its own fields
an alias of another kind's field, with a key map. `playerState[c:<character>].attributes.stamina` is
`creatureState[<the character's entity>].attributes.stamina` while the character is in game: every write, hold, read,
`read_json`, `journal_json`, `set_removal` and request through the alias's ref or handle is redirected to the target's cell
under the mapped key, so the two refs are one stack (their holds compose in load order, Q3), the journal of either ref
lists every owner, and the turn, the save and the report see only the target. A key the map cannot place (a character not
in game) is `gate:no_key`; a target whose kind is not registered is `gate:unmapped`. The key map runs on any thread and
takes no Gate lock. An alias goes with its kind.

**Claims** (`register_claim`, appended by lane G8): the other direction, for a value whose identity is not the key it is
written under. A binder's own field claims the keys of another kind's field that its map places:
`playerState[c:<character>].attributes.stamina` claims `creatureState[e:<a player's entity>].attributes.stamina`, so every
call on the creature ref of a player (write, hold, read, journal, set_removal, request, an old API's `note`, `foreign`)
goes to the character's cell. That cell is the one stack and the persistent identity (saved by character), and the
playerState binder applies it to whatever entity the character plays now (a rejoin re-targets it). Keys the map does not
place (a creature that is no player) keep the claimed field's own cell, and so do all keys while the claiming field is not
mapped on this build (unproven or removed: it refuses writes), or its binder faulted; once a proof maps it, the claim
applies. A `note` of the claiming service's own owner on a claimed cell is its binder's write and is not journaled twice. playerState uses claims, not aliases, for its creature
values.

Lock order: the queue lock is a leaf; the turn lock is held by the world thread running a turn and by readers of the
journal and report (they wait for a turn to end); no Gate lock other than the turn lock is held across a binder call. Each
world keeps its own turn state, CHANGE-cadence and AFTER_PROGRAMS work: a hosting client turns its server world on the
server thread and its client world on the main thread at the same time.

## The report

`report_json` (any thread, consistent between turns) gives `{"format": 1, "gate": {<world>: {step, turns, queued, holds,
journal, journalDropped, applied, clamped, refused, dropped, turnUsLast, turnUsMax, holdsUsLast, holdLag, holdChecks,
gameChanges, frameReads, frameOver}}, "holdsEnabled", "owners": [...], "instance": [{registry, field, keys, gameChanges,
holdLag, sample, writers: [{who, kind, generation, keys, removal, cadence, removed}]}], "raw": [...], "events": [...], "actions": [...],
"sameTurn": [...], "removed": [...], "refusals": [{who, token, space, count}]}`. A writer with `"removed": true` (since 1.0) is
a mod that was removed and of which nothing is in the value any more: Conflicts leaves it out. A writer of kind
`"inPlace"` (since 1.0) declared that its own code writes the field (`declare_in_place`): it has no keys and nothing to put back. Lane G14 turns these into registry.json's
`instance`, `raw`, `events`, `loaders` and `gate` sections, kilnctl `gate` and the launcher's Conflicts page. Each distinct
(mod, refusal token, space) is written to kiln.log once per world.

## Keeping "nothing else touches game data" true: gate-check

`tools/check.sh` stage `gate` runs `tools/gate/gate_check.py`. It scans every non-test native source for game-memory access
(G0's inventory patterns). A flagged file passes when it carries `// gate: binder <kind>`, or `// gate: exempt <class>` with
a closed class (process plumbing, kiln record, offline cook, lab tier), or when `tools/gate/inventory.tsv` lists it as exempt
or as a row a round-3 lane still has to move (pending, counted per lane). A new file outside all of these fails the check,
and so does an exempt tag with any other class. `KILN_GATE_STRICT=1` (`--strict`) also fails the pending rows; that is the
TM3/INT3 gate, once every lane has landed. Tests: `python3 -I tools/gate/test_gate_check.py`.

## Tests and cost

- `native/core/tests/test-gate-abi.sh`: the three headers' layouts (C11/C++20, host and Windows x64);
- `test-gate-core.sh` (ASan/UBSan): order with generations and unnamed mods, same-turn writes, hold composition, cadences,
  budget carry-over and round-robin, journal bounds, revert/keep/drifted/parked, reload grace, transactions, revoke, wrong
  thread, sides, sub-owners, layered kinds, actions, events, PENDING, notices, the persistence seams;
- `test-gate-raw.sh`: classification, coverage, generation 0 kept as today, revert, NOW, symbols, raw reads, and the
  frame-read accounting model against a reference (seeded runs: workers, stalled and failing copies, query charges, soft
  and strict);
- `test-gate-tsan.sh` (ThreadSanitizer): producers, readers, revokes and the world thread together; then a hosting client's
  two worlds on two threads with CHANGE and AFTER_PROGRAMS holds, completions, subscriptions, the load order and a kind
  registered while turns run;
- `test-gate-alias.sh` (ASan/UBSan): aliases: two mods holding through the two refs land in one stack, releasing one
  leaves the other, the journal of either ref, a character not in game, a missing target, the alias's handle;
- `test-gate-perf.sh`: the per-step cost (the lane report has the numbers), including the journal at its bound. An idle
  turn, which is every mod set that does not use the Gate, costs microseconds.

## Far lights on this client (since 1.0)

`localRender` controls how far away the game's far lights are drawn. Read the
distances in metres once the resource has loaded. Keep both distances together.

```csharp
var key = GateKey.World;
var start = Gate.Read(LocalRender.Lights.Reach.Min, key);
var end = Gate.Read(LocalRender.Lights.Reach.Max, key);
var change = await Gate.Act(LocalRender.SetLightReach(key, start, end + 100)).ResultWithReceipt();
if (!change.Ok) Log.Info($"Could not set light reach. {change.Reason}");
// When your view ends, release your hold with LocalRender.ClearLightReach(key).
```

The receipt says whether the renderer accepted the request. The next frame shows
the latest hold, including holds made through `Vfx.SetDrawDistance` on the same
effect. Clearing the hold or unloading its mod restores the previous request or
the game's distances. Nothing changes on other clients.
