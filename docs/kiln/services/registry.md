# Stable data registries

Kiln's registry schema uses Kiln ids and fields, not the game's functions, types or memory. See the
[registry guide](../modding/registries/README.md) for fields, ordering, ids and tiers.

## Native stage: kiln.registry v1

The 96-byte table (88 before 0.2.0-dev.32) in `native/core/abi/services/kiln_registry.h` supplies schemas, field metadata, reads/selectors,
owner-bound staged IR, stage callbacks, ready notifications and the current report. The stage runs every mod's add,
then alter, then final, in Host load order. Successful callback turns are retained for later live recomposition; no
native callback or mod assembly is invoked again by a pack reload.

The existing `schema_json` member also exposes each field's additive `joinedClient` marker, separate from `applies`
([visibility values](../modding/registries/README.md#what-a-joined-client-sees)). After start it includes `bootSync` with
full SHA-256 `values` and `order` hashes of client-needed boot registry edits, and since 0.2.0-dev.32 `fields`, one SHA-256
per Kiln field (`"difficulty.enemyDamageFactor.max"`) so a join that differs names the registry and field (left out when this
start could not apply them as asked: [join compatibility](../network.md#registry-boot-values-and-order)). The same immutable snapshot is in the
registry report; it is not affected by report caps or later live layers. Since 0.2.0-dev.32 it also includes
`replaySync`, `{"format": 1, "packages": [{"who", "state": "ran" | "replayed" | "failed", "record"}]}`: each package the
start's change journal lists, whether its Lua ran, it was replayed by effect replay (`record`: the first 16 hex digits of the
SHA-256 of the recorded effect it was replayed from, the record's `fields` with their values; not its build, side or time) or
its Lua failed and it was not replayed
([effect replay at the join](../network.md#effect-replay-at-the-join)). The Host reads the small schema snapshot for
join fingerprints rather than loading the entire writer report. These are additive JSON members; the table and
field-info ABI layouts are unchanged. [Join compatibility](../network.md#registry-boot-values-and-order)

**Names in the report** (since 0.2.0-dev.32): the table grew to 96 bytes with `set_names` at its tail. Kiln.Registry sets one
callback per process (`KilnRegistryNameFn`, Kiln.Host starts it at the load order), and kiln.content's report writer asks it
once per entry of every `state/registry.json` it writes: each row of `fields`, `conflicts`, `refused`, `added` and `removed`
gains `displayName` (at most 255 bytes) and `displayNameSource` (`derived`, `game`, `catalog`, `mod`: `KILN_REGISTRY_NAME_*`,
the numbers of C# `DisplayNameSource`), the same name the entry's C# `DisplayName` gives. The start's file is written at once
without names and again with them on the report writer's thread; a live report's file has them from the start. The callback
never runs on the stage thread, a world's tick or inside the runner's lock; a fault in it removes it. `report_json`'s text has
no names. No callback, an older kiln-content.dll, or a failure: the row has no name and readers show its id.

Owner revocation removes queued work and callbacks. Already-taken start-time edits remain until the next start.
Callbacks already in flight are not waited for; their function and user state must remain valid until they return.
A faulted stage turn is dropped; a fault in either callback kind removes its subscription.

### GameStart entries

The stage supports `items`/`recipes` add and `items`/`recipes`/`loot` remove; `loot` add and `drops`/`balance` entry
operations are unsupported, and so are the dev.32 registries' (`creatures`, `arsenals`, `perks`, `skills`, `stations`, `buffs`,
`abilities`: fields only; their schemas say `add: false`, `remove: false`: a mod's own buffs and abilities are kiln.gamedata
clones or blocks). The live back-end writes the dev.32 registries over kiln.gamedata's entries through one gamedata-section writer
([adding-a-registry.md](../adding-a-registry.md) 2.8b). C# uses `RegistryStage.Add` with typed `AddLike` extensions, and typed `Remove(pattern)` in
Alter/Final. Each addition clones a present Kiln `like` chain, with stable identity, inherited fields and checked overrides.
Definitions register through the existing content path; per-world registration failures refuse dependent additions too.

Removal retains game records and id lookup, never deletes saves or already-owned copies. Removed items remain usable in
inventory, equipped slots and containers. Recipe removal hides station/all-recipes views; loot removal filters random-loot
candidates without changing direct drops. Item removal also hides dependent recipes and disables affected physical drop
slots (`chance=0`, `weight=0`, no resize). Unproven required drop/recipe rows, unsafe all-zero groups or failed visibility
bindings refuse the item removal whole, not just one exclusion path. Later registry chance/weight conflicts cannot reactivate
removed-item slots. The current build record (server 1287369) proves the drop rows, so item removal applies there; a game build
whose drop rows are not proven yet refuses item removal whole (`drop tables not proven on this build`).

GameStart intent is retained until restart, even across code-owner retirement and changed/deleted pack entry operations.
Kiln pins each mod/id/registry's GUID and terminal game-base GUID in `kiln/data/registry/entry-compat.json`, outside per-build
caches and saves. Incompatible id reuse, corrupt records or failed atomic storage refuse the affected definition. MissingContent
persists flattened effective item definitions and restores the same identity without missing clone ancestors, recipes or
distribution. Returning mods adopt that identity; restarting without a removing mod restores original game visibility.
The [entry guide](../modding/registries/README.md#entry-add-and-remove-gamestart-only) documents the exact refusal and lifetime rules.

### Limits in the game's code (dev.32)

The `limits` registry's values are numbers in the game's code, not data (regmap entries kind `hooks`). At start the stage
composes them like any restart field and kiln.content takes them (`registry/limits.cpp`): Kiln reads the game's own value
from its code (sigdb `limits/*`) and installs its own hook of the game's check only for a value that is not the game's, so a
start without such an edit touches none of that code. The hook answers on whatever thread the game asks; the value holds for
the process (later entry points: `RestartRequired`). No ABI member: the values go through the existing stage and report.

Another mod's or plugin's own hook of the same game function (More Flame Altars' `AltarLimitHook` on the altar check) is a link
of the same kiln.hooks chain, and the first link that answers by itself decides. Kiln refuses nothing there: once its hook of a
value answers, it looks at kiln.hooks' hook map when the hooks took their values and then from kiln.content's tick (at most
every 2 s, the map read only when its links changed), and reports each other hook as a conflict line with an older path
(`registry.json` `conflicts`, `limits[game:limits].maxAltars`, kind `overridden` or `composedOn`, certainty `certain` for a
kiln.hooks link and `bestEffort` for another module's jump; `limits.cpp` `other_hooks`, `hook_lines`), plus one kiln.log
warning per line. A line found after the start writes `state/registry.json` again (no new generation, no ready event).

## Native live changes: kiln.registry.live v1

Since mod API **0.2.17**, this is a separate 56-byte table, not an extension of the stage table. Its header is
`native/core/abi/services/kiln_registry_live.h`. It is supplied by kiln-content.dll on server and client.

1. `begin(owner, entry_point, &handle)` creates an owner-bound draft.
2. `submit(owner, handle, ir, ...)` copies ordinary registry IR into it. A batch must name that owner's bound mod.
   Parsing/mapping refusals are returned per edit (the result's reason names the first, since 0.2.0-dev.32.2); known live
   edits remain in the draft. This is preparation only:
   use its accepted/refused counts and report, not its outcome tag as an application verdict. `commit` supplies that verdict.
3. `commit` composes the accepted edits after the preceding registry composition. It retains the handle and its IR,
   so later pack changes re-evaluate relative edits over the new pack values.
4. `revert` removes only that handle's edits and recomposes the other changes. Reverting an earlier change never puts
   an old snapshot over a later change, an older pack or a `Content.*` code owner. Revert consumes the handle.

Later commits win, relative operations compose, and `exclusive`/`yield` retain their normal meaning across entry
points. Pass names do not reorder separate transactions: A commits a Final set to 70, then B commits an Alter set to 80;
the result is 80, and reverting B restores 70. The copied base is prepared once and later turns use touched-entry overlays,
not a full-base reconstruction for each retained handle. Registry layers remain above old packs and below `Content.*` code. `read` returns actual live values through
the mapping, including lists and formulas, without creating a layer. Restart reads use the kept start-time composition;
pre-world reads include composed pending process changes. Kiln.Host's automatic runtime passes read through the
Kiln-internal `kiln.internal.registry` v2 `read_pass`: the same live value without the reading mod's own registry rows
(its stage edits and live changes), so a pass reads the pre-pass values and read-derived assignments never stack. Kiln.Host
names the mods whose code uses the registry API in the stage order, and the stage then decodes the full stable model at
resources-ready, before kiln.content writes packs into resident resource pages. A warm start with no registry user does not
decode the archive (the per-build id ledger is still written when missing); a native plugin's first begin/read/selector
then prepares the model once, outside kiln.content's store lock, from the game's bytes with Kiln's own store writes taken
back out (another loader's writes stay). Ready/status/schema inspection alone does not. Full models are cached and validated against resource bytes,
type listings, decoder/Kiln versions and the regmap. Legacy boot writers' affected resource bytes are frozen before their
writes, and their copied documents are evaluated once during deferred preparation, preserving both relative values and
writer attribution. First-use decoding/preparation can cost more than a later commit; use ModLoad when that work should
happen before a world. An unmapped or unproven field is refused, never inferred from a similar game field.
Since 0.2.0-dev.33.36 a field that this game version never reads is taken instead, and `kiln.log` says so once
([which fields](registry-and-world-identities.md#j1--not-applicable-reason-12)).

### Deferred preparation and the worlds' threads

Since 0.2.0-dev.32.17 a `read` or `select` on a world's thread never waits for that preparation (before, kiln-settings'
first step waited 15.8 s for it on a player's slow drive). While the base is not prepared, such a call starts it on
kiln.content's base worker (`Runner::warm`) and returns `KILN_ERR_UNAVAILABLE` at once; a later step reads the value. Off the worlds' threads `read` and `select` prepare the base and wait, as
before. `status` sets `KILN_REGISTRY_STATUS_PREPARING` (`1u << 1`, since 0.2.0-dev.32.17) while a deferred base is
neither prepared nor failed, so a caller can wait for it without asking again each step. The flag clears when an
attempt succeeds or fails. A later world-thread read can retry a failed attempt on the worker, with a one-second
backoff; reads on other threads can still prepare the base themselves. A cleared flag alone is not proof that every
field can be read: use the result code and `field_info` to distinguish an unmapped field from a failed preparation.
kiln-settings keeps mapped bounds pending through failures and applies them once they read successfully; unmapped
fields keep their readme bounds. The live back-end's begin/commit/read path
(`kiln.registry.live`, Kiln.Host's runtime passes) is unchanged: Kiln.Host flags the mods that use it, so their base is
decoded at resources-ready, before a world.

### Entry points and worlds

| Entry point | Inputs and lifetime |
|---|---|
| Game start | The existing stage table, add/alter/final. Restart fields may be baked here. No per-world inputs. |
| Mod load | Global/process inputs. A committed change made without a world waits for the first world; it follows its owner across worlds. |
| World load | A world must exist. World settings are allowed. The change expires when that world ends. |
| Hot reload | Reloaded mod/config inputs. World-scoped when committed with a world; otherwise waits for a world without per-world inputs. Kiln.Host commits a pass that replaces a mod's ModLoad point with Mod load lifetime unless it read per-world settings. |
| Manual | An explicit runtime transaction. A world must exist; it expires with that world. |

The world token is Kiln-owned and process-local, never a game address. A draft bound to one world cannot commit into
another. Native retirement only marks an owner dead; live layers are removed on the world thread at its next registry
publication. No game calls run on the owner-retiring notification thread.

A later entry point refuses each restart-only field with `RestartRequired`; it does not silently alter boot data or
quietly discard unrelated mapped live edits. Entry add/remove are GameStart-only; later requests report `RestartRequired`.
Automatic later passes keep unrelated valid field edits, but a Manual draft containing an entry-operation refusal commits
none of its valid fields. Raw game paths remain refused by this stable live API; the existing Advanced `Content.*` and raw
paths keep their previous behavior.

### Results, safety, reports and bounds

`KilnRegistryLiveResult` is 232 bytes. Its outcome distinguishes applied, waiting for a world/resource, refused,
restart-required, world-required, reverted, skipped by another writer, and unverified rollback. Accepted/refused/skipped
counts and a reason accompany it. A native argument/owner/thread/handle error uses `KilnResult`; a valid request that
cannot take effect uses the result outcome. Mod load, world load and hot reload changes refuse **per entry**, like the
stage: a selected entry that cannot take an edit (an exclusive conflict, an entry missing in this world, a config it
lacks, an inexact whole-number value) is refused alone and counted, the rest applies, and the result is Applied with
`refused > 0` and the first reason; an entry refused at binding is left out for that world only. A **Manual** transaction
has two refusal boundaries: any entry-operation refusal commits none of its valid fields, and a binding or evaluation
refusal of any field takes the whole candidate back. Field-only parse/mapping/composition-conflict/restart-field refusals
remain per edit: valid live fields in that draft may still commit. A candidate's own failed write takes it back too;
an unproved take-back is **Unverified**, not success. A failed write is whole-change at an entry point as well: per entry
refusals are for binding and evaluation, which happen before anything is written.

Cost storage is checked per entry on the running build. A fractional mana/stamina cost for an entry with whole-number
storage is refused, never rounded; float-config entries keep fractional values. A Manual transaction's result uses
`Refused`; an entry point's result is Applied with that entry counted in `refused`. Either way the reason
begins with the stable token **`not_exact: `**, followed by `items.<field> of <item> is a whole number on this build;
<value> was not written`. Tools may match that token together with the refused outcome, rather than parsing human text;
it is distinct from Unproven mapping refusals and transport errors. The native header exposes
`KILN_REGISTRY_LIVE_REASON_NOT_EXACT` (`not_exact`). The token is also kept on start-time/world-load refusal rows. A field
the schema itself types as a whole number (`abilities.costs[].mana`) refuses a fraction when the IR is read, with the same token
(since 0.2.0-dev.32.2): `not_exact: <registry>.<field> of <entry> is a whole number; <value> was not written`, in the submit's
reason and the commit's `Refused` result alike.

Both writes and reverts compare with Kiln's last applied bytes. If another writer has changed a slot, Kiln leaves that
slot to it for the rest of that world and names the skipped operation in the report; the change's other fields stay
applied. A retained change that cannot apply at a later application (a binding or evaluation failure, or a failed write of
one of its own slots) is inactive for that world only: its handle stays valid, a Mod load change is tried again in the next
world, and the report names its mod. A failed write is charged to the change that owns the slot, never to another change,
an unrelated pack edit or a committing candidate's own failure. The wording is “another
writer”, unless kiln.assets' write records prove a ShroudForge package of kiln mode wrote the slot at run time (next
release, sfi R3: kiln-sfi names each package's loaded writes, `shroudforge:<package>`): then the skipped row names it and
the field gets a `runtimeWriter` writer of certainty `named` in place of the drift row
([registries guide](../modding/registries/README.md#who-else-wrote-a-field)). Since 0.2.0-dev.31.17 the
field's row in `registry.json` also gets a best-effort `drift` writer naming the suspects Kiln can see (the drift probe,
[registries guide](../modding/registries/README.md#who-else-wrote-a-field)). This is not a promise to identify arbitrary
DLL writes. Since 0.2.0-dev.31.18: writes made after the last report (a later code change, another loader's write) reach
`registry.json` without a reload, at a look about 2 s after Kiln's content store changes and every 10 s otherwise (a look
reads at most 1,024 of the slots the registry writes a tick; no new generation or ready event).

Transactions queue a rewrite of `kiln/state/registry.json` and advance `kiln.registry`'s snapshot generation at the next
registry pump, outside the store lock; multiple updates before that pump may coalesce. They do not send `WORLDLOAD`
or dispatch ready callbacks from `commit`/`revert`. Only real world/pack applications send that event. A result's
`generation` is the last published snapshot, not a promise that its queued report has already been written. Nested
`commit`/`revert` calls while a transaction is in flight return `UNAVAILABLE`. Writer sources identify the live handle
and entry point. Waiting drafts do not pretend that game bytes changed.

There are at most **64 open drafts** and **1,024 retained changes** in the process, **16 open drafts** and **256 retained
changes** per owner (begin returns `UNAVAILABLE`; kiln.log names the cap), **each registry's edits per change at most its
schema's `editsPerCall`** (4,096 unless the schema declares more; `randomLoot` 16,384; since 0.2.0-dev.32, before: 4,096 edits in
all, past it `INVALID_ARGUMENT`; a submit past a registry's cap now takes nothing and refuses its batch whole, one row per
registry it names, the over-cap ones first; the stage's code batches the same per batch), **64 MiB of copied IR** in
all changes, and the stage's existing 16 MiB/32-level document limit. Revert releases a handle. Handles and world tokens
are never reused in a process. `begin`, `submit` and `status` accept any thread; live `commit`, `revert` and `read` require
the active world's thread. Without a world they operate only on copied data.

The TestKit currently marks this native table unavailable rather than pretending to simulate game byte ownership.
The native host suites exercise it over the real store, mapped readers and synthetic game memory. Real-client and
multiplayer behavior is not verified by those suites or a dedicated-server lab; a successful DLL build alone does not prove it.

## Native views: kiln.registry.view v1

Since 0.2.0-dev.32: a separate 48-byte read-only table (`native/core/abi/services/kiln_registry_view.h`, served by
kiln-content.dll on both sides; kiln.registry and kiln.registry.live are unchanged). One view per registry (stable: read
through the stage's resolved view, `read(KILN_REGISTRY_VIEW_RESOLVED, ...)`, with the field's mapping on this build) and one
per other resource type of the running build (advanced: Kiln names derived from the game's reflection, the alias table
`<game>/kiln/regmap/views.json`, read-only). `views_json`, `fields_json(view)`, `read(view, id, field)`, `select(view,
selector)`, `entry_json(view, id)`; a refusal returns its code (`UNAVAILABLE`, `NOT_FOUND`, `INVALID_ARGUMENT`) and copies the
reason, in Kiln words, into the buffer. Any thread: an advanced read decodes the resident bytes under kiln.content's store
lock. The catalog (every struct type kiln.types lists that kiln.assets has resources of) is built once per process at the first
call after the stage; an advanced view's entries are listed when first needed (about 0.2 s for thousands of entries on the
lab's server; the service lock is not held meanwhile, so no other call waits but one for the same view; a stable view's first
read needs the registry's base: the stage decodes it at resources-ready for a mod Kiln.Host flags as a view reader, `"views":
true` in the order, else `Runner::warm` prepares it on kiln.content's base worker from the view service's first call; the
preparation runs outside the runner's lock, so no other registry call waits for it, and since 0.2.0-dev.32.17 a read on a
world's thread meanwhile returns `UNAVAILABLE` instead of waiting) and again when its type's resources change, and a
call keeps the listing it started on. Code: `registry/views.{h,cpp}` (names, the alias table, values; plain data), `registry/view_service.{h,cpp}` (the
service and the C table over an env), `registry/view_types.cpp` (the reflection as plain types), `registry/view_table.cpp`
(the env over the game). Mod-facing: [registries/views.md](../modding/registries/views.md).

## kiln.registry.declared v1 (0.2.0-dev.32, `native/core/abi/services/kiln_registry_declared.h`)

Registries mods and Kiln declare (DESIGN 6.2; mod-facing: [declared.md](../modding/registries/declared.md)), in kiln.content's DLL:
`declare` (a schema document, before the stage, as the owner's mod), `entries` (a binder registry's base, from its declaring
mod's owner; `kiln:` registries from Kiln's own owners), `resolved_json` and `read` (views 0 and 2), `change`/`revert` (live
changes after the stage, kept as the owner's layer, in its mod's generation; at most 256 per owner; only its owner reverts
one), `subscribe`/`unsubscribe` (the resolved values at the stage's end and after
every change; `"*"` for all), `list_json`. The stage composes a declared registry with every other (its spec in the schema, its
entries in the base); kiln.registry's `read`/`select` route a declared name to it; `field_info` says mapped; kiln.registry.live
refuses a declared name's live edit and names `change`; registry.json shows a declared registry as the Host composed it last
(a binder's entries after the stage apply the edits waiting for them, and the report is written again).
