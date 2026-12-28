# Cooking: the files a mod makes from each player's game

Some of what a mod adds is made from the game's own data: a model of yours is built on the game's model and material
types, a clip is retargeted onto the game's skeleton, a sound bank uses the game's sound types, an Impact program is a
clone of one of the game's programs. Those files are **cooked** on each machine from that machine's game, and never
shipped: a download carries the mod's sources and recipes, and each PC (and each dedicated server) makes the rest. This
page says how, for authors and for players. The tools themselves: [models.md](models.md), [animations.md](animations.md),
[sounds.md](sounds.md), [impact.md](impact.md).

## What a mod needs to be cooked

A mod has something to cook when it has a recipe (`<mod>/assets/cook.json`, `<mod>/impact/cook.json`, any
`<mod>/<folder>/cook.json`) or blocks whose looks or sounds name files (`blocks/*.json`). Everything a cook makes goes
into the mod's `assets/cooked` folder and nowhere else: the tools refuse a recipe whose `out` points elsewhere, a step
name that would lead out of it, and a link anywhere on the way. Outside it a cook writes only `assets/assets.json` (the
manifest, which the mod ships: the author's cook writes it, a player's cook finds it as shipped) and
`blocks/<name>.materials.json` (made from a glTF's materials, the same bytes everywhere). In the author's project it also
writes `assets/cook.json` when the blocks ask for one: the steps of sound blocks, and since 0.2.0-dev.33.28 the recipe of a
body or an animation no recipe cooks. Ship that file: a cook on a player's PC or a server does not add a creature's recipe
to a mod that came without one, and says so.

`assets/cooked` is not part of the mod: its identity (the hash the Library, a modpack and a server know it by,
[../launcher/contracts.md](../launcher/contracts.md) 5.11) leaves that folder out, so a mod cooked on a server and in a
player's game is the same mod. `kiln pack` leaves it out of the zip, the Library leaves it out of an import, a modpack
that carries it is refused, and a server sync copies a mod without it.

## What this PC cooked, and what it did not

A cook Kiln runs records what it wrote, in the game it read: `<game>/kiln/state/cook-receipts/*.json`, one receipt per mod
folder, recipe and tool, with the SHA-256 of every file it put into `assets/cooked`. kiln.assets compares every file of a
mod's `assets/cooked` it loads with the receipts of that game. What it does with a file no receipt lists (one that came
in an archive, from a modpack built by an older Kiln, copied by hand into `kiln/mods`, left in a Library entry by an
older Kiln, cooked before receipts existed, in a folder handed to `Assets.LoadManifest`) is the game's `kiln/kiln.json`
`"cooked"` setting (top level, or in its `"server"` / `"client"` section):

| `"cooked"` | A cooked file no receipt lists |
|---|---|
| `"warn"` (the default in 0.2.0-dev.27) | loads, and kiln.log says once per mod which files, that they were not cooked on this machine, how to cook them, and (in the log's words) that a later release will not load them |
| `"local"` | does not load; kiln.log says which and how to cook them. The default may change to `local` in a later release |
| `"any"` | loads; kiln.log says once at the start that the check is off (development servers) |

```
[W] assets: <mod folder>: 2 cooked files loaded that were not cooked on this machine (cooked/blade.bin, cooked/blade.blob). Cook the mod here: the launcher does it before the game starts; on a dedicated server run kiln cook <mod folder> --game <server folder>. A later release of Kiln will not load cooked files no cook of this game made (kiln.json "cooked": "local" does so now)
```

Whatever the setting, kiln.assets reads a file a manifest names only from the mod's own `assets` folder: a link or
junction at the `assets` folder itself or anywhere below it (say `assets/alias` pointing at another mod's
`assets/cooked`) makes that entry an error, and nothing is read through it, and so does a file that is a cooked file of
any mod of the load order under another name. The cooked folders of every enabled mod (with an `assets/assets.json` or not) are scanned whole for
that (no depth limit, no link followed); when one cannot be (a folder it cannot list, a file it cannot read, more than 200000 entries), kiln.log names
it, and a file a manifest names outside its own `assets/cooked` cannot be shown to be no such name: under `"local"` none
is loaded, under `"warn"` each is named.
Under Wine a link to a single file is a plain file to every query the game can make, so that last check (by the file's
identity) is what catches it; a link to a cooked file of a mod that is not loaded is read as the linking mod's own file.
The Library, Kiln's copies and a server sync never hold links (they are refused on import); only a folder placed by hand
can. The receipt store must be `kiln/state/cook-receipts` itself: one that is a link, or lies
under one, is not read. The launcher cooks every mod whose cooked files no receipt lists, so a player's game moves over
by itself.

**What the rule is for, and what it is not.** It keeps shipped, copied or altered cooked files (content that the mod's
identity does not cover, so nothing that brings the mod vouches for it) from loading as part of a mod: a cooked file is
game data made for one game build, and only a cook on this machine knows it was made from this machine's game. It is not
a barrier against code that already runs under the player's account: a Kiln mod is such code, and like any program of
that account it could write a receipt as well as any other file of the game. A file whose bytes a cook here did make (the
same mod cooked for another folder of this game) is this machine's and loads. What it does not cover: the indexes the
cook writes next to the binaries (`assets/cooked/audio.json`, read by Kiln.Audio and the quest packs) name GUIDs only and
are read as they are; the files they point at go through kiln.assets and its check.

`tools/deploy-server.sh --cooked local|warn|any` sets it on a lab; without the option the server's `kiln.json` keeps
what it says.

## Who cooks, and when

- **The launcher**, for a player: since 0.2.0-dev.33.29 it cooks in the background as soon as a mod is installed or
  switched on, and pauses while the game runs. Before the game starts (Play, on the desktop and on the Deck), it applies
  the active profile if it changed, then cooks what is still left: every enabled Kiln mod of that profile that needs it, in the folder the game loads it
  from (the Library entry, or Kiln's copy in the game). A mod needs a cook when it was never cooked for this game (it
  was installed or switched on), it was updated, the game was updated, its last cook failed, its manifest asks for a
  newer Kiln than the one that cooked it (0.2.0-dev.33.28: a mod that uses something new in the cook tools says so with
  `"kiln": ">=…"` in `dependencies`, and is cooked again once after the player's update; while the game's Kiln is
  older than that it is not cooked, and a notice says which Kiln it needs), or a file its last cook
  made is gone or changed (checked against its receipt). Each such mod is cooked from nothing: its `assets/cooked` is
  emptied first and every recipe runs, whatever the recipe's own up-to-date check says (that check reads the mod's files,
  not the game). A failed cook (a missing source, a cancel, a tool that fails) stops neither the other mods nor the start, and
  the mod keeps the files of its last cook, which the same cook puts back: one notice names the mod with the tools' own
  words. What the cook wrote into your own files (`assets/assets.json`, `assets/cook.json`, `blocks/*.materials.json`) is
  taken out again too. A file you saved, made or deleted while the cook ran stays as you left it, and the notice names it.
  When even putting back fails, the cooked files stay in `assets/.kiln-cooked-prev-<hex>/cooked`; the next cook makes that
  folder `assets/cooked` again if that is missing (without receipts), and a cook that ends well deletes every such
  folder. Nothing else is read from one: a mod that ships its own `.kiln-cooked-prev-*` gets at most a folder named
  `cooked` in its own `assets` folder, without receipts, as if it had shipped `assets/cooked`.
  A `.kiln` package is cooked the same way, but never inside the package: in the folder Kiln unpacks it into for the
  game's readers, `kiln/data/<id>/.kiln-content/<sha256 of the package>` (the profile's data folder when it has its
  own), unpacked first if it is not there yet. An updated package is a new folder, so it is cooked again; Kiln keeps
  that folder's `assets/cooked` at the next start. A package that ships its own `assets/cooked` is not cooked. A
  package's cook must not change the package's files: ship `assets/assets.json`, `assets/cook.json` and
  `blocks/*.materials.json` as your own cook writes them, or that cook fails with a notice and the folder is unpacked
  again (so is a package's folder whose earlier cooked files could not be put back after a failed cook).
  "Cook again" in a mod's menu (the Deck: Y on its row) cooks one mod whenever you want. Details:
  [../launcher/app.md](../launcher/app.md), "Cooking mods".
- **`kiln cook`**, for an author and a server operator: `kiln cook [mod folder] [--game DIR] [--check] [--force] [--no-cache]`
  cooks every recipe whose own check says it is needed, every recipe no receipt of that game lists yet (files
  cooked before receipts existed are cooked again once, so the game knows them), and every recipe cooked by another
  Kiln or cook-tool version. Without a game, as on a build server, only the recipe's own check decides, so the cooked
  files that came with the mod stay. `--force`: every recipe, after a game update; `--no-cache`: skip the local per-model
  cache (`KILN_MODEL_CACHE=0`). It records what it wrote in the game folder it read (`--game`, `$KILN_GAME`, else the installed client), if
  that folder has Kiln (`kiln/`). `kiln build` runs the same cook first. [cli.md](cli.md).
  The cook tools need Python 3.10 or newer, and every supported Python version cooks the same bytes on the same
  system. `--check` works without a zstd decoder, as do sound and animation steps
  that can run when no game is found. Cooking against an installed game requires a decoder. Use Python 3.14
  or newer, the `zstandard` package or the system's libzstd. Set `KILN_PYTHON` to the interpreter's path to
  have Kiln check it first.
- **A dedicated server (since 1.0)** checks recipes before plugins load. The server pack includes Python
  in `kiln/cooktools/python.zip`. Only a due cook needs Python. Kiln checks the archive's SHA-256 before
  unpacking a private copy for that start. The server cooks a working copy of each mod, checks receipts
  and publishes one mod at a time. If interrupted during replacement, Kiln restores that mod's old files
  on the next start. A finished mod stays current. For failures and hosts that block starting programs,
  see [dedicated servers](../dedicated-servers.md#mods-on-the-server).

  All settings in `kiln/config/cook.json` are optional. Set `"enabled": false` to disable automatic cooking.
  To use your own Python 3.10 or newer with zstd, set an absolute path in `KILN_PYTHON` or `"python"`.
  Kiln checks those first, then `kiln/python/`, an existing `kiln/cook/python.zip`, the shipped archive,
  a previously downloaded copy and system `PATH` outside the game and mod folders. Only `"download": true`
  allows a last attempt to fetch the pinned zip from python.org.

  By default the whole cook has no time limit. A tool silent for `quietTimeoutSeconds` (default 300) stops.
  A positive `timeoutSeconds` limits the whole run. Interrupted cooks retry on restart. The server shares
  cook slots with the launcher. `maxJobs` limits concurrent mods. Large animation recipes can use spare
  slots for additional Python processes within the same memory budget. A Windows job limits each mod's
  cook to 2 GiB by default where supported. Use `memoryLimitMb` to change this. Kiln also checks free memory.
  For local starts, the launcher or `kilnctl` checks the server's mods before starting the game.
  It can use compiled tools. The server skips work that is already current. If you have a server
  `cook.json` or Kiln needs to restore an interrupted cook, the 1.0 server handles the cook itself.
- **Manual cooking** is optional on 1.0. With the server stopped, run
  `kiln cook <server>/kiln/mods/<mod> --game <server>` with the SDK command above. For a package, use
  `<id>.kiln` in place of `<mod>`. Kiln puts the results in the server's unpacked copy and leaves the
  package unchanged. Add `--force` to retry after a fix. On 33.x, use the updated launcher or `kilnctl`
  or cook by hand after mod or game updates.

The cook tools run by hand (`python3 tools/modelcook/modelcook.py ...`) write no receipt: what they make is for a
development server with `"cooked": "any"`, or is cooked again through Kiln.

## Many models and clips

A mod with many model steps or many clips cooks them faster since 0.2.0-dev.33.28, and nothing about what is written
changes: the cooked files, `assets/assets.json`, the report and the error of a failing step are the same.

- **One mesh is made once.** Looks of one mesh (the same glTF files, `"skeleton"`, `"attach"`, `"shapedInPose"`, `"base"`, `"bounds"`,
  `"pixelSizes"`, `"globalScale"` and physics) read, bind and build it once. A further coat takes a small fraction of
  the first. Looks that make different parts transparent (a block of `"kind": "transparent"`) have a mesh each.
- **Unchanged models are kept in a local cache across cooks.** When one model or clip of a mod changes, models whose
  source files, materials, options, skeleton, tool version, Kiln version, platform and game layouts still match are
  copied from the cache instead of cooked again, with the same bytes as a full cook. The cache lives outside the mod
  folder (`%LOCALAPPDATA%\Kiln\model-cache` on Windows, `~/.cache/kiln/model-cache` on Linux, or under
  `KILN_DATA_DIR` / `KILN_OUT`), prints `modelcook: N of M model(s) from cache` when hits are reused, and prunes its
  oldest entries automatically above 1024 MiB (`KILN_MODEL_CACHE_MB`). Pass `--no-cache` to `kiln cook` or
  `modelcook.py`, or set `KILN_MODEL_CACHE=0`, to turn it off (`KILN_MODEL_CACHE=<dir>` picks another folder).
- **Kiln makes rigid and skinned meshes in batches.** The launcher or `kiln` reads the vertex data, binds the
  skin, builds missing normals and tangents, packs the mesh and checks it against the source. Since 0.2.0-dev.33.42 this includes
  models with bone chains, their own or a bone set's, and models with blend shapes. Since 1.0 it includes
  models with `"shapedInPose"` too. If a
  batch fails or takes more than two minutes, the log says so in one line and Python repeats the work. There is no
  extra program to install. A dedicated server still uses Python.
- **Python makes the whole model** when it has cloth, a transparent surface, more than four bones per vertex
  (`JOINTS_1`), sparse accessors other than those of blend shapes, more than 1,000,000 vertices in all its levels, or
  more than 4,000,000 when each blend shape counts its vertices again.
  That takes many times as long, so keep cloth in a small model of its own, and export with at most four bones per
  vertex.
- **Different meshes are made side by side.** Every cook running for this user (parallel mod cooks,
  model helpers, and the compiled clip helper) draws from one shared budget of places (`kiln-cook-slots<uid>` on Unix,
  `kiln-cook-slots` on Windows): half the machine's threads in the background at lowest priority (capped at two places
  when another game keeps the machine more than half busy), expanding to all threads but one at normal priority while
  Play waits. Kiln checks free memory before adding workers and returns their places after each batch.
  In a container its own limits count. When running on its own, Python can also share the work among helper
  processes. It takes over from a missing helper or one that stops answering for four minutes.
- **Kiln checks sounds in batches.** Each batch holds at most one decoded sound per worker. Streamed tracks wait
  in a temporary file until the output paths have passed their checks. If the compiled check fails, the cook logs
  the fallback and verifies the remaining sounds in Python.
- **A clip reads its own animation only.** An animation of a glTF file is decoded when a clip is cooked from it, so a
  file with a hundred animations is not decoded a hundred times. A broken animation that no clip uses is not noticed.
- **Clips are made side by side.** Plain linear clips from `.glb` files are cooked by `kiln` or the launcher itself across
  worker threads drawn from the same shared places (half the threads in the background, at most two when another game
  runs, all threads but one at normal priority during Play, or `KILN_COOK_JOBS`; `1` runs sequentially in Python); other
  clips (cubic or step curves, root motion, `.gltf`) and cooks run without the compiled helper fall back to Python with
  the same bytes. A clip with `"from"` is made after the clip it comes from, by the cook itself.

`modelcook.py recipe` and `modelcook.py looks` take `--jobs N` to say the number (`1`: one after the other). For a cook
that `kiln cook` or the launcher starts, and for `animcook.py`, the environment variable `KILN_COOK_JOBS` says it:

```sh
KILN_COOK_JOBS=1 kiln cook my-mod
python3 tools/modelcook/modelcook.py recipe my-mod/assets/cook.json --jobs 4
```

While it works, a cook with several models or clips prints a line before each: `modelcook: model 41 of 228`,
`animcook: clip 120 of 449`.

## For authors

- Ship the recipe, the sources and the manifest the cook writes (`assets/assets.json`, with `--update-manifest`, which
  `kiln build` and `kiln cook` pass). Never ship `assets/cooked`: `kiln pack` leaves it out.
- **Client-only assets on dedicated servers (since 1.0):** `model` (non-body), `worn`, `region`, `boneSet`, `boneClip`,
  `icon`, `texture`, `sound`, and `cue` entries are skipped on dedicated servers without refusing the mod (`kiln.assets`
  skips `RenderModel`, `RenderMaterialResource`, `RenderTextureResource`, `UiTextureResource`, `SoundResource`,
  `SoundContainerResource`, and blobs used only by them). Non-48 kHz WAV, FLAC, OGG, and MP3 sources cook cleanly on
  servers without `kiln-soundcook.exe` (skipping client-only `.sound.bin`/`.qoa`/`.cue.bin` while still writing
  `audio.json` and any `voiceover` `.vo.bin`, with WAV/FLAC/OGG duration probed for narration). Pure mod-authored
  binaries that contain no game data can be placed outside `assets/cooked/` (for example `assets/prebuilt/`) and listed
  in `assets/assets.json` (which works under `"cooked": "local"` too).
- A file of your own for the same resource goes after the cook's entry in `assets/assets.json`: the later entry wins, the
  cook keeps that order, and `kiln lint` names the second entry (KL309). You can also list a cooked file under a
  second id beside the cook's own entry: later cooks leave that entry alone.
- Test with your client: `kiln build` cooks against your installed game and records the cook there; `kiln deploy` to
  your game's `kiln/mods` copies files your cook made, which are this machine's. Deploying to a server copies files
  cooked from your client: the server warns about them (`"warn"`) or does not load them (`"local"`), and `kiln deploy`
  says so, until the server cooks the mod or you run `kiln cook <deployed folder> --game <server>`.
- **A common mistake: a recipe that only cooks on your PC.** A step names a source file (`"gltf": "local/heavy.gltf"`,
  a texture, a sound) that is on your machine but not in what you ship: it lies outside the mod folder, in a folder your
  pack leaves out, or it was never built from your art files. Your own cook finds it, so the mod looks finished. On
  every other PC the launcher's cook fails when the player presses Play; the other steps may still run first, so it can
  take a minute or more, and it is tried again at each Play until it ends well. The game starts all the same, without
  the models or clips of the failed steps. The tool's message names the file (`FileNotFoundError: ... assets/local/heavy.gltf`);
  when a recipe mixes model and animation steps, look for the first error in the cook's lines, not the last line.
  Keep every file a recipe names inside the mod (`assets/src/...`), and before a release cook from the zip alone:
  unpack what `kiln pack` made into an empty folder and run `kiln cook <that folder> --game <your game folder>`. A
  recipe is complete only when that ends well.
- A cook that fails in a player's launcher shows the tools' last lines to the player: make your recipe's errors say what
  is missing (a game GUID a game update removed, a glTF the cook refuses).

## For players

You do not run anything: the launcher cooks when you install a mod and finishes before the game starts, and cooks once more what an older Kiln cooked
(it has no receipt). On Linux it needs `python3` (3.10 or newer) with a
zstd decoder (Python 3.14 has one; else the system's libzstd, which nearly every distribution has, or the `zstandard`
package); the notice says what to install when one is missing. On Windows the launcher brings its own Python. A mod that
could not be cooked still loads, without its models, animations or sounds of its own.
