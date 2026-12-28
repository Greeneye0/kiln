# Where the answers are

The wiki: https://frostdev.io/kiln/wiki/<page>.

The generated API reference of the newest release: https://frostdev.io/kiln/api/. Each release keeps its own copy at
https://frostdev.io/kiln/downloads/<version>/sdk/api/ (a few older versions have none).
It covers every public type and member with its XML docs, so look there when this skill or the wiki doesn't name a call.
For a mod that builds on an older release, use that release's copy: the newest one can name members it lacks.

This skill's own guides to the C# API, by area ([api.md](api.md) is the index): [contract, threads and which assembly holds a
type](api-contract.md#which-assembly-holds-a-type-kilnservices), [events, config, commands, players](api-events.md),
[items and recipes](api-items.md), [gear and rarity](api-gear.md), [content, creatures, abilities](api-content.md),
[world, block queries and building tools](api-world.md), [UI](api-ui.md), [network and client](api-network.md),
[hooks and other engines](api-hooks.md); dev.32+: [registries](api-registry.md), [pets](api-pets.md),
[taming](api-taming.md), [NPC speech and dialogue](api-npcs.md) (gear rules are a section of [api-gear.md](api-gear.md#gear-rules-on-the-registry-dev32),
exact costs of [api-items.md](api-items.md#exact-costs-and-receipts-dev32), baked terrain tiles of
[api-world.md](api-world.md#terrain-overlays-and-the-baked-tiles-dev32-tooling)).

| Question | Page |
|---|---|
| Start a project | `first-mod`, `dev-kit` |
| Make a spell, a status, an effect, an item or a weapon | `blocks`, `new-items` |
| A spell like a game spell, an eternal spell, a spell's registry links (`items.placedTemplate`, `ability`, `debuff`) | `modding/spells.md` |
| Make a prop, a station that works on its own (a forge, a drying rack), comfort | `world-blocks` |
| A cosmetic, a hat, a cape: a model worn on the body | `blocks`, `models` |
| The `kiln` command | `cli` |
| Kiln's MCP server: API look-ups, schemas, validation and log findings as tools for an agent | [mcp.md](mcp.md); repository `modding/mcp.md` |
| Manifest, sides, `clients`, version ranges, boot content, update checks | `manifest` |
| Events, configs, commands, saved data, other mods | `code-mods`, `events` |
| Content the game reads at start, resource patches (dev.28+) | `onboot` |
| Heavy work off the game thread, task world reads (dev.29.18+) | `tasks`, `tasks-world` |
| Permission nodes and groups | `permissions` |
| Hot reload, the control folder | `hot-reload` |
| In-server tests | `testing` |
| Why a mod didn't load, faults, breakpoints, the game's impact memory | `debugging` |
| Linter and analyzers | `lint` |
| VS Code | `vscode` |
| Game ids | `catalogs` |
| Items, recipes, loot, drops | `data-packs` |
| New items | `new-items` |
| Bonuses on one item | `affixes` |
| Cloth and bone chains | `model-physics` |
| Station menus and inventory owners | `station-menus` |
| Move gear with its state; equip, equipment sets; quick-stack rules; chest names | `inventory` |
| Boot ECS declarations, client-world programs, wraps of the game's programs | `world-programs` |
| Production stations, bases, Magic chests (dev.29.14+) | `stations` |
| Gems and the Shroud Forge (dev.29.11+) | `gems` |
| Who a creature fights, how it sees, brains, creature control | `creature-ai` |
| Flame level, spires, bosses, world progress | `world-progress` |
| Spells, creatures, attacks as data; clones | `game-data` |
| One creature, variants, spawn rules, guard | `creatures` |
| Scripted abilities, per-cast tweaks, buffs | `abilities` |
| Impact programs | `impact` |
| Levels, XP, skill points | `progression` |
| New skill nodes, talent trees | `talents` |
| Quests, conversations | `quests` |
| Placed and new NPCs, the game's journal and menus | `npcs` |
| Sounds, music, voice | `sounds` |
| Particles, lights, the game's VFX: [vfx.md](vfx.md) | `blocks` (section VFX), `shaders` |
| Screen tints, flashes, fades | `screen-effects` |
| Drawing on screen and in the world | `drawing` |
| Icons, retextures, resources | `assets` |
| 3D models | `models` |
| New surfaces for models from PNGs and numbers | `blocks`, `shaders` |
| Terrain, props, schematics, zones, terrain overlays, world queries and paths | `world-edits` |
| Menus, screens, crafting tabs, HUD, keys, item icons, values in the game's UI | `game-ui`; data blocks: `ui-blocks` |
| Looks, themes and fonts (dev.29.16+) | `ui-looks` |
| NoClip, player rules, creative mode | `player-rules` |
| Mod texts in several languages, the game's own texts | `languages` |
| Network channels, synced configs, client code | `multiplayer`, `network` |
| A mod's own Steam peer-to-peer messages (dev.30.3+) | `steam-messages` |
| Building as the local player: select, place, remove, undo, dismantle (dev.30.3+) | `building-input` |
| Mods of other engines (EML, EMF, closed DLL mods), chain loading | `other-mods`, `emf-mods`, `eml-shroudforge`, `more-frameworks`, `dinput8-chain` |
| ShroudForge mods on Kiln's own interpreter (kiln mode, preview, dev.30.2) | `kiln-mode` |
| Hooks, patches, typed hooks (Native tier) | `hooks` |
| Forge concepts | `forge` |
| Kiln's menus in the game, chat history, other mods' slash commands, graphics tools | `in-game` |
| Stable names for game data; edit it from a data pack or `OnRegistry` (dev.31+) | `registries` |
| Registry additions since dev.32 (creatures, skills, buffs, world rules, limits ...), views | `new-registries` |
| How random loot rolls: rarity weights and levels, following a setting (`Registries.Reauthor`, dev.32) | `loot-rules` |
| Pets: records, summon, orders, going down, revives (dev.32) | `pets` |
| Taming in steps, exact costs, refunds, the game's own wildlife taming (dev.32) | `taming` |
| The game's NPC speech bubble, farewells, the menu's line, talk pages (dev.31.16+, dev.32) | `npc-dialogue` |
| Exact costs with receipts (`ItemCosts`, dev.32) | `inventory` ("Exact costs and receipts") |
| Gear numbers and gear rules, the registry front-end (dev.30+, dev.32) | `data-packs` ("Gear numbers and gear rules") |
| Your own per-character values; camera; survivors and routines; sidecars (dev.31+) | `mod-values`, `camera`, `survivors`, `replication` |
| ShroudForge and EML packages after a game update: effect replay (dev.32) | `eml-shroudforge` |
| Visual overrides, transmog, hidden slots, outfits, and glider visuals (dev.32.30+) | `visuals` |
| What works today, what a real game has shown | `status` |

Author guides (pages in the repository's `docs/kiln/`; use these when a wiki summary is not enough):

| Question | Page |
|---|---|
| Start here; the SDK, packages and templates | `modding/README.md`, `modding/mdk.md` |
| Community library providers, C# consumers, game functions and hook stages, offline profile review | `modding/community-libraries.md`, `modding/libraries-contract.md`, `modding/library-install.md` |
| CLI, lint, catalogs and editor setup | `modding/cli.md`, `modding/lint.md`, `modding/catalogs.md`, `modding/vscode.md` |
| Blocks, including windows, HUD lines and key bindings | `modding/blocks.md`, `modding/ui-blocks.md` |
| Quests and dialogue | `modding/quests.md` |
| A creature of your own from Blender to the package; one that turns and takes hills (dev.33.28) | `modding/make-a-creature.md`, `modding/creature-turns.md` |
| Models, cosmetics, surfaces and material tweaks | `modding/models.md`, `modding/cosmetics.md`, `modding/materials.md` |
| Textures, texts, sounds, particle shaders and screen effects | `modding/textures.md`, `modding/texts.md`, `modding/sounds.md`, `modding/shaders.md`, `modding/screen-effects.md` |
| Typed fields over the game's data (Advanced tier; prefer registry fields where available) | `modding/typed-fields.md` |
| The snapshot read by OnBoot | `modding/boot-snapshot.md` |
| Interaction offers on an entity | `modding/offers.md` |
| Client hooks (Native tier); one DLL for Kiln and Ultimate ASI Loader | `modding/client-hooks.md`, `modding/native-asi.md`, `native-mods.md` |
| Building as the local player | `modding/building-input.md` |
| Porting Combat And Attack Tweaks: action speed and hold-to-repeat input | `modding/catt-action-speed.md`, `modding/catt-porting-input.md` |

Core services and the mod lifecycle (pages in the repository's `docs/kiln/`):

| Question | Page |
|---|---|
| Lifecycle events (`ModsLoadedEvent`, `ServerStartedEvent`, `ModReloadedEvent`), the Mods API, IMC, hot reload | `modding/lifecycle.md` |
| What happens when a mod throws: the fault limit that disables it, crash reports | `modding/faults.md` |
| `kiln debug`: breakpoints, call stack and locals in a running local server | `modding/debugging.md` |
| World edits the game saves and replicates (terrain, building blocks, props), schematics, undo, `Build.PlaceOnce`, `/build` | `services/build.md` |
| Create and destroy entities from templates (creatures, item drops, props), the per-world list of what Kiln spawned | `services/spawn.md` |
| The server's game settings, live (enemy and boss factors, day length, weather, XP), written back on request | `services/settings.md` |
| One creature at runtime: catalog, per-creature values, variants, AI events, commands | `services/creatures.md` |
| A mod's own resources, overrides of the game's, item icons, retextures | `services/assets.md` |
| Play sounds, music, voice-over and narration from code (client) | `services/audio.md` |
| New nodes in the game's skill tree, Kiln talent trees | `services/skills.md` |
| Levels, experience, skill points from code | `services/progression.md` |
| The game's knowledge (quest steps, NPC rescues, dialogue heard): read, grant, revoke, watch; the vanilla journal; the client veto | `services/knowledge.md` |
| World progress: flame, spires, shrines, bosses and quests | `services/world-progress.md` |
| Gameplay events, interaction kinds and protection zones | `services/gameplay.md` |
| Server characters, fresh starts and profiles | `services/server-characters.md`, [api-server-characters.md](api-server-characters.md), wiki `server-characters` |
| Per-character mod data and what travels with a character | `services/character-data.md` |
| The local player's crosshair hit | `services/client-crosshair.md` |
| Native service contracts: spells and creatures, surfaces, VFX and screen effects | `services/gamedata.md`, `services/surfaces.md`, `services/vfx.md`, `services/vfx-cook.md`, `services/screen.md` |

dev.26+ (pages in the repository's `docs/kiln/`):

| Question | Page |
|---|---|
| What a mod cannot do yet, hard caps, the planned release | `modding/limits.md` |
| Error rule, `EntityRef`/`PlayerRef`, side and thread markers | `modding/contract.md` |
| What works on this build and why not (`Capabilities`, `capabilities.json`) | `services/caps.md` |
| Typed ECS reads (`Kiln.Ecs`), layout stamps | `typegen.md` §4, §6 |
| Unit tests with no game (`Kiln.TestKit`) | `modding/unit-tests.md` |
| Guided client checks (`[ClientCheck]`) | `modding/testing.md`; the pack: `client-pass.md` |
| A glider with a wing model of your own (1.0+) | `modding/item-blocks.md` "A glider's wing"; `modding/models.md` "A glider's wing" |
| The achievement guard (`Kiln.SteamGuard`) | `services/steamguard.md` |
| Persistent per-player bags, quivers and spellbooks (dev.30.7+, mod API 0.2.16) | `modding/player-storage.md`, `services/player-storage.md` |
| Data on one item (`InstanceData`) | `modding/inventory.md` "Data on one item"; `services/saves.md`, `services/items.md` |
| A mod's own player animation states (`assets/player-states.json`) | `modding/animations.md` "Player states"; `services/playeranim.md` |
| Weapon moves, animated held models, clips reworked at cook time | `modding/item-blocks.md` "Moves"; `modding/animations.md` "Clips reworked" |

dev.26+ samples: ItemData, PlayerStates, WeaponMoves.

dev.27+ (pages in the repository's `docs/kiln/`):

| Question | Page |
|---|---|
| Bonuses rolled onto one item (`Affixes`, affix blocks) | `modding/affixes.md` |
| What Kiln.Sdk bakes into a mod at build, and what not | `modding/baked.md` |
| Cook recipes, receipts, the `cooked` rule | `modding/cooking.md` |
| KILN120 (a result nobody reads), KILN121 (a capability nobody asked) | `modding/analyzers.md` |
| The one contract, results, change events | `modding/contract.md`; capability rows: `services/caps.md` |
| NoClip and player rules | `services/rules.md` |
| Taking a buff off, listing buffs | `services/abilities.md` |
| A player's aim | `services/player-state.md` |
| Kick, ban, the login event | `services/players.md`, `network.md` |
| Event filters, which events name entities | `events.md`, `services/combat.md` |
| Equip and unequip; item data in players' games, `Claim`/`Discard` | `services/items.md`, `modding/inventory.md`, `services/saves.md` |
| Weather | `services/time.md` |
| Tracked world writes, `"writes"`, `WrittenOverBy` | `services/world.md`, `modding/manifest.md` |
| Mouse key bindings, the scrolling pause menu | `ui.md` |
| The test kit's fakes (spawn, chat, items, combat, time, world) | `modding/unit-tests.md` |
| What a mod cannot do yet | `modding/limits.md` |

dev.27+ samples: SavedData, AdminTools, CalmBell, QuietServer, Loadouts, SkyControl, AffixSword, EngineRoom (Native tier).
dev.27+ templates (`kiln new <name>` or `dotnet new kiln-<name>`): `events`, `saved-data`, `rules`, `network`,
`screen-effect`, `hooks` (Native tier), `shader`, `world-program`.

dev.28+ and dev.29+ (pages in the repository's `docs/kiln/`):

| Question | Page |
|---|---|
| OnBoot, boot reads, resource patches | `modding/onboot.md`, `modding/boot-gamedata.md`, `modding/resource-patches.md` |
| Update checks, `kiln publish` | `modding/updates.md`, `modding/publishing.md` |
| Voxel rays, ground, line of sight, paths | `services/queries.md` |
| Terrain overlays | `services/terrain.md` |
| Creature control, NPC perception | `services/creature-control.md`, `modding/npc-blocks.md` |
| Block kinds of your own | `modding/block-kinds.md` |
| Refusable events (death, pickup, equip) | `services/decisions.md` |
| Program wraps, `Systems.Define`, prediction storage | `services/systems.md`, `modding/ecs-programs.md` |
| Client-world programs | `services/world.md` "Client world programs" |
| Component watches | `services/decisions.md`, `events.md` |
| Typed hooks and `Invoke` | `services/hooks.md` |
| Same-step natives, `[ImpactNative]`, `EffectBlock.Run` | `modding/impact.md`, `services/abilities.md` |
| Equipment sets, tool wear | `services/items.md` |
| Material pools, world tables | `services/worldtables.md` |
| NPC roster past 64 | `services/npcs.md`, `services/quests.md` |
| NPC speech bubbles: Say, Suppress, Replace (`Kiln.Npcs`, dev.31.16+) | `services/npc-speech.md` |
| Gems | `services/gems.md`, `services/gems-new.md`, `services/gems-forge.md`, `services/gems-sockets.md`, `ui-gemforge.md` |
| Bases and stations | `services/stations.md` |
| Item icons and names, looks and themes, fonts | `ui.md` |
| The game's own texts (`Content.Text`) | `services/content.md` |
| Kiln tasks, `WorldConcurrent` | `modding/tasks.md`, `services/tasks.md`, `services/world.md` |
| Analyzers, retired KILNX003 | `modding/analyzers.md` |
| Unknown slash commands, `chat.json` | `services/chat.md` |
| Graphics status | `graphics.md` |
| EMF parity | `emf.md`, `emf-parity.md` |
| dev.29.19+: Kiln's language (`KilnLanguage`), presses as they come (`KeyInput`), XHL-Core's reflection reads | `ui.md` |
| dev.29.19+: hooks inside another mod's DLL (`Hooks.Module`); native `open_module`, `module_scan`, `read_original`, `code_state` | `hooks.md`, `services/hooks.md` |
| dev.29.19+: resident native tasks (`KILN_TASK_RESIDENT`) | `services/tasks.md` |
| dev.29.19+: the impact memory watch | `services/abilities.md`; wiki `debugging` |
| dev.29.19+: station screens with station outputs | `services/stations.md` |
| dev.29.19+: Enshrouded ModLoader's mods in Kiln (`dllmod`) | `engines/dllmod.md` |

dev.28+ and dev.29+ samples: boot-gallery, OreVein, TerrainSample, TransformScale, BlobCatalog, BlockKinds,
CreatureControlSample, CreatureAi, Decisions, WaterWorks, TypedHookVolume, FrostMark, equipment-sets, MaterialPools,
Budgets, ValueBars; dev.29.11+ GemSample, GemEffects; dev.29.18+ FetchNearby, SampleTasks.
dev.29+ templates: `system-wrap`, `client-program`.

dev.30+ (pages in the repository's `docs/kiln/`):

| Question | Page |
|---|---|
| Gear values in the tooltip's numbers: the `gear` and `gearRules` pack sections, `Content.Gear` | `services/content.md` "Gear values", "Gear rules" |
| Gear in code: rarity, enhancement slots, level (`Items.GearOf`), raising rarity (`Items.UpgradeRarity`) | `services/items.md` "Gear: rarity, enhancements, level", "Upgrading rarity" |
| Rarity at creation, rarity upgrades (`RarityRollBlock`, `RarityUpgradeBlock`) | `modding/item-blocks.md` "Rarity at creation", "Rarity upgrades" |
| Upgrade stations (`UpgradeStation`) | `modding/world-blocks.md` "Upgrade stations" |
| Lines and numbers in the game's item detail view (`Ui.Tooltip`), marks and clicks on the game's slots (`SlotMark`, `InventoryScreens`) | `ui.md` |
| dev.30.5+: building tools, brushes, material pools (`BuildingToolBlock`, `TerrainBrushBlock`, `ToolMaterialPoolBlock`) | `services/tools.md` |
| dev.30.5+: what a tool's primary and secondary action does (`TerrainToolAction`, add and remove modes, capabilities) | `services/tool-actions.md` |
| dev.30.5+: what placing terrain costs (pool items, normal building supplies, undo refunds) | `services/tool-payment.md` |
| dev.30.5+: terrain-only removal, a per-tool list of removable materials | `services/terrain-tool-carving.md` |
| dev.30.5+: a mod's item or recipe tracked as game knowledge (`KnowledgeBlock`) | `modding/item-blocks.md` "Tracking"; reads and changes: `services/knowledge.md` |
| dev.30.6+: block queries and controlled breaking (`Build.BlockAt`, `FindWall`, `BreakBox`) | `services/build-blocks.md` |
| dev.30.6+: player crafting from linked chests, dye sources (`Crafting.AddSource`, #125) | `services/stations.md` "Player crafting sources"; [api-items.md](api-items.md#crafting-from-linked-containers-306-mod-api-0215) |
| dev.30.6+: create and equip one stack in one step (`Items.GiveEquip`, #126) | `services/items.md` "Give straight into equipment"; [api-items.md](api-items.md#inventory-transfers-dev20) |
| dev.30.6+: mods' rows in the HUD's arrow and spell lists (`Ui.AmmoList`, #127; client) | `ui.md` "The HUD's ammunition and spell lists"; `services/ui.md` "kiln.ui.ammo"; [api-ui.md](api-ui.md#game-ui-hud-keys) |

dev.30+ samples: GearValues, RarityAnvil, SlotMarks.

dev.31+ (pages in the repository's `docs/kiln/`):

| Question | Page |
|---|---|
| Registries: stable names for game data, the stage, entry points, conflicts, plans and rollback | `modding/registries/README.md`; one page per registry beside it, from `modding/registries/items.md` to `modding/registries/randomLoot.md` |
| Writing a registry from C#, a data pack or a native plugin; the service behind it | `modding/registries/README.md` "C# authoring", `services/registry.md` |
| Adding a registry to Kiln (maintainers) | `adding-a-registry.md` |
| Mod values (per-character counters and currencies), map markers, camera leases, replication sidecars | `services/mod-values.md`, `services/markers.md`, `services/camera.md`, `services/replication.md` |
| Survivors, villager routines, NPC bodies | `services/survivors.md`, `services/routines.md`, `modding/npc-blocks.md` |
| NPC speech bubbles: Say, Suppress, Replace (`Kiln.Npcs`, dev.31.16+) | `services/npc-speech.md` |

dev.31.30+ (pages in the repository's `docs/kiln/`):

| Question | Page |
|---|---|
| Attack and action speed (`ActionSpeed`, mod API 0.2.28) | `modding/action-speed.md`, `services/combat.md` "Action speed" |
| The game's own held and pressed actions (`GameInput`) | `modding/game-input.md`, `services/client-game-input.md` |
| Direct-hit PvP (`PlayerHostility`); protecting a player from enemy targeting (`Combat.Shelter`, dev.32.1+) | `services/combat.md` |
| Server windows (`ServerUi`), server-checked choices and secret fields | `services/server-ui.md` |
| dev.32.13+: entries in the game's own key-hint bar (`Ui.GameHints`), marks on the game's own compass (`Ui.GameCompass`) | `services/game-hud.md`; [api-ui.md](api-ui.md#the-games-key-hint-bar-and-compass-dev3213) |
| dev.32.15+: rows on the game's own screens (`Ui.GameScreenRows`: value rows with a next value, action rows; the Flame Altar's pages) | `services/game-screen-rows.md`; [api-ui.md](api-ui.md#rows-on-the-games-own-screens-dev3215) |
| Floating damage numbers (`Ui.DamageNumbers`: change text/colour, hide globally or per hit, read `Live` positions and age) | `services/damage-numbers.md`; [api-ui.md](api-ui.md#floating-damage-numbers) |
| Enemy health bars & badges (`Ui.EnemyBars`: hide globally or per enemy, read live `ScreenPosition` / `CanvasPosition` anchors) | `services/enemy-bars.md`; [api-ui.md](api-ui.md#enemy-health-bars) |
| The player's own HUD bars (`Ui.PlayerBars`: where health, mana, stamina and focus are drawn, tick spacing, the HUD's focus-full cue) | `services/player-bars.md`; [api-ui.md](api-ui.md#the-players-own-hud-bars) |
| The game's "special ability full" notification (`Abilities.SpecialAbility`: observe, fire; weapon glow and sound) | `services/special-ability.md`; [api-ui.md](api-ui.md#the-players-own-hud-bars) |
| Notices on a player's screen, places and place-change events | `services/notices.md`, `services/places.md` |
| Villager combat, bodies and moves | `services/villager-combat.md`, `services/villager-bodies.md`, `services/villager-moves.md` |
| Names for players (`DisplayName`, dev.31.35+) | `modding/display-names.md` |

dev.32 and its patches (pages in the repository's `docs/kiln/`; mod API 0.2.33 in dev.32, 0.2.37 in dev.32.9):

| Question | Page |
|---|---|
| Make a pet; give, summon, order, revive it (`Kiln.Pets`, `PetBlock`) | `modding/pets.md`, `services/pets.md` |
| Make a taming: steps, costs, refunds, a pet at the end (`Kiln.Taming`, `TamingBlock`); the game's own taming | `modding/taming.md`, `services/taming.md` |
| Exact costs with receipts (`ItemCosts`, `ItemSelection`, `CostReceipt`) | `modding/item-costs.md`, `services/item-costs.md` |
| NPC dialogue: greeting picks, farewells, the menu's own line, talk pages (`Npcs.Farewells`, `MenuLine`, `MenuSay`, `Topics`) | `modding/npc-dialogue.md`, `services/npc-speech.md` |
| Gear rules: `gear` and `gearRules`, the registry front-end, `front-ends.off` | `modding/gear-rules.md`, `services/content.md` "Gear rules on the registry" |
| Terrain overlays, and the baked tiles (tools only; `terrain.baked` off) | `modding/terrain-tiles.md`, `services/terrain.md` |
| All data registries, client-owned and Gate kinds (including storage, materials, spawns and the later movement and client-look registries) | `modding/registries/README.md` "Every registry", and each page linked from its tables |
| One read-only view over every registry and resource type (`RegistryViews`) | `modding/registries/views.md` |
| `Registries.Reauthor`, the edit cap per call, ids of random loot tables | `modding/registries/README.md` "C# authoring", `modding/registries/randomLoot.md` |
| What survives a game update: the stable, advanced and native tiers | `modding/tiers.md` |
| Effect replay of ShroudForge and EML packages; the hosted journal | `modding/registries/README.md` "Effect replay", `shroudforge-compat.md` |
| Analyzer hints that name a registry field (KILN124, KILN125), KILN122, KILN123 | `modding/analyzers.md` |
| World-map clicks, a right-click menu on the map, map actions with your permission check, the map view (`Kiln.Map`, kiln#154; dev.32+); dev.32.12+ the game's own marker under the cursor (`MapView.GameMarker`); the explored map (fog), more zoom steps, hiding/re-typing/showing the game's own map markers (dev.32.13+) | `services/map.md` |
| Live writes, holds, actions, keys, transactions and client requests through the Gate (`Kiln.Gate`); built for the Gate (`"gate": 1`, generation 1); removal, revert and the journal | `services/gate.md`, `network.md` "The Gate in multiplayer" |
| A registry of your own that other mods edit (`registries/<name>.json`, `Registries.Declare`, `ChangeDeclared`); Kiln's `kiln:rarityRolls`, `kiln:lootTables`, `kiln:stationMenus`, `kiln:playerRules`, `kiln:gemSockets` | `modding/registries/declared.md` |
| Running-world state through the Gate | `services/worldstate.md` |
| dev.32.2+: personal map pins, saved with the character | `services/pins.md` |
| dev.32.2+: mod windows in the game's look, tokens, UI scale, text styles, game art, controller glyphs, the widget set (`ActionButton`, `ValueSlider`, `UiScrollList`, ...), settings forms and action buttons in the Kiln menu | `modding/game-look-ui.md`; mod icons `modding/mod-icons.md`; the player's menu `kiln-menu.md` |
| dev.32.37+: your mod's icon (or Kiln's mark, or any image) in a game-look window's title row: `UiWindowOptions.TitleMark`, `UiScreenOptions.TitleMark`, `UiTitleMark` | `modding/game-look-ui.md` |
| dev.32.9+: a mod window that looks exactly like Kiln's pages: `UiKit` (book and inspector split, `BookHead`, `InspectorTop`, `Divider`, `Pair`, `Hit`, `Tile`, `EmptyState`), `ModIcons.Image`, `UiGameArt.Image` | `modding/ui-kit.md` |
| dev.32.9+: change a hit's damage (`Combat.OnDamageCalculated`, `DamageCalculation`, `DamageByType`) | `services/combat.md` "Damage calculation"; sample CritMultiplies |
| dev.32.9+: attack speed per weapon category and the game's combo hand-overs (`GameComboSpeed`) | `modding/action-speed.md`, `services/combat.md`; sample WeaponSpeeds |
| dev.32.9+: talent changes through the player's own input (`ClientSkills`, hosted worlds only) | `services/skills.md` "From the local player's client"; sample TalentLoadout |
| dev.32.14+: capture the game's picture into a texture of your own (`Render.CreateTexture`, `RenderTexture.Capture`, read-back), draw an image on a plane in the world (`WorldDraw.Image`) or over four corners (`RenderDraw.ImageQuad`) | `services/render-textures.md`; [api-ui.md](api-ui.md#render-textures-and-world-images-dev3214) |
| dev.32.14+: highlight nodes on the game's skill-tree page, read where they show, glide its view (`SkillTreeCanvas`, client only) | `services/skills.md` "The game's skill-tree page" |
| dev.32.16+: a tool that takes keys, buttons and the wheel while it is used, keeps the hotbar on its slot and the attack buttons from swinging (`ToolInput`, client only); native plugins: kiln.client.game_input v2 `hold` | `ui.md` "Tool input sessions"; `services/client-game-input.md` "Holds" |
| 1.0+: effects on worn gear: what a player is seen in and the open wing (`Visuals.Seen`, `SeenGearChangedEvent`), blocks and parries (`HitBlockedEvent`, `AttackParriedEvent`), one certain piece by name or id (`SeenGear.Is`, `ItemId.Is`, `Items.IdsOf`), an item's class (`Items.ClassOf`, `itemClass`), `Combat.BodyMaterial` | `modding/worn-effects.md`; `services/combat.md` "Blocks and parries"; `services/items.md` "The class of an item" |
| dev.32.30+: visual overrides, transmog, hidden slots, and local preview (`Kiln.Visuals`: `Visuals.Set`, `Visuals.SetLocalPreview`, `VisualSlot`, `VisualOverride`), character preview rotation (`UiCharacterPreview.Rotation`), native backpack scrolling (`ui.backpack_scroll`) | `services/visuals.md`, `ui.md`, [api-ui.md](api-ui.md#visual-overrides-and-transmog-kilnvisuals-dev3230), [backpack scroll](api-ui.md#native-backpack-scrolling-dev3230) |
| dev.33.17 (experimental, KILNX037): character looks by name (`Appearance.Of` / `Set`, `CharacterLook`, `CharacterCatalog`, `CharacterLookChangingEvent` at join, barber and mod changes), mod hairstyles kept in Kiln's look layer, body slot tints (`VisualSlot.Skin`, `Hair`), server character profiles by name; sample CharacterLooks | `services/appearance.md`, `services/visuals.md`, `services/server-characters.md` |
| dev.33.18 (experimental, KILNX037): body shape (`CharacterBody`, `BodyShape`, `CharacterLook.Shape`: drawn size on Kiln clients, server colliders, step height and the local camera), custom body parts on the player rig (`BodyPartBlock`, `BodyPartSlot`, `CharacterLook.Parts`, `VisualSlot.BodyHead` to `BodyFeet`), mod colours, presets ("races") and hairstyle colours, unlock rules and previews as blocks (`CharacterColorBlock`, `CharacterPresetBlock`, `LookUnlock`), native character creator/barber tabs, 3D draft preview and lifecycle events (`CharacterEditor`, `EditorTab`, `CharacterEditorOpenedEvent` / `FinishedEvent`), server character profiles with `parts` and `shape`; sample CharacterLooks (`blocks/races.json`, body parts, an editor tab) | `services/appearance.md`, `services/character-editor.md`, `services/visuals.md`, `services/server-characters.md`, `modding/cosmetics.md` |
| dev.32.30+: summon/totem ownership (`EntitySpawnedByOwnerEvent`, `Spawn.OwnerPlayerOf`), unified hit cause (`Abilities.CauseOf`, `HitCause`), unheld `EntityDamagedEvent` (`ImpactId`, `ProgramId`, `DamageByType`, `OwnerPlayer`), `EntityHealEvent` overheal (`HealthAfter`, `EffectiveAmount`, `Overheal`) | `services/spawn.md`, `services/abilities.md`, `services/combat.md`; [api-world.md](api-world.md#summon-ownership-hit-cause-and-unheld-combat-events-dev3230) |
| dev.32.30+: gem damage attribution (`GemDamageEvent`, `Gems.Attribute`, `Gems.AttributeHit`, `Gems.EnableClientDamageAttribution`, `kiln:gemdmg`) | `services/gems.md`; [gameplay.md](gameplay.md#gems-and-the-shroud-forge-kilnabilities-dev2911) |
| dev.32.30+: linked-chest Shroud Forge & Flame Altar costs (`CraftSourceOptions.Gems`, `CraftSourceOptions.Altar`) and in-place equips from storage (`EquipOptions.InPlace`, `Items.InPlaceEquipsAvailable`) | `services/stations.md`, `services/gems-forge.md`, `services/items.md`, `services/player-storage.md`; [api-items.md](api-items.md#crafting-from-linked-containers-306-mod-api-0215) |
| dev.32.30+: cloned crop drop tables (`Drops.AddLike` + clearing copied vanilla entries at `GameStart`), forward template clone refs, `copyComponents` and `growArrays` (`GameDataClone`, `GameDataArrayGrow`) | `modding/registries/drops.md`, `services/gamedata.md`; [data-packs.md](data-packs.md#new-items-and-recipes-add) |
| dev.32.37+: death loot level and tier (`EntityDropsEvent.LootLevel`, `LootNode`, `LootTier`, `LootTiers`, `Filled`; `CreatureRef.Loot.Level`, `.Node`, `.Tier`): a creature's death container takes the area's tier group (and the creature's level) unless set | `services/combat.md` "What a container fills with", `services/creatures.md`; [api-events.md](api-events.md) |
| Capability rows and the reason an API is unavailable | `services/caps.md` |

The following pages cover dev.33.

| Question | Page |
|---|---|
| Extra Character tab slots (`Items.RegisterEquipmentSlot`, `ExtraEquipmentChangedEvent`) | `modding/inventory.md` under Extra equipment slots, `services/player-storage.md`, [api-items.md](api-items.md) |
| Cosmetic slots and a cosmetic glider (1.0+: `Visuals.SetSlotLook`, `Visuals.AddGliderSlot`, `CosmeticSlot.Glider`, `PlayerGlideEvent.ShownGlider`) | `services/visuals.md` under Show an extra slot's item, `modding/cosmetics.md` under A cosmetic glider |
| Cloaks (1.0+: `CosmeticSlot.Cloak`, `ArmorSlot.Cloak`, `Visuals.CloakSlot`, `ExtraEquipmentSlot.EquipWorn`) | `modding/cosmetics.md` under A cloak |
| Hover and momentum profiles (`kiln:movementProfiles`) | `modding/registries/declared.md`, `services/creature-control.md` |
| Rigid models on animated creature and pet joints (`CreatureVisualBlock`, `CreatureVisuals.Points`) | `modding/creature-attachments.md`, `modding/creature-points.md` |
| Controlled creatures, scripted ground/flight movement, named attachment points, visual bounds, gaits, and ride seats (`Attachments`, `RideSeats`, `ActorAnimations`, `OwnedEntityRecords`) | `modding/controlled-creatures.md`, `services/attachments.md`, `services/ride-seats.md`, `services/creature-control.md`, `services/playeranim.md`, `services/character-data.md` |
| Player action holds, server input samples, and per-slot gear visibility | `services/player-state.md`, `services/players.md` |
| Body placement checks (`Queries.CheckBodyPlacement`, `Queries.RevalidateBodyPlacement`) | `services/queries.md` |
| Native command registration (`kiln.chat.commands`) and EMF commands in Kiln.Chat | `services/chat.md`, `commands.md`, `emf.md` |

dev.32+ samples: PetsSample, TamingSample, HungryCrafter, RegistryEdits, SpellRegistry, MapActionsSample.
dev.32.9+ samples: CritMultiplies, WeaponSpeeds, TalentLoadout.
dev.32.15+ samples: AltarRows.

More pages for dev.33 and late dev.32 features (repository `docs/kiln/`):

| Question | Page |
|---|---|
| The player's body: parts, bones, clips, proportions (33.34+) | `modding/player-body.md`, `modding/character-bones.md` |
| A villager who fights from range or casts; a villager's walk; creature AI and behaviour blocks | `modding/ranged-villagers.md`, `modding/villager-walk-and-travel.md`, `modding/npc-ai.md` |
| Change a living creature's model; creature attack speed; a glow on a held weapon | `services/creature-model.md`, `modding/creature-attack-speed.md`, `modding/held-weapon-glow.md` |
| Model particles; a live picture on a rectangle in the world; faces in the world | `modding/model-presentation.md`, `modding/scene-textures-and-surfaces.md`, `services/world-faces.md` |
| A minimap, pan limits; windows that keep their corner; DualSense rumble and touchpad | `modding/map-views-and-pan.md`, `modding/ui-layout-and-client-views.md`, `modding/windows-content-and-controller.md` |
| Staff spell events; explosions and the grappling hook; air currents; darker nights | `modding/spell-events.md`, `modding/blast-and-grapple.md`, `services/air-currents.md`, `services/nightlight.md` |
| Rule zones, loot chests, the game's tamed animals | `services/rule-zones.md`, `services/loot-chests.md`, `services/animals.md` |
| Prop boxes, creature attachments; a mod's target for the building cursor; the hammer's material | `modding/prop-geometry-and-attachments.md`, `services/client-build-cursor.md`, `services/gameplay-hammer.md` |
| Ship a `.kiln`; read your own mod's files; one name and text for one game item; where Kiln keeps files | `modding/packages.md`, `modding/mod-files.md`, `modding/registry-and-world-identities.md`, `files.md` |
| Mod configs; permissions; settings a server locks for its players | `config.md`, `permissions.md`, `server-locked-settings.md` |
| Put the finished mod on a dedicated server (the server owner's steps: rented, Windows, Linux) | `dedicated-servers.md` ("Mods on the server") |
| One page per registry (`items`, `buffs`, `creatures`, `loot`, `perks`, `lore`, ...) | `modding/registries/intro.md`; the other pages in that folder carry the registry's name |
| Other engines' mods (EML, EMF, ShroudForge, Greeneye, SET) | `engines.md`, `engines/greeneye.md`, `engines/flame.md`, `engines/enshwick.md`, `engines/shroudtopia.md`, `set.md`, `emf-lua.md` |

Sample mods: Hello, SampleLib, SampleConsumer, SampleTests, BigStacks, NewItems, SpellTweaks, CreatureTweaks, EliteVukah, FireNova,
ImpactSample, AssetSample, ModelSample, SoundSample, VfxSample, SkillTreeSample, quests-sample, NpcSample, Schematics, MenuButtons, UiSample,
NetSample, Claims. dev.20+: UiBlocks, WorldPrograms and the block templates in [setup.md](setup.md).


Other author samples in `mods/samples/` (use `kiln_examples` to search them by task): AbilityBlocks, BaseStorage, BigCan,
CameraSample, CharacterLooks, CosmeticSample, CreatureBlocks, DebugCounter, FrostboltBlock, FurnitureBlocks, ItemBlocks, ItemFallback,
LightsOut, LootBlocks, MarkersSample, MaterialSample, MaterialTweaks, MenuBlocks, ModelPhysics, NpcBody, Paperwing, QuiverSample,
RenderSample, ReplWatch, RoomyBases, RuleVukah, RulesSample, SampleFaulty, ShaderSample, SkillCosts, StationBlocks,
SurfaceSample, SurvivorBeds, TypedFields, VillagerRoutine, WorkshopRegistry, WorldRules.

Format references (pages in the repository's `docs/kiln/`; `kiln_schema` returns the matching schemas):

| Format | Page |
|---|---|
| Mod manifest; native plugin manifest | `modding/schemas/kiln.mod.md`, `modding/schemas/native.md` |
| Blocks; VFX blocks; tamings | `modding/schemas/kiln-blocks.md`, `modding/schemas/kiln-vfx.md`, `modding/schemas/kiln-taming.md` |
| Data packs; talent trees; quests; mod values | `modding/schemas/content-pack.md`, `modding/schemas/skills.md`, `modding/schemas/kiln-quests.md`, `modding/schemas/kiln-mod-values.md` |
| Assets; cook recipes; Impact natives | `modding/schemas/assets.md`, `modding/schemas/cook.md`, `modding/schemas/impact-natives.md` |
| Boot ECS programs; player states; deferred NPC bodies; model physics | `modding/schemas/kiln-programs.md`, `modding/schemas/player-states.md`, `modding/schemas/npc-bodies.md`, `modding/schemas/physics.md` |
| Schematics; modpacks | `modding/schemas/kschem-header.md`, `modding/schemas/kiln-modpack.md` |
| Publishing config; release binding | `modding/schemas/kiln-publish.md`, `modding/schemas/kiln-release.md` |

For native authors, `services/README.md` explains the service ABI and lifecycle, `services/boot.md` the boot generation,
and `services/types.md` the reflected type tables. Loader integrations are in `services/eml-archive.md`,
`services/eml-startup.md`, `services/eml-values.md`, `services/engine.md` and `services/launch.md`. Kiln's internal
engine-call review checklist (`services/engine-call-recipes.md`) and pacing implementation (`services/pacing.md`)
are framework-maintainer material, not mod entry points. Debugger acceptance evidence is in `modding/debugging-windows-matrix.md`.

Kiln's reverse-engineering notes are for its own developers. Mods never need them. Don't copy addresses or offsets into mod code.
