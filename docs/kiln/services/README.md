# Writing a Kiln service

Kiln can hold a capability off until a real-game test. The core's list (`native/core/gates/*.json`) holds only the
release policy's `kiln-sfi.sf18`. Since 0.2.0-dev.32.6 a game build's record can also hold single features on that build,
with a reason players read ([sigport.md](../sigport.md#holds)). Each release's notes list what a real game has not
confirmed under "Not yet seen in a real game".

A service is one capability (teleport, items, chat, ...) with three layers. Which services and features a build has
available is generated from a boot's `capabilities.json`: [../status.generated.md](../status.generated.md). The template is `example`:

| Layer | Where | Template |
|---|---|---|
| Symbols | `sigdb/symbols/server.d/<svc>.json` (merged with `server.json` at boot) | `sigdb/symbols/server.json` |
| C table | `native/core/abi/services/kiln_<svc>.h` | `kiln_example.h` |
| Native | `native/services/<svc>/` → `kiln/services/kiln-<svc>.dll` | `native/services/example/` |
| Managed | `managed/services/Kiln.<Svc>/` → `kiln/host/Kiln.<Svc>.dll`, shared by all mods | `managed/services/Kiln.Example/` |
| Test mod | `mods/tests/<svc>-test/` (prints `PASS`/`FAIL` lines) | `mods/samples/Hello/` |

## Service pages
| Page | What |
|---|---|
| [abilities.md](abilities.md) | kiln.abilities: scripted abilities, per-cast tweaks of the game's spells, Kiln natives for Impact programs, action sequences |
| [assets.md](assets.md) | kiln.assets: mod resources, overrides, icons and retextures |
| [attachments.md](attachments.md) | kiln.attachments: server-world carry, offsets, and relation lifecycle |
| [attributes.md](attributes.md) | The game's 307 attributes: the `GameAttributes` catalog and `AttributeId`, `Stat.Of` for any of them, `Player.Attribute` (kiln.attributes) and the Attributes screen (`Player.Attributes`), since 0.2.0-dev.32.37 |
| [audio.md](audio.md) | kiln.audio / Kiln.Audio: sounds, music, voice-over and narration |
| [build.md](build.md) | kiln.build: world edits the game saves and replicates |
| [build-blocks.md](build-blocks.md) | kiln.build / Kiln.Build: block queries and controlled breaking (since 0.2.0-dev.30.6) |
| [caps.md](caps.md) | kiln.caps / Capabilities: what works here, and why not (in-core; every service has a row) |
| [character-data.md](character-data.md) | Character data: per-character mod data, and what travels with a character |
| [chat.md](chat.md) | kiln.chat: chat lines and commands |
| [combat.md](combat.md) | kiln.combat: health, damage, healing, kills, god mode and combat events; action speed per weapon category (`kiln.combat.speed`) and damage calculation (`kiln.combat.damage`, since 0.2.0-dev.32.9) |
| [content.md](content.md) | kiln.content: registries and data packs |
| [damage-numbers.md](damage-numbers.md) | kiln.ui.damagenumbers / `Ui.DamageNumbers` (Kiln.Ui, client): change text and colour of floating damage numbers per hit, hide game damage numbers globally or per hit, and read live numbers (`ScreenPosition`, `AgeSeconds`, metadata) |
| [enemy-bars.md](enemy-bars.md) | kiln.ui.enemybars / `Ui.EnemyBars` (Kiln.Ui, client): hide Enshrouded's overhead hostile health bars and level badges globally or per entity without touching player settings, and read live `ScreenPosition` / `CanvasPosition` anchors per enemy |
| [player-bars.md](player-bars.md) | kiln.ui.playerbars / `Ui.PlayerBars` (Kiln.Ui, client): the local player's own HUD bars (health, mana, stamina, focus): their rectangles in canvas units and window pixels, visibility, value and max; per-bar tick spacing; the HUD's own focus-full cue (since 0.2.0-dev.32.37) |
| [special-ability.md](special-ability.md) | kiln.special_ability / `Abilities.SpecialAbility` (Kiln.Abilities): observe the game's own "special ability full" notification (the weapon glow and its sound) and fire it for an entity, changing no game state (since 0.2.0-dev.32.37) |
| [creatures.md](creatures.md) | kiln.creatures: one creature's values, variants, AI events, commands and arsenal rules |
| [engine.md](engine.md) | kiln.engine: which exact game build runs (`identity`, `gate_stats`) against per-build engine profiles (`sigdb/engine/`); the Kiln-internal kiln.internal.engine table (engine reads and the engine's own write gate) for Kiln's own services |
| [gamedata.md](gamedata.md) | kiln.gamedata: spells, abilities, creatures and their attacks as data |
| [gems.md](gems.md) | Gems: how a gem works, changing one with a data pack, the `Gems` read API and gem events; with [gems-new.md](gems-new.md) (new gems, `Gems.Register`), [gems-forge.md](gems-forge.md) (forge actions from code) and [gems-sockets.md](gems-sockets.md) (sockets on rings, armour, shields) |
| [gameplay.md](gameplay.md) | kiln.gameplay: player/world interaction events and protection zones |
| [hooks.md](hooks.md) | kiln.hooks v2: one registry for every hook |
| [items.md](items.md) | kiln.items: items in inventories |
| [knowledge.md](knowledge.md) | kiln.knowledge: the game's knowledge, the vanilla journal, dialogue events, the client veto |
| [client-building-input.md](client-building-input.md) | kiln.client / BuildingInput: the local player's building input (select, place, remove, undo, dismantle) on game client 26430625, hooked at the first request (since 0.2.0-dev.30.3) |
| [game-hud.md](game-hud.md) | kiln.ui.gamehud / `Ui.GameHints`, `Ui.GameCompass` (Kiln.Ui, client): a mod's entries in the game's own key-hint bar (key cap or controller glyph and a label, per screen and condition) and its marks on the game's own compass (since 0.2.0-dev.32.13), and moving, hiding and scaling the game's HUD parts (kiln-core since 0.2.0-dev.33.1; Kiln.Ui's reading, hiding and arranging of them is described in ui.md) |
| [game-screen-rows.md](game-screen-rows.md) | kiln.ui.screenrows / `Ui.GameScreenRows` (Kiln.Ui, client): a mod's rows on the game's own screens drawn with its own widgets, value rows (label, value, optional next value) and clickable action rows, before or after the game's; screens are sigdb data (the Flame Altar's main and upgrade pages today) (since 0.2.0-dev.32.15) |
| [markers.md](markers.md) | kiln.markers / Kiln.Markers: markers on the game's map, Kiln's compass strip and world labels, following an entity, server markers to players with Kiln |
| [pins.md](pins.md) | kiln.pins v1: read/create/remove the current player's own character map pins, copied snapshots and sampled per-tick events; client only, writes at Pre; C# `Markers.Pins` (Kiln.Markers) and the Gate kind `personalPins` |
| [places.md](places.md) | Places (Kiln.Blocks): the game's named places at a position, and `PlaceChangedEvent` (since 0.2.0-dev.31.35, mod API 0.2.32) |
| [map.md](map.md) | kiln.map / Kiln.Map: the world map's view (centre, zoom, screen and world), clicks on it with the marker under the cursor, Kiln's right-click menu entries, map actions (an entry's server half with its permission check) |
| [net-steam-messages.md](net-steam-messages.md) | kiln.net / SteamMessages: Steam peer-to-peer messages on leased Steam channels, each lease its owner's (since 0.2.0-dev.30.3; C# mods opt in with `"steamMessages": true`) |
| [npcs.md](npcs.md) | Friendly NPCs and quests in the game's own UI |
| [npc-speech.md](npc-speech.md) | kiln.npcspeech / Kiln.Npcs: a mod's lines in the game's speech bubble over a friendly NPC (`Npcs.Say`, `Npcs.Speech` Suppress / Replace), host-decided, shown by Kiln clients (since 0.2.0-dev.31.16, mod API 0.2.23); since 0.2.0-dev.32 picks per greeting, farewells, the dialogue menu's own line, replies and talk-page topics (`Npcs.Farewells`, `MenuLine`, `MenuSay`, `Topics`) Guide: [modding/npc-dialogue.md](../modding/npc-dialogue.md). |
| [notices.md](notices.md) | Notices: short messages on a player's screen from the server, Kiln's toast (solo, co-op host and joined Kiln players; chat for the others; since 0.2.0-dev.31.33, mod API 0.2.30) |
| [loot-chests.md](loot-chests.md) | Loot chests (Kiln.Blocks): one chest instance filled from a policy of its own (loot table or entries, slots, gear level and rarest rarity, refill timer) and optionally locked behind an item the server takes once per unlock; kept with the chest in the world's data (since 0.2.0-dev.32.16) |
| [survivors.md](survivors.md) | kiln.survivors: recruit roster survivors, give their summon tool, summon them into a base, assign beds (since 0.2.0-dev.31) |
| [animals.md](animals.md) | `Animals` (Kiln.Creatures, since 0.2.0-dev.32.37): the game's tamed farm animals and pets: their needs (the hungry icon), feeders, beds and homes; `Reset` (what picking one up and putting it down does to its searches and links), `AssignBed`, `UnassignBed`, `SetHome` |
| [pacing.md](pacing.md) | kiln.pacing: where the game waits, and its task pools |
| [player-state.md](player-state.md) | Player state and actions |
| [player-storage.md](player-storage.md) | Kiln.Items: persistent storage for every player (a quiver, a spellbook, an extra bag) that is not part of the backpack (since 0.2.0-dev.30.7, mod API 0.2.16) |
| [playeranim.md](playeranim.md) | kiln.playeranim / PlayerAnimStates: mods' states in the player's animation graph, merged at boot, the same on the server and every client |
| [villager-moves.md](villager-moves.md) | villager combat's animation side: the player's combat machines merged into the villager graph (kiln.playeranim), the move sets per fight style (VillagerMoves) |
| [villager-bodies.md](villager-bodies.md) | villager combat bodies and the villager death guard: which villagers can fight in a start, what their template gets, how Kiln keeps a fighting villager alive (since 0.2.0-dev.31.33) |
| [players.md](players.md) | kiln.players: who is on the server |
| [progression.md](progression.md) | kiln.progression: levels, experience, skill tree, skill points |
| [quests.md](quests.md) | Kiln.Quests: the quest engine behind the game's own quest UI |
| [replication.md](replication.md) | kiln.repl / Kiln.Replication: the network inspector: what the server sends each player (counters, watches on one entity, captures), read only |
| [registry.md](registry.md) | kiln.registry / kiln.registry.live: Kiln-owned data fields, staged edits and explicit live changes with compare-before-write/revert |
| [ride-seats.md](ride-seats.md) | RideSeats coordinates one driver, a guarded attachment, and operator exit |
| [rules.md](rules.md) | Kiln.Rules: what players may do, and what it costs them |
| [air-currents.md](air-currents.md) | Kiln.Rules air currents for open gliders (since mod API 0.2.80, 0.2.0-dev.33.37) |
| [rule-zones.md](rule-zones.md) | Rule zones and altar classes (Kiln.Rules): areas with switchable rules (no building, no terraforming, no glider, no respawn here, visitors only), exemptions by group, the smallest zone deciding, kept with the world; a Flame Altar's class gating fast travel to it (since 0.2.0-dev.32.16) |
| [saves.md](saves.md) | kiln.saves: save events and persistent mod data |
| [server-characters.md](server-characters.md) | Server characters and character profiles on a dedicated server: each character's own progress on one world, what the first join copies, the built-in and your own profiles, admin commands (off by default) |
| [screen.md](screen.md) | kiln.screen / ScreenEffects: full-screen effects |
| [nightlight.md](nightlight.md) | kiln.nightlight / NightLight, ClientNightLight (Kiln.Vfx): how dark the night is drawn, torches aside (since 0.2.0-dev.33.34, mod API 0.2.79) |
| [settings.md](settings.md) | kiln.settings: the server's game settings, live |
| [skills.md](skills.md) | kiln.skills: the game's skill tree for mods, and Kiln talent trees |
| [spawn.md](spawn.md) | kiln.spawn: create and destroy entities from templates (creatures, item drops, props) |
| [steamguard.md](steamguard.md) | kiln.steamguard / SteamGuard: the achievement guard (game client only, experimental) |
| [surfaces.md](surfaces.md) | kiln.surfaces: building surfaces |
| [tasks.md](tasks.md) | kiln.tasks: Kiln-owned worker threads for off-tick work (`submit`/`cancel`/`status`/`release`/`drain_owner`), states, quiescence, AFTER_STEP sessions, exit and the `tasks.pool` capability |
| [terrain-tool-carving.md](terrain-tool-carving.md) | Terrain-tool removal: per-tool material filters, terrain-only carving and native mining yields (since 0.2.0-dev.30.5) |
| [time.md](time.md) | kiln.time: time of day and weather |
| [tool-actions.md](tool-actions.md) | kiln.tools: declarative terrain actions, native authority checks, capabilities and resident lifecycle (since 0.2.0-dev.30.5) |
| [tool-payment.md](tool-payment.md) | Terrain-tool placement: pool-item costs, normal building supplies and exact native undo refunds (since 0.2.0-dev.30.5) |
| [tools.md](tools.md) | Building tools: typed tool/brush/pool blocks, owned material observations and presentation qualification limits (since 0.2.0-dev.30.5) |
| [types.md](types.md) | kiln.types: the game's types, systems, events and components by name |
| [ui-layout-and-client-views.md](ui-layout-and-client-views.md) | Kiln.Ui (0.2.0-dev.33.3): remembered window corners and the saved placement before showing, the hardened title state behind `UiWindow.Title` / `TitleNote`; the joined client's views and recipe-list marks (not in this version) |
| [ui.md](ui.md) | kiln.ui, native side: window size constraints, the main menu's footer line, overlay images, looks and fonts, drag and drop, docking, popup panels and slot subscriptions (the managed guide is [../ui.md](../ui.md)) |
| [ui-native.md](ui-native.md) | kiln.ui.native / `Ui.NativePanel` (Kiln.Ui, client, since Kiln 1.0): callbacks inside chosen parts of the game's own UI on `[ClientMainThread]`, native game widgets, automatic widget/key-hint/keyboard clean-up, draw order, and native recorded draw lists with zero C# calls per frame |
| [vfx-cook.md](vfx-cook.md) | VFX blocks: the builder |
| [vfx.md](vfx.md) | kiln.vfx / Kiln.Vfx: play any VFX from code |
| [world-progress.md](world-progress.md) | World progress: the world's flame, difficulty, spires, shrines, bosses, chests and a character's quests |
| [world.md](world.md) | kiln.world: ECS programs, entity and component access, teleport; `template_component` reads the entity's template value (since 0.2.0-dev.32.9) |
| [worldtables.md](worldtables.md) | kiln.worldtables: the game's shared building-material tables |

### Service pages added in dev.28
Each dev.28 package adds the page of its service here (sorted by page name); a service that existed before keeps its
row above and grows its own page.

| Page | What |
|---|---|
| [../ui.md](../ui.md#values-in-the-games-own-ui-dev28) | kiln.ui.values / `Ui.Values` (in-core, client): values in the game's own UI, tooltip lines in Kiln's Item details window, the slots of each UI frame; the player-UI stage for 09 |
| [queries.md](queries.md) | `Kiln.Queries`: voxel rays, ground below a point, voxel line of sight, entity origins in a sphere or box; the shared ray budget |
| [terrain.md](terrain.md) | `Kiln.Terrain`: bounded terrain overlays (a vein, a mound, a tunnel) applied once per world with a ledger of owned blocks, terrain damage blasts, and biome reads (`Biomes`, `terrain.biome_map`); managed only, over kiln.build and kiln.assets. Guide: [modding/terrain-tiles.md](../modding/terrain-tiles.md). |
| [boot.md](boot.md) | kiln.boot (in-core): `Mod.OnBoot`'s one generation per process; the table, the collector contract (bind, prepare, destroy), `activation_fault`, exit code 0x4B01, `state/boot.json` |
| [creature-control.md](creature-control.md) | kiln.creature_control / CreatureControl: the one broker that owns a controlled creature body's AI-off layer and SteeringAgent; leases for pets, mounts, vehicles and NPC brains |
| [systems.md](systems.md) | `Kiln.Systems` / kiln.world v4: Before, After and Replace on the game's own ECS programs, per slice or per entity; entity views, write events, attribute formulas |

### Service pages added in dev.29

| Page | What |
|---|---|
| [decisions.md](decisions.md) | kiln.decisions / kiln.window_clock: refusing a death (`EntityDyingEvent`), a walk-over pickup (`ItemPickingUpEvent`), an equipment input (`PlayerEquippingEvent`) and a player's piece placement (`PiecePlacingEvent`), each ending in one `DecisionCompletedEvent`; the native death guard and the native adapters' verdict route |
| [stations.md](stations.md) | kiln.stations / `Stations`, `Bases` (Kiln.Blocks): the production stations of a base, its Magic chests, and the game's own fill from chests, stop, resume and select for code; station events |

### Service pages added in dev.31

| Page | What |
|---|---|
| [camera.md](camera.md) | kiln.camera / `Kiln.Camera`: maintained stock-mode locks, render-only paths, follow profiles, lens and shake, final visual snapshots and projection helpers (since mod API 0.2.17) |
| [client-crosshair.md](client-crosshair.md) | kiln.client.crosshair / `Crosshair` (Kiln.Client): a read-only copy of the game client's own crosshair hit (hit or miss, position, normal, distance, entity, voxel material) with session, step, sequence and age; any thread (since mod API 0.2.22) |
| [client-game-input.md](client-game-input.md) | kiln.client.game_input / `GameInput` (Kiln.Client): the local player's game actions after the game resolved its input, pressed or released for one input step, repeated at an interval, or played from a mod's code with results (holds, releases, a direction, the hotbar slot; since 0.2.0-dev.33.18); menu, Kiln-UI and focus gates (focus opt-out per mod); stale presses cleared by Kiln (since mod API 0.2.28) |
| [mod-values.md](mod-values.md) | `Kiln.ModValues` / kiln.mod-values: mods' own per-character counters, currencies and experience with levels; server ledger saved with the character, the owner's synced copy, carried progress |
| [server-ui.md](server-ui.md) | `Kiln.ServerUi` / `kiln:server-ui` (Kiln.Blocks): windows a server mod offers its players, drawn in the Kiln menu's Server section; every message checked on the server, masked fields sealed with HPKE to the server's key, sensitive links to the client's (since mod API 0.2.30) |
| [villager-combat.md](villager-combat.md) | `VillagerCombat` (Kiln.Creatures): a mod's orders to villagers with a combat body (escort, hold, watch, attack, stand), the two brains one at a time (kiln.routines' worker skip, kiln.creatures' enemy brain gate), downings and their events (since mod API 0.2.30) |
| [routines.md](routines.md) | kiln.routines / `Routines`, `RoutineBlock` (Kiln.Blocks): villager day plans (windows of the game day with the game's own idle, roam, sit, inspect and sleep tasks), keep-awake, manual commands that suspend a plan until `Resume`, assignments saved with the world |

### Service pages added in dev.32

| Page | What |
|---|---|
| [item-costs.md](item-costs.md) | kiln.item_costs: exact costs from a selected slot, with receipts (since 0.2.0-dev.32). Guide: [modding/item-costs.md](../modding/item-costs.md). |
| [pets.md](pets.md) | Kiln.Pets / kiln.pets (since 0.2.0-dev.32): the pet framework: owned records, bodies through the broker, the native guard and target rule, revive with cost receipts, the owner's view and bar; every behaviour choice is the mod's. Guide: [modding/pets.md](../modding/pets.md). |
| [taming.md](taming.md) | Kiln.Taming (since 0.2.0-dev.32): the taming framework: attempts with exact-cost steps and receipts, replay-safe requests, timeouts, refund policies, tames bound to Kiln.Pets records, and the game's own taming as mechanism (NativeTaming); every policy is the mod's. Guide: [modding/taming.md](../modding/taming.md). |
| [skills.md](skills.md#from-the-local-players-client-unlock-unlearn-reset) | kiln.client.skill_input / `ClientSkills.Unlock`, `Unlearn`, `ResetAll` (Kiln.Skills): one skill request for the local player through the player's own input, as the game's skill screens send it; hosted worlds only (a joined client is refused with reason `session`); the server checks and pays the Runes; one request at a time, confirmed by the hosted world (since mod API 0.2.37) |
| [items.md](items.md#from-a-joined-client-since-020-dev3213) | kiln.items.client / `ClientItems` (Kiln.Items, since 0.2.0-dev.32.13): a game client's own view of inventories (read, find, container names, positions) and the local player's item moves sent through the game's own client request path, so they work on any server; the server checks and runs each move; paced one per 100 ms |
| [worldstate.md](worldstate.md) | worldState through the Gate (`Kiln.Gate`): the running server world's live values and the actions that change them, owned by the mod that asks, journaled and reverted when it goes (since 0.2.0-dev.32) |
| [render-textures.md](render-textures.md) | `Render.CreateTexture` / kiln.render v6 `texture_*` (Kiln.Ui, client): owner-scoped GPU textures filled by captures of the presented frame (once or repeating, budgeted) or, since 0.2.0-dev.33.42, with a mod's own PNG or pixels (`SetPng`, `SetPixels`, `Render.CreateTextureFromPng`), CPU read-back, `RenderDraw.ImageQuad` and `WorldDraw.Image` (an image on a plane in the world); capabilities `ui.render_texture`, `ui.render_texture_upload`, `ui.world_image` (since 0.2.0-dev.32.14) |
| [world-faces.md](world-faces.md) | `Render.CreateFaces` / kiln.render v7 `faces_*` (Kiln.Ui, client): owner-scoped batches of translucent faces in the world (`WorldFace`, `WorldFace.CellSide` for voxel sides), drawn by Kiln's overlay at every frame and tested against the game's scene depth (read at its upscaler pass), with a per-frame face budget; `Render.CreateRings`: circles that lie on the ground, slopes and walls (since 0.2.0-dev.33.27); capabilities `ui.world_faces`, `ui.world_faces.depth` (since 0.2.0-dev.32.16) |
| [client-build-cursor.md](client-build-cursor.md) | kiln.client.build_cursor / `BuildCursor` (Kiln.Ui, client, since 0.2.0-dev.32.16): a mod's session-scoped target (world position and surface normal) for the game's own building cursor: the hammer's shapes and held props are placed there instead of under the crosshair; the server judges the placement as always |
| [gameplay-hammer.md](gameplay-hammer.md) | kiln.gameplay.hammer / `HammerMaterials` (Kiln.Gameplay, server, since 0.2.0-dev.32.16): a voxel material per player for the game's own hammer placements (any terrain or building material the game defines) |
| [visuals.md](visuals.md) | kiln.visuals / `Kiln.Visuals` (since 0.2.0-dev.32.30): entity equipment and glider visual overrides with cross-mod priority layering, client-only local try-on preview, and internal `kiln:visuals` v1 replication |

### Service pages added in dev.33.3

| Page | What |
|---|---|
| [prop-geometry-and-attachments.md](prop-geometry-and-attachments.md) | `GameModelRef` (Kiln.Api), `Build.PropBounds` / `Build.PropsOverlapping` (a prop's model box, props meeting a box) and `CreatureAttachments` (a creature's rigid attachments), kiln.build prop extents and kiln.queries streaming cell coverage; hosted world (a dedicated server has no model boxes). Guide: [modding/prop-geometry-and-attachments.md](../modding/prop-geometry-and-attachments.md). |
| [model-presentation.md](model-presentation.md) | Model particles (kiln.vfx): a game model as a VFX particle that spins, drifts and orbits (`ParticleBlock` model, `Orbit`); equipped character previews on the client; the outline of an invisible player for their own eyes (1.0). The per-play model remains held. Guide: [modding/model-presentation.md](../modding/model-presentation.md). |
| [scene-textures-and-surfaces.md](scene-textures-and-surfaces.md) | `RenderTexture.CaptureWorld` / `CaptureWorldEvery` (the world's picture before the HUD) and textured surfaces in the world tested against the scene's depth (Kiln.Ui, client). Guide: [modding/scene-textures-and-surfaces.md](../modding/scene-textures-and-surfaces.md). |
| [map-views-and-pan.md](map-views-and-pan.md) | kiln.map v5 / Kiln.Map: map canvases (the game's own map drawn into a HUD rectangle, a minimap) and pan limits on the world map; game client, hosted or joined. Guide: [modding/map-views-and-pan.md](../modding/map-views-and-pan.md). |
| [registry-and-world-identities.md](registry-and-world-identities.md) | One game entry's own name and description by exact `RegistryId`, and registry fields a game build never reads (`CapabilityReason.NotApplicable`). Guide: [modding/registry-and-world-identities.md](../modding/registry-and-world-identities.md). |
| [blast-and-grapple.md](blast-and-grapple.md) | `ExplosionSpec.Blockable` (Kiln.Abilities: can guarding block this blast) and `GrappleTargets` / kiln.gameplay.grapple (Kiln.Gameplay: which actors the Grounding Hook may pull). Guide: [modding/blast-and-grapple.md](../modding/blast-and-grapple.md). |
| [creature-attack-speed.md](creature-attack-speed.md) | `CreatureAttackSpeed.Set` / `Clear` (Kiln.Combat): an attack multiplier for one creature's arsenal attacks; players use [ActionSpeed](combat.md#action-speed). Guide: [modding/creature-attack-speed.md](../modding/creature-attack-speed.md). |
| [creature-model.md](creature-model.md) | The model a living creature is drawn with: `CreatureRef.Model` (Kiln.Creatures, server), `CreatureModels.TryGet` and `CreatureModelChangedEvent` (Kiln.Visuals, every game that draws). |
| [prop-model.md](prop-model.md) | The model one placed piece is drawn with, for every player and kept with the world: `PropModels.Set`, `PropModels.TryGet` and `PropModelChangedEvent` (Kiln.Visuals, since 1.0.0). |
| [villager-walk-and-travel.md](villager-walk-and-travel.md) | Walking a villager to a point, and the world's preferred respawn altar (`Players.PreferredRespawnAltar`, `Players.SetRespawnAltar`: one per world, shared by every player); server tick. Guide: [modding/villager-walk-and-travel.md](../modding/villager-walk-and-travel.md). |
| [windows-content-and-controller.md](windows-content-and-controller.md) | Windows client support for mod files (`assets.disk_container`, the Windows 11 default since 0.2.0-dev.33.20) and the wired DualSense: `PadRumble` over USB, its touchpad (`PadInput.OnTouchpad`; `ui.pad_rumble.usb`, `ui.pad_touch`) and its adaptive triggers (`PadTriggers`; `ui.pad_triggers.usb`, `ui.pad_triggers.game`). Guide: [modding/windows-content-and-controller.md](../modding/windows-content-and-controller.md). |

### Service pages added with the character editor (dev.33.17, experimental)

| Page | What |
|---|---|
| [appearance.md](appearance.md) | `Appearance`, `CharacterLook`, `CharacterCatalog` (Kiln.Visuals, `KILNX037`): a character's look by name, Kiln's look layer for mod hairstyles and beards (carried with the character), `CharacterLookChangingEvent` / `CharacterLookChangedEvent` at join, barber and mod changes, server character profiles by name, the byte layout for save tools; body slot tints in [visuals.md](visuals.md#body-slots-since-020-dev3317-experimental-kilnx037) |
| [character-editor.md](character-editor.md) | `kiln.character_editor` / `CharacterEditor` (Kiln.Visuals, client, `KILNX037`): creator and barber lifecycle events, 3D draft preview (`SetPreview` over body-slot `Visuals.SetLocalPreview`, auto-cleared on close), `SetDraft` with vanilla split + new-character sidecar overlay, and native custom tabs (`EditorTab`, swatches, visual tiles with RGBA images, sliders, toggles, buttons) |

### Kiln-internal pages

These describe seams between Kiln's own parts. No mod or plugin can use them.

| Page | What |
|---|---|
| [eml-archive.md](eml-archive.md) | `kiln.eml.archive` v1: the seam of Kiln's interpreter for ShroudForge mods into kiln-eml's startup pass (declarations only) |
| [eml-startup.md](eml-startup.md) | `kiln.eml.startup` v1: the startup handshake between kiln-eml and Kiln's interpreter for ShroudForge mods (kiln-sfi); an early export only |
| [eml-values.md](eml-values.md) | `kiln.eml.values` v1: the typed-value seam of Kiln's interpreter for ShroudForge mods (the mutable graph and the protected Lua-object reader) |
| [engine-call-recipes.md](engine-call-recipes.md) | the format and review checklist of the reviewed engine calls that Kiln's own services make inside a held write gate (`kiln.internal.engine`; [engine.md](engine.md)) |

## Native rules
- `kiln_plugin_main(api, owner, info)`: check `api->abi_version == KILN_ABI_VERSION`, resolve symbols with
  `api->symbol` / constants with `api->constant` / features with `api->feature`, install hooks through `kiln.hooks`
  (below), subscribe ticks, then `api->register_service(owner, name, &table)`. safetyhook is still linked into every
  service: mid handlers take its `safetyhook::Context&`, and hooks on system DLL exports (outside the game exe) use it
  directly.
  Missing pieces: return `KILN_ERR_UNAVAILABLE` (or publish a table whose functions return it). Never crash.
- Sides (since 0.2.0-dev.32.17): a Kiln service that serves only one side says so in Kiln's own code, and the core
  reports it `wrong-side` there instead of `service-missing`. A DLL in `kiln/services/` exports
  `kiln_service_manifest()` (`{"format":1,"sides":["client"],"services":[...]}`, the tables it publishes) and answers
  `KILN_ERR_UNAVAILABLE` on the other side; an in-core service registers with `KILN_SERVICE_ON(..., kClientSide)` or
  `kServerSide` instead of `KILN_SERVICE` (both sides). `native/core/tests/test-caps.sh` checks each manifest against the
  tables its DLL registers. Kiln-internal, not part of the plugin ABI ([caps.md](caps.md#client-only-services-on-a-dedicated-server-since-020-dev3217)).
- The server world and its singletons: `api->server_world()` (0 before the first server-world step) and
  `api->singleton(world, "ServerPlayers")` (exact registered name; tick thread). Use these instead of hooking
  RegisterSingleton yourself (core feature `singletons`, layout from docs/re/players.md).
- Hooks: place them through `kiln.hooks` v2 with `native/core/abi/kiln_hook.hpp` (`kiln::RawHook`, `kiln::MidHook2`),
  not with your own safetyhook calls. One registry owns one detour per game address, orders the links, gives you the
  game's call site with `caller()` (use it instead of `_ReturnAddress()`), and lists every hook in
  `state/hooks.json`. See [hooks.md](hooks.md).
- Other services: look them up in `info->on_ready` (`api->service("kiln.world", 1)`), not in `kiln_plugin_main`.
  `kiln.internal.*` tables resolve only for Kiln's own services ([Kiln-internal tables](#kiln-internal-tables)).
- Capabilities: the core gives your service a row (`kiln.<svc>`) and one per sigdb feature. Report what else it can or
  cannot do through `kiln.caps` (`<svc>.<thing>`; [caps.md](caps.md)), and a session-dependent row as pending before
  the mods load.
- Threads: game state only on the tick thread, in Pre (no world jobs running) or Post (after `WaitWorldJobs`), or
  inside an ECS program update with declared access. Calls from managed mods arrive on the tick thread.
- Tables only grow at the end. A new member is announced by a larger `header.size`: callers check it before reading the
  member, and the member's `since` mark names the release. The table's version changes only when an existing member's
  meaning changes. Strings are UTF-8 `KilnStr`. Entities are
  `KilnEntity` (u32). Positions `KilnVec3` in metres (engine: 32.32 fixed, `round(m * 2^32)`).
- Names you define in sigdb are prefixed with your service: symbols `items/InventoryCommit`, constants
  `items/tx.size`. Unprefixed names belong to the core file (`SimStep`, `world.storage`, `GetEntityTransform`, ...)
  and may be used, never redefined.

## Kiln-internal tables

A service name that starts with `kiln.internal.` is Kiln-internal:

- only an owner the core created for a DLL loaded from `kiln/services` **of this very build** may publish one: every DLL
  built with `kiln_service`/`kiln_plugin` exports `kiln_build_stamp()` (`native/cmake/kiln_build_stamp.cpp`, the
  version plus the build metadata), and the core gives internal access only when it equals its own build identity. The
  build metadata comes from `native/cmake/kiln_build_stamp.sh`, which CMake runs at configure time and before every
  build of a stamped target (`native/build.sh` builds through it): `+<yyyymmdd>.<commit>` in a git work tree, or
  `+nogit.<nonce>` in a source export without git (one random nonce per build directory, shared by that build's core
  and DLLs). A core without build metadata grants no DLL internal access (a matching version alone is not a build). A
  stale or foreign DLL in `kiln/services`, or any DLL under such a core, loads as before, without internal access, with
  a warning in kiln.log and the row `kiln.<svc>.internal` unavailable (`service-older`) saying why. Since
  0.2.0-dev.32.37 a DLL in `kiln/plugins` whose stamp is another build's (most often a file an older install left there:
  an update by hand replaces files but deletes none) gets a warning too (`plugin <file>: built with another Kiln ...`);
  it loads as before, without the trust this build's own plugins get;
- `KilnApi.register_service` publishes it and `KilnApi.service` resolves it only through the `KilnApi` the core hands to
  those DLLs (whose `register_service` also checks the owner). Plugins, managed mods, early plugins and foreign DLLs get
  the other `KilnApi`: its `register_service` refuses every `kiln.internal.*` name with `KILN_ERR_INVALID_ARGUMENT` and
  a warning, whatever owner it is given (owner IDs are guessable), and its `service` answers NULL for one;
- its header lives with its owner (a service's `native/services/<svc>/include/`, or the core's `native/core/src/`),
  never in `native/core/abi`, `kiln-abi` or the SDK, and it may change between Kiln builds: consumers check
  `header.version` for an exact match and `header.size` for each member they call, and on a mismatch log it and report
  their own row unavailable with that reason;
- Kiln-internal tables get no public capability row and do not appear in `capabilities.json`.

Two tables are the core's own and named for one consumer each: `kiln.internal.tasks.host`, the managed host's task lease
table ([tasks.md](tasks.md)), and `kiln.internal.mod-values.backend`, through which Kiln.ModValues binds the native
facade's backend once ([mod-values.md](mod-values.md); `native/core/src/mod_values_host.h`, taken only at exactly its
version and size). Nobody may publish those names, and only the `KilnApi` the core hands to the managed host resolves
them. Owners the managed host creates through that `KilnApi` are marked as the host's: kiln.mod-values gives an owner
named `mod:<manifest id>` that id as its namespace only then. Two more are the core's own and resolve through the
services' `KilnApi` only, and nobody may publish them either: `kiln.internal.launch` ([launch.md](launch.md)) and
`kiln.internal.hooks`, the code ranges Kiln's services protect for their engine calls
([hooks.md](hooks.md#protected-code-ranges-kilninternalhooks-kiln-internal)).
`kiln.internal.entry` is of the same kind (`native/core/src/entry_internal.h`, since 1.0): `before(owner, fn, user)` calls a
service once, right before the game's own code runs. By then the mods and their content files are known, and the game has
made nothing yet. kiln.ui asks it when it gets ready, for `limits.sceneViews`.
`kiln.internal.scene_views` belongs to kiln.content (`native/services/content/include/kiln_scene_views.h`, since 1.0, game
clients only): that field's number for this start, settled in that one call and read by kiln.ui, which makes the room
([render.md](../render.md#room-for-a-second-view-since-10)).
Two more belong to services and resolve for the managed host too: `kiln.internal.client_reads.characters` (kiln.characters)
and `kiln.internal.client_reads.time` (kiln.time), both `native/services/client_reads_internal.h`, since 1.0 and on game
clients only. Kiln.Host calls `demand(reads)` there before the main menu when an installed C# mod uses
`Client.TryGetCharacter`, `Client.TryGetOtherPlayers` or `ClientWeather`. Without such a mod, and until a native mod calls
the read itself, the service hooks, follows and samples nothing for it.
One more is the core's own, resolves through the services' `KilnApi` only, and nobody may publish it:
`kiln.internal.tickstats` (`native/core/src/tickstats_internal.h`, since 0.2.0-dev.32.9): a service adds a section to the
server world's tick-stats.jsonl line (`add_section(owner, key, fn, user, &handle)`; fn writes one JSON object once a
minute on the tick thread; a broken one is left out of that line). kiln.net's `net` section is the first.
Its sibling `kiln.internal.tickstats.host` (same header, since 0.2.0-dev.32.17) is the core's own, resolves through the
managed host's `KilnApi` and (since 0.2.0-dev.32.25) the services' `KilnApi`, never the plugins', and nobody may publish
it: `note_slow(name, len, ms)`, Kiln.Host's slowest handler of a step or a slow part of kiln.content's Pre (50 ms or
more), which the world's worst step writes as `worst.hostSlow` ([architecture.md](../architecture.md)). v2 (since
0.2.0-dev.33.11) adds the hold stack the hosted-world pause lines name; v3 (since 0.2.0-dev.33.28) `prediction_state`
(the worlds' step counts, the prediction world's rollbacks and step time, and the longest recent server gap, for the
[out-of-prediction line](../client.md#worlds-threads-ticks)) and `note_gc` (the GC pauses during the step, `worst.gcMs`).
One more is the core's own and resolves through the services' `KilnApi` and the managed host's `KilnApi`, and nobody may
publish it: `kiln.internal.owners` (`native/core/src/owners_internal.h`), what the managed host admitted an owner to. Kiln.Host
grants the owner of a C# mod whose kiln.mod.json says `"steamMessages": true`, and kiln.net's `steam_open` admits it
([net-steam-messages.md](net-steam-messages.md#who-opens-a-lease)); the grant goes with the owner. Since dev.31 the same table (v2, appended at offset 24) also has
`owner_id(owner, buf, cap, out_len)`: an owner's id as the core keeps it (`mod:<manifest id>` for a Kiln mod's owner from
Kiln.Host, a native mod's or a plugin's own id); kiln.registry resolves it with min_version 2 and binds a caller to its mod
with it (the id without its kind prefix, lower case). An owner that is not alive is `KILN_ERR_REVOKED`, a buffer too small
`KILN_ERR_BUFFER_TOO_SMALL` with the needed length. The same table (v3, appended at offset 32) also has `managed_host(owner)`:
1 when Kiln.Host made the owner (a C# mod's), also after its revocation, else 0. kiln.world resolves it with
min_version 3 and lays a `kiln.programs.json` declaration out by each world's type order only for a binding with such an
owner; a native plugin's binding keeps name order ([world.md](world.md#registering-a-program)).

One table is a service's and is read by the managed host (Kiln.Host and, since v5, Kiln.Content): `kiln.internal.registry`
(`native/services/content/include/kiln_registry_host.h`), published by kiln-content.dll. Kiln.Host calls
`set_order` with its runtime load order (`[{"mod", "version"}]`, the order players see in the launcher profile; optional
`"registry": true` and, since 0.2.0-dev.31.17, `"side": "server" | "client"` for a one-side mod, whose boot fields the join's
registry fingerprint leaves out; an older kiln-content.dll ignores both) before the
boot phase, and `set_mode` when kiln.json says `"registry": {"stage": "onBoot"}` (`managed/Kiln.Host/RegistryHost.cs`). The
registry stage runs every mod's registry edits in that order; without the table (an older kiln-content.dll) it runs in the mod
folders' order and registry.json says `"orderSource": "folders"`. v2 (32 bytes) adds `read_pass`, a runtime pass's read
without the reading mod's own layers; v3 (80 bytes, 0.2.0-dev.32) adds what runs `Registries.Reauthor` off the world tick:
`epoch`, `read_pass_in` (a pass's read on a worker thread, in one world), `prepare` (the pass's turn parsed, composed, bound
and evaluated off the world thread), `install` (the world thread lands it in one turn), `discard` and `build_report`
(registry.json off the tick); v4 (88 bytes, 0.2.0-dev.32 round 3) adds `gate_reload(mod, phase)`: Kiln.Host says where a mod's
hot reload begins and ends, and kiln-content.dll passes it on to the Gate (`kiln.internal.gate` `mod_reload`), so the managed host
needs no Gate table of its own ([gate.md](gate.md)); v5 (96 bytes, 0.2.0-dev.32.2) adds `balance_revision()`, which moves once
per store batch that changed a balance value (restoration and sync included). Its one other consumer is Kiln.Content's content
sync, which reads it each step while it serves content to send a balance change at once ([content.md](content.md#resident-balance-synchronization));
it takes v5 or any later table of at least 96 bytes and otherwise keeps the periodic export. v6 (104 bytes, 0.2.0-dev.32.17,
host10s) adds `export_revision()`: another value whenever what kiln-content exports for the content sync (or the definitions it
sends with it) may have changed, the same while nothing did; the content sync builds its document again only after it moved
([sync.md](../sync.md#content-sync)). v7 (136 bytes, null-item) adds the four members of a Kiln client's "Missing mod item" report:
`missing_state()` (bit 0 answering, bit 1 overflow, bits 32-63 the lacking set's generation), `missing_index(json)` (the server's
`@kilnItems`), `missing_prepare()` and `missing_list(ids, cap, count)`; Kiln.Content reads them by offset
([content.md](content.md)). Kiln.Host checks the version (1 to 7) and the size it has (24, 32, 80, 88, 96, 104, 136) and logs a mismatch. Like the
other published names `api_service_managed_host` lists (`native/core/src/api.cpp`), the managed host's `KilnApi` resolves it
only as the published table of a Kiln service owner.

Since 1.0 the managed host also resolves `kiln.internal.pets.state`
(`native/services/creature_control/kiln_pets_state_internal.h`), and only when kiln-creature-control.dll, a Kiln service,
published it. Its one member, `saved_list(key, buf, cap, len)`, gives Kiln.Taming the held refunds the load of the running
server world handed back for a key ([taming.md](taming.md)). A Kiln.Taming write that the Gate applies in the same turn, after
the restore, replaces the whole list, so Kiln.Taming reads this copy as well as the field. Kiln.Taming takes version 1 and at
least 16 bytes. Without them it reads the field alone.

Another table of kiln-content.dll is read by Kiln.Api and by kiln-assets.dll: `kiln.internal.resource_rules` (since 1.0,
`native/services/content/include/kiln_resource_rules.h`, v1, 72 bytes). It composes a resource's field edits
(`Overrides`, `ReflectedResource.Set`) with the data rules on that resource. `read` gives the resource's bytes without what
data rules changed in them, with every list, text, optional and variant they refer to inside them; a list that can't be read is
`KILN_ERR_INVALID_ARGUMENT`, its name in the message. `put` writes the edits into the block the game reads, under or over the rules
(over an override another mod put while the world runs, it serves an edited copy for the owner instead, which follows the rules), and
keeps a record; `remove` ends it. Kiln.Api (`ResourceRules.cs`) takes the earlier path, a copy of the
served bytes, without the table or when it says `KILN_ERR_UNAVAILABLE`. `copy` gives what a resource serves now, the rules'
values and edits in, with its lists brought in the same way: the Gate binder of kiln-assets.dll reads an asset an `override`
names through it, so the copy holds what that asset serves, as before, and reads right at its own address
([gamedata.md](gamedata.md#field-edits-and-data-rules-on-one-resource)). `hold`, `try_hold` and `release` take and leave
kiln.content's store lock, and `held` says whether this thread holds it: a pack section's code (`Content.RegisterSection`) runs
under it and may call `Overrides`, and a mod's code under `Overrides`' lock (a `Claim`'s apply or restore) may take it, so
`Overrides` holds both on every path that puts through the table and never waits for one while it holds the other, with two
exceptions: code that already holds the store lock (a pack section's) waits for `Overrides`' lock and says so (a counter), and a
field change inside a `Claim`'s apply or restore waits for the store lock only while no thread that holds it waits for
`Overrides`; otherwise the change is refused. They take the lock as a read does: the Gate's Content writes that wait on the thread
are not landed by a field edit.

On the client, kiln-vfx.dll publishes `kiln.internal.vfx.surface` for kiln.ui
(`native/services/vfx/kiln_vfx_surface_internal.h`). Kiln.ui requires version 1, at least 32 bytes and all three
functions. Without them it leaves the game's shader unchanged.

- `status` returns the number of [transparent materials](../modding/materials.md#transparent) with a hook,
  the number of distinct hooks and the module size in bytes.
- `graft` takes a fragment shader and writes a copy with the hooks linked into the Grid pass.
  `KILN_ERR_NOT_FOUND` identifies a different shader. `KILN_ERR_UNAVAILABLE` means no module is ready.
  For `KILN_ERR_BUFFER_TOO_SMALL`, `out_words` gives the required word count. For `KILN_ERR_INVALID_ARGUMENT`,
  `why` explains the refusal.
- `report` tells kiln.vfx whether the driver took the shader, built its pipeline or fell back to the stock shader.
  Kiln.vfx publishes the result as `vfx.surface_transparent`.

This is a reach rule, not a sandbox: it keeps tables that hand out game addresses or Kiln's own lock primitives away from
plugins and from stale or foreign service DLLs. It is no defence against arbitrary native code already in the process,
which can read memory anyway.

```sh
KILN_OUT=/path/to/build native/core/tests/test-service-access.sh   # the kiln.internal.* rule (real api.cpp block, stamped and without build metadata)
KILN_OUT=/path/to/build native/core/tests/test-build-stamp.sh      # the build metadata script (git, overrides, no git, nested export)
```

## Managed rules
- Public API as static classes in namespace `Kiln` (e.g. `Kiln.Teleport`), no pointers in public signatures.
- `Services.Get<T>(name, version)` gives the native table (null = unavailable: throw `KilnUnavailableException`
  naming the capability, `ServiceCaps.Unavailable("kiln.<svc>", ...)`; expose `Available`).
  `Services.RequireTickThread(api)` for game-state calls.
- The contract ([../modding/contract.md](../modding/contract.md)), as `Kiln.Example` and `Kiln.Spawn` show it: rows
  for what can be off beyond the table itself (`ServiceCapRows` with `ServiceCaps.Static` / `Session`, reported at the
  service's start when the service has rows of its own: a startup type in `ServiceTick.AutoStart` whose static
  constructor calls its rows' `ServiceCapRows.Ensure()`, like `GameplayStartup`; a row says "available" exactly when the
  call works, so a hook that can be off is part of it),
  `[RequiresCapability]` on the members that throw for one, `[ServerOnly]` / `[ClientOnly]` and
  `[TickThreadOnly]` / `[AnyThread]` on every member that has a side or a thread, the game's refusal as a result
  record that implements `IKilnResult`, a bus event for every write that changed something (posted through
  `ChangeNotices`, so a handler that writes again cannot loop), and a name of its own for a new shape rather than an
  overload of a released method. `managed/tests/Kiln.Contract.Tests` checks the rules that can be checked by
  reflection and the service's start on fresh assemblies: add the service to `Adopted.cs`.
- Async work: return `Task`/`Task<T>` completed on the tick thread. Anything that holds a mod's delegates or
  continuations must be dropped when that mod unloads: get the caller with `ModContext.TryCaller` and register through
  `ModContext.TryRegister` (or a per-mod tracker that subscribes with `ModContext.TryOnRetiring`), not with a raw
  `ModContext.CurrentMod` read and a plain `Retiring +=` (late calls, below).
- Mods reference service assemblies with `Private="false" ExcludeAssets="runtime"`.

### Late calls (since 1.0)
A late call is code of a mod that already unloaded that still calls Kiln: a thread, a timer, a `Task.Run`, an await
continuation or a stored delegate that outlived the unload. It must do nothing: no change that nobody would undo, and
nothing the next load of the same mod id would see. The helpers are internal to Kiln.Api (`managed/Kiln.Api/Mod.cs`,
`ModAttribution.cs`); services see them.
- **Gone, not unloading.** A mod is gone once its retirement began (or, for a boot author, once its OnBoot returned),
  never while it only unloads: calls from `Mod.OnUnload` still act. A call with no mod on the thread is late when its
  logical thread descends from a gone mod (the flow Kiln writes at every entry rides into the mod's threads, timers and
  continuations). Kiln's own call with no mod is never late.
- **Read the caller** with `ModContext.TryCaller("Area.Member", out var mod)` and, when it answers false, return the
  member's "did nothing" value (void, false, null, an inert handle; a result that has a reason says `Ok = false` and "the
  calling mod has unloaded", and still hands back the inert handle where a caller may use it unasked). Do not throw: the late caller is a thread, a timer or
  a pool continuation, where an exception faults a task nobody observes or ends the process. It logs one line per mod
  instance and API, so name the member as a mod author would search for it. A member that is handed the instance (a
  dispatcher, a handle) asks `ModContext.LateCall("Area.Member", mod)`. A member that has to know a caller with no mod on
  its thread (the mod's own thread, a timer) passes `Assembly.GetCallingAssembly()` from its public entry, or the delegate it
  was given: that may name the right mod where 33.23 had none, never another mod than the one on the thread.
- **A member that calls `Assembly.GetCallingAssembly()`** has
  `[MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]`. Without the second one an optimized
  caller whose last call is the member leaves no frame, and the member takes the framework or another mod for its caller.
  The runtime optimizes a mod's code from its first call on, so that happens in a game and not in a Debug test. Ask in the
  member itself, never in a lambda or an async body, and do not hand the member over as a delegate. `CallingAssemblyRuleTests`
  checks every assembly (`managed/Kiln.Api/DynamicSecurityMethodAttribute.cs` says how it works).
- **The retired instance's own call** (Kiln running the mod's code as it unloads, after its `OnUnload`: a `Retiring`
  handler, the rest of a cancelled Kiln task, the instance on the thread) is not a late call. It gets every check and throw
  0.2.0-dev.33.23 made for it, in 33.23's order (a tick refusal on a worker, an argument, a taken name, a capability, a
  documented "the mod retired", "live mod code" or "is unloading" throw), and only then does nothing, logged once. Read
  the caller with `ModContext.TryCallerOrRetired`, which lets that instance through (unlogged) and answers false for the
  late shapes (Kiln.Ui's `UiModCalls.TryCaller` is the same rule); make the checks; then
  `if (ModContext.LateCall("Area.Member", mod)) return <nothing>;`, before anything is taken, cached, sent or subscribed. A
  live mod takes the same path, so keep the checks in 33.23's order: one moved up changes what a live mod's own thread is
  told (its "call it from mod code" came after the tick refusal). Checks that sit in the code that acts are split out and
  run from both places. Add none that 33.23 did not make. A refusal that only native code makes is not
  reproduced. The exception, said in the member's comment: saving a player's data, and cleanup that Kiln's revoke does not
  redo, acts as in 33.23. Kiln.Saves' data writes do it through `Store` (stored as JSON at once, never as the mod's object,
  and nothing while a reload of the mod runs). Removing counts as saving: `EntityData.Clear`,
  `CharacterData.Carried.Remove`, `RuleZones.Remove` and `AltarClasses.Remove` act too, so what a mod deletes in its
  clean-up stays deleted.
  A member that Kiln's services call as well, some from their cleanups with the leaving mod on the thread, asks
  Kiln.Api's internal `LateFromMod("Area.Member", Assembly.GetCallingAssembly())`: a service's call is never refused.
- **A handle's owner check.** A handle whose mod is named by its code, with no mod on the thread, was Kiln's own in 33.23.
  A later check that compares the thread's mod with the handle's must still pass there (`ToolWearRule.Dispose`).
- **The newest load's data wins.** After a reload the old instance writes and deletes nothing in the data of its mod id. That
  stays so when the newer load has unloaded in its turn, or failed to load. Ask `ModContext.Replaced(mod)` right before the
  write, after 33.23's checks.
- **Whose call it is, with no mod on the thread.** A mod's own thread, timer or `await` may call Kiln while the mod is
  loaded, and what it adds is that mod's and goes when the mod unloads. Kiln takes the mod on the thread first, then the
  calling code's, then the mod of the callback it was given, and last the mod that started the thread. A library that starts
  its own thread the first time another mod uses it keeps its own name there: its calls stay the library's, also after the
  other mod unloaded.
- **What a Kiln service does for itself is Kiln's.** A service can start inside a mod's call, on that mod's thread, because
  the mod was the first to use it. Its channel, window, event handlers and handshake keys are Kiln's own and stay when the
  mod unloads (`ModAttribution.WithoutModFlow`, below).
- **What 33.x saved as `kiln` still counts.** Before 1.0 a call from a mod's own thread was kept under `kiln`: a window's
  place, a theme the player picked, a permission given for `kiln.command.<name>`. A member that looks up such a saved entry
  asks for the mod's own one first and falls back to the old one (`ModContext.FiledAsKilns`), so the player loses nothing, and
  the mod's own entry wins once there is one. Where the saved id is built from the owner and can't be looked up twice (a
  quest, a quest NPC, a dialogue), the definition keeps its plain 33.x id.
- **Inert handles never throw.** The handle a late call answers (an affix pool of nothing defined, a refused
  `RegistryChange`) answers its refused or empty value from every member, for every caller on every thread, and logs
  once (`ModContext.LateCall` with the gone mod it keeps weakly). A real handle whose mod really unloaded keeps its
  documented refusal (`Affixes.Roll`'s "belongs to a mod instance that has unloaded").
- **Register** with `ModContext.TryRegister(add, undo, cleanup)`: it refuses a gone mod, and when the mod goes while
  `add` runs it runs `undo`. `add`, `undo` and the cleanup share the service's lock (or a concurrent collection), and
  `undo` and the cleanup must be safe to run both (an unload that races the add may run both). Both compare the
  instance, never only the mod id: the next load of that id may hold the entry by then. A per-mod tracker subscribes
  with `ModContext.TryOnRetiring` and its caller backs out when it answers false. A subscription for a gone mod is
  refused, never run later: run later, an id-keyed cleanup would wipe the next load's state.
- **Cleanups and handles.** A cleanup takes its mod from its closure, never from the thread (`ModContext.CurrentMod`, or
  `ModContext.TryCaller`): a mod disabled for its faults can retire inside its own entry, so the thread's mod is then the
  retiring one, which a converted member refuses. Disposing a handle the mod holds acts after the unload too, so a
  `Dispose` never goes through the late-call check. A cleanup hung on one mod that needs another mod's object (a library's
  handler on a mod's config) holds it by `WeakReference`: held strongly, it keeps the other mod's code in memory after that
  mod unloads, for as long as the first one stays.
- **Kiln's own workers.** A long-lived thread, timer or loop of Kiln's that can first start inside a mod's call (a lazy
  start on first use) starts under `ModAttribution.WithoutModFlow(...)` (or `using var noModFlow =
  ModAttribution.WithoutModFlow();` for a whole start method). Otherwise it carries that mod's flow, and after that mod
  unloads every call it makes with no mod reads as late. One-shot work done for the calling mod keeps the flow.
- **Kiln's own subscriptions.** `Events.On`, `Events.Register` and `ConfigFile.Changed` find the owner themselves: the mod
  on the thread, the handler's mod, the calling code's mod, Kiln when a service subscribes its own method or lambda, and only
  then what the thread descends from. So a service that clears `ModContext.CurrentMod` before it subscribes keeps its
  handler, also when it starts on a thread of a gone mod's. What else it starts there (a channel, a worker) still needs
  `WithoutModFlow`. A service's lambda that holds a delegate, or a handler passed on from a variable, can be a mod's:
  `managed/tests/Kiln.Contract.Tests/EventSubscriptionSitesTests.cs` reads every such call from the compiled services and
  fails until the new one is listed there with who answers for its owner.
  With a mod on the thread the subscription is that mod's and goes with it, so a start inside a mod's call has to clear
  `CurrentMod` first; the same test fails for a place that neither does nor says why no mod can be there.
- **A mod that unloads inside the call.** Off the tick a mod can go between the read of the caller and the change. The change
  goes through `TryRegister` or `TryOnRetiring`, and a refusal there is a late call: log it, answer "nothing". Throw "the mod
  is unloading", or run a check that can throw, only when that instance is on the thread (`ModContext.RunsHere(mod)`); on the
  mod's own thread nobody catches it, and the process ends.
- **Tests and the ratchet.** Test a converted member with `LateCalls.LateCall(mod, action, state)`
  (`managed/Kiln.TestKit/Shared/LateCalls.cs`, which a service's test project links): it retires the mod, runs the call
  as the dead instance on the tick, as the dead instance on a worker and with no mod on a worker under the mod's flow,
  and fails when the state changed, a cleanup was subscribed on the retired mod, or the call threw anything but the kept
  "has unloaded" refusal (an `InvalidOperationException` that says so). A member whose 33.23 check throws for the retired
  instance (a tick-only member's "tick thread" on a worker, "the mod is unloading") names it with `refused:`, and a second
  test compares that instance's exact answers with 33.23's, on the tick and on a worker;
  `LateCalls.IsUnloadingRefusal` passes "is unloading" only where the dead instance is on the thread, never with no mod
  on it. `managed/tests/Kiln.Contract.Tests/LateCallRatchetTests.cs` counts each service file's raw caller reads,
  `ModAttribution` uses and `Retiring +=` against `LateCallRatchet.tsv` beside it: lower the rows of a file you convert in
  the same commit, and raise one only for plumbing that cannot use the helpers (an entry that sets the thread's mod, a
  dispatcher), saying why.

## Build, deploy, test
```sh
export KILN_OUT=<build dir>          # your own build dir
native/build.sh                                  # all native targets incl. your service
tools/lab/lab.sh new <lab> <port> [--save <savegame dir>]   # once
tools/deploy-server.sh ~/srv/enshrouded/labs/<lab> --policy any --samples  # builds host, services, mods in $KILN_OUT
tools/lab/lab.sh start <lab>; less ~/srv/enshrouded/labs/<lab>/kiln/logs/kiln.log; tools/lab/lab.sh stop <lab>
```
Test mods: `dotnet build mods/tests/<svc>-test -c Release -o $KILN_OUT/mods/<id> --artifacts-path $KILN_OUT/dotnet`;
the deploy copies every mod folder under `$KILN_OUT/mods/`. Offline symbol check:
`python3 tools/sigport/sigdb_check.py sigdb/symbols/server.json <exe>` (merge your `server.d` file into a temp copy, or
extend the tool to read `server.d`).
