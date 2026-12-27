# Capability dependencies and safety classes

Every capability row (`kiln/state/capabilities.json`, [docs/kiln/services/caps.md](../../docs/kiln/services/caps.md))
says here what it rests on in the game and how far it reaches into it. This is the data the core will need to decide
each row from the proof levels of its inputs after a game update, instead of from the one `verified` bit of the build
record (design: option C of the modular gates study, 2026-12-01). **Nothing reads this yet:** the core, the launcher and
the gate ignore it. `tools/capdeps/capdeps.py` checks it: `pipe check capdeps`, part of the full check (`tools/check.sh` shows it as a warning).

One file per producing area: `<area>.json` holds the rows whose state that area's code decides (`items.json`: kiln-items
and Kiln.Items; `core.json`: caps.cpp, kiln.boot, the in-core services). Format: `schema/capability-deps.schema.json`.
`not-rows.json` lists row-shaped string literals that are not rows (the checker's coverage scan finds them).
`anchors/<area>.json` holds what each code citation of `<area>.json` was written for (below, Snippets).

```json
"items.fuel": {
  "kind": "sigdb-feature", "sides": ["server"], "producer": "kiln.items", "class": 4,
  "inputs":  { "capabilities": ["kiln.items"] },
  "writes":  [ { "what": "a container's water amount", "via": ["items/InventoryAddItems"],
                 "constants": ["items/item.flags"], "at": "native/services/items/fuel.cpp:120" } ],
  "api": ["Items.Fuel"], "evidence": ["sigdb/symbols/server.d/items.json:446", "native/services/items/fuel.cpp:120"],
  "confidence": "checked"
}
```

## Fields

| Field | Meaning |
|---|---|
| `kind` | `sigdb-feature` (its own sigdb declaration is an input, implied), `core`, `service` (`kiln.<service>`: the table is here), `service-row`, `managed-row`, `boot-row`, `family` (rows made from data at run time: `registry.<registry>.*`, `eml.*`, `sig/*`; `pattern` says which) |
| `sides` | `server`, `client`; a `sigdb-feature` names every side whose sigdb declares it (the client's sigdb includes the shared `server.d` files, `tools/sigport/sides.py`) |
| `producer` | the service, plugin or `core` whose code decides the row |
| `class` | the safety class, below |
| `game` | `false` when the row touches nothing of the game (`kiln.log`); no proof level applies to it, so it is always on: such a row names no game input, write or hook on a sigdb symbol (the checker refuses one) |
| `inputs` | what the row rests on beyond a feature's own declaration: sigdb `features`, `symbols`, `constants`; kiln.types `enums` and `layouts` by name (`keen::ecs::PlayerInputType.Sprint`, `keen::ItemInfo.itemLevelRange`, `keen::ecs::DynamicAggro@size`); `regmap` rows (`items` or `items.maxStack`); `engineProfile` sections (`ecsWriteLayout`); other `capabilities`; `literals` a read relies on (`"<file>#<function> <value>"`, as in `writes`) |
| `hooks` | each detour: the sigdb `symbol` (or a `site` sigdb does not name), `mode` `observe` or `steer`, `at` file#function |
| `writes` | each write path and exactly what it relies on: `via` (sigdb symbols called or detoured on the way: their code must be byte-identical), `constants` (sigdb offsets, sizes), `layouts` and `enums` (kiln.types names), `engineProfile` (since 0.2.0-dev.32.15: runtime JSON sections checked for the exact executable), `literals` (`"<file>#<function> <value>"`: a game value compiled into Kiln with no per-build source), `at` |
| `api` | C# members (or native table functions) that depend on the row |
| `evidence` | `file#function` a reviewer opens to check the entry |
| `confidence` | `checked` (read in the code at the evidence) or `guess` (the `note` says what is open) |

## Safety classes

The class follows the data flow, not the call. Unknown means 3.

1. **Read**: reads game memory, or calls a game function that only reads, and reports it. A call that blocks on or registers
   with the game (`WaitWorldJobs`, `AddLogListener`) is no read, and neither is taking a game lock word.
2. **Observe hook**: detours game code without changing arguments, results or control flow; it only records. A link that
   writes game memory after the original (markers.client_map_steps) is no observer.
3. **Write or steering hook**, or a read that chooses a write path (ShroudLink's `plain()` deciding which `give()` runs is
   a write; ui.entity_screens.view_item's item-used byte deciding whether a locked screen opens). A read whose value a
   write row also uses stays a read when that write row lists it as an input (chat.players under chat.send;
   players.admin, the game's admin bit, under the writes it chooses: players.admin_rights, the row EMF's admin commands
   and mod messages and Kiln.Skills' /talents grant check in code, and the zones and protected objects that let admins
   in, kiln.gameplay and kiln.gameplay.protect; each names it, with the decision as one of its writes).
4. **Layout-dependent write**: a write through a struct offset or size (ItemInfo +4, DynamicAggro's size).

A service row (`kiln.<service>`) carries the highest class of what its table does: an available table lets every caller
in. The exception is a table member that checks its own row in code and refuses while that row is off: that row carries
the member's class and the table carries the rest, so rows that only read through the table rest on a read (kiln.types
is class 1, the reflection by name: its system switches and hooks need types.systems, class 3, and its event posts
types.events, class 4). A family carries the highest class of its rows.

## What a port can then prove (the owner's rule, 12-01)

On a build with no lab gate, a row is on once the automatic port proves its inputs:

| Class | On when |
|---|---|
| 1, 2 | every sigdb name resolves and the captures agree (L1), for hooks also byte-identical code (L2) |
| 3, 4 | every `writes[].via` and hooked symbol is byte-identical minus relocations, every layout and enum name it lists (`writes` or `inputs`) checks against the build's reflection, and no literal is left: `writes[].literals` and, in a write row, `inputs.literals` too (the values its writes or its choice of them rest on) |
| any | only a `checked` row: a `guess` row's class is not known (unknown means 3; kiln.markers.lab was a guessed read that spawns entities), so a port alone never turns it on; never a row with a `site` hook (no sigdb name to prove); off when an input is unresolved or half-ported, or a capability it needs is off; a hold in the record forces it off |

So `writes` must name every layout and enum a write depends on: a missing one is a write the port would let through
unproven. A `literals` entry blocks the automatic path until the value moves to sigdb or kiln.types. A read's
`inputs.literals` do not block it (the read reports wrong data on a build where the value moved).
Since 0.2.0-dev.32.15, engine-profile-backed writes name their `engineProfile` sections as data rather than pretending
those JSON values are compiled literals. They still require the new build's validated, exact-image runtime profile;
moving the data neither qualifies a new build nor enables an automatic port by itself.

## Snippets

A citation (`evidence`, `hooks[].at`, `writes[].at`, the first word of a literal) names code: `<file>#<name>`, where the
name is a function, a type, a member, a key of a JSON file, a macro or a heading (`native/services/items/dyes.cpp#guards`,
`managed/services/Kiln.Rules/AltarClasses.cs#AltarClasses.Capability`, `sigdb/symbols/server.d/hooks.json#hooks.typed`);
the path alone means the whole file. `tools/capdeps/scopes.py` says which names there are. Never a line: lines move with
every merge.

`anchors/<area>.json` (format `schema/capability-anchors.schema.json`) holds, for each citation, snippets of the code it was
written for: the beginning of a cited line, at least 20 characters, that no other line of the file has, or several whole
lines. Whitespace is collapsed. The manifest itself does not show them.

The check fails a citation when its file or its name is not there, or when a snippet is no longer inside what it names: the
cited code changed. Look whether the entry still holds, correct it if not, and then:

- `pipe fix capdeps` (or `capdeps.py --fix`) follows a renamed function, gives new citations their snippet and drops
  snippets no citation needs. You may also write a new citation as `<file>:<line>`: it becomes the name of the function
  around that line, a range the name of what holds most of it, or the whole file;
- `capdeps.py --accept '<file>#<name>'` says that the code changed and the entry still holds.

A branch that still has line citations gets the same names as every other branch, in one of two ways:

- it has few of its own: merge, resolve the manifests (its own citations may stay lines), leave the files in `anchors/` as the
  merge made them, and run `capdeps.py --fix` in that working tree. It finds each line by the snippets of both sides, which it
  reads from git, so it does not matter that the code moved. (`pipe fix` works on a copy without git: not for this.)
- it has many: before the merge `git checkout origin/main -- tools/capdeps`, `capdeps.py --fix`, commit, then merge. Only what
  both sides really changed is left as a conflict.

## Check

```sh
python3 -I tools/capdeps/capdeps.py                    # errors exit 1; warnings (rows with no entry) exit 0
python3 -I tools/capdeps/capdeps.py --fix              # after adding citations or renaming a cited function
python3 -I tools/capdeps/capdeps.py --caps-json <a lab's state/capabilities.json>   # rows a real run wrote
python3 -I -m unittest discover -s tools/capdeps -p 'test_*.py'
```
