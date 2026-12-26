# The game-data snapshot for OnBoot

`Mod.OnBoot` runs before the game has loaded anything, so the game's items, templates, skill nodes, materials and other
resources are not in memory yet. What `boot.GameData.Read(...)` answers comes from a **snapshot**: a copy of those records, made from
the game's own files before the start, once per game build. This page is about the snapshot: who makes it, where it
lies, what it costs, and what a mod sees when it is not there.

Since 0.2.0-dev.33.34 a start **without** a snapshot reads the game's own files instead
([below](#without-a-snapshot-the-games-own-files)), so a server where nobody can run a tool needs nothing made for it.
On an older Kiln the snapshot is the only source.

## Who makes it

| Who | When | What you see |
|---|---|---|
| The Kiln launcher | at Play (and Launch in a server's modpack offer), right after the cook, and before a single start with another profile ("play once", which cooks nothing), when an enabled Kiln mod of the start has `"boot": true` or `"required"` in its kiln.mod.json | a progress line ("Game data for OnBoot mods (about 300 MB, once per game build): …"); while it builds one, the start's own bar shows the step "Making the game data for OnBoot mods (once per game update)" with the tool's line (none when the snapshot is there); a notice in one line only when something went wrong. Without such a mod: "no mod needs the boot snapshot", and nothing runs |
| `kiln boot-snapshot --game <dir> [--force] [--json]` | by hand, whatever the mods say: a server you start yourself, or to make it again | progress on stderr, then one line (or the JSON result) |
| `tools/deploy-server.sh` | at each deploy into a server folder, when an enabled Kiln mod in its profile or allowed drop-in folders has `"boot": true` or `"required"` (`KILN_NO_BOOT_SNAPSHOT=1` skips the step) | the tool's lines; "no mod needs the boot snapshot" without such a mod; a warning when it was not made |

All three run the same tool (`tools/bootsnap/bootsnap.py`, carried by the launcher and by `kiln`) with Kiln's Python:
the launcher's own on Windows (python.org's embeddable 3.14, in the launcher's folder), the system's `python3` on Linux
(3.10 or newer; one older than 3.14 needs the system's zstd library or the `zstandard` package), and for `kiln.exe` on
Windows `KILN_PYTHON`, a `python\python.exe` beside it, or `python` on `PATH`.

**The producer does not refuse a start.** If Python or the tool is missing, if the tool refuses or fails, or if it takes
longer than 10 minutes (the launcher stops it then), the launcher continues without a snapshot and says so in one line.
An OnBoot mod must still handle unavailable game data: an exception in its callback is subject to the boot phase's
startup failure policy.

The main Play action runs this step for the active profile, after refreshing that profile and cooking it; Launch in a
server's modpack offer does the same for the modpack's profile its install made active. A single start with another
profile ("play once", launch mode `once`) cooks nothing, but runs the same step for the mods of that start before the
start writes its profile file (`kiln_manage::boot_snapshot::boot_mods_once`: the profile's enabled Kiln mods, and the
Kiln drop-ins when that profile loads them). Launching through Steam does not run the producer: it uses a snapshot
already made, else the game's own files.

### By hand, for a server you can only upload to

A server with 0.2.0-dev.33.34 or newer needs none of this. For an older one, or to spare it the reading at each start:

1. On your PC, have the dedicated server installed in the **same game build** as the rented one (Steam: Enshrouded Dedicated
   Server). It needs no Kiln.
2. Have `kiln` (a release's `sdk/` folder) and a Python for it. On Windows the easiest is python.org's embeddable 3.14 zip,
   unzipped into a folder `python\` beside `kiln.exe`; or set `KILN_PYTHON` to a `python.exe`. Without either it takes the
   `python` on `PATH`, which can be the Microsoft Store's.
3. `kiln boot-snapshot --game "<your PC's server folder>"`. The last line names the folder it made: 11 files, about 300 MB.
4. Upload that folder, with its name, into the host's `kiln/data/boot-gamedata/`, `index.json` last.
5. Start the server: `kiln.log` says `boot: game-data snapshot <key> found`. After a game update the steps are due again.

## What it costs

**Only a game or server with an OnBoot mod pays it**: the launcher and the deploy step make the snapshot only when an
enabled Kiln mod has `"boot": true` (or `"required"`); a dedicated server does not count client-only mods. Mods of other
loaders (EML, SET, ShroudForge, Flame, ...) never need it. When no mod needs it, a snapshot already there is left as it
is (a later start with an OnBoot mod reuses it).

- **The first start after a game update**: half a minute to a minute (32 to 44 s measured on a busy PC, the client's
  and a dedicated server's data alike). A later start hashes the exe, reads the 64 KiB archive header, and verifies
  checksums of all ten snapshot files (about 300 MB of reads). Reuse time depends on storage speed; the earlier
  sub-second measurements predate checksum verification. A damaged snapshot is rebuilt. Older snapshots without
  producer checksums are rebuilt once, while the reader's format remains 1.
- **Disk**: about **300 MB** in the game folder (game build 1287369: 292 MB for the dedicated server, templates 158 MB,
  resources 80 MB, items 48 MB; about 335 MB for the client, whose resources are 117 MB). One
  snapshot is kept: the one of the current game build. An older one is deleted only after the new one is written and
  reads back.
- It is written into the game folder you play (or serve) from; a client and a dedicated server each have their own.

## Where it lies

`<game folder>/kiln/data/boot-gamedata/<key>/`, where `<key>` names the game build: the first 32 hex digits of the
SHA-256 of the game exe's SHA-256 and the version string of the game's `.kfc`. kiln.boot computes the same key at boot
and opens only that folder. The key hashes the exe's 64 lower-case SHA-256 hex characters, one newline, then the archive
version bytes, and keeps the first 32 lower-case hex characters. The files (`index.json` written last, alongside one
index and one data file per kind) follow
the snapshot contract, format 1, which Kiln's boot service reads; a folder without a readable `index.json` is not a
snapshot.

The producer refuses symlinks and Windows junctions in the output tree below the selected game folder. Its `--root`
option must name that same output directory. A concurrent producer refuses immediately; a later start can retry.

## What it holds

Each value is the same camelCase JSON object kiln.content's live game-data reader gives for that record after the world
has loaded (member names as the game's reflection has them, GUIDs as text, enums and flags by name):

| Query | Entries |
|---|---|
| `item:<debugName>` | every `keen::ItemInfo` (`item:Material_T1_Wood_Logs`) |
| `template:<name>` | every template, by its name (or its GUID when it has none) |
| `skill:0x<8 hex>` | the nodes of the game's skill tree, by id (`skill:0x8efcc472`) |
| `material:<name>` | the rows of the game's building and terrain material table, named as the `GameMaterials` catalog names them (`material:StoneRough`, `Cell<id>` for a row no item places) |
| `names:resources/<qualified type name>` | every resource of the archive, of every type: its GUID, part and name (`names:resources/keen::SceneResource`) |
| `resource:<GUID>/<type>/<part>` | the value of a resource of any type, the type as its 8 hex hash or its qualified name, except the bulk asset types below |

### Every resource

Since kiln-bootsnap 2 the snapshot also lists **every resource** of the game's archive (`resources.index.json`), by
qualified type name: every type in the archive can be listed, 85 types and 43,958 resources on the dedicated server of
game build 1287369, 146 types and 91,909 resources on its client. A resource has a name when its type's root has a
`debugName` or `name` string: on the server `TemplateResource`, `ItemInfo`, `SequenceResource`, `Perk`, `MidiResource`
and `VoxelBlueprintConfig`; the client adds `SoundResource`, `RenderModel`, `UiTextureResource`,
`RenderMaterialResource`, `RenderTextureResource`, `GpcResource` and `SoundReverbPresetResource`. Every other resource is
listed by its GUID.

`resources.data` holds the value of every resource that is not an item or template already stored in its kind, so
`resource:` reads a `SceneResource`, the `BalancingTable` or the `RecipeRegistryResource` in `OnBoot`. Not stored:

- **bulk asset types**, listed with their names but without values (one `skipped` line per type):
  `keen::JointAnimation`, `keen::RootMotionAnimation`, `keen::SceneEntityChunkResource`, `keen::RenderModel`,
  `keen::RenderModelChunkModelResource`, `keen::VfxResource`. Storing them would cost about 960 MB and 7 minutes on the client
  per game build (JointAnimation alone 600 MB and almost 6 minutes);
- **values over 4 MiB**: on build 1287369 `GameKnowledgeResource`, `GameKnowledgeQueryResourceDb`,
  `SceneRandomLootResource` and, on the client, `MaterialFeedbackCollectionResource`.

A `resource:` read of either answers unavailable. A resource value may hold up to 1,000,000 JSON nodes (the four
kinds: 100,000).

What the list costs, measured on game build 1287369 (a busy PC, load average about 30):

| | dedicated server | client |
|---|---|---|
| `resources.index.json` | 3.2 MB, 43,958 entries | 7.2 MB, 91,909 entries |
| `resources.data` | 80 MB | 117 MB |
| added time to make the snapshot | 24 s | 31 s |
| listing alone (names, without values) | 0.2 s | 0.7 s |

The names of items and templates are those their kinds read; only the other named types' strings are read again (two
small reads each). A snapshot made before kiln-bootsnap 2 has no list: it is made again once at the next start through
the launcher. Until then every other key reads as before and `names:resources/...` answers unavailable with what to
run.

It is **the game's data as it shipped**, read from the game's own archive: when EML (or another loader keeping EML's
backups) has patched the archive, the snapshot is made from the backup pair it kept (`.kfc.bak`,
`.kfc_resources.bak`). A record an EML mod patches therefore reads as the game's own in `OnBoot`, and as the patched one
after world load.

### Limits

- **40 template names occur twice** in the game's archive (game build 1287369). The snapshot keeps the first in the
  archive's order and lists the others under `skipped` in `index.json`. A mod that reads one of those names in
  `OnBoot` may get another template than the live registry gives after world load.
- **Materials** have no live reader to compare with: their rows are checked against the `GameMaterials` catalog rule.
- **Impact configuration names** (the keys under an `impactValues`-like member) come from the game's own impact
  programs. A config only a mod's program names reads as its `0x…` id in the snapshot.
- **An optional or variant member holding a single number** reads as `null`, as the live reader shows it.
- **A value larger than 4 MiB** is not stored (a `skipped` line says so).
- **Decoder budgets** also refuse oversized or malformed inputs before large allocations: 256 MiB executable/image,
  16 MiB archive directory or resource blob, 8 MiB decompressed chunk, 100,000 entries per kind and 100,000 JSON nodes
  per value (1,000,000 for a value in `resources.data`, 250,000 resources in the list). Each kind's data is limited to
  1 GiB and each index to 32 MiB. A value exceeding its walk/byte budget is
  skipped with a reason; an archive exceeding its input budgets is refused. These bounds can require an update to
  the producer after a game format change.
- **A kind the game's archive cannot give** (a type the reflection lacks after a game update) is written empty: every
  read of that kind finds nothing. The launcher, `kiln boot-snapshot` and the deploy step each name such a kind in a
  warning.

## Without a snapshot: the game's own files

Since 0.2.0-dev.33.34. When there is no snapshot of the running game build (a rented server, where nobody can run
`kiln boot-snapshot`; a start from Steam before the launcher made one; a tool that failed), or the one there does not
match its checksums, kiln.boot reads what a mod asks for straight from the game's files: the executable's type
reflection and the game's archive (the `.kfc.bak` pair where a loader patched the files). Nothing is written, nothing is
prepared at start, and nothing is read until a mod asks; the start waits for the reads, as it waits for all of `OnBoot`.
A player's game does the same as a server. Seen on a real Windows server on 2026-12-25 (the same definitions and the same
boot content with and without the snapshot), not yet in a player's game.

- **The answers are the snapshot's**: the same names, values, enum and flag names and lists, in the same order. Compared
  with what Kiln's own snapshot reader answers, on one build of the dedicated server (every item, template, skill node and
  material, every name list and 25 resources of each resource type: 18,651 answers) and on one of the game (a sample over
  all 146 resource types: 4,843 answers): no difference.
- **kiln.log** says once what was read, at the first query ("boot: reading the game's data from its own files: the
  installed files (opened in 100 ms)"), and once at the end of `OnBoot` how many reads were answered and how long they
  took. Reads that go on for ten seconds are said while they last ("OnBoot's reads of the game's data took 10 s so far").
  When the files cannot be read it says why once, every read answers unavailable, and a mod does what it does then. Single
  reads that answer unavailable have a line each, 20 at most for one mod; the rest are counted.
- **Files that do not belong together are refused**, not guessed at: an archive in which a resource type has another
  layout than in the executable (a server that is half updated), a resource file shorter than its index says (a copy or an
  update that is not finished), and files another program changes while they are read. An archive of another build whose
  layouts are all the executable's is read: the answers are that archive's values.
- **A `.kfc.bak` counts** when it is of the installed build and is the original of the installed files. One that was made
  from the installed files with changes in it (another loader's backup, taken too late) is left alone, and the installed
  files are read.
- **It needs kiln-eml.dll**, one of Kiln's plugins: with `"plugins"` off in kiln.json, or the file missing, there is
  nothing to read the files with.
- **One difference**: a `names:` list also holds a record that cannot be decoded (the snapshot leaves such a record out
  and lists it under `skipped`). The compared build had none.

What it costs, measured on the server build above (reader built for Linux, on a busy shared machine, held to 2 processor
cores; time in the reader, a mod's own work not counted):

| | time | process memory at its highest | read from the archive |
|---|---|---|---|
| opening | 0.15 s | 59 MiB | |
| one read of each kind, a list and a resource (6 reads) | 0.3 s | 114 MiB | 14 MiB |
| one mod that reads until its 16 MiB are used up (1,188 reads of all kinds) | 0.7 s | 136 MiB | 23 MiB |
| all 18,651 reads of the comparison, more than one mod may read | 5.4 s | 208 MiB | 76 MiB |

On the game's larger archive the sample of 4,843 reads took 268 MiB at its highest. The reader holds at most 160 MiB of
the game's data, however much is asked for. From a slow disk add the time to read the executable and the archive's index
(about 27 MB on the server, 45 MB in the game) and the archive column. The memory is let go when `OnBoot` is over. The
first `names:templates/<component>` reads every template (about 25 ms) and keeps the lists of all components;
`names:resources/<type>` reads that type's resources (about 0.1 s for the large ones).

## When there is no game data

The capability row `mods.boot.game_data` is **unavailable** when there is neither a usable snapshot nor a way to read the
game's files (on a Kiln older than 0.2.0-dev.33.34: whenever there is no snapshot). Then `OnBoot` still runs, the row's
reason says "no game-data snapshot for this game build: start through the Kiln launcher, or run
`kiln boot-snapshot --game <dir>`" with what failed, and `boot.GameData.Read(...)` throws
`KilnUnavailableException("mods.boot.game_data")`.

A mod that can do without the game's data checks the row first (`Capabilities.Is("mods.boot.game_data")`;
`Capabilities.Get(...)` gives the reason) and keeps its own defaults. The row is available before any file is read, so a
mod also handles a `Read` that answers unavailable.

## The command

```
kiln boot-snapshot --game "C:\Program Files (x86)\Steam\steamapps\common\EnshroudedServer"
kiln boot-snapshot --game ~/srv/enshrouded --force --json
```

Exit 0 when a snapshot of this game build is in place (made now, or current), also when a kind is empty (a warning
names it); 1 when there is none (the reason is printed). `--json` prints the result: `{status, key, path, counts,
emptyKinds, skipped, archive, bytes, seconds, reason}`, `status` one of `made`, `reused`, `refused`, `failed`,
`unavailable` (the launcher and the deploy step also give `skipped`: no mod needs it).

From a Kiln checkout the tool also runs by itself: `python3 -I tools/bootsnap/bootsnap.py make --game <dir>` (and
`show --game <dir> item:<name> …` prints entries of the snapshot there).
