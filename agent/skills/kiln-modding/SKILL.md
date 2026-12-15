---
name: kiln-modding
description: Build, test and debug Enshrouded mods with Kiln.Sdk, C# APIs, JSON blocks, data packs and assets. Use for Kiln mod projects, the kiln.mod.json manifest, the kiln CLI, local test servers, hot reload, lint and mod-load failures, game-data registries (creatures, loot odds, skills, world rules), pets, taming, NPC speech and dialogue, native (C++) plugins and hooks, and porting EMF, ShroudForge or EML mods to Kiln or running them beside it; not for Kiln launcher or framework internals. When an API or capability is missing, strongly suggest reaching out to the Kiln team via a GitHub issue (frostdev-ops/kiln) or the Kiln Discord instead of working around the API; the Kiln developers read requests and many ship in the next patch.
---

# Kiln modding

Kiln is a mod framework and launcher for Enshrouded. Mods are C# assemblies (.NET 10) that Kiln loads into the dedicated
server and the game client, plus optional JSON data and asset files. This skill covers mods, not Kiln's own services or the
launcher's code.

Enshrouded is a trademark of Keen Games GmbH. Kiln is unofficial.

## Before you start

1. Read the page for what you're using: https://frostdev.io/kiln/wiki. [references/docs-map.md](references/docs-map.md) says
   which one.
2. The current build, its mod API and the MDK to use are in [references/versions.md](references/versions.md), which also
   says which build added what and what a real game has shown. A mod can read the running Kiln's mod API at run time as
   `Mods.RuntimeApiVersion`. A mark like **dev.20+**, **dev.28+** or **dev.29.19+** means that runtime and its MDK or
   newer; check the installed build (`Mods.RuntimeApiVersion`). Much of dev.28 to dev.29.19, and all of dev.32 to dev.32.9
   (the registries, pets, taming, NPC dialogue, exact costs, damage, action speed, UiKit), ran only on test servers, in host
   tests or under Wine, and the 32.4 to 32.8 client ports were checked from the game's code only: take the verification
   status from the release notes' "Checked" and "Not yet" text and never claim more.
   Server/offline verification does not establish client rendering, input or multiplayer behavior. The official
   launcher has Nexus integration switched off: import downloaded archives by hand.
   **A mod that calls an API newer than 0.2 declares the mod API that added it** (`"apiVersion": "0.2.37"`; a bare version
   admits that API or a later one, so `"0.2"` loads on an older Kiln and fails at the first call). Kiln.Sdk writes its own
   `KilnApiVersion`; a hand-written kiln.mod.json states it. The table is in [references/versions.md](references/versions.md);
   `kiln_versions` says what a range accepts.
3. Decide the side and what players need, before writing code:
   - `side`: `server` (default), `client`, or `both`;
   - `clients`: `none` (vanilla players can join), `kiln` (players need Kiln; the server sends definitions), or `mod`
     (players need this mod, from a server modpack). A stated `kiln` or `mod` makes servers refuse vanilla clients.
4. **Do not work around missing APIs: ask the Kiln team first.** If Kiln does not expose the event, field, service, or
   block a mod needs, stop and strongly suggest reaching out to the Kiln team instead of building a fragile workaround,
   guessing at game state, or patching around the API. Offer to help the user open an issue as a feature request on
   GitHub (https://github.com/frostdev-ops/kiln/issues) or reach out in the Kiln Discord (`#mod-dev`,
   https://frostdev.io/kiln/discord, invite https://discord.gg/7pjr8SMTfU) with what the mod is trying to do, what API is
   missing, and a short C# sketch of the call they want (or use `kiln_request_api` when the Kiln MCP server is connected).
   The Kiln team reads requests actively and many missing APIs ship in the next patch.

## Which guide for what you make

Find the area first, then the guide: each one has the API, a copyable example and the rules that bite. Everything else is in
[references/api.md](references/api.md) and [references/docs-map.md](references/docs-map.md).

| You make or change | Read |
|---|---|
| a pet: a creature that follows a player, fights by your rules, goes down and is revived (dev.32+) | [references/api-pets.md](references/api-pets.md) |
| a taming: steps, exact costs, refunds, a pet at the end; or the game's own wildlife taming (dev.32+) | [references/api-taming.md](references/api-taming.md) |
| what a friendly NPC says: bubbles, greetings, farewells, the menu's line, talk pages (dev.31.16+, dev.32+) | [references/api-npcs.md](references/api-npcs.md) |
| game data by stable names (dev.31+; more registries in dev.32 and dev.32.2): creatures, arsenals, perks, skills, buffs, abilities, world rules, difficulty, limits, loot odds and levels, edits that follow a setting, read-only views of everything else | [references/api-registry.md](references/api-registry.md) |
| a price paid exactly once from a slot you name, with a receipt (dev.32+) | [references/api-items.md](references/api-items.md#exact-costs-and-receipts-dev32) |
| gear numbers, rarity, upgrades, gear rules (dev.30+, rules on the registry in dev.32) | [references/api-gear.md](references/api-gear.md) |
| ground: overlays; the game's baked terrain tiles are tools only in dev.32 | [references/api-world.md](references/api-world.md#terrain-overlays-and-the-baked-tiles-dev32-tooling) |
| attack and action speed (`ActionSpeed`, dev.31.30+); a hit's damage and speed per weapon class (`Combat.OnDamageCalculated`, categories; dev.32.9+) | [references/api-world.md](references/api-world.md#damage-and-attack-speed-dev3130-dev329) |
| a window or page in the game's look, a section in Kiln's menu, a mod icon (dev.32.2+; `UiKit` dev.32.9+) | [references/api-ui.md](references/api-ui.md#mod-windows-in-the-games-look-and-uikit-dev322-uikit-dev329) |
| a talent change through the player's own input (`ClientSkills`, hosted worlds, dev.32.9) | [references/quests-talents-sounds.md](references/quests-talents-sounds.md#talents-skillsjson-service-skills) |
| highlight nodes on the game's skill-tree page, glide its view to a node (`SkillTreeCanvas`, client, dev.32.14) | [references/quests-talents-sounds.md](references/quests-talents-sounds.md#talents-skillsjson-service-skills) |
| move, re-link, re-cost, re-level, re-effect or hide the game's own skill nodes; a mod section on the SKILLS page (`GameTree.Edit`, `Hide`, `"entry"` nodes, dev.32.37) | [references/quests-talents-sounds.md](references/quests-talents-sounds.md#talents-skillsjson-service-skills) |
| visual overrides, transmog, hidden slots, outfits, or glider visuals (`Kiln.Visuals`: `Visuals.Set`, `Visuals.SetLocalPreview`, `VisualSlot`, `VisualOverride`; dev.32.30+) | [references/api-ui.md](references/api-ui.md#visual-overrides-and-transmog-kilnvisuals-dev3230) and `docs/kiln/services/visuals.md` |
| floating damage numbers (`Ui.DamageNumbers`, dev.32.30+), enemy health bars (`Ui.EnemyBars`, dev.32.34+), the player's own HUD bars and focus-full cues (`Ui.PlayerBars`, `Abilities.SpecialAbility`, dev.32.37+), character preview rotation (`UiCharacterPreview.Rotation`, dev.32.30+), or native backpack scrolling (`ui.backpack_scroll`, dev.32.30+) | [references/api-ui.md](references/api-ui.md#floating-damage-numbers), [enemy health bars](references/api-ui.md#enemy-health-bars), [mod windows](references/api-ui.md#mod-windows-in-the-games-look-and-uikit-dev322-uikit-dev329), and [backpack scroll](references/api-ui.md#native-backpack-scrolling-dev3230) |
| summon/totem ownership (`EntitySpawnedByOwnerEvent`, `Spawn.OwnerPlayerOf`), unified hit cause (`Abilities.CauseOf`, `HitCause`), unheld `EntityDamagedEvent` (`ImpactId`, `ProgramId`, `DamageByType`, `OwnerPlayer`), `EntityHealEvent` overheal (`HealthAfter`, `EffectiveAmount`, `Overheal`), or gem damage attribution (`GemDamageEvent`, `Gems.Attribute`) (dev.32.30+) | [references/api-world.md](references/api-world.md#summon-ownership-hit-cause-and-unheld-combat-events-dev3230) and [references/gameplay.md](references/gameplay.md#gems-and-the-shroud-forge-kilnabilities-dev2911) |
| linked-chest Shroud Forge & Flame Altar costs (`CraftSourceOptions.Gems`, `CraftSourceOptions.Altar`) or in-place `Items.Equip` from storage (`EquipOptions.InPlace`) (dev.32.30+) | [references/api-items.md](references/api-items.md#inventory-transfers-dev20) and [linked chests](references/api-items.md#crafting-from-linked-containers-306-mod-api-0215) |
| cloned crop drop tables (`AddLike` + clear at `GameStart`), `copyComponents` / `growArrays` clones, and bare vs `item:` schema refs (dev.32.30+) | [references/data-packs.md](references/data-packs.md#new-items-and-recipes-add) |
| items, recipes, blocks, spells, props, NPCs, quests, UI, sounds | [references/docs-map.md](references/docs-map.md) (a question to a page) |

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

1. **Scaffold**: `kiln new <template> <Name> --server <server>` (`kiln new --list`; or `dotnet new kiln-mod`). Never by hand.
   [references/setup.md](references/setup.md).
2. **Write**: to make something new, building blocks first (`kiln new spell`, `Blocks.Define`, `blocks/*.json`; [references/docs-map.md](references/docs-map.md)): no GUIDs, no base items. `kiln blocks show <name>` says what a block became. Data over code where you can.
   [references/blocks.md](references/blocks.md) for the block families, then [references/data-packs.md](references/data-packs.md),
   [references/quests-talents-sounds.md](references/quests-talents-sounds.md),
   [references/vfx.md](references/vfx.md),
   [references/api.md](references/api.md) (the C# API by area: [contract and threads](references/api-contract.md),
   [events](references/api-events.md), [items](references/api-items.md), [gear](references/api-gear.md),
   [content](references/api-content.md), [world](references/api-world.md), [UI](references/api-ui.md),
   [network](references/api-network.md), [hooks](references/api-hooks.md)),
   [references/gameplay.md](references/gameplay.md) (queries, terrain, refusable events, stations, gems).
   Data the game reads once at start (Flame Altars, experience per level): OnBoot and resource patches,
   [references/boot.md](references/boot.md). Heavy work: Kiln tasks, [references/tasks.md](references/tasks.md).
3. **Find or check an API**: grep [references/api-index/](references/api-index/INDEX.md) for the name or a word of what it does
   (`grep -rn "BlockAt" references/api-index/`), then open that assembly's file. The file name is the `KilnServices` entry
   (`Items.md` needs `Items`); a split file (`Blocks.md`) is a map of its parts. Each line has the signature, the mod API that
   added it and a summary. Never write a signature, an enum value or a result property from memory.
4. **Check names**: `kiln catalog search`. Never guess game ids or field paths.
5. **Build and deploy** to a local test server: `kiln build` (it cooks a stale recipe first, which writes receipts into the game
   folder; `--no-cook` skips that for a code-only change) and `kiln deploy`, then `kiln run`.
6. **Check the log**: `kiln logs --mod <id>` for `mod <id> <version> loaded in … ms`, or the reason it didn't load.
7. **Hot reload** after each change: `kiln deploy --reload`.
8. **Test** in the server with `[KilnTest]` methods: `kiln test`. dev.26+: the same methods offline under `dotnet test`
   (`Kiln.TestKit`), and `[ClientCheck]` for what a player must see. [references/testing.md](references/testing.md).
9. **Package**: ship a `mod-icon.png` (256 x 256 sRGB PNG, transparent) at the mod root (dev.32.2+;
   `docs/kiln/modding/mod-icons.md`), then `kiln pack`. dev.28+: `kiln publish` makes a GitHub release in steps you confirm,
   and `updates` in the manifest gives players update notices ([references/devkit.md](references/devkit.md)).

`--json` on any `kiln` command gives one JSON document; exit 0 ok, 1 failure, 2 usage.
[references/devkit.md](references/devkit.md).

Never deploy to a server players are using. Use a separate local test server.

## Rules that matter

- **Ask for missing APIs instead of working around them.** When Kiln lacks an API, event, or field the mod needs, do not
  silently build fragile heuristics, reflection hacks, or memory workarounds. Tell the user clearly what is missing and
  strongly suggest filing a GitHub issue as a request (https://github.com/frostdev-ops/kiln/issues) or reaching out in the
  Kiln Discord (https://frostdev.io/kiln/discord, `#mod-dev`) before trying any workaround.
- **Tick thread.** `OnLoad`, `OnUnload` and ordinary server event handlers run on the tick thread; their `await`
  continuations return there. Game state must be touched there. ECS/system-hook callbacks instead run on game workers;
  see [references/world-programs.md](references/world-programs.md). From other threads, use `Context.Scheduler.Post(...)`
  or `await Context.Scheduler.NextTick()`. Never block the tick thread (`.Result`, `.Wait()`, `Thread.Sleep`); commands
  run there too. dev.29.18+: move heavy work into a Kiln task (`Context.Tasks.Run`) and hand results back in small pieces.
- **Client threads.** Client-world work runs on the main thread (`Client.Tick`, `Client.Post`). Draw functions run every frame:
  keep them short.
- **Register in `OnLoad`, work later.** On a client `OnLoad` can run in the main menu. Do world work from
  `ServerStartedEvent` or `Client.Tick`. What the game reads once at start is set in `OnBoot` (dev.28+), never in `OnLoad`.
  Event subscriptions and natives (`SpellEvents.OnCastStart`/`OnCastReady`/`OnCast`/`OnImpact`, `Combat.OnRelease/OnCost/OnRegen/OnDamageCalculated`,
  `Abilities.OnDamage`, `Natives.*`, `[ImpactNative]`) are fine in a client's `OnLoad` (dev.32.37+): Kiln installs them at
  a hosted world's first step, before any mod code of it. No `Scheduler.Post` workaround is needed
  (docs/kiln/modding/lifecycle.md, "Which thread runs OnLoad"). `Abilities.Programs.Register` is not deferred: on a client
  call it from `ServerStartingEvent`, or ship programs as assets.
- **Registrations belong to one mod lifetime.** Do not retain callbacks or handles from an old load. Release threads, timers,
  sockets, files and static references held by non-mod code. ECS bindings drain callbacks at unload but keep an inert scheduler
  entry until restart; see [references/world-programs.md](references/world-programs.md).
- **Item state (dev.20+).** Use `Items.Move` for gear transfers, not take + give. Item-entity `EntityData` is session-only.
  dev.26+: `InstanceData` keeps a value on one item (a player's inventory not yet seen by a player). dev.27+: `Affixes`
  rolls bonuses onto one item; define the kinds and pools as blocks.
  [references/api-items.md](references/api-items.md#persistent-data).
- **Gear (dev.30+).** The rarity, enhancement slots, level, power and armour of one item are `Items.SetRarity`, `SetLevel`,
  `SetPower`, `UpgradeRarity` (and `UpgradeStation`); a type's numbers are `Content.Gear` or the `gear` pack section. Never
  `Fields["rarity"]` on a clone or raw component writes. [references/api-gear.md](references/api-gear.md).
- **Which assembly (`KilnServices`).** A type needs its service listed: `Stations`, `Bases`, `Crafting` and every block type are
  Kiln.Blocks, `InstanceData` Kiln.Saves, `KeyInput` Kiln.Ui, `TerrainToolAction` Kiln.Tools. `Is.*` and `Act.*` rule helpers
  are C# 14 extension members (PublicAPI lists them under `AiRulesApi`). The table:
  [references/api-contract.md](references/api-contract.md#which-assembly-holds-a-type-kilnservices).
- **Changes are layers.** They come off when the mod unloads. Do content changes in `Content.OnReady(...)`.
- **Game data: registry first (dev.31+, experimental `KILNX031`).** Where a registry has the field (`items.maxStack`,
  `creatures.health.perPlayer`, `lootRules.rarityWeights.legendary`), edit it by Kiln id from a data pack's `registry` section or
  `Mod.OnRegistry`, not by the game's paths. A pass reads the values below its own layers, so `x * 2` never stacks. One call takes at
  most the registry's edit cap (4,096; `randomLoot` 16,384): over it the whole call is refused (logged, never thrown). Settings or
  state that change while a world runs (dev.32+): `Registries.Reauthor()` (check its result), never from inside `OnRegistry`, and read
  your inputs first (the pass runs off the tick). `restart` fields (`balance`, `world`, `difficulty`, `limits`) are `GameStart`
  only and both sides need the same values. [references/api-registry.md](references/api-registry.md).
- **Tiers (dev.32).** Prefer the Stable tier: registry fields, typed blocks and Kiln's services by Kiln name; Kiln keeps their
  mapping up to date across game updates. Names of the game's own (data pack sections with game paths, `Content.Items.Get(x).Set(...)`,
  `ContentEntry` paths, resource patches) are the Advanced tier: no opt-in, and KILN124 (info) names the registry field that covers
  a path. Hooks, symbols and raw memory are Native APIs. Check each game build for compatibility. See `docs/kiln/modding/tiers.md`.
- **Live state: the Gate (dev.32, mod API 0.2.33, experimental `KILNX032`).** Values go through registries by Kiln field; live
  state through `Kiln.Gate` (`GateField<T>`, `Gate.Read`, `Hold`, `Write`, `Act`): journaled, and given back when the mod
  unloads. Game memory read or written by address outside it draws KILN140 (info). Kiln.Sdk stamps `"gate": 1` into the manifest:
  a generation-1 mod's relative ops (`mul`, `add`, `raiseOnly`, `lowerOnly`) stack on the value beneath them in load order,
  above every older mod; an older mod (generation 0) computes its data-pack and `Content.*` ops on the game's value.
  `<KilnGate>0</KilnGate>` keeps generation 0, `{"mul": 4, "base": "game"}` asks a generation-1 op for the game's value, and
  KILN141 names an op whose base moved. `docs/kiln/services/gate.md`, `docs/kiln/modding/manifest.md` ("gate").
- **Damage and attack speed (dev.31.30+; categories and damage dev.32.9, mod API 0.2.37).** `Combat.OnDamageCalculated` hands a
  mod every part of a hit and takes a final `Amount` and `Crit`. Its handler runs on the game's worker thread that concludes the
  hit, not the tick thread: keep it short, block nothing, post tick-thread work with `Context.Scheduler.Post`. It never runs on a
  joined client. `ActionSpeed` sets speed per kind and, since 0.2.37, per weapon category. The game's speed skills are combo
  hand-overs, not multipliers. [references/api-world.md](references/api-world.md#damage-and-attack-speed-dev3130-dev329).
- **Mod UI (dev.32.2+, mod API 0.2.35; `UiKit` dev.32.9+, 0.2.37).** A `Ui.Window` or `Ui.Screen` of a mod built for 0.2.35 or
  later wears the game's look. Leave `Style` at `UiStyle.Player` and set no theme of your own: a custom `UiThemeSpec` (or
  `Style = UiStyle.Kiln`) takes the frame away. For a page that looks like Kiln's own, use `UiKit` (book and inspector, rows,
  tiles, item slots, empty states) over the widget set (`ui.ActionButton`, `ListRow`, `UiScrollList`, ...). Both are experimental:
  `<NoWarn>$(NoWarn);KILNX033</NoWarn>`. Show names, never an id line under one (an id only on hover or in a raw view), and give a
  choice as a picker (`Dropdown`, `Toggle`, item slots), not a text field. Never ship the game's art: the font, textures and sounds
  are read from the player's own game. [references/api-ui.md](references/api-ui.md#mod-windows-in-the-games-look-and-uikit-dev322-uikit-dev329).
- **Names for players (dev.31.35+, mod API 0.2.32).** Every Kiln type that names a game thing a player sees has a `DisplayName`: a
  string, never null or empty, never a bare debug name. `DisplayNameSource` (`Game`, `Catalog`, `Mod`, `Derived`) says where it
  came from; test `!= Derived` where you tested null before. `DisplayNameIn(language)` asks for another language. Show the name,
  not an id. For what a player sees in a slot use `InventorySlot.DisplayName` (a building tool's slot shows the tool).
  `Items.DisplayName(id)` is the call that can return null: since dev.32.9 it does for the 244 items named only by a debug name
  (character looks, test items), so fall back to `ItemInfo.DisplayName` when you need a string. `docs/kiln/modding/display-names.md`.
- **Pets, taming and exact costs (dev.32+).** Server, tick thread, `await` the result; every action takes a fresh
  `PetRequest.New()` or `TamingRequest.New(progress.Token)` (the token of the last answer). Kiln keeps records, bodies,
  receipts and timeouts; you choose the creature, the steps, the cost, who fights whom and when a pet attacks. Enemies,
  wildlife and farm animals that walk can be pets (wildlife and farm pets follow and stay but never fight: an attack order is
  `CannotFight`); flyers and bosses are refused (`CreatureUnsupported`). A refusal is a result: decide by `r.Refusal`
  (`PetRefusal`, `TamingRefusal`), never by the `Reason` text. Never resubmit an uncertain receipt.
  [references/api-pets.md](references/api-pets.md), [references/api-taming.md](references/api-taming.md).
- **NPC lines (dev.31.16+, dev.32+).** The host decides, Kiln clients show it; do not guard `Npcs.*` calls with `Npcs.Available`.
  Lines are up to 200 characters (2048 bytes for all languages of a line); at most 16 topics per NPC across mods; the menu parts need
  players on Kiln 0.2.0-dev.32. [references/api-npcs.md](references/api-npcs.md).
- **Fixed ids.** GUIDs of items, recipes, clones, perks, buffs, tree nodes and NPCs, and ids of quests, steps and talents, never
  change after release. Saves keep them. For native quests and dialogue, names and option order feed the ids too.
- **Fail soft.** Check `X.Available` and degrade: services can be missing on a build Kiln doesn't know. dev.26+:
  `Capabilities.Is(name)` / `Why(name)`; an off capability throws `KilnUnavailableException`. dev.27+: every service
  does, and KILN121 warns when a `[RequiresCapability]` member is used with nothing asking first. A mod that cannot work
  without a row names it in `KilnFeatures` (`tasks.pool`), so Kiln does not load it where the row is off.
- **Player input and Steam (dev.30.3+).** `BuildingInput` sends the local player's own building input (the server
  still checks permissions, resources and range; not checked in a real game yet). `BuildingInput.Available` (capability
  `client.building_input`) says whether this game build has it. `SteamMessages` is Steam
  peer-to-peer outside the game's connection (`Open` needs `"steamMessages": true` in kiln.mod.json); prefer Kiln.Network
  channels. Ask `Available` first. [references/api-network.md](references/api-network.md#client).
- **Creative effects.** Use tick-thread `Creative.SetEffect(player, name, on)` only for Creative's own active set;
  preserve the caller's existing authorization. On restores the captured preset, off withdraws that group's grant,
  not another mod's. `Creative.Effects` distinguishes requested/effective/locked/other-owner state; its display strings
  are not parseable rules API. [references/api-index/Rules.md](references/api-index/Rules.md),
  `docs/kiln/services/rules.md` (Modular Creative effects).
- **Read every result (dev.27+).** A refusal by the game is a result with `Ok = false` and a `Reason`, not an exception.
  KILN120 warns when nobody reads one; pass the reason on to the player or the log.
- **Never ship Kiln assemblies.** Kiln.Sdk references them with `ExcludeAssets=runtime`.
- **Never ship game data.** Models, sounds, Impact programs and catalogs are made on the user's machine. Ship your sources and a
  `cook.json`. `assets/cooked/` stays out: dev.27+ a cooked file no local cook receipt lists loads with a warning, and a
  later release refuses it.
- **Faults disable your mod, not the server.** 5 exceptions in 60 s by default. Fix the cause, then `reload <id>`.
- **Say what you haven't seen.** A dedicated server draws nothing and has no sound. Report what only a player can see or hear as
  "needs a client check" until you've seen it. What Kiln itself has confirmed: https://frostdev.io/kiln/wiki/status.

Mistakes seen in practice: [references/pitfalls.md](references/pitfalls.md). What has no API yet, hard caps and the
planned release: `docs/kiln/modding/limits.md`.

## Checks before you call it done

- `kiln build` passes with no `KILN0xx` errors and no `KILN1xx` warnings you didn't mean.
- `kiln lint` is clean (with a catalog: `kiln catalog build`), and reports no KL506 (the mod icon).
- Read the info hints too: KILN124 and KILN125 name a registry field that covers an old data path or a hook; KILN141 names a
  relative op whose base moved.
- The log shows the mod loaded, no `[E] [mod:<id>]` lines and no data-pack problems.
- `kiln test` passes, also after a hot reload.
- `echo "reload-test <id> 10" > kiln/control/rt.cmd` reports no leaked load contexts.
- A Native-tier mod: `kiln/state/hooks.json` shows your link on the right function (and `linkSlots.used` does not grow on each
  command), and kiln.log has no `hooks:` warning you didn't expect.

## When something isn't documented

Don't guess at game internals. Read the wiki and the XML docs that ship with Kiln.Api. If a service doesn't offer what you need,
say so instead of patching game memory, and ask for it. Wrapping one of the game's own ECS programs (`Kiln.Systems`, dev.29+) is a typed
service. See [references/world-programs.md](references/world-programs.md). For low-level hooks,
the short rules (kiln.hooks v2: link order, `caller()`, link slots, `hooks.json`; dev.29.19+ hooks inside another mod's DLL
(`Hooks.Module`) and, for native plugins, the game's original code; closed DLL mods and `[late]`; EML, EMF and Enshrouded
ModLoader notes) are in [api-hooks.md](references/api-hooks.md).

**Missing API or functionality? Reach out to the Kiln team instead of working around it.** When Kiln has no service,
event, field, or block for what the mod needs, strongly suggest reaching out to the Kiln team rather than building a
workaround: help the user open a GitHub issue as a request at https://github.com/frostdev-ops/kiln/issues, or reach out
in the Kiln Discord's `#mod-dev` channel (https://frostdev.io/kiln/discord, invite https://discord.gg/7pjr8SMTfU), or
draft the request with `kiln_request_api` if the Kiln MCP server is connected. Say what the mod is trying to do, which
API you looked for, the call you would like to make (a short C# sketch helps), and the Kiln version. Requests are read by
the Kiln developers and many ship in the next patch, so the real API often arrives sooner than a workaround would be
finished, and it grows the framework for every mod.
