---
name: kiln-modding
description: Use for every Kiln task for Enshrouded, including questions, planning, writing, reviewing, building, testing, debugging, installing and publishing mods. Covers Kiln.Sdk and the MDK, C# mod APIs and capabilities, kiln.mod.json, JSON blocks, data packs, assets, game-data registries, loot odds, skills, world rules, items, weapons, recipes, spells, creatures, pets, taming, mounts, NPC speech and dialogue, quests, UI, settings, commands, sounds, effects, the kiln CLI and MCP server, launcher and dedicated server setup, hot reload, lint, mod-load errors, client and server hooks, native C++ plugins, and porting EMF, ShroudForge or EML mods to Kiln or running them beside it.
---

# Kiln modding

Kiln is a mod framework and launcher for Enshrouded. Kiln loads C# mods (.NET 10), native plugins and data packs
on the server, in the game client or on both sides. This guide covers the public mod API and tools.

Enshrouded is a trademark of Keen Games GmbH. Kiln is unofficial.

## Before you start

1. Open the page for your task from the table below before writing code. [references/docs-map.md](references/docs-map.md)
   answers everything the table doesn't.
2. [references/versions.md](references/versions.md) has the current build, its mod API and MDK, and what each build added.
   A mark like **dev.33.23+** means that runtime and its MDK or newer (check `Game.KilnVersion` for the build
   and `Mods.RuntimeApiVersion` for the mod API).
3. **Declare the mod API you use.** A mod calling an API newer than 0.2 states the mod API that added the newest member
   (`"apiVersion": "1.0"` for everything of Kiln 1.0); a bare `"0.2"` loads on an older Kiln and fails at the first call. Kiln.Sdk writes its own
   `KilnApiVersion`. Set it in a hand-written kiln.mod.json too. A bare version accepts that API and later ones
   with the same major version. Check the range with `kiln_versions`.
4. **Decide the side and what players need**:
   - `side`: `server` (default), `client`, or `both`;
   - `clients`: `none` (vanilla players can join), `kiln` (players need Kiln; the server sends definitions), or `mod`
     (players need this mod, from a server modpack). An explicit `kiln` or `mod` excludes vanilla clients
     unless the server has `modSync: off`. For a client-only mod that every player needs, state `"clients": "mod"`.

   A dedicated server has no screen, sound or keys: UI, HUD, keys and camera run in the player's game, so such a mod is
   `client` or `both`.
5. **No API for it? Don't work around it**: see [the last section](#when-something-isnt-documented).

## Which guide for what you make

For service names, threads and error handling, start with [the API contract](references/api-contract.md).
[The API guide](references/api.md) lists the other services.

| You make or change | Read |
|---|---|
| a new project, the kiln.mod.json manifest | [setup.md](references/setup.md), [manifest.md](references/manifest.md) |
| a new item, weapon, armor, spell, block, prop, loot table; a weapon with its own model | [blocks.md](references/blocks.md) |
| the game's own items, recipes, loot, drops or creatures (data packs) | [data-packs.md](references/data-packs.md), [api-registry.md](references/api-registry.md) |
| game data by stable names: creatures, perks, skills, buffs, world rules, difficulty, loot odds, edits that follow a setting (dev.31+) | [api-registry.md](references/api-registry.md) |
| a buff of your own, also one that is saved with the character | [data-packs.md](references/data-packs.md#a-buff-of-your-own-that-is-saved-dev3339), [api-content.md](references/api-content.md) |
| effects, abilities, animations, game data from code | [api-content.md](references/api-content.md) |
| events, a settings page (configs), server commands, chat, players | [api-events.md](references/api-events.md) |
| inventory, equipment slots, linked chests, crafting and altar costs, per-item data | [api-items.md](references/api-items.md) |
| a price paid exactly once, with a receipt (dev.32+) | [api-items.md](references/api-items.md#exact-costs-and-receipts-dev32) |
| gear numbers, rarity, upgrades, gear rules | [api-gear.md](references/api-gear.md) |
| spawning, time, combat, Creative effects, block queries, building, revive, health, ground height | [api-world.md](references/api-world.md), [New in dev.33](references/api-world.md#new-in-dev33) |
| damage and attack speed | [api-world.md](references/api-world.md#damage-and-attack-speed-dev3130-dev329) |
| a pet that follows, fights, is downed and revived (dev.32+) | [api-pets.md](references/api-pets.md) |
| taming a creature: steps, costs, refunds (dev.32+) | [api-taming.md](references/api-taming.md) |
| riding a creature, a mount (dev.33.21+) | [api-world.md](references/api-world.md#ride-a-creature-dev3321) |
| what a friendly NPC says: bubbles, greetings, talk pages | [api-npcs.md](references/api-npcs.md) |
| quests, dialogue, talents, the skill tree, sounds and music | [quests-talents-sounds.md](references/quests-talents-sounds.md) |
| windows, lists, HUD bars, damage numbers, backpack scroll, keys and menu sections | [api-ui.md](references/api-ui.md), [mod windows](references/api-ui.md#mod-windows-in-the-games-look-and-uikit-dev322-uikit-dev329) |
| looks: transmog, hidden slots, outfits, glider looks | [api-ui.md](references/api-ui.md#visual-overrides-and-transmog-kilnvisuals-dev3230) |
| the player's character: looks, body parts, hairstyles, bones | `docs/kiln/modding/cosmetics.md`, `player-body.md` |
| visual effects | [vfx.md](references/vfx.md) |
| messages between server and players, player input, Steam messages | [api-network.md](references/api-network.md) |
| world edits, building tools, terrain overlays | [api-world.md](references/api-world.md#world-edits), [terrain](references/api-world.md#terrain-overlays-and-the-baked-tiles-dev32-tooling) |
| data the game reads once at start (Flame Altars, XP per level) | [boot.md](references/boot.md) |
| heavy work off the tick thread; ECS programs | [tasks.md](references/tasks.md), [world-programs.md](references/world-programs.md) |
| shared functions, native plugins, hooks, EMF, EML and other mod loaders | [api-hooks.md](references/api-hooks.md) |
| summon ownership, hit cause, gem damage | [api-world.md](references/api-world.md#summon-ownership-hit-cause-and-unheld-combat-events-dev3230), [gameplay.md](references/gameplay.md) |
| tests, packing, publishing, the `kiln` command | [testing.md](references/testing.md), [devkit.md](references/devkit.md) |

## Kiln MCP server

Kiln has an MCP server with tools for this work: `kiln_api` (a type or member's signature, the mod API that added it, its
capability rows), `kiln_search`, `kiln_examples`, `kiln_schema` and `kiln_validate` (kiln.mod.json, blocks, data packs),
`kiln_api_list` (a service's types or a type's members), `kiln_capabilities`, `kiln_versions` (what an `apiVersion` or `kiln`
range accepts), `kiln_release_notes`, `kiln_known_issues`, `kiln_explain_log`, `kiln_request_api` (drafts a request, posts
nothing). Locally it also runs the `kiln` commands (`kiln_new`, `kiln_build`, `kiln_deploy`, ...).
When it is connected, prefer it to grepping these references: its answers come from the release's data with links.

- Claude Code: `claude mcp add --transport http kiln https://frostdev.io/kiln/mcp` (hosted, knowledge tools), or
  `claude mcp add kiln -- kiln mcp` (local, every tool; `kiln` from the SDK on PATH).
- Codex, Cursor and other clients: the URL `https://frostdev.io/kiln/mcp` (Streamable HTTP) or the command `kiln mcp` (stdio).

The tools and their arguments: [references/mcp.md](references/mcp.md).

## Workflow

1. **Scaffold**: `kiln new <template> <Name> --server <server>` (`kiln new --list`; or `dotnet new kiln-mod`). Never by
   hand. [references/setup.md](references/setup.md).
2. **Write**: data before code, and building blocks first (`kiln new spell`, `Blocks.Define`, `blocks/*.json`): no GUIDs,
   no base items. After the mod runs, `kiln blocks show <name>` reads what the server made from a block.
3. **Check each API**: `grep -rn "BlockAt" references/api-index/`, then open that assembly's file
   ([INDEX](references/api-index/INDEX.md)). The file name is the `KilnServices` entry (`Items.md` needs `Items`); a split
   file (`Blocks.md`) is a map of its parts. Each line has the signature, the mod API that added it and a summary.
   Experimental APIs are left out of the index: read their guide. Never write a signature, an enum value or a result
   property from memory.
4. **Check names**: `kiln catalog search`. Never guess game ids or field paths.
5. **Build and deploy** to a local test server: `kiln build` (it cooks a stale recipe first, which writes receipts into the
   game folder; `--no-cook` skips that for a code-only change), `kiln deploy`, then `kiln run`.
6. **Check the log**: `kiln logs --mod <id>` for `mod <id> <version> loaded in … ms`, or the reason it didn't load.
7. **Reload** ordinary code changes with `kiln deploy --reload`. Restart for native mods and changes to boot content.
8. **Test** with `[KilnTest]` methods: `kiln test`; offline with `dotnet test` (`Kiln.TestKit`); `[ClientCheck]` for what a
   player must see. [references/testing.md](references/testing.md).
9. **Package**: a `mod-icon.png` (256 x 256 sRGB PNG, transparent) at the mod root, then `kiln pack`. `kiln publish` makes
   a GitHub release in steps you confirm; `updates` in the manifest gives players update notices
   ([references/devkit.md](references/devkit.md)).

Use `--json` with `kiln build`, `kiln lint` and `kiln pack` for one JSON document. Exit 0 means success, 1 failure and
2 a usage error. The `kiln mcp` server uses its own protocol.

Never deploy to a server players are using. Use a separate local test server; putting the finished mod on a real server is
its owner's step (`docs/kiln/dedicated-servers.md`).

## Rules that matter

**Threads**
- `OnLoad`, `OnUnload` and ordinary server event handlers run on the tick thread, and their `await` continuations return
  there. Touch game state only there; from other threads use `Context.Scheduler.Post(...)` or
  `await Context.Scheduler.NextTick()`. Never block it (`.Result`, `.Wait()`, `Thread.Sleep`); commands run there too.
  Heavy work goes into a Kiln task (`Context.Tasks.Run`) that hands results back in small pieces and watches
  `Cancellation`.
- `ECS`/system hooks and `Combat.OnDamageCalculated` run on the game's worker threads: keep them short, block nothing, post
  tick work. `OnDamageCalculated` never runs on a joined client.
- In the player's game, use `Client.Tick` or `Client.Post` for main-thread work. Draw callbacks run every frame on the
  render thread. Keep them short and draw only.

**Load and unload**
- Register in `OnLoad`, work later: on a client `OnLoad` can run in the main menu. Do world work from `ServerStartedEvent`
  or `Client.Tick`. A client can register events and Impact natives in `OnLoad` even in the menu. Kiln installs their
  links before mod code at the first hosted step. No scheduler workaround is needed. Use `OnBoot` for startup data.
  `Abilities.Programs.Register` on a client goes in
  `ServerStartingEvent`, or ship programs as assets.
- Don't keep callbacks or handles from an old load. Release your own threads, timers, sockets, files and static references.
- Make content changes in `Content.OnReady(...)`. Ordinary content layers come off at unload. Boot changes last until restart.

**Don't damage a world or a character**
- GUIDs (items, recipes, clones, perks, buffs, tree nodes, NPCs) and ids (quests, steps, talents) never change after
  release: saves keep them. For native quests and dialogue, names and option order feed the ids too.
- Placed things of a mod that is missing at a start (removed, switched off, failed to load, a refused block) stay in the
  world as plain ones with what is in them, and are the mod's again when it is back (since 1.0.0; an older Kiln, or the
  game without Kiln, drops them at the next save). Back up the world and test removal and renames on a copy.
- Buff grants end on disconnect. Check for [saved effects](references/api-content.md) before granting them again.
  `Combat.SetInvulnerable` ends when the player leaves (since 1.0.0; before, end it at `Players.Left` yourself).
- Item `EntityData` lasts only for the session. Use `InstanceData` for saved per-item values and `Affixes` for bonuses.
  Move gear with `Items.Move`, never take + give. Change one item's rarity, level or power with `Items.SetRarity` /
  `SetLevel` / `SetPower`, never `Fields["rarity"]` on a clone or raw component writes.

**Game data and APIs**
- Use a registry field where there is one (`items.maxStack`, `lootRules.rarityWeights.legendary`): a data pack's `registry`
  section or `Mod.OnRegistry` (normal API since 1.0.0). Game paths (`Content.Items.Get(x).Set(...)`, resource patches) are
  the fallback. Check game paths and native hooks on each game build. Read inputs on the tick before asking for
  `Registries.Reauthor()`, since the pass can run on a worker. Check its result. Never ask from inside `OnRegistry`.
  Both sides need matching restart values at GameStart.
- Live state goes through `Kiln.Gate` (`Gate.Read`, `Hold`, `Write`, `Act`, normal API since 1.0.0). Check the journal.
  Actions cannot be undone. A changed value can stay after unload. See `docs/kiln/services/gate.md`.
- The SDK defaults to `"gate": 1`. Relative edits stack on the value beneath them in load order, above generation 0.
  Older generation-0 edits use the game's value. To keep that base, use `<KilnGate>0</KilnGate>` or put
  `"base": "game"` on the registry operation. See [manifest.md](references/manifest.md).
- A type needs its assembly in `KilnServices`: `Stations`, `Bases`, `Crafting` and block types are Kiln.Blocks,
  `InstanceData` Kiln.Saves, `KeyInput` Kiln.Ui.
  [The table](references/api-contract.md#which-assembly-holds-a-type-kilnservices).
- **Read every result** (KILN120). When `Ok` is false, pass the `Reason` on. Decide by the
  typed refusal (`PetRefusal`, `TamingRefusal`), never by the text. Never resubmit an uncertain receipt.
- **Fail soft.** Check `X.Available` or `Capabilities.Is(name)`; an off capability throws `KilnUnavailableException`, and
  KILN121 warns where nothing asks first. Use `Capabilities.Why(name)` for the reason. Require essential rows in
  `KilnFeatures`. For [NPC speech](references/api-npcs.md), do not guard sends with `Npcs.Available`. That hides lines on dedicated servers.
- **Show names, not ids.** Game things have a never-null `DisplayName` (a slot: `InventorySlot.DisplayName`).
  `Items.DisplayName(id)` can return null. Fall back to `ItemInfo.DisplayName`. Test `DisplayNameSource` against
  `Derived` for a fallback name. Use `Items.DisplayNameIn(id, language)` for another language.
- Mod UI: leave `Style` at `UiStyle.Player` and set no theme, or the game's look goes. A choice is a picker, not a text
  field.

**Shipping**
- Never ship Kiln assemblies (Kiln.Sdk references them with `ExcludeAssets=runtime`).
- Never ship game data: models, sounds, textures, fonts, Impact programs and catalogs are made on the user's machine. Ship
  your sources and a `cook.json`, not `assets/cooked/`.
- A mod that throws 5 times in 60 s (the default) is disabled. Fix the cause, then `reload <id>`.
- **Say what you haven't seen.** A test server draws nothing and has no sound. Report what only a player can see or hear as
  "needs a client check". Much of Kiln was tried only in tests and on test servers: take each feature's state from
  [versions.md](references/versions.md) and the release notes, and never claim more.
  A solo check does not establish multiplayer behavior.

Common mistakes: [references/pitfalls.md](references/pitfalls.md). Limits and what has no API:
`docs/kiln/modding/limits.md`.

## Checks before you call it done

- `kiln build` passes with no `KILN0xx` errors and no `KILN1xx` warnings you didn't mean.
- `kiln lint` is clean (with a catalog: `kiln catalog build`), and reports no KL506 (the mod icon).
- Read the info hints too. KILN124 names a registry field for an old data path. KILN125 flags a hook or a write
  by address and names a registry field when one covers the hook.
  KILN140 flags memory access outside the Gate. KILN141 flags a change to the base of a relative edit.
- The log shows the mod loaded, no `[E] [mod:<id>]` lines and no data-pack problems.
- `kiln test` passes, also after a hot reload.
- `echo "reload-test <id> 10" > kiln/control/rt.cmd` reports no leaked load contexts.
- A mod with hooks: `kiln/state/hooks.json` shows your link on the right function (`linkSlots.used` does not grow on each
  command), and kiln.log has no `hooks:` warning you didn't expect.

## When something isn't documented

Don't guess at game internals and don't patch around a missing API with reflection, memory writes or heuristics. Read the
wiki (https://frostdev.io/kiln/wiki) and the XML docs that ship with Kiln.Api. If Kiln has no event, field, service or
block for what the mod needs, stop, tell the user what is missing, and strongly suggest asking the Kiln team: a feature
request at https://github.com/frostdev-ops/kiln/issues or `#mod-dev` in the Kiln Discord
(https://frostdev.io/kiln/discord, invite https://discord.gg/7pjr8SMTfU), with the goal, the API you looked for, a short C#
sketch of the call wanted and the Kiln version. Offer to draft it with `kiln_request_api` when connected.
