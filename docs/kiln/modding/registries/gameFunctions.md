# gameFunctions (function registry)

<!-- Generated from schema/registry/gameFunctions.json by tools/registrygen/registrygen.py. Do not edit. -->

This page lists the built-in game functions a mod may call or hook, and the points inside them (taps) it may observe or change. Kiln identifies each one by a stable name and finds it on supported game builds.

From mod API 0.2.64, both C# views and the native registry also list [community game functions](../community-libraries.md#share-a-game-function) while their providers are loaded. Look them up by provider and member ID, such as `orchard:api.harvest`. Use the provider's typed contract with `Context.Libraries` to call or hook the function. Compatible [numeric hooks](../../services/hooks.md#share-a-hook-with-another-mod) share the same subscription order and override winner. The table below covers built-in entries.

- Version: 1.0.0, stable
- C ABI service: `kiln.gate.functions` (`kiln_gate_functions.h`)
- C++20 typed bindings: `game_functions/<area>.g.h` or `game_functions.g.h` (`namespace kiln::gate::functions`)
- C#: `Kiln.GameFunctions` (Kiln.Hooks) and `Registries.GameFunctions` (Kiln.Registry)
- Listed: the service and advanced tiers (337 functions). Internal-tier functions are not listed on this page, though mods can still reach them by name through `kiln.gate.functions` and `Kiln.GameFunctions`.

**Stability tiers (information only):** mods (native, hosted, and C#) may call, subscribe to and tap any listed function whose **Stages**, side, thread and capability allow it, regardless of tier. Kiln logs one information line per mod and function on first use of a **service** or **internal** entry and records it in `state/hooks.json`:
- **advanced**: kept through 1.x like the rest of the API.
- **service**: Kiln's own services sit on it; its order, arguments or its entry may change in any release, and cancelling or overriding it can break the Kiln feature that uses it.
- **internal**: a scope anchor or a function nobody has tried from a mod; may change or go in any release.

The 1.0 compatibility promise covers only **advanced**. Only the host's community library catalog projection keeps the narrower advanced-only rule.

How to read it: **Stages** are the ways a mod may use a function (call it; observe, before, after, cancel or override its entry). **Thread** is the game thread it runs on. **Arguments** give each argument's zero-based position, the accessor that reads it from a hooked call (`ArgInt`, `ArgF32`, `ArgF64`) and its kind. A tap's **write_mask** is the set it may change, as `GameFunctionTapInfo.WriteMask` reports it; 0 means observe only.

Before handlers run in descending priority order. Ties normally follow subscription order. At `INT32_MIN`, Kiln's own observers run closest to the game regardless of when a mod subscribes. That means their before handlers run last and their after handlers run first. The latest override or the game's function runs between the before and after handlers. After handlers follow the reverse order, then observe handlers run.

A before that cancels (where the function allows it) skips the rest of the befores, every override and the game's function. Only the after handlers the call reached still run, with the call marked cancelled: all of a mod's afters when one of its befores on that function ran, and otherwise those above the cancelling before. If the game's function or an override throws, the after handlers still run, marked unwinding (`GameFunctionCall.Unwinding`, `AfterEvent::unwinding()`), so a before/after pair can undo its state. A native fault in a handler switches off that mod's other subscriptions on the same function too, so a pair never runs half; the optional on-disabled callback (`onDisabled` in C#, `on_disabled` in C/C++) says so.

## Functions

| Id | Display name | Side | Thread | Tier | Stages | Capability | Taps |
|---|---|---|---|---|---|---|---|
| `ui.gameUiFrame` | Game UI Frame | client | clientMain | service | observe, before, after | `-` | slotLoaded, confirmInsert, screenBegin |
| `ui.dispatchCommand` | UI Command Dispatch | client | clientMain | service | call, observe, before, after | `-` | - |
| `items.equipItem` | Equip Item | both | jobWorker | advanced | call, observe, before, after, cancel | `-` | - |
| `combat.applyDamage` | Apply Damage | both | jobWorker | service | taps only | `combat.damage_calc` | damageRaw, damageHit, damageTarget, damageFinal, damageQueued, damageQueuedFallback |
| `world.getComponent` | Get Component | both | any | advanced | call, observe, before, after | `-` | - |
| `world.getTemplateComponent` | Get Template Component | both | any | advanced | call | `-` | - |
| `world.getEntityTransform` | Get Entity Transform | both | any | advanced | call | `-` | - |
| `ui.frameEnd` | UI Frame End | client | clientMain | service | call | `-` | - |
| `ui.nativeTextLine` | Native Text Line Build | client | clientMain | service | call | `-` | body |
| `ui.nativeTextDraw` | Native Text Line Draw | client | clientMain | service | call | `-` | - |
| `ui.mainMenuEntry` | Main Menu Entry | client | clientMain | service | call, before | `-` | - |
| `ui.systemMenuEntry` | System Menu Entry | client | clientMain | service | call, before, after | `-` | - |
| `ui.craftingMenu` | Crafting Menu Draw | client | clientMain | service | before, after | `ui.crafting` | - |
| `chat.chatLogAdd` | Chat Log Add | both | any | service | call, observe, before, after, cancel, override | `-` | - |
| `items.guidToItemId` | GUID To Sequence Id | both | any | service | call | `-` | - |
| `ui.mapCanvasDraw` | Map Canvas Draw | client | clientMain | service | before, after | `-` | - |
| `ui.mapViewFocus` | Map View Focus | client | clientMain | service | call | `-` | - |
| `rules.fogDiscover` | Map Fog Discover | client | jobWorker | service | call, observe, before, after, cancel | `-` | - |
| `ui.confirmRenderer` | Confirm Dialog Renderer | client | clientMain | service | call, before | `ui.confirm` | - |
| `ui.doAllDamagePoints` | Draw All Damage Numbers | client | clientMain | service | before, after | `ui.damage_numbers` | - |
| `ui.centerMessagePush` | Center Banner Message Push | client | clientMain | service | call | `ui.hud.banner` | - |
| `ui.itemDetail` | Item Detail Tooltip Draw | client | clientMain | service | before, after | `-` | headerModel, statsModel, statsBlockCall, afterStats, contentEnd, linesAppend |
| `ui.itemSlot` | Inventory Item Slot Draw | client | clientMain | service | before, after | `-` | geometry, barDraw |
| `ui.playerUiUpdate` | Player UI Update | client | clientMain | service | before, after | `-` | entityScreenMerge, playCapture, backpackLocalModelFill, heldItemCapture, playerNearDistance, playerNearDistanceExtra |
| `items.inventoryAddItems` | Inventory Add Items | both | jobWorker | service | call, observe, before, after, cancel, override | `-` | - |
| `items.inventoryRemoveItems` | Inventory Remove Items | both | jobWorker | service | call, observe, before, after, cancel, override | `-` | - |
| `items.inventoryCommit` | Inventory Transaction Commit | both | jobWorker | service | call, observe, before, after, cancel, override | `-` | - |
| `world.readOther` | ECS Read Other Component | both | jobWorker | service | call, observe, before, after, cancel, override | `-` | - |
| `items.writeOther` | ECS Write Other Component | both | jobWorker | service | call | `-` | - |
| `items.jobStorage` | ECS Job Storage | both | any | service | call | `-` | - |
| `content.itemRegistryFind` | Item Registry Find | both | any | service | call, observe, before, after, override | `-` | - |
| `world.registerProgram` | ECS Register Program | both | any | service | call, observe, before, after, cancel | `-` | - |
| `world.registerAllPrograms` | ECS Register All Programs | both | any | service | observe, before, after, cancel | `-` | - |
| `world.iterBegin` | ECS Program Iterator Begin | both | jobWorker | service | call, observe, before, after, cancel, override | `-` | - |
| `items.attrFind` | Attribute Find | both | any | advanced | call, observe, before, after | `-` | - |
| `items.attrChanged` | Attribute Changed Float | both | any | service | call | `-` | - |
| `items.attrChangedU32` | Attribute Changed U32 | both | any | service | call | `items.gear` | - |
| `items.recipeApply` | Recipe Apply | both | any | service | call, observe, before, after | `-` | - |
| `items.slotTransfer` | Inventory Slot Transfer | both | jobWorker | service | call, override | `items.move` | - |
| `items.slotTransferAmount` | Inventory Slot Transfer Amount | both | jobWorker | service | call, override | `items.move` | - |
| `items.quickStack` | Inventory Quick Stack | both | jobWorker | service | call, before, after, cancel, override | `-` | - |
| `items.moveAll` | Inventory Move All | both | jobWorker | service | call, before, after, cancel, override | `-` | - |
| `items.unequipItem` | Unequip Item | both | jobWorker | service | call | `-` | - |
| `items.itemPower` | Compute Used Item Power | both | jobWorker | service | after | `items.gear.power` | - |
| `items.wearItem` | Wear Item | both | jobWorker | service | call, before, after | `items.tool_wear_debit` | - |
| `items.wearDelta` | Wear Delta | both | jobWorker | service | call, observe, before, after | `items.tool_wear_debit` | - |
| `stations.baseAtPosition` | Base At Position | both | any | service | call | `-` | - |
| `stations.autoTransferRecipe` | Station Auto Transfer Recipe | both | jobWorker | service | call | `-` | - |
| `stations.autoTransferItem` | Station Auto Transfer Item | both | jobWorker | service | call | `stations.fill_items` | - |
| `stations.resolveRecipeInputs` | Resolve Recipe Inputs | both | any | service | call | `-` | - |
| `stations.factorySpeed` | Factory Craft Speed Multiplier | both | any | service | call | `-` | - |
| `stations.clientUiActionStatus` | Client Station UI Action Status | client | clientMain | service | after, override | `stations.fill_ui` | - |
| `stations.clientUiAvailableCount` | Client UI Available Item Count | client | clientMain | service | after, override | `-` | - |
| `gems.gemAction` | Shroud Forge Gem Action | both | jobWorker | service | call, observe, before, after, cancel | `-` | paySlot, payUnslot, payUpgrade, recycleGive, unslotMoveCall |
| `gems.gemSlotCost` | Gem Slot Cost | both | any | service | call | `gems.craft` | - |
| `gems.gemUnslotCost` | Gem Unslot Cost | both | any | service | call | `gems.craft` | - |
| `gems.gemUpgradeCost` | Gem Upgrade Cost | both | any | service | call | `gems.craft` | - |
| `gems.gemRecycleYield` | Gem Recycle Yield | both | any | service | call | `gems.craft` | - |
| `gems.materialMultiplier` | Gem Material Multiplier | both | any | service | call | `gems.craft` | - |
| `gems.payMaterial` | Pay Single Material | both | any | service | call, observe, before, after | `-` | - |
| `dyes.tintAction` | Dye Tint Action | both | jobWorker | service | before, cancel, override | `crafting.dye_sources` | - |
| `world.currentEntityId` | Dye Program Entity | both | jobWorker | service | call | `-` | - |
| `dyes.clientPaletteGrid` | Client Dye Palette Grid Draw | client | clientMain | service | before, after | `crafting.dye_ui` | rowCount, detailCount |
| `respec.freeSkills` | Free Skills Setting | both | any | service | call | `-` | - |
| `content.recipeFind` | Recipe Registry Find | both | any | service | call | `-` | - |
| `gameplay.programTime` | ECS Program Time | both | jobWorker | service | call | `-` | - |
| `gameplay.deliverEvents` | Gameplay Deliver Events | both | serverTick | service | observe, before, after, cancel, override | `-` | - |
| `rules.applyMaterials` | Build Apply Materials | both | jobWorker | service | observe, before, after, cancel | `-` | - |
| `rules.recipePayAlt` | Recipe Pay Alternate | both | any | service | observe, before, after, cancel, override | `-` | - |
| `spawn.destroyEntity` | ECS Destroy Entity | both | any | service | call, observe, before, after, cancel, override | `-` | - |
| `combat.attrAdd` | Add Attribute Value | both | any | service | call, observe, before, after, cancel | `-` | - |
| `combat.applyHit` | Apply Hit To Entity | both | jobWorker | service | observe, before, after, cancel | `combat.hits` | - |
| `combat.hitConclusion` | Impact Hit Conclusion | both | jobWorker | service | observe, before, after | `combat.hits` | - |
| `combat.actorStateTest` | Test Actor State Flag | both | any | service | call, observe, before, after | `-` | - |
| `combat.isEnemyFaction` | Is Enemy Faction | both | any | service | call, observe, before, after, override | `combat.pvp` | - |
| `combat.isFriendFaction` | Is Friend Faction | both | any | service | call, observe, before, after, override | `combat.pvp` | - |
| `limits.altarLimit` | Altar Limit For Flame Level | both | any | service | call, observe, before, after, override | `-` | - |
| `rules.inventoryPay` | Inventory Payment | both | jobWorker | service | observe, before, after, cancel, override | `-` | - |
| `rules.terrainDamage` | Compute Terrain Damage | both | jobWorker | service | call, observe, before, after, override | `-` | - |
| `rules.glideStep` | Glider Locomotion Step | both | jobWorker | service | observe, before, after | `rules.glide` | - |
| `rules.flightMover` | Character Flight Mover | both | jobWorker | service | observe, before, after | `rules.flight` | - |
| `rules.quatRotate` | Quaternion Rotate Vector | both | any | advanced | call | `-` | - |
| `decisions.pickupInRange` | Walk-Over Pickup Helper | both | jobWorker | service | taps only | `events.pickup` | entry |
| `decisions.buildBlockLoop` | Block Placement Event Loop | both | jobWorker | service | taps only | `events.build.pieces` | head |
| `decisions.buildPropLoop` | Prop Placement Event Loop | both | jobWorker | service | taps only | `events.build.pieces` | head |
| `decisions.buildCursorTransform` | Build Cursor Transform | both | jobWorker | service | call | `events.build.pieces` | - |
| `gameplay.terraformImpact` | Terraform Impact Native | both | jobWorker | service | observe, before, after, cancel, override | `-` | - |
| `core.simStep` | Simulation Step | both | any | service | observe, before, after | `-` | - |
| `spawn.spawnWrapper` | Spawn Entity Wrapper | both | any | service | call, observe, before, after, cancel, override | `-` | - |
| `world.iterNext` | ECS Iterator Next | both | jobWorker | service | call, observe, before, after, cancel, override | `-` | - |
| `world.queuePush` | Command Buffer Queue Push | both | jobWorker | service | call, observe, before, after, cancel, override | `-` | - |
| `world.markWritten` | Mark Component Written | both | jobWorker | service | call, observe, before, after, cancel | `-` | - |
| `gameplay.emitEvent` | Emit ECS Game Event | both | jobWorker | service | call | `-` | - |
| `gameplay.jobProgramId` | Get Job Program ID | both | jobWorker | service | call | `-` | - |
| `gameplay.jobEventBuffer` | Get Job Event Buffer | both | jobWorker | service | call | `-` | - |
| `types.programRunner` | ECS Program Slice Runner | both | jobWorker | service | observe, before, after, cancel | `-` | - |
| `tools.terrainConfigLookup` | Lookup Terrain Material Config | both | any | service | call, observe, before, after, cancel, override | `-` | - |
| `creatures.handleCondition` | Enemy01 Handle FSM Condition | both | jobWorker | service | taps only | `creatures.ai` | entry |
| `creatures.setState` | Enemy01 Set FSM State | both | jobWorker | service | taps only | `creatures.ai` | entry |
| `content.typeByHash` | Reflection Type By Hash | both | any | service | call | `-` | - |
| `creatures.setCurrentAttack` | Set Creature Current Attack | both | jobWorker | service | taps only | `creatures.attacks` | entry |
| `queries.fogSample` | Sample Shroud Fog | both | serverTick | service | call | `queries.shroud` | - |
| `queries.pathQueryDefaults` | Initialize Path Query Defaults | both | jobWorker | service | call | `queries.path` | - |
| `queries.createPathQuery` | Create Path Query | both | jobWorker | service | call | `queries.path` | - |
| `queries.getPathQueryResult` | Get Path Query Result | both | jobWorker | service | call | `queries.path` | - |
| `queries.destroyPathQuery` | Destroy Path Query | both | jobWorker | service | call | `queries.path` | - |
| `queries.voxelRay` | Cast Voxel Ray | both | serverTick | service | call | `-` | - |
| `queries.waterInside` | Is Position Inside Water | both | serverTick | service | call | `queries.water` | - |
| `queries.waterInArea` | Is Position In Water Area | both | serverTick | service | call | `queries.water_write` | - |
| `queries.waterAdd` | Add Water At Position | both | serverTick | service | call | `queries.water_write` | - |
| `queries.waterRemove` | Remove Water At Position | both | serverTick | service | call | `queries.water_write` | - |
| `queries.waterClearBox` | Clear Water In Box | both | serverTick | service | call | `queries.water_write` | - |
| `build.buildingConfigFind` | Lookup Building Material Config | both | serverTick | service | call | `build.block_metadata` | - |
| `build.voxelDamageGet` | Get Building Voxel Damage | both | serverTick | service | call | `build.block_damage` | - |
| `build.voxelDamageAdd` | Add Building Voxel Damage | both | serverTick | service | call | `build.block_damage` | - |
| `build.voxelGridRead` | Read Voxel Grid Box | both | serverTick | service | call | `build.read` | - |
| `build.voxelGridReady` | Check Voxel Tile Ready | both | serverTick | service | call | `build.read` | - |
| `build.voxelWrite` | Write Voxel Cells | both | serverTick | service | call | `-` | - |
| `build.noBuildZoneQuery` | Query No-Build Zones | both | serverTick | service | call | `build.placement` | - |
| `build.playableAreaContains` | Playable Area Contains Position | both | serverTick | service | call | `build.placement` | - |
| `core.registerSingleton` | Register Singleton | both | any | service | observe, before, after, cancel, override | `-` | - |
| `core.waitWorldJobs` | Wait World Jobs | both | serverTick | service | call, observe, before, after, cancel | `-` | - |
| `content.defaultInventoryAcquire` | Default Inventory Acquire | both | jobWorker | service | observe, before, after | `content.drops` | - |
| `content.itemRegistryUpdate` | Item Registry Update | both | any | service | observe, before, after | `-` | - |
| `content.lootItems` | Loot Items | both | jobWorker | service | call, observe, before, after, override | `content.loot_new` | - |
| `content.locaLookup` | Loca Lookup | client | clientMain | service | call, observe, before, after, cancel, override | `-` | - |
| `content.locaRecord` | Loca Record | client | clientMain | service | observe, before, after, cancel, override | `content.loca` | - |
| `content.locaSlotFind` | Loca Slot Find | client | clientMain | service | call | `content.loca_tables` | - |
| `content.uiTextureGet` | UI Texture Get | client | clientMain | service | observe, before, after, cancel, override | `content.ui_texture` | - |
| `content.recipeAll` | Recipe All | client | clientMain | service | observe, before, after, override | `content.recipe_ui` | - |
| `content.craftMenuCategories` | Craft Menu Categories | client | clientMain | service | observe, before, after | `content.recipe_menu` | - |
| `content.itemShown` | Item Shown Identity | client | clientMain | service | observe, before, after, cancel, override | `content.shown_self` | - |
| `gamedata.registerTemplateInfo` | Register Template Info | both | any | service | call | `gamedata.template_clones` | - |
| `gamedata.getBuffType` | Get Buff Type | both | any | service | call | `-` | - |
| `assets.resourceInit` | Resource Service Init | both | any | service | observe, before, after | `-` | - |
| `assets.resourceByKey` | Resource By Key | both | any | service | call, observe, before, after, cancel, override | `assets.resources` | - |
| `assets.resourceData` | Resource Data | both | any | service | call, observe, before, after, cancel, override | `assets.resources` | - |
| `assets.resourceKeyOf` | Resource Key Of | both | any | service | call, observe, before, after, cancel, override | `assets.resources` | - |
| `assets.resourcesByType` | Resources By Type | both | any | service | call, observe, before, after, cancel, override | `assets.resources` | - |
| `assets.asyncIoCreate` | Async IO Create | both | any | service | call, observe, before, after, override | `assets.content` | - |
| `assets.uiTexturePopulate` | UI Texture Populate | client | clientMain | service | observe, before, after | `assets.ui_icons` | - |
| `net.sessionRead` | Session Read | both | any | service | call | `-` | - |
| `net.sessionFree` | Session Free | both | any | service | call | `-` | - |
| `net.sessionAlloc` | Session Alloc | both | any | service | call, observe, before, after | `-` | - |
| `net.sessionCommit` | Session Commit | both | any | service | call, observe, before, after, cancel | `-` | - |
| `net.sessionAbort` | Session Abort | both | any | service | call | `-` | - |
| `net.sendLoginResult` | Send Login Result | both | serverTick | service | call | `-` | - |
| `net.sessionKickMachine` | Session Kick Machine | server | serverTick | service | call | `net.disconnect` | - |
| `net.machineLogin` | Machine Login | both | serverTick | service | call, observe, before, after, cancel | `-` | - |
| `net.replicationEnqueue` | Replication Enqueue | both | jobWorker | service | call, observe, before, after, cancel | `net.withhold` | - |
| `net.serverReceive` | Server Receive | both | serverTick | service | observe, before, after, cancel, override | `-` | syncReturn, machineRead, machineDispatch, playerDispatch |
| `net.clientReceive` | Client Receive | client | clientMain | service | observe, before, after | `-` | machineRead, machineDispatch, playerDispatch |
| `net.clientGameplayReady` | Client Gameplay Ready | client | clientMain | service | taps only | `net.client_ready` | entry |
| `net.createEntityReader` | Create Entity Reader | both | any | service | call | `-` | templateCall, templateMiss |
| `repl.sendStep` | Replication Send Step | both | serverTick | service | observe, before, after | `-` | - |
| `repl.sendCallback` | Replication Send Callback | both | jobWorker | service | observe, before, after, cancel | `-` | - |
| `repl.entityWriter` | Replication Entity Writer | both | jobWorker | service | observe, before, after | `-` | - |
| `repl.deltaWriter` | Replication Delta Writer | both | jobWorker | service | observe, before, after | `-` | - |
| `repl.stateIndex` | Replication State Index | both | any | service | call | `-` | - |
| `repl.ackReceive` | Replication Ack Receive | both | serverTick | service | call, observe, before, after | `-` | - |
| `repl.ecsReset` | Replication ECS Reset | both | serverTick | service | observe, before, after | `-` | - |
| `repl.clientStore` | Replication Client Store | client | clientMain | service | observe, before, after | `repl.client` | - |
| `repl.decode` | Replication Decode | both | any | service | call, observe, before, after | `-` | - |
| `repl.snapshot` | Replication Snapshot | both | jobWorker | service | observe, before, after, override | `repl.filter` | - |
| `repl.schemaEncode` | Replication Schema Encode | both | any | service | call | `repl.schema` | - |
| `repl.schemaDecode` | Replication Schema Decode | both | any | service | call | `repl.schema` | - |
| `saves.requestServerSave` | Request Server Save | both | serverTick | service | call, observe, before, after, cancel, override | `-` | - |
| `saves.save2WriteWorld` | Save2 Write World | both | any | service | observe, before, after, cancel, override | `-` | - |
| `saves.loadSavegameStep` | Load Savegame Step | both | serverTick | service | observe, before, after, cancel, override | `-` | - |
| `abilities.registerNative` | Abilities: Register Native | both | any | service | call, observe, before, after, cancel, override | `abilities.natives` | - |
| `abilities.getProgram` | Abilities: Get Program | both | any | service | call | `-` | - |
| `abilities.createInstance` | Abilities: Create Instance | both | any | service | call, observe, before, after, cancel, override | `-` | - |
| `abilities.runImpact` | Abilities: Run Impact | both | jobWorker | service | observe, before, after, cancel | `abilities.instances` | - |
| `abilities.instanceLookup` | Abilities: Instance Lookup | both | any | service | call | `abilities.instances` | - |
| `abilities.triggerSequence` | Abilities: Trigger Sequence | both | serverTick | service | call | `-` | - |
| `audio.soundStart` | Audio: Sound Start | client | clientMain | service | call, observe, before, after | `-` | - |
| `audio.soundStop` | Audio: Sound Stop | client | clientMain | service | call | `-` | - |
| `audio.soundSetVolume` | Audio: Sound Set Volume | client | clientMain | service | call | `-` | - |
| `audio.soundSetPosition` | Audio: Sound Set Position | client | clientMain | service | call | `audio.play` | - |
| `audio.soundIsPlaying` | Audio: Sound Is Playing | client | clientMain | service | call | `-` | - |
| `audio.soundScenesInit` | Audio: Sound Scenes Init | client | any | service | observe, before, after | `audio.play` | - |
| `audio.voiceoverRequest` | Audio: Voiceover Request | client | clientMain | service | call | `audio.voiceover` | - |
| `audio.voiceoverSetPosition` | Audio: Voiceover Set Position | client | clientMain | service | call | `audio.voiceover` | - |
| `audio.voiceoverUpdate` | Audio: Voiceover Update | client | clientMain | service | observe, before, after | `-` | - |
| `audio.voiceoverLorePush` | Audio: Voiceover Lore Push | client | clientMain | service | call | `audio.narration` | - |
| `audio.voiceSetPitch` | Audio: Voice Set Pitch | client | clientMain | service | call | `audio.pitch` | - |
| `audio.instanceLookup` | Audio: Instance Lookup | client | clientMain | service | call | `audio.play` | - |
| `audio.fxSoundAt` | Audio: FX Sound At A Place | client | clientMain | service | before, after | `audio.game_sounds` | - |
| `audio.fxSoundAttached` | Audio: FX Sound On An Entity | client | clientMain | service | before, after | `audio.game_sounds` | - |
| `audio.clipEvents` | Audio: Animation Notifier Events | client | clientMain | service | before, after | `audio.game_sounds` | - |
| `audio.soundPlay` | Audio: Sound Play | client | clientMain | service | observe | `-` | vibration |
| `chat.markSent` | Chat: Mark Sent | both | serverTick | service | call | `chat.send` | - |
| `gameplay.placeBlueprint` | Gameplay: Place Blueprint | both | jobWorker | service | observe, before, after, cancel, override | `-` | placeBlueprintMaterial |
| `gameplay.placeProp` | Gameplay: Place Prop | both | jobWorker | service | taps only | `-` | body, done, doneFalse |
| `gameplay.dismantleBlock` | Gameplay: Dismantle Block | both | jobWorker | service | observe, before, after, cancel, override | `-` | - |
| `gameplay.dismantleBlock2` | Gameplay: Dismantle Block2 | both | jobWorker | service | observe, before, after, cancel, override | `-` | - |
| `gameplay.pickUpProp` | Gameplay: Pick Up Prop | both | jobWorker | service | observe, before, after, cancel, override | `-` | - |
| `gameplay.craftRecipe` | Gameplay: Craft Recipe | both | jobWorker | service | observe, before, after, cancel, override | `-` | - |
| `gameplay.queueSpawn` | Gameplay: Queue Spawn | both | jobWorker | service | observe, before, after, cancel, override | `gameplay.spawn` | - |
| `pins.create` | Pins: Create | client | clientMain | service | call, observe, before, after | `markers.personal_pins` | - |
| `pins.remove` | Pins: Remove | client | clientMain | service | call, observe, before, after | `markers.personal_pins` | - |
| `pins.listHeader` | Pins: List Header | client | clientMain | service | call | `markers.personal_pins` | - |
| `pins.generation` | Pins: Generation | client | clientMain | service | call | `markers.personal_pins` | - |
| `npcai.factionHostile` | Npcai: Faction Hostile | both | jobWorker | service | call, observe, before, after, cancel, override | `-` | - |
| `npcai.factionFriend` | Npcai: Faction Friend | both | jobWorker | service | observe, before, after, cancel, override | `-` | - |
| `npcai.factionFriendOpt` | Npcai: Faction Friend Opt | both | jobWorker | service | call, observe, before, after, cancel, override | `-` | - |
| `npcai.factionHostileValue` | Npcai: Faction Hostile Value | both | any | service | call, observe, before, after, override | `-` | - |
| `npcai.factionFriendValue` | Npcai: Faction Friend Value | both | any | service | call, observe, before, after, override | `-` | - |
| `npcspeech.npcBubble` | Npcspeech: Npc Bubble | client | clientMain | service | observe, before, after, cancel | `-` | - |
| `npcspeech.bubbleDraw` | Npcspeech: Bubble Draw | client | clientMain | service | observe, before, after | `-` | - |
| `npcdialog.dialogUpdate` | Npcdialog: Dialog Update | client | clientMain | service | observe, before, after | `-` | - |
| `npcdialog.setLine` | Npcdialog: Set Line | client | clientMain | service | call | `npcspeech.menu_line` | - |
| `npcdialog.buildTopics` | Npcdialog: Build Topics | client | clientMain | service | observe, before, after | `npcspeech.topics` | - |
| `npcdialog.sayLine` | Npcdialog: Say Line | client | clientMain | service | observe, before, after, cancel | `-` | - |
| `npcdialog.dialogWindow` | Npcdialog: Dialog Window | client | clientMain | service | observe, before, after, cancel, override | `npcspeech.close` | - |
| `players.actionReset` | Players: Action Reset | both | serverTick | service | call | `players.action_cancel` | - |
| `players.subSequence` | Players: Sub Sequence | both | any | service | call | `players.sequence_names` | - |
| `players.xpForLevel` | Players: Xp For Level | both | any | service | call | `players.progression` | - |
| `players.levelCap` | Players: Level Cap | both | any | service | call | `players.progression` | - |
| `players.skillPointsPerLevel` | Players: Skill Points Per Level | both | any | service | call | `players.skills` | - |
| `players.skillPointsTotal` | Players: Skill Points Total | both | any | service | call | `players.skills` | - |
| `players.knowledgePoints` | Players: Knowledge Points | both | any | service | observe, before, after, cancel, override | `-` | - |
| `players.knowledgeIndex` | Players: Knowledge Index | both | any | service | call | `-` | - |
| `players.knowledgePlayerContext` | Players: Knowledge Player Context | both | any | service | call | `-` | - |
| `players.knowledgeQueuePush` | Players: Knowledge Queue Push | both | any | service | call | `-` | - |
| `skills.nodeById` | Players: Skill Node By Id | both | any | service | call | `-` | - |
| `skills.nodeSet` | Players: Skill Node Set | both | any | service | call, observe, before, after, cancel, override | `-` | - |
| `skills.pointsSpent` | Players: Skill Points Spent | both | any | service | call, observe, before, after | `-` | - |
| `skills.reachable` | Players: Skill Reachable | both | any | service | call, observe, before, after, cancel, override | `-` | - |
| `skills.treeConnected` | Players: Skill Tree Connected | both | any | service | call, observe, before, after, cancel, override | `skills.functions` | - |
| `skills.uiRebuild` | Players: Skill Ui Rebuild | both | any | service | call | `skills.functions` | - |
| `quests.blockStore` | Quests: Block Store | both | any | service | call | `quests.knowledge` | - |
| `quests.changeListAppend` | Quests: Change List Append | both | any | service | call | `quests.changes` | - |
| `quests.knowledgeApplyOp` | Quests: Knowledge Apply Op | both | any | service | call | `-` | - |
| `quests.knowledgeApplyPlayer` | Quests: Knowledge Apply Player | both | serverTick | service | observe, before, after, cancel, override | `quests.grant_no_xp` | - |
| `quests.knowledgeApplyQueue` | Quests: Knowledge Apply Queue | both | any | service | call, observe, before, after | `-` | - |
| `quests.queryEval` | Quests: Query Eval | both | serverTick | service | call | `quests.journal` | - |
| `quests.localQueryEval` | Quests: Client Journal Query | client | clientMain | service | call | `quests.local_journal` | - |
| `quests.localKnowledgeVersion` | Quests: Client Knowledge Version | client | clientMain | service | call | `quests.local_journal` | - |
| `quests.questReward` | Quests: Quest Reward | both | jobWorker | service | observe, before, after | `quests.quest_rewards` | rewardPaid |
| `quests.staticPlayerFind` | Quests: Static Player Find | both | any | service | call | `-` | - |
| `quests.staticWorldFind` | Quests: Static World Find | both | any | service | call | `-` | - |
| `quests.npcEvalUnlocks` | Quests: Npc Eval Unlocks | both | any | service | call, observe, before, after, cancel, override | `quests.npc_pages` | - |
| `quests.npcRegistrySetUnlocks` | Quests: Npc Registry Set Unlocks | both | any | service | observe, before, after | `-` | - |
| `quests.npcIsUnlocked` | Quests: Npc Is Unlocked | both | any | service | observe, before, after, cancel, override | `quests.npc_pages` | - |
| `quests.npcFind` | Quests: Npc Find | both | any | service | call | `quests.npc_pages` | - |
| `routines.villagerWorker` | Routines: Villager Worker | both | jobWorker | service | observe, before, after, cancel | `routines.decisions` | - |
| `routines.decideTask` | Routines: Decide Task | both | jobWorker | service | observe, before, after, cancel, override | `routines.decisions` | - |
| `routines.setDecision` | Routines: Set Decision | both | jobWorker | service | call, observe, before, after, cancel | `routines.decisions` | - |
| `routines.setState` | Routines: Set State | both | jobWorker | service | call, observe, before, after, cancel | `routines.decisions` | - |
| `routines.finishState` | Routines: Finish State | both | jobWorker | service | call, observe, before, after | `routines.decisions` | - |
| `routines.sleepCheck` | Routines: Sleep Check | both | jobWorker | service | call, observe, before, after, cancel, override | `routines.decisions` | - |
| `routines.processCommands` | Routines: Process Commands | both | jobWorker | service | observe, before, after | `-` | - |
| `routines.baseAdoption` | Routines: Base Adoption | both | jobWorker | service | observe, before, after | `routines.keep_home` | - |
| `settings.sendServerInfo` | Settings: Send Server Info | both | serverTick | service | observe, before, after | `-` | - |
| `settings.worldSettingsStore` | Settings: World Settings Store | client | clientMain | service | call | `settings.world_save` | - |
| `skills.treeLoad` | Skills: Tree Load | both | any | service | observe, before, after | `skills.tree_load` | - |
| `skills.loginCheck` | Skills: Login Check | both | any | service | observe, before, after, cancel, override | `-` | - |
| `skills.levelsValid` | Skills: Levels Valid | both | any | service | call | `skills.functions` | - |
| `skills.writeAccess` | Skills: Write Access | both | any | service | call | `-` | - |
| `skills.isUnlocked` | Skills: Is Unlocked | both | any | service | call, observe, before, after, cancel, override | `skills.shadow` | - |
| `skills.reset` | Skills: Reset | both | any | service | observe, before, after | `skills.shadow` | - |
| `skills.treeUi` | Skills: Tree Ui | client | clientMain | service | observe, before, after | `-` | - |
| `skills.treePage` | Skills: Tree Page | client | clientMain | service | observe, before, after | `skills.canvas` | - |
| `skills.uiLayerBegin` | Skills: Ui Layer Begin | client | clientMain | service | call | `skills.canvas` | - |
| `skills.uiLayerEnd` | Skills: Ui Layer End | client | clientMain | service | call | `skills.canvas` | - |
| `steamguard.reportAchievements` | Steamguard: Report Achievements | client | any | service | observe, before, after, cancel, override | `steam.achievement_guard` | - |
| `time.setTimeOfDay` | Time: Set Time Of Day | both | serverTick | service | call, observe, before, after | `-` | - |
| `time.todToGameTime` | Time: Tod To Game Time | both | serverTick | service | call | `-` | - |
| `time.gameTimeToTod` | Time: Game Time To Tod | both | any | service | call | `time.read` | - |
| `time.getGameTime` | Time: Get Game Time | both | any | service | call | `-` | - |
| `time.setTimeScale` | Time: Set Time Scale | both | serverTick | service | call, observe, before, after, cancel | `time.scale` | - |
| `time.weatherUpdate` | Time: Weather Update | both | serverTick | service | observe, before, after | `-` | - |
| `time.weatherUpdateLayers` | Time: Weather Update Layers | both | serverTick | service | observe, before, after | `-` | - |
| `time.weatherRemoveInstance` | Time: Weather Remove Instance | both | serverTick | service | call | `-` | - |
| `time.weatherStartPhenomenon` | Time: Weather Start Phenomenon | both | serverTick | service | call | `time.weather_choose` | - |
| `tools.historyBegin` | Tools: History Begin | both | jobWorker | service | observe, before, after, cancel, override | `tools.history` | - |
| `tools.historyDiscard` | Tools: History Discard | both | jobWorker | service | call | `tools.history` | - |
| `tools.materialSelector` | Tools: Material Selector | client | clientMain | service | taps only | `-` | body, done, stockRowsRet |
| `tools.materialPreview` | Tools: Material Preview | client | clientMain | service | observe, before, after | `tools.preview` | - |
| `tools.terrainCarveKernel` | Tools: Terrain Carve Kernel | both | jobWorker | service | observe, before, after, cancel, override | `-` | - |
| `tools.terrainCarveDispatch` | Tools: Terrain Carve Dispatch | both | jobWorker | service | observe, before, after, cancel, override | `-` | - |
| `tools.removeBuildingVoxels` | Tools: Remove Building Voxels | both | jobWorker | service | observe, before, after, cancel, override | `-` | - |
| `tools.terrainCostBuild` | Tools: Terrain Cost Build | both | jobWorker | service | observe, before, after, cancel, override | `tools.paid_terrain` | - |
| `tools.terrainCostScale` | Tools: Terrain Cost Scale | both | jobWorker | service | observe, before, after, cancel, override | `tools.paid_terrain` | - |
| `tools.materialListAppend` | Tools: Material List Append | both | jobWorker | service | call | `tools.paid_terrain` | - |
| `ui.ammoFinalizer` | Ui: Ammo Finalizer | client | clientMain | service | observe, before, after | `-` | - |
| `ui.ammoPick` | Ui: Ammo Pick | client | clientMain | service | observe, before, after, cancel | `-` | - |
| `ui.ammoSelectAction` | Ui: Ammo Select Action | client | clientMain | service | observe, before, after, cancel, override | `-` | - |
| `vfx.createInstance` | Vfx: Create Instance | client | any | service | observe, before, after, cancel, override | `-` | - |
| `vfx.fxStart` | Vfx: Fx Start | client | clientMain | service | observe, before, after | `vfx.play` | - |
| `vfx.fxUpdate` | Vfx: Fx Update | client | clientMain | service | observe, before, after | `vfx.play` | - |
| `vfx.fxPlayAt` | Vfx: Fx Play At | client | clientMain | service | call | `vfx.play` | - |
| `vfx.fxPlayAttached` | Vfx: Fx Play Attached | client | clientMain | service | call | `vfx.play` | - |
| `vfx.fxStop` | Vfx: Fx Stop | client | clientMain | service | call | `vfx.play` | - |
| `vfx.fxLookup` | Vfx: Fx Lookup | client | any | service | call | `vfx.play` | - |
| `vfx.setParameter` | Vfx: Set Parameter | client | clientMain | service | call | `vfx.play` | - |
| `vfx.setTransform` | Vfx: Set Transform | client | clientMain | service | call | `vfx.move` | - |
| `vfx.renderCreateVfx` | Vfx: Render Create Vfx | client | any | service | call | `vfx.play` | - |
| `vfx.resolve` | Vfx: Resolve | client | any | service | call | `-` | - |
| `visuals.resolveEquipmentVisuals` | Visuals: Resolve Equipment Visuals | both | jobWorker | service | observe, before, after, cancel | `visuals.equipment` | - |
| `spawn.createEntity` | Spawn: Create Entity | both | any | service | call, observe, before, after, cancel, override | `-` | - |
| `ui.uiScopeOpen` | Ui: Ui Scope Open | client | clientMain | service | call, after | `-` | - |
| `combat.seqAdvance` | Combat: Seq Advance | both | jobWorker | service | taps only | `-` | seqClock |
| `combat.graphWrap` | Combat: Graph Wrap | both | jobWorker | service | taps only | `-` | graphBind |
| `combat.regenProgram` | Combat: Regen Program | both | jobWorker | service | taps only | `combat.regen` | regenAdd |
| `rules.cursorFlags` | Rules: Cursor Flags | both | jobWorker | service | taps only | `-` | cursorFlagsStored, cursorFlagsOccupied, altarPlacementFinal |
| `rules.altarCursorMain` | Rules: Altar Cursor Main | both | jobWorker | service | taps only | `rules.active_altar_placement` | altarPlacementCapture |
| `rules.altarRemovalCheck` | Rules: Altar Removal Check | both | jobWorker | service | taps only | `rules.active_altar_removal` | altarRemovalInhibitor |
| `rules.actorRotation` | Rules: Actor Rotation | both | jobWorker | service | taps only | `rules.glide_steer` | glideSteer |
| `rules.fillUiHealthbar` | Rules: Fill Ui Healthbar | client | clientMain | service | taps only | `rules.healthbar_guard` | healthbarRay |
| `rules.hudCompass` | Rules: Hud Compass | client | clientMain | service | taps only | `-` | playerCompassDistance |
| `rules.playerNameplates` | Rules: Player Nameplates | client | clientMain | service | taps only | `rules.player_nameplate` | playerNameplateDistance |
| `combat.deathProgram` | Combat: Death Program | both | jobWorker | service | taps only | `events.death` | deathBoundary |
| `content.lootContainerGenerate` | Content: Loot Container Generate | both | jobWorker | service | taps only | `-` | contextBuilt |
| `items.getItemVolume` | Get Item Volume | both | any | advanced | call, observe, before, after, cancel, override | `items.volume` | - |
| `weather.sampleAt` | Weather Sample At | both | serverTick | advanced | call, observe, before, after, cancel, override | `weather.sample` | - |
| `players.attrRecompute` | Players: Attribute Recompute | both | any | service | call | `-` | - |
| `players.skillUiRebuild` | Players: Skill Tree UI Rebuild | both | any | service | call | `players.skills` | - |
| `players.skillTreeConnected` | Players: Skill Tree Connected Check | both | any | service | call | `players.skills` | - |
| `tools.rootIdentity` | Tools: Root Identity | client | clientMain | service | before, after, cancel | `tools.identity` | - |
| `preview.appearancePrefix` | Character Preview Appearance Records | client | any | service | call, observe, before, after | `visuals.colors_preview` | - |
| `abilities.specialAbilityUpdate` | Special Ability Update | both | jobWorker | service | taps only | `abilities.special_full` | chargeCheck |
| `ui.playStateUi` | Play State UI | client | clientMain | service | observe, before, after | `-` | - |
| `markers.mapName` | Map Marker Name | client | clientMain | service | call, observe, before, after, override | `-` | - |
| `ui.drawListImage` | Draw List Image | client | clientMain | service | call | `-` | - |
| `ui.clipPush` | Push UI Clip Rectangle | client | clientMain | service | call | `-` | - |
| `creatureFlight.writeVelocity` | Write Velocity Record | both | jobWorker | service | call | `-` | - |
| `world.entityComponent` | Entity Component | both | any | service | call | `-` | - |
| `world.guardedTeleportUpdate` | Teleport System | both | jobWorker | service | observe | `-` | hold |
| `world.despawnCheck` | Despawn Check | both | jobWorker | service | observe | `-` | - |
| `render.outlineColour` | Outline Colour | client | render | service | observe, before, after, override | `-` | - |
| `camera.transform` | Player Camera Transform | client | any | service | observe, before, after | `-` | - |
| `render.view` | Render View | client | render | service | observe, before, after | `-` | - |
| `build.tlsfAllocate` | Pool Allocate | both | any | service | observe, after | `-` | - |
| `ui.clipPop` | Pop UI Clip Rectangle | client | clientMain | service | call | `-` | - |
| `ui.adaptiveTriggers` | Player Adaptive Triggers | client | clientMain | service | observe | `ui.pad_triggers.game` | picked |

## Named calls

One place where a function calls another. A native mod wraps just that call by its name with `wrap_call`; its wrapper has the signature of the function the call goes to. C# mods read them with `GameFunctions.NamedCalls`. When the called function has few callers, wrap the function itself instead. [Wrap one call of a function](../../services/hooks.md#wrap-one-call-of-a-function) says how, what a wrapper can't do and how to ask for a name.

| Named call | Display name | Goes to | Side | Thread | What it is |
|---|---|---|---|---|---|
| `ui.mapCanvasDraw#picture` | Map Canvas Draw: Look up a map tile | `ui.mapPicture` | client | clientMain | Look up a map tile. |
| `ui.chestFooter#hintBar` | Chest Footer Draw: Hint Bar | `ui.actionHints` | client | clientMain | Draws the chest window's key hints. |
| `ui.itemDetail#textColumnEnd` | Item Detail Tooltip Draw: Close the text column | `ui.frameEnd` | client | clientMain | Close the text column. |
| `ui.playerUiUpdate#storageUpgrade` | UI: Player: Storage Upgrade Read | `world.recordTemplatePart` | client | clientMain | - |
| `combat.graphEval#nodeEval` | Animation Graph Evaluator: Node Evaluation | `combat.graphNodeEval` | client | jobWorker | Evaluates a node of the animation graph. |
| `ui.actionHints#hint` | Action Hints Bar: Hint | `ui.actionHint` | client | clientMain | Draws one key hint of the bar; runs once per hint. |
| `client.inputWriter#cameraView` | Client Input Writer: Camera View | `camera.transform` | client | clientMain | Reads where the camera looks, for the input sent with this frame. |
| `preview.localProducer#rowsBegin` | Character Preview Local Producer: Rows Begin | `world.iterBegin` | client | render | - |
| `render.outlinePalette0#group1Colour` | Outline Colour Palette Pass 0: Group 1 Colour | `render.outlineColour` | client | render | Converts the colour of outline group 1 of this palette. |
| `render.outlinePalette0#group2Colour` | Outline Colour Palette Pass 0: Group 2 Colour | `render.outlineColour` | client | render | Converts the colour of outline group 2 of this palette. |
| `render.outlinePalette0#group3Colour` | Outline Colour Palette Pass 0: Group 3 Colour | `render.outlineColour` | client | render | Converts the colour of outline group 3 of this palette. |
| `render.outlinePalette0#group4Colour` | Outline Colour Palette Pass 0: Group 4 Colour | `render.outlineColour` | client | render | Converts the colour of outline group 4 of this palette. |
| `render.outlinePalette1#group1Colour` | Outline Colour Palette Pass 1: Group 1 Colour | `render.outlineColour` | client | render | Converts the colour of outline group 1 of this palette. |
| `render.outlinePalette1#group2Colour` | Outline Colour Palette Pass 1: Group 2 Colour | `render.outlineColour` | client | render | Converts the colour of outline group 2 of this palette. |
| `render.outlinePalette1#group3Colour` | Outline Colour Palette Pass 1: Group 3 Colour | `render.outlineColour` | client | render | Converts the colour of outline group 3 of this palette. |
| `render.outlinePalette1#group4Colour` | Outline Colour Palette Pass 1: Group 4 Colour | `render.outlineColour` | client | render | Converts the colour of outline group 4 of this palette. |
| `items.areaDeposit#kindStock` | Items: Area Deposit: Container Kind | `world.recordTemplatePart` | both | jobWorker | Reads whether containers of this kind take deposits (InventoryCraftingStock, 1 byte). The game reads the answer without a null check. |
| `items.areaDeposit#ownSwitch` | Items: Area Deposit: Container Switch | `world.recordPart` | both | jobWorker | Reads the switch players have on the container itself (DynamicInventoryCraftingStock, 2 bytes: set, on). The game reads the answer without a null check. |
| `players.jumpTypeChooser#tryStep` | Jump Type Chooser: Try Jump Step | `players.jumpStep` | both | jobWorker | Tries one kind of jump. |
| `visuals.dynamicRenderModel#firstRow` | Draw Dynamic Model: First Row | `world.iterNext` | client | clientMain | Asks for the first row before the loop. |
| `visuals.dynamicRenderModel#nextRow` | Draw Dynamic Model: Next Row | `world.iterNext` | client | clientMain | Asks for the next row at the end of the loop. |
| `world.playerSystem#firstRow` | Player System: First Row | `world.iterNext` | both | jobWorker | Asks for the first row before the loop. |
| `world.playerSystem#sleepingCheck` | Player System: Sleeping Check | `combat.actorStateTest` | both | jobWorker | Whether the player is sleeping. |
| `world.playerSystem#nextRow` | Player System: Next Row | `world.iterNext` | both | jobWorker | Asks for the next row at the end of the loop. |
| `world.playerSystem#jumpPressed` | Player System: Jump Pressed | `players.buttonHeld` | both | jobWorker | Whether the jump button changed in this step. |
| `world.playerSystem#updraftCheck` | Player System: Updraft Check | `abilities.abilityTest` | both | jobWorker | Whether the player can use the updraft. |
| `world.playerSystem#updraftStart` | Player System: Updraft Start | `abilities.startSequence` | both | jobWorker | Starts the action sequence after the updraft checks. |
| `world.playerSystem#glidePressed` | Player System: Glide Pressed | `players.buttonHeld` | both | jobWorker | Whether the glide button changed in this step. |
| `world.playerSystem#travelCheck` | Player System: Travel Check | `players.travelRefusal` | client | jobWorker | Whether the player may fast travel now, asked by the player system. |
| `items.areaLootSystem#lootSearch` | Area Loot System: Loot Search | `world.spatialQuery` | both | jobWorker | Searches the world around for loot. |
| `items.lootAction#sourceInventory` | Loot Action: Loot Source Inventory | `items.lootSourceInventory` | both | jobWorker | Looks up the inventory the loot comes out of. |
| `players.fallDamage#firstRow` | Fall Damage System: First Row | `world.iterNext` | both | jobWorker | Asks for the first row before the loop. |
| `players.fallDamage#nextRow` | Fall Damage System: Next Row | `world.iterNext` | both | jobWorker | Asks for the next row at the end of the loop. |
| `players.fallDetection#firstRow` | Fall Detection System: First Row | `world.iterNext` | both | jobWorker | Asks for the first row before the loop. |
| `players.fallDetection#nextRow` | Fall Detection System: Next Row | `world.iterNext` | both | jobWorker | Asks for the next row at the end of the loop. |
| `players.gravity#firstRow` | Gravity System: First Row | `world.iterNext` | both | jobWorker | Asks for the first row before the loop. |
| `players.gravity#terminalSpeed` | Gravity System: Terminal Fall Speed | `players.terminalFallSpeed` | both | jobWorker | Asks for the fastest this body may fall. |
| `players.gravity#nextRow` | Gravity System: Next Row | `world.iterNext` | both | jobWorker | Asks for the next row at the end of the loop. |
| `players.motion#firstRow` | Player Motion System: First Row | `world.iterNext` | both | jobWorker | Asks for the first row before the loop. |
| `players.motion#nextRow` | Player Motion System: Next Row | `world.iterNext` | both | jobWorker | Asks for the next row at the end of the loop. |
| `players.glider#firstRow` | Glider System: First Row | `world.iterNext` | both | jobWorker | Asks for the first row before the loop. |
| `players.glider#nextRow` | Glider System: Next Row | `world.iterNext` | both | jobWorker | Asks for the next row at the end of the loop. |
| `ui.mapInput#pinEditor` | World Map Input: Edit a custom pin name | `ui.pinEditor` | client | clientMain | Edit a custom pin name. |
| `ui.mapMarkerMenu#travelCheck` | Map Marker Menu: Travel Check | `players.travelRefusal` | client | clientMain | Whether the marker menu's fast travel may be used now. |
| `ui.playSelectTile#picture` | Play Tile Picture | `ui.image` | client | clientMain | Resolves the background image inside a Play tile. |
| `players.jumpStep#jumpLearned` | Jump Step: Jump Skill Check | `skills.isUnlocked` | both | jobWorker | Whether the player has learned the skill this jump needs. |
| `world.guardedTeleportUpdate#firstRow` | Teleport System: First Row | `world.iterNext` | both | jobWorker | Asks for the first row before the loop. |
| `world.guardedTeleportUpdate#nextRow` | Teleport System: Next Row | `world.iterNext` | both | jobWorker | Asks for the next row at the end of the loop. |
| `world.actorRotation#gliderItem` | Actor Rotation: Glider Item Lookup | `content.itemRegistryFind` | both | jobWorker | Looks up the item of the glider the actor is turning with. |
| `items.areaDepositTrigger#depositEvents` | Area Deposit Trigger: Deposit Events | `world.collectEvents` | both | jobWorker | Collects the area deposit events. |
| `items.areaDepositTrigger#stationProp` | Area Deposit Trigger: Station Prop Lookup | `world.entityRecord` | both | jobWorker | Looks up the depositing station's prop. |
| `players.controlLocomotion#glidingCheck` | Control Locomotion: Gliding Check | `combat.actorStateTest` | both | jobWorker | Whether the player is gliding, before the dive is handled. |
| `players.controlLocomotion#firstGlideRoll` | Control Locomotion: Glide Roll Start (First Place) | `abilities.triggerSequence` | both | jobWorker | The first of the two places that start the glide roll. |
| `players.controlLocomotion#secondGlideRoll` | Control Locomotion: Glide Roll Start (Second Place) | `abilities.triggerSequence` | both | jobWorker | The second of the two places that start the glide roll. |
| `world.locomotionImpulse#firstRow` | Locomotion Impulse: First Row | `world.iterNext` | both | jobWorker | Asks for the first row before the loop. |
| `world.locomotionImpulse#nextRow` | Locomotion Impulse: Next Row | `world.iterNext` | both | jobWorker | Asks for the next row at the end of the loop. |
| `render.viewCulling#cameraPixelScale` | View Culling Setup: Camera Pixel Scale | `render.cullPixelScale` | client | render | Works out the culling scale for the camera view. |
| `render.viewCulling#subViewCopy` | View Culling Setup: Sub View Copy | `render.cullViewCopy` | client | render | Copies a culling sub view's camera into the list of views. |
| `render.sceneDraw#instanceStage` | Scene Draw: Instance Stage | `render.instanceStage` | client | render | Prepares the scene's model instances for this view. |
| `render.sceneDraw#sceneProjection` | Scene Draw: Scene Projection | `render.projectionMatrix` | client | render | Builds a projection matrix for the frame being drawn. |
| `render.sceneDraw#firstEffectPass` | Scene Draw: First Effect Pass | `render.vfxPass` | client | render | Records the first of the three effect passes. |
| `render.sceneDraw#secondEffectPass` | Scene Draw: Second Effect Pass | `render.vfxPass` | client | render | Records the second of the three effect passes. |
| `render.sceneDraw#thirdEffectPass` | Scene Draw: Third Effect Pass | `render.vfxPass` | client | render | Records the third of the three effect passes. |
| `vfx.effectTick#tableReset` | Effect Frame Tick: Table Reset | `render.bufferFill` | client | render | - |
| `render.viewSetup#projectionClear` | View Projection Setup: Projection Clear | `render.matrixClear` | client | any | Clears the frame's projection matrix before it is built. |
| `render.viewSetup#cameraProjection` | View Projection Setup: Camera Projection | `render.projectionMatrix` | client | any | Builds the camera's projection matrix. |
| `build.voxelMeshJob#regionRead` | Voxel Mesh Job: Region Read | `build.voxelReadBatch` | client | jobWorker | Reads the voxel regions a mesh is built from: the first of two places. |
| `client.cursorEntity#rowsBegin` | Cursor Entity System: Rows Begin | `world.iterBegin` | client | jobWorker | Starts the walk over the program's rows. |
| `client.interactionToggle#rowsBegin` | Interaction Toggle System: Rows Begin | `world.iterBegin` | client | jobWorker | Starts the walk over the program's rows. |
| `camera.playerTransform#firstRow` | Player Camera System: First Row | `world.iterNext` | client | jobWorker | Asks for the first row before the loop. |
| `camera.playerTransform#localPlayerCheck` | Player Camera System: Local Player Check | `players.isLocalPlayer` | client | jobWorker | Whether the row's player is the one at this machine. |
| `camera.playerTransform#cameraView` | Player Camera System: Camera View | `camera.transform` | client | jobWorker | Works out where the player's camera is. |
| `camera.playerTransform#nextRow` | Player Camera System: Next Row | `world.iterNext` | client | jobWorker | Asks for the next row at the end of the loop. |
| `players.useInteraction#useEvent` | Player Use Interaction: Use Event | `gameplay.emitEvent` | client | jobWorker | Sends the event of the use. |
| `combat.rangedAimSnap#aimProjection` | Ranged Aim Snap System: Aim Projection | `render.perspectiveProjection` | client | jobWorker | Builds the projection the aim snap works with. |
| `world.renderTransformLerp#rowsBegin` | Render Transform Smoothing: Rows Begin | `world.iterBegin` | client | jobWorker | Starts the walk over the program's rows. |
| `visuals.moveModel#modelTransform` | Model Movement System: Model Transform | `render.sceneInstanceTransform` | client | jobWorker | Writes a moved model's transform to the render scene. |
| `visuals.renderTransform#rowsBegin` | Render Transform System: Rows Begin | `world.iterBegin` | client | jobWorker | Starts the walk over the program's rows. |
| `visuals.staticRenderModel#firstRow` | Static Render Model System: First Row | `world.iterNext` | client | jobWorker | Asks for the first row before the loop. |
| `visuals.staticRenderModel#nextRow` | Static Render Model System: Next Row | `world.iterNext` | client | jobWorker | Asks for the next row at the end of the loop. |
| `ui.possibleInteractions#rowsBegin` | Possible Interactions System: Rows Begin | `world.iterBegin` | client | jobWorker | Starts the walk over the program's rows. |
| `visuals.animationPose#poseSubmit` | Animation Pose System: Pose Submit | `render.skeletonSubmit` | client | jobWorker | Sends an entity's finished pose to the renderer. |
| `ui.dataUpdate#rowsBegin` | UI Data System: Rows Begin | `world.iterBegin` | client | jobWorker | Starts the walk over the program's rows. |
| `client.inputSample#digitalInput` | Input Sample: Button Input | `client.inputDigital` | client | clientMain | Builds the buttons of the frame's input. |
| `ui.entityScreenMarkers#markerProjection` | Entity Screen Markers: Marker Projection | `render.perspectiveProjection` | client | clientMain | Builds the projection the markers are placed with. |
| `render.graphFrameView#viewProjection` | Frame Graph View: View Projection | `render.perspectiveProjection` | client | render | Builds the view's projection for the render graph. |
| `camera.viewRecordRefresh#projection` | View Record Refresh: Projection | `render.perspectiveProjection` | client | any | Builds the record's projection. |
| `camera.viewRecordRead#projection` | View Record Read: Projection | `render.perspectiveProjection` | client | any | Builds the copy's projection. |
| `ui.airborneHints#cancelHint` | Airborne Action Hints: Cancel Hint | `ui.hintRow` | client | clientMain | Draws the second of the four key hints: cancel. |
| `ui.collectionMenu#hintBar` | Collection Menu: Hint Bar | `ui.actionHints` | client | clientMain | Draws the window's key hints. |
| `ui.survivalMeters#shroudTimer` | Survival Meters: Shroud Timer | `ui.hudShroudTimer` | client | clientMain | Draws the Shroud timer: the first of the two places. |
| `ui.survivalMeters#shroudMessage` | Survival Meters: Draw the message below the timer | `ui.hudShroudMessage` | client | clientMain | Draw the message below the timer. |
| `ui.itemDetailFooter#hintBar` | Item Detail Footer: Hint Bar | `ui.actionHints` | client | clientMain | Draws the window's key hints. |
| `ui.travelPrompt#travelCheck` | Travel Prompt: Travel Check | `players.travelRefusal` | client | clientMain | Whether the player may fast travel now. |
| `ui.loreMenu#hintBar` | Lore Menu: Hint Bar | `ui.actionHints` | client | clientMain | Draws the window's key hints. |
| `ui.mainMenu#playEntry` | Main Menu: Play Entry | `ui.mainMenuEntry` | client | clientMain | Draws the main menu's Play entry. |
| `ui.mapControlHints#travelCheck` | Map Control Hints: Travel Check | `players.travelRefusal` | client | clientMain | Whether the player may fast travel now. |
| `ui.mapTravelNote#travelCheck` | Map Travel Note: Travel Check | `players.travelRefusal` | client | clientMain | Whether the player may fast travel now. |
| `ui.materialCatalog#hintBar` | Material Catalog: Hint Bar | `ui.actionHints` | client | clientMain | Draws the window's key hints. |
| `ui.playSelectMenu#tileFocus` | Play Menu: Tile Focus Group | `ui.focusGroupBegin` | client | clientMain | Starts the focus group of the tiles. |
| `ui.playSelectMenu#tileRow` | Play Menu: Space Between Tiles | `ui.tileRowBegin` | client | clientMain | Opens the row containing Start and Join. |
| `ui.playSelectMenu#tileSize` | Play Menu: Tile Size | `ui.frameSetSize` | client | clientMain | Sets the size of the tile the game calls sessionStarterTile. |
| `ui.playSelectMenu#joinTileSize` | Play Menu: Join Tile Size | `ui.frameSetSize` | client | clientMain | Sets the size of the Join tile. |
| `ui.playSelectMenu#sessionStarterTile` | Play Menu: Session Starter Tile | `ui.uiScopeOpen` | client | clientMain | Opens the box of the tile the game calls sessionStarterTile. |
| `ui.savedWorldInspector#hintBar` | Saved World Inspector: Hint Bar | `ui.actionHints` | client | clientMain | Draws the window's key hints. |
| `ui.textInputDialog#titleText` | Text Input Dialog: Title | `ui.nativeTextLine` | client | clientMain | Builds the title above the input field. |
| `ui.textInputDialog#emptyHint` | Text Input Dialog: Empty Field Hint | `ui.nativeTextLine` | client | clientMain | Builds the hint shown when the input field is empty. |
| `ui.textInputDialog#messageLine` | Text Input Dialog: Message Line | `ui.nativeTextLine` | client | clientMain | Builds each line of the dialog message inside the line loop. |
| `ui.textInputDialog#firstFieldState` | Text Input Dialog: First Field State | `chat.textInputState` | client | clientMain | Fetches the text field's state, the first of five places in the dialog that do. |
| `ui.textInputDialog#secondFieldState` | Text Input Dialog: Second Field State | `chat.textInputState` | client | clientMain | Fetches the text field's state, the second of five places in the dialog that do. |
| `ui.textInputDialog#thirdFieldState` | Text Input Dialog: Third Field State | `chat.textInputState` | client | clientMain | Fetches the text field's state, the third of five places in the dialog that do. |
| `ui.textInputDialog#buttonRowEnd` | Text Input Dialog: Button Row End | `ui.uiScopeClose` | client | clientMain | Closes the row of the dialog's buttons. |
| `ui.textInputDialog#fourthFieldState` | Text Input Dialog: Fourth Field State | `chat.textInputState` | client | clientMain | Fetches the text field's state, the fourth of five places in the dialog that do. |
| `ui.textInputDialog#fifthFieldState` | Text Input Dialog: Fifth Field State | `chat.textInputState` | client | clientMain | Fetches the text field's state, the fifth of five places in the dialog that do. |
| `players.localTravelRefusal#travelCheck` | Local Travel Refusal: Travel Check | `players.travelRefusal` | client | clientMain | Whether the player may fast travel now. |
| `client.cursor#rowsBegin` | Cursor System: Rows Begin | `world.iterBegin` | client | jobWorker | Starts the walk over the program's rows. |
| `items.actionbarSetup#rowsBegin` | Action Bar Setup System: Rows Begin | `world.iterBegin` | both | jobWorker | Starts the walk over the program's rows. |
| `visuals.collectionModels#rowsBegin` | Collection Models System: Rows Begin | `world.iterBegin` | client | jobWorker | Starts the walk over the program's rows. |
| `items.inventorySetup#rowsBegin` | Inventory Setup System: Rows Begin | `world.iterBegin` | both | jobWorker | Starts the walk over the program's rows. |
| `items.inventorySetupInit#rowsBegin` | Inventory Setup Init System: Rows Begin | `world.iterBegin` | both | jobWorker | Starts the walk over the program's rows. |
| `ui.unlockedRecipes#rowsBegin` | Unlocked Recipes UI System: Rows Begin | `world.iterBegin` | client | jobWorker | Starts the walk over the program's rows. |
| `build.tileReads#firstPoll` | Finished Tile Reads: First finished tile | `build.tilePoll` | both | any | First finished tile. |
| `build.tileReads#nextPoll` | Finished Tile Reads: Next finished tile | `build.tilePoll` | both | any | Next finished tile. |
| `render.fogUpdate#fogModelLoad` | Fog Update: Load Fog Model | `render.fogModelLoad` | client | render | Loads the fog model selected by the renderer. |
| `render.sceneLevelUpdate#fogModelUpdate` | Scene Level Update: Update Fog Models | `render.fogModelUpdate` | client | render | Updates the scene's fog models for this level. |
| `ui.mapPictureJob#copy` | Map Picture Loading Job: Copy the loaded picture | `ui.mapPictureCopy` | client | jobWorker | Copy the loaded picture. |
| `ui.shroudSounds#deadly` | Shroud Sounds: Enter deadly Shroud | `ui.playSound` | client | clientMain | Enter deadly Shroud. |
| `ui.shroudSounds#enter` | Shroud Sounds: Enter normal Shroud | `ui.playSoundPaused` | client | clientMain | Enter normal Shroud. |
| `ui.lootHud#itemView` | Loot Window: Show the selected item | `ui.itemView` | client | clientMain | Show the selected item. |
| `world.shroudStep#update` | World Shroud Step: Apply the world mapping | `world.shroudUpdate` | both | serverTick | Apply the world mapping. |
| `world.shroudCreate#update` | Create Shroud Mapping: First update of a new mapping | `world.shroudUpdate` | both | any | First update of a new mapping. |
| `world.shroudClientStep#update` | Client Shroud Step: Apply the client mapping | `world.shroudUpdate` | client | clientMain | Apply the client mapping. |
| `world.shroudRootGone#clear` | World Shroud Root Gone: Clear Patch | `world.shroudSet` | both | jobWorker | Clear the root's patch in the server world. |
| `world.shroudClientRootGone#clear` | Client Shroud Root Gone: Clear Patch | `world.shroudSet` | client | jobWorker | Clear the root's patch in the player's own world. |
| `render.primaryFrame#primaryView` | Primary Frame: Primary View | `render.view` | client | render | Draw the player's main view into its frame target. |

## Functions in detail

### `ui.gameUiFrame`

Client per-frame game UI update pass. Runs on the client main UI thread once per frame.

- Stable id: `0x00360001`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: 0 `uiSystem`: pointer (ArgInt), 1 `arg2`: pointer (ArgInt)
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `slotLoaded` | observe | no | `ui.character_preview_backend` | uiSlot | - | `0x0` |
| `confirmInsert` | observe | no | `-` | - | - | `0x0` |
| `screenBegin` | observe | no | `-` | - | - | `0x0` |

### `ui.dispatchCommand`

Dispatches a client UI inventory or equipment command packet to the game client.

- Stable id: `0x00360003`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: call, observe, before, after
- Arguments: 0 `client`: pointer (ArgInt), 1 `cmd`: pointer (ArgInt)
- Returns: nothing

### `items.equipItem`

Equips an item from an inventory slot into an equipment slot inside an inventory transaction.

- Stable id: `0x00360005`
- Side and thread: both, jobWorker
- Tier: advanced; capability: `-`
- Stages: call, observe, before, after, cancel
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `tx`: pointer (ArgInt), 2 `fromSlot`: slot id (ArgInt), 3 `equipSlot`: enum (ArgInt)
- Returns: pointer

### `combat.applyDamage`

Scope anchor for the game's damage computation. Observed through six checked read-only mid-function taps.

- Stable id: `0x00360006`
- Side and thread: both, jobWorker
- Tier: service; capability: `combat.damage_calc`
- Stages: taps only
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `args`: pointer (ArgInt), 2 `ctx`: pointer (ArgInt)
- Returns: pointer

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `damageRaw` | observe | yes | `combat.damage_calc` | rawSum, frameBase | - | `0x0` |
| `damageHit` | observe | yes | `combat.damage_calc` | hitSum, frameBase, critChance, critFactor, weaponScale, statScale | - | `0x0` |
| `damageTarget` | observe | yes | `combat.damage_calc` | frameBase | - | `0x0` |
| `damageFinal` | observe | yes | `combat.damage_calc` | finalSum, frameBase, stackPtr, attacker, target, attackCategory | - | `0x0` |
| `damageQueued` | observe | yes | `combat.damage_calc` | hitRecord, frameBase | - | `0x0` |
| `damageQueuedFallback` | observe | yes | `combat.damage_calc` | hitRecord, frameBase | - | `0x0` |

### `world.getComponent`

Reads an ECS component slice for an entity by component type hash.

- Stable id: `0x00360007`
- Side and thread: both, any
- Tier: advanced; capability: `-`
- Stages: call, observe, before, after
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `world`: pointer (ArgInt), 2 `typeHash`: u32 (ArgInt), 3 `entity`: entity id (ArgInt)
- Returns: pointer

### `world.getTemplateComponent`

Returns a pointer to an entity's immutable template component by type hash.

- Stable id: `0x00360008`
- Side and thread: both, any
- Tier: advanced; capability: `-`
- Stages: call
- Arguments: 0 `world`: pointer (ArgInt), 1 `typeHash`: u32 (ArgInt), 2 `entityId`: entity id (ArgInt)
- Returns: pointer

### `world.getEntityTransform`

Returns a pointer to an entity's world transform.

- Stable id: `0x00360009`
- Side and thread: both, any
- Tier: advanced; capability: `-`
- Stages: call
- Arguments: 0 `world`: pointer (ArgInt), 1 `entityId`: entity id (ArgInt)
- Returns: read-only pointer

### `ui.frameEnd`

Ends an open native UI frame/stack builder scope.

- Stable id: `0x00360015`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `builder`: pointer (ArgInt)
- Returns: nothing

### `ui.nativeTextLine`

Constructs a native UI text line object from a GameText view and style descriptor.

- Stable id: `0x0036001e`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `out`: return buffer (ArgInt), 1 `text`: read-only pointer (ArgInt), 2 `style`: read-only pointer (ArgInt), 3 `mode`: u32 (ArgInt)
- Returns: pointer

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `body` | observe | no | `ui.item_detail` | textView | - | `0x0` |

### `ui.nativeTextDraw`

Emits a constructed native UI text line object into the active layout.

- Stable id: `0x0036001f`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `textObj`: pointer (ArgInt)
- Returns: nothing

### `ui.mainMenuEntry`

Draws one main menu button entry and returns whether it was activated; Kiln injects mod menu buttons before the Settings entry (caller checked against MainMenuSettingsA/B).

- Stable id: `0x00360025`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: call, before
- Arguments: 0 `state`: pointer (ArgInt), 1 `desc`: read-only pointer (ArgInt)
- Returns: bool

### `ui.systemMenuEntry`

Draws a standard menu button entry and returns whether it was clicked; hooked in System Menu (caller checked against SystemMenuSettings) and called by chest/altar screen rows.

- Stable id: `0x00360026`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: call, before, after
- Arguments: 0 `text`: read-only pointer (ArgInt), 1 `flags`: u8 (ArgInt), 2 `attention`: u8 (ArgInt)
- Returns: bool

### `ui.craftingMenu`

Builds the active crafting menu frame; Kiln tracks active crafting station entity and category.

- Stable id: `0x00360027`
- Side and thread: client, clientMain
- Tier: service; capability: `ui.crafting`
- Stages: before, after
- Arguments: 0 `packed`: u64 (ArgInt), 1 `select`: s32 (ArgInt)
- Returns: pointer

### `chat.chatLogAdd`

Appends a line to the game's chat log buffer.

- Stable id: `0x00360028`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `chatSystem`: pointer (ArgInt), 2 `type`: u8 (ArgInt), 3 `text`: read-only pointer (ArgInt), 4 `tag1`: u32 (ArgInt), 5 `tag2`: u32 (ArgInt), 6 `connection`: u32 (ArgInt), 7 `account`: u64 (ArgInt), 8 `time`: read-only pointer (ArgInt)
- Returns: pointer

### `items.guidToItemId`

Converts a 16-byte interaction sequence GUID to its numeric sequence id.

- Stable id: `0x0036004b`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `guid`: read-only pointer (ArgInt)
- Returns: u32

### `ui.mapCanvasDraw`

Draws the interactive world map canvas; Kiln captures zoom/pan/cursor view state and injects custom map layers.

- Stable id: `0x0036004d`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: before, after
- Arguments: 0 `scope`: pointer (ArgInt), 1 `view`: read-only pointer (ArgInt)
- Returns: nothing

### `ui.mapViewFocus`

Centers the map viewport onto a world XZ point.

- Stable id: `0x0036004f`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `view`: pointer (ArgInt), 1 `point`: read-only pointer (ArgInt), 2 `moveCursor`: bool (ArgInt)
- Returns: nothing

### `rules.fogDiscover`

Reveals circular fog-of-war around a world XZ coordinate; Kiln captures the FogOfWar pointer and exposes mod fog reveal calls.

- Stable id: `0x00360053`
- Side and thread: client, jobWorker
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel
- Arguments: 0 `fow`: pointer (ArgInt), 1 `xz`: read-only pointer (ArgInt), 2 `range`: f32 (ArgF32)
- Returns: nothing

### `ui.confirmRenderer`

Draws a native modal Yes/No confirmation dialog and returns true once the player responds.

- Stable id: `0x00360057`
- Side and thread: client, clientMain
- Tier: service; capability: `ui.confirm`
- Stages: call, before
- Arguments: 0 `answer`: pointer (ArgInt), 1 `title`: read-only pointer (ArgInt), 2 `body`: read-only pointer (ArgInt), 3 `yesLabel`: read-only pointer (ArgInt), 4 `noLabel`: read-only pointer (ArgInt)
- Returns: bool

### `ui.doAllDamagePoints`

Per-frame entry drawing all active floating damage numbers on the client HUD.

- Stable id: `0x00360058`
- Side and thread: client, clientMain
- Tier: service; capability: `ui.damage_numbers`
- Stages: before, after
- Arguments: 0 `uiState`: pointer (ArgInt)
- Returns: nothing

### `ui.centerMessagePush`

Pushes a center-screen banner notification entry into the game's banner ring buffer.

- Stable id: `0x0036005e`
- Side and thread: client, clientMain
- Tier: service; capability: `ui.hud.banner`
- Stages: call
- Arguments: 0 `entry`: read-only pointer (ArgInt)
- Returns: nothing

### `ui.itemDetail`

Draws an item tooltip/detail panel; hooked to maintain a per-thread detail stack and supply 6 nested tooltip insertion and probe taps.

- Stable id: `0x00360060`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: before, after
- Arguments: 0 `detail`: pointer (ArgInt), 1 `flag`: u8 (ArgInt)
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `headerModel` | observe | no | `-` | frameBase, itemInfo | - | `0x0` |
| `statsModel` | observe (mutates memory) | no | `-` | statsModel, itemInfo | - | `0x0` |
| `statsBlockCall` | observe | no | `-` | itemInfo | - | `0x0` |
| `afterStats` | observe | no | `-` | itemInfo | - | `0x0` |
| `contentEnd` | observe | no | `ui.tooltip.lines` | itemInfo, frameBase | - | `0x0` |
| `linesAppend` | observe | no | `-` | itemInfo, frameBase | - | `0x0` |

### `ui.itemSlot`

Draws an inventory/actionbar/container item slot; hosts geometry and slot-bar nested taps.

- Stable id: `0x00360062`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: before, after
- Arguments: 0 `out`: pointer (ArgInt), 1 `descriptor`: pointer (ArgInt), 2 `options`: read-only pointer (ArgInt), 3 `context`: pointer (ArgInt)
- Returns: pointer

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `geometry` | observe | no | `-` | slotNode, rectPtr | - | `0x0` |
| `barDraw` | observe (mutates memory) | no | `ui.values.slot` | barDesc, itemView | - | `0x0` |

### `ui.playerUiUpdate`

Client player_ui ECS update pass; hosts 4 mid-function taps across HUD updates, entity-screen merges, backpack vector growth, and held-item fuel.

- Stable id: `0x00360063`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: before, after
- Arguments: 0 `iterator`: pointer (ArgInt)
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `entityScreenMerge` | observe (mutates memory) | no | `ui.entity_screens` | playData | - | `0x0` |
| `playCapture` | observe | no | `-` | playData | - | `0x0` |
| `backpackLocalModelFill` | observe (mutates memory) | yes | `ui.backpack_scroll` | inventoryModel | - | `0x0` |
| `heldItemCapture` | observe | no | `ui.values.held` | playData, networkFuel, stackPtr | - | `0x0` |
| `playerNearDistance` | modify | no | `rules.player_near` | - | nearDistSq | `0x1` |
| `playerNearDistanceExtra` | modify | no | `rules.player_near_extra` | - | nearDistSq | `0x1` |

### `items.inventoryAddItems`

Stages adding items into an inventory inside a transaction.

- Stable id: `0x00360067`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `tx`: pointer (ArgInt), 2 `owner`: entity id (ArgInt), 3 `slot`: slot id (ArgInt), 4 `item`: u32 (ArgInt), 5 `count`: u32 (ArgInt), 6 `level`: pointer (ArgInt), 7 `rarity`: pointer (ArgInt), 8 `fuel`: pointer (ArgInt)
- Returns: pointer

### `items.inventoryRemoveItems`

Stages removing items from an inventory inside a transaction.

- Stable id: `0x00360068`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `tx`: pointer (ArgInt), 2 `owner`: entity id (ArgInt), 3 `item`: u32 (ArgInt), 4 `slot`: slot id (ArgInt), 5 `count`: u32 (ArgInt)
- Returns: pointer

### `items.inventoryCommit`

Commits all staged operations in an inventory transaction.

- Stable id: `0x00360069`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `tx`: pointer (ArgInt)
- Returns: nothing

### `world.readOther`

Reads another entity's component slice using a program accessor.

- Stable id: `0x0036006d`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `storage`: pointer (ArgInt), 2 `accessor`: u64 (ArgInt), 3 `entity`: entity id (ArgInt)
- Returns: pointer

### `items.writeOther`

Returns a writable component slice and marks it dirty in the job tracker.

- Stable id: `0x0036006e`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `storage`: pointer (ArgInt), 2 `tracker`: pointer (ArgInt), 3 `accessor`: u64 (ArgInt), 4 `entity`: entity id (ArgInt), 5 `flag`: u8 (ArgInt)
- Returns: pointer

### `items.jobStorage`

Returns the entity storage pointer for an ECS job.

- Stable id: `0x0036006f`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `job`: pointer (ArgInt)
- Returns: pointer

### `content.itemRegistryFind`

Looks up an item info* by item id in ItemRegistry.

- Stable id: `0x00360072`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after, override
- Arguments: 0 `itemId`: u32 (ArgInt), 1 `registry`: pointer (ArgInt)
- Returns: pointer

### `world.registerProgram`

Registers an ECS program descriptor into a world (fallback when kiln.world is absent).

- Stable id: `0x00360074`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel
- Arguments: 0 `world`: pointer (ArgInt), 1 `desc`: read-only pointer (ArgInt), 2 `disabled`: bool (ArgInt)
- Returns: bool

### `world.registerAllPrograms`

Game world boot program registration pass (fallback post-hook when kiln.world is absent).

- Stable id: `0x00360075`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel
- Arguments: 0 `world`: pointer (ArgInt)
- Returns: nothing

### `world.iterBegin`

Populates a program's component/singleton iterator buffer from ProgramContext.

- Stable id: `0x00360076`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `ctx`: pointer (ArgInt), 1 `iter`: pointer (ArgInt), 2 `size`: u32 (ArgInt)
- Returns: nothing

### `items.attrFind`

Looks up an attribute descriptor by attribute id in AttributeRegistry.

- Stable id: `0x00360077`
- Side and thread: both, any
- Tier: advanced; capability: `-`
- Stages: call, observe, before, after
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `attribute`: u32 (ArgInt), 2 `registry`: pointer (ArgInt)
- Returns: pointer

### `items.attrChanged`

Re-runs float attribute formulas and clamps on a component (Fuel, Durability).

- Stable id: `0x00360078`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `component`: pointer (ArgInt), 1 `registry`: pointer (ArgInt)
- Returns: nothing

### `items.attrChangedU32`

Re-runs u32 attribute formulas and clamps on a component (Level).

- Stable id: `0x00360079`
- Side and thread: both, any
- Tier: service; capability: `items.gear`
- Stages: call
- Arguments: 0 `component`: pointer (ArgInt), 1 `registry`: pointer (ArgInt)
- Returns: nothing

### `items.recipeApply`

Applies a crafting recipe inside an inventory transaction (0 ok, 2 no room, 4 requirements, 5 props).

- Stable id: `0x0036007a`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after
- Arguments: 0 `tx`: pointer (ArgInt), 1 `recipe`: read-only pointer (ArgInt), 2 `inputs`: read-only pointer (ArgInt), 3 `props`: u64 (ArgInt), 4 `station`: read-only pointer (ArgInt), 5 `workshop`: read-only pointer (ArgInt), 6 `owner`: entity id (ArgInt), 7 `count`: s32 (ArgInt)
- Returns: u32

### `items.slotTransfer`

Moves a stack (mode 0 all, 1 half, 2 one) from src slot to dst slot inside a transaction. Mode 0 onto another item swaps the two. An override that refuses writes a nonzero error byte into resultOut: every caller then rolls its transaction back.

- Stable id: `0x0036007b`
- Side and thread: both, jobWorker
- Tier: service; capability: `items.move`
- Stages: call, override
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `tx`: pointer (ArgInt), 2 `dstSlot`: slot id (ArgInt), 3 `srcSlot`: slot id (ArgInt), 4 `mode`: s32 (ArgInt)
- Returns: pointer

### `items.slotTransferAmount`

Moves a chosen number of items (1 to 65535) from src slot to dst slot inside a transaction: what fits of it, with result value 0 (count the slot to see what moved). Never pass 0.

- Stable id: `0x003602a1`
- Side and thread: both, jobWorker
- Tier: service; capability: `items.move`
- Stages: call, override
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `tx`: pointer (ArgInt), 2 `dstSlot`: slot id (ArgInt), 3 `srcSlot`: slot id (ArgInt), 4 `amount`: u16 (ArgInt)
- Returns: pointer

### `items.quickStack`

Quick-stacks matching items from `from` into `to` inside an inventory transaction.

- Stable id: `0x0036007c`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call, before, after, cancel, override
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `tx`: pointer (ArgInt), 2 `toEntity`: entity id (ArgInt), 3 `fromEntity`: entity id (ArgInt), 4 `feedback`: pointer (ArgInt)
- Returns: pointer

### `items.moveAll`

Moves all movable stacks from `from` to `to` inside an inventory transaction.

- Stable id: `0x0036007d`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call, before, after, cancel, override
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `tx`: pointer (ArgInt), 2 `fromEntity`: entity id (ArgInt), 3 `toEntity`: entity id (ArgInt), 4 `mode`: u32 (ArgInt), 5 `flag`: u8 (ArgInt)
- Returns: pointer

### `items.unequipItem`

Unequips an item from an equipment slot into an inventory slot inside an inventory transaction.

- Stable id: `0x0036007e`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `tx`: pointer (ArgInt), 2 `targetSlot`: slot id (ArgInt), 3 `equipSlot`: enum (ArgInt)
- Returns: pointer

### `items.itemPower`

Fills one used-item impact entry and computes its item power.

- Stable id: `0x00360084`
- Side and thread: both, jobWorker
- Tier: service; capability: `items.gear.power`
- Stages: after
- Arguments: 0 `entry`: pointer (ArgInt), 1 `info`: read-only pointer (ArgInt), 2 `ctx`: pointer (ArgInt), 3 `jobRef`: pointer (ArgInt)
- Returns: u64

### `items.wearItem`

Debits durability on an item entity via tracked Durability accessor and actor skills.

- Stable id: `0x00360085`
- Side and thread: both, jobWorker
- Tier: service; capability: `items.tool_wear_debit`
- Stages: call, before, after
- Arguments: 0 `durabilityWrite`: u64 (ArgInt), 1 `skillsRead`: u64 (ArgInt), 2 `actor`: entity id (ArgInt), 3 `itemEntity`: entity id (ArgInt), 4 `delta`: s32 (ArgInt), 5 `env`: pointer (ArgInt)
- Returns: nothing

### `items.wearDelta`

Applies a durability delta directly to a Durability component.

- Stable id: `0x00360086`
- Side and thread: both, jobWorker
- Tier: service; capability: `items.tool_wear_debit`
- Stages: call, observe, before, after
- Arguments: 0 `durability`: pointer (ArgInt), 1 `skills`: read-only pointer (ArgInt), 2 `delta`: s32 (ArgInt), 3 `notifyActor`: entity id (ArgInt), 4 `env`: pointer (ArgInt)
- Returns: nothing

### `stations.baseAtPosition`

Finds which player base contains a world position.

- Stable id: `0x00360091`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `bases`: pointer (ArgInt), 2 `position`: read-only pointer (ArgInt)
- Returns: pointer

### `stations.autoTransferRecipe`

Transfers recipe ingredients from base stock/player into a production station inside a transaction.

- Stable id: `0x00360092`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `tx`: pointer (ArgInt), 1 `stock`: read-only pointer (ArgInt), 2 `inputs`: read-only pointer (ArgInt), 3 `station`: entity id (ArgInt), 4 `crafts`: u16 (ArgInt), 5 `waterCharges`: u32 (ArgInt), 6 `player`: entity id (ArgInt)
- Returns: s32

### `stations.autoTransferItem`

Transfers a single ingredient item into a production station inside a transaction.

- Stable id: `0x00360093`
- Side and thread: both, jobWorker
- Tier: service; capability: `stations.fill_items`
- Stages: call
- Arguments: 0 `tx`: pointer (ArgInt), 1 `stock`: read-only pointer (ArgInt), 2 `item`: u32 (ArgInt), 3 `station`: entity id (ArgInt), 4 `amount`: u16 (ArgInt), 5 `player`: entity id (ArgInt)
- Returns: s32

### `stations.resolveRecipeInputs`

Resolves category-selected recipe inputs into a DynamicArray<RecipeItemStack>.

- Stable id: `0x00360094`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `recipe`: read-only pointer (ArgInt), 1 `inputsOut`: pointer (ArgInt), 2 `selections`: read-only pointer (ArgInt), 3 `recipes`: pointer (ArgInt)
- Returns: nothing

### `stations.factorySpeed`

Returns the world's factory crafting speed multiplier from BalancingRegistry.

- Stable id: `0x00360096`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `balancing`: pointer (ArgInt)
- Returns: f32

### `stations.clientUiActionStatus`

Queries whether a station UI action (such as +1/+10 fill) is enabled.

- Stable id: `0x0036009a`
- Side and thread: client, clientMain
- Tier: service; capability: `stations.fill_ui`
- Stages: after, override
- Arguments: 0 `ui`: pointer (ArgInt), 1 `station`: entity id (ArgInt), 2 `recipe`: u32 (ArgInt), 3 `item`: u32 (ArgInt), 4 `amount`: u32 (ArgInt), 5 `queryType`: u32 (ArgInt), 6 `selections`: read-only pointer (ArgInt)
- Returns: u32

### `stations.clientUiAvailableCount`

Computes the available count of an item for crafting and station UI screens.

- Stable id: `0x0036009b`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: after, override
- Arguments: 0 `item`: u32 (ArgInt), 1 `view`: read-only pointer (ArgInt), 2 `stock`: read-only pointer (ArgInt)
- Returns: u32

### `gems.gemAction`

Handles a player's Shroud Forge action (Slot, Unslot, Upgrade, Recycle).

- Stable id: `0x0036009d`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel
- Arguments: 0 `iter`: pointer (ArgInt)
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `paySlot` | modify | no | `-` | txOrOut, txOrLines, owner, itemOrMult, stackPtr | owner | `0x1000000` |
| `payUnslot` | modify | no | `gems.payers` | txOrOut, txOrLines, owner, itemOrMult, stackPtr | owner | `0x1000000` |
| `payUpgrade` | modify | no | `gems.payers` | txOrOut, txOrLines, owner, itemOrMult, stackPtr | owner | `0x1000000` |
| `recycleGive` | modify | no | `gems.payers` | owner | owner | `0x1000000` |
| `unslotMoveCall` | modify | no | `gems.payers` | owner | owner | `0x2000000` |

### `gems.gemSlotCost`

Computes the essence cost to socket a gem.

- Stable id: `0x0036009f`
- Side and thread: both, any
- Tier: service; capability: `gems.craft`
- Stages: call
- Arguments: 0 `maxLevel`: u32 (ArgInt), 1 `multiplier`: f32 (ArgF32), 2 `modifier`: f32 (ArgF32), 3 `balancing`: pointer (ArgInt)
- Returns: u64

### `gems.gemUnslotCost`

Computes the essence cost to unsocket a gem.

- Stable id: `0x003600a0`
- Side and thread: both, any
- Tier: service; capability: `gems.craft`
- Stages: call
- Arguments: 0 `maxLevel`: u32 (ArgInt), 1 `multiplier`: f32 (ArgF32), 2 `modifier`: f32 (ArgF32), 3 `balancing`: pointer (ArgInt)
- Returns: u64

### `gems.gemUpgradeCost`

Computes the essence cost to upgrade a socketed gem.

- Stable id: `0x003600a1`
- Side and thread: both, any
- Tier: service; capability: `gems.craft`
- Stages: call
- Arguments: 0 `level`: u32 (ArgInt), 1 `maxLevel`: u32 (ArgInt), 2 `multiplier`: f32 (ArgF32), 3 `modifier`: f32 (ArgF32), 4 `balancing`: pointer (ArgInt)
- Returns: u64

### `gems.gemRecycleYield`

Computes the essence yield when recycling a gem.

- Stable id: `0x003600a2`
- Side and thread: both, any
- Tier: service; capability: `gems.craft`
- Stages: call
- Arguments: 0 `level`: u32 (ArgInt), 1 `maxLevel`: u32 (ArgInt), 2 `balancing`: pointer (ArgInt)
- Returns: u64

### `gems.materialMultiplier`

Computes the recipe material multiplier for a gem forge material.

- Stable id: `0x003600a3`
- Side and thread: both, any
- Tier: service; capability: `gems.craft`
- Stages: call
- Arguments: 0 `material`: u32 (ArgInt), 1 `key`: u32 (ArgInt), 2 `recipes`: pointer (ArgInt)
- Returns: f32

### `gems.payMaterial`

Removes a single material item without a preferred slot inside a transaction.

- Stable id: `0x003600a5`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `tx`: pointer (ArgInt), 2 `entity`: entity id (ArgInt), 3 `item`: u32 (ArgInt), 4 `count`: u32 (ArgInt)
- Returns: pointer

### `dyes.tintAction`

Handles a player's armor tint action inside an ECS program update.

- Stable id: `0x003600a7`
- Side and thread: both, jobWorker
- Tier: service; capability: `crafting.dye_sources`
- Stages: before, cancel, override
- Arguments: 0 `action`: read-only pointer (ArgInt), 1 `iter`: read-only pointer (ArgInt)
- Returns: nothing

### `world.currentEntityId`

Reads the current player entity id from the tint program's ProgramContext.

- Stable id: `0x003600a8`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `ctx`: pointer (ArgInt), 1 `entityOut`: pointer (ArgInt)
- Returns: pointer

### `dyes.clientPaletteGrid`

Draws the dye palette selection grid in the client tinting screen.

- Stable id: `0x003600a9`
- Side and thread: client, clientMain
- Tier: service; capability: `crafting.dye_ui`
- Stages: before, after
- Arguments: 0 `state`: pointer (ArgInt)
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `rowCount` | modify | no | `crafting.dye_ui` | rowView, count | count | `0x10000` |
| `detailCount` | modify | no | `crafting.dye_ui` | itemId, count | count | `0x10000` |

### `respec.freeSkills`

Returns whether the game's free-skills mode is enabled.

- Stable id: `0x003600ac`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: none
- Returns: bool

### `content.recipeFind`

Looks up a recipe descriptor pointer by recipe id in RecipeRegistry.

- Stable id: `0x003600ad`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `recipeId`: u32 (ArgInt), 1 `registry`: pointer (ArgInt)
- Returns: pointer

### `gameplay.programTime`

Reads the current simulation clock timestamp (int64 ns) from ProgramContext.

- Stable id: `0x003600ae`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `ctx`: pointer (ArgInt), 1 `timeOut`: pointer (ArgInt)
- Returns: pointer

### `gameplay.deliverEvents`

Delivers incoming client events to entity storage on the server tick.

- Stable id: `0x003600af`
- Side and thread: both, serverTick
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `storage`: pointer (ArgInt), 1 `arg2`: u64 (ArgInt), 2 `arg3`: u64 (ArgInt), 3 `arg4`: u64 (ArgInt)
- Returns: u64

### `rules.applyMaterials`

Applies building material costs/refunds for placement/dismantling.

- Stable id: `0x003600b0`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel
- Arguments: 0 `ctx`: pointer (ArgInt), 1 `list`: pointer (ArgInt), 2 `take`: u8 (ArgInt)
- Returns: bool

### `rules.recipePayAlt`

Alternate recipe payment path used by client dry-run craft preview when tx flags bit is set.

- Stable id: `0x003600b1`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `tx`: pointer (ArgInt), 1 `costs`: pointer (ArgInt), 2 `owner`: entity id (ArgInt), 3 `multiplier`: u32 (ArgInt), 4 `extra`: pointer (ArgInt)
- Returns: u32

### `spawn.destroyEntity`

Destroys an entity in entity storage (takes entity storage, not World).

- Stable id: `0x003600b2`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `storage`: pointer (ArgInt), 1 `entity`: entity id (ArgInt), 2 `flag1`: u8 (ArgInt), 3 `flag2`: u8 (ArgInt)
- Returns: u8

### `combat.attrAdd`

Adds a signed delta to an attribute slot on an AttributeComponent and re-runs attribute formulas and clamps.

- Stable id: `0x003600b3`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel
- Arguments: 0 `component`: pointer (ArgInt), 1 `registry`: read-only pointer (ArgInt), 2 `delta`: s32 (ArgInt), 3 `attributeId`: u32 (ArgInt)
- Returns: nothing

### `combat.applyHit`

Applies one pending HitCandidate to its target entity (health/stamina, HitEvent, reaction, aggro). canceling sets *outPropagate = 0.

- Stable id: `0x003600b6`
- Side and thread: both, jobWorker
- Tier: service; capability: `combat.hits`
- Stages: observe, before, after, cancel
- Arguments: 0 `outPropagate`: pointer (ArgInt), 1 `handle`: pointer (ArgInt), 2 `ctx`: pointer (ArgInt), 3 `hit`: pointer (ArgInt)
- Returns: nothing

### `combat.hitConclusion`

- Stable id: `0x003600b7`
- Side and thread: both, jobWorker
- Tier: service; capability: `combat.hits`
- Stages: observe, before, after
- Arguments: 0 `programCtx`: pointer (ArgInt)
- Returns: nothing

### `combat.actorStateTest`

Tests one state flag bit on an Actor component, applying the override on/off layer when active.

- Stable id: `0x003600b8`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after
- Arguments: 0 `actor`: read-only pointer (ArgInt), 1 `flag`: u8 (ArgInt)
- Returns: bool

### `combat.isEnemyFaction`

Pure faction-table predicate returning true when factionA treats factionB as hostile.

- Stable id: `0x003600be`
- Side and thread: both, any
- Tier: service; capability: `combat.pvp`
- Stages: call, observe, before, after, override
- Arguments: 0 `factionA`: u8 (ArgInt), 1 `factionB`: u8 (ArgInt)
- Returns: bool

### `combat.isFriendFaction`

Pure faction-table predicate returning true when factionA treats factionB as friendly.

- Stable id: `0x003600bf`
- Side and thread: both, any
- Tier: service; capability: `combat.pvp`
- Stages: call, observe, before, after, override
- Arguments: 0 `factionA`: u8 (ArgInt), 1 `factionB`: u8 (ArgInt)
- Returns: bool

### `limits.altarLimit`

Computes the world's allowed Flame Altar cap from BalancingRegistry and the current Flame level.

- Stable id: `0x003600c3`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after, override
- Arguments: 0 `balancing`: pointer (ArgInt), 1 `flameLevel`: u32 (ArgInt)
- Returns: u32

### `rules.inventoryPay`

Primary inventory cost payment helper used by recipes and storage upgrades (returns 0 when paid).

- Stable id: `0x003600c4`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `tx`: pointer (ArgInt), 1 `costs`: pointer (ArgInt), 2 `owner`: entity id (ArgInt), 3 `multiplier`: u32 (ArgInt), 4 `extra`: pointer (ArgInt)
- Returns: u32

### `rules.terrainDamage`

Computes terraforming damage for one material hardness category and class.

- Stable id: `0x003600c5`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call, observe, before, after, override
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `settings`: pointer (ArgInt), 2 `setup`: pointer (ArgInt), 3 `hardness`: u8 (ArgInt), 4 `materialClass`: u8 (ArgInt)
- Returns: pointer

### `rules.glideStep`

Per-step HangGliding mover inside locomotion_execution (server world and client prediction).

- Stable id: `0x003600c6`
- Side and thread: both, jobWorker
- Tier: service; capability: `rules.glide`
- Stages: observe, before, after
- Arguments: 0 `iterator`: pointer (ArgInt)
- Returns: nothing

### `rules.flightMover`

BuildingFlying mover inside locomotion_execution (server world and client prediction).

- Stable id: `0x003600c7`
- Side and thread: both, jobWorker
- Tier: service; capability: `rules.flight`
- Stages: observe, before, after
- Arguments: 0 `iterator`: pointer (ArgInt)
- Returns: nothing

### `rules.quatRotate`

Rotates a float3 vector by a unit quaternion and writes the result to resultOut.

- Stable id: `0x003600c9`
- Side and thread: both, any
- Tier: advanced; capability: `-`
- Stages: call
- Arguments: 0 `resultOut`: pointer (ArgInt), 1 `rotation`: read-only pointer (ArgInt), 2 `vector`: read-only pointer (ArgInt)
- Returns: pointer

### `decisions.pickupInRange`

Hooked at entry via checked MidHook2 (priority 100) because trailing stack argument layout varies across game builds.

- Stable id: `0x003600cb`
- Side and thread: both, jobWorker
- Tier: service; capability: `events.pickup`
- Stages: taps only
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `ctx`: pointer (ArgInt), 2 `source`: read-only pointer (ArgInt), 3 `arg4`: read-only pointer (ArgInt)
- Returns: pointer

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `entry` | modify | yes | `events.pickup` | resultOut, ctx, source, templateSlot, stackPtr | returnVal, trampolineRsp | `0x200010000` |

### `decisions.buildBlockLoop`

- Stable id: `0x0036028d`
- Side and thread: both, jobWorker
- Tier: service; capability: `events.build.pieces`
- Stages: taps only
- Arguments: none
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `head` | observe (mutates memory) | yes | `events.build.pieces` | frameBase, material, programCtx | - | `0x0` |

### `decisions.buildPropLoop`

- Stable id: `0x0036028e`
- Side and thread: both, jobWorker
- Tier: service; capability: `events.build.pieces`
- Stages: taps only
- Arguments: none
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `head` | observe (mutates memory) | yes | `events.build.pieces` | frameBase, programCtx | - | `0x0` |

### `decisions.buildCursorTransform`

The placement programs' cursor transform selector: copies the 56-byte transform both programs place with (the PlayerInput's cursor input, or its second transform in two actor states) into out and returns out. A leaf that only reads its arguments.

- Stable id: `0x0036028f`
- Side and thread: both, jobWorker
- Tier: service; capability: `events.build.pieces`
- Stages: call
- Arguments: 0 `out`: pointer (ArgInt), 1 `actor`: read-only pointer (ArgInt), 2 `input`: read-only pointer (ArgInt)
- Returns: pointer

### `gameplay.terraformImpact`

Impact native executing terrain dig/rake/overgrowth/decay edits.

- Stable id: `0x003600cc`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `args`: pointer (ArgInt), 2 `ctx`: pointer (ArgInt)
- Returns: pointer

### `core.simStep`

Steps a game world (server, client, or prediction) for one simulation tick.

- Stable id: `0x003600cd`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: 0 `storage`: pointer (ArgInt), 1 `ticked`: u64 (ArgInt), 2 `arg2`: u64 (ArgInt), 3 `arg3`: u64 (ArgInt)
- Returns: u64

### `spawn.spawnWrapper`

Creates an entity in the server world from a 16-byte template GUID and a SpawnSlice of initial component overrides.

- Stable id: `0x003600ce`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `world`: pointer (ArgInt), 1 `templateGuid`: read-only pointer (ArgInt), 2 `components`: read-only pointer (ArgInt)
- Returns: entity id

### `world.iterNext`

Advances an ECS program slice iterator to the next entity.

- Stable id: `0x003600d2`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `ctx`: pointer (ArgInt), 1 `iter`: pointer (ArgInt), 2 `size`: u32 (ArgInt)
- Returns: bool

### `world.queuePush`

Allocates a command-buffer record for a deferred entity mutation inside an ECS program update.

- Stable id: `0x003600d3`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `cmdBuf`: pointer (ArgInt), 1 `queue`: pointer (ArgInt), 2 `kind`: u8 (ArgInt), 3 `size`: u32 (ArgInt), 4 `entity`: entity id (ArgInt)
- Returns: pointer

### `world.markWritten`

Marks a declared write-slot component dirty in the server world's change tracker for replication and persistence.

- Stable id: `0x003600d4`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel
- Arguments: 0 `tracker`: pointer (ArgInt), 1 `maskA`: pointer (ArgInt), 2 `maskB`: pointer (ArgInt), 3 `entityRec`: pointer (ArgInt), 4 `typeIndex`: u16 (ArgInt), 5 `variant`: u8 (ArgInt)
- Returns: nothing

### `gameplay.emitEvent`

Allocates a payload slot in a job's event buffer for an outgoing ECS event.

- Stable id: `0x003600d6`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `buffer`: pointer (ArgInt), 1 `eventHash`: u32 (ArgInt), 2 `size`: u32 (ArgInt), 3 `programId`: u16 (ArgInt)
- Returns: pointer

### `gameplay.jobProgramId`

Returns the u16 program ID of an ECS program job for event emission.

- Stable id: `0x003600d7`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `job`: pointer (ArgInt)
- Returns: u16

### `gameplay.jobEventBuffer`

Returns the outgoing event buffer pointer of an ECS program job.

- Stable id: `0x003600d8`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `job`: pointer (ArgInt)
- Returns: pointer

### `types.programRunner`

Executes one scheduled ECS program slice.

- Stable id: `0x003600d9`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel
- Arguments: 0 `storage`: pointer (ArgInt), 1 `slice`: pointer (ArgInt), 2 `index`: u64 (ArgInt), 3 `worker`: u64 (ArgInt)
- Returns: nothing

### `tools.terrainConfigLookup`

Looks up a terrain material configuration record (material < 128) in TerraformingEfficiencyRegistry.

- Stable id: `0x003600db`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `registry`: pointer (ArgInt), 1 `materialId`: u8 (ArgInt)
- Returns: read-only pointer

### `creatures.handleCondition`

Evaluates an enemy01 FSM transition condition.

- Stable id: `0x003600dc`
- Side and thread: both, jobWorker
- Tier: service; capability: `creatures.ai`
- Stages: taps only
- Arguments: 0 `ctx`: pointer (ArgInt), 1 `condition`: u8 (ArgInt)
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `entry` | observe | no | `creatures.ai` | ctx, condition | - | `0x0` |

### `creatures.setState`

Transitions an enemy01 creature to a new FSM state.

- Stable id: `0x003600dd`
- Side and thread: both, jobWorker
- Tier: service; capability: `creatures.ai`
- Stages: taps only
- Arguments: 0 `ctx`: pointer (ArgInt), 1 `state`: u8 (ArgInt)
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `entry` | observe | no | `creatures.ai` | ctx, state | - | `0x0` |

### `content.typeByHash`

Looks up a game runtime reflection type descriptor by FNV-1a-32 qualified type hash.

- Stable id: `0x003600e1`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `typeHash`: u32 (ArgInt)
- Returns: pointer

### `creatures.setCurrentAttack`

Commits the selected attack index as the creature's active attack.

- Stable id: `0x003600e7`
- Side and thread: both, jobWorker
- Tier: service; capability: `creatures.attacks`
- Stages: taps only
- Arguments: 0 `ctx`: pointer (ArgInt), 1 `index`: u8 (ArgInt)
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `entry` | modify | no | `creatures.attacks` | ctx, index | index | `0x80000` |

### `queries.fogSample`

Samples shroud fog state and 18 fog-level weights at a 32.32 fixed-point world position.

- Stable id: `0x003600ec`
- Side and thread: both, serverTick
- Tier: service; capability: `queries.shroud`
- Stages: call
- Arguments: 0 `answer`: return buffer (ArgInt), 1 `query`: read-only pointer (ArgInt), 2 `position`: read-only pointer (ArgInt)
- Returns: nothing

### `queries.pathQueryDefaults`

Fills a 272-byte pathfinding query structure with engine defaults.

- Stable id: `0x003600ed`
- Side and thread: both, jobWorker
- Tier: service; capability: `queries.path`
- Stages: call
- Arguments: 0 `query`: pointer (ArgInt)
- Returns: pointer

### `queries.createPathQuery`

Queues an asynchronous pathfinding query via an ECS program command buffer.

- Stable id: `0x003600ee`
- Side and thread: both, jobWorker
- Tier: service; capability: `queries.path`
- Stages: call
- Arguments: 0 `commandBuffer`: pointer (ArgInt), 1 `outId`: pointer (ArgInt), 2 `query`: read-only pointer (ArgInt)
- Returns: pointer

### `queries.getPathQueryResult`

Polls a queued pathfinding query result from inside an ECS program update.

- Stable id: `0x003600ef`
- Side and thread: both, jobWorker
- Tier: service; capability: `queries.path`
- Stages: call
- Arguments: 0 `ctx`: pointer (ArgInt), 1 `out`: pointer (ArgInt), 2 `id`: u32 (ArgInt), 3 `acceptDirty`: bool (ArgInt)
- Returns: bool

### `queries.destroyPathQuery`

Queues destruction of a pathfinding query via an ECS program command buffer.

- Stable id: `0x003600f0`
- Side and thread: both, jobWorker
- Tier: service; capability: `queries.path`
- Stages: call
- Arguments: 0 `commandBuffer`: pointer (ArgInt), 1 `ownerEntity`: entity id (ArgInt), 2 `id`: u32 (ArgInt)
- Returns: bool

### `queries.voxelRay`

- Stable id: `0x003600f1`
- Side and thread: both, serverTick
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `hit`: return buffer (ArgInt), 1 `voxelGrid`: pointer (ArgInt), 2 `from`: read-only pointer (ArgInt), 3 `to`: read-only pointer (ArgInt), 4 `options`: read-only pointer (ArgInt)
- Returns: pointer

### `queries.waterInside`

Tests whether a 32.32 fixed-point world position is beneath the water surface.

- Stable id: `0x003600f3`
- Side and thread: both, serverTick
- Tier: service; capability: `queries.water`
- Stages: call
- Arguments: 0 `sim`: pointer (ArgInt), 1 `position`: read-only pointer (ArgInt)
- Returns: u8

### `queries.waterInArea`

Tests whether a 32.32 fixed-point world position lies inside the water simulation bounds.

- Stable id: `0x003600f4`
- Side and thread: both, serverTick
- Tier: service; capability: `queries.water_write`
- Stages: call
- Arguments: 0 `sim`: pointer (ArgInt), 1 `position`: read-only pointer (ArgInt)
- Returns: u8

### `queries.waterAdd`

Adds water units (1/256 cell) to the server water simulation at a position and radius.

- Stable id: `0x003600f5`
- Side and thread: both, serverTick
- Tier: service; capability: `queries.water_write`
- Stages: call
- Arguments: 0 `out`: return buffer (ArgInt), 1 `sim`: pointer (ArgInt), 2 `position`: read-only pointer (ArgInt), 3 `units`: u32 (ArgInt), 4 `radius`: f32 (ArgF32), 5 `asSphere`: u8 (ArgInt)
- Returns: pointer

### `queries.waterRemove`

Removes up to units water (1/256 cell) around a 32.32 fixed-point position and returns units removed.

- Stable id: `0x003600f6`
- Side and thread: both, serverTick
- Tier: service; capability: `queries.water_write`
- Stages: call
- Arguments: 0 `sim`: pointer (ArgInt), 1 `position`: read-only pointer (ArgInt), 2 `units`: u32 (ArgInt), 3 `radius`: f32 (ArgF32)
- Returns: u32

### `queries.waterClearBox`

Clears all water layers inside a 16-byte-aligned world-metre AABB.

- Stable id: `0x003600f7`
- Side and thread: both, serverTick
- Tier: service; capability: `queries.water_write`
- Stages: call
- Arguments: 0 `sim`: pointer (ArgInt), 1 `box`: read-only pointer (ArgInt)
- Returns: nothing

### `build.buildingConfigFind`

Looks up a building block material config entry (material - 128) in TerraformingEfficiencyRegistry.

- Stable id: `0x003600f8`
- Side and thread: both, serverTick
- Tier: service; capability: `build.block_metadata`
- Stages: call
- Arguments: 0 `registry`: pointer (ArgInt), 1 `buildingMaterialId`: u8 (ArgInt)
- Returns: read-only pointer

### `build.voxelDamageGet`

Reads current crack damage (0..255) for a building voxel cell from ServerVoxelDamageSystem.

- Stable id: `0x003600fd`
- Side and thread: both, serverTick
- Tier: service; capability: `build.block_damage`
- Stages: call
- Arguments: 0 `store`: pointer (ArgInt), 1 `cell`: read-only pointer (ArgInt)
- Returns: u8

### `build.voxelDamageAdd`

Applies crack damage to a building voxel cell in ServerVoxelDamageSystem and returns updated damage.

- Stable id: `0x003600fe`
- Side and thread: both, serverTick
- Tier: service; capability: `build.block_damage`
- Stages: call
- Arguments: 0 `store`: pointer (ArgInt), 1 `nowNs`: s64 (ArgInt), 2 `tick`: u32 (ArgInt), 3 `cell`: read-only pointer (ArgInt), 4 `amount`: u8 (ArgInt)
- Returns: u8

### `build.voxelGridRead`

- Stable id: `0x003600ff`
- Side and thread: both, serverTick
- Tier: service; capability: `build.read`
- Stages: call
- Arguments: 0 `req`: pointer (ArgInt), 1 `wrapper`: pointer (ArgInt)
- Returns: bool

### `build.voxelGridReady`

Checks whether the voxel streaming tile containing a world-space f32[4] point is loaded.

- Stable id: `0x00360100`
- Side and thread: both, serverTick
- Tier: service; capability: `build.read`
- Stages: call
- Arguments: 0 `wrapper`: pointer (ArgInt), 1 `point4`: pointer (ArgInt)
- Returns: bool

### `build.voxelWrite`

Writes exact voxel cells into VoxelWorld and commits modified 8x8x8 blocks through StoreCommit.

- Stable id: `0x00360101`
- Side and thread: both, serverTick
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `voxelWorld`: pointer (ArgInt), 1 `span`: pointer (ArgInt), 2 `dims`: read-only pointer (ArgInt), 3 `origin`: read-only pointer (ArgInt)
- Returns: nothing

### `build.noBuildZoneQuery`

Tests a world-metre AABB against BuildZoneSystem dynamic and no-build zone lists.

- Stable id: `0x00360102`
- Side and thread: both, serverTick
- Tier: service; capability: `build.placement`
- Stages: call
- Arguments: 0 `out`: return buffer (ArgInt), 1 `bzs`: pointer (ArgInt), 2 `box`: read-only pointer (ArgInt), 3 `kinds`: u8 (ArgInt), 4 `exclude`: u32 (ArgInt)
- Returns: pointer

### `build.playableAreaContains`

Tests whether a 32.32 fixed-point world position lies inside the world's playable-area boxes.

- Stable id: `0x00360103`
- Side and thread: both, serverTick
- Tier: service; capability: `build.placement`
- Stages: call
- Arguments: 0 `bzs`: pointer (ArgInt), 1 `pos`: read-only pointer (ArgInt)
- Returns: bool

### `core.registerSingleton`

Registers an ECS world singleton (e.g.

- Stable id: `0x00360106`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `world`: pointer (ArgInt), 1 `name`: read-only pointer (ArgInt), 2 `object`: pointer (ArgInt), 3 `options`: pointer (ArgInt)
- Returns: u64

### `core.waitWorldJobs`

Drains in-flight ECS jobs for the server world before synchronous save pumping.

- Stable id: `0x00360107`
- Side and thread: both, serverTick
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel
- Arguments: 0 `world`: pointer (ArgInt)
- Returns: nothing

### `content.defaultInventoryAcquire`

Acquires a DefaultInventory drop table resource by 16-byte GUID; observed after call to index loaded drop tables.

- Stable id: `0x00360108`
- Side and thread: both, jobWorker
- Tier: service; capability: `content.drops`
- Stages: observe, before, after
- Arguments: 0 `out`: return buffer (ArgInt), 1 `resourceSystem`: pointer (ArgInt), 2 `key`: read-only pointer (ArgInt)
- Returns: pointer

### `content.itemRegistryUpdate`

Updates an ItemRegistry after item resources load; wrapped to sync Kiln custom items early.

- Stable id: `0x00360109`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: 0 `registry`: pointer (ArgInt), 1 `arg1`: u64 (ArgInt), 2 `arg2`: u64 (ArgInt), 3 `arg3`: u64 (ArgInt)
- Returns: u64

### `content.lootItems`

Returns a LootSpan* of candidate loot items from the loot registry; wrapped to append/filter Kiln loot entries.

- Stable id: `0x0036010a`
- Side and thread: both, jobWorker
- Tier: service; capability: `content.loot_new`
- Stages: call, observe, before, after, override
- Arguments: 0 `out`: return buffer (ArgInt), 1 `lootRegistry`: pointer (ArgInt)
- Returns: pointer

### `content.locaLookup`

Resolves a localized UTF-8 string view from the client LocaPool by 32-bit LocaId.

- Stable id: `0x0036010b`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `out`: return buffer (ArgInt), 1 `pool`: pointer (ArgInt), 2 `id`: u32 (ArgInt)
- Returns: pointer

### `content.locaRecord`

Resolves a localization record struct from the client LocaPool by 32-bit LocaId.

- Stable id: `0x0036010c`
- Side and thread: client, clientMain
- Tier: service; capability: `content.loca`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `out`: return buffer (ArgInt), 1 `pool`: pointer (ArgInt), 2 `id`: u32 (ArgInt)
- Returns: pointer

### `content.locaSlotFind`

Finds a localization view inside a client LocaPool language slot by 32-bit language tag.

- Stable id: `0x0036010d`
- Side and thread: client, clientMain
- Tier: service; capability: `content.loca_tables`
- Stages: call
- Arguments: 0 `out`: pointer (ArgInt), 1 `slot`: pointer (ArgInt), 2 `tag`: u32 (ArgInt)
- Returns: bool

### `content.uiTextureGet`

Looks up a UI icon/texture entry in the client UI texture cache by key.

- Stable id: `0x0036010e`
- Side and thread: client, clientMain
- Tier: service; capability: `content.ui_texture`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `cache`: pointer (ArgInt), 1 `key`: read-only pointer (ArgInt), 2 `flag`: u8 (ArgInt)
- Returns: pointer

### `content.recipeAll`

Returns a Span* of all crafting recipes for client recipe UI; wrapped to merge/filter Kiln recipes.

- Stable id: `0x0036010f`
- Side and thread: client, clientMain
- Tier: service; capability: `content.recipe_ui`
- Stages: observe, before, after, override
- Arguments: 0 `out`: return buffer (ArgInt), 1 `recipeRegistry`: pointer (ArgInt)
- Returns: pointer

### `content.craftMenuCategories`

Populates crafting menu categories for a workshop id.

- Stable id: `0x00360110`
- Side and thread: client, clientMain
- Tier: service; capability: `content.recipe_menu`
- Stages: observe, before, after
- Arguments: 0 `lists`: pointer (ArgInt), 1 `arg2`: pointer (ArgInt), 2 `workshop`: s32 (ArgInt), 3 `arg4`: u8 (ArgInt)
- Returns: u64

### `content.itemShown`

Resolves display identity for a craftable/shown item in client UI.

- Stable id: `0x00360111`
- Side and thread: client, clientMain
- Tier: service; capability: `content.shown_self`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `out`: return buffer (ArgInt), 1 `item`: read-only pointer (ArgInt)
- Returns: pointer

### `gamedata.registerTemplateInfo`

Registers a cloned entity template info in the game's TemplateInfo holder.

- Stable id: `0x00360112`
- Side and thread: both, any
- Tier: service; capability: `gamedata.template_clones`
- Stages: call
- Arguments: 0 `holder`: pointer (ArgInt), 1 `data`: read-only pointer (ArgInt), 2 `guid`: read-only pointer (ArgInt), 3 `force`: u8 (ArgInt)
- Returns: pointer

### `gamedata.getBuffType`

Looks up a buff definition pointer by 32-bit id in the buff registry; non-this-first parameter order.

- Stable id: `0x00360113`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `id`: u32 (ArgInt), 1 `registry`: pointer (ArgInt)
- Returns: pointer

### `assets.resourceInit`

Initializes the game's resource service at boot; hooked to capture resource store pointer and inject Kiln resources.

- Stable id: `0x00360115`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: 0 `store`: pointer (ArgInt), 1 `cfg`: pointer (ArgInt)
- Returns: s8

### `assets.resourceByKey`

Resolves a 32-byte resource key (GUID + type hash) to a 32-bit resource handle in the resource service.

- Stable id: `0x00360116`
- Side and thread: both, any
- Tier: service; capability: `assets.resources`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `out`: return buffer (ArgInt), 1 `store`: pointer (ArgInt), 2 `key32`: read-only pointer (ArgInt)
- Returns: pointer

### `assets.resourceData`

Returns a DataSpan* pointing to the loaded resource payload for a resource handle.

- Stable id: `0x00360117`
- Side and thread: both, any
- Tier: service; capability: `assets.resources`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `out`: return buffer (ArgInt), 1 `store`: pointer (ArgInt), 2 `handle`: u32 (ArgInt)
- Returns: pointer

### `assets.resourceKeyOf`

Reverse-maps a resource handle back to its KeyOfResult* (GUID + type hash).

- Stable id: `0x00360118`
- Side and thread: both, any
- Tier: service; capability: `assets.resources`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `out`: return buffer (ArgInt), 1 `store`: pointer (ArgInt), 2 `handle`: u32 (ArgInt)
- Returns: pointer

### `assets.resourcesByType`

Returns a TypeList* of resource keys matching a 32-bit resource type hash; hooked to append Kiln resources.

- Stable id: `0x00360119`
- Side and thread: both, any
- Tier: service; capability: `assets.resources`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `out`: return buffer (ArgInt), 1 `store`: pointer (ArgInt), 2 `typeHash`: u32 (ArgInt), 3 `opt`: pointer (ArgInt)
- Returns: pointer

### `assets.asyncIoCreate`

Creates the engine's AsyncIo subsystem at boot; wrapped alongside KERNEL32 IAT hooks to serve Kiln virtual files.

- Stable id: `0x0036011b`
- Side and thread: both, any
- Tier: service; capability: `assets.content`
- Stages: call, observe, before, after, override
- Arguments: 0 `platform`: pointer (ArgInt), 1 `cfg`: pointer (ArgInt)
- Returns: pointer

### `assets.uiTexturePopulate`

Populates the client UI texture cache key set from UiTextureResource entries; hooked to refill when new Kiln icons arrive.

- Stable id: `0x0036011c`
- Side and thread: client, clientMain
- Tier: service; capability: `assets.ui_icons`
- Stages: observe, before, after
- Arguments: 0 `cache`: pointer (ArgInt)
- Returns: nothing

### `net.sessionRead`

Reads the next queued message frame from a game network session channel socket.

- Stable id: `0x0036011d`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `out`: return buffer (ArgInt), 1 `session`: pointer (ArgInt), 2 `socket`: pointer (ArgInt)
- Returns: pointer

### `net.sessionFree`

- Stable id: `0x0036011e`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `session`: pointer (ArgInt), 1 `handle`: pointer (ArgInt)
- Returns: nothing

### `net.sessionAlloc`

Allocates an outbound message buffer on a session socket; hooked by kiln.repl to track open allocations for send interception.

- Stable id: `0x0036011f`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after
- Arguments: 0 `out`: return buffer (ArgInt), 1 `session`: pointer (ArgInt), 2 `socket`: pointer (ArgInt), 3 `spec`: read-only pointer (ArgInt)
- Returns: pointer

### `net.sessionCommit`

Commits an outbound message allocated by SessionAlloc; hooked by kiln.repl to inspect, rewrite, or drop (diverting to SessionAbort).

- Stable id: `0x00360120`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel
- Arguments: 0 `session`: pointer (ArgInt), 1 `handle`: pointer (ArgInt)
- Returns: nothing

### `net.sessionAbort`

Aborts and releases an uncommitted outbound session buffer handle.

- Stable id: `0x00360121`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `session`: pointer (ArgInt), 1 `handle`: pointer (ArgInt)
- Returns: nothing

### `net.sendLoginResult`

Sends a login result/rejection message to a connecting machine peer.

- Stable id: `0x00360122`
- Side and thread: both, serverTick
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `gameServer`: pointer (ArgInt), 1 `peer`: u32 (ArgInt), 2 `reason`: u8 (ArgInt)
- Returns: u64

### `net.sessionKickMachine`

Disconnects a machine peer at the network session layer on dedicated servers.

- Stable id: `0x00360123`
- Side and thread: server, serverTick
- Tier: service; capability: `net.disconnect`
- Stages: call
- Arguments: 0 `session`: pointer (ArgInt), 1 `machine`: u32 (ArgInt), 2 `ban`: u8 (ArgInt)
- Returns: nothing

### `net.machineLogin`

hooked to hold vanilla or unverified peers at the admission gate.

- Stable id: `0x00360124`
- Side and thread: both, serverTick
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel
- Arguments: 0 `gameServer`: pointer (ArgInt), 1 `peer`: u32 (ArgInt), 2 `message`: read-only pointer (ArgInt)
- Returns: nothing

### `net.replicationEnqueue`

Enqueues an entity into a player's replication stream; 5th arg options on stack (stack0); hooked to withhold Kiln-only entities from vanilla/unacked peers.

- Stable id: `0x00360125`
- Side and thread: both, jobWorker
- Tier: service; capability: `net.withhold`
- Stages: call, observe, before, after, cancel
- Arguments: 0 `storage`: pointer (ArgInt), 1 `player`: pointer (ArgInt), 2 `state`: pointer (ArgInt), 3 `entity`: entity id (ArgInt), 4 `options`: pointer (ArgInt)
- Returns: nothing

### `net.serverReceive`

Per-step GameServer receive loop; entry-hooked by kiln.labbot and tapped at 4 mid-sites by kiln.net and kiln.repl.

- Stable id: `0x00360126`
- Side and thread: both, serverTick
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `gameServer`: pointer (ArgInt)
- Returns: u64

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `syncReturn` | observe | no | `-` | gameServerR13, gameServerR15 | - | `0x0` |
| `machineRead` | modify | no | `-` | channelOffset, machine, session, socket | socket | `0x1000000` |
| `machineDispatch` | modify | no | `repl.messages.server` | channel, peerSlot, frameBase | nextIp | `0x400000000` |
| `playerDispatch` | modify | no | `repl.messages.server` | channel, playerIndex, frameBase, gameServerR13, gameServerR15 | nextIp | `0x400000000` |

### `net.clientReceive`

Per-frame GameClient network receive update; entry-hooked by kiln.net and tapped at 3 mid-sites by kiln.net and kiln.repl.

- Stable id: `0x00360127`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: 0 `gameClient`: pointer (ArgInt)
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `machineRead` | modify | no | `net.client_take` | channel, session, socket | socket | `0x1000000` |
| `machineDispatch` | modify | no | `repl.messages.client` | channel, frameBase | nextIp | `0x400000000` |
| `playerDispatch` | modify | no | `repl.messages.client` | channel, frameBase | nextIp | `0x400000000` |

### `net.clientGameplayReady`

Client Gameplay Ready send trigger; observed via an entry MidHook2 tap (modes == []) so Kiln flushes its channel-12 proof packet before Gameplay Ready goes out.

- Stable id: `0x00360128`
- Side and thread: client, clientMain
- Tier: service; capability: `net.client_ready`
- Stages: taps only
- Arguments: 0 `gameClient`: pointer (ArgInt), 1 `arg1`: u64 (ArgInt)
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `entry` | observe | no | `net.client_ready` | gameClient | - | `0x0` |

### `net.createEntityReader`

Deserializes an entity-create replication message; 5th arg prediction on stack (stack0). Called in lab selftest and tapped at 2 client-guard sites.

- Stable id: `0x00360129`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `out`: return buffer (ArgInt), 1 `world`: pointer (ArgInt), 2 `message`: read-only pointer (ArgInt), 3 `id`: u32 (ArgInt), 4 `prediction`: u8 (ArgInt)
- Returns: pointer

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `templateCall` | modify | no | `-` | templateInfo, frameBase, templateGuidXmm | nextIp | `0x400000000` |
| `templateMiss` | observe | no | `net.client_guard` | frameBase | - | `0x0` |

### `repl.sendStep`

Per-tick replication send coordinator on GameServer.

- Stable id: `0x0036012b`
- Side and thread: both, serverTick
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: 0 `gameServer`: pointer (ArgInt)
- Returns: nothing

### `repl.sendCallback`

Per-job send callback invoked with a CbPair* during replication send.

- Stable id: `0x0036012c`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel
- Arguments: 0 `pair`: pointer (ArgInt)
- Returns: nothing

### `repl.entityWriter`

Writes replicated component payloads for an entity during send jobs.

- Stable id: `0x0036012d`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: 0 `out`: pointer (ArgInt), 1 `args`: pointer (ArgInt)
- Returns: u64

### `repl.deltaWriter`

Encodes a component delta bitstream between snapshot and baseline; 7 args (3 stack args: stack0..stack2).

- Stable id: `0x0036012e`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: 0 `bits`: pointer (ArgInt), 1 `registry`: pointer (ArgInt), 2 `snap`: read-only pointer (ArgInt), 3 `base`: read-only pointer (ArgInt), 4 `tmplFlag`: u64 (ArgInt), 5 `baseRef`: pointer (ArgInt), 6 `pred`: u64 (ArgInt)
- Returns: u64

### `repl.stateIndex`

Builds a component lookup index over a decoded replication StateRef buffer.

- Stable id: `0x0036012f`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `index`: pointer (ArgInt), 1 `state`: read-only pointer (ArgInt), 2 `registry`: pointer (ArgInt)
- Returns: nothing

### `repl.ackReceive`

Processes a client's replication acknowledgement packet on the server world.

- Stable id: `0x00360130`
- Side and thread: both, serverTick
- Tier: service; capability: `-`
- Stages: call, observe, before, after
- Arguments: 0 `world`: pointer (ArgInt), 1 `machine`: u64 (ArgInt), 2 `msg`: read-only pointer (ArgInt), 3 `pred`: u64 (ArgInt)
- Returns: nothing

### `repl.ecsReset`

Resets replication tracking state for a list of entity ids on a machine peer.

- Stable id: `0x00360131`
- Side and thread: both, serverTick
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: 0 `world`: pointer (ArgInt), 1 `machine`: u64 (ArgInt), 2 `ids`: read-only pointer (ArgInt), 3 `pred`: u64 (ArgInt)
- Returns: nothing

### `repl.clientStore`

Applies an incoming replication message slice on the client ECS world.

- Stable id: `0x00360132`
- Side and thread: client, clientMain
- Tier: service; capability: `repl.client`
- Stages: observe, before, after
- Arguments: 0 `world`: pointer (ArgInt), 1 `msg`: read-only pointer (ArgInt), 2 `pred`: u64 (ArgInt)
- Returns: nothing

### `repl.decode`

Decodes a replication delta bitstream into a StateRef*; 8 args.

- Stable id: `0x00360133`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after
- Arguments: 0 `out`: return buffer (ArgInt), 1 `alloc`: pointer (ArgInt), 2 `payload`: read-only pointer (ArgInt), 3 `base`: read-only pointer (ArgInt), 4 `pred`: u64 (ArgInt), 5 `registry`: pointer (ArgInt), 6 `tick`: u64 (ArgInt), 7 `zero`: pointer (ArgInt)
- Returns: pointer

### `repl.snapshot`

Builds a replicated entity snapshot StateRef*; hooked by kiln.repl filter pipeline to redact/transform components per peer.

- Stable id: `0x00360134`
- Side and thread: both, jobWorker
- Tier: service; capability: `repl.filter`
- Stages: observe, before, after, override
- Arguments: 0 `out`: return buffer (ArgInt), 1 `args`: pointer (ArgInt)
- Returns: pointer

### `repl.schemaEncode`

Encodes a reflected replication message struct into a BitCursor using its compiled schema.

- Stable id: `0x00360135`
- Side and thread: both, any
- Tier: service; capability: `repl.schema`
- Stages: call
- Arguments: 0 `cursor`: pointer (ArgInt), 1 `msg`: read-only pointer (ArgInt), 2 `schema`: read-only pointer (ArgInt)
- Returns: nothing

### `repl.schemaDecode`

Decodes a reflected replication message struct from a BitCursor using its compiled schema.

- Stable id: `0x00360136`
- Side and thread: both, any
- Tier: service; capability: `repl.schema`
- Stages: call
- Arguments: 0 `out`: pointer (ArgInt), 1 `cursor`: pointer (ArgInt), 2 `schema`: read-only pointer (ArgInt)
- Returns: bool

### `saves.requestServerSave`

Requests a world save on the server instance.

- Stable id: `0x0036013d`
- Side and thread: both, serverTick
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `instance`: pointer (ArgInt)
- Returns: nothing

### `saves.save2WriteWorld`

Writes the world save file on the game's background Save2Thread; hook waits on StageBarrier before calling original so Kiln mod sidecars flush first.

- Stable id: `0x0036013e`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `save2`: pointer (ArgInt), 1 `user`: pointer (ArgInt)
- Returns: nothing

### `saves.loadSavegameStep`

Advances server savegame loading state; hook observes completion (status code == 0 in *out) to emit KILN_SAVE_EVENT_LOADED.

- Stable id: `0x0036013f`
- Side and thread: both, serverTick
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `out`: return buffer (ArgInt), 1 `instance`: pointer (ArgInt)
- Returns: pointer

### `abilities.registerNative`

- Stable id: `0x00360144`
- Side and thread: both, any
- Tier: service; capability: `abilities.natives`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `registry`: pointer (ArgInt), 1 `hash`: u32 (ArgInt), 2 `fn`: pointer (ArgInt), 3 `name`: pointer (ArgInt), 4 `argc`: u8 (ArgInt)
- Returns: u64

### `abilities.getProgram`

Returns const uint8_t* ProgramHeader for an impact program id.

- Stable id: `0x00360145`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `programRegistry`: pointer (ArgInt), 1 `programId`: u32 (ArgInt)
- Returns: pointer

### `abilities.createInstance`

Hooked to observe/hold newly spawned impact instances and feed impact_watch pool creation timestamps; also called to launch impact programs.

- Stable id: `0x00360146`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `system`: pointer (ArgInt), 1 `programId`: u32 (ArgInt), 2 `entity`: u32 (ArgInt)
- Returns: u32

### `abilities.runImpact`

Runs on ECS job worker threads; uses bounded_lock(g_mu) to avoid deadlocking worker threads. Suppresses execution for held/canceled impacts and applies config overrides before calling original.

- Stable id: `0x00360147`
- Side and thread: both, jobWorker
- Tier: service; capability: `abilities.instances`
- Stages: observe, before, after, cancel
- Arguments: 0 `system`: pointer (ArgInt), 1 `impactId`: u32 (ArgInt), 2 `iterCtx`: pointer (ArgInt)
- Returns: nothing

### `abilities.instanceLookup`

Game function.

- Stable id: `0x00360148`
- Side and thread: both, any
- Tier: service; capability: `abilities.instances`
- Stages: call
- Arguments: 0 `system`: pointer (ArgInt), 1 `impactId`: u32 (ArgInt)
- Returns: pointer

### `abilities.triggerSequence`

Builds SequenceRuntimeId into ActorInput.triggerContext and *outRuntimeId.

- Stable id: `0x00360149`
- Side and thread: both, serverTick
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `outRuntimeId`: return buffer (ArgInt), 1 `actorInput`: pointer (ArgInt), 2 `who`: pointer (ArgInt), 3 `sequence`: u32 (ArgInt), 4 `trigger`: u16 (ArgInt), 5 `input`: u8 (ArgInt)
- Returns: pointer

### `audio.soundStart`

Hooked to probe/observe sound starts and called directly to play mod audio.

- Stable id: `0x0036014b`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: call, observe, before, after
- Arguments: 0 `soundSystem`: pointer (ArgInt), 1 `unused`: u64 (ArgInt), 2 `scene`: u32 (ArgInt), 3 `guid`: pointer (ArgInt), 4 `params`: pointer (ArgInt)
- Returns: u32

### `audio.soundStop`

Game function.

- Stable id: `0x0036014c`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `soundSystem`: pointer (ArgInt), 1 `instance`: u32 (ArgInt), 2 `fadeNs`: s64 (ArgInt)
- Returns: nothing

### `audio.soundSetVolume`

4th arg is int64.

- Stable id: `0x0036014d`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `soundSystem`: pointer (ArgInt), 1 `instance`: u32 (ArgInt), 2 `volume`: f32 (ArgF32), 3 `fadeNs`: s64 (ArgInt)
- Returns: nothing

### `audio.soundSetPosition`

Game function.

- Stable id: `0x0036014e`
- Side and thread: client, clientMain
- Tier: service; capability: `audio.play`
- Stages: call
- Arguments: 0 `soundSystem`: pointer (ArgInt), 1 `instance`: u32 (ArgInt), 2 `pos`: pointer (ArgInt)
- Returns: nothing

### `audio.soundIsPlaying`

Game function.

- Stable id: `0x0036014f`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `soundSystem`: pointer (ArgInt), 1 `instance`: u32 (ArgInt)
- Returns: bool

### `audio.soundScenesInit`

Captures SoundSystem* and sound scene handles at client audio initialization.

- Stable id: `0x00360150`
- Side and thread: client, any
- Tier: service; capability: `audio.play`
- Stages: observe, before, after
- Arguments: 0 `sceneTable`: pointer (ArgInt), 1 `soundSystem`: pointer (ArgInt), 2 `reverb`: u32 (ArgInt)
- Returns: nothing

### `audio.voiceoverRequest`

Game function.

- Stable id: `0x00360151`
- Side and thread: client, clientMain
- Tier: service; capability: `audio.voiceover`
- Stages: call
- Arguments: 0 `voManager`: pointer (ArgInt), 1 `guid`: pointer (ArgInt), 2 `speaker`: u32 (ArgInt), 3 `languageHint`: u8 (ArgInt)
- Returns: nothing

### `audio.voiceoverSetPosition`

Game function.

- Stable id: `0x00360152`
- Side and thread: client, clientMain
- Tier: service; capability: `audio.voiceover`
- Stages: call
- Arguments: 0 `voManager`: pointer (ArgInt), 1 `pos`: pointer (ArgInt)
- Returns: nothing

### `audio.voiceoverUpdate`

Captures VoiceoverManager* and drains queued narration/voiceover requests on the client thread.

- Stable id: `0x00360153`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: 0 `voManager`: pointer (ArgInt)
- Returns: nothing

### `audio.voiceoverLorePush`

Game function.

- Stable id: `0x00360154`
- Side and thread: client, clientMain
- Tier: service; capability: `audio.narration`
- Stages: call
- Arguments: 0 `voManager`: pointer (ArgInt), 1 `guid`: pointer (ArgInt), 2 `nameTag`: u32 (ArgInt), 3 `descTag`: u32 (ArgInt), 4 `version`: u16 (ArgInt)
- Returns: nothing

### `audio.voiceSetPitch`

Sets the playback speed of one playing voice (1 = as recorded).

- Stable id: `0x00360298`
- Side and thread: client, clientMain
- Tier: service; capability: `audio.pitch`
- Stages: call
- Arguments: 0 `soundSystem`: pointer (ArgInt), 1 `voice`: u32 (ArgInt), 2 `pitch`: f32 (ArgF32)
- Returns: nothing

### `audio.instanceLookup`

Finds a sound instance by its id (null when it has ended).

- Stable id: `0x00360299`
- Side and thread: client, clientMain
- Tier: service; capability: `audio.play`
- Stages: call
- Arguments: 0 `soundSystem`: pointer (ArgInt), 1 `instance`: u32 (ArgInt)
- Returns: pointer

### `audio.fxSoundAt`

Starts a game sound at a place (returns the FX handle). The first field of params is the entity whose sound it is.

- Stable id: `0x0036029a`
- Side and thread: client, clientMain
- Tier: service; capability: `audio.game_sounds`
- Stages: before, after
- Arguments: 0 `fxController`: u64 (ArgInt), 1 `guid`: pointer (ArgInt), 2 `now`: s64 (ArgInt), 3 `position`: pointer (ArgInt), 4 `params`: pointer (ArgInt), 5 `timing`: pointer (ArgInt)
- Returns: u32

### `audio.fxSoundAttached`

Starts a game sound that moves with an entity (returns the FX handle). The first field of attach is that entity.

- Stable id: `0x0036029b`
- Side and thread: client, clientMain
- Tier: service; capability: `audio.game_sounds`
- Stages: before, after
- Arguments: 0 `fxController`: u64 (ArgInt), 1 `source`: u32 (ArgInt), 2 `guid`: pointer (ArgInt), 3 `now`: s64 (ArgInt), 4 `attach`: pointer (ArgInt), 5 `params`: pointer (ArgInt), 6 `timing`: pointer (ArgInt)
- Returns: u32

### `audio.clipEvents`

The update that plays what animation events ask for (sounds, effects): a sound started inside it is an animation's.

- Stable id: `0x0036029c`
- Side and thread: client, clientMain
- Tier: service; capability: `audio.game_sounds`
- Stages: before, after
- Arguments: 0 `context`: pointer (ArgInt)
- Returns: nothing

### `audio.soundPlay`

The sound system's start of one queued sound request (main thread). Tapped by kiln.audio where it sends a container with gamepad vibration on to the vibration output (kiln#251).

- Stable id: `0x00360240`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: observe
- Arguments: 0 `soundSystem`: pointer (ArgInt), 1 `request`: pointer (ArgInt)
- Returns: u32

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `vibration` | observe | no | `audio.vibration` | container, entry, request, flags | - | `0x0` |

### `chat.markSent`

Marks a server chat entry as delivered to a specific client reader slot.

- Stable id: `0x00360155`
- Side and thread: both, serverTick
- Tier: service; capability: `chat.send`
- Stages: call
- Arguments: 0 `chatSystem`: pointer (ArgInt), 1 `node`: pointer (ArgInt), 2 `reader`: u32 (ArgInt), 3 `size`: u32 (ArgInt)
- Returns: nothing

### `gameplay.placeBlueprint`

order before='kiln.set,kiln.shroudforge,kiln.npcai', after='kiln.creatures,kiln.build,kiln.rules'). Denies build in protected zones by returning 0.

- Stable id: `0x00360156`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `op`: pointer (ArgInt), 1 `transform`: pointer (ArgInt), 2 `item`: u32 (ArgInt)
- Returns: u8

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `placeBlueprintMaterial` | modify | yes | `gameplay.blueprint_material` | op, itemInfo, materialId | materialId | `0x10000` |

### `gameplay.placeProp`

Places a building prop in the world. CRITICAL: NEVER entry-hook (modes is empty) so Building Tools 0.35.2 sees original first 12 entry bytes.

- Stable id: `0x00360157`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: taps only
- Arguments: 0 `op`: pointer (ArgInt), 1 `desc`: pointer (ArgInt), 2 `item`: u32 (ArgInt)
- Returns: u8

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `body` | modify | yes | `-` | propArgs, worldCtx, extra, frameRsp | nextIp | `0x400000000` |
| `done` | observe | yes | `-` | frameRsp, result | - | `0x0` |
| `doneFalse` | observe | yes | `-` | frameRsp, result | - | `0x0` |

### `gameplay.dismantleBlock`

- Stable id: `0x00360158`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `op`: pointer (ArgInt), 1 `transform`: pointer (ArgInt), 2 `item`: u32 (ArgInt)
- Returns: u8

### `gameplay.dismantleBlock2`

- Stable id: `0x00360159`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `op`: pointer (ArgInt), 1 `transform`: pointer (ArgInt), 2 `item`: u32 (ArgInt)
- Returns: u8

### `gameplay.pickUpProp`

- Stable id: `0x0036015a`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `op`: pointer (ArgInt), 1 `what`: pointer (ArgInt), 2 `item`: u32 (ArgInt)
- Returns: u8

### `gameplay.craftRecipe`

- Stable id: `0x0036015b`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `ctx`: pointer (ArgInt), 1 `recipe`: pointer (ArgInt)
- Returns: s32

### `gameplay.queueSpawn`

- Stable id: `0x0036015c`
- Side and thread: both, jobWorker
- Tier: service; capability: `gameplay.spawn`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `a`: pointer (ArgInt), 1 `out`: pointer (ArgInt), 2 `c`: pointer (ArgInt), 3 `d`: u32 (ArgInt), 4 `guid`: pointer (ArgInt), 5 `transform`: pointer (ArgInt)
- Returns: pointer

### `pins.create`

Puts a pin of the player's own on the world map. position points to s64[3] (32.32 fixed point, metres), type is the pin type's hash, colour the colour's number, nameView {pointer to UTF-8 bytes, u64 length}. It writes {u8 code: 0 when it worked, when there was no room} into outResult and returns outResult. Watch out: a hook also sees the pins Kiln places for mods, and a call belongs on the client's main thread, in the client's Pre step. Kiln's own way: MapCustomPins.Place.

- Stable id: `0x0036015d`
- Side and thread: client, clientMain
- Tier: service; capability: `markers.personal_pins`
- Stages: call, observe, before, after
- Arguments: 0 `outResult`: return buffer (ArgInt), 1 `registry`: pointer (ArgInt), 2 `position`: pointer (ArgInt), 3 `type`: u32 (ArgInt), 4 `colour`: u8 (ArgInt), 5 `nameView`: pointer (ArgInt)
- Returns: pointer

### `pins.remove`

Takes a pin of the player's own off the world map by its slot number. Watch out: the game reads the slot before it checks the number, so a call with a slot that isn't in use can crash the game; a hook also sees the pins Kiln removes for mods. Kiln's own way: MapCustomPins.Remove.

- Stable id: `0x0036015e`
- Side and thread: client, clientMain
- Tier: service; capability: `markers.personal_pins`
- Stages: call, observe, before, after
- Arguments: 0 `registry`: pointer (ArgInt), 1 `slot`: u32 (ArgInt)
- Returns: nothing

### `pins.listHeader`

Tiny getter returning registry (head, tail, count). Verified return == registry.

- Stable id: `0x0036015f`
- Side and thread: client, clientMain
- Tier: service; capability: `markers.personal_pins`
- Stages: call
- Arguments: 0 `registry`: pointer (ArgInt)
- Returns: pointer

### `pins.generation`

Tiny getter returning u32 generation at registry.

- Stable id: `0x00360160`
- Side and thread: client, clientMain
- Tier: service; capability: `markers.personal_pins`
- Stages: call
- Arguments: 0 `registry`: pointer (ArgInt)
- Returns: u32

### `npcai.factionHostile`

Installed dynamically only when faction rules are active (revoked when cleared, up to kMaxCycles=64).

- Stable id: `0x00360162`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `factionA`: pointer (ArgInt), 1 `factionB`: pointer (ArgInt)
- Returns: bool

### `npcai.factionFriend`

Game function.

- Stable id: `0x00360163`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `factionA`: pointer (ArgInt), 1 `factionB`: pointer (ArgInt)
- Returns: bool

### `npcai.factionFriendOpt`

Game function.

- Stable id: `0x00360164`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `factionA`: pointer (ArgInt), 1 `factionB`: pointer (ArgInt), 2 `options`: pointer (ArgInt)
- Returns: bool

### `npcai.factionHostileValue`

Pure faction-table predicate by faction value (true when factionA treats factionB as hostile). kiln.npcai's own entry, not gated by combat.pvp: the same function as combat.isEnemyFaction.

- Stable id: `0x00360239`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after, override
- Arguments: 0 `factionA`: u8 (ArgInt), 1 `factionB`: u8 (ArgInt)
- Returns: bool

### `npcai.factionFriendValue`

Pure faction-table predicate by faction value (true when factionA treats factionB as friendly). kiln.npcai's own entry, not gated by combat.pvp: the same function as combat.isFriendFaction.

- Stable id: `0x0036023a`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after, override
- Arguments: 0 `factionA`: u8 (ArgInt), 1 `factionB`: u8 (ArgInt)
- Returns: bool

### `npcspeech.npcBubble`

Scopes BubbleDraw interception to NPC bubbles (ignores other HUD callers of BubbleDraw).

- Stable id: `0x00360165`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel
- Arguments: 0 `npcLayerEntry`: pointer (ArgInt), 1 `layer`: pointer (ArgInt), 2 `slots`: pointer (ArgInt), 3 `pos`: pointer (ArgInt)
- Returns: nothing

### `npcspeech.bubbleDraw`

Game function.

- Stable id: `0x00360166`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: 0 `bubbleParams`: pointer (ArgInt)
- Returns: nothing

### `npcdialog.dialogUpdate`

Updates dialog window open/close/farewell state and calls SetLine for custom greetings.

- Stable id: `0x00360167`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: 0 `dialogWindow`: pointer (ArgInt)
- Returns: u8

### `npcdialog.setLine`

Game function.

- Stable id: `0x00360168`
- Side and thread: client, clientMain
- Tier: service; capability: `npcspeech.menu_line`
- Stages: call
- Arguments: 0 `dialogWindow`: pointer (ArgInt), 1 `lineTag`: u32 (ArgInt)
- Returns: nothing

### `npcdialog.buildTopics`

Appends custom Kiln dialogue topic entries into DialogWindow's topic vector (calling the vector's grow callback at +list.grow when needed).

- Stable id: `0x00360169`
- Side and thread: client, clientMain
- Tier: service; capability: `npcspeech.topics`
- Stages: observe, before, after
- Arguments: 0 `dialogWindow`: pointer (ArgInt)
- Returns: nothing

### `npcdialog.sayLine`

Game function.

- Stable id: `0x0036016a`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel
- Arguments: 0 `dialogWindow`: pointer (ArgInt), 1 `lineEntry`: pointer (ArgInt)
- Returns: nothing

### `npcdialog.dialogWindow`

- Stable id: `0x0036016b`
- Side and thread: client, clientMain
- Tier: service; capability: `npcspeech.close`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `dialogWindow`: pointer (ArgInt)
- Returns: u8

### `players.actionReset`

Game function.

- Stable id: `0x0036016c`
- Side and thread: both, serverTick
- Tier: service; capability: `players.action_cancel`
- Stages: call
- Arguments: 0 `actor`: pointer (ArgInt)
- Returns: nothing

### `players.subSequence`

Game function.

- Stable id: `0x0036016d`
- Side and thread: both, any
- Tier: service; capability: `players.sequence_names`
- Stages: call
- Arguments: 0 `registry`: pointer (ArgInt), 1 `sequence`: u32 (ArgInt), 2 `sub`: u8 (ArgInt)
- Returns: pointer

### `players.xpForLevel`

Game function.

- Stable id: `0x0036016e`
- Side and thread: both, any
- Tier: service; capability: `players.progression`
- Stages: call
- Arguments: 0 `level`: u32 (ArgInt), 1 `balancing`: pointer (ArgInt)
- Returns: u32

### `players.levelCap`

Game function.

- Stable id: `0x0036016f`
- Side and thread: both, any
- Tier: service; capability: `players.progression`
- Stages: call
- Arguments: 0 `balancing`: pointer (ArgInt)
- Returns: u32

### `players.skillPointsPerLevel`

Game function.

- Stable id: `0x00360170`
- Side and thread: both, any
- Tier: service; capability: `players.skills`
- Stages: call
- Arguments: 0 `balancing`: pointer (ArgInt)
- Returns: u32

### `players.skillPointsTotal`

Game function.

- Stable id: `0x00360171`
- Side and thread: both, any
- Tier: service; capability: `players.skills`
- Stages: call
- Arguments: 0 `out12`: return buffer (ArgInt), 1 `knowledge`: pointer (ArgInt), 2 `balancing`: pointer (ArgInt), 3 `level`: u32 (ArgInt), 4 `entity`: u32 (ArgInt)
- Returns: pointer

### `players.knowledgePoints`

computes a 32-bit sum to eliminate vanilla u8 overflow at >255 skill points from knowledge.

- Stable id: `0x00360172`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `out`: return buffer (ArgInt), 1 `knowledgeSystem`: pointer (ArgInt), 2 `entityPtr`: pointer (ArgInt)
- Returns: pointer

### `players.knowledgeIndex`

Game function.

- Stable id: `0x00360173`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `map`: pointer (ArgInt), 1 `idPtr`: pointer (ArgInt)
- Returns: u64

### `players.knowledgePlayerContext`

Game function.

- Stable id: `0x00360174`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `entity`: u32 (ArgInt)
- Returns: u32

### `players.knowledgeQueuePush`

Game function.

- Stable id: `0x00360175`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `queue`: pointer (ArgInt), 1 `op16`: pointer (ArgInt)
- Returns: bool

### `skills.nodeById`

- Stable id: `0x00360176`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `nodeId`: u32 (ArgInt), 1 `tree`: pointer (ArgInt)
- Returns: pointer

### `skills.nodeSet`

- Stable id: `0x00360177`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `nodeId`: u32 (ArgInt), 1 `unlocked`: pointer (ArgInt), 2 `unlock`: bool (ArgInt), 3 `tree`: pointer (ArgInt)
- Returns: bool

### `skills.pointsSpent`

- Stable id: `0x00360178`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after
- Arguments: 0 `uiMasks`: pointer (ArgInt), 1 `uiLevels`: pointer (ArgInt), 2 `tree`: pointer (ArgInt)
- Returns: s32

### `skills.reachable`

- Stable id: `0x00360179`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `nodeId`: u32 (ArgInt), 1 `uiMasks`: pointer (ArgInt), 2 `tree`: pointer (ArgInt)
- Returns: bool

### `skills.treeConnected`

- Stable id: `0x0036017a`
- Side and thread: both, any
- Tier: service; capability: `skills.functions`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `ui`: pointer (ArgInt), 1 `tree`: pointer (ArgInt)
- Returns: bool

### `skills.uiRebuild`

- Stable id: `0x0036017b`
- Side and thread: both, any
- Tier: service; capability: `skills.functions`
- Stages: call
- Arguments: 0 `ui`: pointer (ArgInt), 1 `unlocked`: pointer (ArgInt), 2 `tree`: pointer (ArgInt)
- Returns: bool

### `quests.blockStore`

Game function.

- Stable id: `0x0036017d`
- Side and thread: both, any
- Tier: service; capability: `quests.knowledge`
- Stages: call
- Arguments: 0 `map`: pointer (ArgInt), 1 `idPtr`: pointer (ArgInt), 2 `statePtr`: pointer (ArgInt)
- Returns: bool

### `quests.changeListAppend`

Game function.

- Stable id: `0x0036017e`
- Side and thread: both, any
- Tier: service; capability: `quests.changes`
- Stages: call
- Arguments: 0 `list`: pointer (ArgInt), 1 `id`: u32 (ArgInt), 2 `state`: u64 (ArgInt)
- Returns: nothing

### `quests.knowledgeApplyOp`

Game function.

- Stable id: `0x0036017f`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `registry`: pointer (ArgInt), 1 `sink`: pointer (ArgInt), 2 `op16`: pointer (ArgInt)
- Returns: nothing

### `quests.knowledgeApplyPlayer`

Hooked to rollback entries appended to xpList for guarded (player, knowledgeId) pairs so shared progression grants without duplicate XP.

- Stable id: `0x00360180`
- Side and thread: both, serverTick
- Tier: service; capability: `quests.grant_no_xp`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `registry`: pointer (ArgInt), 1 `xpList`: pointer (ArgInt), 2 `op16`: pointer (ArgInt), 3 `player`: u64 (ArgInt)
- Returns: u64

### `quests.knowledgeApplyQueue`

Game function.

- Stable id: `0x00360181`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after
- Arguments: 0 `registry`: pointer (ArgInt), 1 `queue`: pointer (ArgInt), 2 `sink`: pointer (ArgInt)
- Returns: nothing

### `quests.queryEval`

Game function.

- Stable id: `0x00360182`
- Side and thread: both, serverTick
- Tier: service; capability: `quests.journal`
- Stages: call
- Arguments: 0 `out16`: return buffer (ArgInt), 1 `knowledge`: pointer (ArgInt), 2 `query12`: pointer (ArgInt), 3 `player`: u32 (ArgInt), 4 `opts`: pointer (ArgInt)
- Returns: pointer

### `quests.localQueryEval`

The client's own journal query (the function the game's journal and quest pages call): evaluates a KnowledgeQueryData against the client world's G38Knowledge copy, the joined client included.

- Stable id: `0x00360273`
- Side and thread: client, clientMain
- Tier: service; capability: `quests.local_journal`
- Stages: call
- Arguments: 0 `out16`: return buffer (ArgInt), 1 `knowledge`: pointer (ArgInt), 2 `query12`: pointer (ArgInt), 3 `opts`: pointer (ArgInt)
- Returns: pointer

### `quests.localKnowledgeVersion`

The client world's G38Knowledge copy's change counter, which the game's UI compares before it asks the journal again.

- Stable id: `0x00360274`
- Side and thread: client, clientMain
- Tier: service; capability: `quests.local_journal`
- Stages: call
- Arguments: 0 `knowledge`: pointer (ArgInt)
- Returns: u16

### `quests.questReward`

- Stable id: `0x00360183`
- Side and thread: both, jobWorker
- Tier: service; capability: `quests.quest_rewards`
- Stages: observe, before, after
- Arguments: 0 `out`: return buffer (ArgInt), 1 `ctx`: pointer (ArgInt), 2 `playerPtr`: pointer (ArgInt), 3 `rewards`: pointer (ArgInt), 4 `knowledgeId`: u32 (ArgInt)
- Returns: pointer

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `rewardPaid` | modify | no | `quests.quest_rewards` | rewardCount, rewardList | rewardCount | `0x10000` |

### `quests.staticPlayerFind`

Game function.

- Stable id: `0x00360184`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `map`: pointer (ArgInt), 1 `id`: u32 (ArgInt)
- Returns: pointer

### `quests.staticWorldFind`

Game function.

- Stable id: `0x00360185`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `map`: pointer (ArgInt), 1 `id`: u32 (ArgInt)
- Returns: pointer

### `quests.npcEvalUnlocks`

- Stable id: `0x00360186`
- Side and thread: both, any
- Tier: service; capability: `quests.npc_pages`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `out`: return buffer (ArgInt), 1 `ctx`: pointer (ArgInt), 2 `seenVersion`: pointer (ArgInt), 3 `span`: pointer (ArgInt)
- Returns: pointer

### `quests.npcRegistrySetUnlocks`

Game function.

- Stable id: `0x00360187`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: 0 `registry`: pointer (ArgInt), 1 `mask`: u64 (ArgInt), 2 `version`: u16 (ArgInt)
- Returns: nothing

### `quests.npcIsUnlocked`

Game function.

- Stable id: `0x00360188`
- Side and thread: both, any
- Tier: service; capability: `quests.npc_pages`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `out16`: return buffer (ArgInt), 1 `registry`: pointer (ArgInt), 2 `npcId`: u32 (ArgInt)
- Returns: pointer

### `quests.npcFind`

Game function.

- Stable id: `0x00360189`
- Side and thread: both, any
- Tier: service; capability: `quests.npc_pages`
- Stages: call
- Arguments: 0 `registry`: pointer (ArgInt), 1 `npcId`: u32 (ArgInt)
- Returns: pointer

### `routines.villagerWorker`

- Stable id: `0x0036018a`
- Side and thread: both, jobWorker
- Tier: service; capability: `routines.decisions`
- Stages: observe, before, after, cancel
- Arguments: 0 `ctx`: pointer (ArgInt)
- Returns: nothing

### `routines.decideTask`

- Stable id: `0x0036018b`
- Side and thread: both, jobWorker
- Tier: service; capability: `routines.decisions`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `ctx`: pointer (ArgInt), 1 `phase`: u8 (ArgInt)
- Returns: nothing

### `routines.setDecision`

Not hooked by kiln.routines (called directly to apply custom decision).

- Stable id: `0x0036018c`
- Side and thread: both, jobWorker
- Tier: service; capability: `routines.decisions`
- Stages: call, observe, before, after, cancel
- Arguments: 0 `ctx`: pointer (ArgInt), 1 `decision`: u8 (ArgInt)
- Returns: nothing

### `routines.setState`

- Stable id: `0x0036018d`
- Side and thread: both, jobWorker
- Tier: service; capability: `routines.decisions`
- Stages: call, observe, before, after, cancel
- Arguments: 0 `ctx`: pointer (ArgInt), 1 `state`: u8 (ArgInt)
- Returns: nothing

### `routines.finishState`

- Stable id: `0x0036018e`
- Side and thread: both, jobWorker
- Tier: service; capability: `routines.decisions`
- Stages: call, observe, before, after
- Arguments: 0 `ctx`: pointer (ArgInt), 1 `condition`: u8 (ArgInt)
- Returns: bool

### `routines.sleepCheck`

- Stable id: `0x0036018f`
- Side and thread: both, jobWorker
- Tier: service; capability: `routines.decisions`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `ctx`: pointer (ArgInt)
- Returns: bool

### `routines.processCommands`

- Stable id: `0x00360190`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: 0 `ctx`: pointer (ArgInt)
- Returns: nothing

### `routines.baseAdoption`

Optional hook for routines.keep_home.

- Stable id: `0x00360191`
- Side and thread: both, jobWorker
- Tier: service; capability: `routines.keep_home`
- Stages: observe, before, after
- Arguments: 0 `ctx`: pointer (ArgInt)
- Returns: nothing

### `settings.sendServerInfo`

Also exposed via EMF alias 'SendServerInfo'.

- Stable id: `0x00360192`
- Side and thread: both, serverTick
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: 0 `gameServer`: pointer (ArgInt), 1 `a2`: u64 (ArgInt), 2 `a3`: u64 (ArgInt), 3 `a4`: u64 (ArgInt)
- Returns: u64

### `settings.worldSettingsStore`

Client-only: persists modified GameSettings into a hosted world's Save2 slot on main thread under SEH.

- Stable id: `0x00360193`
- Side and thread: client, clientMain
- Tier: service; capability: `settings.world_save`
- Stages: call
- Arguments: 0 `save2`: pointer (ArgInt), 1 `settings`: pointer (ArgInt), 2 `preset`: u8 (ArgInt)
- Returns: nothing

### `skills.treeLoad`

Game function.

- Stable id: `0x00360194`
- Side and thread: both, any
- Tier: service; capability: `skills.tree_load`
- Stages: observe, before, after
- Arguments: 0 `tree`: pointer (ArgInt)
- Returns: nothing

### `skills.loginCheck`

- Stable id: `0x00360195`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `out`: return buffer (ArgInt), 1 `iter`: pointer (ArgInt)
- Returns: pointer

### `skills.levelsValid`

Game function.

- Stable id: `0x00360196`
- Side and thread: both, any
- Tier: service; capability: `skills.functions`
- Stages: call
- Arguments: 0 `unlocked`: pointer (ArgInt), 1 `ui`: pointer (ArgInt), 2 `tree`: pointer (ArgInt)
- Returns: bool

### `skills.writeAccess`

Game function.

- Stable id: `0x00360197`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `accessor`: pointer (ArgInt)
- Returns: pointer

### `skills.isUnlocked`

Game function.

- Stable id: `0x00360198`
- Side and thread: both, any
- Tier: service; capability: `skills.shadow`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `nodeId`: u32 (ArgInt), 1 `masks`: pointer (ArgInt), 2 `tree`: pointer (ArgInt)
- Returns: bool

### `skills.reset`

Game function.

- Stable id: `0x00360199`
- Side and thread: both, any
- Tier: service; capability: `skills.shadow`
- Stages: observe, before, after
- Arguments: 0 `iter`: pointer (ArgInt), 1 `paid`: s8 (ArgInt)
- Returns: nothing

### `skills.treeUi`

Game function.

- Stable id: `0x0036019a`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: 0 `ctx`: pointer (ArgInt)
- Returns: nothing

### `skills.treePage`

Client-only UI page function; hooked to snapshot skill-tree canvas widget layout and execute glide pan.

- Stable id: `0x0036019b`
- Side and thread: client, clientMain
- Tier: service; capability: `skills.canvas`
- Stages: observe, before, after
- Arguments: 0 `arg1`: u64 (ArgInt), 1 `arg2`: u64 (ArgInt)
- Returns: u64

### `skills.uiLayerBegin`

Game function.

- Stable id: `0x0036019c`
- Side and thread: client, clientMain
- Tier: service; capability: `skills.canvas`
- Stages: call
- Arguments: 0 `layer`: pointer (ArgInt), 1 `name`: pointer (ArgInt), 2 `full`: u8 (ArgInt), 3 `order`: u32 (ArgInt), 4 `a`: s32 (ArgInt), 5 `b`: u32 (ArgInt)
- Returns: pointer

### `skills.uiLayerEnd`

Game function.

- Stable id: `0x0036019d`
- Side and thread: client, clientMain
- Tier: service; capability: `skills.canvas`
- Stages: call
- Arguments: 0 `layer`: pointer (ArgInt)
- Returns: nothing

### `steamguard.reportAchievements`

Process-lifetime guard hook (never revoked). Suppresses Steam achievement unlock reporting (returns 0 without calling original) when mods are active.

- Stable id: `0x0036019e`
- Side and thread: client, any
- Tier: service; capability: `steam.achievement_guard`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `provider`: pointer (ArgInt), 1 `a2`: pointer (ArgInt), 2 `ops`: pointer (ArgInt), 3 `a4`: pointer (ArgInt)
- Returns: u64

### `time.setTimeOfDay`

Also exposed via EMF alias 'SetTimeOfDay'.

- Stable id: `0x0036019f`
- Side and thread: both, serverTick
- Tier: service; capability: `-`
- Stages: call, observe, before, after
- Arguments: 0 `daytime`: pointer (ArgInt), 1 `tod`: s64 (ArgInt), 2 `ecsTime`: s64 (ArgInt)
- Returns: u64

### `time.todToGameTime`

Game function.

- Stable id: `0x003601a0`
- Side and thread: both, serverTick
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `daytime`: pointer (ArgInt), 1 `tod`: s64 (ArgInt)
- Returns: s64

### `time.gameTimeToTod`

Game function.

- Stable id: `0x003601a1`
- Side and thread: both, any
- Tier: service; capability: `time.read`
- Stages: call
- Arguments: 0 `daytime`: pointer (ArgInt), 1 `gameTime`: s64 (ArgInt)
- Returns: s64

### `time.getGameTime`

- Stable id: `0x003601a2`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `daytime`: pointer (ArgInt), 1 `ecsNow`: s64 (ArgInt)
- Returns: s64

### `time.setTimeScale`

- Stable id: `0x003601a3`
- Side and thread: both, serverTick
- Tier: service; capability: `time.scale`
- Stages: call, observe, before, after, cancel
- Arguments: 0 `daytime`: pointer (ArgInt), 1 `scale`: f32 (ArgF32), 2 `ecsNow`: s64 (ArgInt)
- Returns: nothing

### `time.weatherUpdate`

Game function.

- Stable id: `0x003601a4`
- Side and thread: both, serverTick
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: 0 `weatherSystem`: pointer (ArgInt), 1 `a`: u64 (ArgInt), 2 `b`: u64 (ArgInt), 3 `c`: u64 (ArgInt)
- Returns: u64

### `time.weatherUpdateLayers`

Game function.

- Stable id: `0x003601a5`
- Side and thread: both, serverTick
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: 0 `weatherSystem`: pointer (ArgInt), 1 `weatherRes`: pointer (ArgInt), 2 `now`: s64 (ArgInt), 3 `params`: pointer (ArgInt)
- Returns: nothing

### `time.weatherRemoveInstance`

Game function.

- Stable id: `0x003601a6`
- Side and thread: both, serverTick
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `weatherSystem`: pointer (ArgInt), 1 `handle`: u32 (ArgInt)
- Returns: nothing

### `time.weatherStartPhenomenon`

Game function.

- Stable id: `0x003601a7`
- Side and thread: both, serverTick
- Tier: service; capability: `time.weather_choose`
- Stages: call
- Arguments: 0 `weatherSystem`: pointer (ArgInt), 1 `weatherRes`: pointer (ArgInt), 2 `now`: s64 (ArgInt), 3 `layer`: u64 (ArgInt), 4 `choice`: u8 (ArgInt), 5 `duration`: pointer (ArgInt)
- Returns: nothing

### `tools.historyBegin`

- Stable id: `0x003601a8`
- Side and thread: both, jobWorker
- Tier: service; capability: `tools.history`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `allocator`: u64 (ArgInt), 1 `storage`: u64 (ArgInt)
- Returns: u64

### `tools.historyDiscard`

Game function.

- Stable id: `0x003601a9`
- Side and thread: both, jobWorker
- Tier: service; capability: `tools.history`
- Stages: call
- Arguments: 0 `storage`: u64 (ArgInt)
- Returns: nothing

### `tools.materialSelector`

CRITICAL: NEVER entry-hook (modes is empty) so Building Tools 0.34.0/0.35.2 signature scans see original entry bytes.

- Stable id: `0x003601aa`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: taps only
- Arguments: 0 `groups`: pointer (ArgInt), 1 `access`: pointer (ArgInt), 2 `currentOnly`: u8 (ArgInt)
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `body` | observe | yes | `-` | groups, access, currentOnly, frameRsp | - | `0x0` |
| `done` | observe (mutates memory) | yes | `-` | frameRsp, selectorState | - | `0x0` |
| `stockRowsRet` | observe (mutates memory) | no | `crafting.build_ui` | selectorState, frameRsp, materialPool, materialIndex, groupIndex | - | `0x0` |

### `tools.materialPreview`

Game function.

- Stable id: `0x003601ab`
- Side and thread: client, clientMain
- Tier: service; capability: `tools.preview`
- Stages: observe, before, after
- Arguments: 0 `out`: return buffer (ArgInt), 1 `itemPtr`: pointer (ArgInt), 2 `group`: pointer (ArgInt)
- Returns: pointer

### `tools.terrainCarveKernel`

Verifies exact prologue bytes before installing; copies brush with filtered cell coefficients when active policy is REMOVE.

- Stable id: `0x003601ac`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `brush`: pointer (ArgInt), 1 `cells`: pointer (ArgInt), 2 `unknown`: pointer (ArgInt), 3 `origin`: pointer (ArgInt), 4 `dims`: pointer (ArgInt)
- Returns: bool

### `tools.terrainCarveDispatch`

Zeroes post-kernel unfiltered cleanup flags[1..2] for active REMOVE policy.

- Stable id: `0x003601ad`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `terrain`: pointer (ArgInt), 1 `box`: pointer (ArgInt), 2 `buffers`: pointer (ArgInt), 3 `begin`: pointer (ArgInt), 4 `end`: pointer (ArgInt), 5 `flags`: pointer (ArgInt), 6 `brush`: pointer (ArgInt)
- Returns: bool

### `tools.removeBuildingVoxels`

Returns 1 without calling original during active REMOVE terrain-only tool strokes.

- Stable id: `0x003601ae`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `operation`: pointer (ArgInt), 1 `brush`: pointer (ArgInt), 2 `item`: u32 (ArgInt)
- Returns: u8

### `tools.terrainCostBuild`

- Stable id: `0x003601af`
- Side and thread: both, jobWorker
- Tier: service; capability: `tools.paid_terrain`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `list`: pointer (ArgInt), 1 `operation`: pointer (ArgInt), 2 `description`: pointer (ArgInt), 3 `volume`: f32 (ArgF32)
- Returns: nothing

### `tools.terrainCostScale`

- Stable id: `0x003601b0`
- Side and thread: both, jobWorker
- Tier: service; capability: `tools.paid_terrain`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `list`: pointer (ArgInt), 1 `operation`: pointer (ArgInt), 2 `actor`: pointer (ArgInt), 3 `inventories`: pointer (ArgInt), 4 `items`: pointer (ArgInt), 5 `description`: pointer (ArgInt), 6 `volume`: f32 (ArgF32), 7 `sources`: pointer (ArgInt)
- Returns: f32

### `tools.materialListAppend`

Game function.

- Stable id: `0x003601b1`
- Side and thread: both, jobWorker
- Tier: service; capability: `tools.paid_terrain`
- Stages: call
- Arguments: 0 `list`: pointer (ArgInt), 1 `record`: pointer (ArgInt)
- Returns: pointer

### `ui.ammoFinalizer`

Preserves Kiln-bound arrow/spell selection across selector finalization.

- Stable id: `0x003601b2`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: 0 `groups`: pointer (ArgInt), 1 `a`: pointer (ArgInt), 2 `b`: pointer (ArgInt), 3 `c`: pointer (ArgInt), 4 `d`: pointer (ArgInt), 5 `e`: pointer (ArgInt)
- Returns: nothing

### `ui.ammoPick`

Intercepts arrow/spell picks.

- Stable id: `0x003601b3`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel
- Arguments: 0 `groups`: pointer (ArgInt), 1 `input`: pointer (ArgInt), 2 `category`: u8 (ArgInt), 3 `item`: u32 (ArgInt), 4 `version`: u32 (ArgInt)
- Returns: nothing

### `ui.ammoSelectAction`

Holds Kiln's ammo cursor over game selection reconciliation until server swap lands.

- Stable id: `0x003601b4`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `out`: return buffer (ArgInt), 1 `group`: pointer (ArgInt), 2 `category`: u8 (ArgInt), 3 `context`: pointer (ArgInt), 4 `a5`: pointer (ArgInt), 5 `a6`: pointer (ArgInt), 6 `a7`: pointer (ArgInt), 7 `a8`: pointer (ArgInt)
- Returns: pointer

### `vfx.createInstance`

Guard detour preventing engine abort on unregistered VFX GUIDs (returns 0 in *out when unknown).

- Stable id: `0x003601b6`
- Side and thread: client, any
- Tier: service; capability: `-`
- Stages: observe, before, after, cancel, override
- Arguments: 0 `out`: return buffer (ArgInt), 1 `scene`: u64 (ArgInt), 2 `guid`: pointer (ArgInt), 3 `transform`: pointer (ArgInt), 4 `params`: pointer (ArgInt)
- Returns: pointer

### `vfx.fxStart`

Game function.

- Stable id: `0x003601b7`
- Side and thread: client, clientMain
- Tier: service; capability: `vfx.play`
- Stages: observe, before, after
- Arguments: 0 `fxController`: u64 (ArgInt), 1 `entry`: pointer (ArgInt), 2 `now`: s64 (ArgInt), 3 `timing`: pointer (ArgInt)
- Returns: nothing

### `vfx.fxUpdate`

Game function.

- Stable id: `0x003601b8`
- Side and thread: client, clientMain
- Tier: service; capability: `vfx.play`
- Stages: observe, before, after
- Arguments: 0 `fxController`: u64 (ArgInt), 1 `now`: s64 (ArgInt), 2 `mask`: u16 (ArgInt)
- Returns: nothing

### `vfx.fxPlayAt`

Game function.

- Stable id: `0x003601b9`
- Side and thread: client, clientMain
- Tier: service; capability: `vfx.play`
- Stages: call
- Arguments: 0 `fxController`: u64 (ArgInt), 1 `now`: s64 (ArgInt), 2 `guid`: pointer (ArgInt), 3 `transform`: pointer (ArgInt), 4 `params`: pointer (ArgInt), 5 `timing`: pointer (ArgInt)
- Returns: u32

### `vfx.fxPlayAttached`

Game function.

- Stable id: `0x003601ba`
- Side and thread: client, clientMain
- Tier: service; capability: `vfx.play`
- Stages: call
- Arguments: 0 `fxController`: u64 (ArgInt), 1 `now`: s64 (ArgInt), 2 `guid`: pointer (ArgInt), 3 `attach`: pointer (ArgInt), 4 `params`: pointer (ArgInt), 5 `timing`: pointer (ArgInt)
- Returns: u32

### `vfx.fxStop`

Game function.

- Stable id: `0x003601bb`
- Side and thread: client, clientMain
- Tier: service; capability: `vfx.play`
- Stages: call
- Arguments: 0 `fxController`: u64 (ArgInt), 1 `handlePtr`: pointer (ArgInt), 2 `now`: s64 (ArgInt), 3 `fade`: pointer (ArgInt)
- Returns: nothing

### `vfx.fxLookup`

Game function.

- Stable id: `0x003601bc`
- Side and thread: client, any
- Tier: service; capability: `vfx.play`
- Stages: call
- Arguments: 0 `pool`: u64 (ArgInt), 1 `handle`: u32 (ArgInt)
- Returns: pointer

### `vfx.setParameter`

Game function.

- Stable id: `0x003601bd`
- Side and thread: client, clientMain
- Tier: service; capability: `vfx.play`
- Stages: call
- Arguments: 0 `scene`: u64 (ArgInt), 1 `instance`: u32 (ArgInt), 2 `hash`: u32 (ArgInt), 3 `type`: u32 (ArgInt), 4 `valueSpan`: pointer (ArgInt)
- Returns: nothing

### `vfx.setTransform`

Game function.

- Stable id: `0x003601be`
- Side and thread: client, clientMain
- Tier: service; capability: `vfx.move`
- Stages: call
- Arguments: 0 `scene`: u64 (ArgInt), 1 `instance`: u32 (ArgInt), 2 `transform`: pointer (ArgInt)
- Returns: nothing

### `vfx.renderCreateVfx`

Game function.

- Stable id: `0x003601bf`
- Side and thread: client, any
- Tier: service; capability: `vfx.play`
- Stages: call
- Arguments: 0 `render`: u64 (ArgInt), 1 `guid`: pointer (ArgInt), 2 `params`: pointer (ArgInt), 3 `transform`: pointer (ArgInt)
- Returns: u32

### `vfx.resolve`

Game function.

- Stable id: `0x003601c0`
- Side and thread: client, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `vfxSystem`: u64 (ArgInt), 1 `guid`: pointer (ArgInt)
- Returns: u32

### `visuals.resolveEquipmentVisuals`

Resolves 24 VisualEquippedItems slots and applies per-entity visual overrides after original runs.

- Stable id: `0x003601c1`
- Side and thread: both, jobWorker
- Tier: service; capability: `visuals.equipment`
- Stages: observe, before, after, cancel
- Arguments: 0 `outSlots`: pointer (ArgInt), 1 `inOutHideMask`: pointer (ArgInt), 2 `optOutBlendMask`: pointer (ArgInt), 3 `params`: pointer (ArgInt)
- Returns: nothing

### `spawn.createEntity`

Also EMF alias 'CreateEntity'.

- Stable id: `0x003601cc`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `storage`: u64 (ArgInt), 1 `entityId`: u32 (ArgInt), 2 `request`: pointer (ArgInt), 3 `mask`: pointer (ArgInt)
- Returns: u32

### `ui.uiScopeOpen`

Opens a named UI scope in place (scope: the record the game fills; name: the scope's name, its length and its hash). Kiln's skills canvas calls it (skills.canvas).

- Stable id: `0x003601cd`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: call, after
- Arguments: 0 `scope`: pointer (ArgInt), 1 `name`: pointer (ArgInt)
- Returns: nothing

### `combat.seqAdvance`

Scope anchor for SeqAdvance (per-actor sequence advance helper) mid-function tap(s).

- Stable id: `0x003601ff`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: taps only
- Arguments: none
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `seqClock` | observe (mutates memory) | yes | `combat.action_speed` | elapsedNsPtr, rowAccessor, actionSequenceServer, actionSequenceClient | - | `0x0` |

### `combat.graphWrap`

Scope anchor for GraphWrap (animation graph binding wrapper) mid-function tap(s).

- Stable id: `0x00360200`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: taps only
- Arguments: none
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `graphBind` | observe | yes | `combat.action_speed` | graphInstance, callerFrameBase | - | `0x0` |

### `combat.regenProgram`

Scope anchor for health_recharge mid-function tap(s).

- Stable id: `0x00360207`
- Side and thread: both, jobWorker
- Tier: service; capability: `combat.regen`
- Stages: taps only
- Arguments: none
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `regenAdd` | modify | no | `combat.regen` | regenPoints, programCtx | regenPoints | `0x10000` |

### `rules.cursorFlags`

Scope anchor for CursorFlags (build cursor refusal flag computation) mid-function tap(s).

- Stable id: `0x00360209`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: taps only
- Arguments: none
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `cursorFlagsStored` | observe (mutates memory) | no | `-` | flagsPtr, cursorCtx, queryPtr, stackPtr | - | `0x0` |
| `cursorFlagsOccupied` | observe (mutates memory) | no | `rules.cursor_occupied` | flagsPtr, cursorCtx | - | `0x0` |
| `altarPlacementFinal` | observe (mutates memory) | no | `rules.active_altar_placement` | stackPtr, cursorCtx, flagsPtr, queryPtr | - | `0x0` |

### `rules.altarCursorMain`

- Stable id: `0x0036020a`
- Side and thread: both, jobWorker
- Tier: service; capability: `rules.active_altar_placement`
- Stages: taps only
- Arguments: none
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `altarPlacementCapture` | observe | no | `rules.active_altar_placement` | frameBase, queryPtr, flagsPtr, cursorCtx | - | `0x0` |

### `rules.altarRemovalCheck`

Scope anchor for Shared altar removal inhibitor check mid-function tap(s).

- Stable id: `0x0036020b`
- Side and thread: both, jobWorker
- Tier: service; capability: `rules.active_altar_removal`
- Stages: taps only
- Arguments: none
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `altarRemovalInhibitor` | observe (mutates memory) | no | `rules.active_altar_removal` | stackPtr, cursorCtx, candidateTarget | - | `0x0` |

### `rules.actorRotation`

Scope anchor for actor_rotation mid-function tap(s).

- Stable id: `0x00360213`
- Side and thread: both, jobWorker
- Tier: service; capability: `rules.glide_steer`
- Stages: taps only
- Arguments: none
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `glideSteer` | modify | no | `rules.glide_steer` | frameBase, pitchStep, pitch, maxStep | pitchStep | `0x40` |

### `rules.fillUiHealthbar`

- Stable id: `0x00360214`
- Side and thread: client, clientMain
- Tier: service; capability: `rules.healthbar_guard`
- Stages: taps only
- Arguments: none
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `healthbarRay` | observe (mutates memory) | no | `rules.healthbar_guard` | rayStart, rayEnd, playerX, playerY, frameBase | - | `0x0` |

### `rules.hudCompass`

Scope anchor for doHudCompass mid-function tap(s).

- Stable id: `0x00360215`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: taps only
- Arguments: none
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `playerCompassDistance` | modify | no | `rules.player_compass` | - | compassDistSq | `0x80` |

### `rules.playerNameplates`

Scope anchor for PlayerNameplates drawing loop mid-function tap(s).

- Stable id: `0x00360216`
- Side and thread: client, clientMain
- Tier: service; capability: `rules.player_nameplate`
- Stages: taps only
- Arguments: none
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `playerNameplateDistance` | modify | no | `rules.player_nameplate` | - | nameplateDist | `0x40` |

### `combat.deathProgram`

Scope anchor for DeathProgram mid-function tap(s).

- Stable id: `0x00360217`
- Side and thread: both, jobWorker
- Tier: service; capability: `events.death`
- Stages: taps only
- Arguments: none
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `deathBoundary` | modify | yes | `events.death` | health, programCtx, stackPtr | resumeIp | `0x400000000` |

### `content.lootContainerGenerate`

Container loot generation function.

- Stable id: `0x0036021a`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: taps only
- Arguments: none
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `contextBuilt` | observe (mutates memory) | no | `-` | programContext, inputs, frameBase, stackPtr | - | `0x0` |

### `items.getItemVolume`

Computes the Volume impact value (OptS32) of an item.

- Stable id: `0x0036022d`
- Side and thread: both, any
- Tier: advanced; capability: `items.volume`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `item`: read-only pointer (ArgInt)
- Returns: pointer

### `weather.sampleAt`

Samples weather state (WeatherSample, four floats) at a world transform and timestamp.

- Stable id: `0x0036022e`
- Side and thread: both, serverTick
- Tier: advanced; capability: `weather.sample`
- Stages: call, observe, before, after, cancel, override
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `weather`: read-only pointer (ArgInt), 2 `at`: read-only pointer (ArgInt), 3 `now`: s64 (ArgInt)
- Returns: pointer

### `players.attrRecompute`

Re-runs u32 attribute formulas and clamps on a component (Level), for kiln.progression and the flame (quests.flame). The same game function as items.attrChangedU32, under players' own symbol. No capability: two services share it (progression gates on players.progression, the flame on quests.flame and players.progression, each at install), so a hold on one service's capability never turns the other off, as on the base.

- Stable id: `0x0036023b`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `component`: pointer (ArgInt), 1 `registry`: pointer (ArgInt)
- Returns: nothing

### `players.skillUiRebuild`

Rebuilds a skill-tree UI state from the unlocked nodes, for kiln.progression's skill path. The same game function as skills.uiRebuild, under players' own symbol and feature: holding or losing skills.functions leaves the skill path on, as on the base.

- Stable id: `0x0036023c`
- Side and thread: both, any
- Tier: service; capability: `players.skills`
- Stages: call
- Arguments: 0 `ui`: pointer (ArgInt), 1 `unlocked`: pointer (ArgInt), 2 `tree`: pointer (ArgInt)
- Returns: bool

### `players.skillTreeConnected`

Checks that a skill-tree UI state's unlocked nodes are connected, for kiln.progression's skill path. The same game function as skills.treeConnected, under players' own symbol and feature: holding or losing skills.functions leaves the skill path on, as on the base.

- Stable id: `0x0036023d`
- Side and thread: both, any
- Tier: service; capability: `players.skills`
- Stages: call
- Arguments: 0 `ui`: pointer (ArgInt), 1 `tree`: pointer (ArgInt)
- Returns: bool

### `tools.rootIdentity`

Resolves the display identity of an item in client UI, for kiln.tools' family roots. The same game function as content.itemShown, under tools' own symbol and feature: holding or losing content.shown_self leaves tools' identity on, as on the base.

- Stable id: `0x0036023e`
- Side and thread: client, clientMain
- Tier: service; capability: `tools.identity`
- Stages: before, after, cancel
- Arguments: 0 `out`: return buffer (ArgInt), 1 `item`: read-only pointer (ArgInt)
- Returns: pointer

### `preview.appearancePrefix`

Writes the 24 appearance records (one per resolved equipment slot) the stock character preview draws from, for kiln.visuals' preview colours and kiln.preview's owned subject copy. The equipment screen's producer (preview.localProducer, render) calls it right after visuals.resolveEquipmentVisuals with the same slot array; four other callers fill their own previews' buffers, so it is not tied to one thread.

- Stable id: `0x0036023f`
- Side and thread: client, any
- Tier: service; capability: `visuals.colors_preview`
- Stages: call, observe, before, after
- Arguments: 0 `out`: pointer (ArgInt), 1 `outMask`: pointer (ArgInt), 2 `characterSetup`: read-only pointer (ArgInt), 3 `selections`: read-only pointer (ArgInt), 4 `itemRegistry`: pointer (ArgInt), 5 `presetRegistry`: pointer (ArgInt)
- Returns: bool

### `abilities.specialAbilityUpdate`

The game's per-step focus (special ability) update: adds the step's focus gains and, when the value crosses its max, sends the game's own 'special ability full' notification (the weapon glow and its sound). Runs in the server world (dedicated server or host) and in a game client's prediction storage. Scope anchor for its chargeCheck tap.

- Stable id: `0x00360246`
- Side and thread: both, jobWorker
- Tier: service; capability: `abilities.special_full`
- Stages: taps only
- Arguments: none
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `chargeCheck` | modify | yes | `abilities.special_full` | value, programContext, frame | value | `0x200000` |

### `ui.playStateUi`

Builds the full in-game UI (HUD and all open windows) once per frame on the client main thread, taking no parameters (it reads the global UI app directly). The widget tree is open around it, so before- and after-hooks can draw custom widgets. Watch out: runs every in-game frame; keep hook work fast and balance any UI scopes you open. Kiln's own way: Ui.Window, Ui.Screens, and RenderFrameEvent.

- Stable id: `0x003602e9`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: none
- Returns: nothing

### `markers.mapName`

Resolves the title shown on the world map for marker, writes a 24-byte text view ({bytes, length, FNV-1a 64 hash}) into textOut, and returns textOut. Watch out: runs per hovered or labelled marker while the map is open (keep hooks fast), and override hooks must still fill textOut and return textOut. Kiln's own way: MapGameMarkers and Markers.

- Stable id: `0x003602ea`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: call, observe, before, after, override
- Arguments: 0 `textOut`: return buffer (ArgInt), 1 `marker`: read-only pointer (ArgInt)
- Returns: pointer

### `ui.drawListImage`

Adds a textured quad to a UI drawList (used by the map to draw terrain tiles). rect is {x, y, width, height} in screen pixels, image is a u32 UI image ID, and colour packs {u32 ABGR, f32 brightness}. Watch out: drawList must be a live draw list on the client main thread for the current frame. Kiln's own way: Map.AddLayer, RenderFrameEvent (e.Draw / e.PlayHud), and UiDraw.Image.

- Stable id: `0x003602eb`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `drawList`: pointer (ArgInt), 1 `rect`: read-only pointer (ArgInt), 2 `image`: u32 (ArgInt), 3 `colour`: u64 (ArgInt)
- Returns: nothing

### `ui.clipPush`

Pushes a screen-pixel clip rectangle ({x, y, width, height}) onto uiContext for subsequent drawing; when intersect is true it intersects with the active clip rectangle. Watch out: each push needs its pop (ui.clipPop) in the same draw, or the game's own interface after it is cut off. Kiln's own way: Map.AddLayer and UiDraw.

- Stable id: `0x003602ec`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `uiContext`: pointer (ArgInt), 1 `rect`: read-only pointer (ArgInt), 2 `intersect`: bool (ArgInt)
- Returns: nothing

### `creatureFlight.writeVelocity`

Returns a writable pointer to the vec3f velocity component (metres per second) for an ECS system's row slot and marks the component dirty for replication/tracking. Watch out: call only on an ECS job worker with a writable velocity slot reference from the current system row. Kiln's own way: CreatureControl and EcsProgramContext.TrySet / TryWrite.

- Stable id: `0x003602ed`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `slot`: pointer (ArgInt)
- Returns: pointer

### `world.entityComponent`

Finds a component of an entity by the component's type. type points to the type's u16 number. It writes {pointer, row} into out (16 bytes) and returns out; the pointer is null when the entity has no such component. Watch out: the pointer is good only until the entity changes, so use it at once and keep it nowhere. The game runs this function many thousand times in every step on every thread, which is why it can only be called: a C# hook on it would slow the whole game down. Kiln's own way: World.TryRead, World.Has and EcsProgramContext.TryGetOther.

- Stable id: `0x0036030f`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `out`: pointer (ArgInt), 1 `registry`: pointer (ArgInt), 2 `type`: read-only pointer (ArgInt), 3 `entity`: u32 (ArgInt)
- Returns: pointer

### `world.guardedTeleportUpdate`

Carries out the queued teleports: it moves each entity and puts its state right. Watch out: it is a system of the game that runs once in every step for a whole batch of entities, on a job thread, and is here for watching only. Kiln's own way: Blink.To and ProtectedTeleport.To, TeleportOptions.WaitForGround and PlayerRules.TravelWaitForGround to land only where the ground is loaded, and GameSystems.Hook to run code around the system.

- Stable id: `0x00360310`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: observe
- Arguments: 0 `context`: pointer (ArgInt)
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `hold` | modify | yes | `world.teleport_wait` | programCtx, frameBase, stack | nextIp | `0x400000000` |

### `world.despawnCheck`

Decides which creatures are too far from every player and removes them. Watch out: it is a system of the game that runs in every step for a whole batch of entities, on a job thread, and is here for watching only. Kiln's own way: World.KeepAreaLoaded, and GameSystems.Hook to run code around the system.

- Stable id: `0x00360311`
- Side and thread: both, jobWorker
- Tier: service; capability: `-`
- Stages: observe
- Arguments: 0 `context`: pointer (ArgInt)
- Returns: nothing

### `render.outlineColour`

Turns a packed colour (u32 ABGR) into four f32 for the table of outline colours, writes them to colourOut and returns colourOut. Watch out: the table is shared, so a hook that changes a colour changes it for everything outlined with it. Kiln's own way: Ui.World.Outline, which has a colour of its own for each outline.

- Stable id: `0x00360312`
- Side and thread: client, render
- Tier: service; capability: `-`
- Stages: observe, before, after, override
- Arguments: 0 `colourOut`: pointer (ArgInt), 1 `colour`: u32 (ArgInt)
- Returns: pointer

### `camera.transform`

Works out where the player's camera is and which way it looks for this frame. transformOut receives the position as s64[3] at 0 (32.32 fixed point, metres), the rotation as a quaternion of f32 and the scale as f32[3]; the callers fill it with no turn and no move first. Watch out: it runs several times in a frame, on job threads and on the main thread, so a hook that changes the result has to give the same answer each time. Kiln's own way: Camera.SetLocal, Camera.Set and Camera.GetVisual.

- Stable id: `0x00360313`
- Side and thread: client, any
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: 0 `transformOut`: pointer (ArgInt), 1 `camera`: read-only pointer (ArgInt)
- Returns: nothing

### `render.view`

Draws the world as one camera sees it into target: everything of the frame's picture except the interface happens inside. It returns resultOut. Watch out: it runs once for each view in every frame, and work in a hook here adds straight to the frame's time. Kiln's own way: RenderTexture.CaptureWorld for a picture of the world, Render.DrawSurface for a pass of your own, and RenderFrameEvent.

- Stable id: `0x00360314`
- Side and thread: client, render
- Tier: service; capability: `-`
- Stages: observe, before, after
- Arguments: 0 `resultOut`: return buffer (ArgInt), 1 `scene`: pointer (ArgInt), 2 `context`: pointer (ArgInt), 3 `input`: pointer (ArgInt), 4 `target`: pointer (ArgInt)
- Returns: pointer

### `build.tlsfAllocate`

Takes memory from a pool allocator, writes {pointer, two words} to resultOut and returns it. bytes is the size, alignment a power of two; flag 8 asks for zeroed memory. A full pool takes general memory, unless flag 4 says the request may fail (the answer is then empty) or flag 2 keeps it to this pool. Watch out: it runs thousands of times a second on every thread, so a C# hook here slows the whole game down; it calls itself once when it takes general memory, and the game ends when a request that may not fail finds none. Kiln's own way: none; Kiln has no call for the game's memory pools.

- Stable id: `0x00360345`
- Side and thread: both, any
- Tier: service; capability: `-`
- Stages: observe, after
- Arguments: 0 `self`: pointer (ArgInt), 1 `resultOut`: pointer (ArgInt), 2 `bytes`: u64 (ArgInt), 3 `alignment`: u64 (ArgInt), 4 `flags`: u8 (ArgInt), 5 `b`: u8 (ArgInt)
- Returns: pointer

### `ui.clipPop`

Takes back the clip rectangle set last with ui.clipPush, so the drawing that follows on uiContext is cut to the rectangle from before. Watch out: each push needs exactly one pop in the same draw, and a pop without a push takes away a rectangle of the game's. Kiln's own way: Map.AddLayer and UiDraw.

- Stable id: `0x0036034a`
- Side and thread: client, clientMain
- Tier: service; capability: `-`
- Stages: call
- Arguments: 0 `uiContext`: pointer (ArgInt)
- Returns: nothing

### `ui.adaptiveTriggers`

The effect that the game requests in each step for the controller's adaptive triggers, for the local player (weapon, spell and fishing actions). On PC the game passes the effect to a function that does nothing. Scope anchor for its picked tap. Kiln's own way: PadTriggers.

- Stable id: `0x00360441`
- Side and thread: client, clientMain
- Tier: service; capability: `ui.pad_triggers.game`
- Stages: observe
- Arguments: 0 `context`: pointer (ArgInt)
- Returns: nothing

| Tap | Mode | Checked | Capability | Reads | Writes | write_mask |
|---|---|---|---|---|---|---|
| `picked` | observe | no | `ui.pad_triggers.game` | effect, settings | - | `0x0` |

