# gameFunctions (function registry, internal)

<!-- Generated from schema/registry/gameFunctions.json by tools/registrygen/registrygen.py. Do not edit. -->

Internal: the game's symbols, registers and types behind every entry, for Kiln's maintainers. This page is not published; mods use the public page, `docs/kiln/modding/registries/gameFunctions.md`, which names none of them.

Canonical registry of game functions and mid-function taps exposed through kiln.gate.functions. Every cataloged function carries its sigdb symbol, process side, thread expectation, stability tier, allowed entry modes, Win64 parameter signature, and declared mid-function register taps.

- Version: 1.0.0, stable
- C ABI service: `kiln.gate.functions` (`native/core/abi/services/kiln_gate_functions.h`)
- C++20 typed bindings: per-area headers `native/core/abi/game_functions/<area>.g.h` or umbrella `native/core/abi/game_functions.g.h` (`namespace kiln::gate::functions`)

## Functions

| Id | Display name | Side | Thread | Stability | Modes | Capability | Symbol | Taps |
|---|---|---|---|---|---|---|---|---|
| `ui.gameUiFrame` | Game UI Frame | client | clientMain | service | observe, before, after | `-` | `ui/GameUiFrame` | slotLoaded, confirmInsert, screenBegin |
| `ui.recordFrame` | Render Frame Recording | client | render | internal | taps only | `-` | `preview/RecordFrame` | entry, recordHook |
| `ui.dispatchCommand` | UI Command Dispatch | client | clientMain | service | call, observe, before, after | `-` | `clientitems/UiDispatch` | - |
| `ui.commandLoop` | UI Command Loop | client | clientMain | internal | observe, before, after | `-` | `clientitems/UiCommandLoop` | - |
| `items.equipItem` | Equip Item | both | jobWorker | advanced | call, observe, before, after, cancel | `-` | `items/EquipItem` | - |
| `combat.applyDamage` | Apply Damage | both | jobWorker | service | taps only | `combat.damage_calc` | `combat/ApplyDamage` | damageRaw, damageHit, damageTarget, damageFinal, damageQueued, damageQueuedFallback |
| `world.getComponent` | Get Component | both | any | advanced | call, observe, before, after | `-` | `GetComponent` | - |
| `world.getTemplateComponent` | Get Template Component | both | any | advanced | call | `-` | `GetTemplateComponent` | - |
| `world.getEntityTransform` | Get Entity Transform | both | any | advanced | call | `-` | `GetEntityTransform` | - |
| `ui.scrollLayoutBegin` | Scroll Layout Begin | client | clientMain | internal | call | `-` | `ui/ScrollLayoutBegin` | - |
| `ui.scrollLayoutEnd` | Scroll Layout End | client | clientMain | internal | call | `-` | `ui/ScrollLayoutEnd` | inputTarget, wheelTarget |
| `ui.scrollLayoutSpeed` | Scroll Layout Speed | client | clientMain | internal | call | `-` | `ui/ScrollLayoutSpeed` | - |
| `ui.scrollLayoutSetSpeed` | Scroll Layout Set Speed | client | clientMain | internal | call | `-` | `ui/ScrollLayoutSetSpeed` | - |
| `ui.scrollInputEval` | Scroll Input Evaluate | client | clientMain | internal | override | `ui.backpack_scroll` | `ui/ScrollInputEval` | - |
| `ui.scrollGamepadActive` | Scroll Gamepad Active | client | clientMain | internal | call | `ui.backpack_scroll` | `ui/ScrollGamepadActive` | - |
| `ui.scrollParamsInit` | Scroll Params Init | client | clientMain | internal | call | `-` | `ui/ScrollParamsInit` | - |
| `ui.scrollbarParamsInit` | Scrollbar Params Init | client | clientMain | internal | call | `-` | `ui/ScrollbarParamsInit` | - |
| `ui.frameState` | UI Frame State | client | clientMain | internal | call | `-` | `ui/UiFrameState` | - |
| `ui.stateNop` | UI State Nop Ctor | client | clientMain | internal | call | `-` | `ui/UiStateNop` | - |
| `ui.stateIsNew` | UI State Is New | client | clientMain | internal | call | `-` | `ui/UiStateIsNew` | - |
| `ui.vstack` | UI Vertical Stack | client | clientMain | internal | call | `-` | `ui/UiVStack` | - |
| `ui.childFrame` | UI Child Frame | client | clientMain | internal | call | `-` | `ui/UiChildFrame` | - |
| `ui.frameEnd` | UI Frame End | client | clientMain | service | call | `-` | `ui/UiFrameEnd` | - |
| `ui.plate` | UI Plate | client | clientMain | internal | call | `ui.hud.lines` | `ui/UiPlate` | - |
| `ui.nodeAlign` | UI Node Align | client | clientMain | internal | call | `-` | `ui/UiNodeAlign` | - |
| `ui.nodeSize` | UI Node Size | client | clientMain | internal | call | `-` | `ui/UiNodeSize` | - |
| `ui.nodeMargins` | UI Node Margins | client | clientMain | internal | call | `ui.hud.lines` | `ui/UiNodeMargins` | - |
| `ui.nodeRect` | UI Node Rect | client | clientMain | internal | call | `-` | `ui/UiNodeRect` | - |
| `ui.nodeFixedHeight` | UI Node Fixed Height | client | clientMain | internal | call | `ui.backpack_scroll` | `ui/BackpackNodeFixedHeight` | - |
| `ui.nodeFixedWidth` | UI Node Fixed Width | client | clientMain | internal | call | `ui.screen_rows.FlameAltar` | `ui/screen_rows.FlameAltar.ValueWidth` | - |
| `ui.screenValueRow` | Screen Value Row Draw | client | clientMain | internal | call | `ui.screen_rows.FlameAltar` | `ui/screen_rows.FlameAltar.ValueRow` | - |
| `ui.nativeTextLine` | Native Text Line Build | client | clientMain | service | call | `-` | `ui/NativeTextLine` | body |
| `ui.nativeTextLayout` | Native Text Layout | client | clientMain | internal | call | `-` | `ui/NativeTextLayout` | - |
| `ui.nativeTextDraw` | Native Text Line Draw | client | clientMain | service | call | `-` | `ui/NativeTextDraw` | - |
| `ui.mainMenuFooter` | Main Menu Footer | client | clientMain | internal | override | `ui.menu_footer` | `ui/MainMenuFooter` | - |
| `ui.preGameGoTo` | PreGame Go To Page | client | clientMain | internal | call | `-` | `ui/PreGameGoTo` | - |
| `ui.playSound` | UI Play Sound | client | clientMain | internal | call | `ui.menu_page_sound` | `ui/UiPlaySound` | - |
| `ui.preGameCredits` | PreGame Credits Page | client | clientMain | internal | override | `ui.menu_page` | `ui/PreGameCredits` | - |
| `ui.popupWindowBegin` | Popup Window Begin | client | clientMain | internal | after | `ui.popups` | `ui/PopupWindowBegin` | - |
| `ui.itemViewerWindow` | Item Viewer Window | client | clientMain | internal | taps only | `ui.item_viewer_popup` | `ui/ItemViewerWindow` | place |
| `ui.mainMenuEntry` | Main Menu Entry | client | clientMain | service | call, before | `-` | `ui/MainMenuEntry` | - |
| `ui.systemMenuEntry` | System Menu Entry | client | clientMain | service | call, before, after | `-` | `ui/SystemMenuEntry` | - |
| `ui.craftingMenu` | Crafting Menu Draw | client | clientMain | service | before, after | `ui.crafting` | `ui/CraftingMenu` | - |
| `chat.chatLogAdd` | Chat Log Add | both | any | service | call, observe, before, after, cancel, override | `-` | `chat/ChatLogAdd` | - |
| `chat.textInputProcess` | Chat Text Input Process | client | clientMain | internal | call, before, after | `-` | `chatui/TextInputProcess` | - |
| `chat.textInputState` | Chat Text Input State | client | clientMain | internal | call | `-` | `chatui/TextInputState` | - |
| `chat.editSetText` | Chat Edit Set Text | client | clientMain | internal | call | `-` | `chatui/EditSetText` | - |
| `chat.textInputFocus` | Chat Text Input Focus | client | clientMain | internal | call | `chat.ui.padkeyboard` | `chatui/TextInputFocus` | - |
| `preview.factory` | Character Preview Factory | client | render | internal | call | `ui.character_preview_backend` | `preview/Factory` | - |
| `preview.destroy` | Character Preview Destroy | client | render | internal | call | `ui.character_preview_backend` | `preview/Destroy` | - |
| `preview.update` | Character Preview Update | client | render | internal | call, before, after | `ui.character_preview_backend` | `preview/Update` | hairGradient |
| `preview.render` | Character Preview Render | client | render | internal | call | `ui.character_preview_backend` | `preview/Render` | - |
| `preview.imageAllocate` | Render Image Allocate | client | render | internal | call | `-` | `preview/ImageAllocate` | - |
| `preview.imageRelease` | Render Image Release | client | render | internal | call | `-` | `preview/ImageRelease` | - |
| `preview.renderGraphOwner` | Render Graph Owner | client | render | internal | call | `-` | `preview/RenderGraphOwner` | - |
| `preview.imageFormat` | Renderer Image Format | client | render | internal | call | `ui.character_preview_backend` | `preview/ImageFormat` | - |
| `preview.imagePending` | Render Image Pending | client | render | internal | call | `ui.character_preview_backend` | `preview/ImagePending` | - |
| `preview.imageSize` | Render Image Size | client | render | internal | call | `ui.character_preview_backend` | `preview/ImageSize` | - |
| `preview.imageFormatOf` | Render Image Format Of | client | render | internal | call | `ui.character_preview_backend` | `preview/ImageFormatOf` | - |
| `ui.imageUpload` | UI Image Upload | client | render | internal | call | `ui.native_images` | `ui/ImageUpload` | - |
| `ui.imageRegister` | UI Image Register | client | clientMain | internal | call | `ui.native_images` | `ui/UiImageRegister` | - |
| `ui.bindImage` | UI Bind Image | client | render | internal | call | `ui.native_images` | `ui/BindImage` | - |
| `ui.imageUnregister` | UI Image Unregister | client | clientMain | internal | call | `ui.native_images` | `ui/UiImageUnregister` | - |
| `render.outlineSetGroups` | Outline Set Groups | client | clientMain | internal | call, observe | `ui.world_outline` | `outline/SetGroups` | - |
| `render.outlineSetTransparency` | Outline Set Transparency | client | clientMain | internal | call | `ui.self_invisible` | `outline/SetTransparency` | - |
| `render.outlineSetDissolve` | Outline Set Dissolve | client | clientMain | internal | call | `ui.self_invisible` | `outline/SetDissolve` | - |
| `render.outlineSetDissolveEdge` | Outline Set Dissolve Edge | client | clientMain | internal | call | `ui.self_invisible` | `outline/SetDissolveEdge` | - |
| `render.outlineInstance` | Outline Instance Lookup | client | clientMain | internal | call | `-` | `outline/Instance` | - |
| `render.outlineMarkDirty` | Outline Mark Instance Dirty | client | clientMain | internal | call | `ui.mesh_glow` | `outline/MarkDirty` | - |
| `render.createInstance` | Create Render Instance | client | clientMain | internal | call | `-` | `visuals/CreateInstance` | - |
| `render.removeInstances` | Remove Render Instances | client | clientMain | internal | call | `-` | `visuals/RemoveInstances` | - |
| `render.passDeclareUse` | Render Pass Declare Resource Use | client | render | internal | call | `ui.world_faces.depth` | `upscale/client.DeclareUse` | - |
| `render.passFlushBarriers` | Render Pass Flush Barriers | client | render | internal | call | `-` | `upscale/client.FlushBarriers` | - |
| `render.cmdChunkAlloc` | Render Command Chunk Alloc | client | render | internal | call | `-` | `upscale/client.CmdChunkAlloc` | - |
| `render.resolveHandle` | Render Resolve Image Handle | client | render | internal | call | `-` | `upscale/client.ResolveHandle` | - |
| `render.passRecord` | Render Pass Record | client | render | internal | before, after | `-` | `upscale/client.PassRecord` | - |
| `render.cmdExecute` | Render Command Execute | client | render | internal | before, cancel, override | `-` | `upscale/client.CmdExecute` | - |
| `render.fsr3Dispatch` | FSR3 Dispatch | client | render | internal | before, override | `upscale.swap` | `upscale/client.Fsr3Dispatch` | - |
| `render.fsr3Create` | FSR3 Context Create | client | render | internal | after | `upscale.swap` | `upscale/client.Fsr3Create` | - |
| `ui.entityCheckCandidate` | Entity Check Candidate | both | any | internal | call | `ui.entity_check` | `ui/EntityCheckCandidate` | offered, geometry |
| `ui.entityCheckBuffLock` | Entity Check Buff Lock | both | any | internal | call | `ui.entity_check` | `ui/EntityCheckBuffLock` | - |
| `ui.entityCheckToggleLock` | Entity Check Toggle Lock | both | any | internal | call | `ui.entity_check` | `ui/EntityCheckToggleLock` | - |
| `ui.entityCheckDaytimeLock` | Entity Check Daytime Lock | both | any | internal | call | `ui.entity_check` | `ui/EntityCheckDaytimeLock` | - |
| `ui.entityCheckPermissions` | Entity Check Permissions | both | any | internal | call | `ui.entity_check` | `ui/EntityCheckPermissions` | - |
| `items.guidToItemId` | GUID To Sequence Id | both | any | service | call | `-` | `items/GuidToItemId` | - |
| `ui.entityCheckGuidToSeq` | Entity Check GUID To Sequence | both | any | internal | call | `ui.entity_check` | `ui/EntityCheckGuidToSeq` | - |
| `ui.entityCheckSequence` | Entity Check Sequence Lookup | both | any | internal | call | `ui.entity_check` | `ui/EntityCheckSequence` | - |
| `ui.mapCanvasDraw` | Map Canvas Draw | client | clientMain | service | before, after | `-` | `ui/MapCanvasDraw` | - |
| `ui.entityScreenToggle` | Entity Screen Toggle | client | clientMain | internal | call | `-` | `ui/EntityScreenToggle` | - |
| `ui.mapViewFocus` | Map View Focus | client | clientMain | service | call | `-` | `ui/MapViewFocus` | - |
| `ui.subLayerPush` | UI Sub-Layer Push | client | clientMain | internal | call | `map.layers` | `ui/SubLayerPush` | - |
| `ui.subLayerPop` | UI Sub-Layer Pop | client | clientMain | internal | call | `map.layers` | `ui/SubLayerPop` | - |
| `ui.drawImageSubUv` | UI Draw Image Sub-UV | client | clientMain | internal | call | `map.layers` | `ui/DrawImageSubUv` | - |
| `rules.fogDiscover` | Map Fog Discover | client | jobWorker | service | call, observe, before, after, cancel | `-` | `rules/client.FogDiscover` | - |
| `ui.mapRebuildMarkers` | Map Rebuild Markers | client | clientMain | internal | before | `map.markers.refresh` | `ui/MapRebuildMarkers` | - |
| `ui.chestWindow` | Chest Window Draw | client | clientMain | internal | before, after | `ui.chest.buttons` | `ui/ChestWindow` | factoryCollectSlots, storageCollectSlots |
| `ui.chestFooter` | Chest Footer Draw | client | clientMain | internal | before, after | `ui.chest.buttons` | `ui/ChestFooter` | - |
| `ui.confirmRenderer` | Confirm Dialog Renderer | client | clientMain | service | call, before | `ui.confirm` | `ui/ConfirmRenderer` | - |
| `ui.doAllDamagePoints` | Draw All Damage Numbers | client | clientMain | service | before, after | `ui.damage_numbers` | `ui/DoAllDamagePoints` | - |
| `ui.entityNavTabs` | Entity Navigation Tabs | client | clientMain | internal | after | `ui.entity_screens.nav` | `ui/EntityNavTabs` | - |
| `ui.entityNavPush` | Entity Navigation Push Tab | client | clientMain | internal | call | `ui.entity_screens.nav` | `ui/EntityNavPush` | - |
| `ui.entityScreenSetter` | Entity Screen Setter | client | clientMain | internal | call | `ui.entity_screens` | `ui/EntityScreenSetter` | - |
| `ui.xpLineUpdate` | XP Line Update | client | clientMain | internal | call | `-` | `ui/XpLineUpdate` | - |
| `ui.xpLineDraw` | XP Line Draw | client | clientMain | internal | call | `ui.hud.lines` | `ui/XpLineDraw` | - |
| `ui.centerMessagePush` | Center Banner Message Push | client | clientMain | service | call | `ui.hud.banner` | `ui/CenterMessagePush` | - |
| `ui.slotAppearance` | Slot Appearance Options | client | clientMain | internal | before | `ui.slots.tint` | `ui/SlotAppearance` | - |
| `ui.itemDetail` | Item Detail Tooltip Draw | client | clientMain | service | before, after | `-` | `ui/ItemDetail` | headerModel, statsModel, statsBlockCall, afterStats, contentEnd, linesAppend |
| `ui.statValueDraw` | Item Tooltip Stat Value Draw | client | clientMain | internal | before, after | `-` | `ui/StatValueDraw` | - |
| `ui.detailPower` | Item Power Formula | client | any | internal | after | `ui.tooltip.values` | `ui/DetailPower` | - |
| `ui.detailArmorAdd` | Item Armour Add | client | any | internal | before, after | `ui.tooltip.values` | `ui/DetailArmorAdd` | - |
| `ui.detailPerkRows` | Item Detail Perk Rows | client | clientMain | internal | taps only | `ui.tooltip.perks` | `ui/DetailPerkRows` | perkIds |
| `ui.detailPerkShares` | Item Detail Perk Shares | client | any | internal | taps only | `ui.tooltip.perks` | `ui/DetailPerkShares` | perkIds |
| `ui.itemSlot` | Inventory Item Slot Draw | client | clientMain | service | before, after | `-` | `ui/ItemSlot` | geometry, barDraw |
| `ui.playerUiUpdate` | Player UI Update | client | clientMain | service | before, after | `-` | `ui/PlayerUiUpdate` | entityScreenMerge, playCapture, backpackLocalModelFill, heldItemCapture, playerNearDistance, playerNearDistanceExtra |
| `ui.gemForgeGrid` | Gem Forge Grid Draw | client | clientMain | internal | before, after | `-` | `ui/GemForgeGrid` | - |
| `items.inventoryTxCtor` | Inventory Transaction Constructor | both | jobWorker | internal | call, observe, before, after, cancel, override | `-` | `items/InventoryTxCtor` | - |
| `items.inventoryTxInit` | Inventory Transaction Init | both | jobWorker | internal | call, observe, before, after, cancel | `-` | `items/InventoryTxInit` | - |
| `items.inventoryAddItems` | Inventory Add Items | both | jobWorker | service | call, observe, before, after, cancel, override | `-` | `items/InventoryAddItems` | - |
| `items.inventoryRemoveItems` | Inventory Remove Items | both | jobWorker | service | call, observe, before, after, cancel, override | `-` | `items/InventoryRemoveItems` | - |
| `items.inventoryCommit` | Inventory Transaction Commit | both | jobWorker | service | call, observe, before, after, cancel, override | `-` | `items/InventoryCommit` | - |
| `items.inventoryRollback` | Inventory Transaction Rollback | both | jobWorker | internal | call, observe, before, after, cancel | `-` | `items/InventoryRollback` | - |
| `items.inventoryFreeArrays` | Inventory Transaction Free Arrays | both | jobWorker | internal | call, observe, before, after, cancel | `-` | `items/InventoryFreeArrays` | - |
| `items.inventoryPageFetch` | Inventory Page Fetch | both | any | internal | observe, after | `-` | `items/InventoryPageFetch` | - |
| `world.readOther` | ECS Read Other Component | both | jobWorker | service | call, observe, before, after, cancel, override | `-` | `world/ReadOther` | - |
| `items.writeOther` | ECS Write Other Component | both | jobWorker | service | call | `-` | `items/WriteOther` | - |
| `items.jobStorage` | ECS Job Storage | both | any | service | call | `-` | `items/JobStorage` | - |
| `items.jobTracker` | ECS Job Tracker | both | jobWorker | internal | call | `-` | `items/JobTracker` | - |
| `items.jobWriteFlag` | ECS Job Write Flag | both | jobWorker | internal | call | `-` | `items/JobWriteFlag` | - |
| `content.itemRegistryFind` | Item Registry Find | both | any | service | call, observe, before, after, override | `-` | `content/ItemRegistryFind` | - |
| `items.componentMapFind` | ECS Component Map Find | both | any | internal | call | `-` | `items/ComponentMapFind` | - |
| `world.registerProgram` | ECS Register Program | both | any | service | call, observe, before, after, cancel | `-` | `world/RegisterProgram` | - |
| `world.registerAllPrograms` | ECS Register All Programs | both | any | service | observe, before, after, cancel | `-` | `world/RegisterAllPrograms` | - |
| `world.iterBegin` | ECS Program Iterator Begin | both | jobWorker | service | call, observe, before, after, cancel, override | `-` | `world/IterBegin` | - |
| `items.attrFind` | Attribute Find | both | any | advanced | call, observe, before, after | `-` | `items/AttrFind` | - |
| `items.attrChanged` | Attribute Changed Float | both | any | service | call | `-` | `items/AttrChanged` | - |
| `items.attrChangedU32` | Attribute Changed U32 | both | any | service | call | `items.gear` | `items/AttrChangedU32` | - |
| `items.recipeApply` | Recipe Apply | both | any | service | call, observe, before, after | `-` | `items/RecipeApply` | - |
| `items.slotTransfer` | Inventory Slot Transfer | both | jobWorker | service | call, override | `items.move` | `items/SlotTransfer` | - |
| `items.slotTransferAmount` | Inventory Slot Transfer Amount | both | jobWorker | service | call, override | `items.move` | `items/SlotTransferAmount` | - |
| `items.inventoryDestroyStack` | Inventory Destroy Stack | both | jobWorker | internal | observe, before | `items.contents` | `items/InventoryDestroyStack` | - |
| `items.quickStack` | Inventory Quick Stack | both | jobWorker | service | call, before, after, cancel, override | `-` | `items/QuickStack` | - |
| `items.moveAll` | Inventory Move All | both | jobWorker | service | call, before, after, cancel, override | `-` | `items/MoveAll` | - |
| `items.unequipItem` | Unequip Item | both | jobWorker | service | call | `-` | `items/UnequipItem` | - |
| `items.selectEquipment` | Select Equipment | both | jobWorker | internal | call | `-` | `items/SelectEquipment` | - |
| `items.equipLocationKind` | Equip Location Kind | both | any | internal | call | `items.give_equip.instance_ammo` | `items/EquipLocationKind` | - |
| `items.equippedInstance` | Equipped Item Instance | both | jobWorker | internal | after | `items.storage.ammo_lookup` | `items/EquippedInstance` | - |
| `items.setString` | Custom Player String Set | both | serverTick | internal | call | `-` | `items/SetString` | - |
| `items.addComponent` | ECS Add Component | both | serverTick | internal | call | `items.rename` | `items/AddComponent` | - |
| `items.writeComponentTick` | ECS Write Component Tick | both | serverTick | internal | call | `-` | `items/WriteComponentTick` | - |
| `items.itemPower` | Compute Used Item Power | both | jobWorker | service | after | `items.gear.power` | `items/ItemPower` | - |
| `items.wearItem` | Wear Item | both | jobWorker | service | call, before, after | `items.tool_wear_debit` | `items/WearItem` | - |
| `items.wearDelta` | Wear Delta | both | jobWorker | service | call, observe, before, after | `items.tool_wear_debit` | `items/WearDelta` | - |
| `items.enableDurability` | Enable Durability Setting | both | any | internal | call | `items.tool_wear_debit` | `items/EnableDurability` | - |
| `items.recordFromStack` | Record From Stack | both | serverTick | internal | call, observe, after | `items.storage` | `items/RecordFromStack` | - |
| `items.recordWrite` | Record Write | both | serverTick | internal | call | `items.storage` | `items/RecordWrite` | - |
| `items.recordRead` | Record Read | both | serverTick | internal | call | `items.storage` | `items/RecordRead` | - |
| `items.pideFromRecord` | PIDE From Record | both | serverTick | internal | call, observe, after | `items.storage` | `items/PideFromRecord` | - |
| `items.createEntity` | World Create Entity Wrapper | both | serverTick | internal | call | `items.storage` | `items/CreateEntity` | - |
| `characters.capture` | Character Save Capture | both | serverTick | internal | observe, before, after | `items.storage` | `characters/Capture` | - |
| `characters.read` | Character Save Read | both | serverTick | internal | observe, after | `items.storage` | `characters/Read` | - |
| `characters.joinApply` | Character Join Apply | both | serverTick | internal | observe, before, after | `items.storage` | `characters/JoinApply` | - |
| `characters.decodeEntity` | Character Entity Decode | server | serverTick | internal | call | `characters.server` | `characters/DecodeEntity` | - |
| `saves.capturesDone` | Save Captures Done | both | serverTick | internal | observe, after | `items.storage` | `saves/CapturesDone` | - |
| `stations.baseAtPosition` | Base At Position | both | any | service | call | `-` | `stations/BaseAtPosition` | - |
| `stations.autoTransferRecipe` | Station Auto Transfer Recipe | both | jobWorker | service | call | `-` | `stations/AutoTransferRecipe` | - |
| `stations.autoTransferItem` | Station Auto Transfer Item | both | jobWorker | service | call | `stations.fill_items` | `stations/AutoTransferItem` | - |
| `stations.resolveRecipeInputs` | Resolve Recipe Inputs | both | any | service | call | `-` | `stations/ResolveRecipeInputs` | - |
| `stations.factoryInfoInvalidate` | Factory Info Invalidate | both | jobWorker | internal | call | `-` | `stations/FactoryInfoInvalidate` | - |
| `stations.factorySpeed` | Factory Craft Speed Multiplier | both | any | service | call | `-` | `stations/FactorySpeed` | - |
| `stations.baseStockForPlayer` | Base Stock For Player | both | jobWorker | internal | call | `-` | `stations/BaseStockForPlayer` | - |
| `stations.rebuildBaseStock` | Rebuild Base Crafting Stock | both | any | internal | after | `stations.stock_overlay` | `stations/RebuildBaseStock` | - |
| `stations.addToBaseStock` | Add Container To Base Stock | both | any | internal | call | `stations.stock_overlay` | `stations/AddToBaseStock` | - |
| `stations.clientUiActionStatus` | Client Station UI Action Status | client | clientMain | service | after, override | `stations.fill_ui` | `stations/client.UiActionStatus` | - |
| `stations.clientUiAvailableCount` | Client UI Available Item Count | client | clientMain | service | after, override | `-` | `stations/client.UiAvailableCount` | - |
| `stations.clientUiFixedSlotsCount` | Client UI Fixed Slots Count | client | clientMain | internal | call | `-` | `stations/client.UiFixedSlotsCount` | - |
| `gems.gemAction` | Shroud Forge Gem Action | both | jobWorker | service | call, observe, before, after, cancel | `-` | `gems/GemAction` | paySlot, payUnslot, payUpgrade, recycleGive, unslotMoveCall |
| `gems.readTemplate` | Read Shroud Forge Template | both | jobWorker | internal | call | `gems.craft` | `gems/ReadTemplate` | - |
| `gems.gemSlotCost` | Gem Slot Cost | both | any | service | call | `gems.craft` | `gems/GemSlotCost` | - |
| `gems.gemUnslotCost` | Gem Unslot Cost | both | any | service | call | `gems.craft` | `gems/GemUnslotCost` | - |
| `gems.gemUpgradeCost` | Gem Upgrade Cost | both | any | service | call | `gems.craft` | `gems/GemUpgradeCost` | - |
| `gems.gemRecycleYield` | Gem Recycle Yield | both | any | service | call | `gems.craft` | `gems/GemRecycleYield` | - |
| `gems.materialMultiplier` | Gem Material Multiplier | both | any | service | call | `gems.craft` | `gems/MaterialMultiplier` | - |
| `gems.unslotMove` | Gem Unslot Move | both | jobWorker | internal | call | `-` | `gems/UnslotMove` | - |
| `gems.payMaterial` | Pay Single Material | both | any | service | call, observe, before, after | `-` | `gems/PayMaterial` | - |
| `gems.payLines` | Shroud Forge Payment Helper | both | jobWorker | internal | observe, before, after | `-` | `gems/PayLines` | - |
| `dyes.tintAction` | Dye Tint Action | both | jobWorker | service | before, cancel, override | `crafting.dye_sources` | `dyes/TintAction` | - |
| `world.currentEntityId` | Dye Program Entity | both | jobWorker | service | call | `-` | `world/CurrentEntityId` | - |
| `dyes.clientPaletteGrid` | Client Dye Palette Grid Draw | client | clientMain | service | before, after | `crafting.dye_ui` | `dyes/client.PaletteGrid` | rowCount, detailCount |
| `dyes.clientPaletteBuild` | Client Dye Palette List Build | client | clientMain | internal | call | `crafting.dye_ui` | `dyes/client.PaletteBuild` | - |
| `build.clientMaterialRowAdd` | Client Build Material Row Add | client | clientMain | internal | call | `crafting.build_ui` | `build/client.MaterialRowAdd` | - |
| `respec.freeSkills` | Free Skills Setting | both | any | service | call | `-` | `respec/FreeSkills` | - |
| `content.recipeFind` | Recipe Registry Find | both | any | service | call | `-` | `content/RecipeFind` | - |
| `gameplay.programTime` | ECS Program Time | both | jobWorker | service | call | `-` | `gameplay/ProgramTime` | - |
| `gameplay.deliverEvents` | Gameplay Deliver Events | both | serverTick | service | observe, before, after, cancel, override | `-` | `gameplay/DeliverEvents` | - |
| `rules.applyMaterials` | Build Apply Materials | both | jobWorker | service | observe, before, after, cancel | `-` | `rules/ApplyMaterials` | - |
| `rules.recipePayAlt` | Recipe Pay Alternate | both | any | service | observe, before, after, cancel, override | `-` | `rules/RecipePayAlt` | - |
| `spawn.destroyEntity` | ECS Destroy Entity | both | any | service | call, observe, before, after, cancel, override | `-` | `spawn/DestroyEntity` | - |
| `combat.attrAdd` | Add Attribute Value | both | any | service | call, observe, before, after, cancel | `-` | `combat/AttrAdd` | - |
| `combat.allocPendingHit` | Allocate Pending Hit | both | jobWorker | internal | call, observe, before, after, cancel, override | `-` | `combat/AllocPendingHit` | - |
| `combat.alreadyHit` | Impact Already Hit Target | both | jobWorker | internal | call, observe, before, after | `combat.hits` | `combat/AlreadyHit` | - |
| `combat.applyHit` | Apply Hit To Entity | both | jobWorker | service | observe, before, after, cancel | `combat.hits` | `combat/ApplyHit` | - |
| `combat.hitConclusion` | Impact Hit Conclusion | both | jobWorker | service | observe, before, after | `combat.hits` | `combat/HitConclusion` | - |
| `combat.actorStateTest` | Test Actor State Flag | both | any | service | call, observe, before, after | `-` | `combat/ActorStateTest` | - |
| `combat.slotToWorld` | Animation Slot To World Transform | both | any | internal | call | `combat.melee_sampling` | `speed/SlotToWorld` | - |
| `combat.castShape` | Collider System Cast Shape | both | jobWorker | internal | call, observe, before, after | `combat.melee_sampling` | `speed/CastShape` | - |
| `combat.collisionBackend` | Is Jolt Collision Backend | both | any | internal | call | `combat.melee_sampling` | `speed/CollisionBackend` | - |
| `combat.graphEval` | Animation Graph Evaluator | both | jobWorker | internal | taps only | `combat.action_speed` | `speed/GraphEval` | entry, poseReady |
| `combat.pvpFactionOf` | Impact Native Faction Lookup | both | jobWorker | internal | call | `-` | `combat/pvp.FactionOf` | - |
| `combat.isEnemyFaction` | Is Enemy Faction | both | any | service | call, observe, before, after, override | `combat.pvp` | `combat/pvp.IsEnemyFaction` | - |
| `combat.isFriendFaction` | Is Friend Faction | both | any | service | call, observe, before, after, override | `combat.pvp` | `combat/pvp.IsFriendFaction` | - |
| `combat.pvpListCount` | Impact Target List Count | both | jobWorker | internal | call | `-` | `combat/pvp.ListCount` | - |
| `combat.pvpListElement` | Impact Target List Element | both | jobWorker | internal | call | `-` | `combat/pvp.ListElement` | - |
| `combat.pvpListRemove` | Impact Target List Remove | both | jobWorker | internal | call | `-` | `combat/pvp.ListRemove` | - |
| `limits.altarLimit` | Altar Limit For Flame Level | both | any | service | call, observe, before, after, override | `-` | `limits/AltarLimit` | - |
| `rules.inventoryPay` | Inventory Payment | both | jobWorker | service | observe, before, after, cancel, override | `-` | `rules/InventoryPay` | - |
| `rules.terrainDamage` | Compute Terrain Damage | both | jobWorker | service | call, observe, before, after, override | `-` | `rules/TerrainDamage` | - |
| `rules.glideStep` | Glider Locomotion Step | both | jobWorker | service | observe, before, after | `rules.glide` | `rules/GlideStep` | - |
| `rules.flightMover` | Character Flight Mover | both | jobWorker | service | observe, before, after | `rules.flight` | `rules/FlightMover` | - |
| `rules.resolveActorCollider` | Resolve Actor Collider Step | both | jobWorker | internal | observe, before, after | `-` | `rules/ResolveActorCollider` | - |
| `rules.quatRotate` | Quaternion Rotate Vector | both | any | advanced | call | `-` | `rules/QuatRotate` | - |
| `rules.stepDelta` | Program Step Delta Nanoseconds | both | jobWorker | internal | call | `-` | `rules/StepDelta` | - |
| `decisions.pickupInRange` | Walk-Over Pickup Helper | both | jobWorker | service | taps only | `events.pickup` | `events/PickupInRange` | entry |
| `decisions.buildBlockLoop` | Block Placement Event Loop | both | jobWorker | service | taps only | `events.build.pieces` | `events/BuildBlockHead` | head |
| `decisions.buildPropLoop` | Prop Placement Event Loop | both | jobWorker | service | taps only | `events.build.pieces` | `events/BuildPropHead` | head |
| `decisions.buildCursorTransform` | Build Cursor Transform | both | jobWorker | service | call | `events.build.pieces` | `events/BuildCursorTransform` | - |
| `gameplay.terraformImpact` | Terraform Impact Native | both | jobWorker | service | observe, before, after, cancel, override | `-` | `gameplay/TerraformImpact` | - |
| `core.simStep` | Simulation Step | both | any | service | observe, before, after | `-` | `SimStep` | - |
| `spawn.spawnWrapper` | Spawn Entity Wrapper | both | any | service | call, observe, before, after, cancel, override | `-` | `SpawnWrapper` | - |
| `world.observerList` | Build Observer List | both | any | internal | observe, before, after | `world.keep_area.relevance` | `world/ObserverList` | - |
| `world.relevanceScalar` | Evaluate Entity Relevance (Scalar) | both | jobWorker | internal | observe, before, after | `world.relevance_range` | `world/RelevanceScalar` | - |
| `world.relevanceAvx2` | Evaluate Entity Relevance (AVX2) | both | jobWorker | internal | observe, before, after | `world.relevance_range` | `world/RelevanceAvx2` | - |
| `world.despawnGather` | Gather Despawn Player Positions | both | jobWorker | internal | observe, before, after | `world.keep_area.creatures` | `world/DespawnGather` | - |
| `world.sceneCellUnload` | Unload Scene Cell | both | any | internal | observe, before, cancel, override | `world.keep_area.cells` | `world/SceneCellUnload` | - |
| `world.iterNext` | ECS Iterator Next | both | jobWorker | service | call, observe, before, after, cancel, override | `-` | `world/IterNext` | - |
| `world.queuePush` | Command Buffer Queue Push | both | jobWorker | service | call, observe, before, after, cancel, override | `-` | `world/QueuePush` | - |
| `world.markWritten` | Mark Component Written | both | jobWorker | service | call, observe, before, after, cancel | `-` | `world/MarkWritten` | - |
| `items.commandCreateEntity` | Command Create Entity | both | jobWorker | internal | call, observe, after | `-` | `items/CommandCreateEntity` | - |
| `items.cmdDestroyEntity` | Command Destroy Entity | both | jobWorker | internal | call | `visuals.equipment` | `items/CmdDestroyEntity` | - |
| `gameplay.emitEvent` | Emit ECS Game Event | both | jobWorker | service | call | `-` | `gameplay/EmitEvent` | - |
| `gameplay.jobProgramId` | Get Job Program ID | both | jobWorker | service | call | `-` | `gameplay/JobProgramId` | - |
| `gameplay.jobEventBuffer` | Get Job Event Buffer | both | jobWorker | service | call | `-` | `gameplay/JobEventBuffer` | - |
| `types.programRunner` | ECS Program Slice Runner | both | jobWorker | service | observe, before, after, cancel | `-` | `types/ProgramRunner` | - |
| `abilities.spawnFromImpact` | Spawn Entity From Impact VM | both | jobWorker | internal | observe, before, after | `spawn.owner` | `abilities/SpawnFromImpact` | - |
| `tools.terrainConfigLookup` | Lookup Terrain Material Config | both | any | service | call, observe, before, after, cancel, override | `-` | `tools/TerrainConfigLookup` | - |
| `creatures.handleCondition` | Enemy01 Handle FSM Condition | both | jobWorker | service | taps only | `creatures.ai` | `creatures/HandleCondition` | entry |
| `creatures.setState` | Enemy01 Set FSM State | both | jobWorker | service | taps only | `creatures.ai` | `creatures/SetState` | entry |
| `creatures.behaviorUpdate` | Enemy01 Behavior Update | both | jobWorker | internal | taps only | `-` | `creatures/BehaviorUpdate` | entry |
| `creatures.entityMapFind` | Entity Hash Map Find | both | serverTick | internal | call | `creatures.slots` | `creatures/EntityMapFind` | - |
| `creatures.arsenalFind` | Find Enemy Arsenal By GUID | both | serverTick | internal | call | `-` | `creatures/ArsenalFind` | - |
| `creatures.exportJoints` | Animation Pose Export Joints | both | jobWorker | internal | call, after | `creatures.hit_shapes` | `anim/ExportJoints` | - |
| `content.typeByHash` | Reflection Type By Hash | both | any | service | call | `-` | `content/TypeByHash` | - |
| `creatures.constraintEval` | Evaluate Arsenal Rule Constraint | both | jobWorker | internal | observe, before, cancel, override | `creatures.rules` | `creatures/ConstraintEval` | - |
| `creatures.actionExec` | Execute Arsenal Rule Action | both | jobWorker | internal | observe, before, cancel, override | `creatures.rules` | `creatures/ActionExec` | - |
| `creatures.selectAttack` | Select Creature Attack | both | jobWorker | internal | call, observe, before, after, cancel, override | `creatures.attacks` | `creatures/SelectAttack` | - |
| `creatures.attackAvailable` | Check Creature Attack Available | both | jobWorker | internal | observe, before, after, cancel, override | `creatures.attacks` | `creatures/AttackAvailable` | - |
| `creatures.findAttackBySequence` | Find Attack By Sequence | both | jobWorker | internal | observe, after | `creatures.attacks` | `creatures/FindAttackBySequence` | - |
| `creatures.setCurrentAttack` | Set Creature Current Attack | both | jobWorker | service | taps only | `creatures.attacks` | `creatures/SetCurrentAttack` | entry |
| `creatures.beginAttack` | Begin Creature Attack | both | jobWorker | internal | call | `creatures.attacks` | `creatures/BeginAttack` | - |
| `creatures.currentTarget` | Get Creature Current Target | both | jobWorker | internal | call | `creatures.attacks` | `creatures/CurrentTarget` | - |
| `spawn.actorSpawnEntity` | Actor Sequence Spawn Entity | both | jobWorker | internal | observe, before, after, cancel | `spawn.owner` | `spawn/ActorSpawnEntity` | - |
| `queries.resetBoundsSet` | Set Playable Reset Bounds | both | any | internal | observe, after | `queries.playable_bounds` | `queries/ResetBoundsSet` | - |
| `queries.fogSample` | Sample Shroud Fog | both | serverTick | service | call | `queries.shroud` | `queries/FogSample` | - |
| `queries.pathQueryDefaults` | Initialize Path Query Defaults | both | jobWorker | service | call | `queries.path` | `queries/PathQueryDefaults` | - |
| `queries.createPathQuery` | Create Path Query | both | jobWorker | service | call | `queries.path` | `queries/CreatePathQuery` | - |
| `queries.getPathQueryResult` | Get Path Query Result | both | jobWorker | service | call | `queries.path` | `queries/GetPathQueryResult` | - |
| `queries.destroyPathQuery` | Destroy Path Query | both | jobWorker | service | call | `queries.path` | `queries/DestroyPathQuery` | - |
| `queries.voxelRay` | Cast Voxel Ray | both | serverTick | service | call | `-` | `queries/VoxelRay` | - |
| `queries.waterServerUpdate` | Water Simulation Server Update | both | serverTick | internal | observe, before, after | `-` | `queries/WaterServerUpdate` | - |
| `queries.waterInside` | Is Position Inside Water | both | serverTick | service | call | `queries.water` | `queries/WaterInside` | - |
| `queries.waterInArea` | Is Position In Water Area | both | serverTick | service | call | `queries.water_write` | `queries/WaterInArea` | - |
| `queries.waterAdd` | Add Water At Position | both | serverTick | service | call | `queries.water_write` | `queries/WaterAdd` | - |
| `queries.waterRemove` | Remove Water At Position | both | serverTick | service | call | `queries.water_write` | `queries/WaterRemove` | - |
| `queries.waterClearBox` | Clear Water In Box | both | serverTick | service | call | `queries.water_write` | `queries/WaterClearBox` | - |
| `build.buildingConfigFind` | Lookup Building Material Config | both | serverTick | service | call | `build.block_metadata` | `build/BuildingConfigFind` | - |
| `build.baseColumnAcquire` | Acquire Baked Voxel Column | both | serverTick | internal | call | `build.block_provenance` | `build/BaseColumnAcquire` | - |
| `build.baseColumnSeekBrick` | Seek Baked Voxel Column Brick | both | serverTick | internal | call | `build.block_provenance` | `build/BaseColumnSeekBrick` | - |
| `build.baseBrickDecode` | Decode Baked Voxel Brick | both | serverTick | internal | call | `build.block_provenance` | `build/BaseBrickDecode` | - |
| `build.baseColumnRelease` | Release Baked Voxel Column | both | serverTick | internal | call | `build.block_provenance` | `build/BaseColumnRelease` | - |
| `build.voxelDamageGet` | Get Building Voxel Damage | both | serverTick | service | call | `build.block_damage` | `build/VoxelDamageGet` | - |
| `build.voxelDamageAdd` | Add Building Voxel Damage | both | serverTick | service | call | `build.block_damage` | `build/VoxelDamageAdd` | - |
| `build.voxelGridRead` | Read Voxel Grid Box | both | serverTick | service | call | `build.read` | `build/VoxelGridRead` | - |
| `build.voxelGridReady` | Check Voxel Tile Ready | both | serverTick | service | call | `build.read` | `build/VoxelGridReady` | - |
| `build.voxelWrite` | Write Voxel Cells | both | serverTick | service | call | `-` | `build/VoxelWrite` | - |
| `build.noBuildZoneQuery` | Query No-Build Zones | both | serverTick | service | call | `build.placement` | `build/NoBuildZoneQuery` | - |
| `build.playableAreaContains` | Playable Area Contains Position | both | serverTick | service | call | `build.placement` | `build/PlayableAreaContains` | - |
| `build.saveRegions` | Build Save Regions List | both | any | internal | observe, before, after | `build.persist` | `build/SaveRegions` | - |
| `build.waterSaveRecord` | Save Water Region Record | both | any | internal | observe, before | `build.persist` | `build/WaterSaveRecord` | - |
| `core.registerSingleton` | Register Singleton | both | any | service | observe, before, after, cancel, override | `-` | `RegisterSingleton` | - |
| `core.waitWorldJobs` | Wait World Jobs | both | serverTick | service | call, observe, before, after, cancel | `-` | `WaitWorldJobs` | - |
| `content.defaultInventoryAcquire` | Default Inventory Acquire | both | jobWorker | service | observe, before, after | `content.drops` | `content/DefaultInventoryAcquire` | - |
| `content.itemRegistryUpdate` | Item Registry Update | both | any | service | observe, before, after | `-` | `content/ItemRegistryUpdate` | - |
| `content.lootItems` | Loot Items | both | jobWorker | service | call, observe, before, after, override | `content.loot_new` | `content/LootItems` | - |
| `content.locaLookup` | Loca Lookup | client | clientMain | service | call, observe, before, after, cancel, override | `-` | `content/LocaLookup` | - |
| `content.locaRecord` | Loca Record | client | clientMain | service | observe, before, after, cancel, override | `content.loca` | `content/LocaRecord` | - |
| `content.locaSlotFind` | Loca Slot Find | client | clientMain | service | call | `content.loca_tables` | `content/LocaSlotFind` | - |
| `content.uiTextureGet` | UI Texture Get | client | clientMain | service | observe, before, after, cancel, override | `content.ui_texture` | `content/UiTextureGet` | - |
| `content.recipeAll` | Recipe All | client | clientMain | service | observe, before, after, override | `content.recipe_ui` | `content/RecipeAll` | - |
| `content.workshopAll` | Workshop All | client | any | internal | after | `content.workshop_list` | `content/WorkshopAll` | - |
| `content.craftMenuCategories` | Craft Menu Categories | client | clientMain | service | observe, before, after | `content.recipe_menu` | `content/CraftMenuCategories` | - |
| `content.itemShown` | Item Shown Identity | client | clientMain | service | observe, before, after, cancel, override | `content.shown_self` | `content/ItemShown` | - |
| `gamedata.registerTemplateInfo` | Register Template Info | both | any | service | call | `gamedata.template_clones` | `gamedata/RegisterTemplateInfo` | - |
| `gamedata.getBuffType` | Get Buff Type | both | any | service | call | `-` | `gamedata/GetBuffType` | - |
| `gamedata.perkMapCreate` | Perk Map Create | both | any | internal | call | `gamedata.perk_map_layout` | `gamedata/PerkMapCreate` | - |
| `gamedata.perkMapDestroy` | Perk Map Destroy | both | any | internal | call | `gamedata.perk_map_free` | `gamedata/PerkMapDestroy` | - |
| `limits.giftRange` | Gift Range Squared | both | any | internal | call, observe, before, after, cancel, override | `-` | `limits/GiftRange` | - |
| `assets.resourceInit` | Resource Service Init | both | any | service | observe, before, after | `-` | `assets/ResourceInit` | - |
| `assets.resourceByKey` | Resource By Key | both | any | service | call, observe, before, after, cancel, override | `assets.resources` | `assets/ResourceByKey` | - |
| `assets.resourceData` | Resource Data | both | any | service | call, observe, before, after, cancel, override | `assets.resources` | `assets/ResourceData` | - |
| `assets.resourceKeyOf` | Resource Key Of | both | any | service | call, observe, before, after, cancel, override | `assets.resources` | `assets/ResourceKeyOf` | - |
| `assets.resourcesByType` | Resources By Type | both | any | service | call, observe, before, after, cancel, override | `assets.resources` | `assets/ResourcesByType` | - |
| `assets.kfcContentMap` | KFC Content Map | both | any | internal | call, observe, before, after, cancel, override | `assets.content` | `assets/KfcContentMap` | - |
| `assets.asyncIoCreate` | Async IO Create | both | any | service | call, observe, before, after, override | `assets.content` | `assets/AsyncIoCreate` | - |
| `assets.uiTexturePopulate` | UI Texture Populate | client | clientMain | service | observe, before, after | `assets.ui_icons` | `assets/UiTexturePopulate` | - |
| `net.sessionRead` | Session Read | both | any | service | call | `-` | `net/SessionRead` | - |
| `net.sessionFree` | Session Free | both | any | service | call | `-` | `net/SessionFree` | - |
| `net.sessionAlloc` | Session Alloc | both | any | service | call, observe, before, after | `-` | `net/SessionAlloc` | - |
| `net.sessionCommit` | Session Commit | both | any | service | call, observe, before, after, cancel | `-` | `net/SessionCommit` | - |
| `net.sessionAbort` | Session Abort | both | any | service | call | `-` | `net/SessionAbort` | - |
| `net.sendLoginResult` | Send Login Result | both | serverTick | service | call | `-` | `net/SendLoginResult` | - |
| `net.sessionKickMachine` | Session Kick Machine | server | serverTick | service | call | `net.disconnect` | `net/SessionKickMachine` | - |
| `net.machineLogin` | Machine Login | both | serverTick | service | call, observe, before, after, cancel | `-` | `net/MachineLogin` | - |
| `net.replicationEnqueue` | Replication Enqueue | both | jobWorker | service | call, observe, before, after, cancel | `net.withhold` | `net/ReplicationEnqueue` | - |
| `net.serverReceive` | Server Receive | both | serverTick | service | observe, before, after, cancel, override | `-` | `net/ServerReceive` | syncReturn, machineRead, machineDispatch, playerDispatch |
| `net.clientReceive` | Client Receive | client | clientMain | service | observe, before, after | `-` | `net/ClientReceive` | machineRead, machineDispatch, playerDispatch |
| `net.clientGameplayReady` | Client Gameplay Ready | client | clientMain | service | taps only | `net.client_ready` | `net/ClientGameplayReady` | entry |
| `net.createEntityReader` | Create Entity Reader | both | any | service | call | `-` | `net/CreateEntityReader` | templateCall, templateMiss |
| `net.relevanceStep` | Relevance Step | server | jobWorker | internal | call, observe, before, after | `-` | `net/RelevanceStep` | - |
| `repl.sendStep` | Replication Send Step | both | serverTick | service | observe, before, after | `-` | `repl/SendStep` | - |
| `repl.sendCallback` | Replication Send Callback | both | jobWorker | service | observe, before, after, cancel | `-` | `repl/SendCallback` | - |
| `repl.entityWriter` | Replication Entity Writer | both | jobWorker | service | observe, before, after | `-` | `repl/EntityWriter` | - |
| `repl.deltaWriter` | Replication Delta Writer | both | jobWorker | service | observe, before, after | `-` | `repl/DeltaWriter` | - |
| `repl.stateIndex` | Replication State Index | both | any | service | call | `-` | `repl/StateIndex` | - |
| `repl.ackReceive` | Replication Ack Receive | both | serverTick | service | call, observe, before, after | `-` | `repl/AckReceive` | - |
| `repl.ecsReset` | Replication ECS Reset | both | serverTick | service | observe, before, after | `-` | `repl/EcsReset` | - |
| `repl.clientStore` | Replication Client Store | client | clientMain | service | observe, before, after | `repl.client` | `repl/ClientStore` | - |
| `repl.decode` | Replication Decode | both | any | service | call, observe, before, after | `-` | `repl/Decode` | - |
| `repl.snapshot` | Replication Snapshot | both | jobWorker | service | observe, before, after, override | `repl.filter` | `repl/Snapshot` | - |
| `repl.schemaEncode` | Replication Schema Encode | both | any | service | call | `repl.schema` | `repl/SchemaEncode` | - |
| `repl.schemaDecode` | Replication Schema Decode | both | any | service | call | `repl.schema` | `repl/SchemaDecode` | - |
| `repl.prepare` | Replication Prepare | server | serverTick | internal | observe, before, after | `repl.loopback` | `repl/Prepare` | - |
| `repl.resetMachine` | Replication Reset Machine | server | serverTick | internal | call, observe, before, after, cancel | `repl.loopback` | `repl/ResetMachine` | - |
| `repl.relevanceDriver` | Replication Relevance Driver | server | serverTick | internal | observe, before, after | `repl.loopback` | `repl/RelevanceDriver` | - |
| `repl.ackProcess` | Replication Ack Process | server | serverTick | internal | call | `repl.loopback` | `repl/AckProcess` | - |
| `repl.recordSent` | Replication Record Sent | server | jobWorker | internal | call | `repl.loopback` | `repl/RecordSent` | - |
| `repl.templateState` | Replication Template State | server | serverTick | internal | call | `repl.loopback` | `repl/TemplateState` | - |
| `saves.requestServerSave` | Request Server Save | both | serverTick | service | call, observe, before, after, cancel, override | `-` | `saves/RequestServerSave` | - |
| `saves.save2WriteWorld` | Save2 Write World | both | any | service | observe, before, after, cancel, override | `-` | `saves/Save2WriteWorld` | - |
| `saves.loadSavegameStep` | Load Savegame Step | both | serverTick | service | observe, before, after, cancel, override | `-` | `saves/LoadSavegameStep` | - |
| `labbot.sessionPublish` | Labbot Session Publish | server | any | internal | observe, before, after | `labbot.session` | `labbot/SessionPublish` | - |
| `labbot.addPlayer` | Labbot Add Player | server | serverTick | internal | call | `labbot.join` | `labbot/AddPlayer` | - |
| `labbot.save2Receive` | Labbot Save2 Receive | server | serverTick | internal | call | `labbot.join` | `labbot/Save2Receive` | - |
| `labbot.arrayReserve` | Labbot Array Reserve | server | any | internal | call | `labbot.session` | `labbot/ArrayReserve` | - |
| `abilities.registerNative` | Abilities: Register Native | both | any | service | call, observe, before, after, cancel, override | `abilities.natives` | `abilities/RegisterNative` | - |
| `abilities.getProgram` | Abilities: Get Program | both | any | service | call | `-` | `abilities/GetProgram` | - |
| `abilities.createInstance` | Abilities: Create Instance | both | any | service | call, observe, before, after, cancel, override | `-` | `abilities/CreateInstance` | - |
| `abilities.runImpact` | Abilities: Run Impact | both | jobWorker | service | observe, before, after, cancel | `abilities.instances` | `abilities/RunImpact` | - |
| `abilities.instanceLookup` | Abilities: Instance Lookup | both | any | service | call | `abilities.instances` | `abilities/InstanceLookup` | - |
| `abilities.triggerSequence` | Abilities: Trigger Sequence | both | serverTick | service | call | `-` | `abilities/TriggerSequence` | - |
| `abilities.scheduleEnd` | Abilities: Schedule End | both | serverTick | internal | call | `impact.end` | `impact/ScheduleEnd` | - |
| `audio.soundStart` | Audio: Sound Start | client | clientMain | service | call, observe, before, after | `-` | `audio/SoundStart` | - |
| `audio.soundStop` | Audio: Sound Stop | client | clientMain | service | call | `-` | `audio/SoundStop` | - |
| `audio.soundSetVolume` | Audio: Sound Set Volume | client | clientMain | service | call | `-` | `audio/SoundSetVolume` | - |
| `audio.soundSetPosition` | Audio: Sound Set Position | client | clientMain | service | call | `audio.play` | `audio/SoundSetPosition` | - |
| `audio.soundIsPlaying` | Audio: Sound Is Playing | client | clientMain | service | call | `-` | `audio/SoundIsPlaying` | - |
| `audio.soundScenesInit` | Audio: Sound Scenes Init | client | any | service | observe, before, after | `audio.play` | `audio/SoundScenesInit` | - |
| `audio.voiceoverRequest` | Audio: Voiceover Request | client | clientMain | service | call | `audio.voiceover` | `audio/VoiceoverRequest` | - |
| `audio.voiceoverSetPosition` | Audio: Voiceover Set Position | client | clientMain | service | call | `audio.voiceover` | `audio/VoiceoverSetPosition` | - |
| `audio.voiceoverUpdate` | Audio: Voiceover Update | client | clientMain | service | observe, before, after | `-` | `audio/VoiceoverUpdate` | - |
| `audio.voiceoverLorePush` | Audio: Voiceover Lore Push | client | clientMain | service | call | `audio.narration` | `audio/VoiceoverLorePush` | - |
| `audio.voiceSetPitch` | Audio: Voice Set Pitch | client | clientMain | service | call | `audio.pitch` | `audio/VoiceSetPitch` | - |
| `audio.mixVoice` | Audio Mix Voice | client | any | internal | before, cancel | `audio.mixer` | `audio/MixVoice` | - |
| `audio.updateLoads` | Audio Update Loads | client | any | internal | after | `audio.mixer` | `audio/UpdateLoads` | - |
| `audio.queueAudio` | Audio Queue Audio | client | any | internal | before | `audio.mixer` | `audio/QueueAudio` | - |
| `audio.sceneLookup` | Audio Scene Lookup | client | clientMain | internal | call | `audio.mixer` | `audio/SceneLookup` | - |
| `audio.busLookup` | Audio Bus Lookup | client | any | internal | call | `audio.mixer` | `audio/BusLookup` | - |
| `audio.cacheIndex` | Audio Cache Index | client | any | internal | call | `audio.mixer` | `audio/CacheIndex` | - |
| `audio.retainSample` | Audio Retain Sample | client | any | internal | call | `audio.mixer` | `audio/RetainSample` | - |
| `audio.releaseSample` | Audio Release Sample | client | any | internal | call | `audio.mixer` | `audio/ReleaseSample` | - |
| `audio.soundClock` | Audio Sound Clock | client | any | internal | call | `audio.mixer` | `audio/SoundClock` | - |
| `audio.instanceLookup` | Audio: Instance Lookup | client | clientMain | service | call | `audio.play` | `audio/InstanceLookup` | - |
| `audio.fxSoundAt` | Audio: FX Sound At A Place | client | clientMain | service | before, after | `audio.game_sounds` | `audio/FxSoundAt` | - |
| `audio.fxSoundAttached` | Audio: FX Sound On An Entity | client | clientMain | service | before, after | `audio.game_sounds` | `audio/FxSoundAttached` | - |
| `audio.clipEvents` | Audio: Animation Notifier Events | client | clientMain | service | before, after | `audio.game_sounds` | `audio/NotifierEvents` | - |
| `audio.soundPlay` | Audio: Sound Play | client | clientMain | service | observe | `-` | `audio/SoundPlay` | vibration |
| `chat.markSent` | Chat: Mark Sent | both | serverTick | service | call | `chat.send` | `chat/MarkSent` | - |
| `gameplay.placeBlueprint` | Gameplay: Place Blueprint | both | jobWorker | service | observe, before, after, cancel, override | `-` | `gameplay/PlaceBlueprint` | placeBlueprintMaterial |
| `gameplay.placeProp` | Gameplay: Place Prop | both | jobWorker | service | taps only | `-` | `gameplay/PlaceProp` | body, done, doneFalse |
| `gameplay.dismantleBlock` | Gameplay: Dismantle Block | both | jobWorker | service | observe, before, after, cancel, override | `-` | `gameplay/DismantleBlock` | - |
| `gameplay.lookupBuildingBlock` | Look up placed building block | both | jobWorker | internal | call | `-` | `gameplay/LookupBuildingBlock` | - |
| `gameplay.dismantleBlock2` | Gameplay: Dismantle Block2 | both | jobWorker | service | observe, before, after, cancel, override | `-` | `gameplay/DismantleBlock2` | - |
| `gameplay.pickUpProp` | Gameplay: Pick Up Prop | both | jobWorker | service | observe, before, after, cancel, override | `-` | `gameplay/PickUpProp` | - |
| `gameplay.craftRecipe` | Gameplay: Craft Recipe | both | jobWorker | service | observe, before, after, cancel, override | `-` | `gameplay/CraftRecipe` | - |
| `gameplay.queueSpawn` | Gameplay: Queue Spawn | both | jobWorker | service | observe, before, after, cancel, override | `gameplay.spawn` | `gameplay/QueueSpawn` | - |
| `pins.create` | Pins: Create | client | clientMain | service | call, observe, before, after | `markers.personal_pins` | `pins/Create` | - |
| `pins.remove` | Pins: Remove | client | clientMain | service | call, observe, before, after | `markers.personal_pins` | `pins/Remove` | - |
| `pins.listHeader` | Pins: List Header | client | clientMain | service | call | `markers.personal_pins` | `pins/ListHeader` | - |
| `pins.generation` | Pins: Generation | client | clientMain | service | call | `markers.personal_pins` | `pins/Generation` | - |
| `pins.registry` | Pins: Registry | client | clientMain | internal | call | `markers.personal_pins` | `pins/Registry` | - |
| `npcai.factionHostile` | Npcai: Faction Hostile | both | jobWorker | service | call, observe, before, after, cancel, override | `-` | `npcai/FactionHostile` | - |
| `npcai.factionFriend` | Npcai: Faction Friend | both | jobWorker | service | observe, before, after, cancel, override | `-` | `npcai/FactionFriend` | - |
| `npcai.factionFriendOpt` | Npcai: Faction Friend Opt | both | jobWorker | service | call, observe, before, after, cancel, override | `-` | `npcai/FactionFriendOpt` | - |
| `npcai.factionHostileValue` | Npcai: Faction Hostile Value | both | any | service | call, observe, before, after, override | `-` | `npcai/FactionHostileValue` | - |
| `npcai.factionFriendValue` | Npcai: Faction Friend Value | both | any | service | call, observe, before, after, override | `-` | `npcai/FactionFriendValue` | - |
| `npcspeech.npcBubble` | Npcspeech: Npc Bubble | client | clientMain | service | observe, before, after, cancel | `-` | `npcspeech/NpcBubble` | - |
| `npcspeech.bubbleDraw` | Npcspeech: Bubble Draw | client | clientMain | service | observe, before, after | `-` | `npcspeech/BubbleDraw` | - |
| `npcdialog.dialogUpdate` | Npcdialog: Dialog Update | client | clientMain | service | observe, before, after | `-` | `npcdialog/DialogUpdate` | - |
| `npcdialog.setLine` | Npcdialog: Set Line | client | clientMain | service | call | `npcspeech.menu_line` | `npcdialog/SetLine` | - |
| `npcdialog.buildTopics` | Npcdialog: Build Topics | client | clientMain | service | observe, before, after | `npcspeech.topics` | `npcdialog/BuildTopics` | - |
| `npcdialog.sayLine` | Npcdialog: Say Line | client | clientMain | service | observe, before, after, cancel | `-` | `npcdialog/SayLine` | - |
| `npcdialog.dialogWindow` | Npcdialog: Dialog Window | client | clientMain | service | observe, before, after, cancel, override | `npcspeech.close` | `npcdialog/DialogWindow` | - |
| `players.actionReset` | Players: Action Reset | both | serverTick | service | call | `players.action_cancel` | `players/ActionReset` | - |
| `players.subSequence` | Players: Sub Sequence | both | any | service | call | `players.sequence_names` | `players/SubSequence` | - |
| `players.xpForLevel` | Players: Xp For Level | both | any | service | call | `players.progression` | `players/XpForLevel` | - |
| `players.levelCap` | Players: Level Cap | both | any | service | call | `players.progression` | `players/LevelCap` | - |
| `players.skillPointsPerLevel` | Players: Skill Points Per Level | both | any | service | call | `players.skills` | `players/SkillPointsPerLevel` | - |
| `players.skillPointsTotal` | Players: Skill Points Total | both | any | service | call | `players.skills` | `players/SkillPointsTotal` | - |
| `players.knowledgePoints` | Players: Knowledge Points | both | any | service | observe, before, after, cancel, override | `-` | `players/KnowledgePoints` | - |
| `players.knowledgeIndex` | Players: Knowledge Index | both | any | service | call | `-` | `players/KnowledgeIndex` | - |
| `players.knowledgePlayerContext` | Players: Knowledge Player Context | both | any | service | call | `-` | `players/KnowledgePlayerContext` | - |
| `players.knowledgeQueuePush` | Players: Knowledge Queue Push | both | any | service | call | `-` | `players/KnowledgeQueuePush` | - |
| `skills.nodeById` | Players: Skill Node By Id | both | any | service | call | `-` | `skills/NodeById` | - |
| `skills.nodeSet` | Players: Skill Node Set | both | any | service | call, observe, before, after, cancel, override | `-` | `skills/NodeSet` | - |
| `skills.pointsSpent` | Players: Skill Points Spent | both | any | service | call, observe, before, after | `-` | `skills/PointsSpent` | - |
| `skills.reachable` | Players: Skill Reachable | both | any | service | call, observe, before, after, cancel, override | `-` | `skills/Reachable` | - |
| `skills.treeConnected` | Players: Skill Tree Connected | both | any | service | call, observe, before, after, cancel, override | `skills.functions` | `skills/TreeConnected` | - |
| `skills.uiRebuild` | Players: Skill Ui Rebuild | both | any | service | call | `skills.functions` | `skills/UiRebuild` | - |
| `players.updatePlayerLevelStats` | Players: Update Player Level Stats | both | jobWorker | internal | observe, before, after | `players.xp_gained` | `players/UpdatePlayerLevelStats` | - |
| `quests.blockStore` | Quests: Block Store | both | any | service | call | `quests.knowledge` | `quests/BlockStore` | - |
| `quests.changeListAppend` | Quests: Change List Append | both | any | service | call | `quests.changes` | `quests/ChangeListAppend` | - |
| `quests.knowledgeApplyOp` | Quests: Knowledge Apply Op | both | any | service | call | `-` | `quests/KnowledgeApplyOp` | - |
| `quests.knowledgeApplyPlayer` | Quests: Knowledge Apply Player | both | serverTick | service | observe, before, after, cancel, override | `quests.grant_no_xp` | `quests/KnowledgeApplyPlayer` | - |
| `quests.knowledgeApplyQueue` | Quests: Knowledge Apply Queue | both | any | service | call, observe, before, after | `-` | `quests/KnowledgeApplyQueue` | - |
| `quests.queryEval` | Quests: Query Eval | both | serverTick | service | call | `quests.journal` | `quests/QueryEval` | - |
| `quests.localQueryEval` | Quests: Client Journal Query | client | clientMain | service | call | `quests.local_journal` | `quests/LocalQueryEval` | - |
| `quests.localKnowledgeVersion` | Quests: Client Knowledge Version | client | clientMain | service | call | `quests.local_journal` | `quests/LocalKnowledgeVersion` | - |
| `quests.questReward` | Quests: Quest Reward | both | jobWorker | service | observe, before, after | `quests.quest_rewards` | `quests/QuestReward` | rewardPaid |
| `quests.staticPlayerFind` | Quests: Static Player Find | both | any | service | call | `-` | `quests/StaticPlayerFind` | - |
| `quests.staticWorldFind` | Quests: Static World Find | both | any | service | call | `-` | `quests/StaticWorldFind` | - |
| `quests.npcEvalUnlocks` | Quests: Npc Eval Unlocks | both | any | service | call, observe, before, after, cancel, override | `quests.npc_pages` | `quests/NpcEvalUnlocks` | - |
| `quests.npcRegistrySetUnlocks` | Quests: Npc Registry Set Unlocks | both | any | service | observe, before, after | `-` | `quests/NpcRegistrySetUnlocks` | - |
| `quests.npcIsUnlocked` | Quests: Npc Is Unlocked | both | any | service | observe, before, after, cancel, override | `quests.npc_pages` | `quests/NpcIsUnlocked` | - |
| `quests.npcFind` | Quests: Npc Find | both | any | service | call | `quests.npc_pages` | `quests/NpcFind` | - |
| `routines.villagerWorker` | Routines: Villager Worker | both | jobWorker | service | observe, before, after, cancel | `routines.decisions` | `routines/VillagerWorker` | - |
| `routines.decideTask` | Routines: Decide Task | both | jobWorker | service | observe, before, after, cancel, override | `routines.decisions` | `routines/DecideTask` | - |
| `routines.setDecision` | Routines: Set Decision | both | jobWorker | service | call, observe, before, after, cancel | `routines.decisions` | `routines/SetDecision` | - |
| `routines.setState` | Routines: Set State | both | jobWorker | service | call, observe, before, after, cancel | `routines.decisions` | `routines/SetState` | - |
| `routines.finishState` | Routines: Finish State | both | jobWorker | service | call, observe, before, after | `routines.decisions` | `routines/FinishState` | - |
| `routines.sleepCheck` | Routines: Sleep Check | both | jobWorker | service | call, observe, before, after, cancel, override | `routines.decisions` | `routines/SleepCheck` | - |
| `routines.processCommands` | Routines: Process Commands | both | jobWorker | service | observe, before, after | `-` | `routines/ProcessCommands` | - |
| `routines.baseAdoption` | Routines: Base Adoption | both | jobWorker | service | observe, before, after | `routines.keep_home` | `routines/BaseAdoption` | - |
| `settings.sendServerInfo` | Settings: Send Server Info | both | serverTick | service | observe, before, after | `-` | `settings/SendServerInfo` | - |
| `settings.worldSettingsStore` | Settings: World Settings Store | client | clientMain | service | call | `settings.world_save` | `settings/WorldSettingsStore` | - |
| `skills.treeLoad` | Skills: Tree Load | both | any | service | observe, before, after | `skills.tree_load` | `skills/TreeLoad` | - |
| `skills.loginCheck` | Skills: Login Check | both | any | service | observe, before, after, cancel, override | `-` | `skills/LoginCheck` | - |
| `skills.levelsValid` | Skills: Levels Valid | both | any | service | call | `skills.functions` | `skills/LevelsValid` | - |
| `skills.writeAccess` | Skills: Write Access | both | any | service | call | `-` | `skills/WriteAccess` | - |
| `skills.isUnlocked` | Skills: Is Unlocked | both | any | service | call, observe, before, after, cancel, override | `skills.shadow` | `skills/IsUnlocked` | - |
| `skills.reset` | Skills: Reset | both | any | service | observe, before, after | `skills.shadow` | `skills/Reset` | - |
| `skills.treeUi` | Skills: Tree Ui | client | clientMain | service | observe, before, after | `-` | `skills/TreeUi` | - |
| `skills.treePage` | Skills: Tree Page | client | clientMain | service | observe, before, after | `skills.canvas` | `skills/TreePage` | - |
| `skills.treePageDescription` | Skill Tree Description | client | clientMain | internal | taps only | `skills.tooltip_values` | `skills/TreePageDescription` | descriptionTag |
| `skills.treePageDrawLink` | Skill Tree Link Style | client | clientMain | internal | taps only | `skills.link_colors` | `skills/TreePageDrawLink` | linkStyle |
| `skills.uiLayerBegin` | Skills: Ui Layer Begin | client | clientMain | service | call | `skills.canvas` | `skills/UiLayerBegin` | - |
| `skills.uiLayerEnd` | Skills: Ui Layer End | client | clientMain | service | call | `skills.canvas` | `skills/UiLayerEnd` | - |
| `steamguard.reportAchievements` | Steamguard: Report Achievements | client | any | service | observe, before, after, cancel, override | `steam.achievement_guard` | `steamguard/ReportAchievements` | - |
| `time.setTimeOfDay` | Time: Set Time Of Day | both | serverTick | service | call, observe, before, after | `-` | `time/SetTimeOfDay` | - |
| `time.todToGameTime` | Time: Tod To Game Time | both | serverTick | service | call | `-` | `time/TodToGameTime` | - |
| `time.gameTimeToTod` | Time: Game Time To Tod | both | any | service | call | `time.read` | `time/GameTimeToTod` | - |
| `time.getGameTime` | Time: Get Game Time | both | any | service | call | `-` | `time/GetGameTime` | - |
| `time.setTimeScale` | Time: Set Time Scale | both | serverTick | service | call, observe, before, after, cancel | `time.scale` | `time/SetTimeScale` | - |
| `time.weatherUpdate` | Time: Weather Update | both | serverTick | service | observe, before, after | `-` | `time/WeatherUpdate` | - |
| `time.weatherUpdateLayers` | Time: Weather Update Layers | both | serverTick | service | observe, before, after | `-` | `time/WeatherUpdateLayers` | - |
| `time.weatherRemoveInstance` | Time: Weather Remove Instance | both | serverTick | service | call | `-` | `time/WeatherRemoveInstance` | - |
| `time.weatherStartPhenomenon` | Time: Weather Start Phenomenon | both | serverTick | service | call | `time.weather_choose` | `time/WeatherStartPhenomenon` | - |
| `tools.historyBegin` | Tools: History Begin | both | jobWorker | service | observe, before, after, cancel, override | `tools.history` | `tools/HistoryBegin` | - |
| `tools.historyDiscard` | Tools: History Discard | both | jobWorker | service | call | `tools.history` | `tools/HistoryDiscard` | - |
| `tools.materialSelector` | Tools: Material Selector | client | clientMain | service | taps only | `-` | `tools/MaterialSelector` | body, done, stockRowsRet |
| `tools.materialPreview` | Tools: Material Preview | client | clientMain | service | observe, before, after | `tools.preview` | `tools/MaterialPreview` | - |
| `tools.terrainCarveKernel` | Tools: Terrain Carve Kernel | both | jobWorker | service | observe, before, after, cancel, override | `-` | `tools/TerrainCarveKernel` | - |
| `tools.terrainCarveDispatch` | Tools: Terrain Carve Dispatch | both | jobWorker | service | observe, before, after, cancel, override | `-` | `tools/TerrainCarveDispatch` | - |
| `tools.removeBuildingVoxels` | Tools: Remove Building Voxels | both | jobWorker | service | observe, before, after, cancel, override | `-` | `tools/RemoveBuildingVoxels` | - |
| `tools.terrainCostBuild` | Tools: Terrain Cost Build | both | jobWorker | service | observe, before, after, cancel, override | `tools.paid_terrain` | `tools/TerrainCostBuild` | - |
| `tools.terrainCostScale` | Tools: Terrain Cost Scale | both | jobWorker | service | observe, before, after, cancel, override | `tools.paid_terrain` | `tools/TerrainCostScale` | - |
| `tools.materialListAppend` | Tools: Material List Append | both | jobWorker | service | call | `tools.paid_terrain` | `tools/MaterialListAppend` | - |
| `ui.ammoFinalizer` | Ui: Ammo Finalizer | client | clientMain | service | observe, before, after | `-` | `ui/AmmoFinalizer` | - |
| `ui.ammoPick` | Ui: Ammo Pick | client | clientMain | service | observe, before, after, cancel | `-` | `ui/AmmoPick` | - |
| `ui.ammoSelectAction` | Ui: Ammo Select Action | client | clientMain | service | observe, before, after, cancel, override | `-` | `ui/AmmoSelectAction` | - |
| `ui.ammoListDraw` | Ui: Ammo List Draw | client | clientMain | internal | observe, before, after | `ui.ammo.trace` | `ui/AmmoListDraw` | - |
| `vfx.createInstance` | Vfx: Create Instance | client | any | service | observe, before, after, cancel, override | `-` | `vfx/CreateInstance` | - |
| `vfx.fxStart` | Vfx: Fx Start | client | clientMain | service | observe, before, after | `vfx.play` | `vfx/FxStart` | - |
| `vfx.fxUpdate` | Vfx: Fx Update | client | clientMain | service | observe, before, after | `vfx.play` | `vfx/FxUpdate` | - |
| `vfx.fxPlayAt` | Vfx: Fx Play At | client | clientMain | service | call | `vfx.play` | `vfx/FxPlayAt` | - |
| `vfx.fxPlayAttached` | Vfx: Fx Play Attached | client | clientMain | service | call | `vfx.play` | `vfx/FxPlayAttached` | - |
| `vfx.fxStop` | Vfx: Fx Stop | client | clientMain | service | call | `vfx.play` | `vfx/FxStop` | - |
| `vfx.fxLookup` | Vfx: Fx Lookup | client | any | service | call | `vfx.play` | `vfx/FxLookup` | - |
| `vfx.setParameter` | Vfx: Set Parameter | client | clientMain | service | call | `vfx.play` | `vfx/SetParameter` | - |
| `vfx.setTransform` | Vfx: Set Transform | client | clientMain | service | call | `vfx.move` | `vfx/SetTransform` | - |
| `vfx.renderCreateVfx` | Vfx: Render Create Vfx | client | any | service | call | `vfx.play` | `vfx/RenderCreateVfx` | - |
| `vfx.resolve` | Vfx: Resolve | client | any | service | call | `-` | `vfx/Resolve` | - |
| `visuals.resolveEquipmentVisuals` | Visuals: Resolve Equipment Visuals | both | jobWorker | service | observe, before, after, cancel | `visuals.equipment` | `visuals/ResolveEquipmentVisuals` | - |
| `set.combatXp` | Set: Combat Xp | both | jobWorker | internal | observe, before, after, cancel, override | `-` | `set/CombatXp` | - |
| `emf.chatClientSend` | Emf: Chat Client Send | client | clientMain | internal | call | `emf.net_client` | `emf/ChatClientSend` | - |
| `emf.clientOutboxFlush` | Emf: Client Outbox Flush | client | clientMain | internal | observe, before, after | `emf.net_client` | `emf/ClientOutboxFlush` | - |
| `emf.serverWorldSetup` | Emf: Server World Setup | both | any | internal | observe, before, after, cancel | `-` | `emf/ServerWorldSetup` | - |
| `emf.writeOther` | Emf: Write Other | both | jobWorker | internal | call, observe, before, after, cancel, override | `-` | `emf/WriteOther` | - |
| `emf.clientWorldSetup` | Emf: Client World Setup | client | any | internal | observe, before, after, cancel | `-` | `emf/ClientWorldSetup` | - |
| `emf.queueChatMessage` | Emf: Queue Chat Message | client | clientMain | internal | call, observe, before, after, cancel | `chat.ui.offline` | `emf/QueueChatMessage` | - |
| `emf.uiFrame` | Emf: Ui Frame | client | clientMain | internal | observe, before, after, cancel | `-` | `emf/UiFrame` | - |
| `emf.pregameState` | Emf: Pregame State | client | clientMain | internal | observe, before, after, cancel | `-` | `emf/PregameState` | - |
| `emf.characterSelected` | Emf: Character Selected | client | clientMain | internal | observe, before, after, cancel | `-` | `emf/CharacterSelected` | - |
| `spawn.createEntity` | Spawn: Create Entity | both | any | service | call, observe, before, after, cancel, override | `-` | `spawn/CreateEntity` | - |
| `ui.uiScopeOpen` | Ui: Ui Scope Open | client | clientMain | service | call, after | `-` | `ui/UiScopeOpen` | - |
| `ui.uiScopeClose` | Ui: Ui Scope Close | client | clientMain | internal | before, after | `ui.game_hud_parts` | `ui/UiScopeClose` | - |
| `ui.uiPushTransform` | Ui: Ui Push Transform | client | clientMain | internal | call | `ui.game_hud_scale` | `ui/UiPushTransform` | - |
| `ui.uiPopTransform` | Ui: Ui Pop Transform | client | clientMain | internal | call | `ui.game_hud_scale` | `ui/UiPopTransform` | - |
| `world.getComponentByHash` | World: Get Component By Hash | both | jobWorker | internal | call | `-` | `world/GetComponentByHash` | - |
| `world.getComponentByHashWrite` | World: Get Component By Hash Write | both | jobWorker | internal | call | `-` | `world/GetComponentByHashWrite` | - |
| `core.addLogListener` | Core: Add Log Listener | both | any | internal | call, observe, before, after, cancel, override | `-` | `AddLogListener` | - |
| `core.gameLog` | Core: Game Log | both | any | internal | call, observe, before, after, cancel | `log.write` | `GameLog` | - |
| `ui.actionHints` | Action Hints Bar | client | clientMain | internal | before, after, override | `-` | `ui/ActionHints` | entry, actionRowEnd |
| `ui.actionHint` | Single Action Hint Draw | client | clientMain | internal | before, after, override | `ui.game_hints` | `ui/ActionHint` | entry, copied |
| `ui.actionHintDraw` | Action Hint Binding Draw | client | clientMain | internal | taps only | `ui.game_hints` | `ui/ActionHintDraw` | bindingDraw |
| `ui.registryDestroy` | UI Image Registry Destroy | client | clientMain | internal | taps only | `ui.native_images` | `ui/UiRegistryDestroy` | entry |
| `ui.mapHoverCard` | Map Hover Card Draw | client | clientMain | internal | taps only | `map.hover` | `ui/MapHoverRead` | entry |
| `ui.drawDamageNumber` | Draw Single Damage Number | client | clientMain | internal | taps only | `ui.damage_numbers` | `ui/DrawDamageNumber` | afterAnim, immuneTextCall, immuneDrawCall, beforeLabelStamps |
| `ui.drawDamageNumberValue` | Draw Damage Number Numeric Value | client | clientMain | internal | before, cancel | `ui.damage_numbers` | `ui/DrawDamageNumberValue` | afterFormat, afterTextLine |
| `ui.lootLogWindow` | Loot Log Window | client | clientMain | internal | taps only | `-` | `ui/LootLogWindow` | xpUpdateCall, xpDrawCall |
| `ui.entityAltarUi` | Flame Altar Screen UI | client | clientMain | internal | taps only | `-` | `ui/EntityAltarUi` | flameAltarValuesBefore, flameAltarValuesAfter, flameAltarActionsBefore, flameAltarActionsAfter, altarUpgradeActionsAfter |
| `ui.gemForgeMenu` | Gem Forge Menu | client | clientMain | internal | taps only | `-` | `ui/GemForgeMenu` | selectResolve, end |
| `ui.gemForgeActions` | Gem Forge Actions Panel | client | clientMain | internal | taps only | `-` | `ui/GemForgeActions` | affordSlot, affordUpgrade |
| `ui.gemForgeLists` | Gem Forge Lists Builder | client | clientMain | internal | taps only | `-` | `ui/GemForgeLists` | weaponsMask |
| `ui.gemForgeCandidates` | Gem Forge Carrier Candidates Builder | client | clientMain | internal | taps only | `-` | `ui/GemForgeCandidates` | carrierMask |
| `ui.entityCheckQuery` | Entity Interaction Query Update | both | jobWorker | internal | taps only | `ui.entity_check` | `ui/EntityCheckQuery` | queryHook |
| `ui.entityNpcWindow` | Entity NPC Window | client | clientMain | internal | taps only | `ui.entity_screens.npc` | `ui/EntityNpcWindow` | npcGate |
| `chat.lineRender` | Chat Line Render | client | clientMain | internal | taps only | `-` | `chatui/LineRender` | textEscapeReturn, nameStyleReturn, textReturn |
| `chat.hudChatWindow` | HUD Chat Window | client | clientMain | internal | taps only | `-` | `chatui/HudChatWindow` | hudSendCall |
| `client.inputWriter` | Client Input Writer | client | clientMain | internal | taps only | `-` | `client/InputWriter` | inputObserved, cameraWritten |
| `client.inputMessage` | Client Input Message Pack | client | clientMain | internal | taps only | `client.game_input_sites` | `client/InputMessage` | copy |
| `preview.localProducer` | Character Preview Local Producer | client | render | internal | taps only | `ui.character_preview_backend` | `preview/LocalProducer` | predicateResult |
| `preview.clientTeardown` | Client Teardown | client | clientMain | internal | taps only | `ui.character_preview_backend` | `preview/ClientTeardown` | teardownHook |
| `preview.rendererInit` | Renderer Init | client | clientMain | internal | taps only | `ui.character_preview_backend` | `preview/RendererInit` | entry |
| `ui.itemDetailBar` | Item Detail Thumbnail Bar | client | clientMain | internal | taps only | `ui.values.detail` | `ui/DetailBarDraw` | barDraw |
| `ui.backpackScreen` | Backpack Screen Builder | client | clientMain | internal | taps only | `ui.backpack_scroll` | `ui/BackpackCollectSlots` | collectSlots, gridDrawCall, gridAfterDraw |
| `ui.systemMenuColumn` | System Menu Column Layout | client | clientMain | internal | taps only | `ui.menu_scroll` | `ui/SystemMenuColumnOpened` | opened, closing |
| `ui.hudMenuController` | HUD Menu Tab And Close Controller | client | clientMain | internal | taps only | `-` | `ui/HudMenuTabRead` | tabRead, closeTest |
| `ui.mapCentering` | Map Centering Open | client | clientMain | internal | taps only | `map.view.clip` | `ui/MapCenteringOpen` | open |
| `chat.markupParser` | Chat Rich Markup Parser | client | clientMain | internal | taps only | `chat.ui.colors` | `chatui/MarkupTagMiss` | tagMiss, closeMiss |
| `chat.hudChatGate` | HUD Chat Visibility Gate | client | clientMain | internal | taps only | `chat.ui.offline` | `chatui/HudChatGate` | gate |
| `chat.openGate` | Chat Open Hotkey Gate | client | clientMain | internal | taps only | `chat.ui.offline` | `chatui/ChatOpenGate` | gate |
| `client.cursorTrace` | Client Cursor And Crosshair Trace | client | clientMain | internal | taps only | `-` | `client/CrosshairObserved` | crosshairObserved, cursorQueryObserved |
| `render.outlinePalette0` | Outline Colour Palette Pass 0 | client | render | internal | taps only | `ui.world_outline` | `outline/Palette0.Group1` | group1, group2, group3, group4, group1Linear, group2Linear |
| `render.outlinePalette1` | Outline Colour Palette Pass 1 | client | render | internal | taps only | `ui.world_outline` | `outline/Palette1.Group1` | group1, group2, group3, group4, group1Linear, group2Linear |
| `render.instanceUpload` | Render Instance Data Upload | client | render | internal | taps only | `ui.mesh_glow` | `outline/InstanceUpload` | upload |
| `items.createPide` | Items: Create Pide | both | jobWorker | internal | taps only | `-` | `items/CreatePide` | pideSpawn, pideRarity |
| `items.armorSlot` | Items: Armor Slot | both | jobWorker | internal | taps only | `items.gear.armor` | `items/ArmorSlot` | armorSlotBase, armorSlotEnd |
| `gameplay.inventorySort` | Gameplay: Inventory Sort | both | jobWorker | internal | taps only | `-` | `gameplay/InventorySort` | sortTxReady, sortTake, sortPut |
| `items.actorSpawnUpdate` | Items: Actor Spawn Update | both | jobWorker | internal | taps only | `items.tool_wear_debit` | `items/ActorSpawnUpdate` | spawnWearCall, releaseCount, releaseSpawn, castImpactCount |
| `items.areaDeposit` | Items: Area Deposit | both | jobWorker | internal | observe, before, after, override | `-` | `items/AreaDeposit` | areaDepositStockRet |
| `stations.clientCraftingMenuOption` | Stations: Client Crafting Menu Option | client | clientMain | internal | taps only | `stations.stock_ui` | `stations/client.AvailableOptionRet` | availableOptionRet |
| `locks.evalLock` | Locks: Eval Lock | both | any | internal | taps only | `items.lock_sources` | `locks/LockCountRet` | lockCountRet |
| `locks.interactionAttemptPay` | Locks: Interaction Attempt Pay | both | jobWorker | internal | taps only | `items.lock_sources` | `locks/LockPaid` | lockPaid |
| `locks.clientLockedPrompt` | Locks: Client Locked Prompt | client | clientMain | internal | taps only | `items.lock_sources` | `locks/client.UiLockCountRet` | uiLockCountRet |
| `locks.clientPromptDraw` | Locks: Client Prompt Draw | client | clientMain | internal | taps only | `items.lock_sources` | `locks/client.LockRowCount` | lockRowCount |
| `respec.clientNodeDetails` | Respec: Client Node Details | client | clientMain | internal | taps only | `crafting.respec_sources` | `respec/client.NodeCountRet` | nodeCountRet |
| `respec.clientAltarReskill` | Respec: Client Altar Reskill | client | clientMain | internal | taps only | `crafting.respec_sources` | `respec/client.AltarCountRet` | altarCountRet |
| `respec.clientTreeHeader` | Respec: Client Tree Header | client | clientMain | internal | taps only | `crafting.respec_sources` | `respec/client.HeaderCountRet` | headerCountRet |
| `build.cursorCheck` | Build: Cursor Check | both | any | internal | taps only | `crafting.build_sources` | `build/CursorStockRet` | cursorStockRet |
| `combat.seqAdvance` | Combat: Seq Advance | both | jobWorker | service | taps only | `-` | `speed/SeqAdvance` | seqClock |
| `combat.graphWrap` | Combat: Graph Wrap | both | jobWorker | service | taps only | `-` | `speed/GraphWrap` | graphBind |
| `combat.rangedWeaponUpdate` | Combat: Ranged Weapon Update | both | jobWorker | internal | taps only | `combat.bow_timing` | `speed/BowTiming` | bowTiming |
| `combat.rangedStateMachine` | Combat: Ranged State Machine | both | jobWorker | internal | taps only | `combat.cast` | `combat/CastState` | castState |
| `combat.costPay` | Combat: Usage Cost Payment | both | jobWorker | internal | before, cancel | `combat.cast_refund` | `combat/CostPay` | - |
| `combat.animGraphSlotsUpdate` | Combat: Anim Graph Slots Update | both | jobWorker | internal | taps only | `combat.melee_sampling` | `speed/HandSlots` | handSlots |
| `combat.sequenceEventCollider` | Combat: Sequence Event Collider | both | jobWorker | internal | taps only | `combat.melee_sampling` | `speed/ColliderCreate` | colliderCreate, colliderMove |
| `combat.castShapeInner` | Combat: Cast Shape Inner | both | jobWorker | internal | taps only | `combat.melee_sampling` | `speed/ContactWriter` | contactWriter |
| `combat.impactPrepareHelper` | Combat: Impact Prepare Helper | both | jobWorker | internal | taps only | `combat.melee_sampling` | `speed/ImpactContacts` | impactContacts |
| `combat.fallDamageInfliction` | Combat: Fall Damage Infliction | both | jobWorker | internal | taps only | `combat.falls` | `combat/FallCheck` | fallCheck, fallStore |
| `combat.regenProgram` | Combat: Regen Program | both | jobWorker | service | taps only | `combat.regen` | `combat/RegenProgram` | regenAdd |
| `combat.costReader` | Combat: Usage Cost Reader | both | jobWorker | internal | taps only | `combat.cost` | `combat/CostReader` | costResult |
| `combat.regenRamp` | Combat: Regeneration Ramp | both | jobWorker | internal | taps only | `combat.regen_rate` | `combat/RegenRamp` | regenRate |
| `combat.changeAttributeValue` | Combat: Change Attribute Value | both | jobWorker | internal | taps only | `combat.attr_heals` | `combat/AttrChangeRecord` | attrChangeRecord |
| `rules.cursorFlags` | Rules: Cursor Flags | both | jobWorker | service | taps only | `-` | `rules/CursorFlags` | cursorFlagsStored, cursorFlagsOccupied, altarPlacementFinal |
| `rules.altarCursorMain` | Rules: Altar Cursor Main | both | jobWorker | service | taps only | `rules.active_altar_placement` | `rules/AltarCursorMain` | altarPlacementCapture |
| `rules.altarRemovalCheck` | Rules: Altar Removal Check | both | jobWorker | service | taps only | `rules.active_altar_removal` | `rules/AltarRemovalLayout` | altarRemovalInhibitor |
| `rules.serverCursorNoPrediction` | Rules: Server Cursor No Prediction | both | jobWorker | internal | taps only | `-` | `rules/CursorReported` | cursorReported, zoneFlag |
| `rules.playerCanTriggerGlider` | Rules: Player Can Trigger Glider | both | jobWorker | internal | taps only | `rules.no_glider` | `rules/GliderAllowed` | gliderAllowed |
| `rules.gravityApplyVelocityActor` | Rules: Gravity Apply Velocity Actor | both | jobWorker | internal | taps only | `-` | `rules/GlideGravity` | glideGravity, flightGravity, fallLimit |
| `rules.locomotionState` | Rules: Locomotion State | both | jobWorker | internal | taps only | `rules.flight` | `rules/LocoStateWrite` | locoStateWrite |
| `rules.locomotionAnimation` | Rules: Locomotion Animation | both | jobWorker | internal | taps only | `rules.flight_pose` | `rules/FlightPoseState` | flightPoseState, flightPoseMode |
| `rules.rangedWeaponReady` | Rules: Ranged Weapon Ready | both | jobWorker | internal | taps only | `rules.flight_ranged` | `rules/FlightRangedGate` | flightRangedGate |
| `rules.playerControlActionSequence` | Rules: Player Control Action Sequence | both | jobWorker | internal | taps only | `rules.fly` | `rules/FlyGate` | flyGate |
| `rules.fogResistanceUpdate` | Rules: Fog Resistance Update | both | jobWorker | internal | taps only | `rules.shroud` | `rules/ShroudDrain` | shroudDrain |
| `rules.staminaDepletionGlider` | Rules: Stamina Depletion Glider | both | jobWorker | internal | taps only | `rules.glide` | `rules/GlideStamina` | glideStamina |
| `rules.actorRotation` | Rules: Actor Rotation | both | jobWorker | service | taps only | `rules.glide_steer` | `rules/GlideSteerInput` | glideSteer |
| `rules.fillUiHealthbar` | Rules: Fill Ui Healthbar | client | clientMain | service | taps only | `rules.healthbar_guard` | `rules/client.Healthbar` | healthbarRay |
| `rules.hudCompass` | Rules: Hud Compass | client | clientMain | service | taps only | `-` | `rules/client.HudCompass` | playerCompassDistance |
| `rules.playerNameplates` | Rules: Player Nameplates | client | clientMain | service | taps only | `rules.player_nameplate` | `rules/client.PlayerNameplates` | playerNameplateDistance |
| `combat.deathProgram` | Combat: Death Program | both | jobWorker | service | taps only | `events.death` | `combat/DeathProgram` | deathBoundary |
| `worldtables.previewFill` | Worldtables: Preview Fill | client | clientMain | internal | taps only | `worldtables.preview_layout` | `worldtables/PreviewSizeCheck` | sizeCheck |
| `worldtables.previewRotate` | Worldtables: Preview Rotate | client | clientMain | internal | taps only | `worldtables.preview_layout` | `worldtables/PreviewRotate` | rotateAllocator |
| `content.lootContainerGenerate` | Content: Loot Container Generate | both | jobWorker | service | taps only | `-` | `content/LootContainerGenerate` | contextBuilt |
| `content.itemTooltip` | Content: Item Tooltip | client | clientMain | internal | taps only | `content.shown_self_tooltip` | `content/ItemShownTooltip` | shownTool |
| `content.itemPresentation` | Content: Item Presentation | client | clientMain | internal | taps only | `content.shown_self_presentation` | `content/ItemShownPresentation` | shownTool |
| `limits.altarUiFill` | Limits: Altar Ui Fill | client | clientMain | internal | taps only | `limits.altar_ui_layout` | `limits/AltarUiFill` | fillGuard |
| `net.sessionReceiveLoop` | Net: Session Receive Loop | server | any | internal | taps only | `net.receive_budget` | `net/SessionReceiveLoop` | entry, next |
| `camera.renderFovSelected` | Camera: Render Fov Selected | client | render | internal | taps only | `-` | `camera/RenderFovSelected` | fovSelected |
| `camera.visualFrameReady` | Camera: Visual Frame Ready | client | render | internal | taps only | `-` | `camera/VisualFrameReady` | frameReady |
| `markers.mapIconDraw` | Markers: Map Icon Draw | client | clientMain | internal | before, after | `markers.map_pin_size` | `markers/MapIconDraw` | - |
| `markers.replicateHiddenTest` | Markers: Replicate Hidden Test | client | jobWorker | internal | taps only | `-` | `markers/ReplicateHiddenTest` | hiddenTest |
| `markers.mapDeleteRead` | Markers: Map Delete Read | client | clientMain | internal | taps only | `markers.map_delete` | `markers/MapDeleteRead` | deleteRead |
| `pacing.loopWait` | Pacing: Loop Wait | both | any | internal | taps only | `pacing.loop_wait` | `pacing/LoopWait` | loopWait |
| `pacing.messageWait` | Pacing: Message Wait | client | clientMain | internal | taps only | `pacing.message_wait` | `pacing/MessageWait` | messageWait |
| `pacing.serverWait` | Pacing: Server Wait | both | serverTick | internal | taps only | `pacing.server_wait` | `pacing/ServerWait` | serverWait |
| `pacing.defaultWorkers` | Pacing: Default Workers | both | any | internal | taps only | `pacing.task_workers` | `pacing/DefaultWorkers` | defaultWorkers |
| `pacing.backgroundWorkers` | Pacing: Background Workers | both | any | internal | taps only | `pacing.task_workers` | `pacing/BackgroundWorkers` | backgroundWorkers |
| `players.jumpTypeChooser` | Players: Jump Type Chooser | both | jobWorker | internal | taps only | `players.jump_type` | `players/JumpTypeChooser` | jumpTypeChosen |
| `quests.knowledgeInputPush` | Quests: Knowledge Input Push | both | jobWorker | internal | taps only | `quests.client_input` | `quests/KnowledgeInputPush` | inputPush |
| `quests.dialogLineFound` | Quests: Dialog Line Found | both | jobWorker | internal | taps only | `quests.dialogue` | `quests/DialogLineFound` | lineFound |
| `quests.assignNpc` | Assign Survivor to Bed | both | jobWorker | internal | taps only | `survivors.staff` | `survivors/AssignNpcProgram` | staffBed |
| `quests.npcDirectoryListGrow` | Quests: Npc Directory List Grow | client | clientMain | internal | before | `quests.npc_directory_room` | `quests/NpcDirectoryListGrow` | - |
| `quests.npcSummonListGrow` | Quests: Npc Summon List Grow | client | clientMain | internal | before | `quests.npc_summon_room` | `quests/NpcSummonListGrow` | - |
| `tools.brushQueryFrame` | Tools: Brush Query Frame | client | clientMain | internal | taps only | `tools.brush_families` | `tools/BrushQueryFrame` | queryFrame |
| `visuals.dynamicRenderModel` | Draw Dynamic Model | client | clientMain | internal | taps only | `visuals.attachment_draw` | `visuals/DynamicRenderModel` | attachmentHide, creatureModel |
| `visuals.acquireModel` | Acquire Model | client | clientMain | internal | call | `-` | `visuals/AcquireModel` | - |
| `visuals.releaseModel` | Release Model | client | clientMain | internal | call | `-` | `visuals/ReleaseModel` | - |
| `visuals.resolveSpawnEntity` | Visuals: Resolve Spawn Entity | both | jobWorker | internal | taps only | `visuals.glider` | `visuals/ResolveSpawnEntity` | resolveMid |
| `items.getItemVolume` | Get Item Volume | both | any | advanced | call, observe, before, after, cancel, override | `items.volume` | `items/GetItemVolume` | - |
| `weather.sampleAt` | Weather Sample At | both | serverTick | advanced | call, observe, before, after, cancel, override | `weather.sample` | `weather/SampleAt` | - |
| `ui.doCachedHealthWidgets` | Do Cached Health Widgets | client | clientMain | internal | before, after | `ui.enemy_bars` | `ui/DoCachedHealthWidgets` | enemyBarGate |
| `ui.computeWidgetAlpha` | Compute Health Widget Alpha | client | clientMain | internal | call | `ui.enemy_bars` | `ui/ComputeWidgetAlpha` | - |
| `ui.drawDamageLabels` | Draw Damage Hit Labels | client | clientMain | internal | before, after | `ui.damage_numbers` | `ui/DrawDamageLabels` | textCall, drawCall |
| `ui.chestBackpackPane` | Chest Backpack Pane Builder | client | clientMain | internal | taps only | `ui.backpack_scroll` | `ui/BackpackChestCollectSlots` | collectSlots, containerCall, containerReturn |
| `ui.gridContainerDraw` | Grid Container Draw | client | clientMain | internal | taps only | `ui.backpack_scroll` | `ui/BackpackChestGridDrawCall` | gridDrawCall, gridAfterDraw |
| `ui.backpackGridDraw` | Backpack Grid Draw | client | clientMain | internal | taps only | `ui.backpack_chest_viewport` | `ui/BackpackGridDraw` | itemSlotCall |
| `ui.chestRightPane` | Chest Right Pane Builder | client | clientMain | internal | taps only | `ui.backpack_scroll` | `ui/ChestStorageScrollSize` | storageScrollSize |
| `players.attrRecompute` | Players: Attribute Recompute | both | any | service | call | `-` | `players/AttrRecompute` | - |
| `players.skillUiRebuild` | Players: Skill Tree UI Rebuild | both | any | service | call | `players.skills` | `players/SkillUiRebuild` | - |
| `players.skillTreeConnected` | Players: Skill Tree Connected Check | both | any | service | call | `players.skills` | `players/SkillTreeConnected` | - |
| `tools.rootIdentity` | Tools: Root Identity | client | clientMain | service | before, after, cancel | `tools.identity` | `tools/RootIdentity` | - |
| `preview.appearancePrefix` | Character Preview Appearance Records | client | any | service | call, observe, before, after | `visuals.colors_preview` | `preview/AppearancePrefix` | - |
| `ui.resourceBar` | Resource Bar Draw | client | clientMain | internal | before, after | `ui.player_bars` | `ui/ResourceBar` | - |
| `ui.hudStatus` | HUD Status Pass | client | clientMain | internal | taps only | `ui.player_bar_panel` | `ui/HudStatus` | panelTint |
| `ui.hudEventPost` | HUD Event Post | client | clientMain | internal | call | `ui.focus_full_cue` | `ui/HudEventPost` | - |
| `abilities.specialAbilityUpdate` | Special Ability Update | both | jobWorker | service | taps only | `abilities.special_full` | `abilities/SpecialAbilityUpdate` | chargeCheck |
| `build.voxelSaveRecord` | Save Voxel Region Record | both | any | internal | observe, after | `build.voxel_save` | `build/VoxelSaveRecord` | - |
| `queries.colliderVolume` | Collider Volume Overlap | both | serverTick | internal | call | `queries.collider_volume` | `queries/ColliderVolume` | - |
| `world.entityRetire` | Retire Entity Record | both | any | internal | before | `world.entity_incarnation` | `world/EntityRetire` | - |
| `world.entityMapEmplace` | Insert Entity Record | both | any | internal | before, after | `world.entity_incarnation` | `world/EntityMapEmplace` | - |
| `creatureFlight.flyingStep` | Flying Creature Movement | both | jobWorker | internal | observe, before, after | `creature_flight.velocity_stores` | `creature-flight/FlyingStep` | activeVelocityStore, neutralVelocityStore |
| `build.voxelStoreCreate` | Create Voxel Store | both | any | internal | observe, after | `build.voxel_store_dynamic` | `build/VoxelStoreCreate` | - |
| `build.tlsfAllocatorDestroy` | Destroy TLSF Allocator | both | any | internal | observe, before | `build.voxel_store_dynamic` | `build/TlsfAllocatorDestroy` | - |
| `build.voxelUsedBudget` | Get Used Terraforming Budget | both | any | internal | observe, after | `build.voxel_store_dynamic` | `build/VoxelUsedBudget` | - |
| `build.tlsfAddPool` | Add TLSF Pool | both | any | internal | call | `build.voxel_store_dynamic` | `build/TlsfAddPool` | - |
| `build.tlsfFree` | Free TLSF Block | both | any | internal | call | `build.voxel_store_dynamic` | `build/TlsfFree` | - |
| `build.allocatorGetStats` | Get Allocator Stats | both | any | internal | call | `build.voxel_store_dynamic` | `build/AllocatorGetStats` | - |
| `build.fogJobPush` | Queue Shroud Removal Job | both | any | internal | call, observe | `build.fog_job_overflow` | `build/FogJobPush` | - |
| `build.voxelWorldUpdate` | Update Voxel World | both | any | internal | before | `build.fog_job_overflow` | `build/VoxelWorldUpdate` | - |
| `build.voxelWorldDestroy` | Destroy Voxel World | both | any | internal | before | `build.fog_job_overflow` | `build/VoxelWorldDestroy` | - |
| `build.waterHeapCreate` | Create Water Simulation | both | any | internal | observe, after | `build.water_store_dynamic` | `build/WaterHeapCreate` | - |
| `build.waterUsedBudget` | Get Used Water Budget | both | any | internal | observe, after | `build.water_store_dynamic` | `build/WaterUsedBudget` | - |
| `build.waterDisplayCreate` | Create Water Display | client | any | internal | observe, after | `build.water_display_dynamic` | `build/WaterDisplayCreate` | - |
| `build.animatedBodiesCreate` | Create Animated Bodies Store | both | any | internal | before, after | `build.body_store_dynamic` | `build/AnimatedBodiesCreate` | - |
| `visuals.bodyEquipmentWorker` | Draw Character Body | client | jobWorker | internal | taps only | `visuals.body_colors` | `body/EquipmentWorker` | bodyColors, hairGradient |
| `visuals.gradientLookup` | Colour Gradient Lookup | client | any | internal | call | `visuals.hair_colors` | `body/GradientLookup` | - |
| `ui.customizationPage` | Character Customization Page | client | clientMain | internal | before, after | `ui.character_editor.native` | `ui/CustomizationPage` | - |
| `ui.buildCustomizationTabs` | Build Customization Tabs | client | clientMain | internal | before, after | `ui.character_editor.native` | `ui/BuildCustomizationTabs` | - |
| `ui.customizationTabBar` | Customization Tab Bar | client | clientMain | internal | override | `ui.character_editor.native` | `ui/CustomizationTabBar` | iconDraw |
| `ui.customizationOptionGrid` | Customization Option Grid | client | clientMain | internal | override | `ui.character_editor.native` | `ui/CustomizationOptionGrid` | tilePicture, tileEnd |
| `ui.barberPage` | Ingame Barber Page | client | clientMain | internal | before, after | `ui.character_editor.native` | `ui/BarberPage` | changed |
| `ui.pushCustomizationUpdate` | Push Customization Update | client | clientMain | internal | call, before, after | `ui.character_editor.native` | `ui/PushCustomizationUpdate` | - |
| `save.beginNewCharacter` | Begin New Character Save Slot | client | any | internal | before, after | `ui.character_editor.native` | `save/BeginNewCharacter` | - |
| `save.finishNewCharacter` | Finish New Character Save Slot | client | any | internal | before, after | `ui.character_editor.native` | `save/FinishNewCharacter` | - |
| `save.cancelNewCharacter` | Cancel New Character Save Slot | client | any | internal | before, after | `ui.character_editor.native` | `save/CancelNewCharacter` | - |
| `save.resolveCharacterSlot` | Resolve Character Save Slot | client | any | internal | call | `ui.character_editor.native` | `save/ResolveCharacterSlot` | - |
| `characters.applyPresetToSetup` | Apply Character Preset To Setup | client | any | internal | call | `ui.character_editor.preview` | `characters/ApplyPresetToSetup` | - |
| `characters.presetVisuals` | Character Preset Visual Slots | client | any | internal | call | `ui.character_editor.preview` | `characters/PresetVisuals` | - |
| `ui.gridLayout` | UI Grid Layout | client | clientMain | internal | call | `ui.character_editor.native` | `ui/GridLayout` | - |
| `ui.fillRect` | UI Fill Rect | client | clientMain | internal | call | `ui.character_editor.native` | `ui/FillRect` | - |
| `ui.drawImage` | UI Draw Image | client | clientMain | internal | call | `ui.character_editor.native` | `ui/DrawImage` | - |
| `ui.clickTest` | UI Click Test | client | clientMain | internal | call | `ui.character_editor.native` | `ui/ClickTest` | - |
| `visuals.bodyShapeBuilder` | Build Collider Shapes | both | jobWorker | internal | observe, before | `visuals.body_colliders` | `body/ShapeBuilder` | - |
| `visuals.cameraEvaluateProfile` | Evaluate Camera Profile | client | jobWorker | internal | observe, after | `visuals.body_camera` | `body/CameraEvaluateProfile` | - |
| `visuals.slotAttachment` | Attach To Slot | client | jobWorker | internal | taps only | `visuals.body_attach` | `attach/SlotAttachmentCompute` | slotWorld |
| `build.waterMaintenance` | Maintain Water Chunks | both | any | internal | before | `build.water_wake_retry` | `build/WaterMaintenance` | - |
| `render.allocateBindlessRange` | Allocate Bindless Range | client | any | internal | call | `ui.model_overlay` | `render/AllocateBindlessRange` | - |
| `world.riderContact` | World: Rider Contact | both | jobWorker | internal | taps only | `world.rider_mount_ids` | `world/RiderContactId` | secondEntity, sweepHits, pushLookup |
| `world.insideVoxelCollision` | World: Inside Voxel Collision | both | jobWorker | internal | observe, before, after, cancel | `world.rider_rock_check` | `world/InsideVoxelCollision` | - |
| `creatureFlight.bodySweep` | Creature Flight: Body Sweep | both | jobWorker | internal | taps only | `creature_flight.body_sweep` | `creature-flight/BodySweep` | shape |
| `npcai.sightRange` | Npcai: Sight Range | both | jobWorker | internal | taps only | `npcai.sight` | `npcai/SightRange` | seenFrom |
| `ui.locaText` | Localized Text | client | clientMain | internal | call | `-` | `ui/LocaText` | - |
| `ui.nineSlice` | UI Nine Slice | client | clientMain | internal | call | `-` | `ui/NineSlice` | - |
| `ui.fillWidget` | UI Fill Widget | client | clientMain | internal | call | `-` | `ui/FillWidget` | - |
| `ui.image` | UI Image | client | clientMain | internal | call | `-` | `ui/Image` | - |
| `ui.imageAspect` | UI Image Aspect | client | clientMain | internal | call | `-` | `ui/ImageAspect` | - |
| `ui.button` | UI Button | client | clientMain | internal | call | `-` | `ui/Button` | - |
| `ui.slider` | UI Slider | client | clientMain | internal | call | `-` | `ui/Slider` | - |
| `ui.fancyBox` | UI Fancy Box | client | clientMain | internal | call | `-` | `ui/FancyBox` | - |
| `ui.checkWidgetButton` | Check Widget Button | client | clientMain | internal | call | `-` | `ui/CheckWidgetButton` | - |
| `ui.opacityPush` | UI Opacity Push | client | clientMain | internal | call | `-` | `ui/OpacityPush` | - |
| `ui.itemSlotDraw` | UI Item Slot Draw | client | clientMain | internal | observe, before, after | `-` | `ui/ItemSlotDraw` | - |
| `ui.itemIcon` | UI Item Icon | client | clientMain | internal | call, observe, before, after | `-` | `ui/ItemIcon` | - |
| `ui.drawListNineSlice` | Draw List Nine Slice | client | clientMain | internal | call | `-` | `ui/DrawListNineSlice` | - |
| `ui.createDynamicTexture` | Create Dynamic UI Texture | client | clientMain | internal | call | `-` | `ui/CreateDynamicTexture` | - |
| `ui.resolveAssetSpec` | Resolve UI Asset | client | clientMain | internal | call | `-` | `ui/ResolveAssetSpec` | - |
| `ui.projectToScreen` | Project To Screen | client | clientMain | internal | call | `-` | `ui/ProjectToScreen` | - |
| `ui.spatialHud` | Spatial HUD | client | clientMain | internal | observe, before, after | `-` | `ui/SpatialHud` | - |
| `ui.hintRow` | Action Hint Row | client | clientMain | internal | call | `-` | `ui/HintRow` | - |
| `ui.hintStyleInit` | Hint Style Init | client | clientMain | internal | call | `-` | `ui/HintStyleInit` | - |
| `ui.bindingRow` | Binding Hint Row | client | clientMain | internal | call | `-` | `ui/BindingRow` | - |
| `ui.dialogInit` | Dialog Init | client | clientMain | internal | call | `-` | `ui/DialogInit` | - |
| `ui.editTextSet` | Edit Text Set | client | clientMain | internal | call | `-` | `ui/EditTextSet` | - |
| `ui.closeKeyboard` | Close On-Screen Keyboard | client | clientMain | internal | call | `-` | `ui/CloseKeyboard` | - |
| `ui.menuEntryMake` | Menu Entry Make | client | clientMain | internal | call | `-` | `ui/MenuEntryMake` | - |
| `ui.menuButton` | Menu Button | client | clientMain | internal | observe, before, after | `-` | `ui/MenuButton` | - |
| `ui.menuWindow` | Context Menu Window | client | clientMain | internal | observe, before, after | `-` | `ui/MenuWindow` | - |
| `ui.mapViewportUpdate` | Map Viewport Update | client | clientMain | internal | call | `-` | `ui/MapViewportUpdate` | - |
| `ui.mapPulse` | Map Pulse | client | clientMain | internal | call | `-` | `ui/MapPulse` | - |
| `markers.typeFilterSet` | Marker Type Filter Set | client | clientMain | internal | call, override | `-` | `markers/TypeFilterSet` | - |
| `markers.typeFilterSolo` | Marker Type Filter Solo | client | clientMain | internal | call, after, override | `-` | `markers/TypeFilterSolo` | - |
| `markers.typeFilterReset` | Marker Type Filter Reset | client | clientMain | internal | call, after | `-` | `markers/TypeFilterReset` | - |
| `quests.byId` | Quest By Id | client | clientMain | internal | call | `-` | `quests/ById` | - |
| `quests.activeForMarker` | Active Quest For Marker | client | clientMain | internal | call | `-` | `quests/ActiveForMarker` | - |
| `ui.pregameCommand` | Pregame Command | client | clientMain | internal | observe, before, after | `-` | `ui/PregameCommand` | - |
| `ui.joinServer` | Join Server | client | clientMain | internal | call | `-` | `ui/JoinServer` | - |
| `ui.startWorld` | Start World | client | clientMain | internal | observe, before, after | `-` | `ui/StartWorld` | - |
| `ui.errorWindow` | Error Window | client | clientMain | internal | observe, before, after | `-` | `ui/ErrorWindow` | - |
| `vfx.destroyInstance` | Destroy Effect Instance | client | any | internal | call | `-` | `vfx/DestroyInstance` | - |
| `vfx.setSettings` | Set Effect Settings | client | any | internal | call | `-` | `vfx/SetSettings` | - |
| `render.instanceBind` | Bind Render Instances | client | any | internal | call | `-` | `body/InstanceBindPose` | - |
| `render.instanceTransform` | Move Render Instances | client | any | internal | call | `-` | `render/InstanceTransform` | - |
| `render.instanceStage` | Stage Render Instances | client | render | internal | call, observe, before | `-` | `render/InstanceStage` | - |
| `render.sdfDelete` | Delete Distance Field Instance | client | any | internal | call | `-` | `render/SdfDelete` | - |
| `world.playerSystem` | Player System | both | jobWorker | internal | observe | `-` | `world/PlayerSystem` | - |
| `world.physicsRay` | Physics Ray | both | any | internal | call | `-` | `world/PhysicsRay` | - |
| `world.notifyTeleport` | Notify Teleport | both | jobWorker | internal | call | `-` | `world/NotifyTeleport` | - |
| `world.entityRecord` | Entity Record | both | any | internal | call | `-` | `world/EntityRecord` | - |
| `world.spatialQuery` | Spatial Query | both | jobWorker | internal | call | `-` | `world/SpatialQuery` | - |
| `world.knowledgeOps` | Knowledge Operations | both | jobWorker | internal | call | `-` | `world/KnowledgeOps` | - |
| `items.areaLootSystem` | Area Loot System | both | jobWorker | internal | observe, before, after | `-` | `items/AreaLootSystem` | - |
| `items.lootAction` | Loot Action | both | jobWorker | internal | observe | `-` | `items/LootAction` | - |
| `players.fallDamage` | Fall Damage System | both | jobWorker | internal | observe | `-` | `players/FallDamageSystem` | - |
| `players.fallDetection` | Fall Detection System | both | jobWorker | internal | observe | `-` | `players/FallDetectionSystem` | - |
| `players.gravity` | Gravity System | both | jobWorker | internal | observe | `-` | `players/GravitySystem` | - |
| `players.motion` | Player Motion System | both | jobWorker | internal | observe | `-` | `players/MotionSystem` | - |
| `players.glider` | Glider System | both | jobWorker | internal | observe | `-` | `players/GliderSystem` | - |
| `world.groundQuery` | Ground Query | both | jobWorker | internal | call, observe, before, after | `-` | `world/GroundQuery` | - |
| `world.waterDispenserAdd` | Water Dispenser Add | both | jobWorker | internal | call | `-` | `world/WaterDispenserAdd` | - |
| `world.waterDispenserToggle` | Water Dispenser Toggle | both | jobWorker | internal | call | `-` | `world/WaterDispenserToggle` | - |
| `world.serverCursorSystem` | Server Cursor System | both | jobWorker | internal | observe, before, after | `-` | `world/ServerCursorSystem` | - |
| `ui.playStateUi` | Play State UI | client | clientMain | service | observe, before, after | `-` | `ui/PlayStateUi` | - |
| `markers.mapName` | Map Marker Name | client | clientMain | service | call, observe, before, after, override | `-` | `markers/MapName` | - |
| `ui.drawListImage` | Draw List Image | client | clientMain | service | call | `-` | `ui/MapTerrainQuad` | - |
| `ui.clipPush` | Push UI Clip Rectangle | client | clientMain | service | call | `-` | `ui/ClipPush` | - |
| `creatureFlight.writeVelocity` | Write Velocity Record | both | jobWorker | service | call | `-` | `creature-flight/WriteVelocityRecord` | - |
| `players.outsideZoneTick` | Outside Zone Tick | both | jobWorker | internal | observe, before, after | `-` | `players/OutsideZoneTick` | - |
| `players.equipmentVisibility` | Equipment Visibility | client | jobWorker | internal | observe, after, override | `-` | `players/EquipmentVisibility` | - |
| `vfx.fxPlay` | Play Effect | client | any | internal | call | `-` | `vfx/FxPlay` | - |
| `vfx.fxMove` | Move Effect | client | any | internal | call | `-` | `vfx/FxMove` | - |
| `combat.addToAttribute` | Add To Attribute | both | jobWorker | internal | call | `-` | `combat/AddToAttribute` | - |
| `players.writeAttributes` | Write Attributes | both | jobWorker | internal | call | `-` | `players/WriteAttributes` | - |
| `players.writeMotion` | Write Motion | both | jobWorker | internal | call | `-` | `players/WriteMotion` | - |
| `ui.hintDivider` | Hint Divider | client | clientMain | internal | call | `-` | `ui/HintDivider` | - |
| `ui.mapInput` | World Map Input | client | clientMain | internal | observe, before, override | `-` | `ui/MapInput` | - |
| `ui.mapCardTexts` | Map Card Texts | client | clientMain | internal | observe, before, after | `-` | `markers/TooltipTexts` | - |
| `ui.mapFilterMenu` | Map Filter Menu | client | clientMain | internal | observe, before, after, override | `-` | `ui/MapFilterMenu` | - |
| `ui.mapMarkerMenu` | Map Marker Menu | client | clientMain | internal | observe, before, after | `-` | `ui/MapMarkerMenu` | - |
| `markers.mapPlayers` | Map Player Markers | client | clientMain | internal | observe, before, after | `-` | `markers/MapPlayers` | - |
| `markers.mapPinDraw` | Map Pin Draw | client | clientMain | internal | observe, before, after, override | `-` | `markers/MapPinDraw` | - |
| `markers.mapPlateDraw` | Map Name Plate Draw | client | clientMain | internal | observe, before, after | `-` | `markers/MapPlateDraw` | - |
| `markers.typeRecord` | Map Marker Type Record | client | clientMain | internal | call, observe, after, override | `-` | `markers/TypeRecord` | - |
| `ui.frameSetSize` | UI Frame Set Size | client | clientMain | internal | call | `-` | `ui/FrameSetSize` | - |
| `ui.drawImageColour` | Draw Image In Colour | client | clientMain | internal | call, observe, before, after | `-` | `ui/DrawImageColour` | - |
| `ui.drawImageRef` | Draw Image By Reference | client | clientMain | internal | call | `-` | `ui/DrawImageRef` | - |
| `ui.errorRespond` | Error Window Respond | client | clientMain | internal | call | `-` | `ui/ErrorRespond` | - |
| `ui.focusGroupBegin` | Focus Group Begin | client | clientMain | internal | observe | `-` | `ui/FocusGroupBegin` | - |
| `ui.tileRowBegin` | Play Tile Row | client | clientMain | internal | observe | `-` | `ui/TileRowBegin` | - |
| `ui.postListWorlds` | List Saved Worlds | client | clientMain | internal | call | `-` | `ui/PostListWorlds` | - |
| `ui.postSelectCharacter` | Select Character | client | clientMain | internal | call | `-` | `emf/PostSelectCharacter` | - |
| `ui.postSelectWorld` | Select World | client | clientMain | internal | call | `-` | `emf/PostSelectWorld` | - |
| `ui.postSessionArea` | Set Session Mode | client | clientMain | internal | call | `-` | `emf/PostSessionArea` | - |
| `ui.postStart` | Start Play | client | clientMain | internal | call | `-` | `emf/PostStart` | - |
| `ui.postSaveSettings` | Save Menu Settings | client | clientMain | internal | call | `-` | `ui/PostSaveSettings` | - |
| `ui.playSelectTile` | Play Screen Tile | client | clientMain | internal | call | `-` | `ui/PlaySelectTile` | - |
| `ui.playSelectTileTexts` | Play Screen Tile Texts | client | clientMain | internal | call | `-` | `ui/PlaySelectTileTexts` | - |
| `ui.pushTextCommand` | Push Text Command | client | clientMain | internal | call | `-` | `ui/PushTextCommand` | - |
| `ui.closeServerBrowser` | Close Server Browser | client | clientMain | internal | call | `-` | `ui/CloseServerBrowser` | - |
| `ui.hudShroudTimer` | Shroud Timer Bar | client | clientMain | internal | observe | `-` | `ui/HudShroudTimer` | - |
| `players.travelRefusal` | Travel Refusal Mask | both | any | internal | call, observe, after | `-` | `players/TravelRefusal` | - |
| `world.shroudClear` | Shroud Sample Clear | both | jobWorker | internal | observe, after, override | `-` | `world/ShroudClear` | - |
| `players.jumpStep` | Jump Step | both | jobWorker | internal | observe | `-` | `players/JumpStep` | - |
| `players.terminalFallSpeed` | Terminal Fall Speed | both | jobWorker | internal | observe | `-` | `players/TerminalFallSpeed` | - |
| `players.buttonHeld` | Player Button Test | both | any | internal | call, observe | `-` | `players/ButtonHeld` | - |
| `abilities.abilityTest` | Ability Test | both | jobWorker | internal | observe | `-` | `abilities/AbilityTest` | - |
| `abilities.startSequence` | Start Sequence | both | jobWorker | internal | observe | `-` | `abilities/StartSequence` | - |
| `world.collectEvents` | Collect Events | both | jobWorker | internal | observe | `-` | `world/CollectEvents` | - |
| `world.entityComponent` | Entity Component | both | any | service | call | `-` | `items/ReadOtherImpl` | - |
| `world.guardedTeleportUpdate` | Teleport System | both | jobWorker | service | observe | `-` | `world/GuardedTeleportUpdate` | hold |
| `world.despawnCheck` | Despawn Check | both | jobWorker | service | observe | `-` | `world/DespawnCheck` | - |
| `render.outlineColour` | Outline Colour | client | render | service | observe, before, after, override | `-` | `outline/ColorConvert` | - |
| `camera.transform` | Player Camera Transform | client | any | service | observe, before, after | `-` | `rules/client.CameraTransform` | - |
| `render.view` | Render View | client | render | service | observe, before, after | `-` | `preview/InnerRender` | - |
| `render.viewCreate` | Render View Create | client | render | internal | call, observe, before, after | `-` | `render/ViewCreate` | - |
| `render.viewDestroy` | Render View Destroy | client | any | internal | call, observe, before | `-` | `render/ViewDestroy` | - |
| `render.viewUpdate` | Render View Update | client | render | internal | call | `-` | `render/ViewUpdate` | - |
| `render.sceneTick` | Render Scene Tick | client | render | internal | call, observe, before | `-` | `render/SceneTick` | - |
| `render.viewQuiet` | Render View Workers Idle | client | render | internal | call | `-` | `render/ViewQuiet` | - |
| `render.plantZones` | Plant Build Zones | client | render | internal | call | `-` | `render/PlantZones` | - |
| `render.sceneReady` | Render Scene Ready | client | render | internal | call | `-` | `render/SceneReady` | - |
| `render.sceneEnvironment` | Render Scene Environment | client | render | internal | call | `-` | `render/SceneEnvironment` | - |
| `render.sceneBind` | Render Scene Bind | client | any | internal | call, observe, before, after | `-` | `render/SceneBind` | - |
| `render.sceneCreate` | Render Scene State Create | client | render | internal | call, observe, before, after | `-` | `render/SceneStateCreate` | - |
| `render.renderScale` | Render Scale | client | render | internal | call, observe, before | `-` | `render/RenderScale` | - |
| `render.mipSolver` | Texture Detail Solver | client | jobWorker | internal | observe, after | `-` | `render/MipSolver` | - |
| `render.projectionDescription` | Projection Description | client | render | internal | call, observe, after | `-` | `render/ProjectionDescription` | - |
| `render.projectionMatrix` | Projection Matrix | both | any | internal | call, observe, after | `-` | `render/ProjectionMatrix` | - |
| `render.groupCreate` | Skeleton Group Create | client | render | internal | call | `-` | `render/GroupCreate` | - |
| `render.groupPose` | Skeleton Group Pose | client | render | internal | call | `-` | `anim/PoseSubmit` | - |
| `render.groupDestroy` | Skeleton Group Destroy | client | render | internal | call | `-` | `render/GroupDestroy` | - |
| `render.instanceFlag` | Render Instance Flag | client | any | internal | call | `-` | `visuals/SetUnanimated` | - |
| `render.skeletonSubmit` | Skeleton Pose Submit | client | render | internal | observe | `-` | `ownpose/Submit` | - |
| `render.brickTreeCreate` | Terrain Brick Tree Create | client | render | internal | call, observe, before, after | `-` | `render/BrickTreeCreate` | - |
| `render.brickTreeDestroy` | Terrain Brick Tree Destroy | client | any | internal | observe | `-` | `render/BrickTreeDestroy` | - |
| `render.fogTilesCreate` | Fog Tile Pool Create | client | clientMain | internal | observe, before | `-` | `render/FogTilesCreate` | - |
| `render.terrainRequest` | Terrain Request | both | any | internal | call | `-` | `render/TerrainRequest` | - |
| `render.terrainMarkDirty` | Terrain Mark Dirty | client | render | internal | observe | `-` | `render/TerrainMarkDirty` | - |
| `render.scopeBegin` | Render Scope Begin | client | render | internal | call | `-` | `render/ScopeBegin` | - |
| `render.scopePlan` | Render Scope Plan | client | render | internal | call | `-` | `render/ScopePlan` | - |
| `render.scopePlanImage` | Render Scope Plan Image | client | render | internal | call | `-` | `render/ScopePlanImage` | - |
| `render.scopeCommit` | Render Scope Commit | client | render | internal | call | `-` | `render/ScopeCommit` | - |
| `render.scopeEnd` | Render Scope End | client | render | internal | call | `-` | `render/ScopeEnd` | - |
| `render.ticketRelease` | Render Ticket Release | client | render | internal | call | `-` | `render/TicketRelease` | - |
| `render.passBegin` | Render Pass Begin | client | render | internal | call | `-` | `render/PassBegin` | - |
| `render.depthPassBegin` | Depth Pass Begin | client | render | internal | call | `-` | `render/DepthPassBegin` | - |
| `render.passEnd` | Render Pass End | client | render | internal | call | `-` | `render/PassEnd` | - |
| `render.copyImage` | Copy Image | client | render | internal | call | `-` | `render/CopyImage` | - |
| `render.mapVertices` | Map Vertices | client | render | internal | call | `-` | `render/MapVertices` | - |
| `render.uploadRange` | Upload Range | client | render | internal | call | `-` | `render/UploadRange` | - |
| `render.descriptorSet` | Descriptor Set | client | render | internal | call | `-` | `render/DescriptorSet` | - |
| `render.bindingLayoutCreate` | Binding Layout Create | client | render | internal | call | `-` | `render/BindingLayoutCreate` | - |
| `render.bindingLayoutRelease` | Binding Layout Release | client | render | internal | call | `-` | `render/BindingLayoutRelease` | - |
| `render.vertexLayoutCreate` | Vertex Layout Create | client | render | internal | call | `-` | `render/VertexLayoutCreate` | - |
| `render.meshBuffer` | Mesh Buffer | client | render | internal | call | `-` | `render/MeshBuffer` | - |
| `render.meshLayoutCreate` | Mesh Pipeline Layout Create | client | render | internal | call | `-` | `render/MeshLayoutCreate` | - |
| `render.meshPipelineCreate` | Mesh Pipeline Create | client | render | internal | call | `-` | `render/MeshPipelineCreate` | - |
| `render.meshObjectRelease` | Mesh Graphics Object Release | client | render | internal | call | `-` | `render/MeshObjectRelease` | - |
| `render.frameStampsReset` | Frame Stamps Reset | client | render | internal | before | `-` | `render/FrameStampsReset` | - |
| `render.graphClose` | Render Graph Owner Closing | client | any | internal | before | `-` | `render/GraphClose` | - |
| `render.meshDepth` | Current Scene Depth | client | render | internal | call | `-` | `render/MeshDepth` | - |
| `render.markerBegin` | Render Marker Begin | client | render | internal | call | `-` | `render/MarkerBegin` | - |
| `render.markerEnd` | Render Marker End | client | render | internal | call | `-` | `render/MarkerEnd` | - |
| `render.importImage` | Import Image | client | any | internal | call | `-` | `render/ImportImage` | - |
| `render.downloadCreate` | Image Download Create | client | render | internal | call | `-` | `render/DownloadCreate` | - |
| `render.downloadImage` | Image Download | client | render | internal | call | `-` | `render/DownloadImage` | - |
| `render.downloadPop` | Image Download Pop | client | render | internal | call | `-` | `render/DownloadPop` | - |
| `render.downloadDestroy` | Image Download Destroy | client | render | internal | call | `-` | `render/DownloadDestroy` | - |
| `render.shaderModuleCreate` | Shader Module Create | client | any | internal | observe, before, after | `-` | `render/ShaderModuleCreate` | - |
| `render.pipelineShaderCreate` | Pipeline Shader Create | client | any | internal | observe, before, after | `-` | `render/PipelineShaderCreate` | - |
| `render.memoryAllocate` | Render Memory Allocate | both | any | internal | call, observe, after | `-` | `render/MemoryAllocateStrict` | - |
| `build.tlsfAllocate` | Pool Allocate | both | any | service | observe, after | `-` | `build/TlsfAllocatorAllocInternal` | - |
| `core.taskSystemCreate` | Task System Create | both | any | internal | observe, before | `-` | `core/TaskSystemCreate` | - |
| `ui.meshAllocate` | UI Mesh Allocate | client | clientMain | internal | call | `-` | `ui/MeshAllocate` | - |
| `ui.meshSubmit` | UI Mesh Submit | client | clientMain | internal | call | `-` | `ui/MeshSubmit` | - |
| `ui.opacityPop` | UI Opacity Pop | client | clientMain | internal | call | `-` | `ui/OpacityPop` | - |
| `ui.clipPop` | Pop UI Clip Rectangle | client | clientMain | service | call | `-` | `ui/ClipPop` | - |
| `world.actorRotation` | Actor Rotation | both | jobWorker | internal | taps only | `-` | `world/ActorRotationSystem` | - |
| `items.areaDepositTrigger` | Area Deposit Trigger | both | jobWorker | internal | taps only | `-` | `items/AreaDepositTriggerSystem` | - |
| `players.controlLocomotion` | Control Locomotion | both | jobWorker | internal | taps only | `-` | `players/ControlLocomotionSystem` | - |
| `world.locomotionImpulse` | Locomotion Impulse | both | jobWorker | internal | taps only | `-` | `world/LocomotionImpulseSystem` | - |
| `items.lootSourceInventory` | Loot Source Inventory | both | jobWorker | internal | taps only | `-` | `items/LootSourceInventory` | - |
| `render.bufferFill` | Buffer Range Fill | client | render | internal | taps only | `-` | `render/BufferFill` | - |
| `render.cullPixelScale` | Cull Pixel Scale | client | any | internal | taps only | `-` | `render/CullPixelScale` | - |
| `render.cullViewCopy` | Cull View Copy | client | any | internal | taps only | `-` | `render/CullViewCopy` | - |
| `render.sceneInstanceTransform` | Scene Instance Transform | client | any | internal | taps only | `-` | `body/InstanceSetTransformsThunk` | - |
| `render.matrixClear` | Matrix Clear | client | any | internal | taps only | `-` | `render/MatrixClear` | - |
| `render.vfxPass` | Effect Pass | client | render | internal | taps only | `-` | `render/VfxPass` | - |
| `client.inputDigital` | Input Buttons | client | clientMain | internal | taps only | `-` | `client/InputDigital` | - |
| `players.isLocalPlayer` | Is Local Player | client | any | internal | taps only | `-` | `IsLocalPlayer` | - |
| `combat.graphNodeEval` | Animation Graph Node Evaluator | client | jobWorker | internal | taps only | `-` | `combat/GraphNodeEval` | - |
| `render.perspectiveProjection` | Perspective Projection | client | any | internal | taps only | `-` | `render/PerspectiveProjection` | - |
| `build.voxelReadBatch` | Voxel Region Read Batch | client | jobWorker | internal | taps only | `-` | `build/VoxelReadBatch` | - |
| `render.sceneMesher` | Scene Mesher | client | render | internal | observe, before, after, override | `-` | `render/SceneMesher` | - |
| `render.brickFocus` | Brick Detail Focus | client | render | internal | observe, before, after, override | `-` | `render/BrickFocus` | - |
| `render.waterRaster` | Water Raster Pass | client | render | internal | observe, before, after, override | `-` | `render/WaterRaster` | - |
| `render.preWater` | Pre Water Pass | client | render | internal | observe, before, after, override | `-` | `render/PreWater` | - |
| `render.glowPre` | Glow Preparation Pass | client | render | internal | observe, before, after, override | `-` | `render/GlowPre` | - |
| `render.veinProcess` | Mesher Surface Processing | client | render | internal | observe, before, after, override | `-` | `render/VeinProcess` | - |
| `render.hideThreshold` | Hide Threshold | client | render | internal | observe, before, after, override | `-` | `render/HideThreshold` | - |
| `render.viewCulling` | View Culling Setup | client | render | internal | taps only | `-` | `render/ViewCulling` | - |
| `render.sceneDraw` | Scene Draw | client | render | internal | taps only | `-` | `preview/SceneRender` | - |
| `vfx.effectTick` | Effect Frame Tick | client | render | internal | observe, before, after, override | `-` | `vfx/EffectTick` | - |
| `render.viewSetup` | View Projection Setup | client | any | internal | taps only | `-` | `render/ViewSetup` | - |
| `build.voxelMeshJob` | Voxel Mesh Job | client | jobWorker | internal | taps only | `-` | `build/VoxelMeshJob` | - |
| `client.cursorEntity` | Cursor Entity System | client | jobWorker | internal | taps only | `-` | `client/CursorEntitySystem` | - |
| `client.interactionToggle` | Interaction Toggle System | client | jobWorker | internal | taps only | `-` | `client/InteractionToggleSystem` | - |
| `camera.playerTransform` | Player Camera System | client | jobWorker | internal | taps only | `-` | `camera/PlayerCameraSystem` | - |
| `players.useInteraction` | Player Use Interaction | client | jobWorker | internal | taps only | `-` | `players/UseInteraction` | - |
| `combat.rangedAimSnap` | Ranged Aim Snap System | client | jobWorker | internal | taps only | `-` | `combat/RangedAimSnapSystem` | - |
| `world.renderTransformLerp` | Render Transform Smoothing | client | jobWorker | internal | taps only | `-` | `world/LerpRenderTransformSystem` | - |
| `visuals.moveModel` | Model Movement System | client | jobWorker | internal | taps only | `-` | `visuals/MoveModelSystem` | - |
| `visuals.renderTransform` | Render Transform System | client | jobWorker | internal | taps only | `-` | `visuals/RenderTransformSystem` | - |
| `visuals.staticRenderModel` | Static Render Model System | client | jobWorker | internal | taps only | `-` | `visuals/StaticRenderModelSystem` | - |
| `ui.possibleInteractions` | Possible Interactions System | client | jobWorker | internal | taps only | `-` | `ui/PossibleInteractionsSystem` | - |
| `visuals.animationPose` | Animation Pose System | client | jobWorker | internal | taps only | `-` | `visuals/AnimationPoseSystem` | - |
| `ui.dataUpdate` | UI Data System | client | jobWorker | internal | taps only | `-` | `ui/UpdateDataSystem` | - |
| `client.inputSample` | Input Sample | client | clientMain | internal | taps only | `-` | `client/InputSample` | - |
| `ui.entityScreenMarkers` | Entity Screen Markers | client | clientMain | internal | taps only | `-` | `ui/EntityScreenMarkers` | - |
| `render.graphFrameView` | Frame Graph View | client | render | internal | taps only | `-` | `render/GraphFrameView` | - |
| `camera.viewRecordRefresh` | View Record Refresh | client | any | internal | taps only | `-` | `camera/ViewRecordRefresh` | - |
| `camera.viewRecordRead` | View Record Read | client | any | internal | taps only | `-` | `camera/ViewRecordRead` | - |
| `ui.airborneHints` | Airborne Action Hints | client | clientMain | internal | taps only | `-` | `ui/AirborneHints` | - |
| `ui.collectionMenu` | Collection Menu | client | clientMain | internal | taps only | `-` | `ui/CollectionMenu` | - |
| `ui.survivalMeters` | Survival Meters | client | clientMain | internal | taps only | `-` | `ui/SurvivalMeters` | - |
| `ui.itemDetailFooter` | Item Detail Footer | client | clientMain | internal | taps only | `-` | `ui/ItemDetailFooter` | - |
| `ui.travelPrompt` | Travel Prompt | client | clientMain | internal | taps only | `-` | `ui/TravelPrompt` | - |
| `ui.loreMenu` | Lore Menu | client | clientMain | internal | taps only | `-` | `ui/LoreMenu` | - |
| `ui.mainMenu` | Main Menu | client | clientMain | internal | taps only | `-` | `ui/PregameMainMenu` | - |
| `ui.mapControlHints` | Map Control Hints | client | clientMain | internal | taps only | `-` | `ui/MapControlHints` | - |
| `ui.mapTravelNote` | Map Travel Note | client | clientMain | internal | taps only | `-` | `ui/MapTravelNote` | - |
| `ui.materialCatalog` | Material Catalog | client | clientMain | internal | taps only | `-` | `ui/MaterialCatalog` | - |
| `ui.playSelectMenu` | Play Menu | client | clientMain | internal | taps only | `-` | `ui/PlaySelectMenu` | - |
| `ui.savedWorldInspector` | Saved World Inspector | client | clientMain | internal | taps only | `-` | `ui/SavedWorldInspector` | - |
| `ui.textInputDialog` | Text Input Dialog | client | clientMain | internal | call, before, after | `-` | `ui/TextInputDialog` | - |
| `players.localTravelRefusal` | Local Travel Refusal | client | clientMain | internal | taps only | `-` | `players/LocalTravelRefusal` | - |
| `world.travelChecks` | World: Travel Checks | both | jobWorker | internal | taps only | `world.travel_rules` | `world/TravelGateRet` | gate, stateTest |
| `world.travelCasts` | World: Travel Casts | both | jobWorker | internal | taps only | `world.travel_casts` | `world/TravelAsk` | ask, started, passEnd |
| `client.cursor` | Cursor System | client | jobWorker | internal | taps only | `-` | `client/CursorSystem` | - |
| `items.actionbarSetup` | Action Bar Setup System | both | jobWorker | internal | taps only | `-` | `items/ActionbarSetupSystem` | - |
| `visuals.collectionModels` | Collection Models System | client | jobWorker | internal | taps only | `-` | `visuals/CollectionModelsSystem` | - |
| `items.inventorySetup` | Inventory Setup System | both | jobWorker | internal | taps only | `-` | `items/InventorySetupSystem` | - |
| `items.inventorySetupInit` | Inventory Setup Init System | both | jobWorker | internal | taps only | `-` | `items/InventorySetupInitSystem` | - |
| `ui.unlockedRecipes` | Unlocked Recipes UI System | client | jobWorker | internal | taps only | `-` | `ui/UnlockedRecipesSystem` | - |
| `ui.adaptiveTriggers` | Player Adaptive Triggers | client | clientMain | service | observe | `ui.pad_triggers.game` | `triggers/AdaptiveTriggers` | picked |
| `ui.settingOptionBool` | Setting Option Widget (Bool) | client | clientMain | internal | call | `ui.native_pass.option` | `ui/SettingOptionBool` | - |
| `ui.playStateUiOpacity` | Play State UI Opacity Scope | client | clientMain | internal | taps only | `ui.game_hud_play_hide` | `ui/PlayStateUiOpacity` | opacity |
| `gameplay.offerDistance` | Interaction Offer Distance | both | jobWorker | internal | after | `gameplay.offer_reach` | `gameplay/OfferDistance` | - |
| `world.shroudSet` | Set Shroud Patch | both | any | internal | call, observe | `-` | `world/ShroudSet` | - |
| `world.shroudUpdate` | Update Shroud Mapping | both | any | internal | observe | `-` | `world/ShroudUpdate` | - |
| `saves.checkHeader` | Check Save Header | both | any | internal | observe | `-` | `saves/CheckHeader` | - |
| `saves.start` | Start Save | both | any | internal | observe | `-` | `saves/Start` | - |
| `saves.writePiece` | Write Placed Piece | both | any | internal | call, override | `saves.furniture_layout` | `saves/WritePiece` | - |
| `build.tilePoll` | Poll Tile Read | both | any | internal | observe | `-` | `build/TilePoll` | - |
| `build.tileReads` | Finished Tile Reads | both | any | internal | taps only | `-` | `build/TileReads` | - |
| `render.fogUpdate` | Fog Update | client | render | internal | taps only | `-` | `fog/client.FogUpdate` | - |
| `render.sceneLevelUpdate` | Scene Level Update | client | render | internal | taps only | `-` | `render/SceneLevelUpdate` | - |
| `render.fogModelLoad` | Load Fog Model | client | render | internal | observe | `-` | `render/FogModelLoad` | - |
| `render.fogModelUpdate` | Update Fog Models | client | render | internal | observe | `-` | `render/FogModelUpdate` | - |
| `ui.mapPictureJob` | Map Picture Loading Job | client | jobWorker | internal | taps only | `-` | `ui/MapPictureJob` | - |
| `ui.mapPictureCopy` | Copy Map Picture | client | jobWorker | internal | observe | `-` | `ui/MapPictureCopy` | - |
| `ui.mapPicture` | Map Picture | client | clientMain | internal | observe | `-` | `ui/MapPicture` | - |
| `ui.hudShroudMessage` | Shroud Message | client | clientMain | internal | observe | `-` | `ui/HudShroudMessage` | - |
| `ui.shroudSounds` | Shroud Sounds | client | clientMain | internal | taps only | `-` | `ui/ShroudSounds` | - |
| `ui.playSoundPaused` | Play Sound with Delay | client | clientMain | internal | observe | `-` | `ui/PlaySoundPaused` | - |
| `quests.playerHas` | Test Player Knowledge | both | any | internal | call, observe | `-` | `quests/PlayerHas` | - |
| `assets.resourceGet` | Hold Loaded Resource | both | any | internal | call, observe | `-` | `assets/ResourceGet` | - |
| `assets.resourceRelease` | Release Resource | both | any | internal | call, observe | `-` | `assets/ResourceRelease` | - |
| `ui.pinEditor` | Pin Name Editor | client | clientMain | internal | observe | `-` | `ui/PinEditor` | - |
| `ui.altarRename` | Rename Flame Altar | client | clientMain | internal | call, observe | `-` | `ui/AltarRename` | - |
| `ui.lootHud` | Loot Window | client | clientMain | internal | taps only | `-` | `ui/LootHud` | - |
| `ui.itemView` | Item View | client | clientMain | internal | observe | `-` | `ui/ItemView` | - |
| `world.shroudStep` | World Shroud Step | both | serverTick | internal | taps only | `-` | `world/ShroudStep` | - |
| `world.shroudCreate` | Create Shroud Mapping | both | any | internal | taps only | `-` | `world/ShroudCreate` | - |
| `world.shroudClientStep` | Client Shroud Step | client | clientMain | internal | taps only | `-` | `world/ShroudClientStep` | - |
| `world.shroudRootGone` | World Shroud Root Gone | both | jobWorker | internal | taps only | `-` | `world/ShroudRootGone` | - |
| `world.shroudClientRootGone` | Client Shroud Root Gone | client | jobWorker | internal | taps only | `-` | `world/ShroudClientRootGone` | - |
| `render.primaryFrame` | Primary Frame | client | render | internal | taps only | `-` | `render/PrimaryFrame` | - |
| `world.recordTemplatePart` | Read a Record's Template Part | both | any | internal | taps only | `-` | `world/RecordTemplatePart` | - |
| `world.recordPart` | Read a Record's Part | both | any | internal | taps only | `-` | `world/RecordPart` | - |
| `gameplay.inventoryActions` | Gameplay: Inventory Actions | both | jobWorker | internal | taps only | `-` | `gameplay/InventoryActions` | upgradeStorage, upgradePaid |
| `items.spawnRandomLoot` | Put a Loose Item on the Ground | both | jobWorker | internal | call | `items.gathering` | `gather/SpawnLoot` | - |
| `world.jobCommandBuffer` | Read a Program's Command Buffer | both | jobWorker | internal | call | `-` | `world/JobCmdBuf` | - |
| `visuals.chainUpdate` | Swinging Line Update | client | jobWorker | internal | observe, after | `visuals.line_wind` | `models/ChainUpdate` | - |
| `visuals.chainWindDirect` | Swinging Line Wind: Pool | client | jobWorker | internal | call | `visuals.line_wind` | `models/ChainWindDirect` | - |
| `visuals.chainWindQueued` | Swinging Line Wind: Queue | client | jobWorker | internal | call | `visuals.line_wind` | `models/ChainWindQueued` | - |
| `visuals.breezeDirection` | Breeze Direction | client | any | internal | call | `visuals.line_wind` | `models/BreezeDirection` | - |

## Signatures and taps

### `ui.gameUiFrame`

Client per-frame game UI update pass (native/services/ui/game.cpp). Runs on the client main UI thread once per frame.

- Stable id: `0x00360001`
- Symbol: `ui/GameUiFrame` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: uiSystem: opaquePtr (rcx), arg2: opaquePtr (rdx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `slotLoaded` | `preview/UiSlotHook` | observe | no | `ui.character_preview_backend` | uiSlot:opaquePtr (rcx) | - |
| `confirmInsert` | `ui/ConfirmFrameInsert` | observe | no | `-` | - | - |
| `screenBegin` | `ui/NativeScreenBegin` | observe | no | `-` | - | - |

### `ui.recordFrame`

Client render-frame recording entry (native/services/ui/character_preview.cpp). Mid-hooked via taps at entry and +0x5ef so stack arguments are never disturbed.

- Stable id: `0x00360002`
- Symbol: `preview/RecordFrame` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: application: opaquePtr (rcx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `entry` | `preview/RecordFrame` | observe | no | `-` | application:opaquePtr (rcx) | - |
| `recordHook` | `preview/RecordHook` | observe | no | `-` | optionsSlot:opaquePtr (r14), frameBase:opaquePtr (rbp) | - |

### `ui.dispatchCommand`

Dispatches a client UI inventory or equipment command packet to the game client (native/services/items/client_items.cpp).

- Stable id: `0x00360003`
- Symbol: `clientitems/UiDispatch` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: client: opaquePtr (rcx), cmd: opaquePtr (rdx)
- Returns: `void`

### `ui.commandLoop`

Per-frame client UI command pump entered on the main thread (native/services/items/client_items.cpp).

- Stable id: `0x00360004`
- Symbol: `clientitems/UiCommandLoop` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: application: opaquePtr (rcx)
- Returns: `void`

### `items.equipItem`

Equips an item from an inventory slot into a keen::EquipmentSlot inside an inventory transaction (native/services/items/engine.h).

- Stable id: `0x00360005`
- Symbol: `items/EquipItem` (both, jobWorker, win64)
- Stability: advanced; capability: `-`
- Parameters: resultOut: sretPtr (rcx), tx: opaquePtr (rdx), fromSlot: slotId (r8), equipSlot: enum:keen::EquipmentSlot (r9b)
- Returns: `opaquePtr`

### `combat.applyDamage`

Scope anchor for the game's damage computation (native/services/combat/damage.cpp). Observed through six checked read-only mid-function taps.

- Stable id: `0x00360006`
- Symbol: `combat/ApplyDamage` (both, jobWorker, win64)
- Stability: service; capability: `combat.damage_calc`
- Parameters: resultOut: sretPtr (rcx), args: opaquePtr (rdx), ctx: opaquePtr (r8)
- Returns: `opaquePtr`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `damageRaw` | `combat/DamageRaw` | observe | yes | `combat.damage_calc` | rawSum:s32 (eax), frameBase:opaquePtr (rbp) | - |
| `damageHit` | `combat/DamageHit` | observe | yes | `combat.damage_calc` | hitSum:s32 (eax), frameBase:opaquePtr (rbp), critChance:f32 (xmm11), critFactor:f32 (xmm13), weaponScale:f32 (xmm14), statScale:f32 (xmm15) | - |
| `damageTarget` | `combat/DamageTarget` | observe | yes | `combat.damage_calc` | frameBase:opaquePtr (rbp) | - |
| `damageFinal` | `combat/DamageFinal` | observe | yes | `combat.damage_calc` | finalSum:s32 (eax), frameBase:opaquePtr (rbp), stackPtr:opaquePtr (rsp), attacker:entityId (r12d), target:entityId (r15d), attackCategory:u8 (sil) | - |
| `damageQueued` | `combat/DamageQueued` | observe | yes | `combat.damage_calc` | hitRecord:opaquePtr (rax), frameBase:opaquePtr (rbp) | - |
| `damageQueuedFallback` | `combat/DamageQueuedFallback` | observe | yes | `combat.damage_calc` | hitRecord:opaquePtr (rax), frameBase:opaquePtr (rbp) | - |

### `world.getComponent`

Reads an ECS component slice (ptr + size via sret in RCX) for an entity by component type hash.

- Stable id: `0x00360007`
- Symbol: `GetComponent` (both, any, win64)
- Stability: advanced; capability: `-`
- Parameters: resultOut: sretPtr (rcx), world: opaquePtr (rdx), typeHash: u32 (r8d), entity: entityId (r9d)
- Returns: `opaquePtr`

### `world.getTemplateComponent`

Returns a pointer to an entity's immutable template component by type hash.

- Stable id: `0x00360008`
- Symbol: `GetTemplateComponent` (both, any, win64)
- Stability: advanced; capability: `-`
- Parameters: world: opaquePtr (rcx), typeHash: u32 (edx), entityId: entityId (r8d)
- Returns: `opaquePtr`

### `world.getEntityTransform`

Returns a pointer to an entity's world transform.

- Stable id: `0x00360009`
- Symbol: `GetEntityTransform` (both, any, win64)
- Stability: advanced; capability: `-`
- Parameters: world: opaquePtr (rcx), entityId: entityId (edx)
- Returns: `constPtr:keen::WorldTransform`

### `ui.scrollLayoutBegin`

Opens a native UI scroll-view layout scope.

- Stable id: `0x0036000a`
- Symbol: `ui/ScrollLayoutBegin` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: layout: opaquePtr (rcx), kind: u8 (dl), state: opaquePtr (r8), extra: opaquePtr (r9), params: opaquePtr (stack0)
- Returns: `void`

### `ui.scrollLayoutEnd`

Closes an open native UI scroll-view layout scope.

- Stable id: `0x0036000b`
- Symbol: `ui/ScrollLayoutEnd` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: layout: opaquePtr (rcx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `inputTarget` | `ui/ScrollLayoutInputTarget` | modify | yes | `ui.backpack_scroll` | layout:opaquePtr (rdi), inputFrame:opaquePtr (rbx) | inputFrame:opaquePtr (rbx) |
| `wheelTarget` | `ui/ScrollLayoutWheelTarget` | modify | yes | `ui.backpack_scroll` | layout:opaquePtr (rdi), wheelNode:opaquePtr (rdx) | wheelNode:opaquePtr (rdx) |

### `ui.scrollLayoutSpeed`

Reads the wheel scroll speed of an active native UI scroll layout.

- Stable id: `0x0036000c`
- Symbol: `ui/ScrollLayoutSpeed` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: layout: opaquePtr (rcx)
- Returns: `f32`

### `ui.scrollLayoutSetSpeed`

Sets the wheel scroll speed of an active native UI scroll layout.

- Stable id: `0x0036000d`
- Symbol: `ui/ScrollLayoutSetSpeed` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: layout: opaquePtr (rcx), speed: f32 (xmm1)
- Returns: `void`

### `ui.scrollInputEval`

Evaluates mouse-wheel and right-stick scroll input for one scroll layout's outer node from its ScrollParams; Kiln's backpack scroll passes a local copy of the params with global focus cleared on dual-pane transfer windows so each pane scrolls only under the cursor.

- Stable id: `0x00360235`
- Symbol: `ui/ScrollInputEval` (client, clientMain, win64)
- Stability: internal; capability: `ui.backpack_scroll`
- Parameters: outerNode: opaquePtr (rcx), params: opaquePtr (rdx), isVertical: u8 (r8b)
- Returns: `f32`

### `ui.scrollGamepadActive`

Reports whether the game's UI app is in gamepad input mode (non-zero) rather than mouse and keyboard.

- Stable id: `0x00360236`
- Symbol: `ui/ScrollGamepadActive` (client, clientMain, win64)
- Stability: internal; capability: `ui.backpack_scroll`
- Parameters: uiApp: opaquePtr (rcx)
- Returns: `u8`

### `ui.scrollParamsInit`

Initializes a ScrollParams descriptor to game defaults.

- Stable id: `0x0036000e`
- Symbol: `ui/ScrollParamsInit` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: params: opaquePtr (rcx)
- Returns: `opaquePtr`

### `ui.scrollbarParamsInit`

Initializes a ScrollbarParams descriptor to game defaults.

- Stable id: `0x0036000f`
- Symbol: `ui/ScrollbarParamsInit` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: bar: opaquePtr (rcx)
- Returns: `opaquePtr`

### `ui.frameState`

Allocates or looks up persistent UI frame state keyed by node and hash.

- Stable id: `0x00360010`
- Symbol: `ui/UiFrameState` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: node: opaquePtr (rcx), hash: u64 (rdx), size: u32 (r8d), ctor: opaquePtr (r9), flag: u32 (stack0)
- Returns: `opaquePtr`

### `ui.stateNop`

No-op state constructor callback passed to ui/UiFrameState.

- Stable id: `0x00360011`
- Symbol: `ui/UiStateNop` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: state: opaquePtr (rcx)
- Returns: `void`

### `ui.stateIsNew`

Returns whether a persistent UI state object was freshly created this frame.

- Stable id: `0x00360012`
- Symbol: `ui/UiStateIsNew` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: state: opaquePtr (rcx)
- Returns: `bool`

### `ui.vstack`

Begins a vertical stack container layout builder.

- Stable id: `0x00360013`
- Symbol: `ui/UiVStack` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: builder: opaquePtr (rcx), spacing: f32 (xmm1)
- Returns: `opaquePtr`

### `ui.childFrame`

Begins a native UI child frame container.

- Stable id: `0x00360014`
- Symbol: `ui/UiChildFrame` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: frame: opaquePtr (rcx), id: u64 (rdx)
- Returns: `opaquePtr`

### `ui.frameEnd`

Ends an open native UI frame/stack builder scope.

- Stable id: `0x00360015`
- Symbol: `ui/UiFrameEnd` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: builder: opaquePtr (rcx)
- Returns: `void`

### `ui.plate`

Draws the dark background plate for a HUD XP-column child frame.

- Stable id: `0x00360016`
- Symbol: `ui/UiPlate` (client, clientMain, win64)
- Stability: internal; capability: `ui.hud.lines`
- Parameters: frame: opaquePtr (rcx)
- Returns: `void`

### `ui.nodeAlign`

Sets a native UI node's 2-byte alignment pair {horizontal, vertical}.

- Stable id: `0x00360017`
- Symbol: `ui/UiNodeAlign` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: node: opaquePtr (rcx), align: constOpaquePtr (rdx)
- Returns: `void`

### `ui.nodeSize`

Sets a native UI node's size mode pair {width, height} passed as two f32s packed into RDX.

- Stable id: `0x00360018`
- Symbol: `ui/UiNodeSize` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: node: opaquePtr (rcx), sizePacked: u64 (rdx)
- Returns: `void`

### `ui.nodeMargins`

Sets a native UI node's 16-byte float[4] margins.

- Stable id: `0x00360019`
- Symbol: `ui/UiNodeMargins` (client, clientMain, win64)
- Stability: internal; capability: `ui.hud.lines`
- Parameters: node: opaquePtr (rcx), margins: constOpaquePtr (rdx)
- Returns: `void`

### `ui.nodeRect`

Returns a pointer to the laid-out float[4] rectangle of a native UI node.

- Stable id: `0x0036001a`
- Symbol: `ui/UiNodeRect` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: node: opaquePtr (rcx)
- Returns: `constOpaquePtr`

### `ui.nodeFixedHeight`

Sets a fixed vertical pixel/UI-unit height on a native UI layout node.

- Stable id: `0x0036001b`
- Symbol: `ui/BackpackNodeFixedHeight` (client, clientMain, win64)
- Stability: internal; capability: `ui.backpack_scroll`
- Parameters: node: opaquePtr (rcx), height: f32 (xmm1)
- Returns: `void`

### `ui.nodeFixedWidth`

Sets a fixed horizontal width on a native UI layout node (used by altar screen value rows).

- Stable id: `0x0036001c`
- Symbol: `ui/screen_rows.FlameAltar.ValueWidth` (client, clientMain, win64)
- Stability: internal; capability: `ui.screen_rows.FlameAltar`
- Parameters: node: opaquePtr (rcx), width: f32 (xmm1)
- Returns: `void`

### `ui.screenValueRow`

Draws a native label/value stat row on an altar screen.

- Stable id: `0x0036001d`
- Symbol: `ui/screen_rows.FlameAltar.ValueRow` (client, clientMain, win64)
- Stability: internal; capability: `ui.screen_rows.FlameAltar`
- Parameters: label: constOpaquePtr (rcx), value: constOpaquePtr (rdx), next: constOpaquePtr (r8)
- Returns: `void`

### `ui.nativeTextLine`

Constructs a native UI text line object from a GameText view and style descriptor.

- Stable id: `0x0036001e`
- Symbol: `ui/NativeTextLine` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: out: sretPtr (rcx), text: constOpaquePtr (rdx), style: constOpaquePtr (r8), mode: u32 (r9d)
- Returns: `opaquePtr`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `body` | `ui/NativeTextLineBody` | observe | no | `ui.item_detail` | textView:constOpaquePtr (rbx) | - |

### `ui.nativeTextLayout`

Lays out a borrowed GameText view with the current UI font and constraints. Read the returned layout immediately on the UI thread.

- Stable id: `0x003604fe`
- Symbol: `ui/NativeTextLayout` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: uiRoot: opaquePtr (rcx), text: constOpaquePtr (rdx), options: constOpaquePtr (r8)
- Returns: `opaquePtr`

### `ui.nativeTextDraw`

Emits a constructed native UI text line object into the active layout.

- Stable id: `0x0036001f`
- Symbol: `ui/NativeTextDraw` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: textObj: opaquePtr (rcx)
- Returns: `void`

### `ui.mainMenuFooter`

Draws the client main menu version/footer overlay; Kiln runs a relocated code-cloned copy to substitute the build-version line.

- Stable id: `0x00360020`
- Symbol: `ui/MainMenuFooter` (client, clientMain, win64)
- Stability: internal; capability: `ui.menu_footer`
- Parameters: none
- Returns: `void`

### `ui.preGameGoTo`

Switches the active PreGame menu page.

- Stable id: `0x00360021`
- Symbol: `ui/PreGameGoTo` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: pregame: opaquePtr (rcx), page: s32 (edx)
- Returns: `void`

### `ui.playSound`

Plays a native UI sound effect through the UI audio context.

- Stable id: `0x00360022`
- Symbol: `ui/UiPlaySound` (client, clientMain, win64)
- Stability: internal; capability: `ui.menu_page_sound`
- Parameters: ctx: opaquePtr (rcx), sound: constOpaquePtr (rdx)
- Returns: `void`

### `ui.preGameCredits`

Renders the PreGame credits page; overridden by Kiln when hosting a custom mod menu page (verified via caller() == ui/PreGameCreditsRet).

- Stable id: `0x00360023`
- Symbol: `ui/PreGameCredits` (client, clientMain, win64)
- Stability: internal; capability: `ui.menu_page`
- Parameters: none
- Returns: `bool`

### `ui.popupWindowBegin`

Begins a native popup context menu window; Kiln tracks open popups post-call.

- Stable id: `0x00360024`
- Symbol: `ui/PopupWindowBegin` (client, clientMain, win64)
- Stability: internal; capability: `ui.popups`
- Parameters: frame: opaquePtr (rcx), closed: opaquePtr (rdx), params: opaquePtr (r8), name: opaquePtr (r9)
- Returns: `opaquePtr`

### `ui.itemViewerWindow`

Draws the game's floating item tooltip beside a hovered or focused slot (chest-style transfer windows, the Character equipment screen). Scope anchor for its place tap: Kiln leaves out Ui.Inventory marks under the tooltip (GitHub issue 360).

- Stable id: `0x0036028a`
- Symbol: `ui/ItemViewerWindow` (client, clientMain, win64)
- Stability: internal; capability: `ui.item_viewer_popup`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `place` | `ui/ItemViewerPlace` | observe | yes | `ui.item_viewer_popup` | node:constOpaquePtr (rcx), position:u64 (rdx) | - |

### `ui.mainMenuEntry`

Draws one main menu button entry and returns whether it was activated; Kiln injects mod menu buttons before the Settings entry (caller checked against MainMenuSettingsA/B).

- Stable id: `0x00360025`
- Symbol: `ui/MainMenuEntry` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: state: opaquePtr (rcx), desc: constOpaquePtr (rdx)
- Returns: `bool`

### `ui.systemMenuEntry`

Draws a standard menu button entry and returns whether it was clicked; hooked in System Menu (caller checked against SystemMenuSettings) and called by chest/altar screen rows.

- Stable id: `0x00360026`
- Symbol: `ui/SystemMenuEntry` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: text: constOpaquePtr (rcx), flags: u8 (dl), attention: u8 (r8b)
- Returns: `bool`

### `ui.craftingMenu`

Builds the active crafting menu frame; Kiln tracks active crafting station entity and category.

- Stable id: `0x00360027`
- Symbol: `ui/CraftingMenu` (client, clientMain, win64)
- Stability: service; capability: `ui.crafting`
- Parameters: packed: u64 (rcx), select: s32 (edx)
- Returns: `opaquePtr`

### `chat.chatLogAdd`

Appends a line to the game's chat log buffer. In UI chat_log.cpp, hooked at priority -100 to observe accepted lines after chat/EMF filters.

- Stable id: `0x00360028`
- Symbol: `chat/ChatLogAdd` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: resultOut: sretPtr (rcx), chatSystem: opaquePtr (rdx), type: u8 (r8b), text: constOpaquePtr (r9), tag1: u32 (stack0), tag2: u32 (stack1), connection: u32 (stack2), account: u64 (stack3), time: constOpaquePtr (stack4)
- Returns: `opaquePtr`

### `chat.textInputProcess`

Processes one frame of a native text input widget; caller matched against HudInputReturn and SocialInputReturn to identify chat fields.

- Stable id: `0x00360029`
- Symbol: `chatui/TextInputProcess` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: widget: opaquePtr (rcx), resultOut: opaquePtr (rdx), label: constOpaquePtr (r8), mode: u32 (r9d)
- Returns: `opaquePtr`

### `chat.textInputState`

Fetches the persistent editor state block for a native text input widget.

- Stable id: `0x0036002a`
- Symbol: `chatui/TextInputState` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: widget: opaquePtr (rcx), hash: u64 (rdx), flag: u32 (r8d)
- Returns: `opaquePtr`

### `chat.editSetText`

Replaces the text buffer of a native text editor widget (used by chat history and Tab completion).

- Stable id: `0x0036002b`
- Symbol: `chatui/EditSetText` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: resultOut: sretPtr (rcx), edit: opaquePtr (rdx), slice: constOpaquePtr (r8)
- Returns: `void`

### `chat.textInputFocus`

Requests keyboard focus on a native text input widget.

- Stable id: `0x0036002c`
- Symbol: `chatui/TextInputFocus` (client, clientMain, win64)
- Stability: internal; capability: `chat.ui.padkeyboard`
- Parameters: widget: opaquePtr (rcx), flag: u8 (dl), label: constOpaquePtr (r8)
- Returns: `void`

### `preview.factory`

Constructs a character preview render instance.

- Stable id: `0x0036002d`
- Symbol: `preview/Factory` (client, render, win64)
- Stability: internal; capability: `ui.character_preview_backend`
- Parameters: resultOut: sretPtr (rcx), allocator: opaquePtr (rdx), config: constOpaquePtr (r8)
- Returns: `opaquePtr`

### `preview.destroy`

Destroys a character preview render instance.

- Stable id: `0x0036002e`
- Symbol: `preview/Destroy` (client, render, win64)
- Stability: internal; capability: `ui.character_preview_backend`
- Parameters: allocator: opaquePtr (rcx), preview: opaquePtr (rdx)
- Returns: `void`

### `preview.update`

Advances character preview animation and camera state for one frame.

- Stable id: `0x0036002f`
- Symbol: `preview/Update` (client, render, win64)
- Stability: internal; capability: `ui.character_preview_backend`
- Parameters: preview: opaquePtr (rcx), options: constOpaquePtr (rdx), nowNs: s64 (r8), elapsedNs: s64 (r9)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `hairGradient` | `preview/HairGradientTap` | modify | yes | `ui.character_editor.preview` | slot:u8 (r12b), context:opaquePtr (r14), texture:u32 (eax) | texture:u32 (eax) |

### `preview.render`

Records GPU render pass commands for a character preview onto a target image.

- Stable id: `0x00360030`
- Symbol: `preview/Render` (client, render, win64)
- Stability: internal; capability: `ui.character_preview_backend`
- Parameters: preview: opaquePtr (rcx), target: opaquePtr (rdx), optional: u64 (r8), context: opaquePtr (r9), options: constOpaquePtr (stack0)
- Returns: `void`

### `preview.imageAllocate`

Allocates a render-graph GPU image handle.

- Stable id: `0x00360031`
- Symbol: `preview/ImageAllocate` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: out: sretPtr (rcx), owner: opaquePtr (rdx), description: constOpaquePtr (r8)
- Returns: `opaquePtr`

### `preview.imageRelease`

Releases a render-graph GPU image handle.

- Stable id: `0x00360032`
- Symbol: `preview/ImageRelease` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: owner: opaquePtr (rcx), reference: opaquePtr (rdx)
- Returns: `void`

### `preview.renderGraphOwner`

Returns the render-graph resource owner from the renderer.

- Stable id: `0x00360033`
- Symbol: `preview/RenderGraphOwner` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: renderer: opaquePtr (rcx)
- Returns: `opaquePtr`

### `preview.imageFormat`

Returns the default preview pixel format enum byte from the renderer.

- Stable id: `0x00360034`
- Symbol: `preview/ImageFormat` (client, render, win64)
- Stability: internal; capability: `ui.character_preview_backend`
- Parameters: renderer: opaquePtr (rcx)
- Returns: `u8`

### `preview.imagePending`

Returns whether a render image handle still has pending allocation/transition work.

- Stable id: `0x00360035`
- Symbol: `preview/ImagePending` (client, render, win64)
- Stability: internal; capability: `ui.character_preview_backend`
- Parameters: reference: constOpaquePtr (rcx)
- Returns: `bool`

### `preview.imageSize`

Returns packed {width:u32, height:u32} dimensions of a render image.

- Stable id: `0x00360036`
- Symbol: `preview/ImageSize` (client, render, win64)
- Stability: internal; capability: `ui.character_preview_backend`
- Parameters: reference: constOpaquePtr (rcx)
- Returns: `u64`

### `preview.imageFormatOf`

Returns the pixel format enum byte of a render image reference.

- Stable id: `0x00360037`
- Symbol: `preview/ImageFormatOf` (client, render, win64)
- Stability: internal; capability: `ui.character_preview_backend`
- Parameters: reference: constOpaquePtr (rcx)
- Returns: `u8`

### `ui.imageUpload`

Maps/prepares a GPU image staging upload for a native UI image.

- Stable id: `0x00360038`
- Symbol: `ui/ImageUpload` (client, render, win64)
- Stability: internal; capability: `ui.native_images`
- Parameters: resultOut: sretPtr (rcx), owner: opaquePtr (rdx), reference: constOpaquePtr (r8), mode: u32 (r9d), access: constOpaquePtr (stack0)
- Returns: `opaquePtr`

### `ui.imageRegister`

Registers a GPU image handle in the native UI image registry and returns its u32 texture id.

- Stable id: `0x00360039`
- Symbol: `ui/UiImageRegister` (client, clientMain, win64)
- Stability: internal; capability: `ui.native_images`
- Parameters: registry: opaquePtr (rcx), reference: constOpaquePtr (rdx), origin: u64 (r8), size: u64 (r9), bind: u8 (stack0)
- Returns: `u32`

### `ui.bindImage`

Binds a GPU image reference to a UI shader descriptor slot.

- Stable id: `0x0036003a`
- Symbol: `ui/BindImage` (client, render, win64)
- Stability: internal; capability: `ui.native_images`
- Parameters: owner: opaquePtr (rcx), slot: u32 (edx), reference: constOpaquePtr (r8)
- Returns: `void`

### `ui.imageUnregister`

Unregisters a u32 image id from the native UI image registry.

- Stable id: `0x0036003b`
- Symbol: `ui/UiImageUnregister` (client, clientMain, win64)
- Stability: internal; capability: `ui.native_images`
- Parameters: registry: opaquePtr (rcx), id: u32 (edx)
- Returns: `void`

### `render.outlineSetGroups`

Assigns highlight outline group indices to a span of render model instance handles.

- Stable id: `0x0036003c`
- Symbol: `outline/SetGroups` (client, clientMain, win64)
- Stability: internal; capability: `ui.world_outline`
- Parameters: renderer: opaquePtr (rcx), handles: constOpaquePtr (rdx), groups: constOpaquePtr (r8)
- Returns: `void`

### `render.outlineSetTransparency`

Sets the see-through amount (0 opaque) of a span of render model instance handles: the build-placement ghost's look (on a character's skinned armour a dark silhouette, so Kiln's self view of an invisible player no longer uses it).

- Stable id: `0x0036024c`
- Symbol: `outline/SetTransparency` (client, clientMain, win64)
- Stability: internal; capability: `ui.self_invisible`
- Parameters: renderer: opaquePtr (rcx), handles: constOpaquePtr (rdx), values: constOpaquePtr (r8)
- Returns: `void`

### `render.outlineSetDissolve`

Sets one render model instance's dissolve amount (1 whole, 0 dissolved away), the game's own fade of an Invisible entity; skips the write when the value equals the instance's dissolve edge. Only materials with EnableDissolve use this effect.

- Stable id: `0x0036024d`
- Symbol: `outline/SetDissolve` (client, clientMain, win64)
- Stability: internal; capability: `ui.self_invisible`
- Parameters: renderer: opaquePtr (rcx), handle: u32 (edx), visible: f32 (xmm2)
- Returns: `void`

### `render.outlineSetDissolveEdge`

Sets one render model instance's dissolve edge brightness (1 the default). Only materials with EnableDissolve use this effect.

- Stable id: `0x0036024e`
- Symbol: `outline/SetDissolveEdge` (client, clientMain, win64)
- Stability: internal; capability: `ui.self_invisible`
- Parameters: renderer: opaquePtr (rcx), handle: u32 (edx), brightness: f32 (xmm2)
- Returns: `void`

### `render.outlineInstance`

Looks up a render model instance record by handle.

- Stable id: `0x0036003d`
- Symbol: `outline/Instance` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: renderer: opaquePtr (rcx), handle: u32 (edx), checked: bool (r8b)
- Returns: `opaquePtr`

### `render.outlineMarkDirty`

Marks a render model instance dirty so the renderer re-packs and uploads its GPU instance record on the next frame.

- Stable id: `0x00360265`
- Symbol: `outline/MarkDirty` (client, clientMain, win64)
- Stability: internal; capability: `ui.mesh_glow`
- Parameters: renderer: opaquePtr (rcx), instance: opaquePtr (rdx), flags: u8 (r8b)
- Returns: `void`

### `render.createInstance`

Makes a render instance of a model at a place and returns its u32 handle, 0 on failure. guid: the model's 16 bytes. transform: 0x38 bytes: s64[3] world position (32.32 fixed-point metres), f32[4] rotation quaternion, f32[3] scale. The instance takes its own model reference; render.removeInstances gives it back. Watch out: not internally locked. Call only from inside a client render program that holds RenderScene (the world's thread); Kiln refuses the call on the render thread, so a before-hook on render.instanceStage calls the function at its address. Kiln's own way: Ui.World.Outline, Visuals, and CreatureAttachments.

- Stable id: `0x003602ab`
- Symbol: `visuals/CreateInstance` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: renderer: opaquePtr (rcx), guid: opaquePtr (rdx), transform: opaquePtr (r8)
- Returns: `u32`

### `render.removeInstances`

Removes the render instances of a list of handles from the scene and gives their model references back. handles: { u32* data; u64 count }; a handle whose instance is gone is skipped. Remove your own before your mod unloads. Watch out: not internally locked; the same places and threads as render.createInstance. Kiln's own way: Ui.World.Outline and Visuals.

- Stable id: `0x003602ac`
- Symbol: `visuals/RemoveInstances` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: renderer: opaquePtr (rcx), handles: opaquePtr (rdx)
- Returns: `void`

### `render.passDeclareUse`

Declares a render-graph image access transition inside PassRecord.

- Stable id: `0x0036003e`
- Symbol: `upscale/client.DeclareUse` (client, render, win64)
- Stability: internal; capability: `ui.world_faces.depth`
- Parameters: ctx: opaquePtr (rcx), handle: constOpaquePtr (rdx), kind: u8 (r8b), useFlags: constOpaquePtr (r9)
- Returns: `void`

### `render.passFlushBarriers`

Emits pending render-graph pipeline barriers.

- Stable id: `0x0036003f`
- Symbol: `upscale/client.FlushBarriers` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: ctx: opaquePtr (rcx), mask: u64 (rdx)
- Returns: `void`

### `render.cmdChunkAlloc`

Allocates a new render command stream chunk when the active chunk is full.

- Stable id: `0x00360040`
- Symbol: `upscale/client.CmdChunkAlloc` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: pool: opaquePtr (rcx)
- Returns: `opaquePtr`

### `render.resolveHandle`

Resolves a render-graph handle to its underlying Vulkan image record.

- Stable id: `0x00360041`
- Symbol: `upscale/client.ResolveHandle` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: handle: constOpaquePtr (rcx)
- Returns: `opaquePtr`

### `render.passRecord`

Records the upscaler/depth render-graph pass; hooked by both faces_depth.cpp (depth copy injection) and upscale.cpp (DLSS/XeSS/FSR swap).

- Stable id: `0x00360042`
- Symbol: `upscale/client.PassRecord` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: ctx: opaquePtr (rcx), state: opaquePtr (rdx), input: opaquePtr (r8)
- Returns: `void`

### `render.cmdExecute`

Executes a recorded render-graph command into a VkCommandBuffer; faces_depth.cpp and upscale.cpp intercept custom Kiln opcodes and skip the original.

- Stable id: `0x00360043`
- Symbol: `upscale/client.CmdExecute` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: state: opaquePtr (rcx), fns: opaquePtr (rdx), cmdBuf: opaquePtr (r8), cmd: constOpaquePtr (r9)
- Returns: `void`

### `render.fsr3Dispatch`

Dispatches AMD FSR3 upscaling; upscale.cpp intercepts to route through DLSS/XeSS or capture inputs.

- Stable id: `0x00360044`
- Symbol: `upscale/client.Fsr3Dispatch` (client, render, win64)
- Stability: internal; capability: `upscale.swap`
- Parameters: ctx: opaquePtr (rcx), fsr: opaquePtr (rdx), desc: opaquePtr (r8)
- Returns: `void`

### `render.fsr3Create`

Creates an FSR3 upscaling context; upscale.cpp observes returned context and parameters.

- Stable id: `0x00360045`
- Symbol: `upscale/client.Fsr3Create` (client, render, win64)
- Stability: internal; capability: `upscale.swap`
- Parameters: a: opaquePtr (rcx), b: opaquePtr (rdx), c: opaquePtr (r8), params: constOpaquePtr (r9)
- Returns: `opaquePtr`

### `ui.entityCheckCandidate`

Evaluates whether a candidate interactable entity passes offer, lock, geometry, and permission checks for a player.

- Stable id: `0x00360046`
- Symbol: `ui/EntityCheckCandidate` (both, any, win64)
- Stability: internal; capability: `ui.entity_check`
- Parameters: out: sretPtr (rcx), block: opaquePtr (rdx), r8Arg: opaquePtr (r8), target: entityId (r9d), a5: opaquePtr (stack0), a6: opaquePtr (stack1), perm: u8 (stack2), a8: f32 (stack3)
- Returns: `opaquePtr`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `offered` | `ui/EntityCheckOffered` | modify | no | `ui.entity_check` | flags:u64 (rflags) | flags:u64 (rflags) |
| `geometry` | `ui/EntityCheckGeometry` | modify | no | `ui.entity_check` | - | nextIp:u64 (rip) |

### `ui.entityCheckBuffLock`

Returns true if an entity's buff lock refuses the player's buff container.

- Stable id: `0x00360047`
- Symbol: `ui/EntityCheckBuffLock` (both, any, win64)
- Stability: internal; capability: `ui.entity_check`
- Parameters: lockComp: constOpaquePtr (rcx), buffsComp: constOpaquePtr (rdx)
- Returns: `bool`

### `ui.entityCheckToggleLock`

Returns true if an entity's toggle lock refuses the current toggle state.

- Stable id: `0x00360048`
- Symbol: `ui/EntityCheckToggleLock` (both, any, win64)
- Stability: internal; capability: `ui.entity_check`
- Parameters: lockComp: constOpaquePtr (rcx), isOn: u64 (rdx)
- Returns: `bool`

### `ui.entityCheckDaytimeLock`

Returns true if an entity's daytime lock refuses the current world daytime singleton.

- Stable id: `0x00360049`
- Symbol: `ui/EntityCheckDaytimeLock` (both, any, win64)
- Stability: internal; capability: `ui.entity_check`
- Parameters: lockComp: constOpaquePtr (rcx), daytime: constOpaquePtr (rdx)
- Returns: `bool`

### `ui.entityCheckPermissions`

Resolves a player's permission bitmask from BasicPlayerInfos into the output buffer.

- Stable id: `0x0036004a`
- Symbol: `ui/EntityCheckPermissions` (both, any, win64)
- Stability: internal; capability: `ui.entity_check`
- Parameters: out: sretPtr (rcx), playerId: entityId (edx), basicPlayerInfos: constOpaquePtr (r8)
- Returns: `opaquePtr`

### `items.guidToItemId`

Converts a 16-byte interaction sequence GUID to its numeric sequence id.

- Stable id: `0x0036004b`
- Symbol: `items/GuidToItemId` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: guid: constOpaquePtr (rcx)
- Returns: `u32`

### `ui.entityCheckGuidToSeq`

Converts a 16-byte interaction sequence GUID to its numeric sequence id: the entity check's own, whole-body verified copy of items.guidToItemId's function.

- Stable id: `0x00360237`
- Symbol: `ui/EntityCheckGuidToSeq` (both, any, win64)
- Stability: internal; capability: `ui.entity_check`
- Parameters: guid: constOpaquePtr (rcx)
- Returns: `u32`

### `ui.entityCheckSequence`

Looks up an interaction sequence resource record by numeric sequence id.

- Stable id: `0x0036004c`
- Symbol: `ui/EntityCheckSequence` (both, any, win64)
- Stability: internal; capability: `ui.entity_check`
- Parameters: seqId: u32 (ecx), registry: constOpaquePtr (rdx)
- Returns: `opaquePtr`

### `ui.mapCanvasDraw`

Draws the interactive world map canvas; Kiln captures zoom/pan/cursor view state and injects custom map layers.

- Stable id: `0x0036004d`
- Symbol: `ui/MapCanvasDraw` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: scope: opaquePtr (rcx), view: constOpaquePtr (rdx)
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.mapCanvasDraw#picture` | Map Canvas Draw: Look up a map tile | `ui.mapPicture` | client | `ui/MapCanvasDraw.PictureCall` | Look up a map tile. |

### `ui.entityScreenToggle`

Toggles or opens a HUD screen (used by map control to open the map tab).

- Stable id: `0x0036004e`
- Symbol: `ui/EntityScreenToggle` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: ctx: opaquePtr (rcx), screenType: u8 (dl)
- Returns: `u64`

### `ui.mapViewFocus`

Centers the map viewport onto a world XZ point.

- Stable id: `0x0036004f`
- Symbol: `ui/MapViewFocus` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: view: opaquePtr (rcx), point: constOpaquePtr (rdx), moveCursor: bool (r8b)
- Returns: `void`

### `ui.subLayerPush`

Pushes a native UI draw sub-layer for ordered map tile rendering.

- Stable id: `0x00360050`
- Symbol: `ui/SubLayerPush` (client, clientMain, win64)
- Stability: internal; capability: `map.layers`
- Parameters: scratch: opaquePtr (rcx), subLayer: u8 (dl)
- Returns: `opaquePtr`

### `ui.subLayerPop`

Pops a native UI draw sub-layer.

- Stable id: `0x00360051`
- Symbol: `ui/SubLayerPop` (client, clientMain, win64)
- Stability: internal; capability: `map.layers`
- Parameters: scratch: opaquePtr (rcx)
- Returns: `void`

### `ui.drawImageSubUv`

Draws a sub-UV textured quad into a native UI widget (used by map tile layers).

- Stable id: `0x00360052`
- Symbol: `ui/DrawImageSubUv` (client, clientMain, win64)
- Stability: internal; capability: `map.layers`
- Parameters: widget: constOpaquePtr (rcx), rect: constOpaquePtr (rdx), imageId: u32 (r8d), uv0Packed: u64 (r9), uv1Packed: u64 (stack0), colourPacked: u64 (stack1)
- Returns: `void`

### `rules.fogDiscover`

Reveals circular fog-of-war around a world XZ coordinate; Kiln captures the FogOfWar pointer and exposes mod fog reveal calls.

- Stable id: `0x00360053`
- Symbol: `rules/client.FogDiscover` (client, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: fow: opaquePtr (rcx), xz: constOpaquePtr (rdx), range: f32 (xmm2)
- Returns: `void`

### `ui.mapRebuildMarkers`

Rebuilds the client map marker cache; hooked to invalidate/refresh Kiln map marker mirrors.

- Stable id: `0x00360054`
- Symbol: `ui/MapRebuildMarkers` (client, clientMain, win64)
- Stability: internal; capability: `map.markers.refresh`
- Parameters: state: opaquePtr (rcx)
- Returns: `void`

### `ui.chestWindow`

Draws the storage chest / container transfer screen.

- Stable id: `0x00360055`
- Symbol: `ui/ChestWindow` (client, clientMain, win64)
- Stability: internal; capability: `ui.chest.buttons`
- Parameters: mode: u8 (cl)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `factoryCollectSlots` | `ui/EntityChestFactoryCollectSlots` | observe (mutates memory) | yes | `ui.backpack_scroll` | model:constOpaquePtr (rcx), stackVec:opaquePtr (rdx) | - |
| `storageCollectSlots` | `ui/EntityChestStorageCollectSlots` | observe (mutates memory) | yes | `ui.backpack_scroll` | model:constOpaquePtr (rcx), stackVec:opaquePtr (rdx) | - |

### `ui.chestFooter`

Draws the chest window action-button footer bar.

- Stable id: `0x00360056`
- Symbol: `ui/ChestFooter` (client, clientMain, win64)
- Stability: internal; capability: `ui.chest.buttons`
- Parameters: span: opaquePtr (rcx), alignment: u16 (dx), padding: opaquePtr (r8), background: u8 (r9b), stretch: u8 (stack0)
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.chestFooter#hintBar` | Chest Footer Draw: Hint Bar | `ui.actionHints` | client | `ui/ChestFooter.HintBarCall` | Draws the chest window's key hints. |

### `ui.confirmRenderer`

Draws a native modal Yes/No confirmation dialog and returns true once the player responds.

- Stable id: `0x00360057`
- Symbol: `ui/ConfirmRenderer` (client, clientMain, win64)
- Stability: service; capability: `ui.confirm`
- Parameters: answer: opaquePtr (rcx), title: constOpaquePtr (rdx), body: constOpaquePtr (r8), yesLabel: constOpaquePtr (r9), noLabel: constOpaquePtr (stack0)
- Returns: `bool`

### `ui.doAllDamagePoints`

Per-frame entry drawing all active floating damage numbers on the client HUD.

- Stable id: `0x00360058`
- Symbol: `ui/DoAllDamagePoints` (client, clientMain, win64)
- Stability: service; capability: `ui.damage_numbers`
- Parameters: uiState: opaquePtr (rcx)
- Returns: `void`

### `ui.entityNavTabs`

Builds the top navigation tab bar for an open entity/HUD screen; Kiln appends mod tabs via ui/EntityNavPush after the game builds vanilla tabs.

- Stable id: `0x00360059`
- Symbol: `ui/EntityNavTabs` (client, clientMain, win64)
- Stability: internal; capability: `ui.entity_screens.nav`
- Parameters: hudScreen: u8 (cl), list: opaquePtr (rdx)
- Returns: `opaquePtr`

### `ui.entityNavPush`

Appends one tab entry descriptor to the HUD navigation tab list.

- Stable id: `0x0036005a`
- Symbol: `ui/EntityNavPush` (client, clientMain, win64)
- Stability: internal; capability: `ui.entity_screens.nav`
- Parameters: list: opaquePtr (rcx), entry: constOpaquePtr (rdx)
- Returns: `u64`

### `ui.entityScreenSetter`

Transitions the client HUD screen state (used when opening a remote entity screen).

- Stable id: `0x0036005b`
- Symbol: `ui/EntityScreenSetter` (client, clientMain, win64)
- Stability: internal; capability: `ui.entity_screens`
- Parameters: playUi: opaquePtr (rcx), screen: u8 (dl)
- Returns: `void`

### `ui.xpLineUpdate`

Updates the HUD XP-gain line timer/state and returns whether the XP column should draw this frame.

- Stable id: `0x0036005c`
- Symbol: `ui/XpLineUpdate` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: state: opaquePtr (rcx)
- Returns: `bool`

### `ui.xpLineDraw`

Draws the HUD XP-gain line inside the loot-log column.

- Stable id: `0x0036005d`
- Symbol: `ui/XpLineDraw` (client, clientMain, win64)
- Stability: internal; capability: `ui.hud.lines`
- Parameters: state: opaquePtr (rcx)
- Returns: `void`

### `ui.centerMessagePush`

Pushes a center-screen banner notification entry into the game's banner ring buffer.

- Stable id: `0x0036005e`
- Symbol: `ui/CenterMessagePush` (client, clientMain, win64)
- Stability: service; capability: `ui.hud.banner`
- Parameters: entry: constOpaquePtr (rcx)
- Returns: `void`

### `ui.slotAppearance`

Computes background/border tint options for an inventory slot; Kiln applies mod slot tints before forwarding.

- Stable id: `0x0036005f`
- Symbol: `ui/SlotAppearance` (client, clientMain, win64)
- Stability: internal; capability: `ui.slots.tint`
- Parameters: out: opaquePtr (rcx), descriptor: opaquePtr (rdx), state: opaquePtr (r8), context: opaquePtr (r9)
- Returns: `void`

### `ui.itemDetail`

Draws an item tooltip/detail panel; hooked to maintain a per-thread detail stack and supply 6 nested tooltip insertion and probe taps.

- Stable id: `0x00360060`
- Symbol: `ui/ItemDetail` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: detail: opaquePtr (rcx), flag: u8 (dl)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `headerModel` | `ui/DetailHeaderModel` | observe | no | `-` | frameBase:opaquePtr (rbp), itemInfo:opaquePtr (r15) | - |
| `statsModel` | `ui/DetailStatsModel` | observe (mutates memory) | no | `-` | statsModel:opaquePtr (rax), itemInfo:opaquePtr (r15) | - |
| `statsBlockCall` | `ui/DetailStatsBlockCall` | observe | no | `-` | itemInfo:opaquePtr (r15) | - |
| `afterStats` | `ui/DetailAfterStats` | observe | no | `-` | itemInfo:opaquePtr (r15) | - |
| `contentEnd` | `ui/DetailContentEnd` | observe | no | `ui.tooltip.lines` | itemInfo:opaquePtr (r15), frameBase:opaquePtr (rbp) | - |
| `linesAppend` | `ui/DetailLinesAppend` | observe | no | `-` | itemInfo:opaquePtr (r15), frameBase:opaquePtr (rbp) | - |

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.itemDetail#textColumnEnd` | Item Detail Tooltip Draw: Close the text column | `ui.frameEnd` | client | `ui/ItemDetail.TextColumnEndCall` | Close the text column. |

### `ui.statValueDraw`

Formats and draws a numeric item stat inside ItemDetail's stats block (label: its loca id and the compare number; a value above the compare draws the game's upgrade arrow); Kiln captures the formatted text after (the item details window).

- Stable id: `0x00360061`
- Symbol: `ui/StatValueDraw` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: label: constOpaquePtr (rcx), value: f32 (xmm1)
- Returns: `void`

### `ui.detailPower`

The client's item power formula: an item's power from its ItemInfo's two power factors at a level (ViewFill stores it as the item view's damage; the item detail's damage breakdown, perk shares, upgrade preview and level rows call it too). Kiln multiplies the result by the values scale of the item detail occurrence running on the calling thread (none elsewhere).

- Stable id: `0x00360257`
- Symbol: `ui/DetailPower` (client, any, win64)
- Stability: internal; capability: `ui.tooltip.values`
- Parameters: damageModifier: f32 (xmm0), speedModifier: f32 (xmm1), level: u32 (r8d), balancing: constOpaquePtr (r9)
- Returns: `u32`

### `ui.detailArmorAdd`

Adds int(round(level x creep + seed) x share) to nine armour values for nine shares: an item's base armour and each armour perk (the client twin of the server's per-piece armour add). Kiln multiplies what one call added by the values scale of the item detail occurrence running on the calling thread (none elsewhere).

- Stable id: `0x00360258`
- Symbol: `ui/DetailArmorAdd` (client, any, win64)
- Stability: internal; capability: `ui.tooltip.values`
- Parameters: values: opaquePtr (rcx), shares: constOpaquePtr (rdx), level: u32 (r8d), balancing: constOpaquePtr (r9)
- Returns: `void`

### `ui.detailPerkRows`

The item detail's enhancement rows: the stats builder (ui/DetailStatsBuild) walks the item type's five perk slots (ItemInfo.perkIds) and fills one row per slot whose perk the registry finds (level, perk id and perk; name, icon, value and description draw from those rows). Anchored on the walk's slot pointer (no own function entry; the builder has none in this catalog). Kiln points the walk at the perks of the item detail occurrence running on this thread when a server says that copy's slots differ (Items.SetPerk).

- Stable id: `0x0036025a`
- Symbol: `ui/DetailPerkRows` (client, clientMain, win64)
- Stability: internal; capability: `ui.tooltip.perks`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `perkIds` | `ui/DetailPerkRows` | modify | yes | `ui.tooltip.perks` | slots:opaquePtr (r8), itemInfo:constOpaquePtr (r13), model:constOpaquePtr (rdi) | slots:opaquePtr (r8) |

### `ui.detailPerkShares`

The item detail's damage breakdown walks the item type's perk slots (ItemInfo.perkIds) for each perk's damage-kind shares; the stats block, its comparison arrow and the item detail's mode-1 view reach it with the item record. Anchored on the walk's first slot read (no own function entry in this catalog). Kiln points the walk at the perks of the item detail occurrence running on this thread when a server says that copy's slots differ (Items.SetPerk), so the numbers match the rows.

- Stable id: `0x0036025b`
- Symbol: `ui/DetailPerkShares` (client, any, win64)
- Stability: internal; capability: `ui.tooltip.perks`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `perkIds` | `ui/DetailPerkShares` | modify | yes | `ui.tooltip.perks` | slot:opaquePtr (r13), itemInfo:constOpaquePtr (rdi), record:constOpaquePtr (r15) | slot:opaquePtr (r13) |

### `ui.itemSlot`

Draws an inventory/actionbar/container item slot; hosts geometry and slot-bar nested taps.

- Stable id: `0x00360062`
- Symbol: `ui/ItemSlot` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: out: opaquePtr (rcx), descriptor: opaquePtr (rdx), options: constOpaquePtr (r8), context: opaquePtr (r9)
- Returns: `opaquePtr`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `geometry` | `ui/SlotGeometry` | observe | no | `-` | slotNode:opaquePtr (r15), rectPtr:constOpaquePtr (rax) | - |
| `barDraw` | `ui/SlotBarDraw` | observe (mutates memory) | no | `ui.values.slot` | barDesc:opaquePtr (rcx), itemView:constOpaquePtr (rbx) | - |

### `ui.playerUiUpdate`

Client player_ui ECS update pass; hosts 4 mid-function taps across HUD updates, entity-screen merges, backpack vector growth, and held-item fuel.

- Stable id: `0x00360063`
- Symbol: `ui/PlayerUiUpdate` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: iterator: opaquePtr (rcx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `entityScreenMerge` | `ui/EntityScreenMerge` | observe (mutates memory) | no | `ui.entity_screens` | playData:opaquePtr (rsi) | - |
| `playCapture` | `ui/PlayerUiPlayCapture` | observe | no | `-` | playData:opaquePtr (rsi) | - |
| `backpackLocalModelFill` | `ui/BackpackLocalModelFill` | observe (mutates memory) | yes | `ui.backpack_scroll` | inventoryModel:opaquePtr (rcx) | - |
| `heldItemCapture` | `ui/HeldItemCapture` | observe | no | `ui.values.held` | playData:opaquePtr (rsi), networkFuel:constOpaquePtr (rbx), stackPtr:opaquePtr (rsp) | - |
| `playerNearDistance` | `rules/client.PlayerNearDistance` | modify | no | `rules.player_near` | - | nearDistSq:f32 (xmm0) |
| `playerNearDistanceExtra` | `rules/client.PlayerNearDistanceExtra` | modify | no | `rules.player_near_extra` | - | nearDistSq:f32 (xmm0) |

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.playerUiUpdate#storageUpgrade` | UI: Player: Storage Upgrade Read | `world.recordTemplatePart` | client | `ui/PlayerUiUpdate.StorageUpgradeCall` | Reads what the opened container can become (UpgradeStorage, 0x40 bytes: two offers of a recipe and a target template). Null: the window shows no upgrade button. |

### `ui.gemForgeGrid`

Draws either the WEAPONS or GEMS item grid in the Shroud/Gem Forge UI. Hooked at priority 0 by ui_values_gemforge.cpp (inspect) and priority -10 by ui_values_sources.cpp (replaces header arg with copy containing offered chest gems).

- Stable id: `0x00360064`
- Symbol: `ui/GemForgeGrid` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: state: opaquePtr (rcx), header: opaquePtr (rdx), rect: opaquePtr (r8), actions: opaquePtr (r9), lower: f32 (stack0), weapons: u8 (stack1)
- Returns: `void`

### `items.inventoryTxCtor`

Constructs an InventoryTx buffer (E.tx_size bytes, 16-aligned) for inventory operations.

- Stable id: `0x00360065`
- Symbol: `items/InventoryTxCtor` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: tx: opaquePtr (rcx)
- Returns: `opaquePtr`

### `items.inventoryTxInit`

Copies the 0xF0-byte transaction setup block (accessors, registries, operator, flags) into tx.

- Stable id: `0x00360066`
- Symbol: `items/InventoryTxInit` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: tx: opaquePtr (rcx), setup: constOpaquePtr (rdx)
- Returns: `void`

### `items.inventoryAddItems`

Stages adding items into an inventory inside a transaction (returns Result12* via sret rcx).

- Stable id: `0x00360067`
- Symbol: `items/InventoryAddItems` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: resultOut: sretPtr (rcx), tx: opaquePtr (rdx), owner: entityId (r8d), slot: slotId (r9), item: u32 (stack0), count: u32 (stack1), level: opaquePtr (stack2), rarity: opaquePtr (stack3), fuel: opaquePtr (stack4)
- Returns: `opaquePtr`

### `items.inventoryRemoveItems`

Stages removing items from an inventory inside a transaction (returns Result12* via sret rcx).

- Stable id: `0x00360068`
- Symbol: `items/InventoryRemoveItems` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: resultOut: sretPtr (rcx), tx: opaquePtr (rdx), owner: entityId (r8d), item: u32 (r9d), slot: slotId (stack0), count: u32 (stack1)
- Returns: `opaquePtr`

### `items.inventoryCommit`

Commits all staged operations in an inventory transaction.

- Stable id: `0x00360069`
- Symbol: `items/InventoryCommit` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: tx: opaquePtr (rcx)
- Returns: `void`

### `items.inventoryRollback`

Rolls back an uncommitted inventory transaction.

- Stable id: `0x0036006a`
- Symbol: `items/InventoryRollback` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: tx: opaquePtr (rcx)
- Returns: `void`

### `items.inventoryFreeArrays`

Frees heap-grown arrays inside an InventoryTx after commit or rollback.

- Stable id: `0x0036006b`
- Symbol: `items/InventoryFreeArrays` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: tx: opaquePtr (rcx)
- Returns: `void`

### `items.inventoryPageFetch`

Fetches an inventory page view inside InventoryRemoveItems.

- Stable id: `0x0036006c`
- Symbol: `items/InventoryPageFetch` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: resultOut: sretPtr (rcx), tx: opaquePtr (rdx), page: entityId (r8d)
- Returns: `opaquePtr`

### `world.readOther`

Reads another entity's component slice (PtrSize* via sret rcx) using a program accessor.

- Stable id: `0x0036006d`
- Symbol: `world/ReadOther` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: resultOut: sretPtr (rcx), storage: opaquePtr (rdx), accessor: u64 (r8), entity: entityId (r9d)
- Returns: `opaquePtr`

### `items.writeOther`

Returns a writable component slice (PtrSize* via sret rcx) and marks it dirty in the job tracker.

- Stable id: `0x0036006e`
- Symbol: `items/WriteOther` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: resultOut: sretPtr (rcx), storage: opaquePtr (rdx), tracker: opaquePtr (r8), accessor: u64 (r9), entity: entityId (stack0), flag: u8 (stack1)
- Returns: `opaquePtr`

### `items.jobStorage`

Returns the entity storage pointer for an ECS job.

- Stable id: `0x0036006f`
- Symbol: `items/JobStorage` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: job: opaquePtr (rcx)
- Returns: `opaquePtr`

### `items.jobTracker`

Returns the component change tracker pointer for an ECS job.

- Stable id: `0x00360070`
- Symbol: `items/JobTracker` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: job: opaquePtr (rcx)
- Returns: `opaquePtr`

### `items.jobWriteFlag`

Returns the write tracking flag byte for a ProgramContext.

- Stable id: `0x00360071`
- Symbol: `items/JobWriteFlag` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: ctx: opaquePtr (rcx)
- Returns: `u8`

### `content.itemRegistryFind`

Looks up a keen::ItemInfo* by item id in ItemRegistry.

- Stable id: `0x00360072`
- Symbol: `content/ItemRegistryFind` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: itemId: u32 (ecx), registry: opaquePtr (rdx)
- Returns: `opaquePtr`

### `items.componentMapFind`

Looks up a component's u16 type index in the ECS registry's component hash map.

- Stable id: `0x00360073`
- Symbol: `items/ComponentMapFind` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: map: opaquePtr (rcx), hashPtr: constOpaquePtr (rdx)
- Returns: `opaquePtr`

### `world.registerProgram`

Registers an ECS program descriptor into a world (fallback when kiln.world is absent).

- Stable id: `0x00360074`
- Symbol: `world/RegisterProgram` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: world: opaquePtr (rcx), desc: constOpaquePtr (rdx), disabled: bool (r8b)
- Returns: `bool`

### `world.registerAllPrograms`

Game world boot program registration pass (fallback post-hook when kiln.world is absent).

- Stable id: `0x00360075`
- Symbol: `world/RegisterAllPrograms` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: world: opaquePtr (rcx)
- Returns: `void`

### `world.iterBegin`

Populates a program's component/singleton iterator buffer from ProgramContext.

- Stable id: `0x00360076`
- Symbol: `world/IterBegin` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: ctx: opaquePtr (rcx), iter: opaquePtr (rdx), size: u32 (r8d)
- Returns: `void`

### `items.attrFind`

Looks up an attribute descriptor by attribute id in AttributeRegistry (returns AttrRef* via sret rcx).

- Stable id: `0x00360077`
- Symbol: `items/AttrFind` (both, any, win64)
- Stability: advanced; capability: `-`
- Parameters: resultOut: sretPtr (rcx), attribute: u32 (edx), registry: opaquePtr (r8)
- Returns: `opaquePtr`

### `items.attrChanged`

Re-runs float attribute formulas and clamps on a component (Fuel, Durability).

- Stable id: `0x00360078`
- Symbol: `items/AttrChanged` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: component: opaquePtr (rcx), registry: opaquePtr (rdx)
- Returns: `void`

### `items.attrChangedU32`

Re-runs u32 attribute formulas and clamps on a component (Level).

- Stable id: `0x00360079`
- Symbol: `items/AttrChangedU32` (both, any, win64)
- Stability: service; capability: `items.gear`
- Parameters: component: opaquePtr (rcx), registry: opaquePtr (rdx)
- Returns: `void`

### `items.recipeApply`

Applies a crafting recipe inside an inventory transaction (0 ok, 2 no room, 4 requirements, 5 props).

- Stable id: `0x0036007a`
- Symbol: `items/RecipeApply` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: tx: opaquePtr (rcx), recipe: constOpaquePtr (rdx), inputs: constOpaquePtr (r8), props: u64 (r9), station: constOpaquePtr (stack0), workshop: constOpaquePtr (stack1), owner: entityId (stack2), count: s32 (stack3)
- Returns: `u32`

### `items.slotTransfer`

Moves a stack (mode 0 all, 1 half, 2 one) from src slot to dst slot inside a transaction. Mode 0 onto another item swaps the two. An override that refuses writes a nonzero error byte into resultOut: every caller then rolls its transaction back.

- Stable id: `0x0036007b`
- Symbol: `items/SlotTransfer` (both, jobWorker, win64)
- Stability: service; capability: `items.move`
- Parameters: resultOut: sretPtr (rcx), tx: opaquePtr (rdx), dstSlot: slotId (r8), srcSlot: slotId (r9), mode: s32 (stack0)
- Returns: `opaquePtr`

### `items.slotTransferAmount`

Moves a chosen number of items (1 to 65535) from src slot to dst slot inside a transaction: what fits of it, with result value 0 (count the slot to see what moved). Never pass 0.

- Stable id: `0x003602a1`
- Symbol: `items/SlotTransferAmount` (both, jobWorker, win64)
- Stability: service; capability: `items.move`
- Parameters: resultOut: sretPtr (rcx), tx: opaquePtr (rdx), dstSlot: slotId (r8), srcSlot: slotId (r9), amount: u16 (stack0)
- Returns: `opaquePtr`

### `items.inventoryDestroyStack`

Throws a whole stack away inside an inventory transaction: the cell's count and item entity become 0 at once.

- Stable id: `0x00360517`
- Symbol: `items/InventoryDestroyStack` (both, jobWorker, win64)
- Stability: internal; capability: `items.contents`
- Parameters: resultOut: sretPtr (rcx), tx: opaquePtr (rdx), slot: slotId (r8)
- Returns: `opaquePtr`

### `items.quickStack`

Quick-stacks matching items from `from` into `to` inside an inventory transaction.

- Stable id: `0x0036007c`
- Symbol: `items/QuickStack` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: resultOut: sretPtr (rcx), tx: opaquePtr (rdx), toEntity: entityId (r8d), fromEntity: entityId (r9d), feedback: opaquePtr (stack0)
- Returns: `opaquePtr`

### `items.moveAll`

Moves all movable stacks from `from` to `to` inside an inventory transaction.

- Stable id: `0x0036007d`
- Symbol: `items/MoveAll` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: resultOut: sretPtr (rcx), tx: opaquePtr (rdx), fromEntity: entityId (r8d), toEntity: entityId (r9d), mode: u32 (stack0), flag: u8 (stack1)
- Returns: `opaquePtr`

### `items.unequipItem`

Unequips an item from a keen::EquipmentSlot into an inventory slot inside an inventory transaction.

- Stable id: `0x0036007e`
- Symbol: `items/UnequipItem` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: resultOut: sretPtr (rcx), tx: opaquePtr (rdx), targetSlot: slotId (r8), equipSlot: enum:keen::EquipmentSlot (r9b)
- Returns: `opaquePtr`

### `items.selectEquipment`

Selection half of EquipItem; queues op7 without moving stacks or committing.

- Stable id: `0x0036007f`
- Symbol: `items/SelectEquipment` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: resultOut: sretPtr (rcx), tx: opaquePtr (rdx), remove: u8 (r8b), player: entityId (r9d), selection: constOpaquePtr (stack0), equipSlot: enum:keen::EquipmentSlot (stack1), cell: slotId (stack2), info: constOpaquePtr (stack3), pide: entityId (stack4)
- Returns: `opaquePtr`

### `items.equipLocationKind`

Pure leaf returning inventory link category for an ItemInfo's EquipmentSlotType (4 Generic/in-place, 2 Equipment page, 0 not equippable).

- Stable id: `0x00360080`
- Symbol: `items/EquipLocationKind` (both, any, win64)
- Stability: internal; capability: `items.give_equip.instance_ammo`
- Parameters: info: constOpaquePtr (rcx)
- Returns: `u8`

### `items.equippedInstance`

Fills the ItemInstanceInfo an equipment slot selects (cell, item, pide, state) by reading the selected cell's page by entity; all zero when the world does not hold that page. kiln.items' client half fills a storage-selected arrow or spell from the server's announcement (native/services/items/storage_ammo.cpp, GitHub #186).

- Stable id: `0x00360247`
- Symbol: `items/EquippedInstance` (both, jobWorker, win64)
- Stability: internal; capability: `items.storage.ammo_lookup`
- Parameters: resultOut: sretPtr (rcx), equipSlot: enum:keen::EquipmentSlot (dl), selection: constOpaquePtr (r8), inventoryAccessor: opaquePtr (r9), stateAccessor: opaquePtr (stack0), context: opaquePtr (stack1)
- Returns: `opaquePtr`

### `items.setString`

Inserts or updates a container name in CustomPlayerStringsSystem (releases oldId, returns {u8 err; u64 id at +8} in out).

- Stable id: `0x00360081`
- Symbol: `items/SetString` (both, serverTick, win64)
- Stability: internal; capability: `-`
- Parameters: resultOut: sretPtr (rcx), strings: opaquePtr (rdx), oldId: u64 (r8), textView: constOpaquePtr (r9)
- Returns: `opaquePtr`

### `items.addComponent`

Adds a component to an entity on the tick thread (takes World, not storage).

- Stable id: `0x00360082`
- Symbol: `items/AddComponent` (both, serverTick, win64)
- Stability: internal; capability: `items.rename`
- Parameters: world: opaquePtr (rcx), entity: entityId (edx), componentHash: u32 (r8d), dataView: constOpaquePtr (r9)
- Returns: `opaquePtr`

### `items.writeComponentTick`

Tick-thread tracked component write returning PtrSize* via sret rcx (takes World, not storage).

- Stable id: `0x00360083`
- Symbol: `items/WriteComponentTick` (both, serverTick, win64)
- Stability: internal; capability: `-`
- Parameters: resultOut: sretPtr (rcx), world: opaquePtr (rdx), componentHash: u32 (r8d), entity: entityId (r9d)
- Returns: `opaquePtr`

### `items.itemPower`

Fills one used-item impact entry and computes its item power.

- Stable id: `0x00360084`
- Symbol: `items/ItemPower` (both, jobWorker, win64)
- Stability: service; capability: `items.gear.power`
- Parameters: entry: opaquePtr (rcx), info: constOpaquePtr (rdx), ctx: opaquePtr (r8), jobRef: opaquePtr (r9)
- Returns: `u64`

### `items.wearItem`

Debits durability on an item entity via tracked Durability accessor and actor skills.

- Stable id: `0x00360085`
- Symbol: `items/WearItem` (both, jobWorker, win64)
- Stability: service; capability: `items.tool_wear_debit`
- Parameters: durabilityWrite: u64 (rcx), skillsRead: u64 (rdx), actor: entityId (r8d), itemEntity: entityId (r9d), delta: s32 (stack0), env: opaquePtr (stack1)
- Returns: `void`

### `items.wearDelta`

Applies a durability delta directly to a Durability component.

- Stable id: `0x00360086`
- Symbol: `items/WearDelta` (both, jobWorker, win64)
- Stability: service; capability: `items.tool_wear_debit`
- Parameters: durability: opaquePtr (rcx), skills: constOpaquePtr (rdx), delta: s32 (r8d), notifyActor: entityId (r9d), env: opaquePtr (stack0)
- Returns: `void`

### `items.enableDurability`

Reads the world's enableDurability setting from BalancingRegistry.

- Stable id: `0x00360087`
- Symbol: `items/EnableDurability` (both, any, win64)
- Stability: internal; capability: `items.tool_wear_debit`
- Parameters: balancing: constOpaquePtr (rcx)
- Returns: `bool`

### `items.recordFromStack`

Converts a live ItemStack and its PIDE components into a 56-byte save record (Result8* via sret rcx).

- Stable id: `0x00360088`
- Symbol: `items/RecordFromStack` (both, serverTick, win64)
- Stability: internal; capability: `items.storage`
- Parameters: resultOut: sretPtr (rcx), record: opaquePtr (rdx), stack: constOpaquePtr (r8), slotIndex: u8 (r9b), attrs: opaquePtr (stack0), bindings: opaquePtr (stack1), entityRef: opaquePtr (stack2)
- Returns: `opaquePtr`

### `items.recordWrite`

Serializes a 56-byte item record into a byte writer.

- Stable id: `0x00360089`
- Symbol: `items/RecordWrite` (both, serverTick, win64)
- Stability: internal; capability: `items.storage`
- Parameters: writer: opaquePtr (rcx), record: constOpaquePtr (rdx)
- Returns: `void`

### `items.recordRead`

Deserializes a 56-byte item record from a byte reader.

- Stable id: `0x0036008a`
- Symbol: `items/RecordRead` (both, serverTick, win64)
- Stability: internal; capability: `items.storage`
- Parameters: recordOut: opaquePtr (rcx), reader: opaquePtr (rdx)
- Returns: `void`

### `items.pideFromRecord`

Rebuilds a live item PIDE entity from a 56-byte serialized record.

- Stable id: `0x0036008b`
- Symbol: `items/PideFromRecord` (both, serverTick, win64)
- Stability: internal; capability: `items.storage`
- Parameters: record: constOpaquePtr (rcx), owner: entityId (edx), info: constOpaquePtr (r8), ctx: constOpaquePtr (r9)
- Returns: `entityId`

### `items.createEntity`

World wrapper around spawn/CreateEntity (adds world.storage internally; passing storage crashes #135).

- Stable id: `0x0036008c`
- Symbol: `items/CreateEntity` (both, serverTick, win64)
- Stability: internal; capability: `items.storage`
- Parameters: world: opaquePtr (rcx), desc: constOpaquePtr (rdx)
- Returns: `entityId`

### `characters.capture`

Captures a live player character into its save structure (Result8* via sret rcx).

- Stable id: `0x0036008d`
- Symbol: `characters/Capture` (both, serverTick, win64)
- Stability: internal; capability: `items.storage`
- Parameters: resultOut: sretPtr (rcx), character: opaquePtr (rdx), opaque3: opaquePtr (r8), attrs: opaquePtr (r9), bindings: opaquePtr (stack0), opaque6: opaquePtr (stack1), entityRef: opaquePtr (stack2)
- Returns: `opaquePtr`

### `characters.read`

Reads a joining character's save payload (Result8* via sret rcx).

- Stable id: `0x0036008e`
- Symbol: `characters/Read` (both, serverTick, win64)
- Stability: internal; capability: `items.storage`
- Parameters: resultOut: sretPtr (rcx), character: opaquePtr (rdx), reader: opaquePtr (r8), context: opaquePtr (r9)
- Returns: `opaquePtr`

### `characters.joinApply`

Applies a joining player's character blob to a player slot (Result8* via sret rcx).

- Stable id: `0x0036008f`
- Symbol: `characters/JoinApply` (both, serverTick, win64)
- Stability: internal; capability: `items.storage`
- Parameters: resultOut: sretPtr (rcx), blob: opaquePtr (rdx), server: opaquePtr (r8), slot: u32 (r9d), setup: opaquePtr (stack0)
- Returns: `opaquePtr`

### `characters.decodeEntity`

Decompresses a saved character's entity section (the bytes after its 14-byte S2BH header) into a bounded buffer; returns the decoded size, 0 when nothing was decoded.

- Stable id: `0x0036028c`
- Symbol: `characters/DecodeEntity` (server, serverTick, win64)
- Stability: internal; capability: `characters.server`
- Parameters: dst: opaquePtr (rcx), capacity: u64 (rdx), src: constOpaquePtr (r8), size: u64 (r9)
- Returns: `u64`

### `saves.capturesDone`

Finalizes a save batch after all character captures complete.

- Stable id: `0x00360090`
- Symbol: `saves/CapturesDone` (both, serverTick, win64)
- Stability: internal; capability: `items.storage`
- Parameters: save2: opaquePtr (rcx), storage: opaquePtr (rdx), context: opaquePtr (r8)
- Returns: `void`

### `stations.baseAtPosition`

Finds which player base contains a world position (BaseHit* via sret rcx).

- Stable id: `0x00360091`
- Symbol: `stations/BaseAtPosition` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: resultOut: sretPtr (rcx), bases: opaquePtr (rdx), position: constOpaquePtr (r8)
- Returns: `opaquePtr`

### `stations.autoTransferRecipe`

Transfers recipe ingredients from base stock/player into a production station inside a transaction.

- Stable id: `0x00360092`
- Symbol: `stations/AutoTransferRecipe` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: tx: opaquePtr (rcx), stock: constOpaquePtr (rdx), inputs: constOpaquePtr (r8), station: entityId (r9d), crafts: u16 (stack0), waterCharges: u32 (stack1), player: entityId (stack2)
- Returns: `s32`

### `stations.autoTransferItem`

Transfers a single ingredient item into a production station inside a transaction.

- Stable id: `0x00360093`
- Symbol: `stations/AutoTransferItem` (both, jobWorker, win64)
- Stability: service; capability: `stations.fill_items`
- Parameters: tx: opaquePtr (rcx), stock: constOpaquePtr (rdx), item: u32 (r8d), station: entityId (r9d), amount: u16 (stack0), player: entityId (stack1)
- Returns: `s32`

### `stations.resolveRecipeInputs`

Resolves category-selected recipe inputs into a DynamicArray<RecipeItemStack>.

- Stable id: `0x00360094`
- Symbol: `stations/ResolveRecipeInputs` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: recipe: constOpaquePtr (rcx), inputsOut: opaquePtr (rdx), selections: constOpaquePtr (r8), recipes: opaquePtr (r9)
- Returns: `void`

### `stations.factoryInfoInvalidate`

Marks a station's cached FactoryInfo dirty so clients receive updated state.

- Stable id: `0x00360095`
- Symbol: `stations/FactoryInfoInvalidate` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: factoryInfo: opaquePtr (rcx), station: entityId (edx)
- Returns: `void`

### `stations.factorySpeed`

Returns the world's factory crafting speed multiplier from BalancingRegistry.

- Stable id: `0x00360096`
- Symbol: `stations/FactorySpeed` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: balancing: opaquePtr (rcx)
- Returns: `f32`

### `stations.baseStockForPlayer`

Populates StockLists (item and water containers) accessible to a player at a world position.

- Stable id: `0x00360097`
- Symbol: `stations/BaseStockForPlayer` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: errOut: opaquePtr (rcx), stockOut: opaquePtr (rdx), bases: u64 (r8), arg4: u64 (r9), position: opaquePtr (stack0), player: entityId (stack1)
- Returns: `void`

### `stations.rebuildBaseStock`

Rebuilds every base's per-frame crafting stock container lists.

- Stable id: `0x00360098`
- Symbol: `stations/RebuildBaseStock` (both, any, win64)
- Stability: internal; capability: `stations.stock_overlay`
- Parameters: sys: opaquePtr (rcx), storage: opaquePtr (rdx)
- Returns: `void`

### `stations.addToBaseStock`

Adds a container record to a base's crafting stock list (returns AddOut* via sret rcx).

- Stable id: `0x00360099`
- Symbol: `stations/AddToBaseStock` (both, any, win64)
- Stability: internal; capability: `stations.stock_overlay`
- Parameters: resultOut: sretPtr (rcx), sys: opaquePtr (rdx), record: constOpaquePtr (r8), water: u8 (r9b)
- Returns: `opaquePtr`

### `stations.clientUiActionStatus`

Queries whether a station UI action (such as +1/+10 fill) is enabled.

- Stable id: `0x0036009a`
- Symbol: `stations/client.UiActionStatus` (client, clientMain, win64)
- Stability: service; capability: `stations.fill_ui`
- Parameters: ui: opaquePtr (rcx), station: entityId (edx), recipe: u32 (r8d), item: u32 (r9d), amount: u32 (stack0), queryType: u32 (stack1), selections: constOpaquePtr (stack2)
- Returns: `u32`

### `stations.clientUiAvailableCount`

Computes the available count of an item for crafting and station UI screens.

- Stable id: `0x0036009b`
- Symbol: `stations/client.UiAvailableCount` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: item: u32 (ecx), view: constOpaquePtr (rdx), stock: constOpaquePtr (r8)
- Returns: `u32`

### `stations.clientUiFixedSlotsCount`

Counts an item across the UI inventory view's fixed slots.

- Stable id: `0x0036009c`
- Symbol: `stations/client.UiFixedSlotsCount` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: item: u32 (ecx), view: constOpaquePtr (rdx)
- Returns: `u32`

### `gems.gemAction`

Handles a player's Shroud Forge action (Slot, Unslot, Upgrade, Recycle).

- Stable id: `0x0036009d`
- Symbol: `gems/GemAction` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: iter: opaquePtr (rcx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `paySlot` | `gems/PaySlot` | modify | no | `-` | txOrOut:opaquePtr (rcx), txOrLines:opaquePtr (rdx), owner:entityId (r8d), itemOrMult:u32 (r9d), stackPtr:opaquePtr (rsp) | owner:entityId (r8d) |
| `payUnslot` | `gems/PayUnslot` | modify | no | `gems.payers` | txOrOut:opaquePtr (rcx), txOrLines:opaquePtr (rdx), owner:entityId (r8d), itemOrMult:u32 (r9d), stackPtr:opaquePtr (rsp) | owner:entityId (r8d) |
| `payUpgrade` | `gems/PayUpgrade` | modify | no | `gems.payers` | txOrOut:opaquePtr (rcx), txOrLines:opaquePtr (rdx), owner:entityId (r8d), itemOrMult:u32 (r9d), stackPtr:opaquePtr (rsp) | owner:entityId (r8d) |
| `recycleGive` | `gems/RecycleGive` | modify | no | `gems.payers` | owner:entityId (r8d) | owner:entityId (r8d) |
| `unslotMoveCall` | `gems/UnslotMoveCall` | modify | no | `gems.payers` | owner:entityId (r9d) | owner:entityId (r9d) |

### `gems.readTemplate`

Reads a template component (ShroudForge) for an entity via an accessor.

- Stable id: `0x0036009e`
- Symbol: `gems/ReadTemplate` (both, jobWorker, win64)
- Stability: internal; capability: `gems.craft`
- Parameters: storage: opaquePtr (rcx), accessor: u64 (rdx), entity: entityId (r8d)
- Returns: `constOpaquePtr`

### `gems.gemSlotCost`

Computes the essence cost to socket a gem.

- Stable id: `0x0036009f`
- Symbol: `gems/GemSlotCost` (both, any, win64)
- Stability: service; capability: `gems.craft`
- Parameters: maxLevel: u32 (ecx), multiplier: f32 (xmm1), modifier: f32 (xmm2), balancing: opaquePtr (r9)
- Returns: `u64`

### `gems.gemUnslotCost`

Computes the essence cost to unsocket a gem.

- Stable id: `0x003600a0`
- Symbol: `gems/GemUnslotCost` (both, any, win64)
- Stability: service; capability: `gems.craft`
- Parameters: maxLevel: u32 (ecx), multiplier: f32 (xmm1), modifier: f32 (xmm2), balancing: opaquePtr (r9)
- Returns: `u64`

### `gems.gemUpgradeCost`

Computes the essence cost to upgrade a socketed gem.

- Stable id: `0x003600a1`
- Symbol: `gems/GemUpgradeCost` (both, any, win64)
- Stability: service; capability: `gems.craft`
- Parameters: level: u32 (ecx), maxLevel: u32 (edx), multiplier: f32 (xmm2), modifier: f32 (xmm3), balancing: opaquePtr (stack0)
- Returns: `u64`

### `gems.gemRecycleYield`

Computes the essence yield when recycling a gem.

- Stable id: `0x003600a2`
- Symbol: `gems/GemRecycleYield` (both, any, win64)
- Stability: service; capability: `gems.craft`
- Parameters: level: u32 (ecx), maxLevel: u32 (edx), balancing: opaquePtr (r8)
- Returns: `u64`

### `gems.materialMultiplier`

Computes the recipe material multiplier for a gem forge material.

- Stable id: `0x003600a3`
- Symbol: `gems/MaterialMultiplier` (both, any, win64)
- Stability: service; capability: `gems.craft`
- Parameters: material: u32 (ecx), key: u32 (edx), recipes: opaquePtr (r8)
- Returns: `f32`

### `gems.unslotMove`

Moves a gem from a weapon's WeaponGemSlot into an owner's inventory inside a transaction.

- Stable id: `0x003600a4`
- Symbol: `gems/UnslotMove` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: resultOut: sretPtr (rcx), tx: opaquePtr (rdx), srcSlot: slotId (r8), owner: entityId (r9d), amount: u16 (stack0), arg6: u32 (stack1), arg7: u8 (stack2), arg8: u8 (stack3)
- Returns: `opaquePtr`

### `gems.payMaterial`

Removes a single material item without a preferred slot inside a transaction (returns PayOut* via sret rcx).

- Stable id: `0x003600a5`
- Symbol: `gems/PayMaterial` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: resultOut: sretPtr (rcx), tx: opaquePtr (rdx), entity: entityId (r8d), item: u32 (r9d), count: u32 (stack0)
- Returns: `opaquePtr`

### `gems.payLines`

Shroud Forge payment helper wrapping rules/InventoryPay (introduced in 27054986+).

- Stable id: `0x003600a6`
- Symbol: `gems/PayLines` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: resultOut: sretPtr (rcx), iter: opaquePtr (rdx), tx: opaquePtr (r8), item: u32 (r9d), count: u32 (stack0)
- Returns: `opaquePtr`

### `dyes.tintAction`

Handles a player's armor tint action inside an ECS program update.

- Stable id: `0x003600a7`
- Symbol: `dyes/TintAction` (both, jobWorker, win64)
- Stability: service; capability: `crafting.dye_sources`
- Parameters: action: constOpaquePtr (rcx), iter: constOpaquePtr (rdx)
- Returns: `void`

### `world.currentEntityId`

Reads the current player entity id from the tint program's ProgramContext.

- Stable id: `0x003600a8`
- Symbol: `world/CurrentEntityId` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: ctx: opaquePtr (rcx), entityOut: opaquePtr (rdx)
- Returns: `opaquePtr`

### `dyes.clientPaletteGrid`

Draws the dye palette selection grid in the client tinting screen.

- Stable id: `0x003600a9`
- Symbol: `dyes/client.PaletteGrid` (client, clientMain, win64)
- Stability: service; capability: `crafting.dye_ui`
- Parameters: state: opaquePtr (rcx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `rowCount` | `dyes/client.RowCount` | modify | no | `crafting.dye_ui` | rowView:constOpaquePtr (rbx), count:u32 (eax) | count:u32 (eax) |
| `detailCount` | `dyes/client.DetailCount` | modify | no | `crafting.dye_ui` | itemId:u32 (r15d), count:u32 (eax) | count:u32 (eax) |

### `dyes.clientPaletteBuild`

Rebuilds the client dye screen's palette row array at state + 0x90b80.

- Stable id: `0x003600aa`
- Symbol: `dyes/client.PaletteBuild` (client, clientMain, win64)
- Stability: internal; capability: `crafting.dye_ui`
- Parameters: paletteList: opaquePtr (rcx)
- Returns: `void`

### `build.clientMaterialRowAdd`

Adds or raises a material item's stock row in a build-menu material selector group.

- Stable id: `0x003600ab`
- Symbol: `build/client.MaterialRowAdd` (client, clientMain, win64)
- Stability: internal; capability: `crafting.build_ui`
- Parameters: group: opaquePtr (rcx), record: constOpaquePtr (rdx), containerKey: u32 (r8d), slot: slotId (r9), poolRow: u8 (stack0)
- Returns: `void`

### `respec.freeSkills`

Returns whether the game's free-skills mode is enabled.

- Stable id: `0x003600ac`
- Symbol: `respec/FreeSkills` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: none
- Returns: `bool`

### `content.recipeFind`

Looks up a recipe descriptor pointer by recipe id in RecipeRegistry.

- Stable id: `0x003600ad`
- Symbol: `content/RecipeFind` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: recipeId: u32 (ecx), registry: opaquePtr (rdx)
- Returns: `opaquePtr`

### `gameplay.programTime`

Reads the current simulation clock timestamp (int64 ns) from ProgramContext.

- Stable id: `0x003600ae`
- Symbol: `gameplay/ProgramTime` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: ctx: opaquePtr (rcx), timeOut: opaquePtr (rdx)
- Returns: `opaquePtr`

### `gameplay.deliverEvents`

Delivers incoming client events to entity storage on the server tick.

- Stable id: `0x003600af`
- Symbol: `gameplay/DeliverEvents` (both, serverTick, win64)
- Stability: service; capability: `-`
- Parameters: storage: opaquePtr (rcx), arg2: u64 (rdx), arg3: u64 (r8), arg4: u64 (r9)
- Returns: `u64`

### `rules.applyMaterials`

Applies building material costs/refunds for placement/dismantling.

- Stable id: `0x003600b0`
- Symbol: `rules/ApplyMaterials` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: ctx: opaquePtr (rcx), list: opaquePtr (rdx), take: u8 (r8b)
- Returns: `bool`

### `rules.recipePayAlt`

Alternate recipe payment path used by client dry-run craft preview when tx flags bit 0x40 is set.

- Stable id: `0x003600b1`
- Symbol: `rules/RecipePayAlt` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: tx: opaquePtr (rcx), costs: opaquePtr (rdx), owner: entityId (r8d), multiplier: u32 (r9d), extra: opaquePtr (stack0)
- Returns: `u32`

### `spawn.destroyEntity`

Destroys an entity in entity storage (takes entity storage, not World).

- Stable id: `0x003600b2`
- Symbol: `spawn/DestroyEntity` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: storage: opaquePtr (rcx), entity: entityId (edx), flag1: u8 (r8b), flag2: u8 (r9b)
- Returns: `u8`

### `combat.attrAdd`

Adds a signed delta to an attribute slot on an AttributeComponent and re-runs attribute formulas and clamps.

- Stable id: `0x003600b3`
- Symbol: `combat/AttrAdd` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: component: opaquePtr (rcx), registry: constOpaquePtr (rdx), delta: s32 (r8d), attributeId: u32 (r9d)
- Returns: `void`

### `combat.allocPendingHit`

Allocates a new HitCandidate record in ImpactSystem's pending-hit pool for the given hit kind.

- Stable id: `0x003600b4`
- Symbol: `combat/AllocPendingHit` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: impactSystem: opaquePtr (rcx), kind: u8 (dl)
- Returns: `opaquePtr`

### `combat.alreadyHit`

Tests whether an impact id already hit a target entity (the conclusion's repeat-hit check for ignoreConsecutive hits).

- Stable id: `0x003600b5`
- Symbol: `combat/AlreadyHit` (both, jobWorker, win64)
- Stability: internal; capability: `combat.hits`
- Parameters: impactSystem: opaquePtr (rcx), impactId: u32 (edx), target: entityId (r8d)
- Returns: `bool`

### `combat.applyHit`

Applies one pending HitCandidate to its target entity (health/stamina, HitEvent, reaction, aggro). Entry-hooked via RawHook in combat.cpp; canceling sets *outPropagate = 0.

- Stable id: `0x003600b6`
- Symbol: `combat/ApplyHit` (both, jobWorker, win64)
- Stability: service; capability: `combat.hits`
- Parameters: outPropagate: opaquePtr (rcx), handle: opaquePtr (rdx), ctx: opaquePtr (r8), hit: opaquePtr (r9)
- Returns: `void`

### `combat.hitConclusion`

ECS program update impact_hit_conclusion draining pending hits each step. Entry-hooked via RawHook in combat.cpp.

- Stable id: `0x003600b7`
- Symbol: `combat/HitConclusion` (both, jobWorker, win64)
- Stability: service; capability: `combat.hits`
- Parameters: programCtx: opaquePtr (rcx)
- Returns: `void`

### `combat.actorStateTest`

Tests one keen::actor::StateFlag bit on an Actor component, applying the override on/off layer when active.

- Stable id: `0x003600b8`
- Symbol: `combat/ActorStateTest` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: actor: constOpaquePtr (rcx), flag: u8 (dl)
- Returns: `bool`

### `combat.slotToWorld`

Pure helper decomposing an animation slot float3x4 matrix and fixed-point WorldPosition origin into a WorldTransform; returns non-zero on success.

- Stable id: `0x003600b9`
- Symbol: `speed/SlotToWorld` (both, any, win64)
- Stability: internal; capability: `combat.melee_sampling`
- Parameters: transformOut: opaquePtr (rcx), slotMatrix: constOpaquePtr (rdx), origin: constOpaquePtr (r8)
- Returns: `u8`

### `combat.castShape`

Casts or overlaps a weapon collider shape through ColliderSystem's Jolt physics backend to gather melee contacts.

- Stable id: `0x003600ba`
- Symbol: `speed/CastShape` (both, jobWorker, win64)
- Stability: internal; capability: `combat.melee_sampling`
- Parameters: colliderSystem: opaquePtr (rcx), impact: entityId (edx), source: entityId (r8d), shapeType: u32 (r9d), shape: constOpaquePtr (stack0), poses: constOpaquePtr (stack1)
- Returns: `void`

### `combat.collisionBackend`

Zero-argument getter returning non-zero when the game uses the Jolt collision backend.

- Stable id: `0x003600bb`
- Symbol: `speed/CollisionBackend` (both, any, win64)
- Stability: internal; capability: `combat.melee_sampling`
- Parameters: none
- Returns: `u8`

### `combat.graphEval`

Animation graph evaluator job entry. Hooked via checked entry MidHook2 in action_speed.cpp to scale deltaSeconds in xmm3 on pass 0.

- Stable id: `0x003600bc`
- Symbol: `speed/GraphEval` (both, jobWorker, win64)
- Stability: internal; capability: `combat.action_speed`
- Parameters: instance: opaquePtr (rcx), arg1: opaquePtr (rdx), pass: u8 (r8b), deltaSeconds: f32 (xmm3)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `entry` | `speed/GraphEval` | modify | yes | `combat.action_speed` | instance:opaquePtr (rcx), pass:u8 (r8b), deltaSeconds:f32 (xmm3) | deltaSeconds:f32 (xmm3) |
| `poseReady` | `anim/GraphPoseReady` | observe (mutates memory) | yes | `visuals.bone_layer` | instance:opaquePtr (rdi), poseStack:opaquePtr (rcx), graph:constOpaquePtr (r14), pass:u8 (r15b) | - |

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `combat.graphEval#nodeEval` | Animation Graph Evaluator: Node Evaluation | `combat.graphNodeEval` | client | `speed/GraphEval.NodeEvalCall` | Evaluates a node of the animation graph. |

### `combat.pvpFactionOf`

Reads an entity's effective faction byte within an impact NativeCtx (direct Faction component or ImpactHierarchy root's faction).

- Stable id: `0x003600bd`
- Symbol: `combat/pvp.FactionOf` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: ctx: opaquePtr (rcx), entity: entityId (edx)
- Returns: `u8`

### `combat.isEnemyFaction`

Pure faction-table predicate returning true when factionA treats factionB as hostile.

- Stable id: `0x003600be`
- Symbol: `combat/pvp.IsEnemyFaction` (both, any, win64)
- Stability: service; capability: `combat.pvp`
- Parameters: factionA: u8 (cl), factionB: u8 (dl)
- Returns: `bool`

### `combat.isFriendFaction`

Pure faction-table predicate returning true when factionA treats factionB as friendly.

- Stable id: `0x003600bf`
- Symbol: `combat/pvp.IsFriendFaction` (both, any, win64)
- Stability: service; capability: `combat.pvp`
- Parameters: factionA: u8 (cl), factionB: u8 (dl)
- Returns: `bool`

### `combat.pvpListCount`

Returns the element count of an impact entity list handle inside an impact native call.

- Stable id: `0x003600c0`
- Symbol: `combat/pvp.ListCount` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: store: opaquePtr (rcx), impact: entityId (edx), listHandle: u64 (r8)
- Returns: `u32`

### `combat.pvpListElement`

Reads one entity id by index from an impact entity list inside an impact native call.

- Stable id: `0x003600c1`
- Symbol: `combat/pvp.ListElement` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: ctx: opaquePtr (rcx), listHandle: u64 (rdx), index: u32 (r8d), selfEntity: entityId (r9d)
- Returns: `entityId`

### `combat.pvpListRemove`

Removes one entity by index from an impact entity list inside an impact native call.

- Stable id: `0x003600c2`
- Symbol: `combat/pvp.ListRemove` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: store: opaquePtr (rcx), impact: entityId (edx), listHandle: u64 (r8), index: u32 (r9d)
- Returns: `void`

### `limits.altarLimit`

Computes the world's allowed Flame Altar cap from BalancingRegistry and the current Flame level.

- Stable id: `0x003600c3`
- Symbol: `limits/AltarLimit` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: balancing: opaquePtr (rcx), flameLevel: u32 (edx)
- Returns: `u32`

### `rules.inventoryPay`

Primary inventory cost payment helper used by recipes and storage upgrades (returns 0 when paid). Entry-hooked via RawHook in rules.cpp (scoped by return address for free crafting, storage upgrades, and station outputs).

- Stable id: `0x003600c4`
- Symbol: `rules/InventoryPay` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: tx: opaquePtr (rcx), costs: opaquePtr (rdx), owner: entityId (r8d), multiplier: u32 (r9d), extra: opaquePtr (stack0)
- Returns: `u32`

### `rules.terrainDamage`

Computes terraforming damage for one material hardness category and class. Entry-hooked via RawHook in rules.cpp; re-invoked with softer hardness categories for MINE_ANY in tuning.cpp.

- Stable id: `0x003600c5`
- Symbol: `rules/TerrainDamage` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: resultOut: sretPtr (rcx), settings: opaquePtr (rdx), setup: opaquePtr (r8), hardness: u8 (r9b), materialClass: u8 (stack0)
- Returns: `opaquePtr`

### `rules.glideStep`

Per-step HangGliding mover inside locomotion_execution (server world and client prediction). Entry-hooked via RawHook in rules.cpp for glide boost and altitude hold.

- Stable id: `0x003600c6`
- Symbol: `rules/GlideStep` (both, jobWorker, win64)
- Stability: service; capability: `rules.glide`
- Parameters: iterator: opaquePtr (rcx)
- Returns: `void`

### `rules.flightMover`

BuildingFlying mover inside locomotion_execution (server world and client prediction). Entry-hooked via RawHook in flight.cpp to inject vertical climb/sink input and pin spring-acceleration rows.

- Stable id: `0x003600c7`
- Symbol: `rules/FlightMover` (both, jobWorker, win64)
- Stability: service; capability: `rules.flight`
- Parameters: iterator: opaquePtr (rcx)
- Returns: `void`

### `rules.resolveActorCollider`

Per-entity collision sweep step of resolve_actor_collider (server world and client prediction). Entry-hooked via RawHook in noclip.cpp to temporarily clear MovementCollider.isEnabled during Kiln flight NoClip.

- Stable id: `0x003600c8`
- Symbol: `rules/ResolveActorCollider` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: ctx: opaquePtr (rcx), iterator: opaquePtr (rdx), inertialFrame: opaquePtr (r8), platformFrame: opaquePtr (r9), arg5: opaquePtr (stack0), writeSlots: opaquePtr (stack1), arg7: opaquePtr (stack2), arg8: opaquePtr (stack3), arg9: opaquePtr (stack4)
- Returns: `void`

### `rules.quatRotate`

Rotates a float3 vector by a unit quaternion and writes the result to resultOut (also listed in server.d/hooks.json with invoke=any).

- Stable id: `0x003600c9`
- Symbol: `rules/QuatRotate` (both, any, win64)
- Stability: advanced; capability: `-`
- Parameters: resultOut: opaquePtr (rcx), rotation: constOpaquePtr (rdx), vector: constOpaquePtr (r8)
- Returns: `opaquePtr`

### `rules.stepDelta`

Reads the current simulation step delta time (int64 nanoseconds) from an ECS ProgramContext into deltaOut.

- Stable id: `0x003600ca`
- Symbol: `rules/StepDelta` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: ctx: opaquePtr (rcx), deltaOut: opaquePtr (rdx)
- Returns: `opaquePtr`

### `decisions.pickupInRange`

Walk-over pickup helper called by loot_pickup_in_range. Hooked at entry via checked MidHook2 (priority 100) because trailing stack argument layout varies across game builds (sigdb events/pickup.receiver_arg, events/pickup.feedback_arg).

- Stable id: `0x003600cb`
- Symbol: `events/PickupInRange` (both, jobWorker, win64)
- Stability: service; capability: `events.pickup`
- Parameters: resultOut: sretPtr (rcx), ctx: opaquePtr (rdx), source: constOpaquePtr (r8), arg4: constOpaquePtr (r9)
- Returns: `opaquePtr`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `entry` | `events/PickupInRange` | modify | yes | `events.pickup` | resultOut:opaquePtr (rcx), ctx:opaquePtr (rdx), source:constOpaquePtr (r8), templateSlot:constOpaquePtr (r9), stackPtr:opaquePtr (rsp) | returnVal:opaquePtr (rax), trampolineRsp:opaquePtr (trampoline_rsp) |

### `decisions.buildBlockLoop`

Scope anchor for the event loop head of player_building_blueprints (blocks and blueprints): the program has collected its window's sequence events into a local array and looked at none of them (kiln.decisions, kind 32).

- Stable id: `0x0036028d`
- Symbol: `events/BuildBlockHead` (both, jobWorker, win64)
- Stability: service; capability: `events.build.pieces`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `head` | `events/BuildBlockHead` | observe (mutates memory) | yes | `events.build.pieces` | frameBase:opaquePtr (rbp), material:constOpaquePtr (rsi), programCtx:opaquePtr (r15) | - |

### `decisions.buildPropLoop`

Scope anchor for the event loop head of player_building_place_prop: the program has collected its window's sequence events into a local array and looked at none of them (kiln.decisions, kind 32).

- Stable id: `0x0036028e`
- Symbol: `events/BuildPropHead` (both, jobWorker, win64)
- Stability: service; capability: `events.build.pieces`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `head` | `events/BuildPropHead` | observe (mutates memory) | yes | `events.build.pieces` | frameBase:opaquePtr (rbp), programCtx:opaquePtr (r15) | - |

### `decisions.buildCursorTransform`

The placement programs' cursor transform selector: copies the 0x38-byte transform both programs place with (the PlayerInput's cursor input, or its second transform in two actor states) into out and returns out. A leaf that only reads its arguments.

- Stable id: `0x0036028f`
- Symbol: `events/BuildCursorTransform` (both, jobWorker, win64)
- Stability: service; capability: `events.build.pieces`
- Parameters: out: opaquePtr (rcx), actor: constOpaquePtr (rdx), input: constOpaquePtr (r8)
- Returns: `opaquePtr`

### `gameplay.terraformImpact`

Impact native executing terrain dig/rake/overgrowth/decay edits. Entry-hooked via chained RawHooks in rules/rules.cpp (t_digger tracking, before kiln.gameplay) and rules/tuning.cpp (radius/damage scaling under owner kiln.rules.tuning, before kiln.tools,kiln.gameplay,kiln.rules).

- Stable id: `0x003600cc`
- Symbol: `gameplay/TerraformImpact` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: resultOut: sretPtr (rcx), args: opaquePtr (rdx), ctx: opaquePtr (r8)
- Returns: `opaquePtr`

### `core.simStep`

Steps a game world (server, client, or prediction) for one simulation tick (native/core/src/tick.cpp; fallback storage capture in native/services/spawn/game.cpp).

- Stable id: `0x003600cd`
- Symbol: `SimStep` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: storage: opaquePtr (rcx), ticked: u64 (rdx), arg2: u64 (r8), arg3: u64 (r9)
- Returns: `u64`

### `spawn.spawnWrapper`

Creates an entity in the server world from a 16-byte template GUID and a SpawnSlice of initial component overrides (native/services/spawn/game.cpp, build/build.cpp).

- Stable id: `0x003600ce`
- Symbol: `SpawnWrapper` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: world: opaquePtr (rcx), templateGuid: constOpaquePtr (rdx), components: constOpaquePtr (r8)
- Returns: `entityId`

### `world.observerList`

Builds per-player streaming observer points once per world step (native/services/world/area.cpp, relevance_range.cpp). Hooked lazily before for kept-area hot points and after for per-template visibility-range entity snapshots.

- Stable id: `0x003600cf`
- Symbol: `world/ObserverList` (both, any, win64)
- Stability: internal; capability: `world.keep_area.relevance`
- Parameters: block: opaquePtr (rcx), storage: opaquePtr (rdx), simd: u8 (r8b)
- Returns: `opaquePtr`

### `world.relevanceScalar`

Evaluates per-player replication relevance masks for one entity on the scalar path (native/services/world/relevance_range.cpp). Hooked lazily only when a mod sets a custom creature visibility range.

- Stable id: `0x003602a5`
- Symbol: `world/RelevanceScalar` (both, jobWorker, win64)
- Stability: internal; capability: `world.relevance_range`
- Parameters: track: constOpaquePtr (rcx), masks: opaquePtr (rdx), position: constOpaquePtr (r8), thresholds: constOpaquePtr (r9), observers: constOpaquePtr (stack0)
- Returns: `void`

### `world.relevanceAvx2`

Evaluates per-player replication relevance masks for one entity on the AVX2 path (native/services/world/relevance_range.cpp). Hooked lazily only when a mod sets a custom creature visibility range.

- Stable id: `0x003602a6`
- Symbol: `world/RelevanceAvx2` (both, jobWorker, win64)
- Stability: internal; capability: `world.relevance_range`
- Parameters: track: constOpaquePtr (rcx), masks: opaquePtr (rdx), position: constOpaquePtr (r8), thresholds: constOpaquePtr (r9), observers: constOpaquePtr (stack0)
- Returns: `void`

### `world.despawnGather`

Gathers player positions for conditional creature despawn checks (native/services/world/area.cpp). Hooked lazily; filters caller against world/DespawnGatherReturn and appends kept-area positions to list after original runs.

- Stable id: `0x003600d0`
- Symbol: `world/DespawnGather` (both, jobWorker, win64)
- Stability: internal; capability: `world.keep_area.creatures`
- Parameters: list: opaquePtr (rcx), query: opaquePtr (rdx)
- Returns: `u64`

### `world.sceneCellUnload`

Unloads a single far scene cell from world storage (native/services/world/area.cpp). Hooked lazily; cancels unload and returns 0 when the cell is covered by a kept-area lease.

- Stable id: `0x003600d1`
- Symbol: `world/SceneCellUnload` (both, any, win64)
- Stability: internal; capability: `world.keep_area.cells`
- Parameters: storage: opaquePtr (rcx), cell: opaquePtr (rdx)
- Returns: `u64`

### `world.iterNext`

Advances an ECS program slice iterator to the next entity (native/services/world/programs.cpp).

- Stable id: `0x003600d2`
- Symbol: `world/IterNext` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: ctx: opaquePtr (rcx), iter: opaquePtr (rdx), size: u32 (r8d)
- Returns: `bool`

### `world.queuePush`

Allocates a command-buffer record for a deferred entity mutation inside an ECS program update (native/services/world/programs.cpp).

- Stable id: `0x003600d3`
- Symbol: `world/QueuePush` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: cmdBuf: opaquePtr (rcx), queue: opaquePtr (rdx), kind: u8 (r8b), size: u32 (r9d), entity: entityId (stack0)
- Returns: `opaquePtr`

### `world.markWritten`

Marks a declared write-slot component dirty in the server world's change tracker for replication and persistence (native/services/world/programs.cpp).

- Stable id: `0x003600d4`
- Symbol: `world/MarkWritten` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: tracker: opaquePtr (rcx), maskA: opaquePtr (rdx), maskB: opaquePtr (r8), entityRec: opaquePtr (r9), typeIndex: u16 (stack0), variant: u8 (stack1)
- Returns: `void`

### `items.commandCreateEntity`

Queues an entity creation command with initial component specs (native/services/spawn/game.cpp; visuals calls it to spawn non-player held visual entities). Post-hook records entity ownership graph entries using thread-local hints and spec components.

- Stable id: `0x003600d5`
- Symbol: `items/CommandCreateEntity` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: queue: opaquePtr (rcx), outId: opaquePtr (rdx), meta: u32 (r8d), idOverride: entityId (r9d), spec: constOpaquePtr (stack0)
- Returns: `opaquePtr`

### `items.cmdDestroyEntity`

Queues a destroy command for one entity in a program's command buffer; visuals removes the held visual entities it spawned for non-player characters (in a dedicated server, or in a hosting client's server world).

- Stable id: `0x00360238`
- Symbol: `items/CmdDestroyEntity` (both, jobWorker, win64)
- Stability: internal; capability: `visuals.equipment`
- Parameters: queue: opaquePtr (rcx), sourceEntity: entityId (edx), targetEntity: entityId (r8d)
- Returns: `u8`

### `gameplay.emitEvent`

Allocates a payload slot in a job's event buffer for an outgoing ECS event (native/services/world/programs.cpp, creatures/program.cpp).

- Stable id: `0x003600d6`
- Symbol: `gameplay/EmitEvent` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: buffer: opaquePtr (rcx), eventHash: u32 (edx), size: u32 (r8d), programId: u16 (r9w)
- Returns: `opaquePtr`

### `gameplay.jobProgramId`

Returns the u16 program ID of an ECS program job for event emission (native/services/world/programs.cpp, creatures/program.cpp).

- Stable id: `0x003600d7`
- Symbol: `gameplay/JobProgramId` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: job: opaquePtr (rcx)
- Returns: `u16`

### `gameplay.jobEventBuffer`

Returns the outgoing event buffer pointer of an ECS program job (native/services/world/programs.cpp, creatures/program.cpp).

- Stable id: `0x003600d8`
- Symbol: `gameplay/JobEventBuffer` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: job: opaquePtr (rcx)
- Returns: `opaquePtr`

### `types.programRunner`

Executes one scheduled ECS program slice (native/services/world/wraps.cpp). The runner has one typed hook, shared through gate-function subscriptions: kiln.world's checked on_runner_before/on_runner_after at priority 1000 (label 'world/slice-record') keep the engine's slice record on a per-thread nesting stack for WhenArchetype filters, and kiln.types' runner_before/runner_after at priority 0 (label 'types/ProgramRunner') skip switched-off systems and time slices.

- Stable id: `0x003600d9`
- Symbol: `types/ProgramRunner` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: storage: opaquePtr (rcx), slice: opaquePtr (rdx), index: u64 (r8), worker: u64 (r9)
- Returns: `void`

### `abilities.spawnFromImpact`

Impact VM helper that spawns an entity during ability/impact execution (native/services/spawn/game.cpp). Hooked to push a thread-local ownership hint before CommandCreateEntity runs.

- Stable id: `0x003600da`
- Symbol: `abilities/SpawnFromImpact` (both, jobWorker, win64)
- Stability: internal; capability: `spawn.owner`
- Parameters: nativeCtx: opaquePtr (rcx), spawnParams: constOpaquePtr (rdx)
- Returns: `entityId`

### `tools.terrainConfigLookup`

Looks up a terrain material configuration record (material < 128) in TerraformingEfficiencyRegistry (native/services/build/block_runtime.cpp, block_engine_win.cpp).

- Stable id: `0x003600db`
- Symbol: `tools/TerrainConfigLookup` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: registry: opaquePtr (rcx), materialId: u8 (dl)
- Returns: `constOpaquePtr`

### `creatures.handleCondition`

Evaluates an enemy01 FSM transition condition (native/services/creatures/ai.cpp). Observed at entry via MidHook2 with sites-creatures.json contract.

- Stable id: `0x003600dc`
- Symbol: `creatures/HandleCondition` (both, jobWorker, win64)
- Stability: service; capability: `creatures.ai`
- Parameters: ctx: opaquePtr (rcx), condition: u8 (dl)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `entry` | `creatures/HandleCondition` | observe | no | `creatures.ai` | ctx:opaquePtr (rcx), condition:u8 (dl) | - |

### `creatures.setState`

Transitions an enemy01 creature to a new FSM state (native/services/creatures/ai.cpp). Observed at entry via MidHook2 with sites-creatures.json contract.

- Stable id: `0x003600dd`
- Symbol: `creatures/SetState` (both, jobWorker, win64)
- Stability: service; capability: `creatures.ai`
- Parameters: ctx: opaquePtr (rcx), state: u8 (dl)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `entry` | `creatures/SetState` | observe | no | `creatures.ai` | ctx:opaquePtr (rcx), state:u8 (dl) | - |

### `creatures.behaviorUpdate`

Per-entity enemy01 behavior update entry (native/services/creatures/ai.cpp, rules.cpp). Hooked lazily at entry via MidHook2 for private-copy diagnostics and out-of-bounds behavior index clamping.

- Stable id: `0x003600de`
- Symbol: `creatures/BehaviorUpdate` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: ctx: opaquePtr (rcx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `entry` | `creatures/BehaviorUpdate` | observe (mutates memory) | no | `-` | ctx:opaquePtr (rcx) | - |

### `creatures.entityMapFind`

Looks up an entity's slot index in the storage entity map by EntityId pointer (native/services/creatures/seh.cpp).

- Stable id: `0x003600df`
- Symbol: `creatures/EntityMapFind` (both, serverTick, win64)
- Stability: internal; capability: `creatures.slots`
- Parameters: map: opaquePtr (rcx), entityIdPtr: constOpaquePtr (rdx)
- Returns: `u64`

### `creatures.arsenalFind`

Looks up an EnemyArsenal record pointer in EnemyArsenalRegistry by 16-byte GUID (native/services/creatures/seh.cpp).

- Stable id: `0x003600e0`
- Symbol: `creatures/ArsenalFind` (both, serverTick, win64)
- Stability: internal; capability: `-`
- Parameters: registry: opaquePtr (rcx), guid: constOpaquePtr (rdx)
- Returns: `opaquePtr`

### `creatures.exportJoints`

Exports model-space 4x4 column-major matrices for arbitrary skeleton joint indices from an evaluated animation Pose (native/services/creatures/hit_shapes.cpp).

- Stable id: `0x003602a4`
- Symbol: `anim/ExportJoints` (both, jobWorker, win64)
- Stability: internal; capability: `creatures.hit_shapes`
- Parameters: pose: opaquePtr (rcx), desc: constOpaquePtr (rdx)
- Returns: `void`

### `content.typeByHash`

Looks up a game runtime reflection type descriptor by FNV-1a-32 qualified type hash (native/services/creatures/seh.cpp).

- Stable id: `0x003600e1`
- Symbol: `content/TypeByHash` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: typeHash: u32 (ecx)
- Returns: `opaquePtr`

### `creatures.constraintEval`

Evaluates a single variant constraint in a creature arsenal rule (native/services/creatures/rules.cpp). Hooked lazily to evaluate custom kiln::npc::Constraint variants.

- Stable id: `0x003600e2`
- Symbol: `creatures/ConstraintEval` (both, jobWorker, win64)
- Stability: internal; capability: `creatures.rules`
- Parameters: out: sretPtr (rcx), ctx: opaquePtr (rdx), variant: opaquePtr (r8), extra: opaquePtr (r9)
- Returns: `opaquePtr`

### `creatures.actionExec`

Executes a single variant action in a creature arsenal rule (native/services/creatures/rules.cpp). Hooked lazily to dispatch kiln::npc::Action variants and block refused PlayActionSequence rules.

- Stable id: `0x003600e3`
- Symbol: `creatures/ActionExec` (both, jobWorker, win64)
- Stability: internal; capability: `creatures.rules`
- Parameters: ctx: opaquePtr (rcx), rng: opaquePtr (rdx), variant: opaquePtr (r8), first: u64 (r9)
- Returns: `u64`

### `creatures.selectAttack`

Selects the next attack for a creature given an attack style (native/services/creatures/rules.cpp). Hooked lazily to enforce allow-masks, forced picks, and pending pick overrides; also invoked from force_select.

- Stable id: `0x003600e4`
- Symbol: `creatures/SelectAttack` (both, jobWorker, win64)
- Stability: internal; capability: `creatures.attacks`
- Parameters: out: sretPtr (rcx), ctx: opaquePtr (rdx), style: u64 (r8)
- Returns: `opaquePtr`

### `creatures.attackAvailable`

Checks whether an arsenal attack index is available and returns its target EntityId (native/services/creatures/rules.cpp). Hooked lazily to apply allow-masks and forced attack bypasses.

- Stable id: `0x003600e5`
- Symbol: `creatures/AttackAvailable` (both, jobWorker, win64)
- Stability: internal; capability: `creatures.attacks`
- Parameters: ctx: opaquePtr (rcx), index: u64 (rdx)
- Returns: `entityId`

### `creatures.findAttackBySequence`

Resolves a combo follow-up attack record and index by sequence hash inside AttackExecution (native/services/creatures/rules.cpp). Post-hook clears refused follow-ups.

- Stable id: `0x003600e6`
- Symbol: `creatures/FindAttackBySequence` (both, jobWorker, win64)
- Stability: internal; capability: `creatures.attacks`
- Parameters: out: sretPtr (rcx), ctx: opaquePtr (rdx), sequenceHash: u32 (r8d)
- Returns: `opaquePtr`

### `creatures.setCurrentAttack`

Commits the selected attack index as the creature's active attack (native/services/creatures/rules.cpp). Hooked lazily at entry via modifying MidHook2 matching sites-creatures.json.

- Stable id: `0x003600e7`
- Symbol: `creatures/SetCurrentAttack` (both, jobWorker, win64)
- Stability: service; capability: `creatures.attacks`
- Parameters: ctx: opaquePtr (rcx), index: u8 (dl)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `entry` | `creatures/SetCurrentAttack` | modify | no | `creatures.attacks` | ctx:opaquePtr (rcx), index:u8 (dl) | index:u8 (dl) |

### `creatures.beginAttack`

Starts executing a selected creature attack from an arsenal rule action (native/services/creatures/rules.cpp).

- Stable id: `0x003600e8`
- Symbol: `creatures/BeginAttack` (both, jobWorker, win64)
- Stability: internal; capability: `creatures.attacks`
- Parameters: ctx: opaquePtr (rcx), selection: constOpaquePtr (rdx), arg2: u32 (r8d), arg3: u64 (r9)
- Returns: `void`

### `creatures.currentTarget`

Returns the current target EntityId of an enemy01 behavior context (native/services/creatures/rules.cpp).

- Stable id: `0x003600e9`
- Symbol: `creatures/CurrentTarget` (both, jobWorker, win64)
- Stability: internal; capability: `creatures.attacks`
- Parameters: ctx: opaquePtr (rcx)
- Returns: `entityId`

### `spawn.actorSpawnEntity`

Builds an actor sequence spawn. Spawn tracks ownership and Quests can refuse a Summoning Staff placement before the game queues a create or a move.

- Stable id: `0x003600ea`
- Symbol: `spawn/ActorSpawnEntity` (both, jobWorker, win64)
- Stability: internal; capability: `spawn.owner`
- Parameters: actorIter: opaquePtr (rcx), params: constOpaquePtr (rdx)
- Returns: `u8`

### `queries.resetBoundsSet`

Sets the scene's out-of-bounds player reset boxes (native/services/queries/ground.cpp). Post-hook copies box 0 from keen::SceneResetPlayersOutOfBounds source.

- Stable id: `0x003600eb`
- Symbol: `queries/ResetBoundsSet` (both, any, win64)
- Stability: internal; capability: `queries.playable_bounds`
- Parameters: manager: opaquePtr (rcx), source: constOpaquePtr (rdx), arg2: opaquePtr (r8), arg3: opaquePtr (r9)
- Returns: `opaquePtr`

### `queries.fogSample`

Samples shroud fog state and 18 fog-level weights at a 32.32 fixed-point world position (native/services/queries/ground.cpp, seh.cpp).

- Stable id: `0x003600ec`
- Symbol: `queries/FogSample` (both, serverTick, win64)
- Stability: service; capability: `queries.shroud`
- Parameters: answer: sretPtr (rcx), query: constOpaquePtr (rdx), position: constOpaquePtr (r8)
- Returns: `void`

### `queries.pathQueryDefaults`

Fills a 0x110-byte pathfinding query structure with engine defaults (native/services/queries/path.cpp, seh.cpp).

- Stable id: `0x003600ed`
- Symbol: `queries/PathQueryDefaults` (both, jobWorker, win64)
- Stability: service; capability: `queries.path`
- Parameters: query: opaquePtr (rcx)
- Returns: `opaquePtr`

### `queries.createPathQuery`

Queues an asynchronous pathfinding query via an ECS program command buffer (native/services/queries/path.cpp, seh.cpp).

- Stable id: `0x003600ee`
- Symbol: `queries/CreatePathQuery` (both, jobWorker, win64)
- Stability: service; capability: `queries.path`
- Parameters: commandBuffer: opaquePtr (rcx), outId: opaquePtr (rdx), query: constOpaquePtr (r8)
- Returns: `opaquePtr`

### `queries.getPathQueryResult`

Polls a queued pathfinding query result from inside an ECS program update (native/services/queries/path.cpp, seh.cpp).

- Stable id: `0x003600ef`
- Symbol: `queries/GetPathQueryResult` (both, jobWorker, win64)
- Stability: service; capability: `queries.path`
- Parameters: ctx: opaquePtr (rcx), out: opaquePtr (rdx), id: u32 (r8d), acceptDirty: bool (r9b)
- Returns: `bool`

### `queries.destroyPathQuery`

Queues destruction of a pathfinding query via an ECS program command buffer (native/services/queries/path.cpp, seh.cpp).

- Stable id: `0x003600f0`
- Symbol: `queries/DestroyPathQuery` (both, jobWorker, win64)
- Stability: service; capability: `queries.path`
- Parameters: commandBuffer: opaquePtr (rcx), ownerEntity: entityId (edx), id: u32 (r8d)
- Returns: `bool`

### `queries.voxelRay`

Casts the game's first-voxel-surface ray on ecs::VoxelGrid (native/services/queries/queries.cpp, seh.cpp).

- Stable id: `0x003600f1`
- Symbol: `queries/VoxelRay` (both, serverTick, win64)
- Stability: service; capability: `-`
- Parameters: hit: sretPtr (rcx), voxelGrid: opaquePtr (rdx), from: constOpaquePtr (r8), to: constOpaquePtr (r9), options: constOpaquePtr (stack0)
- Returns: `opaquePtr`

### `queries.waterServerUpdate`

GameServer update step that accesses the WaterSimulationServer resource (native/services/queries/water.cpp). Observed to capture GameServer*, verify update thread, and guard reentrancy.

- Stable id: `0x003600f2`
- Symbol: `queries/WaterServerUpdate` (both, serverTick, win64)
- Stability: internal; capability: `-`
- Parameters: server: opaquePtr (rcx), arg: opaquePtr (rdx)
- Returns: `void`

### `queries.waterInside`

Tests whether a 32.32 fixed-point world position is beneath the water surface (native/services/queries/water.cpp, seh.cpp).

- Stable id: `0x003600f3`
- Symbol: `queries/WaterInside` (both, serverTick, win64)
- Stability: service; capability: `queries.water`
- Parameters: sim: opaquePtr (rcx), position: constOpaquePtr (rdx)
- Returns: `u8`

### `queries.waterInArea`

Tests whether a 32.32 fixed-point world position lies inside the water simulation bounds (native/services/queries/water.cpp, seh.cpp).

- Stable id: `0x003600f4`
- Symbol: `queries/WaterInArea` (both, serverTick, win64)
- Stability: service; capability: `queries.water_write`
- Parameters: sim: opaquePtr (rcx), position: constOpaquePtr (rdx)
- Returns: `u8`

### `queries.waterAdd`

Adds water units (1/256 cell) to the server water simulation at a position and radius (native/services/queries/water.cpp, seh.cpp).

- Stable id: `0x003600f5`
- Symbol: `queries/WaterAdd` (both, serverTick, win64)
- Stability: service; capability: `queries.water_write`
- Parameters: out: sretPtr (rcx), sim: opaquePtr (rdx), position: constOpaquePtr (r8), units: u32 (r9d), radius: f32 (stack0), asSphere: u8 (stack1)
- Returns: `opaquePtr`

### `queries.waterRemove`

Removes up to units water (1/256 cell) around a 32.32 fixed-point position and returns units removed (native/services/queries/water.cpp, seh.cpp).

- Stable id: `0x003600f6`
- Symbol: `queries/WaterRemove` (both, serverTick, win64)
- Stability: service; capability: `queries.water_write`
- Parameters: sim: opaquePtr (rcx), position: constOpaquePtr (rdx), units: u32 (r8d), radius: f32 (xmm3)
- Returns: `u32`

### `queries.waterClearBox`

Clears all water layers inside a 16-byte-aligned world-metre AABB (native/services/queries/water.cpp, seh.cpp).

- Stable id: `0x003600f7`
- Symbol: `queries/WaterClearBox` (both, serverTick, win64)
- Stability: service; capability: `queries.water_write`
- Parameters: sim: opaquePtr (rcx), box: constOpaquePtr (rdx)
- Returns: `void`

### `build.buildingConfigFind`

Looks up a building block material config entry (material - 128) in TerraformingEfficiencyRegistry (native/services/build/block_runtime.cpp, block_engine_win.cpp).

- Stable id: `0x003600f8`
- Symbol: `build/BuildingConfigFind` (both, serverTick, win64)
- Stability: service; capability: `build.block_metadata`
- Parameters: registry: opaquePtr (rcx), buildingMaterialId: u8 (dl)
- Returns: `constOpaquePtr`

### `build.baseColumnAcquire`

Acquires a locked read handle (0xA0 bytes) to a baked world voxel column for provenance checks (native/services/build/block_runtime.cpp, block_engine_win.cpp).

- Stable id: `0x003600f9`
- Symbol: `build/BaseColumnAcquire` (both, serverTick, win64)
- Stability: internal; capability: `build.block_provenance`
- Parameters: handleOut: sretPtr (rcx), editor: opaquePtr (rdx), level: u32 (r8d), packedXZ: u64 (r9)
- Returns: `opaquePtr`

### `build.baseColumnSeekBrick`

Seeks to brick Y inside an acquired baked voxel column handle (+0x30) (native/services/build/block_runtime.cpp, block_engine_win.cpp).

- Stable id: `0x003600fa`
- Symbol: `build/BaseColumnSeekBrick` (both, serverTick, win64)
- Stability: internal; capability: `build.block_provenance`
- Parameters: seekState: opaquePtr (rcx), brickY: u32 (edx)
- Returns: `u8`

### `build.baseBrickDecode`

Decompresses a baked voxel brick into 512 16-bit cells (native/services/build/block_runtime.cpp, block_engine_win.cpp).

- Stable id: `0x003600fb`
- Symbol: `build/BaseBrickDecode` (both, serverTick, win64)
- Stability: internal; capability: `build.block_provenance`
- Parameters: resultOut: sretPtr (rcx), dstSpan: opaquePtr (rdx), srcSpan: opaquePtr (r8)
- Returns: `opaquePtr`

### `build.baseColumnRelease`

Releases the loader reference held by a BaseColumnAcquire handle (native/services/build/block_runtime.cpp, block_engine_win.cpp).

- Stable id: `0x003600fc`
- Symbol: `build/BaseColumnRelease` (both, serverTick, win64)
- Stability: internal; capability: `build.block_provenance`
- Parameters: loader: opaquePtr (rcx), columnId: u32 (edx)
- Returns: `void`

### `build.voxelDamageGet`

Reads current crack damage (0..255) for a building voxel cell from ServerVoxelDamageSystem (native/services/build/block_runtime.cpp, block_engine_win.cpp).

- Stable id: `0x003600fd`
- Symbol: `build/VoxelDamageGet` (both, serverTick, win64)
- Stability: service; capability: `build.block_damage`
- Parameters: store: opaquePtr (rcx), cell: constOpaquePtr (rdx)
- Returns: `u8`

### `build.voxelDamageAdd`

Applies crack damage to a building voxel cell in ServerVoxelDamageSystem and returns updated damage (native/services/build/block_runtime.cpp, block_engine_win.cpp).

- Stable id: `0x003600fe`
- Symbol: `build/VoxelDamageAdd` (both, serverTick, win64)
- Stability: service; capability: `build.block_damage`
- Parameters: store: opaquePtr (rcx), nowNs: s64 (rdx), tick: u32 (r8d), cell: constOpaquePtr (r9), amount: u8 (stack0)
- Returns: `u8`

### `build.voxelGridRead`

Reads a 3D box of voxel cells from ecs::VoxelGrid (native/services/build/build.cpp, voxel.cpp, seh.cpp).

- Stable id: `0x003600ff`
- Symbol: `build/VoxelGridRead` (both, serverTick, win64)
- Stability: service; capability: `build.read`
- Parameters: req: opaquePtr (rcx), wrapper: opaquePtr (rdx)
- Returns: `bool`

### `build.voxelGridReady`

Checks whether the voxel streaming tile containing a world-space f32[4] point is loaded (native/services/build/build.cpp, voxel.cpp, seh.cpp).

- Stable id: `0x00360100`
- Symbol: `build/VoxelGridReady` (both, serverTick, win64)
- Stability: service; capability: `build.read`
- Parameters: wrapper: opaquePtr (rcx), point4: opaquePtr (rdx)
- Returns: `bool`

### `build.voxelWrite`

Writes exact voxel cells into VoxelWorld and commits modified 8x8x8 blocks through StoreCommit (native/services/build/build.cpp, voxel.cpp, seh.cpp).

- Stable id: `0x00360101`
- Symbol: `build/VoxelWrite` (both, serverTick, win64)
- Stability: service; capability: `-`
- Parameters: voxelWorld: opaquePtr (rcx), span: opaquePtr (rdx), dims: constOpaquePtr (r8), origin: constOpaquePtr (r9)
- Returns: `void`

### `build.noBuildZoneQuery`

Tests a world-metre AABB against BuildZoneSystem dynamic and no-build zone lists (native/services/build/build.cpp, placement.cpp, seh.cpp).

- Stable id: `0x00360102`
- Symbol: `build/NoBuildZoneQuery` (both, serverTick, win64)
- Stability: service; capability: `build.placement`
- Parameters: out: sretPtr (rcx), bzs: opaquePtr (rdx), box: constOpaquePtr (r8), kinds: u8 (r9b), exclude: u32 (stack0)
- Returns: `opaquePtr`

### `build.playableAreaContains`

Tests whether a 32.32 fixed-point world position lies inside the world's playable-area boxes (native/services/build/build.cpp, placement.cpp, seh.cpp).

- Stable id: `0x00360103`
- Symbol: `build/PlayableAreaContains` (both, serverTick, win64)
- Stability: service; capability: `build.placement`
- Parameters: bzs: opaquePtr (rcx), pos: constOpaquePtr (rdx)
- Returns: `bool`

### `build.saveRegions`

Builds the list of 0x30-byte regions persisted during a world save or queried by base systems (native/services/build/regions.cpp). Compares caller() against build/RetSaveRegions* and appends Kiln save boxes only for world saves.

- Stable id: `0x00360104`
- Symbol: `build/SaveRegions` (both, any, win64)
- Stability: internal; capability: `build.persist`
- Parameters: resultOut: sretPtr (rcx), list: opaquePtr (rdx), zones: opaquePtr (r8)
- Returns: `opaquePtr`

### `build.waterSaveRecord`

Serializes water columns for one save-region record during a world save (native/services/build/regions.cpp). Substitutes a 16-byte-aligned adjusted box pointer (r8) for Kiln boxes and half-cell-rounded base boxes.

- Stable id: `0x00360105`
- Symbol: `build/WaterSaveRecord` (both, any, win64)
- Stability: internal; capability: `build.persist`
- Parameters: blob: opaquePtr (rcx), stat: opaquePtr (rdx), box: constOpaquePtr (r8), sim: opaquePtr (r9)
- Returns: `u8`

### `core.registerSingleton`

Registers an ECS world singleton (e.g. g38_items::ItemRegistry) on server or client world startup (native/services/content/newcontent.cpp).

- Stable id: `0x00360106`
- Symbol: `RegisterSingleton` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: world: opaquePtr (rcx), name: constOpaquePtr (rdx), object: opaquePtr (r8), options: opaquePtr (r9)
- Returns: `u64`

### `core.waitWorldJobs`

Drains in-flight ECS jobs for the server world before synchronous save pumping (native/services/saves/saves.cpp).

- Stable id: `0x00360107`
- Symbol: `WaitWorldJobs` (both, serverTick, win64)
- Stability: service; capability: `-`
- Parameters: world: opaquePtr (rcx)
- Returns: `void`

### `content.defaultInventoryAcquire`

Acquires a DefaultInventory drop table resource by 16-byte GUID; observed after call to index loaded drop tables (native/services/content/content.cpp).

- Stable id: `0x00360108`
- Symbol: `content/DefaultInventoryAcquire` (both, jobWorker, win64)
- Stability: service; capability: `content.drops`
- Parameters: out: sretPtr (rcx), resourceSystem: opaquePtr (rdx), key: constOpaquePtr (r8)
- Returns: `opaquePtr`

### `content.itemRegistryUpdate`

Updates an ItemRegistry after item resources load; wrapped to sync Kiln custom items early (native/services/content/newcontent.cpp).

- Stable id: `0x00360109`
- Symbol: `content/ItemRegistryUpdate` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: registry: opaquePtr (rcx), arg1: u64 (rdx), arg2: u64 (r8), arg3: u64 (r9)
- Returns: `u64`

### `content.lootItems`

Returns a LootSpan* of candidate loot items from the loot registry; wrapped to append/filter Kiln loot entries (native/services/content/newcontent.cpp).

- Stable id: `0x0036010a`
- Symbol: `content/LootItems` (both, jobWorker, win64)
- Stability: service; capability: `content.loot_new`
- Parameters: out: sretPtr (rcx), lootRegistry: opaquePtr (rdx)
- Returns: `opaquePtr`

### `content.locaLookup`

Resolves a localized UTF-8 string view from the client LocaPool by 32-bit LocaId (native/services/content/newcontent.cpp).

- Stable id: `0x0036010b`
- Symbol: `content/LocaLookup` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: out: sretPtr (rcx), pool: opaquePtr (rdx), id: u32 (r8d)
- Returns: `opaquePtr`

### `content.locaRecord`

Resolves a localization record struct from the client LocaPool by 32-bit LocaId (native/services/content/newcontent.cpp).

- Stable id: `0x0036010c`
- Symbol: `content/LocaRecord` (client, clientMain, win64)
- Stability: service; capability: `content.loca`
- Parameters: out: sretPtr (rcx), pool: opaquePtr (rdx), id: u32 (r8d)
- Returns: `opaquePtr`

### `content.locaSlotFind`

Finds a localization view inside a client LocaPool language slot by 32-bit language tag (native/services/content/newcontent.cpp).

- Stable id: `0x0036010d`
- Symbol: `content/LocaSlotFind` (client, clientMain, win64)
- Stability: service; capability: `content.loca_tables`
- Parameters: out: opaquePtr (rcx), slot: opaquePtr (rdx), tag: u32 (r8d)
- Returns: `bool`

### `content.uiTextureGet`

Looks up a UI icon/texture entry in the client UI texture cache by key (native/services/content/newcontent.cpp).

- Stable id: `0x0036010e`
- Symbol: `content/UiTextureGet` (client, clientMain, win64)
- Stability: service; capability: `content.ui_texture`
- Parameters: cache: opaquePtr (rcx), key: constOpaquePtr (rdx), flag: u8 (r8b)
- Returns: `opaquePtr`

### `content.recipeAll`

Returns a Span* of all crafting recipes for client recipe UI; wrapped to merge/filter Kiln recipes (native/services/content/newcontent.cpp).

- Stable id: `0x0036010f`
- Symbol: `content/RecipeAll` (client, clientMain, win64)
- Stability: service; capability: `content.recipe_ui`
- Parameters: out: sretPtr (rcx), recipeRegistry: opaquePtr (rdx)
- Returns: `opaquePtr`

### `content.workshopAll`

Returns a Span* of the game data's workshop records (keen::WorkshopResource), which the client UI scans for the item whose picture stands for a workshop. Kiln answers it with mods' own workshops appended (native/services/content/newcontent.cpp).

- Stable id: `0x003604b1`
- Symbol: `content/WorkshopAll` (client, any, win64)
- Stability: internal; capability: `content.workshop_list`
- Parameters: out: sretPtr (rcx), workshopRegistry: opaquePtr (rdx)
- Returns: `opaquePtr`

### `content.craftMenuCategories`

Populates crafting menu categories for a workshop id; hook syncs custom tabs/categories and may remap workshop in R8D before calling original (native/services/content/newcontent.cpp).

- Stable id: `0x00360110`
- Symbol: `content/CraftMenuCategories` (client, clientMain, win64)
- Stability: service; capability: `content.recipe_menu`
- Parameters: lists: opaquePtr (rcx), arg2: opaquePtr (rdx), workshop: s32 (r8d), arg4: u8 (r9b)
- Returns: `u64`

### `content.itemShown`

Resolves display identity for a craftable/shown item in client UI (native/services/content/newcontent.cpp).

- Stable id: `0x00360111`
- Symbol: `content/ItemShown` (client, clientMain, win64)
- Stability: service; capability: `content.shown_self`
- Parameters: out: sretPtr (rcx), item: constOpaquePtr (rdx)
- Returns: `opaquePtr`

### `gamedata.registerTemplateInfo`

Registers a cloned entity template info in the game's TemplateInfo holder (native/services/content/gamedata_clones.cpp).

- Stable id: `0x00360112`
- Symbol: `gamedata/RegisterTemplateInfo` (both, any, win64)
- Stability: service; capability: `gamedata.template_clones`
- Parameters: holder: opaquePtr (rcx), data: constOpaquePtr (rdx), guid: constOpaquePtr (r8), force: u8 (r9b)
- Returns: `opaquePtr`

### `gamedata.getBuffType`

Looks up a buff definition pointer by 32-bit id in the buff registry; non-this-first parameter order (id in ECX, registry in RDX) (native/services/content/gamedata_clones.cpp).

- Stable id: `0x00360113`
- Symbol: `gamedata/GetBuffType` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: id: u32 (ecx), registry: opaquePtr (rdx)
- Returns: `opaquePtr`

### `gamedata.perkMapCreate`

Makes an empty engine HashMap<u32, Perk*> with the given allocator and room, the function the PerkRegistry loader calls for its id map (native/services/content/gamedata_clones.cpp, perk room).

- Stable id: `0x00360259`
- Symbol: `gamedata/PerkMapCreate` (both, any, win64)
- Stability: internal; capability: `gamedata.perk_map_layout`
- Parameters: map: opaquePtr (rcx), allocator: opaquePtr (rdx), count: u64 (r8), halfLimit: u8 (r9b)
- Returns: `u8`

### `gamedata.perkMapDestroy`

Frees the arrays of an engine HashMap<u32, Perk*> header and zeroes the header: the destroy the map's create runs first, which Kiln calls on a copy of the header of a perk table it replaced (native/services/content/gamedata_clones.cpp, perk room).

- Stable id: `0x0036025c`
- Symbol: `gamedata/PerkMapDestroy` (both, any, win64)
- Stability: internal; capability: `gamedata.perk_map_free`
- Parameters: map: opaquePtr (rcx)
- Returns: `void`

### `limits.giftRange`

Returns the gifting distance squared as a 32-bit float in XMM0; 9-byte leaf (movss xmm0, [rip+d]; ret) whose original bytes are read before hooking (native/services/content/registry/limits.cpp, stage_service.cpp).

- Stable id: `0x00360114`
- Symbol: `limits/GiftRange` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `f32`

### `assets.resourceInit`

Initializes the game's resource service at boot; hooked to capture resource store pointer and inject Kiln resources (native/services/assets/hooks.cpp).

- Stable id: `0x00360115`
- Symbol: `assets/ResourceInit` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: store: opaquePtr (rcx), cfg: opaquePtr (rdx)
- Returns: `s8`

### `assets.resourceByKey`

Resolves a 32-byte resource key (GUID + type hash) to a 32-bit resource handle in the resource service (native/services/assets/hooks.cpp).

- Stable id: `0x00360116`
- Symbol: `assets/ResourceByKey` (both, any, win64)
- Stability: service; capability: `assets.resources`
- Parameters: out: sretPtr (rcx), store: opaquePtr (rdx), key32: constOpaquePtr (r8)
- Returns: `opaquePtr`

### `assets.resourceData`

Returns a DataSpan* pointing to the loaded resource payload for a resource handle (native/services/assets/hooks.cpp).

- Stable id: `0x00360117`
- Symbol: `assets/ResourceData` (both, any, win64)
- Stability: service; capability: `assets.resources`
- Parameters: out: sretPtr (rcx), store: opaquePtr (rdx), handle: u32 (r8d)
- Returns: `opaquePtr`

### `assets.resourceKeyOf`

Reverse-maps a resource handle back to its KeyOfResult* (GUID + type hash) (native/services/assets/hooks.cpp).

- Stable id: `0x00360118`
- Symbol: `assets/ResourceKeyOf` (both, any, win64)
- Stability: service; capability: `assets.resources`
- Parameters: out: sretPtr (rcx), store: opaquePtr (rdx), handle: u32 (r8d)
- Returns: `opaquePtr`

### `assets.resourcesByType`

Returns a TypeList* of resource keys matching a 32-bit resource type hash; hooked to append Kiln resources (native/services/assets/hooks.cpp).

- Stable id: `0x00360119`
- Symbol: `assets/ResourcesByType` (both, any, win64)
- Stability: service; capability: `assets.resources`
- Parameters: out: sretPtr (rcx), store: opaquePtr (rdx), typeHash: u32 (r8d), opt: opaquePtr (r9)
- Returns: `opaquePtr`

### `assets.kfcContentMap`

9-byte leaf accessor returning the KFC content hash map pointer from a reader (mov rax,[rcx+hdr]; add rax,map; ret) (native/services/assets/hooks.cpp).

- Stable id: `0x0036011a`
- Symbol: `assets/KfcContentMap` (both, any, win64)
- Stability: internal; capability: `assets.content`
- Parameters: reader: opaquePtr (rcx)
- Returns: `constOpaquePtr`

### `assets.asyncIoCreate`

Creates the engine's AsyncIo subsystem at boot; wrapped alongside KERNEL32 IAT hooks to serve Kiln virtual files (native/services/assets/hooks.cpp).

- Stable id: `0x0036011b`
- Symbol: `assets/AsyncIoCreate` (both, any, win64)
- Stability: service; capability: `assets.content`
- Parameters: platform: opaquePtr (rcx), cfg: opaquePtr (rdx)
- Returns: `opaquePtr`

### `assets.uiTexturePopulate`

Populates the client UI texture cache key set from UiTextureResource entries; hooked to refill when new Kiln icons arrive (native/services/assets/hooks.cpp).

- Stable id: `0x0036011c`
- Symbol: `assets/UiTexturePopulate` (client, clientMain, win64)
- Stability: service; capability: `assets.ui_icons`
- Parameters: cache: opaquePtr (rcx)
- Returns: `void`

### `net.sessionRead`

Reads the next queued message frame from a game network session channel socket (native/services/net/game.cpp, net.cpp).

- Stable id: `0x0036011d`
- Symbol: `net/SessionRead` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: out: sretPtr (rcx), session: opaquePtr (rdx), socket: opaquePtr (r8)
- Returns: `opaquePtr`

### `net.sessionFree`

Frees a received message frame handle previously returned by net/SessionRead (native/services/net/game.cpp, net.cpp).

- Stable id: `0x0036011e`
- Symbol: `net/SessionFree` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: session: opaquePtr (rcx), handle: opaquePtr (rdx)
- Returns: `void`

### `net.sessionAlloc`

Allocates an outbound message buffer on a session socket; hooked by kiln.repl to track open allocations for send interception (native/services/net/game.cpp, net.cpp, repl/messages.cpp).

- Stable id: `0x0036011f`
- Symbol: `net/SessionAlloc` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: out: sretPtr (rcx), session: opaquePtr (rdx), socket: opaquePtr (r8), spec: constOpaquePtr (r9)
- Returns: `opaquePtr`

### `net.sessionCommit`

Commits an outbound message allocated by SessionAlloc; hooked by kiln.repl to inspect, rewrite, or drop (diverting to SessionAbort) (native/services/net/game.cpp, net.cpp, repl/messages.cpp).

- Stable id: `0x00360120`
- Symbol: `net/SessionCommit` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: session: opaquePtr (rcx), handle: opaquePtr (rdx)
- Returns: `void`

### `net.sessionAbort`

Aborts and releases an uncommitted outbound session buffer handle (native/services/net/game.cpp, net.cpp, repl/messages.cpp).

- Stable id: `0x00360121`
- Symbol: `net/SessionAbort` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: session: opaquePtr (rcx), handle: opaquePtr (rdx)
- Returns: `void`

### `net.sendLoginResult`

Sends a login result/rejection message to a connecting machine peer (native/services/net/game.cpp, net.cpp).

- Stable id: `0x00360122`
- Symbol: `net/SendLoginResult` (both, serverTick, win64)
- Stability: service; capability: `-`
- Parameters: gameServer: opaquePtr (rcx), peer: u32 (edx), reason: u8 (r8b)
- Returns: `u64`

### `net.sessionKickMachine`

Disconnects a machine peer at the network session layer on dedicated servers (native/services/net/game.cpp, net.cpp).

- Stable id: `0x00360123`
- Symbol: `net/SessionKickMachine` (server, serverTick, win64)
- Stability: service; capability: `net.disconnect`
- Parameters: session: opaquePtr (rcx), machine: u32 (edx), ban: u8 (r8b)
- Returns: `void`

### `net.machineLogin`

Handles an incoming machine login/Gameplay Ready control message; hooked to hold vanilla or unverified peers at the admission gate (native/services/net/game.cpp, net.cpp).

- Stable id: `0x00360124`
- Symbol: `net/MachineLogin` (both, serverTick, win64)
- Stability: service; capability: `-`
- Parameters: gameServer: opaquePtr (rcx), peer: u32 (edx), message: constOpaquePtr (r8)
- Returns: `void`

### `net.replicationEnqueue`

Enqueues an entity into a player's replication stream; 5th arg options on stack (stack0); hooked to withhold Kiln-only entities from vanilla/unacked peers (native/services/net/net.cpp).

- Stable id: `0x00360125`
- Symbol: `net/ReplicationEnqueue` (both, jobWorker, win64)
- Stability: service; capability: `net.withhold`
- Parameters: storage: opaquePtr (rcx), player: opaquePtr (rdx), state: opaquePtr (r8), entity: entityId (r9d), options: opaquePtr (stack0)
- Returns: `void`

### `net.serverReceive`

Per-step GameServer receive loop; entry-hooked by kiln.labbot and tapped at 4 mid-sites by kiln.net and kiln.repl (native/services/labbot/labbot.cpp, net/net.cpp, repl/messages.cpp).

- Stable id: `0x00360126`
- Symbol: `net/ServerReceive` (both, serverTick, win64)
- Stability: service; capability: `-`
- Parameters: gameServer: opaquePtr (rcx)
- Returns: `u64`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `syncReturn` | `net/SyncReturn` | observe | no | `-` | gameServerR13:opaquePtr (r13), gameServerR15:opaquePtr (r15) | - |
| `machineRead` | `net/ServerMachineRead` | modify | no | `-` | channelOffset:u64 (r14), machine:u32 (r9d), session:opaquePtr (rdx), socket:opaquePtr (r8) | socket:opaquePtr (r8) |
| `machineDispatch` | `repl/ServerMachineDispatch` | modify | no | `repl.messages.server` | channel:u32 (eax), peerSlot:opaquePtr (rdi), frameBase:opaquePtr (rbp) | nextIp:opaquePtr (rip) |
| `playerDispatch` | `repl/ServerPlayerDispatch` | modify | no | `repl.messages.server` | channel:u32 (eax), playerIndex:u32 (edi), frameBase:opaquePtr (rbp), gameServerR13:opaquePtr (r13), gameServerR15:opaquePtr (r15) | nextIp:opaquePtr (rip) |

### `net.clientReceive`

Per-frame GameClient network receive update; entry-hooked by kiln.net and tapped at 3 mid-sites by kiln.net and kiln.repl (native/services/net/net.cpp, repl/messages.cpp).

- Stable id: `0x00360127`
- Symbol: `net/ClientReceive` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: gameClient: opaquePtr (rcx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `machineRead` | `net/ClientMachineRead` | modify | no | `net.client_take` | channel:u64 (rsi), session:opaquePtr (rdx), socket:opaquePtr (r8) | socket:opaquePtr (r8) |
| `machineDispatch` | `repl/ClientMachineDispatch` | modify | no | `repl.messages.client` | channel:u32 (eax), frameBase:opaquePtr (rbp) | nextIp:opaquePtr (rip) |
| `playerDispatch` | `repl/ClientPlayerDispatch` | modify | no | `repl.messages.client` | channel:u32 (eax), frameBase:opaquePtr (rbp) | nextIp:opaquePtr (rip) |

### `net.clientGameplayReady`

Client Gameplay Ready send trigger; observed via an entry MidHook2 tap (modes == []) so Kiln flushes its channel-12 proof packet before Gameplay Ready goes out (native/services/net/net.cpp).

- Stable id: `0x00360128`
- Symbol: `net/ClientGameplayReady` (client, clientMain, win64)
- Stability: service; capability: `net.client_ready`
- Parameters: gameClient: opaquePtr (rcx), arg1: u64 (rdx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `entry` | `net/ClientGameplayReady` | observe | no | `net.client_ready` | gameClient:opaquePtr (rcx) | - |

### `net.createEntityReader`

Deserializes an entity-create replication message; 5th arg prediction on stack (stack0). Called in lab selftest and tapped at 2 client-guard sites (native/services/net/net.cpp).

- Stable id: `0x00360129`
- Symbol: `net/CreateEntityReader` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: out: sretPtr (rcx), world: opaquePtr (rdx), message: constOpaquePtr (r8), id: u32 (r9d), prediction: u8 (stack0)
- Returns: `opaquePtr`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `templateCall` | `net/CreateTemplateCall` | modify | no | `-` | templateInfo:opaquePtr (r14), frameBase:opaquePtr (rbp), templateGuidXmm:xmm128 (xmm6) | nextIp:opaquePtr (rip) |
| `templateMiss` | `net/CreateTemplateMiss` | observe | no | `net.client_guard` | frameBase:opaquePtr (rbp) | - |

### `net.relevanceStep`

Computes newly relevant entities for one player replication context; called in net lab selftest and hooked by repl loopback harness (native/services/net/net.cpp, repl/loopback.cpp).

- Stable id: `0x0036012a`
- Symbol: `net/RelevanceStep` (server, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: playerCtx: opaquePtr (rcx), world: opaquePtr (rdx)
- Returns: `void`

### `repl.sendStep`

Per-tick replication send coordinator on GameServer (native/services/repl/repl.cpp, stats.cpp).

- Stable id: `0x0036012b`
- Symbol: `repl/SendStep` (both, serverTick, win64)
- Stability: service; capability: `-`
- Parameters: gameServer: opaquePtr (rcx)
- Returns: `void`

### `repl.sendCallback`

Per-job send callback invoked with a CbPair* during replication send (native/services/repl/repl.cpp, stats.cpp, loopback.cpp).

- Stable id: `0x0036012c`
- Symbol: `repl/SendCallback` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: pair: opaquePtr (rcx)
- Returns: `void`

### `repl.entityWriter`

Writes replicated component payloads for an entity during send jobs; low byte of RAX (result & 0xFF) indicates whether data was written (native/services/repl/repl.cpp, stats.cpp).

- Stable id: `0x0036012d`
- Symbol: `repl/EntityWriter` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: out: opaquePtr (rcx), args: opaquePtr (rdx)
- Returns: `u64`

### `repl.deltaWriter`

Encodes a component delta bitstream between snapshot and baseline; 7 args (3 stack args: stack0..stack2) (native/services/repl/repl.cpp, stats.cpp, watch.cpp).

- Stable id: `0x0036012e`
- Symbol: `repl/DeltaWriter` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: bits: opaquePtr (rcx), registry: opaquePtr (rdx), snap: constOpaquePtr (r8), base: constOpaquePtr (r9), tmplFlag: u64 (stack0), baseRef: opaquePtr (stack1), pred: u64 (stack2)
- Returns: `u64`

### `repl.stateIndex`

Builds a component lookup index over a decoded replication StateRef buffer (native/services/repl/repl.cpp, watch.cpp, client.cpp, loopback.cpp).

- Stable id: `0x0036012f`
- Symbol: `repl/StateIndex` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: index: opaquePtr (rcx), state: constOpaquePtr (rdx), registry: opaquePtr (r8)
- Returns: `void`

### `repl.ackReceive`

Processes a client's replication acknowledgement packet on the server world (native/services/repl/repl.cpp, stats.cpp, loopback.cpp).

- Stable id: `0x00360130`
- Symbol: `repl/AckReceive` (both, serverTick, win64)
- Stability: service; capability: `-`
- Parameters: world: opaquePtr (rcx), machine: u64 (rdx), msg: constOpaquePtr (r8), pred: u64 (r9)
- Returns: `void`

### `repl.ecsReset`

Resets replication tracking state for a list of entity ids on a machine peer (native/services/repl/repl.cpp, stats.cpp).

- Stable id: `0x00360131`
- Symbol: `repl/EcsReset` (both, serverTick, win64)
- Stability: service; capability: `-`
- Parameters: world: opaquePtr (rcx), machine: u64 (rdx), ids: constOpaquePtr (r8), pred: u64 (r9)
- Returns: `void`

### `repl.clientStore`

Applies an incoming replication message slice on the client ECS world (native/services/repl/client.cpp).

- Stable id: `0x00360132`
- Symbol: `repl/ClientStore` (client, clientMain, win64)
- Stability: service; capability: `repl.client`
- Parameters: world: opaquePtr (rcx), msg: constOpaquePtr (rdx), pred: u64 (r8)
- Returns: `void`

### `repl.decode`

Decodes a replication delta bitstream into a StateRef*; 8 args (4 stack args: stack0..stack3, sretPtr in RCX) (native/services/repl/client.cpp, loopback.cpp).

- Stable id: `0x00360133`
- Symbol: `repl/Decode` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: out: sretPtr (rcx), alloc: opaquePtr (rdx), payload: constOpaquePtr (r8), base: constOpaquePtr (r9), pred: u64 (stack0), registry: opaquePtr (stack1), tick: u64 (stack2), zero: opaquePtr (stack3)
- Returns: `opaquePtr`

### `repl.snapshot`

Builds a replicated entity snapshot StateRef*; hooked by kiln.repl filter pipeline to redact/transform components per peer (native/services/repl/filter.cpp).

- Stable id: `0x00360134`
- Symbol: `repl/Snapshot` (both, jobWorker, win64)
- Stability: service; capability: `repl.filter`
- Parameters: out: sretPtr (rcx), args: opaquePtr (rdx)
- Returns: `opaquePtr`

### `repl.schemaEncode`

Encodes a reflected replication message struct into a BitCursor using its compiled schema (native/services/repl/schema.cpp).

- Stable id: `0x00360135`
- Symbol: `repl/SchemaEncode` (both, any, win64)
- Stability: service; capability: `repl.schema`
- Parameters: cursor: opaquePtr (rcx), msg: constOpaquePtr (rdx), schema: constOpaquePtr (r8)
- Returns: `void`

### `repl.schemaDecode`

Decodes a reflected replication message struct from a BitCursor using its compiled schema (native/services/repl/schema.cpp).

- Stable id: `0x00360136`
- Symbol: `repl/SchemaDecode` (both, any, win64)
- Stability: service; capability: `repl.schema`
- Parameters: out: opaquePtr (rcx), cursor: opaquePtr (rdx), schema: constOpaquePtr (r8)
- Returns: `bool`

### `repl.prepare`

Prepares per-step replication contexts on dedicated servers; hooked by lab loopback harness (native/services/repl/loopback.cpp).

- Stable id: `0x00360137`
- Symbol: `repl/Prepare` (server, serverTick, win64)
- Stability: internal; capability: `repl.loopback`
- Parameters: out: opaquePtr (rcx), world: opaquePtr (rdx), items: opaquePtr (r8), alsoPred: u64 (r9)
- Returns: `void`

### `repl.resetMachine`

Resets replication state for a machine slot on the dedicated server; used by lab loopback harness (native/services/repl/loopback.cpp).

- Stable id: `0x00360138`
- Symbol: `repl/ResetMachine` (server, serverTick, win64)
- Stability: internal; capability: `repl.loopback`
- Parameters: world: opaquePtr (rcx), machine: u64 (rdx)
- Returns: `void`

### `repl.relevanceDriver`

Drives per-tick relevance evaluation across connected machines; hooked by lab loopback harness (native/services/repl/loopback.cpp).

- Stable id: `0x00360139`
- Symbol: `repl/RelevanceDriver` (server, serverTick, win64)
- Stability: internal; capability: `repl.loopback`
- Parameters: world: opaquePtr (rcx)
- Returns: `void`

### `repl.ackProcess`

Processes pending replication acks for a machine slot in the lab loopback harness (native/services/repl/loopback.cpp).

- Stable id: `0x0036013a`
- Symbol: `repl/AckProcess` (server, serverTick, win64)
- Stability: internal; capability: `repl.loopback`
- Parameters: world: opaquePtr (rcx), machine: u64 (rdx)
- Returns: `void`

### `repl.recordSent`

Records a sent replication message entry for a machine slot in the lab loopback harness (native/services/repl/loopback.cpp).

- Stable id: `0x0036013b`
- Symbol: `repl/RecordSent` (server, jobWorker, win64)
- Stability: internal; capability: `repl.loopback`
- Parameters: world: opaquePtr (rcx), msg: opaquePtr (rdx), machine: u64 (r8), pred: u64 (r9)
- Returns: `void`

### `repl.templateState`

Builds baseline template StateRef* for a lab loopback entity decode (native/services/repl/loopback.cpp).

- Stable id: `0x0036013c`
- Symbol: `repl/TemplateState` (server, serverTick, win64)
- Stability: internal; capability: `repl.loopback`
- Parameters: out: sretPtr (rcx), args: opaquePtr (rdx)
- Returns: `opaquePtr`

### `saves.requestServerSave`

Requests a world save on the server instance; hook inspects KilnGameFuncCall.caller (return address) against saves/RetAutosave, RetShutdown, RetPlayerLeave (native/services/saves/saves.cpp).

- Stable id: `0x0036013d`
- Symbol: `saves/RequestServerSave` (both, serverTick, win64)
- Stability: service; capability: `-`
- Parameters: instance: opaquePtr (rcx)
- Returns: `void`

### `saves.save2WriteWorld`

Writes the world save file on the game's background Save2Thread; hook waits on StageBarrier before calling original so Kiln mod sidecars flush first (native/services/saves/saves.cpp).

- Stable id: `0x0036013e`
- Symbol: `saves/Save2WriteWorld` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: save2: opaquePtr (rcx), user: opaquePtr (rdx)
- Returns: `void`

### `saves.loadSavegameStep`

Advances server savegame loading state; hook observes completion (status code == 0 in *out) to emit KILN_SAVE_EVENT_LOADED (native/services/saves/saves.cpp).

- Stable id: `0x0036013f`
- Symbol: `saves/LoadSavegameStep` (both, serverTick, win64)
- Stability: service; capability: `-`
- Parameters: out: sretPtr (rcx), instance: opaquePtr (rdx)
- Returns: `opaquePtr`

### `labbot.sessionPublish`

Publishes inbound network session frames on the game's session thread; hooked by labbot to inject synthetic bot frames (native/services/labbot/labbot.cpp).

- Stable id: `0x00360140`
- Symbol: `labbot/SessionPublish` (server, any, win64)
- Stability: internal; capability: `labbot.session`
- Parameters: session: opaquePtr (rcx), buffer: opaquePtr (rdx)
- Returns: `void`

### `labbot.addPlayer`

Adds a synthetic labbot player record to GameServer on the server tick thread (native/services/labbot/labbot.cpp).

- Stable id: `0x00360141`
- Symbol: `labbot/AddPlayer` (server, serverTick, win64)
- Stability: internal; capability: `labbot.join`
- Parameters: gameServer: opaquePtr (rcx), machine: u32 (edx), login: constOpaquePtr (r8)
- Returns: `void`

### `labbot.save2Receive`

Delivers a synthetic player save payload into Save2 during labbot join (native/services/labbot/labbot.cpp).

- Stable id: `0x00360142`
- Symbol: `labbot/Save2Receive` (server, serverTick, win64)
- Stability: internal; capability: `labbot.join`
- Parameters: finalRequested: opaquePtr (rcx), save2: opaquePtr (rdx), player: u32 (r8d), view: constOpaquePtr (r9)
- Returns: `u8`

### `labbot.arrayReserve`

Reserves capacity on the session frame array when injecting synthetic labbot frames on the session thread (native/services/labbot/labbot.cpp).

- Stable id: `0x00360143`
- Symbol: `labbot/ArrayReserve` (server, any, win64)
- Stability: internal; capability: `labbot.session`
- Parameters: array: opaquePtr (rcx), capacity: u64 (rdx), flag: u8 (r8b)
- Returns: `u8`

### `abilities.registerNative`

Has legacy sigdb sig in server.d/hooks.json (ret bool/u64 in rax). Service hooks it to capture vanilla natives and calls it directly to register Kiln native thunks (guarded by t_kiln_registering).

- Stable id: `0x00360144`
- Symbol: `abilities/RegisterNative` (both, any, win64)
- Stability: service; capability: `abilities.natives`
- Parameters: registry: opaquePtr (rcx), hash: u32 (edx), fn: opaquePtr (r8), name: opaquePtr (r9), argc: u8 (stack0)
- Returns: `u64`

### `abilities.getProgram`

Returns const uint8_t* ProgramHeader for an impact program id.

- Stable id: `0x00360145`
- Symbol: `abilities/GetProgram` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: programRegistry: opaquePtr (rcx), programId: u32 (edx)
- Returns: `opaquePtr`

### `abilities.createInstance`

Hooked to observe/hold newly spawned impact instances and feed impact_watch pool creation timestamps; also called to launch impact programs.

- Stable id: `0x00360146`
- Symbol: `abilities/CreateInstance` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: system: opaquePtr (rcx), programId: u32 (edx), entity: u32 (r8d)
- Returns: `u32`

### `abilities.runImpact`

Runs on ECS job worker threads; uses bounded_lock(g_mu) to avoid deadlocking worker threads. Suppresses execution for held/canceled impacts and applies config overrides before calling original.

- Stable id: `0x00360147`
- Symbol: `abilities/RunImpact` (both, jobWorker, win64)
- Stability: service; capability: `abilities.instances`
- Parameters: system: opaquePtr (rcx), impactId: u32 (edx), iterCtx: opaquePtr (r8)
- Returns: `void`

### `abilities.instanceLookup`

Game function abilities/InstanceLookup.

- Stable id: `0x00360148`
- Symbol: `abilities/InstanceLookup` (both, any, win64)
- Stability: service; capability: `abilities.instances`
- Parameters: system: opaquePtr (rcx), impactId: u32 (edx)
- Returns: `opaquePtr`

### `abilities.triggerSequence`

Builds SequenceRuntimeId into ActorInput.triggerContext and *outRuntimeId; returns outRuntimeId in rax. Also called by players/playerstate.cpp.

- Stable id: `0x00360149`
- Symbol: `abilities/TriggerSequence` (both, serverTick, win64)
- Stability: service; capability: `-`
- Parameters: outRuntimeId: sretPtr (rcx), actorInput: opaquePtr (rdx), who: opaquePtr (r8), sequence: u32 (r9d), trigger: u16 (stack0), input: u8 (stack1)
- Returns: `opaquePtr`

### `abilities.scheduleEnd`

Called by orphan impact cleanup (off by default) to schedule an ImpactInstance onto ImpactSystem's pending end list.

- Stable id: `0x0036014a`
- Symbol: `impact/ScheduleEnd` (both, serverTick, win64)
- Stability: internal; capability: `impact.end`
- Parameters: system: opaquePtr (rcx), impactId: u32 (edx)
- Returns: `void`

### `audio.soundStart`

Hooked to probe/observe sound starts and called directly to play mod audio.

- Stable id: `0x0036014b`
- Symbol: `audio/SoundStart` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: soundSystem: opaquePtr (rcx), unused: u64 (rdx), scene: u32 (r8d), guid: opaquePtr (r9), params: opaquePtr (stack0)
- Returns: `u32`

### `audio.soundStop`

Game function audio/SoundStop.

- Stable id: `0x0036014c`
- Symbol: `audio/SoundStop` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: soundSystem: opaquePtr (rcx), instance: u32 (edx), fadeNs: s64 (r8)
- Returns: `void`

### `audio.soundSetVolume`

3rd Win64 arg is float (xmm2); 4th arg is int64 (r9).

- Stable id: `0x0036014d`
- Symbol: `audio/SoundSetVolume` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: soundSystem: opaquePtr (rcx), instance: u32 (edx), volume: f32 (xmm2), fadeNs: s64 (r9)
- Returns: `void`

### `audio.soundSetPosition`

Game function audio/SoundSetPosition.

- Stable id: `0x0036014e`
- Symbol: `audio/SoundSetPosition` (client, clientMain, win64)
- Stability: service; capability: `audio.play`
- Parameters: soundSystem: opaquePtr (rcx), instance: u32 (edx), pos: opaquePtr (r8)
- Returns: `void`

### `audio.soundIsPlaying`

Game function audio/SoundIsPlaying.

- Stable id: `0x0036014f`
- Symbol: `audio/SoundIsPlaying` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: soundSystem: opaquePtr (rcx), instance: u32 (edx)
- Returns: `bool`

### `audio.soundScenesInit`

Captures SoundSystem* and sound scene handles at client audio initialization.

- Stable id: `0x00360150`
- Symbol: `audio/SoundScenesInit` (client, any, win64)
- Stability: service; capability: `audio.play`
- Parameters: sceneTable: opaquePtr (rcx), soundSystem: opaquePtr (rdx), reverb: u32 (r8d)
- Returns: `void`

### `audio.voiceoverRequest`

Game function audio/VoiceoverRequest.

- Stable id: `0x00360151`
- Symbol: `audio/VoiceoverRequest` (client, clientMain, win64)
- Stability: service; capability: `audio.voiceover`
- Parameters: voManager: opaquePtr (rcx), guid: opaquePtr (rdx), speaker: u32 (r8d), languageHint: u8 (r9b)
- Returns: `void`

### `audio.voiceoverSetPosition`

Game function audio/VoiceoverSetPosition.

- Stable id: `0x00360152`
- Symbol: `audio/VoiceoverSetPosition` (client, clientMain, win64)
- Stability: service; capability: `audio.voiceover`
- Parameters: voManager: opaquePtr (rcx), pos: opaquePtr (rdx)
- Returns: `void`

### `audio.voiceoverUpdate`

Captures VoiceoverManager* and drains queued narration/voiceover requests on the client thread.

- Stable id: `0x00360153`
- Symbol: `audio/VoiceoverUpdate` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: voManager: opaquePtr (rcx)
- Returns: `void`

### `audio.voiceoverLorePush`

Game function audio/VoiceoverLorePush.

- Stable id: `0x00360154`
- Symbol: `audio/VoiceoverLorePush` (client, clientMain, win64)
- Stability: service; capability: `audio.narration`
- Parameters: voManager: opaquePtr (rcx), guid: opaquePtr (rdx), nameTag: u32 (r8d), descTag: u32 (r9d), version: u16 (stack0)
- Returns: `void`

### `audio.voiceSetPitch`

Sets the playback speed of one playing voice (1 = as recorded).

- Stable id: `0x00360298`
- Symbol: `audio/VoiceSetPitch` (client, clientMain, win64)
- Stability: service; capability: `audio.pitch`
- Parameters: soundSystem: opaquePtr (rcx), voice: u32 (edx), pitch: f32 (xmm2)
- Returns: `void`

### `audio.mixVoice`

Mix one voice into an output block. False skips the voice without advancing it.

- Stable id: `0x003604a6`
- Symbol: `audio/MixVoice` (client, any, win64)
- Stability: internal; capability: `audio.mixer`
- Parameters: output: opaquePtr (rcx), source: opaquePtr (rdx), voice: opaquePtr (r8), mixer: opaquePtr (r9), send: opaquePtr (stack0), listener: opaquePtr (stack1), gain: f32 (stack2)
- Returns: `bool`

### `audio.updateLoads`

Finish pending sample reads between command processing and rendering.

- Stable id: `0x003604a7`
- Symbol: `audio/UpdateLoads` (client, any, win64)
- Stability: internal; capability: `audio.mixer`
- Parameters: mixer: opaquePtr (rcx)
- Returns: `void`

### `audio.queueAudio`

Submit a mixer command.

- Stable id: `0x003604a8`
- Symbol: `audio/QueueAudio` (client, any, win64)
- Stability: internal; capability: `audio.mixer`
- Parameters: queue: opaquePtr (rcx), command: opaquePtr (rdx), timeout: s64 (r8)
- Returns: `bool`

### `audio.sceneLookup`

Look up a sound scene on the client thread.

- Stable id: `0x003604a9`
- Symbol: `audio/SceneLookup` (client, clientMain, win64)
- Stability: internal; capability: `audio.mixer`
- Parameters: system: opaquePtr (rcx), scene: u32 (edx)
- Returns: `opaquePtr`

### `audio.busLookup`

Look up a mixer bus on the sound thread.

- Stable id: `0x003604aa`
- Symbol: `audio/BusLookup` (client, any, win64)
- Stability: internal; capability: `audio.mixer`
- Parameters: mixer: opaquePtr (rcx), bus: u32 (edx)
- Returns: `opaquePtr`

### `audio.cacheIndex`

Find a sample in the mixer cache.

- Stable id: `0x003604ab`
- Symbol: `audio/CacheIndex` (client, any, win64)
- Stability: internal; capability: `audio.mixer`
- Parameters: cache: opaquePtr (rcx), handle: opaquePtr (rdx)
- Returns: `u64`

### `audio.retainSample`

Acquire a sample on the mixer thread.

- Stable id: `0x003604ac`
- Symbol: `audio/RetainSample` (client, any, win64)
- Stability: internal; capability: `audio.mixer`
- Parameters: mixer: opaquePtr (rcx), handle: u32 (edx)
- Returns: `void`

### `audio.releaseSample`

Release a sample on the mixer thread.

- Stable id: `0x003604ad`
- Symbol: `audio/ReleaseSample` (client, any, win64)
- Stability: internal; capability: `audio.mixer`
- Parameters: mixer: opaquePtr (rcx), handle: u32 (edx)
- Returns: `void`

### `audio.soundClock`

Read the clock used for voice start times.

- Stable id: `0x003604ae`
- Symbol: `audio/SoundClock` (client, any, win64)
- Stability: internal; capability: `audio.mixer`
- Parameters: none
- Returns: `s64`

### `audio.instanceLookup`

Finds a sound instance by its id (null when it has ended).

- Stable id: `0x00360299`
- Symbol: `audio/InstanceLookup` (client, clientMain, win64)
- Stability: service; capability: `audio.play`
- Parameters: soundSystem: opaquePtr (rcx), instance: u32 (edx)
- Returns: `opaquePtr`

### `audio.fxSoundAt`

Starts a game sound at a place (returns the FX handle). The first field of params is the entity whose sound it is.

- Stable id: `0x0036029a`
- Symbol: `audio/FxSoundAt` (client, clientMain, win64)
- Stability: service; capability: `audio.game_sounds`
- Parameters: fxController: u64 (rcx), guid: opaquePtr (rdx), now: s64 (r8), position: opaquePtr (r9), params: opaquePtr (stack0), timing: opaquePtr (stack1)
- Returns: `u32`

### `audio.fxSoundAttached`

Starts a game sound that moves with an entity (returns the FX handle). The first field of attach is that entity.

- Stable id: `0x0036029b`
- Symbol: `audio/FxSoundAttached` (client, clientMain, win64)
- Stability: service; capability: `audio.game_sounds`
- Parameters: fxController: u64 (rcx), source: u32 (edx), guid: opaquePtr (r8), now: s64 (r9), attach: opaquePtr (stack0), params: opaquePtr (stack1), timing: opaquePtr (stack2)
- Returns: `u32`

### `audio.clipEvents`

The update that plays what animation events ask for (sounds, effects): a sound started inside it is an animation's.

- Stable id: `0x0036029c`
- Symbol: `audio/NotifierEvents` (client, clientMain, win64)
- Stability: service; capability: `audio.game_sounds`
- Parameters: context: opaquePtr (rcx)
- Returns: `void`

### `audio.soundPlay`

The sound system's start of one queued sound request (main thread). Tapped by kiln.audio where it sends a container with gamepad vibration on to the vibration output (kiln#251).

- Stable id: `0x00360240`
- Symbol: `audio/SoundPlay` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: soundSystem: opaquePtr (rcx), request: opaquePtr (rdx)
- Returns: `u32`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `vibration` | `audio/SoundPlayVibration` | observe | no | `audio.vibration` | container:opaquePtr (rsi), entry:opaquePtr (r13), request:opaquePtr (rdi), flags:u64 (rax) | - |

### `chat.markSent`

Marks a server chat entry as delivered to a specific client reader slot.

- Stable id: `0x00360155`
- Symbol: `chat/MarkSent` (both, serverTick, win64)
- Stability: service; capability: `chat.send`
- Parameters: chatSystem: opaquePtr (rcx), node: opaquePtr (rdx), reader: u32 (r8d), size: u32 (r9d)
- Returns: `void`

### `gameplay.placeBlueprint`

On-demand hook via demand_hooks.cpp (detour_typed_checked with fallback to detour_typed when no world runs; order before='kiln.set,kiln.shroudforge,kiln.npcai', after='kiln.creatures,kiln.build,kiln.rules'). Denies build in protected zones by returning 0.

- Stable id: `0x00360156`
- Symbol: `gameplay/PlaceBlueprint` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: op: opaquePtr (rcx), transform: opaquePtr (rdx), item: u32 (r8d)
- Returns: `u8`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `placeBlueprintMaterial` | `gameplay/PlaceBlueprintMaterial` | modify | yes | `gameplay.blueprint_material` | op:opaquePtr (rsi), itemInfo:constOpaquePtr (r14), materialId:u64 (rax) | materialId:u64 (rax) |

### `gameplay.placeProp`

Places a building prop in the world. CRITICAL: NEVER entry-hook (modes is empty) so Building Tools 0.35.2 sees original first 12 entry bytes; wrapped via three checked mid-function taps paired by RSP.

- Stable id: `0x00360157`
- Symbol: `gameplay/PlaceProp` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: op: opaquePtr (rcx), desc: opaquePtr (rdx), item: u32 (r8d)
- Returns: `u8`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `body` | `gameplay/PlacePropBody` | modify | yes | `-` | propArgs:opaquePtr (rcx), worldCtx:opaquePtr (rdx), extra:opaquePtr (r8), frameRsp:opaquePtr (rsp) | nextIp:opaquePtr (rip) |
| `done` | `gameplay/PlacePropDone` | observe | yes | `-` | frameRsp:opaquePtr (rsp), result:u8 (al) | - |
| `doneFalse` | `gameplay/PlacePropDoneFalse` | observe | yes | `-` | frameRsp:opaquePtr (rsp), result:u8 (al) | - |

### `gameplay.dismantleBlock`

On-demand build hook (detour_typed_checked).

- Stable id: `0x00360158`
- Symbol: `gameplay/DismantleBlock` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: op: opaquePtr (rcx), transform: opaquePtr (rdx), item: u32 (r8d)
- Returns: `u8`

### `gameplay.lookupBuildingBlock`

Read the block bounds from the current building operation before a keyed dismantle.

- Stable id: `0x00360263`
- Symbol: `gameplay/LookupBuildingBlock` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: recordOut: opaquePtr (rcx), buildings: opaquePtr (rdx), layer: u8 (r8b), key: u64 (r9)
- Returns: `u8`

### `gameplay.dismantleBlock2`

On-demand build hook (detour_typed_checked).

- Stable id: `0x00360159`
- Symbol: `gameplay/DismantleBlock2` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: op: opaquePtr (rcx), transform: opaquePtr (rdx), item: u32 (r8d)
- Returns: `u8`

### `gameplay.pickUpProp`

On-demand build hook (detour_typed_checked).

- Stable id: `0x0036015a`
- Symbol: `gameplay/PickUpProp` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: op: opaquePtr (rcx), what: opaquePtr (rdx), item: u32 (r8d)
- Returns: `u8`

### `gameplay.craftRecipe`

On-demand craft hook (detour_typed_checked).

- Stable id: `0x0036015b`
- Symbol: `gameplay/CraftRecipe` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: ctx: opaquePtr (rcx), recipe: opaquePtr (rdx)
- Returns: `s32`

### `gameplay.queueSpawn`

On-demand spawn hook (detour_typed_checked). Inspects caller return address against gameplay/RandomSpawnerSpawnRet to distinguish natural spawner spawns and allow spawn-replace GUID substitution.

- Stable id: `0x0036015c`
- Symbol: `gameplay/QueueSpawn` (both, jobWorker, win64)
- Stability: service; capability: `gameplay.spawn`
- Parameters: a: opaquePtr (rcx), out: opaquePtr (rdx), c: opaquePtr (r8), d: u32 (r9d), guid: opaquePtr (stack0), transform: opaquePtr (stack1)
- Returns: `opaquePtr`

### `pins.create`

Puts a pin of the player's own on the world map. position points to s64[3] (32.32 fixed point, metres), type is the pin type's hash, colour the colour's number, nameView {pointer to UTF-8 bytes, u64 length}. It writes {u8 code: 0 when it worked, 0x27 when there was no room} into outResult and returns outResult. Watch out: a hook also sees the pins Kiln places for mods, and a call belongs on the client's main thread, in the client's Pre step. Kiln's own way: MapCustomPins.Place.

- Stable id: `0x0036015d`
- Symbol: `pins/Create` (client, clientMain, win64)
- Stability: service; capability: `markers.personal_pins`
- Parameters: outResult: sretPtr (rcx), registry: opaquePtr (rdx), position: opaquePtr (r8), type: u32 (r9d), colour: u8 (stack0), nameView: opaquePtr (stack1)
- Returns: `opaquePtr`

### `pins.remove`

Takes a pin of the player's own off the world map by its slot number. Watch out: the game reads the slot before it checks the number, so a call with a slot that isn't in use can crash the game; a hook also sees the pins Kiln removes for mods. Kiln's own way: MapCustomPins.Remove.

- Stable id: `0x0036015e`
- Symbol: `pins/Remove` (client, clientMain, win64)
- Stability: service; capability: `markers.personal_pins`
- Parameters: registry: opaquePtr (rcx), slot: u32 (edx)
- Returns: `void`

### `pins.listHeader`

Tiny getter returning registry+0x80 (head, tail, count). Verified return == registry + 0x80.

- Stable id: `0x0036015f`
- Symbol: `pins/ListHeader` (client, clientMain, win64)
- Stability: service; capability: `markers.personal_pins`
- Parameters: registry: opaquePtr (rcx)
- Returns: `opaquePtr`

### `pins.generation`

Tiny getter returning u32 generation at registry+0x38.

- Stable id: `0x00360160`
- Symbol: `pins/Generation` (client, clientMain, win64)
- Stability: service; capability: `markers.personal_pins`
- Parameters: registry: opaquePtr (rcx)
- Returns: `u32`

### `pins.registry`

Qualified getter returning [clientState + pins/client_state.registry]; pins_watch reads published registry via G38UiPlayData+pins/ui.registry instead, using pins/Registry to cross-check pins/client_state.registry.

- Stable id: `0x00360161`
- Symbol: `pins/Registry` (client, clientMain, win64)
- Stability: internal; capability: `markers.personal_pins`
- Parameters: clientState: opaquePtr (rcx)
- Returns: `opaquePtr`

### `npcai.factionHostile`

Installed dynamically only when faction rules are active (revoked when cleared, up to kMaxCycles=64).

- Stable id: `0x00360162`
- Symbol: `npcai/FactionHostile` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: factionA: opaquePtr (rcx), factionB: opaquePtr (rdx)
- Returns: `bool`

### `npcai.factionFriend`

Game function npcai/FactionFriend.

- Stable id: `0x00360163`
- Symbol: `npcai/FactionFriend` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: factionA: opaquePtr (rcx), factionB: opaquePtr (rdx)
- Returns: `bool`

### `npcai.factionFriendOpt`

Game function npcai/FactionFriendOpt.

- Stable id: `0x00360164`
- Symbol: `npcai/FactionFriendOpt` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: factionA: opaquePtr (rcx), factionB: opaquePtr (rdx), options: opaquePtr (r8)
- Returns: `bool`

### `npcai.factionHostileValue`

Pure faction-table predicate by faction value (true when factionA treats factionB as hostile). kiln.npcai's own entry, not gated by combat.pvp: the same function as combat.isEnemyFaction.

- Stable id: `0x00360239`
- Symbol: `npcai/FactionHostileValue` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: factionA: u8 (cl), factionB: u8 (dl)
- Returns: `bool`

### `npcai.factionFriendValue`

Pure faction-table predicate by faction value (true when factionA treats factionB as friendly). kiln.npcai's own entry, not gated by combat.pvp: the same function as combat.isFriendFaction.

- Stable id: `0x0036023a`
- Symbol: `npcai/FactionFriendValue` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: factionA: u8 (cl), factionB: u8 (dl)
- Returns: `bool`

### `npcspeech.npcBubble`

Scopes BubbleDraw interception to NPC bubbles (ignores other HUD callers of BubbleDraw).

- Stable id: `0x00360165`
- Symbol: `npcspeech/NpcBubble` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: npcLayerEntry: opaquePtr (rcx), layer: opaquePtr (rdx), slots: opaquePtr (r8), pos: opaquePtr (r9)
- Returns: `void`

### `npcspeech.bubbleDraw`

Game function npcspeech/BubbleDraw.

- Stable id: `0x00360166`
- Symbol: `npcspeech/BubbleDraw` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: bubbleParams: opaquePtr (rcx)
- Returns: `void`

### `npcdialog.dialogUpdate`

Updates dialog window open/close/farewell state and calls SetLine for custom greetings.

- Stable id: `0x00360167`
- Symbol: `npcdialog/DialogUpdate` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: dialogWindow: opaquePtr (rcx)
- Returns: `u8`

### `npcdialog.setLine`

Game function npcdialog/SetLine.

- Stable id: `0x00360168`
- Symbol: `npcdialog/SetLine` (client, clientMain, win64)
- Stability: service; capability: `npcspeech.menu_line`
- Parameters: dialogWindow: opaquePtr (rcx), lineTag: u32 (edx)
- Returns: `void`

### `npcdialog.buildTopics`

Appends custom Kiln dialogue topic entries into DialogWindow's topic vector (calling the vector's grow callback at +list.grow when needed).

- Stable id: `0x00360169`
- Symbol: `npcdialog/BuildTopics` (client, clientMain, win64)
- Stability: service; capability: `npcspeech.topics`
- Parameters: dialogWindow: opaquePtr (rcx)
- Returns: `void`

### `npcdialog.sayLine`

Game function npcdialog/SayLine.

- Stable id: `0x0036016a`
- Symbol: `npcdialog/SayLine` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: dialogWindow: opaquePtr (rcx), lineEntry: opaquePtr (rdx)
- Returns: `void`

### `npcdialog.dialogWindow`

Checks caller return address against npcdialog/NpcLayerWindowCall anchor so only the HUD's NPC layer call is intercepted (leaving Flame speech window calls untouched).

- Stable id: `0x0036016b`
- Symbol: `npcdialog/DialogWindow` (client, clientMain, win64)
- Stability: service; capability: `npcspeech.close`
- Parameters: dialogWindow: opaquePtr (rcx)
- Returns: `u8`

### `players.actionReset`

Game function players/ActionReset.

- Stable id: `0x0036016c`
- Symbol: `players/ActionReset` (both, serverTick, win64)
- Stability: service; capability: `players.action_cancel`
- Parameters: actor: opaquePtr (rcx)
- Returns: `void`

### `players.subSequence`

Game function players/SubSequence.

- Stable id: `0x0036016d`
- Symbol: `players/SubSequence` (both, any, win64)
- Stability: service; capability: `players.sequence_names`
- Parameters: registry: opaquePtr (rcx), sequence: u32 (edx), sub: u8 (r8b)
- Returns: `opaquePtr`

### `players.xpForLevel`

Game function players/XpForLevel.

- Stable id: `0x0036016e`
- Symbol: `players/XpForLevel` (both, any, win64)
- Stability: service; capability: `players.progression`
- Parameters: level: u32 (ecx), balancing: opaquePtr (rdx)
- Returns: `u32`

### `players.levelCap`

Game function players/LevelCap.

- Stable id: `0x0036016f`
- Symbol: `players/LevelCap` (both, any, win64)
- Stability: service; capability: `players.progression`
- Parameters: balancing: opaquePtr (rcx)
- Returns: `u32`

### `players.skillPointsPerLevel`

Game function players/SkillPointsPerLevel.

- Stable id: `0x00360170`
- Symbol: `players/SkillPointsPerLevel` (both, any, win64)
- Stability: service; capability: `players.skills`
- Parameters: balancing: opaquePtr (rcx)
- Returns: `u32`

### `players.skillPointsTotal`

Game function players/SkillPointsTotal.

- Stable id: `0x00360171`
- Symbol: `players/SkillPointsTotal` (both, any, win64)
- Stability: service; capability: `players.skills`
- Parameters: out12: sretPtr (rcx), knowledge: opaquePtr (rdx), balancing: opaquePtr (r8), level: u32 (r9d), entity: u32 (stack0)
- Returns: `opaquePtr`

### `players.knowledgePoints`

FULL REPLACEMENT: hk_knowledge_points NEVER calls original; computes a 32-bit sum to eliminate vanilla u8 overflow at >255 skill points from knowledge.

- Stable id: `0x00360172`
- Symbol: `players/KnowledgePoints` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: out: sretPtr (rcx), knowledgeSystem: opaquePtr (rdx), entityPtr: opaquePtr (r8)
- Returns: `opaquePtr`

### `players.knowledgeIndex`

Game function players/KnowledgeIndex.

- Stable id: `0x00360173`
- Symbol: `players/KnowledgeIndex` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: map: opaquePtr (rcx), idPtr: opaquePtr (rdx)
- Returns: `u64`

### `players.knowledgePlayerContext`

Game function players/KnowledgePlayerContext.

- Stable id: `0x00360174`
- Symbol: `players/KnowledgePlayerContext` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: entity: u32 (ecx)
- Returns: `u32`

### `players.knowledgeQueuePush`

Game function players/KnowledgeQueuePush.

- Stable id: `0x00360175`
- Symbol: `players/KnowledgeQueuePush` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: queue: opaquePtr (rcx), op16: opaquePtr (rdx)
- Returns: `bool`

### `skills.nodeById`

Game function players/SkillNodeById.

- Stable id: `0x00360176`
- Symbol: `skills/NodeById` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: nodeId: u32 (ecx), tree: opaquePtr (rdx)
- Returns: `opaquePtr`

### `skills.nodeSet`

Game function players/SkillNodeSet.

- Stable id: `0x00360177`
- Symbol: `skills/NodeSet` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: nodeId: u32 (ecx), unlocked: opaquePtr (rdx), unlock: bool (r8b), tree: opaquePtr (r9)
- Returns: `bool`

### `skills.pointsSpent`

Game function players/SkillPointsSpent.

- Stable id: `0x00360178`
- Symbol: `skills/PointsSpent` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: uiMasks: opaquePtr (rcx), uiLevels: opaquePtr (rdx), tree: opaquePtr (r8)
- Returns: `s32`

### `skills.reachable`

Game function players/SkillReachable.

- Stable id: `0x00360179`
- Symbol: `skills/Reachable` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: nodeId: u32 (ecx), uiMasks: opaquePtr (rdx), tree: opaquePtr (r8)
- Returns: `bool`

### `skills.treeConnected`

Game function players/SkillTreeConnected.

- Stable id: `0x0036017a`
- Symbol: `skills/TreeConnected` (both, any, win64)
- Stability: service; capability: `skills.functions`
- Parameters: ui: opaquePtr (rcx), tree: opaquePtr (rdx)
- Returns: `bool`

### `skills.uiRebuild`

Game function players/SkillUiRebuild.

- Stable id: `0x0036017b`
- Symbol: `skills/UiRebuild` (both, any, win64)
- Stability: service; capability: `skills.functions`
- Parameters: ui: opaquePtr (rcx), unlocked: opaquePtr (rdx), tree: opaquePtr (r8)
- Returns: `bool`

### `players.updatePlayerLevelStats`

Named in server.d/progression.json for shared-progression mods (ECS program update function).

- Stable id: `0x0036017c`
- Symbol: `players/UpdatePlayerLevelStats` (both, jobWorker, win64)
- Stability: internal; capability: `players.xp_gained`
- Parameters: ctx: opaquePtr (rcx)
- Returns: `void`

### `quests.blockStore`

Game function quests/BlockStore.

- Stable id: `0x0036017d`
- Symbol: `quests/BlockStore` (both, any, win64)
- Stability: service; capability: `quests.knowledge`
- Parameters: map: opaquePtr (rcx), idPtr: opaquePtr (rdx), statePtr: opaquePtr (r8)
- Returns: `bool`

### `quests.changeListAppend`

Game function quests/ChangeListAppend.

- Stable id: `0x0036017e`
- Symbol: `quests/ChangeListAppend` (both, any, win64)
- Stability: service; capability: `quests.changes`
- Parameters: list: opaquePtr (rcx), id: u32 (edx), state: u64 (r8)
- Returns: `void`

### `quests.knowledgeApplyOp`

Game function quests/KnowledgeApplyOp.

- Stable id: `0x0036017f`
- Symbol: `quests/KnowledgeApplyOp` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: registry: opaquePtr (rcx), sink: opaquePtr (rdx), op16: opaquePtr (r8)
- Returns: `void`

### `quests.knowledgeApplyPlayer`

Hooked to rollback entries appended to xpList for guarded (player, knowledgeId) pairs so shared progression grants without duplicate XP.

- Stable id: `0x00360180`
- Symbol: `quests/KnowledgeApplyPlayer` (both, serverTick, win64)
- Stability: service; capability: `quests.grant_no_xp`
- Parameters: registry: opaquePtr (rcx), xpList: opaquePtr (rdx), op16: opaquePtr (r8), player: u64 (r9)
- Returns: `u64`

### `quests.knowledgeApplyQueue`

Game function quests/KnowledgeApplyQueue.

- Stable id: `0x00360181`
- Symbol: `quests/KnowledgeApplyQueue` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: registry: opaquePtr (rcx), queue: opaquePtr (rdx), sink: opaquePtr (r8)
- Returns: `void`

### `quests.queryEval`

Game function quests/QueryEval.

- Stable id: `0x00360182`
- Symbol: `quests/QueryEval` (both, serverTick, win64)
- Stability: service; capability: `quests.journal`
- Parameters: out16: sretPtr (rcx), knowledge: opaquePtr (rdx), query12: opaquePtr (r8), player: u32 (r9d), opts: opaquePtr (stack0)
- Returns: `opaquePtr`

### `quests.localQueryEval`

The client's own journal query (the function the game's journal and quest pages call): evaluates a KnowledgeQueryData against the client world's G38Knowledge copy, the joined client included (native/services/quests/local_journal.cpp, kiln#329).

- Stable id: `0x00360273`
- Symbol: `quests/LocalQueryEval` (client, clientMain, win64)
- Stability: service; capability: `quests.local_journal`
- Parameters: out16: sretPtr (rcx), knowledge: opaquePtr (rdx), query12: opaquePtr (r8), opts: opaquePtr (r9)
- Returns: `opaquePtr`

### `quests.localKnowledgeVersion`

The client world's G38Knowledge copy's change counter, which the game's UI compares before it asks the journal again (native/services/quests/local_journal.cpp, kiln#329).

- Stable id: `0x00360274`
- Symbol: `quests/LocalKnowledgeVersion` (client, clientMain, win64)
- Stability: service; capability: `quests.local_journal`
- Parameters: knowledge: opaquePtr (rcx)
- Returns: `u16`

### `quests.questReward`

Paired with nested mid-hook quests/QuestRewardPaid via thread_local QuestCall state.

- Stable id: `0x00360183`
- Symbol: `quests/QuestReward` (both, jobWorker, win64)
- Stability: service; capability: `quests.quest_rewards`
- Parameters: out: sretPtr (rcx), ctx: opaquePtr (rdx), playerPtr: opaquePtr (r8), rewards: opaquePtr (r9), knowledgeId: u32 (stack0)
- Returns: `opaquePtr`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `rewardPaid` | `quests/QuestRewardPaid` | modify | no | `quests.quest_rewards` | rewardCount:u64 (rax), rewardList:opaquePtr (rsi) | rewardCount:u64 (rax) |

### `quests.staticPlayerFind`

Game function quests/StaticPlayerFind.

- Stable id: `0x00360184`
- Symbol: `quests/StaticPlayerFind` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: map: opaquePtr (rcx), id: u32 (edx)
- Returns: `opaquePtr`

### `quests.staticWorldFind`

Game function quests/StaticWorldFind.

- Stable id: `0x00360185`
- Symbol: `quests/StaticWorldFind` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: map: opaquePtr (rcx), id: u32 (edx)
- Returns: `opaquePtr`

### `quests.npcEvalUnlocks`

TRICKY INSTALL: roster.cpp::install_one temporarily installs a no-op MidHook2::install_checked at the function entry to perform thread-checked detour placement, then installs RawHook on the same address and immediately revokes the temporary MidHook2.

- Stable id: `0x00360186`
- Symbol: `quests/NpcEvalUnlocks` (both, any, win64)
- Stability: service; capability: `quests.npc_pages`
- Parameters: out: sretPtr (rcx), ctx: opaquePtr (rdx), seenVersion: opaquePtr (r8), span: opaquePtr (r9)
- Returns: `opaquePtr`

### `quests.npcRegistrySetUnlocks`

Game function quests/NpcRegistrySetUnlocks.

- Stable id: `0x00360187`
- Symbol: `quests/NpcRegistrySetUnlocks` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: registry: opaquePtr (rcx), mask: u64 (rdx), version: u16 (r8w)
- Returns: `void`

### `quests.npcIsUnlocked`

Game function quests/NpcIsUnlocked.

- Stable id: `0x00360188`
- Symbol: `quests/NpcIsUnlocked` (both, any, win64)
- Stability: service; capability: `quests.npc_pages`
- Parameters: out16: sretPtr (rcx), registry: opaquePtr (rdx), npcId: u32 (r8d)
- Returns: `opaquePtr`

### `quests.npcFind`

Game function quests/NpcFind.

- Stable id: `0x00360189`
- Symbol: `quests/NpcFind` (both, any, win64)
- Stability: service; capability: `quests.npc_pages`
- Parameters: registry: opaquePtr (rcx), npcId: u32 (edx)
- Returns: `opaquePtr`

### `routines.villagerWorker`

Has legacy sigdb sig in routines.json; same game function as emf/NpcWorker.

- Stable id: `0x0036018a`
- Symbol: `routines/VillagerWorker` (both, jobWorker, win64)
- Stability: service; capability: `routines.decisions`
- Parameters: ctx: opaquePtr (rcx)
- Returns: `void`

### `routines.decideTask`

Has legacy sigdb sig in routines.json.

- Stable id: `0x0036018b`
- Symbol: `routines/DecideTask` (both, jobWorker, win64)
- Stability: service; capability: `routines.decisions`
- Parameters: ctx: opaquePtr (rcx), phase: u8 (dl)
- Returns: `void`

### `routines.setDecision`

Not hooked by kiln.routines (called directly to apply custom decision); has legacy sigdb sig in routines.json; same game function as emf/NpcSetDecision.

- Stable id: `0x0036018c`
- Symbol: `routines/SetDecision` (both, jobWorker, win64)
- Stability: service; capability: `routines.decisions`
- Parameters: ctx: opaquePtr (rcx), decision: u8 (dl)
- Returns: `void`

### `routines.setState`

Has legacy sigdb sig in routines.json; same game function as emf/NpcSetState.

- Stable id: `0x0036018d`
- Symbol: `routines/SetState` (both, jobWorker, win64)
- Stability: service; capability: `routines.decisions`
- Parameters: ctx: opaquePtr (rcx), state: u8 (dl)
- Returns: `void`

### `routines.finishState`

Has legacy sigdb sig in routines.json.

- Stable id: `0x0036018e`
- Symbol: `routines/FinishState` (both, jobWorker, win64)
- Stability: service; capability: `routines.decisions`
- Parameters: ctx: opaquePtr (rcx), condition: u8 (dl)
- Returns: `bool`

### `routines.sleepCheck`

Has legacy sigdb sig in routines.json.

- Stable id: `0x0036018f`
- Symbol: `routines/SleepCheck` (both, jobWorker, win64)
- Stability: service; capability: `routines.decisions`
- Parameters: ctx: opaquePtr (rcx)
- Returns: `bool`

### `routines.processCommands`

Has legacy sigdb sig in routines.json.

- Stable id: `0x00360190`
- Symbol: `routines/ProcessCommands` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: ctx: opaquePtr (rcx)
- Returns: `void`

### `routines.baseAdoption`

Optional hook for routines.keep_home; has legacy sigdb sig in routines.json.

- Stable id: `0x00360191`
- Symbol: `routines/BaseAdoption` (both, jobWorker, win64)
- Stability: service; capability: `routines.keep_home`
- Parameters: ctx: opaquePtr (rcx)
- Returns: `void`

### `settings.sendServerInfo`

Hooked by kiln.settings (captures GameServer* and triggers resend/sync) and under duplicate symbol time/SendServerInfo by kiln.time. Also exposed via EMF alias 'SendServerInfo'.

- Stable id: `0x00360192`
- Symbol: `settings/SendServerInfo` (both, serverTick, win64)
- Stability: service; capability: `-`
- Parameters: gameServer: opaquePtr (rcx), a2: u64 (rdx), a3: u64 (r8), a4: u64 (r9)
- Returns: `u64`

### `settings.worldSettingsStore`

Client-only: persists modified GameSettings into a hosted world's Save2 slot on main thread under SEH.

- Stable id: `0x00360193`
- Symbol: `settings/WorldSettingsStore` (client, clientMain, win64)
- Stability: service; capability: `settings.world_save`
- Parameters: save2: opaquePtr (rcx), settings: opaquePtr (rdx), preset: u8 (r8b)
- Returns: `void`

### `skills.treeLoad`

Game function skills/TreeLoad.

- Stable id: `0x00360194`
- Symbol: `skills/TreeLoad` (both, any, win64)
- Stability: service; capability: `skills.tree_load`
- Parameters: tree: opaquePtr (rcx)
- Returns: `void`

### `skills.loginCheck`

Checks skills/LoginResetCall guard anchor before activating login skill-tree protection.

- Stable id: `0x00360195`
- Symbol: `skills/LoginCheck` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: out: sretPtr (rcx), iter: opaquePtr (rdx)
- Returns: `opaquePtr`

### `skills.levelsValid`

Game function skills/LevelsValid.

- Stable id: `0x00360196`
- Symbol: `skills/LevelsValid` (both, any, win64)
- Stability: service; capability: `skills.functions`
- Parameters: unlocked: opaquePtr (rcx), ui: opaquePtr (rdx), tree: opaquePtr (r8)
- Returns: `bool`

### `skills.writeAccess`

Game function skills/WriteAccess.

- Stable id: `0x00360197`
- Symbol: `skills/WriteAccess` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: accessor: opaquePtr (rcx)
- Returns: `opaquePtr`

### `skills.isUnlocked`

Game function skills/IsUnlocked.

- Stable id: `0x00360198`
- Symbol: `skills/IsUnlocked` (both, any, win64)
- Stability: service; capability: `skills.shadow`
- Parameters: nodeId: u32 (ecx), masks: opaquePtr (rdx), tree: opaquePtr (r8)
- Returns: `bool`

### `skills.reset`

Game function skills/Reset.

- Stable id: `0x00360199`
- Symbol: `skills/Reset` (both, any, win64)
- Stability: service; capability: `skills.shadow`
- Parameters: iter: opaquePtr (rcx), paid: s8 (dl)
- Returns: `void`

### `skills.treeUi`

Game function skills/TreeUi.

- Stable id: `0x0036019a`
- Symbol: `skills/TreeUi` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: ctx: opaquePtr (rcx)
- Returns: `void`

### `skills.treePage`

Client-only UI page function; hooked to snapshot skill-tree canvas widget layout and execute glide pan.

- Stable id: `0x0036019b`
- Symbol: `skills/TreePage` (client, clientMain, win64)
- Stability: service; capability: `skills.canvas`
- Parameters: arg1: u64 (rcx), arg2: u64 (rdx)
- Returns: `u64`

### `skills.treePageDescription`

Looks up the description used for both measuring and drawing a node's SKILLS hover card.

- Stable id: `0x00360261`
- Symbol: `skills/TreePageDescription` (client, clientMain, win64)
- Stability: internal; capability: `skills.tooltip_values`
- Parameters: entry: opaquePtr (rcx), textOut: opaquePtr (rdx)
- Returns: `opaquePtr`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `descriptionTag` | `skills/TreePageDescriptionTag` | modify | yes | `skills.tooltip_values` | entry:opaquePtr (r14), tag:u32 (rdx) | tag:u32 (rdx) |

### `skills.treePageDrawLink`

Draws one link on the SKILLS page after both endpoints have been placed in the inline entries.

- Stable id: `0x0036025f`
- Symbol: `skills/TreePageDrawLink` (client, clientMain, win64)
- Stability: internal; capability: `skills.link_colors`
- Parameters: frame: opaquePtr (rcx), page: opaquePtr (rdx), pair: opaquePtr (r8)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `linkStyle` | `skills/TreePageLinkStyle` | modify | yes | `skills.link_colors` | page:opaquePtr (rdi), destination:opaquePtr (rsi), style:opaquePtr (rdx) | style:opaquePtr (rdx) |

### `skills.uiLayerBegin`

Game function skills/UiLayerBegin.

- Stable id: `0x0036019c`
- Symbol: `skills/UiLayerBegin` (client, clientMain, win64)
- Stability: service; capability: `skills.canvas`
- Parameters: layer: opaquePtr (rcx), name: opaquePtr (rdx), full: u8 (r8b), order: u32 (r9d), a: s32 (stack0), b: u32 (stack1)
- Returns: `opaquePtr`

### `skills.uiLayerEnd`

Game function skills/UiLayerEnd.

- Stable id: `0x0036019d`
- Symbol: `skills/UiLayerEnd` (client, clientMain, win64)
- Stability: service; capability: `skills.canvas`
- Parameters: layer: opaquePtr (rcx)
- Returns: `void`

### `steamguard.reportAchievements`

Process-lifetime guard hook (never revoked). Suppresses Steam achievement unlock reporting (returns 0 without calling original) when mods are active; validates entry bytes, foreign_over, link_present, and steamguard/AchievementUnlockText .rdata anchor.

- Stable id: `0x0036019e`
- Symbol: `steamguard/ReportAchievements` (client, any, win64)
- Stability: service; capability: `steam.achievement_guard`
- Parameters: provider: opaquePtr (rcx), a2: opaquePtr (rdx), ops: opaquePtr (r8), a4: opaquePtr (r9)
- Returns: `u64`

### `time.setTimeOfDay`

Also exposed via EMF alias 'SetTimeOfDay'.

- Stable id: `0x0036019f`
- Symbol: `time/SetTimeOfDay` (both, serverTick, win64)
- Stability: service; capability: `-`
- Parameters: daytime: opaquePtr (rcx), tod: s64 (rdx), ecsTime: s64 (r8)
- Returns: `u64`

### `time.todToGameTime`

Game function time/TodToGameTime.

- Stable id: `0x003601a0`
- Symbol: `time/TodToGameTime` (both, serverTick, win64)
- Stability: service; capability: `-`
- Parameters: daytime: opaquePtr (rcx), tod: s64 (rdx)
- Returns: `s64`

### `time.gameTimeToTod`

Game function time/GameTimeToTod.

- Stable id: `0x003601a1`
- Symbol: `time/GameTimeToTod` (both, any, win64)
- Stability: service; capability: `time.read`
- Parameters: daytime: opaquePtr (rcx), gameTime: s64 (rdx)
- Returns: `s64`

### `time.getGameTime`

Has legacy sigdb sig in server.d/hooks.json (invoke='tick').

- Stable id: `0x003601a2`
- Symbol: `time/GetGameTime` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: daytime: opaquePtr (rcx), ecsNow: s64 (rdx)
- Returns: `s64`

### `time.setTimeScale`

2nd Win64 arg is float (xmm1). Has legacy sigdb sig in server.d/hooks.json (invoke='tick').

- Stable id: `0x003601a3`
- Symbol: `time/SetTimeScale` (both, serverTick, win64)
- Stability: service; capability: `time.scale`
- Parameters: daytime: opaquePtr (rcx), scale: f32 (xmm1), ecsNow: s64 (r8)
- Returns: `void`

### `time.weatherUpdate`

Game function time/WeatherUpdate.

- Stable id: `0x003601a4`
- Symbol: `time/WeatherUpdate` (both, serverTick, win64)
- Stability: service; capability: `-`
- Parameters: weatherSystem: opaquePtr (rcx), a: u64 (rdx), b: u64 (r8), c: u64 (r9)
- Returns: `u64`

### `time.weatherUpdateLayers`

Game function time/WeatherUpdateLayers.

- Stable id: `0x003601a5`
- Symbol: `time/WeatherUpdateLayers` (both, serverTick, win64)
- Stability: service; capability: `-`
- Parameters: weatherSystem: opaquePtr (rcx), weatherRes: opaquePtr (rdx), now: s64 (r8), params: opaquePtr (r9)
- Returns: `void`

### `time.weatherRemoveInstance`

Game function time/WeatherRemoveInstance.

- Stable id: `0x003601a6`
- Symbol: `time/WeatherRemoveInstance` (both, serverTick, win64)
- Stability: service; capability: `-`
- Parameters: weatherSystem: opaquePtr (rcx), handle: u32 (edx)
- Returns: `void`

### `time.weatherStartPhenomenon`

Game function time/WeatherStartPhenomenon.

- Stable id: `0x003601a7`
- Symbol: `time/WeatherStartPhenomenon` (both, serverTick, win64)
- Stability: service; capability: `time.weather_choose`
- Parameters: weatherSystem: opaquePtr (rcx), weatherRes: opaquePtr (rdx), now: s64 (r8), layer: u64 (r9), choice: u8 (stack0), duration: opaquePtr (stack1)
- Returns: `void`

### `tools.historyBegin`

Tags newly created building undo-history ring entries when kiln_tools_active_policy() is active so exact-refund materials survive.

- Stable id: `0x003601a8`
- Symbol: `tools/HistoryBegin` (both, jobWorker, win64)
- Stability: service; capability: `tools.history`
- Parameters: allocator: u64 (rcx), storage: u64 (rdx)
- Returns: `u64`

### `tools.historyDiscard`

Game function tools/HistoryDiscard.

- Stable id: `0x003601a9`
- Symbol: `tools/HistoryDiscard` (both, jobWorker, win64)
- Stability: service; capability: `tools.history`
- Parameters: storage: u64 (rcx)
- Returns: `void`

### `tools.materialSelector`

Client building material selector gatherer (unifies tools/MaterialSelector and build/client.MaterialRows). CRITICAL: NEVER entry-hook (modes is empty) so Building Tools 0.34.0/0.35.2 signature scans see original entry bytes; wrapped via mid-function taps paired by RSP.

- Stable id: `0x003601aa`
- Symbol: `tools/MaterialSelector` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: groups: opaquePtr (rcx), access: opaquePtr (rdx), currentOnly: u8 (r8b)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `body` | `tools/MaterialSelectorBody` | observe | yes | `-` | groups:opaquePtr (rcx), access:opaquePtr (rdx), currentOnly:u8 (r8b), frameRsp:opaquePtr (rsp) | - |
| `done` | `tools/MaterialSelectorDone` | observe (mutates memory) | yes | `-` | frameRsp:opaquePtr (rsp), selectorState:opaquePtr (rsi) | - |
| `stockRowsRet` | `build/client.StockRowsRet` | observe (mutates memory) | no | `crafting.build_ui` | selectorState:opaquePtr (rsi), frameRsp:u64 (rsp), materialPool:constOpaquePtr (r15), materialIndex:u64 (r14), groupIndex:u8 (r12b) | - |

### `tools.materialPreview`

Game function tools/MaterialPreview.

- Stable id: `0x003601ab`
- Symbol: `tools/MaterialPreview` (client, clientMain, win64)
- Stability: service; capability: `tools.preview`
- Parameters: out: sretPtr (rcx), itemPtr: opaquePtr (rdx), group: opaquePtr (r8)
- Returns: `opaquePtr`

### `tools.terrainCarveKernel`

Verifies exact prologue bytes before installing; copies brush with filtered cell coefficients when active policy is REMOVE.

- Stable id: `0x003601ac`
- Symbol: `tools/TerrainCarveKernel` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: brush: opaquePtr (rcx), cells: opaquePtr (rdx), unknown: opaquePtr (r8), origin: opaquePtr (r9), dims: opaquePtr (stack0)
- Returns: `bool`

### `tools.terrainCarveDispatch`

Zeroes post-kernel unfiltered cleanup flags[1..2] for active REMOVE policy.

- Stable id: `0x003601ad`
- Symbol: `tools/TerrainCarveDispatch` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: terrain: opaquePtr (rcx), box: opaquePtr (rdx), buffers: opaquePtr (r8), begin: opaquePtr (r9), end: opaquePtr (stack0), flags: opaquePtr (stack1), brush: opaquePtr (stack2)
- Returns: `bool`

### `tools.removeBuildingVoxels`

Returns 1 without calling original during active REMOVE terrain-only tool strokes.

- Stable id: `0x003601ae`
- Symbol: `tools/RemoveBuildingVoxels` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: operation: opaquePtr (rcx), brush: opaquePtr (rdx), item: u32 (r8d)
- Returns: `u8`

### `tools.terrainCostBuild`

4th Win64 arg is float (xmm3).

- Stable id: `0x003601af`
- Symbol: `tools/TerrainCostBuild` (both, jobWorker, win64)
- Stability: service; capability: `tools.paid_terrain`
- Parameters: list: opaquePtr (rcx), operation: opaquePtr (rdx), description: opaquePtr (r8), volume: f32 (xmm3)
- Returns: `void`

### `tools.terrainCostScale`

Returns float in xmm0.

- Stable id: `0x003601b0`
- Symbol: `tools/TerrainCostScale` (both, jobWorker, win64)
- Stability: service; capability: `tools.paid_terrain`
- Parameters: list: opaquePtr (rcx), operation: opaquePtr (rdx), actor: opaquePtr (r8), inventories: opaquePtr (r9), items: opaquePtr (stack0), description: opaquePtr (stack1), volume: f32 (stack2), sources: opaquePtr (stack3)
- Returns: `f32`

### `tools.materialListAppend`

Game function tools/MaterialListAppend.

- Stable id: `0x003601b1`
- Symbol: `tools/MaterialListAppend` (both, jobWorker, win64)
- Stability: service; capability: `tools.paid_terrain`
- Parameters: list: opaquePtr (rcx), record: opaquePtr (rdx)
- Returns: `opaquePtr`

### `ui.ammoFinalizer`

Preserves Kiln-bound arrow/spell selection across selector finalization.

- Stable id: `0x003601b2`
- Symbol: `ui/AmmoFinalizer` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: groups: opaquePtr (rcx), a: opaquePtr (rdx), b: opaquePtr (r8), c: opaquePtr (r9), d: opaquePtr (stack0), e: opaquePtr (stack1)
- Returns: `void`

### `ui.ammoPick`

Intercepts arrow/spell picks; checks pick_hook.caller() against ui/AmmoCycleReturn and ui/AmmoSelectReturn to trigger HUD list reveal on user wishes.

- Stable id: `0x003601b3`
- Symbol: `ui/AmmoPick` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: groups: opaquePtr (rcx), input: opaquePtr (rdx), category: u8 (r8b), item: u32 (r9d), version: u32 (stack0)
- Returns: `void`

### `ui.ammoSelectAction`

Holds Kiln's ammo cursor over game selection reconciliation until server swap lands.

- Stable id: `0x003601b4`
- Symbol: `ui/AmmoSelectAction` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: out: sretPtr (rcx), group: opaquePtr (rdx), category: u8 (r8b), context: opaquePtr (r9), a5: opaquePtr (stack0), a6: opaquePtr (stack1), a7: opaquePtr (stack2), a8: opaquePtr (stack3)
- Returns: `opaquePtr`

### `ui.ammoListDraw`

Installed only when ammo pick tracing (KILN_AMMO_TRACE / kiln.json) is enabled.

- Stable id: `0x003601b5`
- Symbol: `ui/AmmoListDraw` (client, clientMain, win64)
- Stability: internal; capability: `ui.ammo.trace`
- Parameters: group: opaquePtr (rcx)
- Returns: `void`

### `vfx.createInstance`

Guard detour preventing engine abort on unregistered VFX GUIDs (returns 0 in *out when unknown).

- Stable id: `0x003601b6`
- Symbol: `vfx/CreateInstance` (client, any, win64)
- Stability: service; capability: `-`
- Parameters: out: sretPtr (rcx), scene: u64 (rdx), guid: opaquePtr (r8), transform: opaquePtr (r9), params: opaquePtr (stack0)
- Returns: `opaquePtr`

### `vfx.fxStart`

Game function vfx/FxStart.

- Stable id: `0x003601b7`
- Symbol: `vfx/FxStart` (client, clientMain, win64)
- Stability: service; capability: `vfx.play`
- Parameters: fxController: u64 (rcx), entry: opaquePtr (rdx), now: s64 (r8), timing: opaquePtr (r9)
- Returns: `void`

### `vfx.fxUpdate`

Game function vfx/FxUpdate.

- Stable id: `0x003601b8`
- Symbol: `vfx/FxUpdate` (client, clientMain, win64)
- Stability: service; capability: `vfx.play`
- Parameters: fxController: u64 (rcx), now: s64 (rdx), mask: u16 (r8w)
- Returns: `void`

### `vfx.fxPlayAt`

Game function vfx/FxPlayAt.

- Stable id: `0x003601b9`
- Symbol: `vfx/FxPlayAt` (client, clientMain, win64)
- Stability: service; capability: `vfx.play`
- Parameters: fxController: u64 (rcx), now: s64 (rdx), guid: opaquePtr (r8), transform: opaquePtr (r9), params: opaquePtr (stack0), timing: opaquePtr (stack1)
- Returns: `u32`

### `vfx.fxPlayAttached`

Game function vfx/FxPlayAttached.

- Stable id: `0x003601ba`
- Symbol: `vfx/FxPlayAttached` (client, clientMain, win64)
- Stability: service; capability: `vfx.play`
- Parameters: fxController: u64 (rcx), now: s64 (rdx), guid: opaquePtr (r8), attach: opaquePtr (r9), params: opaquePtr (stack0), timing: opaquePtr (stack1)
- Returns: `u32`

### `vfx.fxStop`

Game function vfx/FxStop.

- Stable id: `0x003601bb`
- Symbol: `vfx/FxStop` (client, clientMain, win64)
- Stability: service; capability: `vfx.play`
- Parameters: fxController: u64 (rcx), handlePtr: opaquePtr (rdx), now: s64 (r8), fade: opaquePtr (r9)
- Returns: `void`

### `vfx.fxLookup`

Game function vfx/FxLookup.

- Stable id: `0x003601bc`
- Symbol: `vfx/FxLookup` (client, any, win64)
- Stability: service; capability: `vfx.play`
- Parameters: pool: u64 (rcx), handle: u32 (edx)
- Returns: `opaquePtr`

### `vfx.setParameter`

Game function vfx/SetParameter.

- Stable id: `0x003601bd`
- Symbol: `vfx/SetParameter` (client, clientMain, win64)
- Stability: service; capability: `vfx.play`
- Parameters: scene: u64 (rcx), instance: u32 (edx), hash: u32 (r8d), type: u32 (r9d), valueSpan: opaquePtr (stack0)
- Returns: `void`

### `vfx.setTransform`

Game function vfx/SetTransform.

- Stable id: `0x003601be`
- Symbol: `vfx/SetTransform` (client, clientMain, win64)
- Stability: service; capability: `vfx.move`
- Parameters: scene: u64 (rcx), instance: u32 (edx), transform: opaquePtr (r8)
- Returns: `void`

### `vfx.renderCreateVfx`

Game function vfx/RenderCreateVfx.

- Stable id: `0x003601bf`
- Symbol: `vfx/RenderCreateVfx` (client, any, win64)
- Stability: service; capability: `vfx.play`
- Parameters: render: u64 (rcx), guid: opaquePtr (rdx), params: opaquePtr (r8), transform: opaquePtr (r9)
- Returns: `u32`

### `vfx.resolve`

Game function vfx/Resolve.

- Stable id: `0x003601c0`
- Symbol: `vfx/Resolve` (client, any, win64)
- Stability: service; capability: `-`
- Parameters: vfxSystem: u64 (rcx), guid: opaquePtr (rdx)
- Returns: `u32`

### `visuals.resolveEquipmentVisuals`

Resolves 24 VisualEquippedItems slots and applies per-entity visual overrides after original runs.

- Stable id: `0x003601c1`
- Symbol: `visuals/ResolveEquipmentVisuals` (both, jobWorker, win64)
- Stability: service; capability: `visuals.equipment`
- Parameters: outSlots: opaquePtr (rcx), inOutHideMask: opaquePtr (rdx), optOutBlendMask: opaquePtr (r8), params: opaquePtr (r9)
- Returns: `void`

### `set.combatXp`

SET catalog target. Leaf function; SET installs v1 hooks->mid at entry for Args/Fields/Block rules AND a second raw_detour (priority=-1000, label 'kiln-set/combat_xp after') when After return-value rules exist. 3rd Win64 arg is float (xmm2). Qualified with 3 code anchors (set/CombatXp.{is_set,level,ret}).

- Stable id: `0x003601c2`
- Symbol: `set/CombatXp` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: playerLevel: u32 (ecx), victimLevelOpt: opaquePtr (rdx), xpMod: f32 (xmm2), playersSharing: u32 (r9d), context: opaquePtr (stack0)
- Returns: `u32`

### `emf.chatClientSend`

Client-only: called from pump() inside ClientOutboxFlush hook to send #!emf1 mod-net payloads.

- Stable id: `0x003601c3`
- Symbol: `emf/ChatClientSend` (client, clientMain, win64)
- Stability: internal; capability: `emf.net_client`
- Parameters: outResult: sretPtr (rcx), chatSystem: opaquePtr (rdx), kind: u8 (r8b), text: opaquePtr (r9), tag1: u32 (stack0), tag2: u32 (stack1)
- Returns: `opaquePtr`

### `emf.clientOutboxFlush`

Client-only: hooked via RawHook (never revoked) to capture GameClient* and drain EMF client mod-net outbox.

- Stable id: `0x003601c4`
- Symbol: `emf/ClientOutboxFlush` (client, clientMain, win64)
- Stability: internal; capability: `emf.net_client`
- Parameters: gameClient: opaquePtr (rcx)
- Returns: `void`

### `emf.serverWorldSetup`

EMF 0.3.3 signature name exposed to EMF mods for server world setup.

- Stable id: `0x003601c5`
- Symbol: `emf/ServerWorldSetup` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: world: opaquePtr (rcx)
- Returns: `void`

### `emf.writeOther`

EMF 0.3.3 signature name exposed to EMF mods for ECS tracked other-entity write.

- Stable id: `0x003601c6`
- Symbol: `emf/WriteOther` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: output: opaquePtr (rcx), storage: opaquePtr (rdx), accessor: opaquePtr (r8), entity: u32 (r9d)
- Returns: `opaquePtr`

### `emf.clientWorldSetup`

Game function emf/ClientWorldSetup.

- Stable id: `0x003601c7`
- Symbol: `emf/ClientWorldSetup` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: world: opaquePtr (rcx)
- Returns: `void`

### `emf.queueChatMessage`

Game function emf/QueueChatMessage.

- Stable id: `0x003601c8`
- Symbol: `emf/QueueChatMessage` (client, clientMain, win64)
- Stability: internal; capability: `chat.ui.offline`
- Parameters: hudChat: opaquePtr (rcx), text: opaquePtr (rdx), arg3: u8 (r8b), arg4: u32 (r9d)
- Returns: `void`

### `emf.uiFrame`

Game function emf/UiFrame.

- Stable id: `0x003601c9`
- Symbol: `emf/UiFrame` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: uiApp: opaquePtr (rcx)
- Returns: `void`

### `emf.pregameState`

Game function emf/PregameState.

- Stable id: `0x003601ca`
- Symbol: `emf/PregameState` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: stateMachine: opaquePtr (rcx), nextState: u8 (dl), flag: u8 (r8b)
- Returns: `void`

### `emf.characterSelected`

Game function emf/CharacterSelected.

- Stable id: `0x003601cb`
- Symbol: `emf/CharacterSelected` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: self: opaquePtr (rcx), selection: opaquePtr (rdx)
- Returns: `void`

### `spawn.createEntity`

Hooked on-demand by gameplay/entities.cpp (detour_typed_checked) and at startup by markers/anchors.cpp (RawHook). Also EMF alias 'CreateEntity'.

- Stable id: `0x003601cc`
- Symbol: `spawn/CreateEntity` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: storage: u64 (rcx), entityId: u32 (edx), request: opaquePtr (r8), mask: opaquePtr (r9)
- Returns: `u32`

### `ui.uiScopeOpen`

Opens a named UI scope in place (scope: the record the game fills; name: the scope's name, its length and its hash). Kiln's skills canvas calls it (skills.canvas); kiln.ui.gamehud sees every open of the game's own HUD scopes in an AFTER tap (ui.game_hud_parts, ui.game_hud_scale) and remembers a HUD part's scope there.

- Stable id: `0x003601cd`
- Symbol: `ui/UiScopeOpen` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: scope: opaquePtr (rcx), name: opaquePtr (rdx)
- Returns: `void`

### `ui.uiScopeClose`

Ends a UI scope the game opened with ui.uiScopeOpen. kiln.ui.gamehud adds a HUD part's offset to the position of its layout node in a BEFORE tap (the game takes the position at the close) and pops the transform it pushed in an AFTER tap.

- Stable id: `0x00360254`
- Symbol: `ui/UiScopeClose` (client, clientMain, win64)
- Stability: internal; capability: `ui.game_hud_parts`
- Parameters: scope: opaquePtr (rcx)
- Returns: `void`

### `ui.uiPushTransform`

Pushes a transform (three floats: scale, translation x, translation y) on a drawing UI layer's transform stack; what the layer draws from then on is scaled and moved by it. kiln.ui.gamehud scales a HUD part with it (ui.game_hud_scale).

- Stable id: `0x00360255`
- Symbol: `ui/UiPushTransform` (client, clientMain, win64)
- Stability: internal; capability: `ui.game_hud_scale`
- Parameters: layer: opaquePtr (rcx), xform: constOpaquePtr (rdx)
- Returns: `void`

### `ui.uiPopTransform`

Pops the top transform off a drawing UI layer's transform stack. kiln.ui.gamehud pops the transform it pushed for a HUD part (ui.game_hud_scale).

- Stable id: `0x00360256`
- Symbol: `ui/UiPopTransform` (client, clientMain, win64)
- Stability: internal; capability: `ui.game_hud_scale`
- Parameters: layer: opaquePtr (rcx)
- Returns: `void`

### `world.getComponentByHash`

Named in server.d/world.json for shared-progression mods.

- Stable id: `0x003601ce`
- Symbol: `world/GetComponentByHash` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: storage: opaquePtr (rcx), accessor: opaquePtr (rdx), typeHash: u32 (r8d), entity: u32 (r9d)
- Returns: `opaquePtr`

### `world.getComponentByHashWrite`

Named in server.d/world.json for shared-progression mods (marks component change tracker).

- Stable id: `0x003601cf`
- Symbol: `world/GetComponentByHashWrite` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: storage: opaquePtr (rcx), accessor: opaquePtr (rdx), entity: u32 (r8d), typeHash: u32 (r9d)
- Returns: `opaquePtr`

### `core.addLogListener`

Registers a callback listener on the game engine's internal log sink (native/core/src/log.cpp).

- Stable id: `0x003601d0`
- Symbol: `AddLogListener` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: callback: opaquePtr (rcx), user: opaquePtr (rdx)
- Returns: `void`

### `core.gameLog`

Game engine internal formatted logging function (EMF alias GameLog, feature log.write).

- Stable id: `0x003601d1`
- Symbol: `GameLog` (both, any, win64)
- Stability: internal; capability: `log.write`
- Parameters: level: u32 (ecx), format: constOpaquePtr (rdx), arg3: u64 (r8), arg4: u64 (r9)
- Returns: `void`

### `ui.actionHints`

Draws the bar with the key hints at the bottom of the screen for one frame. span is {pointer to the hints, u64 count}, options says how the bar is placed. Watch out: the game draws several bars in one frame through this function, so tell them apart by the caller, and an override that doesn't call the original also leaves out the hints Kiln adds for mods. Kiln's own way: Ui.GameHints and UiDraw.HintBar.

- Stable id: `0x003601d2`
- Symbol: `ui/ActionHints` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: span: opaquePtr (rcx), options: constOpaquePtr (rdx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `entry` | `ui/ActionHints` | modify | no | `ui.game_hints` | span:opaquePtr (rcx), stackPtr:opaquePtr (rsp) | span:opaquePtr (rcx) |
| `actionRowEnd` | `ui/ActionRowEnd` | observe | no | `ui.chest.buttons` | - | - |

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.actionHints#hint` | Action Hints Bar: Hint | `ui.actionHint` | client | `ui/ActionHints.HintCall` | Draws one key hint of the bar; runs once per hint. |

### `ui.actionHint`

Draws one key hint, in the bar and in the game's windows, and returns true when it was drawn, false when the hint isn't shown now. entry is the hint, params how it is drawn. Watch out: it runs for every hint of every bar in every frame, and both pointers are good only during the call. Kiln's own way: Ui.GameHints and UiDraw.HintBar.

- Stable id: `0x003601d3`
- Symbol: `ui/ActionHint` (client, clientMain, win64)
- Stability: internal; capability: `ui.game_hints`
- Parameters: entry: constOpaquePtr (rcx), params: constOpaquePtr (rdx)
- Returns: `bool`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `entry` | `ui/ActionHint` | observe | no | `ui.game_hints` | entry:constOpaquePtr (rcx) | - |
| `copied` | `ui/ActionHintCopied` | observe (mutates memory) | no | `ui.game_hints` | frameBase:opaquePtr (rbp) | - |

### `ui.actionHintDraw`

Draws one action's input hint from its action id: fills default text when unset, re-copies the binding record from the game's binding table onto its stack, and calls doActionBindingInputHint.

- Stable id: `0x003604b0`
- Symbol: `ui/ActionHintDraw` (client, clientMain, win64)
- Stability: internal; capability: `ui.game_hints`
- Parameters: action: u8 (cl), params: opaquePtr (rdx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `bindingDraw` | `ui/ActionHintDrawCall` | observe (mutates memory) | no | `ui.game_hints` | record:opaquePtr (rcx), params:opaquePtr (rdx) | - |

### `ui.registryDestroy`

Teardown of the native UI image registry; observed at entry via MidHook2 so native_images drops dangling texture ids.

- Stable id: `0x003601d4`
- Symbol: `ui/UiRegistryDestroy` (client, clientMain, win64)
- Stability: internal; capability: `ui.native_images`
- Parameters: registry: opaquePtr (rcx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `entry` | `ui/UiRegistryDestroy` | observe | no | `ui.native_images` | registry:opaquePtr (rcx) | - |

### `ui.mapHoverCard`

Crosshair/map hover card entry; observed at entry via MidHook2 to copy hovered marker metadata from RCX (map screen).

- Stable id: `0x003601d5`
- Symbol: `ui/MapHoverRead` (client, clientMain, win64)
- Stability: internal; capability: `map.hover`
- Parameters: mapScreen: constOpaquePtr (rcx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `entry` | `ui/MapHoverRead` | observe | no | `map.hover` | mapScreen:constOpaquePtr (rcx) | - |

### `ui.drawDamageNumber`

Draws one floating damage number entry; tapped after animation evaluation and around Immune/Ineffective text calls.

- Stable id: `0x003601d6`
- Symbol: `ui/DrawDamageNumber` (client, clientMain, win64)
- Stability: internal; capability: `ui.damage_numbers`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `afterAnim` | `ui/DmgNumberAfterAnim` | modify | no | `ui.damage_numbers` | visible:u8 (al), entry:constOpaquePtr (r14), frameBase:opaquePtr (rbp), stackPtr:opaquePtr (rsp), immuneTextXmm:xmm128 (xmm7), instance:opaquePtr (rbx), targetUiInfo:opaquePtr (r15) | visible:u8 (al) |
| `immuneTextCall` | `ui/DmgImmuneTextCall` | observe (mutates memory) | no | `ui.damage_numbers` | stackPtr:opaquePtr (rsp) | - |
| `immuneDrawCall` | `ui/DmgImmuneDrawCall` | observe (mutates memory) | no | `ui.damage_numbers` | frameBase:opaquePtr (rbp) | - |
| `beforeLabelStamps` | `ui/DmgBeforeLabelStamps` | observe | no | `ui.damage_numbers` | targetUiInfo:constOpaquePtr (r15), frameBase:opaquePtr (rbp) | - |

### `ui.drawDamageNumberValue`

Formats and draws the numeric text portion of a floating damage number.

- Stable id: `0x003601d7`
- Symbol: `ui/DrawDamageNumberValue` (client, clientMain, win64)
- Stability: internal; capability: `ui.damage_numbers`
- Parameters: animCtx: opaquePtr (rcx), styleParams: opaquePtr (rdx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `afterFormat` | `ui/DmgValAfterFormat` | observe (mutates memory) | no | `ui.damage_numbers` | frameBase:opaquePtr (rbp) | - |
| `afterTextLine` | `ui/DmgValAfterTextLine` | observe (mutates memory) | no | `ui.damage_numbers` | frameBase:opaquePtr (rbp) | - |

### `ui.lootLogWindow`

Draws the HUD loot-log and +XP column; tapped at the two 5-byte E8 call instructions to XpLineUpdate and XpLineDraw.

- Stable id: `0x003601d8`
- Symbol: `ui/LootLogWindow` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `xpUpdateCall` | `ui/LootLogXpUpdateCall` | modify | no | `-` | xpState:opaquePtr (rcx) | shouldDraw:u64 (rax), nextIp:u64 (rip) |
| `xpDrawCall` | `ui/LootLogXpDrawCall` | modify | no | `ui.hud.lines` | xpState:opaquePtr (rcx) | nextIp:u64 (rip) |

### `ui.entityAltarUi`

Draws the Flame Altar main and upgrade pages; hosts 5 distinct mid-hook insertion sites (dynamically looked up as ui/screen_rows.<screen>.*).

- Stable id: `0x003601d9`
- Symbol: `ui/EntityAltarUi` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `flameAltarValuesBefore` | `ui/screen_rows.FlameAltar.values.before` | observe | no | `ui.screen_rows.FlameAltar` | - | - |
| `flameAltarValuesAfter` | `ui/screen_rows.FlameAltar.values.after` | observe | no | `ui.screen_rows.FlameAltar` | - | - |
| `flameAltarActionsBefore` | `ui/screen_rows.FlameAltar.actions.before` | observe | no | `ui.screen_rows.FlameAltar` | - | - |
| `flameAltarActionsAfter` | `ui/screen_rows.FlameAltar.actions.after` | observe | no | `ui.screen_rows.FlameAltar` | - | - |
| `altarUpgradeActionsAfter` | `ui/screen_rows.AltarUpgrade.actions.after` | observe | no | `ui.screen_rows.AltarUpgrade` | - | - |

### `ui.gemForgeMenu`

Top-level Shroud/Gem Forge menu builder; hosts selected-row resolution and frame-end taps.

- Stable id: `0x003601da`
- Symbol: `ui/GemForgeMenu` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `selectResolve` | `ui/GemForgeSelectResolve` | modify | no | `ui.gemforge.sources` | frameBase:opaquePtr (rbp), forgeState:constOpaquePtr (rdi) | resolvedItem:u32 (rcx) |
| `end` | `ui/GemForgeEnd` | observe | no | `ui.gemforge.inspect` | forgeState:constOpaquePtr (rdi) | - |

### `ui.gemForgeActions`

Builds the Gem Forge Insert/Upgrade action buttons and material affordability checks.

- Stable id: `0x003601db`
- Symbol: `ui/GemForgeActions` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `affordSlot` | `ui/GemForgeAffordSlot` | modify | no | `-` | forgeState:constOpaquePtr (r13), haveCount:u32 (eax), haveCountLegacy:u32 (esi), materialLegacy:u32 (r10d) | haveCount:u32 (eax), haveCountLegacy:u32 (esi) |
| `affordUpgrade` | `ui/GemForgeAffordUpgrade` | modify | no | `-` | forgeState:constOpaquePtr (r13), haveCount:u32 (eax), haveCountLegacy:u32 (esi), materialLegacy:u32 (r10d) | haveCount:u32 (eax), haveCountLegacy:u32 (esi) |

### `ui.gemForgeLists`

Builds the Gem Forge WEAPONS and GEMS list filters; tapped to widen allowed weapon-socket item categories.

- Stable id: `0x003601dc`
- Symbol: `ui/GemForgeLists` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `weaponsMask` | `ui/GemForgeWeaponsMask` | observe (mutates memory) | no | `gems.sockets` | stackPtr:opaquePtr (rsp) | - |

### `ui.gemForgeCandidates`

Builds the carrier item candidates pass for the GEMS list; tapped to widen allowed item categories.

- Stable id: `0x003601dd`
- Symbol: `ui/GemForgeCandidates` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `carrierMask` | `ui/GemForgeCarrierMask` | observe (mutates memory) | no | `gems.sockets` | stackPtr:opaquePtr (rsp) | - |

### `ui.entityCheckQuery`

Server/client interaction query update; tapped to run queued Kiln entity-screen interaction checks inside the live iterator frame.

- Stable id: `0x003601de`
- Symbol: `ui/EntityCheckQuery` (both, jobWorker, win64)
- Stability: internal; capability: `ui.entity_check`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `queryHook` | `ui/EntityCheckQueryHook` | observe | no | `ui.entity_check` | frameBase:opaquePtr (rbp) | - |

### `ui.entityNpcWindow`

NPC dialogue/crafting screen drawer; tapped to allow remote Kiln NPC crafting screens past the proximity/state gate.

- Stable id: `0x003601df`
- Symbol: `ui/EntityNpcWindow` (client, clientMain, win64)
- Stability: internal; capability: `ui.entity_screens.npc`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `npcGate` | `ui/EntityNpcGate` | observe (mutates memory) | no | `ui.entity_screens.npc` | npcState:opaquePtr (r15), screenTarget:opaquePtr (rcx) | - |

### `chat.lineRender`

Renders one chat log entry in the HUD or Social chat panel; hosts 3 checked mid-hooks for rich markup, clickable lines, log speaker capture, and name style colour.

- Stable id: `0x003601e0`
- Symbol: `chatui/LineRender` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `textEscapeReturn` | `chatui/LineTextEscapeReturn` | observe (mutates memory) | yes | `-` | escapeResult:opaquePtr (rax), frameBase:opaquePtr (rbp), chatLine:constOpaquePtr (rbx) | - |
| `nameStyleReturn` | `chatui/NameStyleReturn` | observe (mutates memory) | yes | `chat.ui.namecolor` | frameBase:opaquePtr (rbp), chatLine:constOpaquePtr (rbx) | - |
| `textReturn` | `chatui/LineTextReturn` | observe (mutates memory) | yes | `-` | textObj:opaquePtr (rax), frameBase:opaquePtr (rbp), chatLine:constOpaquePtr (rbx), stackPtr:opaquePtr (rsp) | - |

### `chat.hudChatWindow`

HUD chat submission handler; tapped at the QueueChatMessage call to route offline/singleplayer chat locally.

- Stable id: `0x003601e1`
- Symbol: `chatui/HudChatWindow` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `hudSendCall` | `chatui/HudSendCall` | modify | no | `chat.ui.offline` | messageView:constOpaquePtr (rdx) | sendResult:u64 (rax), nextIp:u64 (rip) |

### `client.inputWriter`

Writes per-step local player input and camera pose into ClientPlayerInput; tapped by client.cpp and render.cpp.

- Stable id: `0x003601e2`
- Symbol: `client/InputWriter` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `inputObserved` | `client/InputObserved` | observe (mutates memory) | yes | `-` | frameBase:opaquePtr (rbp), playerInput:constOpaquePtr (r14), worldCtx:constOpaquePtr (rbx) | - |
| `cameraWritten` | `render/client.CameraWritten` | observe | no | `render.camera` | clientGame:constOpaquePtr (rbp), playerInput:constOpaquePtr (r14) | - |

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `client.inputWriter#cameraView` | Client Input Writer: Camera View | `camera.transform` | client | `client/InputWriter.CameraViewCall` | Reads where the camera looks, for the input sent with this frame. |

### `client.inputMessage`

Copies a client step's PlayerInput into the outbound network message; tapped to guard stale button presses.

- Stable id: `0x003601e3`
- Symbol: `client/InputMessage` (client, clientMain, win64)
- Stability: internal; capability: `client.game_input_sites`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `copy` | `client/InputMessageCopy` | observe (mutates memory) | yes | `client.game_input_sites` | messageObj:opaquePtr (r13), inputSrc:constOpaquePtr (rdi), stepR8:u32 (r8d), stepR9:u32 (r9d), stepR10:u32 (r10d), stepR11:u32 (r11d), stepR12:u32 (r12d), stepR14:u32 (r14d), stepR15:u32 (r15d) | - |

### `preview.localProducer`

Render-graph local producer gating whether the character preview pass executes.

- Stable id: `0x003601e4`
- Symbol: `preview/LocalProducer` (client, render, win64)
- Stability: internal; capability: `ui.character_preview_backend`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `predicateResult` | `preview/PredicateResult` | modify | no | `ui.character_preview_backend` | active:u8 (al) | active:u8 (al) |

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `preview.localProducer#rowsBegin` | Character Preview Local Producer: Rows Begin | `world.iterBegin` | client | `preview/LocalProducer.RowsBeginCall` | Starts the walk over the rows of the game's program local_player_ui_render_setup. |

### `preview.clientTeardown`

Client shutdown teardown; tapped before GPU/UI resource destruction so character preview releases its render targets cleanly.

- Stable id: `0x003601e5`
- Symbol: `preview/ClientTeardown` (client, clientMain, win64)
- Stability: internal; capability: `ui.character_preview_backend`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `teardownHook` | `preview/TeardownHook` | observe | no | `ui.character_preview_backend` | appState:opaquePtr (r14) | - |

### `preview.rendererInit`

Client renderer constructor; tapped at entry to raise config.maxScenes from the stock 2 (occupied by the world and stock character preview) to a power-of-two capacity up to config.maxViews so Kiln's own character previews can allocate render scenes without exhausting the single-chunk scene pool.

- Stable id: `0x00360264`
- Symbol: `preview/RendererInit` (client, clientMain, win64)
- Stability: internal; capability: `ui.character_preview_backend`
- Parameters: resultOut: sretPtr (rcx), allocator: opaquePtr (rdx), config: opaquePtr (r8)
- Returns: `opaquePtr`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `entry` | `preview/RendererInit` | observe (mutates memory) | no | `ui.character_preview_backend` | config:opaquePtr (r8) | - |

### `ui.itemDetailBar`

Thumbnail progress-bar drawer invoked for item detail tooltips (no parent function entry symbol in sigdb; anchored on ui/DetailBarDraw).

- Stable id: `0x003601e6`
- Symbol: `ui/DetailBarDraw` (client, clientMain, win64)
- Stability: internal; capability: `ui.values.detail`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `barDraw` | `ui/DetailBarDraw` | observe (mutates memory) | no | `ui.values.detail` | barDesc:opaquePtr (rcx), thumbDesc:constOpaquePtr (rdi) | - |

### `ui.backpackScreen`

Backpack tab UI builder (no parent function entry symbol in sigdb; anchored on ui/BackpackCollectSlots and hosts all 3 Backpack tab taps).

- Stable id: `0x003601e7`
- Symbol: `ui/BackpackCollectSlots` (client, clientMain, win64)
- Stability: internal; capability: `ui.backpack_scroll`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `collectSlots` | `ui/BackpackCollectSlots` | observe (mutates memory) | yes | `ui.backpack_scroll` | model:constOpaquePtr (rcx), stackVec:opaquePtr (rdx) | - |
| `gridDrawCall` | `ui/BackpackGridDrawCall` | observe | yes | `ui.backpack_scroll` | frameBase:opaquePtr (rbp), groupDesc:constOpaquePtr (r14), builder:opaquePtr (r15) | - |
| `gridAfterDraw` | `ui/BackpackGridAfterDraw` | observe | yes | `ui.backpack_scroll` | - | - |

### `ui.systemMenuColumn`

System Menu button column builder (no parent function entry symbol in sigdb; anchored on ui/SystemMenuColumnOpened).

- Stable id: `0x003601e8`
- Symbol: `ui/SystemMenuColumnOpened` (client, clientMain, win64)
- Stability: internal; capability: `ui.menu_scroll`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `opened` | `ui/SystemMenuColumnOpened` | observe | no | `ui.menu_scroll` | frameBase:opaquePtr (rbp) | - |
| `closing` | `ui/SystemMenuColumnClosing` | observe | no | `ui.menu_scroll` | frameBase:opaquePtr (rbp) | - |

### `ui.hudMenuController`

HUD tabbed menu controller (no parent function entry symbol in sigdb; anchored on ui/HudMenuTabRead).

- Stable id: `0x003601e9`
- Symbol: `ui/HudMenuTabRead` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `tabRead` | `ui/HudMenuTabRead` | observe (mutates memory) | no | `map.tabs` | tabSlot:opaquePtr (rcx) | - |
| `closeTest` | `ui/HudMenuCloseTest` | modify | no | `map.close` | shouldClose:u8 (bl) | shouldClose:u8 (bl) |

### `ui.mapCentering`

Map centering scope open site (no parent function entry symbol in sigdb; anchored on ui/MapCenteringOpen).

- Stable id: `0x003601ea`
- Symbol: `ui/MapCenteringOpen` (client, clientMain, win64)
- Stability: internal; capability: `map.view.clip`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `open` | `ui/MapCenteringOpen` | observe | no | `map.view.clip` | stackPtr:opaquePtr (rsp) | - |

### `chat.markupParser`

Rich-text markup tag parser (no parent function entry symbol in sigdb; anchored on chatui/MarkupTagMiss and hosts both opening and closing tag miss taps).

- Stable id: `0x003601eb`
- Symbol: `chatui/MarkupTagMiss` (client, clientMain, win64)
- Stability: internal; capability: `chat.ui.colors`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `tagMiss` | `chatui/MarkupTagMiss` | modify | yes | `chat.ui.colors` | resolvedView:opaquePtr (rax), tagNameLen:u64 (rbx), frameBase:opaquePtr (rbp) | resolvedView:opaquePtr (rax), tagNameLen:u64 (rbx) |
| `closeMiss` | `chatui/MarkupCloseMiss` | modify | yes | `chat.ui.colors` | curIp:u64 (rip), frameBase:opaquePtr (rbp) | curIp:u64 (rip) |

### `chat.hudChatGate`

Multiplayer gate hiding the HUD chat box in solo/offline mode (no parent function entry symbol in sigdb).

- Stable id: `0x003601ec`
- Symbol: `chatui/HudChatGate` (client, clientMain, win64)
- Stability: internal; capability: `chat.ui.offline`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `gate` | `chatui/HudChatGate` | modify | no | `chat.ui.offline` | sessionState:u64 (rax) | nextIp:u64 (rip) |

### `chat.openGate`

Multiplayer gate blocking the chat open hotkey in solo/offline mode (no parent function entry symbol in sigdb).

- Stable id: `0x003601ed`
- Symbol: `chatui/ChatOpenGate` (client, clientMain, win64)
- Stability: internal; capability: `chat.ui.offline`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `gate` | `chatui/ChatOpenGate` | modify | no | `chat.ui.offline` | inputCtx:constOpaquePtr (r15) | nextIp:u64 (rip) |

### `client.cursorTrace`

Client cursor raycast and build-cursor query pass (client_cursor; no parent function entry symbol in sigdb, anchored on client/CrosshairObserved).

- Stable id: `0x003601ee`
- Symbol: `client/CrosshairObserved` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `crosshairObserved` | `client/CrosshairObserved` | observe | yes | `client.crosshair_trace` | frameBase:opaquePtr (rbp) | - |
| `cursorQueryObserved` | `client/CursorQueryObserved` | observe (mutates memory) | yes | `client.build_cursor_query` | frameBase:opaquePtr (rbp) | - |

### `render.outlinePalette0`

First outline palette colour conversion function (no parent function entry symbol in sigdb; anchored on outline/Palette0.Group1).

- Stable id: `0x003601ef`
- Symbol: `outline/Palette0.Group1` (client, render, win64)
- Stability: internal; capability: `ui.world_outline`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `group1` | `outline/Palette0.Group1` | modify | yes | `ui.world_outline` | rgba:u32 (edx) | rgba:u32 (edx) |
| `group2` | `outline/Palette0.Group2` | modify | yes | `ui.world_outline` | rgba:u32 (edx) | rgba:u32 (edx) |
| `group3` | `outline/Palette0.Group3` | modify | yes | `ui.world_outline.colors` | linear:xmm128 (xmm3) | linear:xmm128 (xmm3) |
| `group4` | `outline/Palette0.Group4` | modify | yes | `ui.world_outline.colors` | linear:xmm128 (xmm3) | linear:xmm128 (xmm3) |
| `group1Linear` | `outline/Palette0.Group1Linear` | modify | yes | `ui.world_outline` | linear:xmm128 (xmm3) | linear:xmm128 (xmm3) |
| `group2Linear` | `outline/Palette0.Group2Linear` | modify | yes | `ui.world_outline` | linear:xmm128 (xmm3) | linear:xmm128 (xmm3) |

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `render.outlinePalette0#group1Colour` | Outline Colour Palette Pass 0: Group 1 Colour | `render.outlineColour` | client | `outline/Palette0.Group1.Group1ColourCall` | Converts the colour of outline group 1 of this palette. |
| `render.outlinePalette0#group2Colour` | Outline Colour Palette Pass 0: Group 2 Colour | `render.outlineColour` | client | `outline/Palette0.Group1.Group2ColourCall` | Converts the colour of outline group 2 of this palette. |
| `render.outlinePalette0#group3Colour` | Outline Colour Palette Pass 0: Group 3 Colour | `render.outlineColour` | client | `outline/Palette0.Group1.Group3ColourCall` | Converts the colour of outline group 3 of this palette. |
| `render.outlinePalette0#group4Colour` | Outline Colour Palette Pass 0: Group 4 Colour | `render.outlineColour` | client | `outline/Palette0.Group1.Group4ColourCall` | Converts the colour of outline group 4 of this palette. |

### `render.outlinePalette1`

Second outline palette colour conversion function (no parent function entry symbol in sigdb; anchored on outline/Palette1.Group1).

- Stable id: `0x003601f0`
- Symbol: `outline/Palette1.Group1` (client, render, win64)
- Stability: internal; capability: `ui.world_outline`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `group1` | `outline/Palette1.Group1` | modify | yes | `ui.world_outline` | rgba:u32 (edx) | rgba:u32 (edx) |
| `group2` | `outline/Palette1.Group2` | modify | yes | `ui.world_outline` | rgba:u32 (edx) | rgba:u32 (edx) |
| `group3` | `outline/Palette1.Group3` | modify | yes | `ui.world_outline.colors` | linear:xmm128 (xmm3) | linear:xmm128 (xmm3) |
| `group4` | `outline/Palette1.Group4` | modify | yes | `ui.world_outline.colors` | linear:xmm128 (xmm3) | linear:xmm128 (xmm3) |
| `group1Linear` | `outline/Palette1.Group1Linear` | modify | yes | `ui.world_outline` | linear:xmm128 (xmm3) | linear:xmm128 (xmm3) |
| `group2Linear` | `outline/Palette1.Group2Linear` | modify | yes | `ui.world_outline` | linear:xmm128 (xmm3) | linear:xmm128 (xmm3) |

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `render.outlinePalette1#group1Colour` | Outline Colour Palette Pass 1: Group 1 Colour | `render.outlineColour` | client | `outline/Palette1.Group1.Group1ColourCall` | Converts the colour of outline group 1 of this palette. |
| `render.outlinePalette1#group2Colour` | Outline Colour Palette Pass 1: Group 2 Colour | `render.outlineColour` | client | `outline/Palette1.Group1.Group2ColourCall` | Converts the colour of outline group 2 of this palette. |
| `render.outlinePalette1#group3Colour` | Outline Colour Palette Pass 1: Group 3 Colour | `render.outlineColour` | client | `outline/Palette1.Group1.Group3ColourCall` | Converts the colour of outline group 3 of this palette. |
| `render.outlinePalette1#group4Colour` | Outline Colour Palette Pass 1: Group 4 Colour | `render.outlineColour` | client | `outline/Palette1.Group1.Group4ColourCall` | Converts the colour of outline group 4 of this palette. |

### `render.instanceUpload`

Render instance packer upload site (no parent function entry symbol in sigdb; anchored on outline/InstanceUpload).

- Stable id: `0x00360266`
- Symbol: `outline/InstanceUpload` (client, render, win64)
- Stability: internal; capability: `ui.mesh_glow`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `upload` | `outline/InstanceUpload` | observe (mutates memory) | yes | `ui.mesh_glow` | renderer:opaquePtr (r15), index:u32 (edx), instanceData:opaquePtr (r9) | - |

### `items.createPide`

Scope anchor for mid-function tap(s) in items/CreatePide (sigdbScopeOnly).

- Stable id: `0x003601f1`
- Symbol: `items/CreatePide` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `pideSpawn` | `items/PideSpawn` | observe (mutates memory) | no | `-` | frameBase:opaquePtr (rbp), itemInfo:constOpaquePtr (rdi) | - |
| `pideRarity` | `items/PideRarity` | modify | no | `items.gear.rolls` | itemInfo:constOpaquePtr (rdi), rarityOpt:u64 (rbx) | rarityOpt:u64 (rbx) |

### `items.armorSlot`

Scope anchor for mid-function tap(s) in items/ArmorSlot (sigdbScopeOnly).

- Stable id: `0x003601f2`
- Symbol: `items/ArmorSlot` (both, jobWorker, win64)
- Stability: internal; capability: `items.gear.armor`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `armorSlotBase` | `items/ArmorSlotBase` | observe | no | `items.gear.armor` | stackPtr:opaquePtr (rsp), jobRef:constOpaquePtr (r14), armorValues:opaquePtr (r15) | - |
| `armorSlotEnd` | `items/ArmorSlotEnd` | observe (mutates memory) | no | `items.gear.armor` | armorValues:opaquePtr (r15) | - |

### `gameplay.inventorySort`

Scope anchor for mid-function tap(s) in gameplay/InventorySort (sigdbScopeOnly).

- Stable id: `0x003601f3`
- Symbol: `gameplay/InventorySort` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `sortTxReady` | `items/SortTxReady` | observe | yes | `items.transfer.sort` | frameBase:opaquePtr (rbp), programCtx:constOpaquePtr (r14) | - |
| `sortTake` | `items/SortTake` | modify | yes | `items.transfer.sort` | pageEntity:entityId (ebx), slotIndex:u8 (dil) | nextIp:u64 (rip) |
| `sortPut` | `items/SortPut` | modify | yes | `items.transfer.sort` | frameBase:opaquePtr (rbp), stackIndex:u64 (r15) | targetSlot:slotId (rax) |

### `items.actorSpawnUpdate`

Scope anchor for mid-function tap(s) in items/ActorSpawnUpdate (ecsProgramUpdate).

- Stable id: `0x003601f4`
- Symbol: `items/ActorSpawnUpdate` (both, jobWorker, win64)
- Stability: internal; capability: `items.tool_wear_debit`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `spawnWearCall` | `items/SpawnWearCall` | modify | no | `items.tool_wear_debit` | durability:opaquePtr (rcx), delta:s32 (r8d), actor:entityId (r9d), programCtx:opaquePtr (r12), durAccessor:u64 (r14), frameBase:opaquePtr (rbp), stackPtr:opaquePtr (rsp) | delta:s32 (r8d) |
| `releaseCount` | `combat/ReleaseCount` | modify | yes | `combat.release` | count:s32 (eax), event:opaquePtr (rbx), subSequence:opaquePtr (rdi), programCtx:opaquePtr (r12), frameBase:opaquePtr (rbp) | count:s32 (eax) |
| `releaseSpawn` | `combat/ReleaseSpawn` | observe (mutates memory) | yes | `combat.release` | params:opaquePtr (rdx), event:opaquePtr (rbx) | - |
| `castImpactCount` | `combat/CastImpactCount` | modify | yes | `combat.cast_release` | count:s32 (eax), event:opaquePtr (rsi), subSequence:opaquePtr (rdi), frameBase:opaquePtr (rbp) | count:s32 (eax) |

### `items.areaDeposit`

Puts a player's items into the containers near a workbench or a container (the quick deposit). player and station are entity numbers, payload is 16 bytes. It writes the result into resultOut (12 bytes: u8 code, 0 when it worked, then u32 at 4 and at 8) and returns resultOut. Watch out: it runs on a job thread of the server's and the client's world, so take no lock a tick could hold, and an override has to fill resultOut itself. Kiln's own way: Items.QuickStack and Items.MoveAll.

- Stable id: `0x003601f5`
- Symbol: `items/AreaDeposit` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: resultOut: opaquePtr (rcx), context: opaquePtr (rdx), player: u32 (r8d), station: u32 (r9d), payload: opaquePtr (stack0)
- Returns: `opaquePtr`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `areaDepositStockRet` | `stations/AreaDepositStockRet` | observe (mutates memory) | no | `stations.stock_overlay_guard` | frameBase:opaquePtr (rbp) | - |

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `items.areaDeposit#kindStock` | Items: Area Deposit: Container Kind | `world.recordTemplatePart` | both | `items/AreaDeposit.KindStockCall` | Reads whether containers of this kind take deposits (InventoryCraftingStock, 1 byte). The game reads the answer without a null check. |
| `items.areaDeposit#ownSwitch` | Items: Area Deposit: Container Switch | `world.recordPart` | both | `items/AreaDeposit.OwnSwitchCall` | Reads the switch players have on the container itself (DynamicInventoryCraftingStock, 2 bytes: set, on). The game reads the answer without a null check. |

### `stations.clientCraftingMenuOption`

Scope anchor for mid-function tap(s) in stations.clientCraftingMenuOption (unnamedClientUiFunction).

- Stable id: `0x003601f6`
- Symbol: `stations/client.AvailableOptionRet` (client, clientMain, win64)
- Stability: internal; capability: `stations.stock_ui`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `availableOptionRet` | `stations/client.AvailableOptionRet` | modify | no | `stations.stock_ui` | frameBase:opaquePtr (rbp), optionRecord:constOpaquePtr (rsi), count:u32 (edi) | count:u32 (edi) |

### `locks.evalLock`

Scope anchor for mid-function tap(s) in locks.evalLock (unnamedProgramFunction).

- Stable id: `0x003601f7`
- Symbol: `locks/LockCountRet` (both, any, win64)
- Stability: internal; capability: `items.lock_sources`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `lockCountRet` | `locks/LockCountRet` | observe (mutates memory) | no | `items.lock_sources` | frameBase:opaquePtr (rbp), interactionLock:constOpaquePtr (r14), stackPtr:opaquePtr (rsp) | - |

### `locks.interactionAttemptPay`

Scope anchor for mid-function tap(s) in locks.interactionAttemptPay (unnamedProgramFunction).

- Stable id: `0x003601f8`
- Symbol: `locks/LockPaid` (both, jobWorker, win64)
- Stability: internal; capability: `items.lock_sources`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `lockPaid` | `locks/LockPaid` | observe (mutates memory) | no | `items.lock_sources` | stackPtr:opaquePtr (rsp), interactionLock:constOpaquePtr (rsi), guestPtr:constOpaquePtr (r14), frameBase:opaquePtr (rbp) | - |

### `locks.clientLockedPrompt`

Scope anchor for mid-function tap(s) in locks.clientLockedPrompt (unnamedClientUiFunction).

- Stable id: `0x003601f9`
- Symbol: `locks/client.UiLockCountRet` (client, clientMain, win64)
- Stability: internal; capability: `items.lock_sources`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `uiLockCountRet` | `locks/client.UiLockCountRet` | observe (mutates memory) | no | `items.lock_sources` | frameBase:opaquePtr (rbp), interactionLock:constOpaquePtr (rdi) | - |

### `locks.clientPromptDraw`

Scope anchor for mid-function tap(s) in locks.clientPromptDraw (unnamedClientUiFunction).

- Stable id: `0x003601fa`
- Symbol: `locks/client.LockRowCount` (client, clientMain, win64)
- Stability: internal; capability: `items.lock_sources`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `lockRowCount` | `locks/client.LockRowCount` | modify | no | `items.lock_sources` | promptRecord:constOpaquePtr (r14), count:u32 (r8d) | count:u32 (r8d) |

### `respec.clientNodeDetails`

Scope anchor for mid-function tap(s) in respec.clientNodeDetails (unnamedClientUiFunction).

- Stable id: `0x003601fb`
- Symbol: `respec/client.NodeCountRet` (client, clientMain, win64)
- Stability: internal; capability: `crafting.respec_sources`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `nodeCountRet` | `respec/client.NodeCountRet` | modify | no | `crafting.respec_sources` | uiPlayData:constOpaquePtr (r12), count:u32 (eax), nodeCost:u16 (r14w) | count:u32 (eax) |

### `respec.clientAltarReskill`

Scope anchor for mid-function tap(s) in respec.clientAltarReskill (unnamedClientUiFunction).

- Stable id: `0x003601fc`
- Symbol: `respec/client.AltarCountRet` (client, clientMain, win64)
- Stability: internal; capability: `crafting.respec_sources`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `altarCountRet` | `respec/client.AltarCountRet` | modify | no | `crafting.respec_sources` | uiPlayData:constOpaquePtr (rdi), count:u32 (eax) | count:u32 (eax) |

### `respec.clientTreeHeader`

Scope anchor for mid-function tap(s) in respec.clientTreeHeader (unnamedClientUiFunction).

- Stable id: `0x003601fd`
- Symbol: `respec/client.HeaderCountRet` (client, clientMain, win64)
- Stability: internal; capability: `crafting.respec_sources`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `headerCountRet` | `respec/client.HeaderCountRet` | modify | no | `crafting.respec_sources` | count:u32 (eax), uiPlayDataRbx:constOpaquePtr (rbx), uiPlayDataRsi:constOpaquePtr (rsi), uiPlayDataRdi:constOpaquePtr (rdi) | count:u32 (eax) |

### `build.cursorCheck`

Scope anchor for mid-function tap(s) in build.cursorCheck (unnamedProgramFunction).

- Stable id: `0x003601fe`
- Symbol: `build/CursorStockRet` (both, any, win64)
- Stability: internal; capability: `crafting.build_sources`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `cursorStockRet` | `build/CursorStockRet` | modify | no | `crafting.build_sources` | baseCount:u32 (eax), bagCount:u32 (ebx), neededCount:u32 (ebp), cursorQuery:constOpaquePtr (rsi), cursorCtx:constOpaquePtr (rdi) | baseCount:u32 (eax) |

### `combat.seqAdvance`

Scope anchor for SeqAdvance (per-actor sequence advance helper) mid-function tap(s).

- Stable id: `0x003601ff`
- Symbol: `speed/SeqAdvance` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `seqClock` | `speed/SeqClock` | observe (mutates memory) | yes | `combat.action_speed` | elapsedNsPtr:opaquePtr (rax), rowAccessor:opaquePtr (rbx), actionSequenceServer:constOpaquePtr (rsi), actionSequenceClient:constOpaquePtr (rdi) | - |

### `combat.graphWrap`

Scope anchor for GraphWrap (animation graph binding wrapper) mid-function tap(s).

- Stable id: `0x00360200`
- Symbol: `speed/GraphWrap` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `graphBind` | `speed/GraphBind` | observe | yes | `combat.action_speed` | graphInstance:opaquePtr (rax), callerFrameBase:opaquePtr (rbp) | - |

### `combat.rangedWeaponUpdate`

Scope anchor for server_player_ranged_weapon mid-function tap(s).

- Stable id: `0x00360201`
- Symbol: `speed/BowTiming` (both, jobWorker, win64)
- Stability: internal; capability: `combat.bow_timing`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `bowTiming` | `speed/BowTiming` | observe (mutates memory) | yes | `combat.bow_timing` | weaponParams:opaquePtr (rax), frameBase:opaquePtr (rbp), rowAccessor:opaquePtr (r12) | - |

### `combat.rangedStateMachine`

Scope anchor for the ranged weapon state machine's join (Holster, Aim, AimAndCharge, Fire, FireEaseOut), called once per player and step by server_player_ranged_weapon: every branch meets where the new state is compared with the old one.

- Stable id: `0x00360248`
- Symbol: `combat/CastState` (both, jobWorker, win64)
- Stability: internal; capability: `combat.cast`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `castState` | `combat/CastState` | modify (mutates memory) | yes | `combat.cast` | newState:u8 (al), machine:opaquePtr (rsi), input:opaquePtr (rdi), params:opaquePtr (r14), now:u64 (rbx), rowAccessor:opaquePtr (r12) | newState:u8 (al) |

### `combat.costPay`

The payer of one PayUsageCost sequence event (actor_pay_usage_cost calls it for each one in the step's window, its only caller, and does not read a result): reads the event's costs (its own impactValues, else the trigger's cost item's) through the usage-cost reader, lowers the actor's stamina, mana, fuel and special ability by them and uses up the item when the event consumes. kiln.combat.cast cancels it for an actor whose release a handler refused with refund in the same step (SpellEvents, Combat.OnRelease).

- Stable id: `0x00360249`
- Symbol: `combat/CostPay` (both, jobWorker, win64)
- Stability: internal; capability: `combat.cast_refund`
- Parameters: costItem: opaquePtr (rcx), event: opaquePtr (rdx), iterator: opaquePtr (r8)
- Returns: `void`

### `combat.animGraphSlotsUpdate`

Scope anchor for server_update_animation_graph_slots_2 mid-function tap(s).

- Stable id: `0x00360202`
- Symbol: `speed/HandSlots` (both, jobWorker, win64)
- Stability: internal; capability: `combat.melee_sampling`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `handSlots` | `speed/HandSlots` | observe | yes | `combat.melee_sampling` | rowAccessor:opaquePtr (r15), stackPtr:opaquePtr (rsp) | - |

### `combat.sequenceEventCollider`

Scope anchor for sequence_event_collider mid-function tap(s).

- Stable id: `0x00360203`
- Symbol: `speed/ColliderCreate` (both, jobWorker, win64)
- Stability: internal; capability: `combat.melee_sampling`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `colliderCreate` | `speed/ColliderCreate` | observe | yes | `combat.melee_sampling` | colliderSystem:opaquePtr (rcx), impact:entityId (edx), source:entityId (r8d), posePair:constOpaquePtr (r9), eventColliders:constOpaquePtr (r14), frameBase:opaquePtr (rbp) | - |
| `colliderMove` | `speed/ColliderMove` | observe | yes | `combat.melee_sampling` | colliderSystem:opaquePtr (rcx), rowAccessor:opaquePtr (rsi), currentPose:constOpaquePtr (r8), eventColliders:constOpaquePtr (r14), frameBase:opaquePtr (rbp) | - |

### `combat.castShapeInner`

Scope anchor for CastShapeInner (Jolt query helper called by speed/CastShape) mid-function tap(s).

- Stable id: `0x00360204`
- Symbol: `speed/ContactWriter` (both, jobWorker, win64)
- Stability: internal; capability: `combat.melee_sampling`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `contactWriter` | `speed/ContactWriter` | modify | yes | `combat.melee_sampling` | contactList:opaquePtr (r13) | contactList:opaquePtr (r13) |

### `combat.impactPrepareHelper`

Scope anchor for impact_prepare helper (called by impact_prepare) mid-function tap(s).

- Stable id: `0x00360205`
- Symbol: `speed/ImpactContacts` (both, jobWorker, win64)
- Stability: internal; capability: `combat.melee_sampling`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `impactContacts` | `speed/ImpactContacts` | observe (mutates memory) | yes | `combat.melee_sampling` | frameBase:opaquePtr (rbp), impactObj:opaquePtr (rsi) | - |

### `combat.fallDamageInfliction`

Scope anchor for fall_damage_infliction mid-function tap(s).

- Stable id: `0x00360206`
- Symbol: `combat/FallCheck` (both, jobWorker, win64)
- Stability: internal; capability: `combat.falls`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `fallCheck` | `combat/FallCheck` | observe (mutates memory) | no | `combat.falls` | frameBase:opaquePtr (rbp), programCtx:opaquePtr (r15) | - |
| `fallStore` | `combat/FallStore` | modify | no | `combat.falls` | dynamicFallDamage:opaquePtr (rax) | flippedPct:f32 (xmm6) |

### `combat.regenProgram`

Scope anchor for health_recharge mid-function tap(s).

- Stable id: `0x00360207`
- Symbol: `combat/RegenProgram` (both, jobWorker, win64)
- Stability: service; capability: `combat.regen`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `regenAdd` | `combat/RegenAdd` | modify | no | `combat.regen` | regenPoints:s32 (eax), programCtx:opaquePtr (r13) | regenPoints:s32 (eax) |

### `combat.costReader`

Scope anchor for the usage-cost reader's exit tap: one Sint32 cost (stamina, mana, fuel, fuel charges, special ability) read from an item's and a sequence event's impactValues, ManaCost already times ManaCostMod. Called by the payer (actor_pay_usage_cost) and the can-afford check of player sequences.

- Stable id: `0x00360242`
- Symbol: `combat/CostReader` (both, jobWorker, win64)
- Stability: internal; capability: `combat.cost`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `costResult` | `combat/CostResult` | observe (mutates memory) | yes | `combat.cost` | result:opaquePtr (rax), frameBase:opaquePtr (rbp) | - |

### `combat.regenRamp`

Scope anchor for the shared regeneration ramp's rate tap (health_recharge, stamina_recharge, mana_regeneration and bodyheat_recharge call it: acc += Recharge x smootherstep x RechargeMod x rechargeModifier x dt).

- Stable id: `0x00360243`
- Symbol: `combat/RegenRamp` (both, jobWorker, win64)
- Stability: internal; capability: `combat.regen_rate`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `regenRate` | `combat/RegenRate` | modify | yes | `combat.regen_rate` | ratePerSecond:f32 (xmm2), deltaSeconds:f32 (xmm1), programCtx:opaquePtr (rdi), stackPtr:opaquePtr (rsp) | ratePerSecond:f32 (xmm2) |

### `combat.changeAttributeValue`

Scope anchor for changeAttributeValue mid-function tap(s).

- Stable id: `0x00360208`
- Symbol: `combat/AttrChangeRecord` (both, jobWorker, win64)
- Stability: internal; capability: `combat.attr_heals`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `attrChangeRecord` | `combat/AttrChangeRecord` | observe | no | `combat.attr_heals` | attributeId:u32 (ebx), beforeValue:s32 (r13d), afterValue:s32 (r14d), entity:entityId (edi) | - |

### `rules.cursorFlags`

Scope anchor for CursorFlags (build cursor refusal flag computation) mid-function tap(s).

- Stable id: `0x00360209`
- Symbol: `rules/CursorFlags` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `cursorFlagsStored` | `rules/CursorFlagsStored` | observe (mutates memory) | no | `-` | flagsPtr:opaquePtr (rbx), cursorCtx:opaquePtr (rsi), queryPtr:opaquePtr (rdi), stackPtr:opaquePtr (rsp) | - |
| `cursorFlagsOccupied` | `rules/CursorFlagsOccupied` | observe (mutates memory) | no | `rules.cursor_occupied` | flagsPtr:opaquePtr (rbx), cursorCtx:opaquePtr (rsi) | - |
| `altarPlacementFinal` | `rules/AltarPlacementFinal` | observe (mutates memory) | no | `rules.active_altar_placement` | stackPtr:opaquePtr (rsp), cursorCtx:opaquePtr (rsi), flagsPtr:opaquePtr (rbx), queryPtr:opaquePtr (rdi) | - |

### `rules.altarCursorMain`

Scope anchor for AltarCursorMain (main placement bounds check called by rules/CursorFlags) mid-function tap(s).

- Stable id: `0x0036020a`
- Symbol: `rules/AltarCursorMain` (both, jobWorker, win64)
- Stability: service; capability: `rules.active_altar_placement`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `altarPlacementCapture` | `rules/AltarPlacementCapture` | observe | no | `rules.active_altar_placement` | frameBase:opaquePtr (rbp), queryPtr:constOpaquePtr (r13), flagsPtr:opaquePtr (rdi), cursorCtx:opaquePtr (rsi) | - |

### `rules.altarRemovalCheck`

Scope anchor for Shared altar removal inhibitor check mid-function tap(s).

- Stable id: `0x0036020b`
- Symbol: `rules/AltarRemovalLayout` (both, jobWorker, win64)
- Stability: service; capability: `rules.active_altar_removal`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `altarRemovalInhibitor` | `rules/AltarRemovalInhibitor` | observe (mutates memory) | no | `rules.active_altar_removal` | stackPtr:opaquePtr (rsp), cursorCtx:opaquePtr (rdi), candidateTarget:constOpaquePtr (rsi) | - |

### `rules.serverCursorNoPrediction`

Scope anchor for server_cursor_no_prediction mid-function tap(s).

- Stable id: `0x0036020c`
- Symbol: `rules/CursorReported` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `cursorReported` | `rules/CursorReported` | observe (mutates memory) | no | `-` | serverCursor:opaquePtr (rax), frameBase:opaquePtr (rbp), stackPtr:opaquePtr (rsp) | - |
| `zoneFlag` | `rules/ZoneFlag` | modify | no | `rules.zone` | inBuildZone:u8 (al), programCtx:opaquePtr (r12) | inBuildZone:u8 (al) |

### `rules.playerCanTriggerGlider`

Scope anchor for player_can_trigger_glider mid-function tap(s).

- Stable id: `0x0036020d`
- Symbol: `rules/GliderAllowed` (both, jobWorker, win64)
- Stability: internal; capability: `rules.no_glider`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `gliderAllowed` | `rules/GliderAllowed` | modify | no | `rules.no_glider` | canTrigger:u8 (cl), programCtx:opaquePtr (rbx) | canTrigger:u8 (cl) |

### `rules.gravityApplyVelocityActor`

Scope anchor for gravity_apply_velocity_actor mid-function tap(s).

- Stable id: `0x0036020e`
- Symbol: `rules/GlideGravity` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `glideGravity` | `rules/GlideGravity` | modify | no | `-` | frameBase:opaquePtr (rbp), programCtx:opaquePtr (rdi), gravity:f32 (xmm6) | gravity:f32 (xmm6) |
| `flightGravity` | `rules/FlightGravity` | modify | no | `rules.flight` | gravity:f32 (xmm6), programCtx:opaquePtr (rdi), frameBase:opaquePtr (rbp) | gravity:f32 (xmm6) |
| `fallLimit` | `rules/FallLimit` | modify | no | `rules.fall_speed` | frameBase:opaquePtr (rbp), programCtx:opaquePtr (rdi), topFallSpeed:f32 (xmm6) | topFallSpeed:f32 (xmm6) |

### `rules.locomotionState`

Scope anchor for locomotion_state mid-function tap(s).

- Stable id: `0x0036020f`
- Symbol: `rules/LocoStateWrite` (both, jobWorker, win64)
- Stability: internal; capability: `rules.flight`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `locoStateWrite` | `rules/LocoStateWrite` | modify | no | `rules.flight` | frameBase:opaquePtr (rbp), stackPtr:opaquePtr (rsp), nextState:u8 (al), programCtx:opaquePtr (rsi) | nextState:u8 (al) |

### `rules.locomotionAnimation`

Scope anchor for locomotion_animation mid-function taps: the locomotion state its switch picks the animation state from, and the one its locomotion-mode id input is made from (character flight's look).

- Stable id: `0x0036024a`
- Symbol: `rules/FlightPoseState` (both, jobWorker, win64)
- Stability: internal; capability: `rules.flight_pose`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `flightPoseState` | `rules/FlightPoseState` | modify | no | `rules.flight_pose` | frameBase:opaquePtr (rbp), programCtx:opaquePtr (r12), dynLoco:constOpaquePtr (rax), state:u8 (sil) | state:u8 (sil) |
| `flightPoseMode` | `rules/FlightPoseMode` | modify | no | `rules.flight_pose` | frameBase:opaquePtr (rbp), state:u8 (cl) | state:u8 (cl) |

### `rules.rangedWeaponReady`

Scope anchor for server_player_ranged_weapon's readiness test (may the ranged weapon act: not dead, not sky diving or sliding, and grounded or already in ranged combat): its grounded test (character flight's actions).

- Stable id: `0x0036024b`
- Symbol: `rules/FlightRangedGate` (both, jobWorker, win64)
- Stability: internal; capability: `rules.flight_ranged`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `flightRangedGate` | `rules/FlightRangedGate` | modify | no | `rules.flight_ranged` | iterator:opaquePtr (rsi), grounded:u8 (al) | grounded:u8 (al) |

### `rules.playerControlActionSequence`

Scope anchor for player_control_action_sequence mid-function tap(s).

- Stable id: `0x00360210`
- Symbol: `rules/FlyGate` (both, jobWorker, win64)
- Stability: internal; capability: `rules.fly`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `flyGate` | `rules/FlyGate` | modify | no | `rules.fly` | allowFly:u8 (bl), programCtx:opaquePtr (rdi), frameBase:opaquePtr (rbp) | allowFly:u8 (bl) |

### `rules.fogResistanceUpdate`

Scope anchor for fog_resistance_update mid-function tap(s).

- Stable id: `0x00360211`
- Symbol: `rules/ShroudDrain` (both, jobWorker, win64)
- Stability: internal; capability: `rules.shroud`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `shroudDrain` | `rules/ShroudDrain` | modify | no | `rules.shroud` | fogType:u8 (bl), programCtx:opaquePtr (r15), stackPtr:opaquePtr (rsp), curSlot:u16 (r13w), maxSlot:u16 (r12w) | fogType:u8 (bl) |

### `rules.staminaDepletionGlider`

Scope anchor for stamina_depletion_glider mid-function tap(s).

- Stable id: `0x00360212`
- Symbol: `rules/GlideStamina` (both, jobWorker, win64)
- Stability: internal; capability: `rules.glide`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `glideStamina` | `rules/GlideStamina` | modify | no | `rules.glide` | staminaDrain:f32 (xmm6), programCtx:opaquePtr (rdi) | staminaDrain:f32 (xmm6) |

### `rules.actorRotation`

Scope anchor for actor_rotation mid-function tap(s).

- Stable id: `0x00360213`
- Symbol: `rules/GlideSteerInput` (both, jobWorker, win64)
- Stability: service; capability: `rules.glide_steer`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `glideSteer` | `rules/GlideSteer` | modify | no | `rules.glide_steer` | frameBase:opaquePtr (rbp), pitchStep:f32 (xmm6), pitch:f32 (xmm14), maxStep:f32 (xmm2) | pitchStep:f32 (xmm6) |

### `rules.fillUiHealthbar`

Scope anchor for fill_ui_healthbar mid-function tap(s).

- Stable id: `0x00360214`
- Symbol: `rules/client.Healthbar` (client, clientMain, win64)
- Stability: service; capability: `rules.healthbar_guard`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `healthbarRay` | `rules/client.HealthbarRay` | observe (mutates memory) | no | `rules.healthbar_guard` | rayStart:opaquePtr (rdx), rayEnd:opaquePtr (r8), playerX:f32 (xmm14), playerY:f32 (xmm15), frameBase:opaquePtr (rbp) | - |

### `rules.hudCompass`

Scope anchor for doHudCompass mid-function tap(s).

- Stable id: `0x00360215`
- Symbol: `rules/client.HudCompass` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `playerCompassDistance` | `rules/client.PlayerCompassDistance` | modify | no | `rules.player_compass` | - | compassDistSq:f32 (xmm7) |

### `rules.playerNameplates`

Scope anchor for PlayerNameplates drawing loop mid-function tap(s).

- Stable id: `0x00360216`
- Symbol: `rules/client.PlayerNameplates` (client, clientMain, win64)
- Stability: service; capability: `rules.player_nameplate`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `playerNameplateDistance` | `rules/client.PlayerNameplateDistance` | modify | no | `rules.player_nameplate` | - | nameplateDist:f32 (xmm6) |

### `combat.deathProgram`

Scope anchor for DeathProgram mid-function tap(s).

- Stable id: `0x00360217`
- Symbol: `combat/DeathProgram` (both, jobWorker, win64)
- Stability: service; capability: `events.death`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `deathBoundary` | `events/DeathBoundary` | modify | yes | `events.death` | health:s32 (eax), programCtx:opaquePtr (rsi), stackPtr:opaquePtr (rsp) | resumeIp:opaquePtr (rip) |

### `worldtables.previewFill`

Client shape-preview fill function (client 27063612 RVA 0x52350; docs/re/building.md section 1.7). No separate function-entry symbol exists in sigdb; matched directly inside the body at offset +29. To fold into gameFunctions.json, either add a function-entry anchor symbol for previewFill or allow standalone mid-site anchors.

- Stable id: `0x00360218`
- Symbol: `worldtables/PreviewSizeCheck` (client, clientMain, win64)
- Stability: internal; capability: `worldtables.preview_layout`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `sizeCheck` | `worldtables/PreviewSizeCheck` | observe (mutates memory) | yes | `worldtables.preview_layout` | xyCells:u32 (eax), zCells:u32 (r15d), previewObj:opaquePtr (rcx) | - |

### `worldtables.previewRotate`

Client shape-preview rotation function (client 27063612 RVA 0x59b30; docs/re/building.md section 1.7). No separate function-entry symbol exists in sigdb; matched directly inside the body at offset +23 after zeroing the stack array's allocator slot.

- Stable id: `0x00360219`
- Symbol: `worldtables/PreviewRotate` (client, clientMain, win64)
- Stability: internal; capability: `worldtables.preview_layout`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `rotateAllocator` | `worldtables/PreviewRotate` | observe (mutates memory) | yes | `worldtables.preview_layout` | cellCount:u64 (rdi), stackPtr:opaquePtr (rsp) | - |

### `content.lootContainerGenerate`

Container loot generation function (server.d/loot.json scope anchor; not entry-hooked or called)

- Stable id: `0x0036021a`
- Symbol: `content/LootContainerGenerate` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `contextBuilt` | `content/LootContextBuilt` | observe (mutates memory) | no | `-` | programContext:opaquePtr (r14), inputs:opaquePtr (r13), frameBase:opaquePtr (rbp), stackPtr:opaquePtr (rsp) | - |

### `content.itemTooltip`

Client item tooltip builder (unnamed in sigdb; client 26430625 0xb21000, 27063612 0xb272d0)

- Stable id: `0x0036021b`
- Symbol: `content/ItemShownTooltip` (client, clientMain, win64)
- Stability: internal; capability: `content.shown_self_tooltip`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `shownTool` | `content/ItemShownTooltip` | modify | no | `content.shown_self_tooltip` | toolItemInfo:opaquePtr (rsi), itemInfo:opaquePtr (r14) | toolItemInfo:opaquePtr (rsi) |

### `content.itemPresentation`

Client item presentation constructor tools/MaterialPreview (unnamed in sigdb; client 26430625 0xb1a230, 27063612 0xb20600)

- Stable id: `0x0036021c`
- Symbol: `content/ItemShownPresentation` (client, clientMain, win64)
- Stability: internal; capability: `content.shown_self_presentation`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `shownTool` | `content/ItemShownPresentation` | modify | no | `content.shown_self_presentation` | toolItemInfo:opaquePtr (rdi), itemInfo:opaquePtr (rsi) | toolItemInfo:opaquePtr (rdi) |

### `limits.altarUiFill`

Client base-menu per-altar UI list fill loop (unnamed in sigdb; matched directly at limits/AltarUiFill)

- Stable id: `0x0036021d`
- Symbol: `limits/AltarUiFill` (client, clientMain, win64)
- Stability: internal; capability: `limits.altar_ui_layout`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `fillGuard` | `limits/AltarUiFill` | modify | yes | `limits.altar_ui_layout` | index:u64 (r15), count:u64 (rax), altarList:opaquePtr (r13) | index:u64 (r15) |

### `net.sessionReceiveLoop`

Dedicated-server session thread receive step (server.d/net.json scope anchor; not entry-hooked or called)

- Stable id: `0x0036021e`
- Symbol: `net/SessionReceiveLoop` (server, any, win64)
- Stability: internal; capability: `net.receive_budget`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `entry` | `net/SessionReceiveEntry` | observe | yes | `net.receive_budget` | - | - |
| `next` | `net/SessionReceiveNext` | modify | yes | `net.receive_budget` | - | nextIp:opaquePtr (rip) |

### `camera.renderFovSelected`

Client renderer camera selection and visual frame commit (client.d/camera.json, client.d/sites-camera-client.json)

- Stable id: `0x0036021f`
- Symbol: `camera/RenderFovSelected` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `fovSelected` | `camera/RenderFovSelected` | modify | no | `-` | renderer:opaquePtr (r13), fov:f32 (xmm6) | fov:f32 (xmm6) |

### `camera.visualFrameReady`

Client renderer camera selection and visual frame commit (client.d/camera.json, client.d/sites-camera-client.json)

- Stable id: `0x00360220`
- Symbol: `camera/VisualFrameReady` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `frameReady` | `camera/VisualFrameReady` | observe | no | `-` | renderer:opaquePtr (rsi) | - |

### `markers.mapIconDraw`

Draws one icon of the world map from its map list entry and the caller's draw item (position, size, flags). The draw reads the size from the item once and derives the whole icon from it. kiln.markers changes that size for the player's own pins (the entry's own-pin byte) and puts it back after the call.

- Stable id: `0x003602a2`
- Symbol: `markers/MapIconDraw` (client, clientMain, win64)
- Stability: internal; capability: `markers.map_pin_size`
- Parameters: canvas: opaquePtr (rcx), entry: constOpaquePtr (rdx), item: opaquePtr (r8)
- Returns: `void`

### `markers.replicateHiddenTest`

replicate_map_markers_for_ui (client map marker replication job, client.d/map-native.json)

- Stable id: `0x00360221`
- Symbol: `markers/ReplicateHiddenTest` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `hiddenTest` | `markers/ReplicateHiddenTest` | modify | no | `-` | - | nextIp:opaquePtr (rip) |

### `markers.mapDeleteRead`

Map screen input handler Remove action (client 26430625 0xc2fb40, client.d/markers-map-delete.json)

- Stable id: `0x00360222`
- Symbol: `markers/MapDeleteRead` (client, clientMain, win64)
- Stability: internal; capability: `markers.map_delete`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `deleteRead` | `markers/MapDeleteRead` | modify | no | `markers.map_delete` | mapEntry:constOpaquePtr (r14) | customHandle:u64 (rbx), nextIp:opaquePtr (rip) |

### `pacing.loopWait`

Main loop, client message wait, server loop wait, and task worker pool setup (server.d/pacing.json, client.d/pacing.json)

- Stable id: `0x00360223`
- Symbol: `pacing/LoopWait` (both, any, win64)
- Stability: internal; capability: `pacing.loop_wait`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `loopWait` | `pacing/LoopWait` | observe | no | `pacing.loop_wait` | timeoutMs:u64 (r9), frameBudget:u64 (rbx) | - |

### `pacing.messageWait`

Main loop, client message wait, server loop wait, and task worker pool setup (server.d/pacing.json, client.d/pacing.json)

- Stable id: `0x00360224`
- Symbol: `pacing/MessageWait` (client, clientMain, win64)
- Stability: internal; capability: `pacing.message_wait`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `messageWait` | `pacing/MessageWait` | observe | no | `pacing.message_wait` | timeoutMs:u64 (r8), frameBudget:u64 (rbx) | - |

### `pacing.serverWait`

Main loop, client message wait, server loop wait, and task worker pool setup (server.d/pacing.json, client.d/pacing.json)

- Stable id: `0x00360225`
- Symbol: `pacing/ServerWait` (both, serverTick, win64)
- Stability: internal; capability: `pacing.server_wait`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `serverWait` | `pacing/ServerWait` | modify | no | `pacing.server_wait` | waitNs:u64 (r9) | waitNs:u64 (r9) |

### `pacing.defaultWorkers`

Main loop, client message wait, server loop wait, and task worker pool setup (server.d/pacing.json, client.d/pacing.json)

- Stable id: `0x00360226`
- Symbol: `pacing/DefaultWorkers` (both, any, win64)
- Stability: internal; capability: `pacing.task_workers`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `defaultWorkers` | `pacing/DefaultWorkers` | modify | no | `pacing.task_workers` | workerLimit:u64 (rax) | workerLimit:u64 (rax) |

### `pacing.backgroundWorkers`

Main loop, client message wait, server loop wait, and task worker pool setup (server.d/pacing.json, client.d/pacing.json)

- Stable id: `0x00360227`
- Symbol: `pacing/BackgroundWorkers` (both, any, win64)
- Stability: internal; capability: `pacing.task_workers`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `backgroundWorkers` | `pacing/BackgroundWorkers` | modify | no | `pacing.task_workers` | workerLimit:u64 (rax) | workerLimit:u64 (rax) |

### `players.jumpTypeChooser`

Player jump type selection function (server.d/player-jump.json, server.d/sites-players.json)

- Stable id: `0x00360228`
- Symbol: `players/JumpTypeChooser` (both, jobWorker, win64)
- Stability: internal; capability: `players.jump_type`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `jumpTypeChosen` | `players/JumpTypeChosen` | observe (mutates memory) | no | `players.jump_type` | jumpResult:opaquePtr (rbx), choiceCtx:constOpaquePtr (rdi) | - |

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `players.jumpTypeChooser#tryStep` | Jump Type Chooser: Try Jump Step | `players.jumpStep` | both | `players/JumpTypeChooser.TryStepCall` | Tries one kind of jump. |

### `quests.knowledgeInputPush`

handle_knowledge_trigger_input (server.d/quests.json, server.d/sites-quests.json)

- Stable id: `0x00360229`
- Symbol: `quests/KnowledgeInputPush` (both, jobWorker, win64)
- Stability: internal; capability: `quests.client_input`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `inputPush` | `quests/KnowledgeInputPush` | observe (mutates memory) | no | `quests.client_input` | knowledgeOp:opaquePtr (rdx) | - |

### `quests.dialogLineFound`

unlock_knowledge_from_dialog_option_input (server.d/quests.json, server.d/sites-quests.json; scoped after quests/FindDialogLine)

- Stable id: `0x0036022a`
- Symbol: `quests/DialogLineFound` (both, jobWorker, win64)
- Stability: internal; capability: `quests.dialogue`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `lineFound` | `quests/DialogLineFound` | modify | no | `quests.dialogue` | dialogOption:opaquePtr (rax), selectAction:constOpaquePtr (rsi), programCtx:opaquePtr (r14) | dialogOption:opaquePtr (rax) |

### `quests.assignNpc`

Server assignment program for the Summoning Staff. Each AssignNpc event has its own decision before either bed endpoint changes.

- Stable id: `0x0036025e`
- Symbol: `survivors/AssignNpcProgram` (both, jobWorker, win64)
- Stability: internal; capability: `survivors.staff`
- Parameters: programCtx: opaquePtr (rcx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `staffBed` | `survivors/StaffBed` | modify | yes | `survivors.staff` | programCtx:opaquePtr (r13), bed:entityId (rdi), npcId:u32 (rax) | npcId:u32 (rax) |

### `quests.npcDirectoryListGrow`

Changes the capacity of one of the journal's lists of NPCs (a list of NPC resource pointers with room for 64 inline: one tab of the NPC Directory, and the document browser's list); a release is capacity 0. Kiln gives a list that has to grow and has no allocator its own just before this runs (native/services/quests/directory_room.cpp), so the game grows the list itself.

- Stable id: `0x003604af`
- Symbol: `quests/NpcDirectoryListGrow` (client, clientMain, win64)
- Stability: internal; capability: `quests.npc_directory_room`
- Parameters: list: opaquePtr (rcx), newCapacity: u64 (rdx), canFail: u8 (r8b)
- Returns: `u8`

### `quests.npcSummonListGrow`

Changes the capacity of one of the summoning menu's lists of villagers (a list of 72-byte entries with room for 16 inline); a release is capacity 0. Kiln gives a list that has to grow and has no allocator its own just before this runs (native/services/quests/summon_room.cpp), so the game grows the list itself.

- Stable id: `0x0036025d`
- Symbol: `quests/NpcSummonListGrow` (client, clientMain, win64)
- Stability: internal; capability: `quests.npc_summon_room`
- Parameters: list: opaquePtr (rcx), newCapacity: u64 (rdx), canFail: u8 (r8b)
- Returns: `u8`

### `tools.brushQueryFrame`

Client terrain brush picker frame around call to tools/BrushQuery (client.d/tools-presentation.json, client.d/sites-tools-client.json)

- Stable id: `0x0036022b`
- Symbol: `tools/BrushQueryFrame` (client, clientMain, win64)
- Stability: internal; capability: `tools.brush_families`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `queryFrame` | `tools/BrushQueryFrame` | modify | yes | `tools.brush_families` | stackPtr:opaquePtr (rsp), frameBase:opaquePtr (rbp), arg1:opaquePtr (rcx), arg2:opaquePtr (rdx), arg3:opaquePtr (r8), arg4:opaquePtr (r9) | nextIp:opaquePtr (rip) |

### `visuals.dynamicRenderModel`

Draws each dynamic model from the client world's current program slice. Kiln can hide a single independent attachment or draw a creature with another model here without editing components.

- Stable id: `0x00360262`
- Symbol: `visuals/DynamicRenderModel` (client, clientMain, win64)
- Stability: internal; capability: `visuals.attachment_draw`
- Parameters: context: opaquePtr (rcx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `attachmentHide` | `visuals/AttachmentHideCall` | modify | yes | `visuals.attachment_draw` | context:opaquePtr (r14), modelLo:u64 (rbx), modelHi:u64 (rdi), hide:opaquePtr (rcx) | hide:opaquePtr (rcx) |
| `creatureModel` | `visuals/CreatureModelDraw` | modify | yes | `visuals.creature_model` | context:opaquePtr (r14), modelLo:u64 (rbx), modelHi:u64 (rdi), stackPtr:opaquePtr (rsp), frameBase:opaquePtr (rbp) | modelLo:u64 (rbx), modelHi:u64 (rdi), nextIp:opaquePtr (rip) |

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `visuals.dynamicRenderModel#firstRow` | Draw Dynamic Model: First Row | `world.iterNext` | client | `visuals/DynamicRenderModel.FirstRowCall` | Asks for the first row before the loop. |
| `visuals.dynamicRenderModel#nextRow` | Draw Dynamic Model: Next Row | `world.iterNext` | client | `visuals/DynamicRenderModel.NextRowCall` | Asks for the next row at the end of the loop. |

### `visuals.acquireModel`

Takes one reference on a model in the client's model manager and starts loading it. No lock: call only from inside a client render program that holds RenderScene (the world's thread).

- Stable id: `0x00360295`
- Symbol: `visuals/AcquireModel` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: models: opaquePtr (rcx), guid: opaquePtr (rdx)
- Returns: `opaquePtr`

### `visuals.releaseModel`

Gives one model reference back; the model is freed at once when it was the last. No lock: call only from inside a client render program that holds RenderScene (the world's thread).

- Stable id: `0x0036029e`
- Symbol: `visuals/ReleaseModel` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: models: opaquePtr (rcx), model: opaquePtr (rdx)
- Returns: `void`

### `visuals.resolveSpawnEntity`

ResolveSpawnEntityRequest glider spawn visual resolution (server.d/visuals.json, server.d/sites-visuals.json)

- Stable id: `0x0036022c`
- Symbol: `visuals/ResolveSpawnEntity` (both, jobWorker, win64)
- Stability: internal; capability: `visuals.glider`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `resolveMid` | `visuals/ResolveSpawnEntityMid` | modify | yes | `visuals.glider` | iter:opaquePtr (rsi), itemInfo:opaquePtr (rax) | itemInfo:opaquePtr (rax) |

### `items.getItemVolume`

Computes the Volume impact value (OptS32) of an item (migrated from server.d/hooks.json sigs).

- Stable id: `0x0036022d`
- Symbol: `items/GetItemVolume` (both, any, win64)
- Stability: advanced; capability: `items.volume`
- Parameters: resultOut: sretPtr (rcx), item: constOpaquePtr (rdx)
- Returns: `opaquePtr`

### `weather.sampleAt`

Samples weather state (WeatherSample, four floats) at a world transform and timestamp (migrated from server.d/hooks.json sigs).

- Stable id: `0x0036022e`
- Symbol: `weather/SampleAt` (both, serverTick, win64)
- Stability: advanced; capability: `weather.sample`
- Parameters: resultOut: sretPtr (rcx), weather: constOpaquePtr (rdx), at: constPtr:keen::WorldTransform (r8), now: s64 (r9)
- Returns: `opaquePtr`

### `ui.doCachedHealthWidgets`

Per-frame client HUD pass iterating cached overhead health widgets (health bars, level badges, warning triangles, tamed frames) and calling DrawCachedHealthWidget.

- Stable id: `0x0036022f`
- Symbol: `ui/DoCachedHealthWidgets` (client, clientMain, win64)
- Stability: internal; capability: `ui.enemy_bars`
- Parameters: cache: opaquePtr (rcx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `enemyBarGate` | `ui/EnemyBarGate` | modify | no | `ui.enemy_bars` | entryBiased:constOpaquePtr (rbx), settingPtr:constOpaquePtr (rax) | settingPtr:constOpaquePtr (rax) |

### `ui.computeWidgetAlpha`

Computes the base visibility/fade alpha for a CachedHealthWidget entry.

- Stable id: `0x00360230`
- Symbol: `ui/ComputeWidgetAlpha` (client, clientMain, win64)
- Stability: internal; capability: `ui.enemy_bars`
- Parameters: entry: constOpaquePtr (rcx)
- Returns: `f32`

### `ui.drawDamageLabels`

Draws floating hit-label text lines (Crit!, Weakspot, etc.) from a 5-slot timestamp array.

- Stable id: `0x00360231`
- Symbol: `ui/DrawDamageLabels` (client, clientMain, win64)
- Stability: internal; capability: `ui.damage_numbers`
- Parameters: timestamps: constOpaquePtr (rcx), align: u16 (dx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `textCall` | `ui/DmgLabelTextCall` | observe (mutates memory) | no | `ui.damage_numbers` | slotIndex:u64 (rsi), stackPtr:opaquePtr (rsp), frameBase:opaquePtr (rbp) | - |
| `drawCall` | `ui/DmgLabelDrawCall` | observe (mutates memory) | no | `ui.damage_numbers` | slotIndex:u64 (rsi), frameBase:opaquePtr (rbp) | - |

### `ui.chestBackpackPane`

ChestBackpackPane UI builder for the left player-backpack pane in chest and factory transfer screens (no parent function entry symbol in sigdb; anchored on ui/BackpackChestCollectSlots).

- Stable id: `0x00360232`
- Symbol: `ui/BackpackChestCollectSlots` (client, clientMain, win64)
- Stability: internal; capability: `ui.backpack_scroll`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `collectSlots` | `ui/BackpackChestCollectSlots` | observe (mutates memory) | yes | `ui.backpack_scroll` | model:constOpaquePtr (rcx), stackVec:opaquePtr (rdx) | - |
| `containerCall` | `ui/BackpackChestContainerCall` | observe | yes | `ui.backpack_scroll` | frameBase:opaquePtr (rbp) | - |
| `containerReturn` | `ui/BackpackChestContainerReturn` | observe | yes | `ui.backpack_scroll` | - | - |

### `ui.gridContainerDraw`

GridContainerDraw UI helper called by ChestBackpackPane to render its backpack slot grid (no parent function entry symbol in sigdb; anchored on ui/BackpackChestGridDrawCall).

- Stable id: `0x00360233`
- Symbol: `ui/BackpackChestGridDrawCall` (client, clientMain, win64)
- Stability: internal; capability: `ui.backpack_scroll`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `gridDrawCall` | `ui/BackpackChestGridDrawCall` | observe | yes | `ui.backpack_scroll` | stackPtr:opaquePtr (rsp), groupDesc:constOpaquePtr (rdi) | - |
| `gridAfterDraw` | `ui/BackpackChestGridAfterDraw` | observe | yes | `ui.backpack_scroll` | - | - |

### `ui.backpackGridDraw`

BackpackGridDraw: draws one inventory slot grid cell by cell through ItemSlot (the Backpack tab's grid and, through GridContainerDraw, both panes of a transfer window). Scope anchor for its per-cell tap.

- Stable id: `0x00360241`
- Symbol: `ui/BackpackGridDraw` (client, clientMain, win64)
- Stability: internal; capability: `ui.backpack_chest_viewport`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `itemSlotCall` | `ui/BackpackGridItemSlotCall` | observe (mutates memory) | yes | `ui.backpack_chest_viewport` | frameBase:opaquePtr (rbp), cellIndex:u64 (r12), descriptor:opaquePtr (rdx), itemView:constOpaquePtr (r14), context:constOpaquePtr (r9) | - |

### `ui.chestRightPane`

ChestRightPane UI builder for the right-hand storage chest pane (no parent function entry symbol in sigdb; anchored on ui/ChestStorageScrollSize).

- Stable id: `0x00360234`
- Symbol: `ui/ChestStorageScrollSize` (client, clientMain, win64)
- Stability: internal; capability: `ui.backpack_scroll`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `storageScrollSize` | `ui/ChestStorageScrollSize` | observe | yes | `ui.backpack_scroll` | frameBase:opaquePtr (rbp) | - |

### `players.attrRecompute`

Re-runs u32 attribute formulas and clamps on a component (Level), for kiln.progression and the flame (quests.flame). The same game function as items.attrChangedU32, under players' own symbol. No capability: two services share it (progression gates on players.progression, the flame on quests.flame and players.progression, each at install), so a hold on one service's capability never turns the other off, as on the base.

- Stable id: `0x0036023b`
- Symbol: `players/AttrRecompute` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: component: opaquePtr (rcx), registry: opaquePtr (rdx)
- Returns: `void`

### `players.skillUiRebuild`

Rebuilds a skill-tree UI state from the unlocked nodes, for kiln.progression's skill path. The same game function as skills.uiRebuild, under players' own symbol and feature: holding or losing skills.functions leaves the skill path on, as on the base.

- Stable id: `0x0036023c`
- Symbol: `players/SkillUiRebuild` (both, any, win64)
- Stability: service; capability: `players.skills`
- Parameters: ui: opaquePtr (rcx), unlocked: opaquePtr (rdx), tree: opaquePtr (r8)
- Returns: `bool`

### `players.skillTreeConnected`

Checks that a skill-tree UI state's unlocked nodes are connected, for kiln.progression's skill path. The same game function as skills.treeConnected, under players' own symbol and feature: holding or losing skills.functions leaves the skill path on, as on the base.

- Stable id: `0x0036023d`
- Symbol: `players/SkillTreeConnected` (both, any, win64)
- Stability: service; capability: `players.skills`
- Parameters: ui: opaquePtr (rcx), tree: opaquePtr (rdx)
- Returns: `bool`

### `tools.rootIdentity`

Resolves the display identity of an item in client UI, for kiln.tools' family roots (native/services/tools/hooks/presentation.cpp). The same game function as content.itemShown, under tools' own symbol and feature: holding or losing content.shown_self leaves tools' identity on, as on the base.

- Stable id: `0x0036023e`
- Symbol: `tools/RootIdentity` (client, clientMain, win64)
- Stability: service; capability: `tools.identity`
- Parameters: out: sretPtr (rcx), item: constOpaquePtr (rdx)
- Returns: `opaquePtr`

### `preview.appearancePrefix`

Writes the 24 appearance records (one per resolved equipment slot) the stock character preview draws from, for kiln.visuals' preview colours and kiln.preview's owned subject copy. The equipment screen's producer (preview.localProducer, render) calls it right after visuals.resolveEquipmentVisuals with the same slot array; four other callers fill their own previews' buffers, so it is not tied to one thread.

- Stable id: `0x0036023f`
- Symbol: `preview/AppearancePrefix` (client, any, win64)
- Stability: service; capability: `visuals.colors_preview`
- Parameters: out: opaquePtr (rcx), outMask: opaquePtr (rdx), characterSetup: constOpaquePtr (r8), selections: constOpaquePtr (r9), itemRegistry: opaquePtr (stack0), presetRegistry: opaquePtr (stack1)
- Returns: `bool`

### `ui.resourceBar`

The game's resource bar widget: draws one bar (the player's health, mana, stamina and focus bars among others) with a bar style from the UI bundle and returns its laid-out root rectangle (x, y, width, height in canvas units) through the out pointer. kiln.ui.playerbars reads the rectangle of the player's four bars and applies per-bar tick spacing (native/core/src/services/ui_native_playerbars.cpp).

- Stable id: `0x00360244`
- Symbol: `ui/ResourceBar` (client, clientMain, win64)
- Stability: internal; capability: `ui.player_bars`
- Parameters: outRect: opaquePtr (rcx), bar: opaquePtr (rdx), style: constOpaquePtr (r8)
- Returns: `opaquePtr`

### `ui.hudStatus`

Scope anchor for the HUD status pass (the player's health, mana and stamina bars and the dark panel behind them) mid-function tap(s). kiln.ui.playerbars tints the panel (native/core/src/services/ui_native_playerbars.cpp).

- Stable id: `0x00360260`
- Symbol: `ui/HudStatus` (client, clientMain, win64)
- Stability: internal; capability: `ui.player_bar_panel`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `panelTint` | `ui/VitalPanelCall` | modify | no | `ui.player_bar_panel` | stackPtr:opaquePtr (rsp), unused:u64 (r8), tint:u64 (r9) | tint:u64 (r9) |

### `ui.hudEventPost`

Queues a HUD event (a type byte and a parameter byte) that the HUD's passes consume in the next UI frame. kiln.ui.playerbars posts the focus-full event so the HUD plays its own focus-full sound.

- Stable id: `0x00360245`
- Symbol: `ui/HudEventPost` (client, clientMain, win64)
- Stability: internal; capability: `ui.focus_full_cue`
- Parameters: type: u8 (cl), param: u8 (dl)
- Returns: `opaquePtr`

### `abilities.specialAbilityUpdate`

The game's per-step focus (special ability) update: adds the step's focus gains and, when the value crosses its max, sends the game's own 'special ability full' notification (the weapon glow and its sound). Runs in the server world (dedicated server or host) and in a game client's prediction storage. Scope anchor for its chargeCheck tap (native/services/players/special_full.cpp).

- Stable id: `0x00360246`
- Symbol: `abilities/SpecialAbilityUpdate` (both, jobWorker, win64)
- Stability: service; capability: `abilities.special_full`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `chargeCheck` | `abilities/SpecialAbilityChargeCheck` | modify | yes | `abilities.special_full` | value:u64 (rdi), programContext:constOpaquePtr (r12), frame:constOpaquePtr (rsp) | value:u64 (rdi) |

### `build.voxelSaveRecord`

Writes the terrain blob of one save region. Kiln checks the completed v6 blob against baked terrain for enlarged altars (native/services/build/voxel_save.cpp).

- Stable id: `0x0036024f`
- Symbol: `build/VoxelSaveRecord` (both, any, win64)
- Stability: internal; capability: `build.voxel_save`
- Parameters: blob: opaquePtr (rcx), store: opaquePtr (rdx), box: constOpaquePtr (r8), materials: constOpaquePtr (r9)
- Returns: `u8`

### `queries.colliderVolume`

Checks a box against registered colliders and reports whether all contacts fit in the caller-owned buffer.

- Stable id: `0x00360250`
- Symbol: `queries/ColliderVolume` (both, serverTick, win64)
- Stability: internal; capability: `queries.collider_volume`
- Parameters: contacts: opaquePtr (rcx), system: opaquePtr (rdx), maskA: u32 (r8d), maskB: u32 (r9d), shapeType: u32 (stack0), shape: constOpaquePtr (stack1), poses: constOpaquePtr (stack2), flags: u8 (stack3)
- Returns: `bool`

### `world.entityRetire`

Ends the current incarnation before the engine dismantles the entity record.

- Stable id: `0x00360251`
- Symbol: `world/EntityRetire` (both, any, win64)
- Stability: internal; capability: `world.entity_incarnation`
- Parameters: storage: opaquePtr (rcx), record: constOpaquePtr (rdx), reason: u8 (r8b)
- Returns: `u64`

### `world.entityMapEmplace`

Brackets insertion in the entity map. The lifetime ledger invalidates the previous incarnation before insertion and records the returned entry on completion.

- Stable id: `0x00360252`
- Symbol: `world/EntityMapEmplace` (both, any, win64)
- Stability: internal; capability: `world.entity_incarnation`
- Parameters: map: opaquePtr (rcx), out: opaquePtr (rdx), key: constOpaquePtr (r8)
- Returns: `opaquePtr`

### `creatureFlight.flyingStep`

Moves one flying creature for one step of the game. row points to the creature's row of components. Creatures with an input and creatures without one store their velocity in different places; the two taps sit there. Watch out: it runs on job threads, several at the same time, for every flying creature in every step. Kiln's own way: CreatureControl.

- Stable id: `0x00360253`
- Symbol: `creature-flight/FlyingStep` (both, jobWorker, win64)
- Stability: internal; capability: `creature_flight.velocity_stores`
- Parameters: row: opaquePtr (rcx), argument: opaquePtr (rdx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `activeVelocityStore` | `creature-flight/ActiveVelocityStore` | modify | yes | `creature_flight.velocity_stores` | iterator:constOpaquePtr (rsi), destination:constOpaquePtr (rax), velocityXY:xmm128 (xmm6), velocityZ:u64 (rbx) | velocityXY:xmm128 (xmm6), velocityZ:u64 (rbx) |
| `neutralVelocityStore` | `creature-flight/NeutralVelocityStore` | modify | yes | `creature_flight.velocity_stores` | iterator:constOpaquePtr (rsi), destination:constOpaquePtr (rax), velocityXY:xmm128 (xmm6), velocityZ:u64 (rbx) | velocityXY:xmm128 (xmm6), velocityZ:u64 (rbx) |

### `build.voxelStoreCreate`

Allocates and initializes a Solid or Fog VoxelStore and its embedded Terraforming TLSF allocator (native/services/build/voxel_store_dynamic.cpp).

- Stable id: `0x00360267`
- Symbol: `build/VoxelStoreCreate` (both, any, win64)
- Stability: internal; capability: `build.voxel_store_dynamic`
- Parameters: params: constOpaquePtr (rcx)
- Returns: `opaquePtr`

### `build.tlsfAllocatorDestroy`

Destroys a TlsfAllocator, tearing down its fixed heap and returning the primary pool to its parent allocator (native/services/build/voxel_store_dynamic.cpp).

- Stable id: `0x00360268`
- Symbol: `build/TlsfAllocatorDestroy` (both, any, win64)
- Stability: internal; capability: `build.voxel_store_dynamic`
- Parameters: self: opaquePtr (rcx), outSlice: opaquePtr (rdx)
- Returns: `opaquePtr`

### `build.voxelUsedBudget`

Returns the Voxels % HUD occupancy ratio for a VoxelWorld (native/services/build/voxel_store_dynamic.cpp).

- Stable id: `0x00360269`
- Symbol: `build/VoxelUsedBudget` (both, any, win64)
- Stability: internal; capability: `build.voxel_store_dynamic`
- Parameters: voxelWorld: opaquePtr (rcx)
- Returns: `f32`

### `build.tlsfAddPool`

Attaches a newly VirtualAlloc'd memory slab to a TLSF 3.1 control structure (native/services/build/voxel_store_dynamic.cpp).

- Stable id: `0x0036026a`
- Symbol: `build/TlsfAddPool` (both, any, win64)
- Stability: internal; capability: `build.voxel_store_dynamic`
- Parameters: control: opaquePtr (rcx), mem: opaquePtr (rdx), bytes: u64 (r8)
- Returns: `opaquePtr`

### `build.tlsfFree`

Frees a TLSF 3.1 allocation from any pool attached to the control structure (native/services/build/voxel_store_dynamic.cpp).

- Stable id: `0x0036026b`
- Symbol: `build/TlsfFree` (both, any, win64)
- Stability: internal; capability: `build.voxel_store_dynamic`
- Parameters: control: opaquePtr (rcx), ptr: opaquePtr (rdx)
- Returns: `void`

### `build.allocatorGetStats`

Copies the 88-byte AllocatorStats snapshot out of an Allocator instance (native/services/build/voxel_store_dynamic.cpp).

- Stable id: `0x0036026c`
- Symbol: `build/AllocatorGetStats` (both, any, win64)
- Stability: internal; capability: `build.voxel_store_dynamic`
- Parameters: alloc: opaquePtr (rcx), outStats: opaquePtr (rdx)
- Returns: `void`

### `build.fogJobPush`

Queues one Shroud-removal job (a box and the fog voxel ids it clears) on a VoxelWorld's 16-slot job queue; the game drops the job when the queue is full (native/services/build/fog_jobs.cpp).

- Stable id: `0x0036026d`
- Symbol: `build/FogJobPush` (both, any, win64)
- Stability: internal; capability: `build.fog_job_overflow`
- Parameters: voxelWorld: opaquePtr (rcx), boxMin: constOpaquePtr (rdx), boxSize: constOpaquePtr (r8), idMask: constOpaquePtr (r9)
- Returns: `void`

### `build.voxelWorldUpdate`

Runs a VoxelWorld's per-step update, which drains its Shroud-removal job queue for 10 ms (native/services/build/fog_jobs.cpp).

- Stable id: `0x0036026e`
- Symbol: `build/VoxelWorldUpdate` (both, any, win64)
- Stability: internal; capability: `build.fog_job_overflow`
- Parameters: voxelWorld: opaquePtr (rcx)
- Returns: `void`

### `build.voxelWorldDestroy`

Tears a VoxelWorld down and frees it, emptying its job queue first (native/services/build/fog_jobs.cpp).

- Stable id: `0x0036026f`
- Symbol: `build/VoxelWorldDestroy` (both, any, win64)
- Stability: internal; capability: `build.fog_job_overflow`
- Parameters: voxelWorld: opaquePtr (rcx)
- Returns: `void`

### `build.waterHeapCreate`

Makes the server's water simulation handle, its WaterData_Server TLSF heap and the simulation in it (native/services/build/water_store_dynamic.cpp).

- Stable id: `0x00360270`
- Symbol: `build/WaterHeapCreate` (both, any, win64)
- Stability: internal; capability: `build.water_store_dynamic`
- Parameters: parent: opaquePtr (rcx), params: constOpaquePtr (rdx)
- Returns: `opaquePtr`

### `build.waterUsedBudget`

Returns the World Capacity Water fraction the server sends its players (native/services/build/water_store_dynamic.cpp).

- Stable id: `0x00360271`
- Symbol: `build/WaterUsedBudget` (both, any, win64)
- Stability: internal; capability: `build.water_store_dynamic`
- Parameters: simulation: opaquePtr (rcx)
- Returns: `f32`

### `build.waterDisplayCreate`

Makes a player's water display object and its WaterData_Client TLSF heap when the game connects to a world, hosting or not (native/services/build/water_store_dynamic.cpp).

- Stable id: `0x00360272`
- Symbol: `build/WaterDisplayCreate` (client, any, win64)
- Stability: internal; capability: `build.water_display_dynamic`
- Parameters: parent: opaquePtr (rcx)
- Returns: `opaquePtr`

### `build.animatedBodiesCreate`

Makes the store of the bodies a world animates (players, creatures, villagers) in that world's own TLSF heap: once for the server's world, once each for a player's display and prediction (native/services/build/body_store.cpp).

- Stable id: `0x0036052b`
- Symbol: `build/AnimatedBodiesCreate` (both, any, win64)
- Stability: internal; capability: `build.body_store_dynamic`
- Parameters: params: opaquePtr (rcx)
- Returns: `opaquePtr`

### `visuals.bodyEquipmentWorker`

The world's per-character render worker: looks up the character's skin, eyebrow and eye colours and its hair and beard gradient and binds them to the body's model instances (native/services/visuals, character looks).

- Stable id: `0x00360275`
- Symbol: `body/EquipmentWorker` (client, jobWorker, win64)
- Stability: internal; capability: `visuals.body_colors`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `bodyColors` | `looks/BodyColorsTap` | observe (mutates memory) | yes | `visuals.body_colors` | block:opaquePtr (r15), frame:opaquePtr (rbp), stack:opaquePtr (rsp) | - |
| `hairGradient` | `looks/HairGradientTap` | modify | yes | `visuals.hair_colors` | block:opaquePtr (r15), stack:opaquePtr (rsp), texture:u32 (eax) | texture:u32 (eax) |

### `visuals.gradientLookup`

Looks up the gradient texture of a hair or beard colour preset in the client's ColorGradientRegistry (0 when the colour has none).

- Stable id: `0x00360276`
- Symbol: `body/GradientLookup` (client, any, win64)
- Stability: internal; capability: `visuals.hair_colors`
- Parameters: registry: constOpaquePtr (rcx), colorId: u32 (edx)
- Returns: `u32`

### `ui.customizationPage`

Shared UI page for both the character creator (mode 1) and the ingame barber (mode 0) (native/services/characters/character_editor.cpp).

- Stable id: `0x00360277`
- Symbol: `ui/CustomizationPage` (client, clientMain, win64)
- Stability: internal; capability: `ui.character_editor.native`
- Parameters: resultOut: opaquePtr (rcx), viewOut: opaquePtr (rdx), draft: opaquePtr (r8), hints: opaquePtr (r9), nameSpan: constOpaquePtr (stack0), mode: u8 (stack1), reset: u8 (stack2)
- Returns: `opaquePtr`

### `ui.buildCustomizationTabs`

Populates the 10 vanilla customization tabs in CustomizationPage's inline SmallDynamicArray<TabEntry, 16>; after-hook appends Kiln mod tabs into free inline slots 10..15.

- Stable id: `0x00360278`
- Symbol: `ui/BuildCustomizationTabs` (client, clientMain, win64)
- Stability: internal; capability: `ui.character_editor.native`
- Parameters: tabs: opaquePtr (rcx), mode: u8 (edx)
- Returns: `void`

### `ui.customizationTabBar`

Draws the customization icon tab bar; override appends Kiln mod tabs into a Kiln-owned TabBarList copy without overflowing the game's 10-entry stack array.

- Stable id: `0x00360279`
- Symbol: `ui/CustomizationTabBar` (client, clientMain, win64)
- Stability: internal; capability: `ui.character_editor.native`
- Parameters: state: opaquePtr (rcx), entries: constOpaquePtr (rdx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `iconDraw` | `ui/CustomizationTabBarIconTap` | observe (mutates memory) | yes | `ui.character_editor.native` | imageIdPtr:opaquePtr (rax), frame:opaquePtr (rbp), stack:opaquePtr (rsp) | - |

### `ui.customizationOptionGrid`

Draws the active customization tab's option grid; passes vanilla tabs (type < 10) straight through and renders Kiln mod tabs (type >= 10) with native UI primitives.

- Stable id: `0x0036027a`
- Symbol: `ui/CustomizationOptionGrid` (client, clientMain, win64)
- Stability: internal; capability: `ui.character_editor.native`
- Parameters: state: opaquePtr (rcx), tab: constOpaquePtr (rdx)
- Returns: `bool`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `tilePicture` | `ui/CustomizationTilePictureTap` | observe (mutates memory) | yes | `ui.character_editor.presets` | imageIdPtr:opaquePtr (rax), option:u64 (rdi), tabType:u8 (r13b), stack:opaquePtr (rsp) | - |
| `tileEnd` | `ui/CustomizationTileEndTap` | observe | yes | `ui.character_editor.presets` | option:u64 (rdi), tabType:u8 (r13b) | - |

### `ui.barberPage`

Ingame customization (barber) menu page; tracks open/close lifecycle and applied vs cancelled state.

- Stable id: `0x0036027b`
- Symbol: `ui/BarberPage` (client, clientMain, win64)
- Stability: internal; capability: `ui.character_editor.native`
- Parameters: arg1: opaquePtr (rcx), arg2: opaquePtr (rdx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `changed` | `ui/BarberChangedTap` | modify | yes | `ui.character_editor.presets` | changed:u8 (r15b) | changed:u8 (r15b) |

### `ui.pushCustomizationUpdate`

Queues UI command 0x43 with the customization draft (writes save slot in creator; submits ChangeCustomizationEvent on barber apply).

- Stable id: `0x0036027c`
- Symbol: `ui/PushCustomizationUpdate` (client, clientMain, win64)
- Stability: internal; capability: `ui.character_editor.native`
- Parameters: uiApp: opaquePtr (rcx), draft: constOpaquePtr (rdx), hasSetup: u8 (r8b)
- Returns: `void`

### `save.beginNewCharacter`

Creates a new character slot in state 3 with a fresh CharacterId GUID when the character creator opens.

- Stable id: `0x0036027d`
- Symbol: `save/BeginNewCharacter` (client, any, win64)
- Stability: internal; capability: `ui.character_editor.native`
- Parameters: resultOut: sretPtr (rcx), saveSystem: opaquePtr (rdx), nameSpan: constOpaquePtr (r8), slot: u16 (r9w)
- Returns: `opaquePtr`

### `save.finishNewCharacter`

Commits a newly created character slot (state 3 -> 4) with its chosen name.

- Stable id: `0x0036027e`
- Symbol: `save/FinishNewCharacter` (client, any, win64)
- Stability: internal; capability: `ui.character_editor.native`
- Parameters: saveSystem: opaquePtr (rcx), nameSpan: constOpaquePtr (rdx)
- Returns: `void`

### `save.cancelNewCharacter`

Cancels/deletes a character slot; when the slot is in creation state (3), clears the record and signals creator cancellation.

- Stable id: `0x0036027f`
- Symbol: `save/CancelNewCharacter` (client, any, win64)
- Stability: internal; capability: `ui.character_editor.native`
- Parameters: resultOut: sretPtr (rcx), saveSystem: opaquePtr (rdx), slot: u16 (r8w)
- Returns: `opaquePtr`

### `save.resolveCharacterSlot`

Resolves a character slot index to its CharacterRecord pointer in SaveSystem.

- Stable id: `0x00360280`
- Symbol: `save/ResolveCharacterSlot` (client, any, win64)
- Stability: internal; capability: `ui.character_editor.native`
- Parameters: saveSystem: opaquePtr (rcx), slot: u16 (dx)
- Returns: `opaquePtr`

### `characters.applyPresetToSetup`

Fills a CharacterSetup from a CharacterPresetRegistry entry by preset id.

- Stable id: `0x00360281`
- Symbol: `characters/ApplyPresetToSetup` (client, any, win64)
- Stability: internal; capability: `ui.character_editor.preview`
- Parameters: outSetup: opaquePtr (rcx), presetId: u32 (edx), presetRegistry: constOpaquePtr (r8)
- Returns: `bool`

### `characters.presetVisuals`

Fills 24 VisualEquippedItems slot records for a character preset from CharacterPresetRegistry.

- Stable id: `0x00360282`
- Symbol: `characters/PresetVisuals` (client, any, win64)
- Stability: internal; capability: `ui.character_editor.preview`
- Parameters: outSlots: opaquePtr (rcx), presetId: u32 (edx), presetRegistry: constOpaquePtr (r8)
- Returns: `void`

### `ui.gridLayout`

Opens a native UI multi-column grid layout frame.

- Stable id: `0x00360283`
- Symbol: `ui/GridLayout` (client, clientMain, win64)
- Stability: internal; capability: `ui.character_editor.native`
- Parameters: frame: opaquePtr (rcx), columns: u32 (edx), spacing: u64 (r8)
- Returns: `opaquePtr`

### `ui.fillRect`

Fills a native UI frame's laid-out rectangle with a solid tint colour ({u32 abgr, f32 intensity}).

- Stable id: `0x00360284`
- Symbol: `ui/FillRect` (client, clientMain, win64)
- Stability: internal; capability: `ui.character_editor.native`
- Parameters: frame: opaquePtr (rcx), color: constOpaquePtr (rdx)
- Returns: `void`

### `ui.drawImage`

Draws a registered native UI image id inside a UI frame with a tint colour ({u32 abgr, f32 intensity}).

- Stable id: `0x00360285`
- Symbol: `ui/DrawImage` (client, clientMain, win64)
- Stability: internal; capability: `ui.character_editor.native`
- Parameters: frame: opaquePtr (rcx), imageId: constOpaquePtr (rdx), color: constOpaquePtr (r8)
- Returns: `void`

### `ui.clickTest`

Hit-tests a native UI frame for clicks and returns its state word (byte 0 == 1 on click).

- Stable id: `0x00360286`
- Symbol: `ui/ClickTest` (client, clientMain, win64)
- Stability: internal; capability: `ui.character_editor.native`
- Parameters: frame: opaquePtr (rcx), outState: opaquePtr (rdx), arg3: u8 (r8b), arg4: u8 (r9b)
- Returns: `opaquePtr`

### `visuals.bodyShapeBuilder`

Updates or rebuilds a ColliderRecord's Jolt shapes from a 32-byte pose (pos float3, uniform scale at +0x0c, quat float4). Hooked BEFORE by kiln.visuals' body physics service on server worlds to scale colliders per entity without writing CurrentTransform.scale.

- Stable id: `0x00360287`
- Symbol: `body/ShapeBuilder` (both, jobWorker, win64)
- Stability: internal; capability: `visuals.body_colliders`
- Parameters: record: opaquePtr (rcx), pose: constOpaquePtr (rdx), hashOpt: constOpaquePtr (r8), world: opaquePtr (r9)
- Returns: `void`

### `visuals.cameraEvaluateProfile`

Evaluates one active CameraId profile into outProfile (0x50 bytes) for the local player's 3C camera before state blending and camera collision. Hooked AFTER by kiln.visuals' body physics service to scale pivot world Y, local offset XYZ, and boom distance by the local player's BodyShape.Camera factor.

- Stable id: `0x00360288`
- Symbol: `body/CameraEvaluateProfile` (client, jobWorker, win64)
- Stability: internal; capability: `visuals.body_camera`
- Parameters: cameraTable: opaquePtr (rcx), cameraState: opaquePtr (rdx), outProfile: opaquePtr (r8), evalCtx: constOpaquePtr (r9)
- Returns: `void`

### `visuals.slotAttachment`

The client's slot attachment step, once per attached entity (held items, worn back items, shields, lanterns, ammunition): takes the holder's slot matrix (already times the holder's drawn scale), multiplies it by the item's own uniform scale and splits it into the item's position, orientation and scale (speed/SlotToWorld), then adds the attachment's offset. Scope anchor for the slotWorld tap (native/services/visuals/body_attach.cpp).

- Stable id: `0x00360289`
- Symbol: `attach/SlotAttachmentCompute` (client, jobWorker, win64)
- Stability: internal; capability: `visuals.body_attach`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `slotWorld` | `attach/SlotWorldTap` | observe (mutates memory) | yes | `visuals.body_attach` | transform:opaquePtr (r14), stack:opaquePtr (rsp) | - |

### `build.waterMaintenance`

The water simulation's maintenance, once a step where this process runs a world's water: resets queued scenes and wakes sleeping water chunks that asked to flow again (native/services/build/water_wake.cpp).

- Stable id: `0x0036028b`
- Symbol: `build/WaterMaintenance` (both, any, win64)
- Stability: internal; capability: `build.water_wake_retry`
- Parameters: simulation: opaquePtr (rcx)
- Returns: `void`

### `render.allocateBindlessRange`

Takes a range of slots in the graphics device's bindless texture table, for the device's life; it locks the allocator itself. Returns the first slot in the low 32 bits and the count in the high 32 (0 when the table has no room) (native/services/ui/overlay_store.cpp).

- Stable id: `0x00360290`
- Symbol: `render/AllocateBindlessRange` (client, any, win64)
- Stability: internal; capability: `ui.model_overlay`
- Parameters: device: opaquePtr (rcx), flag: u8 (dl), count: u32 (r8d)
- Returns: `u64`

### `world.riderContact`

Scope anchor for the three mid-function taps that keep a seated rider from holding the creature back: the second id its movement step's physics queries leave out, the hits its sweep gets from the shape search, and the creature the push away from a falling player looks up.

- Stable id: `0x00360291`
- Symbol: `world/RiderContactId` (both, jobWorker, win64)
- Stability: internal; capability: `world.rider_mount_ids`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `secondEntity` | `world/RiderContactId` | modify | no | `world.rider_mount_ids` | secondEntity:u32 (rbx) | secondEntity:u32 (rbx) |
| `sweepHits` | `world/RiderContactSweep` | observe (mutates memory) | no | `world.rider_mount_sweep` | frameBase:opaquePtr (rbp) | - |
| `pushLookup` | `world/RiderContactPush` | modify | no | `world.rider_mount_push` | creature:opaquePtr (rax), frameBase:opaquePtr (rbp), found:u64 (r13), programContext:opaquePtr (r15) | creature:opaquePtr (rax) |

### `world.insideVoxelCollision`

Whether a player's head is in solid ground: one point above the player (1.5 m, 0.9 m when low) in a completely filled voxel cell. Asked in every step by player_control_not_predicted, only for a player who counts as falling; true starts the game's emergency teleport at once. kiln.world answers false for a player on a Kiln seat, and after getting off until Kiln's rescue is over (native/services/world/rider_rock_check.cpp).

- Stable id: `0x00360292`
- Symbol: `world/InsideVoxelCollision` (both, jobWorker, win64)
- Stability: internal; capability: `world.rider_rock_check`
- Parameters: programContext: opaquePtr (rcx), actor: constOpaquePtr (rdx), transform: constPtr:keen::WorldTransform (r8), voxelGrid: opaquePtr (r9)
- Returns: `bool`

### `creatureFlight.bodySweep`

Scope anchor for the mid-function tap that gives a creature on a flight its own collision body: the collider sweep of its movement step, before the shape search.

- Stable id: `0x00360293`
- Symbol: `creature-flight/BodySweep` (both, jobWorker, win64)
- Stability: internal; capability: `creature_flight.body_sweep`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `shape` | `creature-flight/BodySweep` | modify (mutates memory) | no | `creature_flight.body_sweep` | frameBase:opaquePtr (rbp), shape:opaquePtr (r15) | shape:opaquePtr (r15) |

### `npcai.sightRange`

Scope anchor for the mid-function tap in the enemies' gather by sight (native/services/npcai/npcai.cpp): how far a foe sees one candidate.

- Stable id: `0x003602a0`
- Symbol: `npcai/SightRange` (both, jobWorker, win64)
- Stability: internal; capability: `npcai.sight`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `seenFrom` | `npcai/SightRange` | modify | no | `npcai.sight` | seen:u32 (rbx), alarmed:u8 (r12b), frameBase:opaquePtr (rbp), distance:f32 (xmm2) | distance:f32 (xmm2) |

### `ui.locaText`

Looks up a localized string in the player's language by its localization key (the FNV-1a 32-bit hash of the 16-byte text ID), writes a 24-byte text view ({bytes, length, FNV-1a 64 hash}) into textOut, and returns textOut. Watch out: textOut must point to at least 24 bytes of caller-owned storage and the returned bytes pointer borrows game memory. Kiln's own way: Content.Text (player's language) or Texts.Get / Texts.GetPlain.

- Stable id: `0x003602ad`
- Symbol: `ui/LocaText` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: textOut: sretPtr (rcx), key: u32 (edx)
- Returns: `opaquePtr`

### `ui.nineSlice`

Draws a nine-slice image into a widget's rectangle (rect is four f32 values in UI coordinates, borders is four f32 unstretched border widths, image is a 16-byte UiImageReference, colour packs u32 ABGR and f32 brightness). Watch out: call only on the client main thread while a UI widget tree is open. Kiln's own way: Ui.Window and UiDraw.

- Stable id: `0x003602ae`
- Symbol: `ui/NineSlice` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: widget: opaquePtr (rcx), rect: constOpaquePtr (rdx), image: constOpaquePtr (r8), borders: constOpaquePtr (r9), colour: u64 (stack0)
- Returns: `void`

### `ui.fillWidget`

Sets a widget's normalized size to (1, 1) so it fills its parent's whole area, and returns widget. Watch out: widget must be a live UI node on the client main thread during UI construction. Kiln's own way: Ui.Window and UiDraw.

- Stable id: `0x003602af`
- Symbol: `ui/FillWidget` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: widget: opaquePtr (rcx)
- Returns: `opaquePtr`

### `ui.image`

Resolves a 16-byte UiImageReference into the u32 image ID used by ui.drawImage and ui.drawListImage, writing the result into caller-provided scratch memory and returning a pointer to that u32 ID. Watch out: scratch must remain valid while reading the returned ID; call only on the client main thread. Kiln's own way: Ui.LoadImage, Ui.ItemImage, or Ui.ItemImageAsShown.

- Stable id: `0x003602b0`
- Symbol: `ui/Image` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: uiContext: opaquePtr (rcx), scratch: opaquePtr (rdx), image: constOpaquePtr (r8)
- Returns: `opaquePtr`

### `ui.imageAspect`

Returns the aspect ratio (width divided by height, unitless) of the picture named by a 16-byte UiImageReference. Watch out: returns a fallback ratio when the image is not loaded yet; call only on the client main thread. Kiln's own way: Ui.LoadImage and Ui.ItemImage.

- Stable id: `0x003602b1`
- Symbol: `ui/ImageAspect` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: uiRoot: opaquePtr (rcx), image: constOpaquePtr (rdx)
- Returns: `f32`

### `ui.button`

Draws the game's stone dialog button into the current UI widget and returns true on the frame it is clicked. button is the caller's persistent button state record and label is a UI text view. Watch out: button state must persist across frames while shown, and calls require an open UI widget scope on the client main thread. Kiln's own way: Ui.Window and UiDraw.Button.

- Stable id: `0x003602b2`
- Symbol: `ui/Button` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: button: opaquePtr (rcx), label: constOpaquePtr (rdx)
- Returns: `bool`

### `ui.slider`

Draws the Settings screen's slider row into the current UI widget and returns true when the value changed this frame. config holds the slider layout and range, value points to the f32 value read and updated in place, and state points to the caller's persistent s32 drag state. Watch out: value and state must stay valid and persistent across frames while drawn on the client main thread. Kiln's own way: Ui.Window and UiDraw.

- Stable id: `0x003602b3`
- Symbol: `ui/Slider` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: config: opaquePtr (rcx), value: opaquePtr (rdx), state: opaquePtr (r8)
- Returns: `bool`

### `ui.fancyBox`

Draws the framed panel background used behind the game's dialogs into widget. params starts with {u32 style, f32 alpha} where alpha is 0 to 1. Watch out: call only on the client main thread with an active widget node. Kiln's own way: Ui.Window and UiDraw.BeginGamePanel.

- Stable id: `0x003602b4`
- Symbol: `ui/FancyBox` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: widget: opaquePtr (rcx), params: constOpaquePtr (rdx)
- Returns: `void`

### `ui.checkWidgetButton`

Queries mouse button interaction on widget for this frame, writes a u32 state word into stateOut, and returns stateOut. button selects the mouse button, sub selects the sub-input, and mask filters interaction flags. Watch out: not all values of the written u32 state word are decoded from game code (byte value 4 marks a click in ui.button, 5 marks interaction in ui.slider). Kiln's own way: Ui.Window and UiDraw.

- Stable id: `0x003602b5`
- Symbol: `ui/CheckWidgetButton` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: widget: opaquePtr (rcx), stateOut: opaquePtr (rdx), button: u8 (r8b), sub: u8 (r9b), mask: u8 (stack0)
- Returns: `opaquePtr`

### `ui.opacityPush`

Multiplies the opacity (0 to 1, unitless) of subsequent UI drawing on uiContext until the matching opacity pop runs. Watch out: each push needs its pop (ui.opacityPop) in the same draw, or the game's own interface after it is drawn faded. Kiln's own way: Ui.Window and UiDraw.

- Stable id: `0x003602b6`
- Symbol: `ui/OpacityPush` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: uiContext: opaquePtr (rcx), opacity: f32 (xmm1)
- Returns: `void`

### `ui.itemSlotDraw`

Draws one inventory slot. *slot holds slot data (+0x00 page entity, +0x04 slot index, +0x08 item ID, +0x10 count), style holds presentation state (+0x80 marks the controller-selected slot), and extra carries additional draw context. Watch out: runs once per visible inventory slot every frame, so keep hooks lightweight; full layouts of slot, style, and extra beyond those offsets are opaque. Kiln's own way: Ui.Inventory (Mark, MarkWhen, TintWhen, OnClick, AddPanel).

- Stable id: `0x003602b7`
- Symbol: `ui/ItemSlotDraw` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: slot: opaquePtr (rcx), style: opaquePtr (rdx), extra: opaquePtr (r8)
- Returns: `void`

### `ui.itemIcon`

Fits an item's icon as a centered square into rect (four f32 values: x, y, width, height in UI pixels), draws it into the active UI draw list with colour ({u32 ABGR, f32 brightness}), and returns 1 when itemInfo is non-null or 0 otherwise. Watch out: runs per drawn item icon (such as every recipe grid cell), so keep hooks fast; call only on the client main thread. Kiln's own way: Ui.ItemImage, Ui.ItemImageAsShown, and Ui.Inventory.TintWhen.

- Stable id: `0x003602b8`
- Symbol: `ui/ItemIcon` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: uiRoot: opaquePtr (rcx), rect: constOpaquePtr (rdx), itemInfo: constOpaquePtr (r8), colour: u64 (r9)
- Returns: `u8`

### `ui.drawListNineSlice`

Emits a nine-slice textured quad directly into a UI drawList. rect is {x, y, width, height} in screen pixels, imageId is a UI image ID, uvBorders is four f32 normalized UV border insets, borders is four f32 pixel border widths, and colour packs {u32 ABGR, f32 brightness}. Watch out: drawList must be the current frame's live draw list on the client main thread. Kiln's own way: RenderFrameEvent (e.Draw / e.PlayHud) and UiDraw.

- Stable id: `0x003602b9`
- Symbol: `ui/DrawListNineSlice` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: drawList: opaquePtr (rcx), rect: constOpaquePtr (rdx), imageId: u32 (r8d), uvBorders: constOpaquePtr (r9), borders: constOpaquePtr (stack0), colour: u64 (stack1)
- Returns: `void`

### `ui.createDynamicTexture`

Uploads raw RGBA8 pixels into the UI asset repository and returns a u32 UI image ID (0 on failure). desc is 0x40 bytes: +0x08 pixel pointer, +0x10 byte size, +0x18 24-byte key, +0x30 width in pixels, +0x34 height in pixels, +0x38 pixel format (0x25 = RGBA8). Watch out: no matching texture free function is known, so reuse keys and avoid creating textures per frame. Kiln's own way: Ui.LoadImage.

- Stable id: `0x003602ba`
- Symbol: `ui/CreateDynamicTexture` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: assetRepo: opaquePtr (rcx), desc: constOpaquePtr (rdx)
- Returns: `u32`

### `ui.resolveAssetSpec`

Looks up or loads a UI picture from the game's files using the 16-byte asset ID at the start of assetSpec and returns its u32 UI image ID, or 0 if not found. Pass loadSync = 1 to force synchronous loading. Watch out: synchronous loading on the client main thread can hitch if the asset is not cached. Kiln's own way: Ui.LoadImage and Ui.ItemImage.

- Stable id: `0x003602bb`
- Symbol: `ui/ResolveAssetSpec` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: assetRepo: opaquePtr (rcx), assetSpec: constOpaquePtr (rdx), loadSync: u8 (r8b)
- Returns: `u32`

### `ui.projectToScreen`

Projects a 3D world position (metres) through view and projection matrices into UI coordinates written to out, returning true when the point is in front of the camera. clamp is an optional screen-edge clamp descriptor (f32[4] bounds, enabled byte at +0x10). Watch out: call on the client main thread with matrices from the current frame so projections match rendered UI scale. Kiln's own way: RenderFrameEvent (e.World projection and world markers).

- Stable id: `0x003602bc`
- Symbol: `ui/ProjectToScreen` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: uiRoot: opaquePtr (rcx), out: opaquePtr (rdx), view: constOpaquePtr (r8), projection: constOpaquePtr (r9), position: constOpaquePtr (stack0), clamp: constOpaquePtr (stack1)
- Returns: `bool`

### `ui.spatialHud`

Draws world-space HUD overlays (waypoint marker, player names, quest markers) once per frame on the client main thread. state is the spatial HUD state object and arg is an opaque caller context pointer. Watch out: runs every rendered frame, and the full layout of arg is not decoded. Kiln's own way: RenderFrameEvent (e.World markers, labels, and icons).

- Stable id: `0x003602bd`
- Symbol: `ui/SpatialHud` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: state: opaquePtr (rcx), arg: opaquePtr (rdx)
- Returns: `void`

### `ui.hintRow`

Draws the player's currently bound key cap or controller button and label for a built-in input action ID into the current widget. Initialize style with ui.hintStyleInit first. Watch out: call only on the client main thread inside an open UI widget scope; style may be mutated during draw. Kiln's own way: Ui.GameHints, UiDraw.HintBar, and Offers.

- Stable id: `0x003602be`
- Symbol: `ui/HintRow` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: action: u8 (cl), style: opaquePtr (rdx)
- Returns: `void`

### `ui.hintStyleInit`

Initializes a key-hint style record for ui.hintRow or ui.bindingRow with the game's defaults (dimmed when enabled is false) and returns style. Watch out: style must point to a full caller-allocated hint style buffer before calling. Kiln's own way: Ui.GameHints and UiDraw.HintBar.

- Stable id: `0x003602bf`
- Symbol: `ui/HintStyleInit` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: style: opaquePtr (rcx), enabled: bool (dl)
- Returns: `opaquePtr`

### `ui.bindingRow`

Draws a key-cap hint row for a raw 0xc4-byte binding record (for custom keys not mapped to a built-in game action) using a style initialized by ui.hintStyleInit, returning 1 when drawn or 0 when skipped. Watch out: style is modified in place during drawing; call only inside an active UI widget scope on the client main thread. Kiln's own way: Ui.GameHints and UiDraw.HintBar.

- Stable id: `0x003602c0`
- Symbol: `ui/BindingRow` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: binding: constOpaquePtr (rcx), style: opaquePtr (rdx)
- Returns: `u8`

### `ui.dialogInit`

Initializes a game dialog description record (title, text field, and button defaults) in place and returns desc. Watch out: desc must point to a full caller-owned dialog descriptor buffer; call on the client main thread before drawing the dialog. Kiln's own way: Ui.Confirm and Ui.Window.

- Stable id: `0x003602c1`
- Symbol: `ui/DialogInit` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: desc: opaquePtr (rcx)
- Returns: `opaquePtr`

### `ui.editTextSet`

Replaces the contents of a UI text edit field's state with text, moves the cursor to the end, writes the return value into resultOut, and returns resultOut. Watch out: resultOut must point to valid caller storage; call only on the client main thread. Distinct from chat.editSetText.

- Stable id: `0x003602c2`
- Symbol: `ui/EditTextSet` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: resultOut: sretPtr (rcx), edit: opaquePtr (rdx), text: constOpaquePtr (r8)
- Returns: `opaquePtr`

### `ui.closeKeyboard`

Closes the platform's on-screen keyboard previously opened for a text field, given the UI app pointer and keyboard handle. Watch out: client-only (the server binary has no callers); call on the client main thread with a valid handle.

- Stable id: `0x003602c3`
- Symbol: `ui/CloseKeyboard` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: app: opaquePtr (rcx), handle: u32 (edx)
- Returns: `void`

### `ui.menuEntryMake`

Initializes one 0x50-byte context menu entry for a built-in action ID (enabled = 1 for active, 0 for disabled) into entryOut and returns entryOut. Watch out: entryOut must point to at least 0x50 bytes of caller storage; call on the client main thread. Kiln's own way: MapMenu, MapGameMenu, Ui.Menus, and Ui.OpenWheel.

- Stable id: `0x003602c4`
- Symbol: `ui/MenuEntryMake` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: entryOut: sretPtr (rcx), action: u8 (dl), enabled: u8 (r8b)
- Returns: `opaquePtr`

### `ui.menuButton`

Draws one context menu entry as a stone button using style and returns true on the frame it was clicked. Watch out: runs once per menu entry every frame a context menu is open, so keep hooks lightweight. Kiln's own way: MapMenu, MapGameMenu, and Ui.Menus.

- Stable id: `0x003602c5`
- Symbol: `ui/MenuButton` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: entry: opaquePtr (rcx), style: opaquePtr (rdx)
- Returns: `bool`

### `ui.menuWindow`

Draws an open context menu window and its entries once per frame on the client main thread. window points to the context menu's state object. Watch out: only runs while a context menu is open; modifying entries outside the window's expected layout can corrupt drawing. Kiln's own way: MapMenu, MapGameMenu, and Ui.Menus.

- Stable id: `0x003602c6`
- Symbol: `ui/MenuWindow` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: window: opaquePtr (rcx)
- Returns: `void`

### `ui.mapViewportUpdate`

Updates the world map's pan and zoom state in view from this frame's input, clamped to map bounds, and writes any triggered map action to actionOut. Set suppressInput = 1 to ignore input this frame. Watch out: distinct from ui/MapViewUpdate (0xdaefb0); call only on the client main thread while the map is active. Kiln's own way: Map.LimitPan, Map.CenterOn, Map.SetZoomSteps, and Map.AddLayer.

- Stable id: `0x003602c7`
- Symbol: `ui/MapViewportUpdate` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: view: opaquePtr (rcx), actionOut: opaquePtr (rdx), suppressInput: u8 (r8b)
- Returns: `void`

### `ui.mapPulse`

Draws an animated pulsing ring on the world map around position (two f32 map coordinates packed into one u64), expanding from baseSize by growSize (UI pixels). Watch out: call only on the client main thread while the map canvas draw list is active. Kiln's own way: Map.AddLayer and Markers.

- Stable id: `0x003602c8`
- Symbol: `ui/MapPulse` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: position: u64 (rcx), baseSize: f32 (xmm1), growSize: f32 (xmm2)
- Returns: `void`

### `markers.typeFilterSet`

Sets the world map's built-in visibility filter for one marker type ID (hidden = 1 hides that type, 0 shows it) in markerTypes. Watch out: client-only (sole game caller is ui/GameCommandDispatch on clientMain; the server binary has no callers). Kiln's own way: MapGameMarkers.SetRules and Markers.

- Stable id: `0x003602c9`
- Symbol: `markers/TypeFilterSet` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: markerTypes: opaquePtr (rcx), type: u32 (edx), hidden: u8 (r8b)
- Returns: `void`

### `markers.typeFilterSolo`

Leaves one marker type on in the world map's filter and hides every other type the filter lists: the right click on a type in it. markerTypes is the same object as in markers.typeFilterSet. Watch out: the hidden types are saved with the character, so a call changes what the player finds on the map next time. Kiln's own way: MapGameMarkers.SetRules for the game's markers, MapMarkerTypes for a mod's own.

- Stable id: `0x003603a2`
- Symbol: `markers/TypeFilterSolo` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: markerTypes: opaquePtr (rcx), type: u32 (edx)
- Returns: `void`

### `markers.typeFilterReset`

Shows every marker type in the world map's filter again: the right click on the only type that is on. markerTypes is the same object as in markers.typeFilterSet. Watch out: it empties the hidden types that are saved with the character. Kiln's own way: MapGameMarkers.SetRules for the game's markers, MapMarkerTypes for a mod's own.

- Stable id: `0x003603a3`
- Symbol: `markers/TypeFilterReset` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: markerTypes: opaquePtr (rcx)
- Returns: `void`

### `quests.byId`

Looks up the journal quest entry matching quest or objective ID id and returns a read-only pointer to it, or null if not found. Watch out: the returned pointer is owned by the live client UI/journal state and should only be read on the client main thread during the same frame. Kiln's own way: Quests.Of, Quests.Progress, and Quests.Find.

- Stable id: `0x003602ca`
- Symbol: `quests/ById` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: id: u32 (ecx)
- Returns: `constOpaquePtr`

### `quests.activeForMarker`

Returns a read-only pointer to the active journal quest associated with map marker ID id, or null when no active quest matches. Watch out: read the returned pointer only on the client main thread during the current frame. Kiln's own way: Quests.Of, Quests.Progress, and Quests.Find.

- Stable id: `0x003602cb`
- Symbol: `quests/ActiveForMarker` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: id: u32 (ecx)
- Returns: `constOpaquePtr`

### `ui.pregameCommand`

Processes one queued main-menu state machine command (world selection, start, join server, password entry). The command opcode is the first byte of *command. Watch out: runs only during pre-game menu transitions on the client main thread; mutating command payloads without matching the engine's variant layout can break session startup.

- Stable id: `0x003602cc`
- Symbol: `ui/PregameCommand` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: stateMachine: opaquePtr (rcx), command: opaquePtr (rdx)
- Returns: `void`

### `ui.joinServer`

Initiates joining a remote server from the server browser using uiRoot and a server browser record (serverInfo). Watch out: call only on the client main thread while the pre-game/server-browser UI state is active.

- Stable id: `0x003602cd`
- Symbol: `ui/JoinServer` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: uiRoot: opaquePtr (rcx), serverInfo: constOpaquePtr (rdx)
- Returns: `void`

### `ui.startWorld`

Starts loading the selected local or hosted world using the session starter's options record. Watch out: runs on the client main thread when starting a session; invalid edits to options can fail world startup.

- Stable id: `0x003602ce`
- Symbol: `ui/StartWorld` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: options: opaquePtr (rcx)
- Returns: `void`

### `ui.errorWindow`

Draws the modal window reporting a lost connection or other session error from error state. Watch out: runs every frame while an error dialog is visible on the client main thread.

- Stable id: `0x003602cf`
- Symbol: `ui/ErrorWindow` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: error: opaquePtr (rcx)
- Returns: `void`

### `vfx.destroyInstance`

Destroys a running visual effect instance previously created on scene with vfx.createInstance, identified by its u32 handle (handle 0 is ignored). Watch out: not internally locked; call only when the VFX scene is not concurrently stepping or rendering. Kiln's own way: Vfx.Stop and Vfx.StopAll.

- Stable id: `0x003602d0`
- Symbol: `vfx/DestroyInstance` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: scene: opaquePtr (rcx), instance: u32 (edx)
- Returns: `void`

### `vfx.setSettings`

Copies a 0x40-byte settings block (colour, size, brightness; same layout as vfx.createInstance) onto a running VFX instance on scene and marks it dirty (handle 0 is ignored). Watch out: the game binary has no direct call sites, so thread rules are inferred from sibling VFX scene functions; do not call concurrently with VFX stepping. Kiln's own way: Vfx.Set.

- Stable id: `0x003602d1`
- Symbol: `vfx/SetSettings` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: scene: opaquePtr (rcx), instance: u32 (edx), settings: constOpaquePtr (r8)
- Returns: `void`

### `render.instanceBind`

Binds render instances in handles ({u32* pointer, usize count}) on scene to skeleton group handle group (stored at instance +0x130) so they follow its animated pose. Watch out: not internally locked; call only when the scene is not concurrently staging or rendering, with a live skeleton group handle. Kiln's own way: CreatureAttachments and Visuals.

- Stable id: `0x003602d4`
- Symbol: `body/InstanceBindPose` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: scene: opaquePtr (rcx), handles: constOpaquePtr (rdx), group: u32 (r8d)
- Returns: `void`

### `render.instanceTransform`

Updates transforms for render instances on scene. handles ({u32* pointer, usize count}) and transforms ({transform* pointer, usize count}, 0x38 bytes each: s64[3] 32.32 metres, f32[4] quaternion, f32[3] scale) must have matching counts; pass teleport = true to suppress motion blur from the old position. Watch out: not internally locked; call at a render scene sync point. Kiln's own way: Ui.World.Outline and Visuals.

- Stable id: `0x003602d5`
- Symbol: `render/InstanceTransform` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: scene: opaquePtr (rcx), handles: constOpaquePtr (rdx), transforms: constOpaquePtr (r8), teleport: bool (r9b)
- Returns: `void`

### `render.instanceStage`

Packs all dirty render instance records on scene for GPU submission once per frame on the render thread. Watch out: runs every rendered frame on the render thread; a before-hook is the safe sync point to create, move, or delete custom render instances before they are staged (create and delete at the functions' addresses, see render.createInstance), so keep work minimal. Kiln's own way: RenderFrameEvent and Ui.World.Outline.

- Stable id: `0x003602d6`
- Symbol: `render/InstanceStage` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scene: opaquePtr (rcx)
- Returns: `void`

### `render.sdfDelete`

Removes a model's signed distance field instance (u32 handle, 0 is ignored) from sdfScene so lighting and shadows stop tracing it. Watch out: not internally locked; call only when the render/SDF scene is not concurrently updating or tracing.

- Stable id: `0x003602d7`
- Symbol: `render/SdfDelete` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: sdfScene: opaquePtr (rcx), handle: u32 (edx)
- Returns: `void`

### `world.playerSystem`

ECS system that updates player actions once per simulation tick, taking the ECS job context in context. Watch out: runs every simulation tick on a job worker thread; keep observers cheap and read-only. Kiln's own way: GameSystems.Hook and EcsPrograms.Bind.

- Stable id: `0x003602d8`
- Symbol: `world/PlayerSystem` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: context: opaquePtr (rcx)
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `world.playerSystem#firstRow` | Player System: First Row | `world.iterNext` | both | `world/PlayerSystem.FirstRowCall` | Asks for the first row before the loop. |
| `world.playerSystem#sleepingCheck` | Player System: Sleeping Check | `combat.actorStateTest` | both | `world/PlayerSystem.SleepingCheckCall` | Whether the player is sleeping. |
| `world.playerSystem#nextRow` | Player System: Next Row | `world.iterNext` | both | `world/PlayerSystem.NextRowCall` | Asks for the next row at the end of the loop. |
| `world.playerSystem#jumpPressed` | Player System: Jump Pressed | `players.buttonHeld` | both | `world/PlayerSystem.JumpPressedCall` | Whether the jump button changed in this step. |
| `world.playerSystem#updraftCheck` | Player System: Updraft Check | `abilities.abilityTest` | both | `world/PlayerSystem.UpdraftCheckCall` | Whether the player can use the updraft. |
| `world.playerSystem#updraftStart` | Player System: Updraft Start | `abilities.startSequence` | both | `world/PlayerSystem.UpdraftStartCall` | Starts the action sequence after the updraft checks. |
| `world.playerSystem#glidePressed` | Player System: Glide Pressed | `players.buttonHeld` | both | `world/PlayerSystem.GlidePressedCall` | Whether the glide button changed in this step. |
| `world.playerSystem#travelCheck` | Player System: Travel Check | `players.travelRefusal` | client | `world/PlayerSystem.TravelCheckCall` | Whether the player may fast travel now, asked by the player system. |

### `world.physicsRay`

Casts a line segment (f32[8]: from x,y,z, 0, to x,y,z, 0 in metres) against solid physics colliders in physics, ignoring entities ignoreA and ignoreB with collision mask, flag, and optional options, writing a 0x80-byte hit record into hitOut (+0x00 is 0 on hit or 0x1f on miss, +0x14 is f32[3] hit point) and returning hitOut. Watch out: hitOut must be at least 0x80 bytes and physics must belong to the active world while colliders are not being rebuilt. Kiln's own way: Queries.RaycastVoxels, Queries.LineOfSightBetween, and Queries.ShapeCast (voxel/door rays vs full physics colliders).

- Stable id: `0x003602d9`
- Symbol: `world/PhysicsRay` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: hitOut: sretPtr (rcx), physics: opaquePtr (rdx), segment: constOpaquePtr (r8), ignoreA: entityId (r9d), ignoreB: entityId (stack0), mask: u32 (stack1), flag: u8 (stack2), options: opaquePtr (stack3)
- Returns: `opaquePtr`

### `world.notifyTeleport`

Enqueues the 16-byte pre-teleport notification command for entity (with target entity ID stored at +0x0c) into an ECS system's command buffer, returning false if the buffer is full. Watch out: call only from an ECS job worker with a valid writable command buffer; check the boolean return before assuming the command was queued. Kiln's own way: ProtectedTeleport.To and Blink.To.

- Stable id: `0x003602da`
- Symbol: `world/NotifyTeleport` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: commands: opaquePtr (rcx), entity: entityId (edx), target: entityId (r8d)
- Returns: `bool`

### `world.entityRecord`

Looks up an entity's ECS storage record (archetype, storage pointer, and row index) via iterator and returns it, or null when the entity does not exist. Watch out: the returned record pointer is invalidated by structural ECS changes (entity creation, destruction, or component adds/removes). Kiln's own way: World.Exists, World.Has, World.TryRead, and EcsProgramContext.TryGetOther.

- Stable id: `0x003602db`
- Symbol: `world/EntityRecord` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: iterator: opaquePtr (rcx), entity: entityId (edx)
- Returns: `opaquePtr`

### `world.spatialQuery`

Finds entities having componentType inside axis-aligned box (f32[8]: min x,y,z, 0, max x,y,z, 0 in metres) using spatial index and appends 16-byte entries (entity ID first) to list ({entries, count, capacity, grow, _}). Watch out: call on a job worker thread while the spatial index is read-locked by an ECS system, and initialize list before calling. Kiln's own way: Queries.EntitiesInBox, Queries.EntitiesInSphere, and Nearby.Entities / Nearby.Within.

- Stable id: `0x003602dc`
- Symbol: `world/SpatialQuery` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: world: opaquePtr (rcx), list: opaquePtr (rdx), index: opaquePtr (r8), box: constOpaquePtr (r9), componentType: u32 (stack0), flag: u8 (stack1)
- Returns: `void`

### `world.knowledgeOps`

Populates opsOut ({entries, count}) with the knowledge unlock operations granted when looting entity host, reading from world and the knowledge handle. Watch out: call from an ECS job worker thread with a valid initialized opsOut buffer and live world/knowledge pointers.

- Stable id: `0x003602dd`
- Symbol: `world/KnowledgeOps` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: opsOut: opaquePtr (rcx), world: opaquePtr (rdx), knowledge: u64 (r8), host: entityId (r9d)
- Returns: `void`

### `items.areaLootSystem`

Runs loose-item area pickup for one player on a tick when collecting is true. context is the system row array (context[5] is s64[3] player position in 32.32 metres, [0x7f] spatial index, [0x93] knowledge, [0xa9] event writer). Watch out: runs per player per simulation tick on job worker threads, so keep hooks lightweight and thread-safe.

- Stable id: `0x003602de`
- Symbol: `items/AreaLootSystem` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: context: opaquePtr (rcx), collecting: bool (dl)
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `items.areaLootSystem#lootSearch` | Area Loot System: Loot Search | `world.spatialQuery` | both | `items/AreaLootSystem.LootSearchCall` | Searches the world around for loot. |

### `items.lootAction`

ECS system handling container looting actions for players, taking the ECS job context in context. Watch out: runs on job worker threads during simulation ticks; keep observers cheap and read-only. Kiln's own way: GameSystems.Hook and EcsPrograms.Bind.

- Stable id: `0x003602df`
- Symbol: `items/LootAction` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: context: opaquePtr (rcx)
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `items.lootAction#sourceInventory` | Loot Action: Loot Source Inventory | `items.lootSourceInventory` | both | `items/LootAction.SourceInventoryCall` | Looks up the inventory the loot comes out of. |

### `players.fallDamage`

ECS system that converts a player's pending fall distance into fall damage each tick, taking the ECS job context in context. Watch out: runs every simulation tick on job worker threads; keep observers lightweight. Kiln's own way: GameSystems.Hook, EcsPrograms.Bind, Combat.OnDamageCalculated, and Rules.Apply.

- Stable id: `0x003602e0`
- Symbol: `players/FallDamageSystem` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: context: opaquePtr (rcx)
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `players.fallDamage#firstRow` | Fall Damage System: First Row | `world.iterNext` | both | `players/FallDamageSystem.FirstRowCall` | Asks for the first row before the loop. |
| `players.fallDamage#nextRow` | Fall Damage System: Next Row | `world.iterNext` | both | `players/FallDamageSystem.NextRowCall` | Asks for the next row at the end of the loop. |

### `players.fallDetection`

ECS system that tracks when a player starts falling and accumulates fall distance each tick, taking the ECS job context in context. Watch out: runs every simulation tick on job worker threads; keep observers lightweight. Kiln's own way: GameSystems.Hook, EcsPrograms.Bind, and Rules.Apply.

- Stable id: `0x003602e1`
- Symbol: `players/FallDetectionSystem` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: context: opaquePtr (rcx)
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `players.fallDetection#firstRow` | Fall Detection System: First Row | `world.iterNext` | both | `players/FallDetectionSystem.FirstRowCall` | Asks for the first row before the loop. |
| `players.fallDetection#nextRow` | Fall Detection System: Next Row | `world.iterNext` | both | `players/FallDetectionSystem.NextRowCall` | Asks for the next row at the end of the loop. |

### `players.gravity`

ECS system that applies gravitational acceleration to moving characters each tick, taking the ECS job context in context. Watch out: runs every simulation tick on job worker threads; keep observers lightweight. Kiln's own way: GameSystems.Hook, EcsPrograms.Bind, Rules.Apply, and NoClip.

- Stable id: `0x003602e2`
- Symbol: `players/GravitySystem` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: context: opaquePtr (rcx)
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `players.gravity#firstRow` | Gravity System: First Row | `world.iterNext` | both | `players/GravitySystem.FirstRowCall` | Asks for the first row before the loop. |
| `players.gravity#terminalSpeed` | Gravity System: Terminal Fall Speed | `players.terminalFallSpeed` | both | `players/GravitySystem.TerminalSpeedCall` | Asks for the fastest this body may fall. |
| `players.gravity#nextRow` | Gravity System: Next Row | `world.iterNext` | both | `players/GravitySystem.NextRowCall` | Asks for the next row at the end of the loop. |

### `players.motion`

ECS system that integrates player movement for each simulation tick, taking the ECS job context in context. Watch out: runs every tick on job worker threads; keep observers lightweight. Kiln's own way: GameSystems.Hook, EcsPrograms.Bind, Rules.Apply, and NoClip.

- Stable id: `0x003602e3`
- Symbol: `players/MotionSystem` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: context: opaquePtr (rcx)
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `players.motion#firstRow` | Player Motion System: First Row | `world.iterNext` | both | `players/MotionSystem.FirstRowCall` | Asks for the first row before the loop. |
| `players.motion#nextRow` | Player Motion System: Next Row | `world.iterNext` | both | `players/MotionSystem.NextRowCall` | Asks for the next row at the end of the loop. |

### `players.glider`

ECS system that updates gliding players each tick, taking the ECS job context in context. Watch out: runs every tick on job worker threads; keep observers lightweight. Kiln's own way: GameSystems.Hook, EcsPrograms.Bind, and Rules.Apply (GlideBoostRule / GlideSteerRule).

- Stable id: `0x003602e4`
- Symbol: `players/GliderSystem` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: context: opaquePtr (rcx)
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `players.glider#firstRow` | Glider System: First Row | `world.iterNext` | both | `players/GliderSystem.FirstRowCall` | Asks for the first row before the loop. |
| `players.glider#nextRow` | Glider System: Next Row | `world.iterNext` | both | `players/GliderSystem.NextRowCall` | Asks for the next row at the end of the loop. |

### `world.groundQuery`

Casts a short downward voxel ray under a character (from pos.y + 0.25 m to pos.y - 0.5 m) using the read-only system descriptor row in descriptors, writes a 12-byte result into resultOut ({u8 status, pad[3], u32 0, f32 value}; status 0 = hit, 3 = miss, 0x1f = unmatched material), optionally writes the hit u8 voxel material ID into *material when material is non-null, and returns resultOut. Watch out: runs per character per tick on job worker threads, so keep hooks lightweight and thread-safe. Kiln's own way: Queries.GroundBelow and Queries.GroundHeight.

- Stable id: `0x003602e5`
- Symbol: `world/GroundQuery` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: resultOut: sretPtr (rcx), material: opaquePtr (rdx), descriptors: constOpaquePtr (r8)
- Returns: `opaquePtr`

### `world.waterDispenserAdd`

Registers a water source with the water simulation (an already registered entity ID is left unchanged). desc is 0x18 bytes: f32[3] position in metres, u32 entity ID, u32 flow rate, u8 kind, u8 spare, u8 active. Watch out: mutates desc's f32[3] position in place by adding the simulation's origin offset, so pass a writable copy; the game calls it from ECS worker systems, so do not call concurrently with a water simulation step.

- Stable id: `0x003602e6`
- Symbol: `world/WaterDispenserAdd` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: simulation: opaquePtr (rcx), desc: opaquePtr (rdx)
- Returns: `void`

### `world.waterDispenserToggle`

Turns a registered water source with entity ID id on (active = 1) or off (active = 0) in simulation, returning 1 when updated or 0 if id is unknown. Watch out: the game calls it from an ECS worker system; do not call concurrently with a water simulation step.

- Stable id: `0x003602e7`
- Symbol: `world/WaterDispenserToggle` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: simulation: opaquePtr (rcx), id: u32 (edx), active: u8 (r8b)
- Returns: `u8`

### `world.serverCursorSystem`

ECS system that runs each tick only on the machine hosting the world, taking the standard ECS job context in context. Watch out: runs every simulation tick on a job worker thread when hosting, so keep hooks lightweight. Kiln's own way: Game.IsHost and Client.IsHosting.

- Stable id: `0x003602e8`
- Symbol: `world/ServerCursorSystem` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: context: opaquePtr (rcx)
- Returns: `void`

### `ui.playStateUi`

Builds the full in-game UI (HUD and all open windows) once per frame on the client main thread, taking no parameters (it reads the global UI app directly). The widget tree is open around it, so before- and after-hooks can draw custom widgets. Watch out: runs every in-game frame; keep hook work fast and balance any UI scopes you open. Kiln's own way: Ui.Window, Ui.Screens, and RenderFrameEvent.

- Stable id: `0x003602e9`
- Symbol: `ui/PlayStateUi` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: none
- Returns: `void`

### `markers.mapName`

Resolves the title shown on the world map for marker, writes a 24-byte text view ({bytes, length, FNV-1a 64 hash}) into textOut, and returns textOut. Watch out: runs per hovered or labelled marker while the map is open (keep hooks fast), and override hooks must still fill textOut and return textOut. Kiln's own way: MapGameMarkers and Markers.

- Stable id: `0x003602ea`
- Symbol: `markers/MapName` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: textOut: sretPtr (rcx), marker: constOpaquePtr (rdx)
- Returns: `opaquePtr`

### `ui.drawListImage`

Adds a textured quad to a UI drawList (used by the map to draw terrain tiles). rect is {x, y, width, height} in screen pixels, image is a u32 UI image ID, and colour packs {u32 ABGR, f32 brightness}. Watch out: drawList must be a live draw list on the client main thread for the current frame. Kiln's own way: Map.AddLayer, RenderFrameEvent (e.Draw / e.PlayHud), and UiDraw.Image.

- Stable id: `0x003602eb`
- Symbol: `ui/MapTerrainQuad` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: drawList: opaquePtr (rcx), rect: constOpaquePtr (rdx), image: u32 (r8d), colour: u64 (r9)
- Returns: `void`

### `ui.clipPush`

Pushes a screen-pixel clip rectangle ({x, y, width, height}) onto uiContext for subsequent drawing; when intersect is true it intersects with the active clip rectangle. Watch out: each push needs its pop (ui.clipPop) in the same draw, or the game's own interface after it is cut off. Kiln's own way: Map.AddLayer and UiDraw.

- Stable id: `0x003602ec`
- Symbol: `ui/ClipPush` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: uiContext: opaquePtr (rcx), rect: constOpaquePtr (rdx), intersect: bool (r8b)
- Returns: `void`

### `creatureFlight.writeVelocity`

Returns a writable pointer to the vec3f velocity component (metres per second) for an ECS system's row slot and marks the component dirty for replication/tracking. Watch out: call only on an ECS job worker with a writable velocity slot reference from the current system row. Kiln's own way: CreatureControl and EcsProgramContext.TrySet / TryWrite.

- Stable id: `0x003602ed`
- Symbol: `creature-flight/WriteVelocityRecord` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: slot: opaquePtr (rcx)
- Returns: `opaquePtr`

### `players.outsideZoneTick`

Ticks down a player's remaining time outside the playable world bounds (PlayerState.outsideSafeZoneCountdown) for a player-state system row and returns true while the player is outside. Watch out: runs per player every tick on job worker threads, so keep hooks lightweight and thread-safe. Kiln's own way: Queries.PlayableBounds and EcsPrograms.Bind.

- Stable id: `0x003602ee`
- Symbol: `players/OutsideZoneTick` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: row: opaquePtr (rcx)
- Returns: `bool`

### `players.equipmentVisibility`

Returns whether an equipment slot (slot index) is hidden on a character (1 = hidden, 0 = visible) from the character equipment context. Watch out: runs per character equipment evaluation on ECS job worker threads, so keep hooks lightweight and thread-safe; client-only (the server binary has no callers). Kiln's own way: Visuals.Set / Visuals.Clear and CreatureAttachments.

- Stable id: `0x003602ef`
- Symbol: `players/EquipmentVisibility` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: context: opaquePtr (rcx), slot: u8 (dl)
- Returns: `u8`

### `vfx.fxPlay`

Starts a world visual effect by its 16-byte asset GUID on fxController at timestamp now and transform ({s64 x, y, z in 32.32 metres, f32 rotation[4], f32 scale[3]}) with optional effect params, returning a u32 handle for vfx.fxMove / vfx.fxStop (or 0 if it did not start). Watch out: the game calls it from ECS worker programs and Kiln's VFX service runs on clientMain, so do not call concurrently with VFX controller stepping. Kiln's own way: Vfx.PlayAt and Vfx.PlayOn.

- Stable id: `0x003602f0`
- Symbol: `vfx/FxPlay` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: fxController: opaquePtr (rcx), now: s64 (rdx), guid: constOpaquePtr (r8), transform: constOpaquePtr (r9), params: constOpaquePtr (stack0)
- Returns: `u32`

### `vfx.fxMove`

Moves a running visual effect identified by handle (0 does nothing) on fxController to transform ({s64 x, y, z in 32.32 metres, f32 rotation[4], f32 scale[3]}). Watch out: the game calls it from ECS worker programs; do not call concurrently with VFX controller stepping. Kiln's own way: Vfx.Move.

- Stable id: `0x003602f1`
- Symbol: `vfx/FxMove` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: fxController: opaquePtr (rcx), handle: u32 (edx), transform: constOpaquePtr (r8)
- Returns: `void`

### `combat.addToAttribute`

Adds signed delta to the attribute identified by attribute ID hash in a writable attribute component, using the attribute registry to recompute formulas and clamps. Watch out: pass a writable attribute component obtained inside an ECS job worker; the binary contains a second identical copy cataloged as combat.attrAdd. Kiln's own way: Combat.Heal, Combat.Damage, Combat.OnCost, Combat.OnRegen, and catalog entry combat.attrAdd.

- Stable id: `0x003602f2`
- Symbol: `combat/AddToAttribute` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: attributes: opaquePtr (rcx), registry: constOpaquePtr (rdx), delta: s32 (r8d), attribute: u32 (r9d)
- Returns: `void`

### `players.writeAttributes`

Returns a writable pointer to the attributes component for an ECS system's row slot and marks it changed for tracking and replication. Watch out: call only on an ECS job worker with a writable attributes slot reference from the current system row. Kiln's own way: EcsProgramContext.TrySet / TryWrite and Combat.

- Stable id: `0x003602f3`
- Symbol: `players/WriteAttributes` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: slot: opaquePtr (rcx)
- Returns: `opaquePtr`

### `players.writeMotion`

Returns a writable pointer to the DynamicLocomotion movement component for an ECS system's row slot and marks it changed for tracking and replication. Watch out: call only on an ECS job worker with a writable DynamicLocomotion slot reference from the current system row. Kiln's own way: EcsProgramContext.TrySet / TryWrite and Rules.Apply.

- Stable id: `0x003602f4`
- Symbol: `players/WriteMotion` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: slot: opaquePtr (rcx)
- Returns: `opaquePtr`

### `ui.hintDivider`

Draws a thin 2-unit full-height white vertical divider between two key hints in the current widget, applying marginX to left and right margins, marginY to top and bottom margins (UI pixels), and alpha (0 to 1) as opacity. Watch out: call only on the client main thread inside an open UI widget scope. Kiln's own way: Ui.GameHints and UiDraw.HintBar.

- Stable id: `0x003602f5`
- Symbol: `ui/HintDivider` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: marginX: f32 (xmm0), marginY: f32 (xmm1), alpha: f32 (xmm2)
- Returns: `void`

### `ui.mapInput`

Handles the mouse, the keys and the controller on the open world map for one frame: panning, zooming and clicks on markers. Watch out: it runs every frame while the map is open, and a hook that skips it leaves the map without any input. Kiln's own way: Map.Hold (the map stands still while a mod drags), Map.Select, Map.Clicked, Map.LimitPan, Map.CenterOn and MapGameMenu.

- Stable id: `0x003602f6`
- Symbol: `ui/MapInput` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: widget: opaquePtr (rcx), mapState: opaquePtr (rdx)
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.mapInput#pinEditor` | World Map Input: Edit a custom pin name | `ui.pinEditor` | client | `ui/MapInput.PinEditorCall` | Edit a custom pin name. |

### `ui.mapCardTexts`

Writes the title and the text of one marker for the world map's hover card, the head of its marker menu and its marker list. title and text are the game's own string objects and colour is a u32; the caller owns all three. Watch out: it runs in every frame while a card or menu is open, and not only for the marker under the cursor. Kiln's own way: Map.Card and MapGameMarkers.SetRules.

- Stable id: `0x003603aa`
- Symbol: `markers/TooltipTexts` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: marker: constOpaquePtr (rcx), title: opaquePtr (rdx), text: opaquePtr (r8), colour: opaquePtr (r9)
- Returns: `void`

### `ui.mapFilterMenu`

Draws the box with the marker filters on the world map for one frame. Watch out: a hook that skips it also takes the clicks on the filters away. Kiln's own way: Map.Filters, MapGameMarkers.SetRules and Map.AddLayer.

- Stable id: `0x003602f7`
- Symbol: `ui/MapFilterMenu` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: mapState: opaquePtr (rcx)
- Returns: `void`

### `ui.mapMarkerMenu`

Fills the list of entries for the menu that opens on a map marker (Remove Marker, Travel and so on). entries is the list the menu shows, an entry is 0x50 bytes long and ui.menuEntryMake makes one. Watch out: it runs in every frame while the menu is open, so an entry a hook adds has to be added each time. Kiln's own way: MapMenu.Add, MapActions.Offer and MapGameMenu.

- Stable id: `0x003602f8`
- Symbol: `ui/MapMarkerMenu` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: entries: opaquePtr (rcx), mapState: opaquePtr (rdx), marker: opaquePtr (r8)
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.mapMarkerMenu#travelCheck` | Map Marker Menu: Travel Check | `players.travelRefusal` | client | `ui/MapMarkerMenu.TravelCheckCall` | Whether the marker menu's fast travel may be used now. |

### `markers.mapPlayers`

Builds the list of player arrows the world map draws in this frame. listOut is {pointer to the entries, u64 count}. Watch out: the list is built anew in every frame while the map is open, so keep no pointer to an entry. The function does not read mapState. Kiln's own way: Map.PlayerArrows, Map.TintPlayerArrows, Players.All, Players.PositionOf and Map.AddLayer.

- Stable id: `0x003602f9`
- Symbol: `markers/MapPlayers` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: listOut: opaquePtr (rcx), mapState: opaquePtr (rdx)
- Returns: `void`

### `markers.mapPinDraw`

Draws one pin of the world map and returns true when it was drawn. pin holds the marker pointer at 0x08, the position as f32[2] at 0x1c and the label's position as f32[2] at 0x24, in UI units. boxOut receives the pin's box. Watch out: it runs once for every pin in every frame, and an override has to fill boxOut itself. Kiln's own way: MapGameMarkers.SetRules, MapPinSize.SetScale and Map.AddLayer.

- Stable id: `0x003602fa`
- Symbol: `markers/MapPinDraw` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: mapState: opaquePtr (rcx), pin: opaquePtr (rdx), boxOut: opaquePtr (r8)
- Returns: `bool`

### `markers.mapPlateDraw`

Draws the name plate under a marker on the world map. rect is {x, y, width, height} as four f32 in UI units. Watch out: it runs once for every shown plate in every frame. Kiln's own way: Markers.SetNameplate and Map.AddLayer.

- Stable id: `0x003602fb`
- Symbol: `markers/MapPlateDraw` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: widget: opaquePtr (rcx), entry: opaquePtr (rdx), rect: constOpaquePtr (r8)
- Returns: `void`

### `markers.typeRecord`

Returns the game's 0x50-byte record of a marker type (its icon, colour and size) by the type's hash, or null for type 0 and for a type the game doesn't know. markerTypes is the pointer the game's map code passes. Watch out: it runs a few thousand times in every frame while the map is open, so a C# hook here costs frame time; the record is the game's own, a write to it changes every marker of that type. Kiln's own way: MapGameMarkers.Details, MapGameMarkers.SetRules and the mapMarkerLooks registry.

- Stable id: `0x003602fc`
- Symbol: `markers/TypeRecord` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: type: u32 (ecx), markerTypes: opaquePtr (rdx)
- Returns: `opaquePtr`

### `ui.frameSetSize`

Sets a widget's size. size is two f32 in one value: the width in the low half, the height in the high half, in UI units. Watch out: it only sets the size; code that places a box itself then writes the position at widget+0x70. Kiln's own way: Ui.Window and UiDraw.

- Stable id: `0x003602fd`
- Symbol: `ui/FrameSetSize` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: widget: opaquePtr (rcx), size: u64 (rdx)
- Returns: `void`

### `ui.drawImageColour`

Draws a picture into a rectangle of a widget. rect is {x, y, width, height} as four f32 in UI units, image is the picture's number (0 is plain white) and colour is {u32 ABGR, f32 brightness} in one value. Watch out: it draws only while the interface is in its draw pass and does nothing in the other passes, and it runs many times in every frame. Kiln's own way: Ui.LoadImage and UiDraw.Image.

- Stable id: `0x003602fe`
- Symbol: `ui/DrawImageColour` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: widget: opaquePtr (rcx), rect: constOpaquePtr (rdx), image: u32 (r8d), colour: u64 (r9)
- Returns: `void`

### `ui.drawImageRef`

Draws a picture into a rectangle of a widget, like ui.drawImageColour, with the picture's number (u32) and the colour ({u32 ABGR, f32 brightness}) passed by pointer. Watch out: it draws only while the interface is in its draw pass. Kiln's own way: Ui.LoadImage and UiDraw.Image.

- Stable id: `0x003602ff`
- Symbol: `ui/DrawImageRef` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: widget: opaquePtr (rcx), rect: constOpaquePtr (rdx), image: constOpaquePtr (r8), colour: constOpaquePtr (r9)
- Returns: `void`

### `ui.errorRespond`

Answers the open error window as if one of its buttons was pressed (response 7 is OK). Watch out: only the first answer counts, a second one for the same window does nothing. Kiln's own way: none for the game's error window; Ui.Confirm asks a question of your own.

- Stable id: `0x00360300`
- Symbol: `ui/ErrorRespond` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: uiBundle: opaquePtr (rcx), response: u8 (dl)
- Returns: `void`

### `ui.focusGroupBegin`

Opens a group of widgets the controller moves between and returns the group. config holds the mode (u32) at 0 and the number of columns (u64) at 0x18. Watch out: the game closes the group itself later in the frame, so this entry is for watching only. Kiln's own way: Ui.Window and UiDraw, which place their widgets in focus groups on their own.

- Stable id: `0x00360301`
- Symbol: `ui/FocusGroupBegin` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: group: opaquePtr (rcx), config: opaquePtr (rdx)
- Returns: `opaquePtr`

### `ui.tileRowBegin`

Opens the named horizontal row on the Play screen. The game closes this scope after drawing both tiles.

- Stable id: `0x003603cf`
- Symbol: `ui/TileRowBegin` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: scope: opaquePtr (rcx), name: constOpaquePtr (rdx), spacing: f32 (xmm2)
- Returns: `opaquePtr`

### `ui.postListWorlds`

Requests a page of saved worlds in the main menu. Use Client.Sessions.Worlds for the list.

- Stable id: `0x003603ce`
- Symbol: `ui/PostListWorlds` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: uiRoot: opaquePtr (rcx), first: u32 (edx), count: u32 (r8d)
- Returns: `bool`

### `ui.postSelectCharacter`

Selects a character for a local player in the menu. Use Client.Sessions for the checked sequence. Only inside the main menu on the UI thread.

- Stable id: `0x003603ca`
- Symbol: `emf/PostSelectCharacter` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: uiRoot: opaquePtr (rcx), player: u32 (edx), slot: u16 (r8w)
- Returns: `bool`

### `ui.postSelectWorld`

Selects an existing save slot in the menu. Use Client.Sessions for the checked sequence. Only inside the main menu on the UI thread.

- Stable id: `0x003603cb`
- Symbol: `emf/PostSelectWorld` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: uiRoot: opaquePtr (rcx), slot: u16 (dx)
- Returns: `bool`

### `ui.postSessionArea`

Chooses the session mode in the menu. Use Client.Sessions for the checked sequence. Only inside the main menu on the UI thread.

- Stable id: `0x003603cc`
- Symbol: `emf/PostSessionArea` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: uiRoot: opaquePtr (rcx), mode: u8 (dl)
- Returns: `bool`

### `ui.postStart`

Asks the menu to start the selected session. Use Client.Sessions for the checked sequence. Only inside the main menu on the UI thread.

- Stable id: `0x003603cd`
- Symbol: `emf/PostStart` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: uiRoot: opaquePtr (rcx)
- Returns: `bool`

### `ui.postSaveSettings`

Queues the Session Mode screen's settings save on the client UI thread. Use Client.Sessions.StartWorld to set access when hosting.

- Stable id: `0x003604fd`
- Symbol: `ui/PostSaveSettings` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: uiRoot: opaquePtr (rcx)
- Returns: `bool`

### `ui.playSelectTile`

Draws a picture tile like the ones of the Play screen in the current widget and returns true in the frame it was clicked. scale is a factor (1 is the picture's own size), interactive lets the tile take the click, hint shows the key hint. Watch out: call it only while a widget of the interface is open. Kiln's own way: Ui.Window and UiDraw.

- Stable id: `0x00360302`
- Symbol: `ui/PlaySelectTile` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: picture: constOpaquePtr (rcx), scale: f32 (xmm1), interactive: bool (r8b), hint: bool (r9b)
- Returns: `bool`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.playSelectTile#picture` | Play Tile Picture | `ui.image` | client | `ui/PlaySelectTile.PictureCall` | Resolves the background image inside a Play tile. |

### `ui.playSelectTileTexts`

Draws the title, the description and the hint of a Play screen tile. Each text is a 24-byte text value of the game (pointer and length first); an empty hint draws nothing. Watch out: call it right after the tile, while the same widget is open. Kiln's own way: Ui.Window and UiDraw.Text.

- Stable id: `0x00360303`
- Symbol: `ui/PlaySelectTileTexts` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: title: constOpaquePtr (rcx), description: constOpaquePtr (rdx), hint: constOpaquePtr (r8), flag: bool (r9b)
- Returns: `void`

### `ui.pushTextCommand`

Hands the text a player typed into a menu field to the menu's state machine and returns true when it was taken. text is {pointer to UTF-8 bytes, u64 length}; at most 0x400 bytes fit. Watch out: the text can be a server's password, so never write it to a log or a file. Kiln's own way: UiDraw.TextField for a field of your own.

- Stable id: `0x00360304`
- Symbol: `ui/PushTextCommand` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: uiRoot: opaquePtr (rcx), text: constOpaquePtr (rdx)
- Returns: `bool`

### `ui.closeServerBrowser`

Leaves the server list and returns true when the menu took the command. Watch out: it does something only while the server list is open. Kiln's own way: none; Kiln has no call that closes the game's server list.

- Stable id: `0x00360305`
- Symbol: `ui/CloseServerBrowser` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: uiRoot: opaquePtr (rcx)
- Returns: `bool`

### `ui.hudShroudTimer`

Draws the bar with the time left in the Shroud. Watch out: it runs every frame while the bar is on the screen and is here for watching only. Kiln's own way: Ui.GameHud.Hide(GameHudPart.Shroud), a panel of your own with Hud.Show, and the FreezeShroudTimer rule.

- Stable id: `0x00360306`
- Symbol: `ui/HudShroudTimer` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: params: opaquePtr (rcx)
- Returns: `void`

### `players.travelRefusal`

Works out why a player can't fast travel at this moment. It writes one byte of bits into maskOut and returns maskOut: 1 in the Shroud, 2 falling, 4 under water, 0 when nothing is in the way. shroudLevel is the Shroud level at the player, state the player's 64 state bits. Watch out: state bit 14 lets a player travel whatever the rest says, and the map asks again on its own, so change both sides alike. Kiln's own way: Blink.To and ProtectedTeleport.To move a player without asking it.

- Stable id: `0x00360307`
- Symbol: `players/TravelRefusal` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: maskOut: opaquePtr (rcx), shroudLevel: s8 (dl), state: u64 (r8)
- Returns: `opaquePtr`

### `world.shroudClear`

Tells whether a Shroud sample counts as clear. sample holds the reference value (f32) at 0, sixteen sampled values (f32) from 4 on and the margin (f32) at 0x44; it returns true when every sampled value is below the reference minus the margin. Watch out: only the build cursor's zone test asks it, so an override doesn't clear the Shroud anywhere else. Kiln's own way: Queries.ShroudAt and the BuildInShroud rule.

- Stable id: `0x00360308`
- Symbol: `world/ShroudClear` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: sample: constOpaquePtr (rcx)
- Returns: `bool`

### `players.jumpStep`

Does one step of jumping and falling for a character. motion is the character's DynamicLocomotion (its jump count and the time of its last jump), now is the game's time in nanoseconds and pressed says whether the jump button was pressed. It writes {u8 result (0 when a jump started), u32 at 4, u8 at 8} into resultOut and returns resultOut. Watch out: it runs on job threads, several at the same time, for every character that moves. Kiln's own way: Players.OnJumpSelecting and the jump event.

- Stable id: `0x00360309`
- Symbol: `players/JumpStep` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: resultOut: opaquePtr (rcx), motion: opaquePtr (rdx), a: opaquePtr (r8), b: opaquePtr (r9), c: opaquePtr (stack0), now: s64 (stack1), pressed: bool (stack2)
- Returns: `opaquePtr`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `players.jumpStep#jumpLearned` | Jump Step: Jump Skill Check | `skills.isUnlocked` | both | `players/JumpStep.JumpLearnedCall` | Whether the player has learned the skill this jump needs. |

### `players.terminalFallSpeed`

Returns the speed a fall ends at, in metres a second (20 for a player). Watch out: it runs on job threads, several at the same time, for every falling character. Kiln's own way: the FallSpeed rule (Rules.Apply).

- Stable id: `0x0036030a`
- Symbol: `players/TerminalFallSpeed` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: actor: opaquePtr (rcx)
- Returns: `f32`

### `players.buttonHeld`

Tests a button in the input passed by the caller. Its bit must be set in the u64 mask at 8 and clear in the mask at 0. The loot system uses this test for AreaLoot when choosing the player's pickup radius. For a player's input use PlayerStates.InputOf.

- Stable id: `0x0036030b`
- Symbol: `players/ButtonHeld` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: input: opaquePtr (rcx), button: u8 (dl)
- Returns: `bool`

### `abilities.abilityTest`

Tells whether an actor can use an ability at this moment. ability is the ability's number (9 is the updraft). Watch out: it runs on job threads, several at the same time, and many times in every step. Kiln's own way: Skills.Has, GameSystems.Hook and EcsPrograms.Bind.

- Stable id: `0x0036030c`
- Symbol: `abilities/AbilityTest` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: actor: opaquePtr (rcx), ability: u8 (dl)
- Returns: `bool`

### `abilities.startSequence`

Starts an action sequence of an actor and returns resultOut. state is the actor's sequence state, which it clears and fills. request holds a u32 at 0 and the start time (u64, nanoseconds) at 8. sequence is the sequence's number, trigger and input say what started it, extra points to 20 bytes that are copied into the state. Watch out: it runs on job threads, several at the same time. Kiln's own way: Abilities.PlaySequence and Abilities.TryPlaySequence.

- Stable id: `0x0036030d`
- Symbol: `abilities/StartSequence` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: resultOut: opaquePtr (rcx), state: opaquePtr (rdx), request: constOpaquePtr (r8), sequence: u32 (r9d), trigger: u16 (stack0), input: u8 (stack1), extra: constOpaquePtr (stack2)
- Returns: `opaquePtr`

### `world.collectEvents`

Collects the events of one type that a system hasn't read yet into listOut. view is the system's view of the world, type the event type, context is passed on to the list. Watch out: it runs on job threads for many systems at the same time, so a slow hook slows the whole game step. Kiln's own way: EcsProgramContext.ReadEvents, and Kiln's events for hits, deaths and items.

- Stable id: `0x0036030e`
- Symbol: `world/CollectEvents` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: listOut: opaquePtr (rcx), view: opaquePtr (rdx), type: opaquePtr (r8), flag: bool (r9b), context: opaquePtr (stack0)
- Returns: `void`

### `world.entityComponent`

Finds a component of an entity by the component's type. type points to the type's u16 number. It writes {pointer, row} into out (16 bytes) and returns out; the pointer is null when the entity has no such component. Watch out: the pointer is good only until the entity changes, so use it at once and keep it nowhere. The game runs this function many thousand times in every step on every thread, which is why it can only be called: a C# hook on it would slow the whole game down. Kiln's own way: World.TryRead, World.Has and EcsProgramContext.TryGetOther.

- Stable id: `0x0036030f`
- Symbol: `items/ReadOtherImpl` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: out: opaquePtr (rcx), registry: opaquePtr (rdx), type: constOpaquePtr (r8), entity: u32 (r9d)
- Returns: `opaquePtr`

### `world.guardedTeleportUpdate`

Carries out the queued teleports: it moves each entity and puts its state right. Watch out: it is a system of the game that runs once in every step for a whole batch of entities, on a job thread, and is here for watching only. Kiln's own way: Blink.To and ProtectedTeleport.To, TeleportOptions.WaitForGround and PlayerRules.TravelWaitForGround to land only where the ground is loaded, and GameSystems.Hook to run code around the system.

- Stable id: `0x00360310`
- Symbol: `world/GuardedTeleportUpdate` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: context: opaquePtr (rcx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `hold` | `world/TeleportApplyHold` | modify | yes | `world.teleport_wait` | programCtx:opaquePtr (rsi), frameBase:opaquePtr (rbp), stack:opaquePtr (rsp) | nextIp:u64 (rip) |

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `world.guardedTeleportUpdate#firstRow` | Teleport System: First Row | `world.iterNext` | both | `world/GuardedTeleportUpdate.FirstRowCall` | Asks for the first row before the loop. |
| `world.guardedTeleportUpdate#nextRow` | Teleport System: Next Row | `world.iterNext` | both | `world/GuardedTeleportUpdate.NextRowCall` | Asks for the next row at the end of the loop. |

### `world.despawnCheck`

Decides which creatures are too far from every player and removes them. Watch out: it is a system of the game that runs in every step for a whole batch of entities, on a job thread, and is here for watching only. Kiln's own way: World.KeepAreaLoaded, and GameSystems.Hook to run code around the system.

- Stable id: `0x00360311`
- Symbol: `world/DespawnCheck` (both, jobWorker, win64)
- Stability: service; capability: `-`
- Parameters: context: opaquePtr (rcx)
- Returns: `void`

### `render.outlineColour`

Turns a packed colour (u32 ABGR) into four f32 for the table of outline colours, writes them to colourOut and returns colourOut. Watch out: the table is shared, so a hook that changes a colour changes it for everything outlined with it. Kiln's own way: Ui.World.Outline, which has a colour of its own for each outline.

- Stable id: `0x00360312`
- Symbol: `outline/ColorConvert` (client, render, win64)
- Stability: service; capability: `-`
- Parameters: colourOut: opaquePtr (rcx), colour: u32 (edx)
- Returns: `opaquePtr`

### `camera.transform`

Works out where the player's camera is and which way it looks for this frame. transformOut receives the position as s64[3] at 0 (32.32 fixed point, metres), the rotation as a quaternion of f32 at 0x18 and the scale as f32[3] at 0x28; the callers fill it with no turn and no move first. Watch out: it runs several times in a frame, on job threads and on the main thread, so a hook that changes the result has to give the same answer each time. Kiln's own way: Camera.SetLocal, Camera.Set and Camera.GetVisual.

- Stable id: `0x00360313`
- Symbol: `rules/client.CameraTransform` (client, any, win64)
- Stability: service; capability: `-`
- Parameters: transformOut: opaquePtr (rcx), camera: constOpaquePtr (rdx)
- Returns: `void`

### `render.view`

Draws the world as one camera sees it into target: everything of the frame's picture except the interface happens inside. It returns resultOut. Watch out: it runs once for each view in every frame, and work in a hook here adds straight to the frame's time. Kiln's own way: RenderTexture.CaptureWorld for a picture of the world, Render.DrawSurface for a pass of your own, and RenderFrameEvent.

- Stable id: `0x00360314`
- Symbol: `preview/InnerRender` (client, render, win64)
- Stability: service; capability: `-`
- Parameters: resultOut: sretPtr (rcx), scene: opaquePtr (rdx), context: opaquePtr (r8), input: opaquePtr (r9), target: opaquePtr (stack0)
- Returns: `opaquePtr`

### `render.viewCreate`

Makes a view (a camera with its own scene state) in the render root. description is 0xd0 bytes. resultOut receives {u8 code, 0 when it worked, u32 at 4, pointer to the view at 8} and is returned. Watch out: a view takes a lot of graphics memory, and whoever makes one has to give it back with render.viewDestroy. Kiln's own way: RenderTexture.CaptureWorld and Ui.CreateCharacterPreview.

- Stable id: `0x00360315`
- Symbol: `render/ViewCreate` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: resultOut: sretPtr (rcx), root: opaquePtr (rdx), description: opaquePtr (r8)
- Returns: `opaquePtr`

### `render.viewDestroy`

Destroys a view made with render.viewCreate. view points to the pointer, which is set to null. Watch out: destroy a view only when no picture of it is being drawn any more. Kiln's own way: none for a view of your own; Kiln's own pictures give theirs back when you dispose them.

- Stable id: `0x00360316`
- Symbol: `render/ViewDestroy` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: view: opaquePtr (rcx)
- Returns: `void`

### `render.viewUpdate`

Brings a view's camera state up to date for the frame from description. Watch out: call it once for each frame, before render.sceneTick. Kiln's own way: Camera.SetLocal moves the player's camera.

- Stable id: `0x00360317`
- Symbol: `render/ViewUpdate` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: view: opaquePtr (rcx), description: constOpaquePtr (rdx), flags: u32 (r8d)
- Returns: `void`

### `render.sceneTick`

Steps a view's scene for the frame before it is drawn: streaming, terrain and effects. Watch out: call it once for each frame and view; a second call in the same frame steps the effects twice. Kiln's own way: none; Kiln's own pictures step their scenes themselves.

- Stable id: `0x00360318`
- Symbol: `render/SceneTick` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: view: opaquePtr (rcx), description: constOpaquePtr (rdx)
- Returns: `void`

### `render.viewQuiet`

Checks whether all four workers of a view have finished. Pass zero for timeout and try again in a later frame if they are busy. Kiln's own way: dispose the RenderView and Kiln closes it when the workers finish.

- Stable id: `0x00360402`
- Symbol: `render/ViewQuiet` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: view: opaquePtr (rcx), timeout: u64 (rdx)
- Returns: `bool`

### `render.plantZones`

Updates the build and no-build boxes of one scene's plant loader. Both spans hold boxes of 32 bytes. Kiln's own way is Render.CreateView.

- Stable id: `0x00360403`
- Symbol: `render/PlantZones` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scene: opaquePtr (rcx), build: constOpaquePtr (rdx), excluded: constOpaquePtr (r8)
- Returns: `void`

### `render.sceneReady`

Tells whether everything a scene needs for a complete picture is loaded. Watch out: it can stay false for seconds after the camera jumped, so ask again later and don't wait for it in a loop. Kiln's own way: RenderTexture.PixelsReady for a picture taken with Kiln.

- Stable id: `0x00360319`
- Symbol: `render/SceneReady` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scene: opaquePtr (rcx)
- Returns: `bool`

### `render.sceneEnvironment`

Sets the environment light of a scene. environment points to the light's 16-byte guid; a guid of zeros takes the light away. Watch out: setting the same guid again does nothing. Kiln's own way: none; Kiln has no call for a scene's environment light.

- Stable id: `0x0036031a`
- Symbol: `render/SceneEnvironment` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scene: opaquePtr (rcx), environment: constOpaquePtr (rdx)
- Returns: `void`

### `render.sceneBind`

Connects a scene to the world's terrain, water and buildings. description is 0x60 bytes; all zero lets go of the world. Watch out: the scene keeps the pointers it is given, so they have to live as long as it does. Kiln's own way: none for a scene of your own; RenderTexture.CaptureWorld draws the bound world.

- Stable id: `0x0036031b`
- Symbol: `render/SceneBind` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: scene: opaquePtr (rcx), description: constOpaquePtr (rdx)
- Returns: `void`

### `render.sceneCreate`

Makes a scene's own state (its instances, effects and streaming) from a description and returns the scene. Watch out: this is a part of render.viewCreate; a scene made alone has no camera. Kiln's own way: Ui.CreateCharacterPreview for a scene with one creature.

- Stable id: `0x0036031c`
- Symbol: `render/SceneStateCreate` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scene: opaquePtr (rcx), description: constOpaquePtr (rdx)
- Returns: `opaquePtr`

### `render.renderScale`

Sets the size a view is drawn at as a part of the full size (dynamic resolution): 1 is the full size, 0.5 half of it in each direction. Watch out: the renderer calls it again for each frame it draws with dynamic resolution. Kiln's own way: none; the player sets it in the game's settings.

- Stable id: `0x0036031d`
- Symbol: `render/RenderScale` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: state: opaquePtr (rcx), scale: f32 (xmm1)
- Returns: `void`

### `render.mipSolver`

Works out how sharp each texture has to be for what the camera sees. Watch out: it runs as a job on a job thread while the frame goes on, so what it wrote is ready only after it returned. Kiln's own way: none; Kiln has no call for the game's texture streaming.

- Stable id: `0x0036031e`
- Symbol: `render/MipSolver` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: task: opaquePtr (rcx)
- Returns: `void`

### `render.projectionDescription`

Turns a camera's lens and an aspect ratio (width divided by height) into a projection description, writes it to descriptionOut and returns descriptionOut. Watch out: render.projectionMatrix makes the matrix from it, so a changed description changes everything drawn with that camera. Kiln's own way: Camera.GetVisual, and the camera's field of view with Camera.SetLocal.

- Stable id: `0x0036031f`
- Symbol: `render/ProjectionDescription` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: descriptionOut: opaquePtr (rcx), camera: constOpaquePtr (rdx), aspect: f32 (xmm2)
- Returns: `opaquePtr`

### `render.projectionMatrix`

Turns a projection description into a matrix (f32[16]) in matrixOut. Watch out: matrixOut has to start at an address that divides by 16, or the game crashes. Kiln's own way: Camera.GetVisual, whose Project turns a place in the world into one on the screen.

- Stable id: `0x00360320`
- Symbol: `render/ProjectionMatrix` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: matrixOut: opaquePtr (rcx), description: constOpaquePtr (rdx)
- Returns: `void`

### `render.groupCreate`

Makes a group of instances that share one skeleton (skeleton points to its 16-byte guid) and returns the group's number. Watch out: give a group back with render.groupDestroy, or it stays in the scene. Kiln's own way: CreatureAttachments and Visuals.

- Stable id: `0x00360321`
- Symbol: `render/GroupCreate` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scene: opaquePtr (rcx), skeleton: constOpaquePtr (rdx)
- Returns: `u32`

### `render.groupPose`

Gives a skeleton group its joints for the frame. pose is {pointer to the joints, u64 count}. Watch out: the count has to be the one of the skeleton the group was made with. Kiln's own way: Abilities.PlaySequence plays an animation of the game.

- Stable id: `0x00360322`
- Symbol: `anim/PoseSubmit` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scene: opaquePtr (rcx), group: u32 (edx), pose: constOpaquePtr (r8)
- Returns: `void`

### `render.groupDestroy`

Destroys a skeleton group made with render.groupCreate. Watch out: don't use the number again afterwards. Kiln's own way: none for a group of your own; Kiln takes its attachments away itself.

- Stable id: `0x00360323`
- Symbol: `render/GroupDestroy` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scene: opaquePtr (rcx), group: u32 (edx)
- Returns: `void`

### `render.instanceFlag`

Sets the one-byte switch at 0x13c of a render instance and marks the instance for upload. The game sets it once, on a model without an animation graph. Watch out: what it changes in the picture isn't measured, so try it before you rely on it. Kiln's own way: Visuals.

- Stable id: `0x00360324`
- Symbol: `visuals/SetUnanimated` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: scene: opaquePtr (rcx), instance: u32 (edx), on: bool (r8b)
- Returns: `void`

### `render.skeletonSubmit`

Gives a skeleton group of a view its joints for the frame: render.groupPose on the scene of the view. Watch out: it runs for every animated model in every frame, so keep a hook short. Kiln's own way: Abilities.PlaySequence plays an animation of the game.

- Stable id: `0x00360325`
- Symbol: `ownpose/Submit` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: view: opaquePtr (rcx), group: u32 (edx), pose: constOpaquePtr (r8)
- Returns: `void`

### `render.brickTreeCreate`

Makes the tree of terrain bricks a view draws the voxel world from and returns it. Watch out: it runs once for each view, so a hook that comes later misses the views that are there already. Kiln's own way: none; Kiln has no call for the terrain a view draws.

- Stable id: `0x00360326`
- Symbol: `render/BrickTreeCreate` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: allocator: opaquePtr (rcx), params: opaquePtr (rdx)
- Returns: `opaquePtr`

### `render.brickTreeDestroy`

Destroys a tree of terrain bricks made with render.brickTreeCreate. Watch out: tree is freed when it returns, so keep nothing of it. Kiln's own way: none; Kiln has no call for the terrain a view draws.

- Stable id: `0x00360327`
- Symbol: `render/BrickTreeDestroy` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: tree: opaquePtr (rcx)
- Returns: `void`

### `render.fogTilesCreate`

Fills fogTiles with the pool of tiles the volumetric fog of every view lives in. The numbers of tiles are three u32 at 0x20 of the description (24 x 24 x 16). Watch out: it runs once, when the renderer starts, so a mod has to hook it before that. Kiln's own way: none; Kiln has no call for the fog's memory.

- Stable id: `0x00360328`
- Symbol: `render/FogTilesCreate` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: fogTiles: opaquePtr (rcx), description: constOpaquePtr (rdx)
- Returns: `void`

### `render.terrainRequest`

Asks for the terrain meshes in a box and returns true when they are there. bounds is the box (f32 minimum and maximum in metres), level the number of the level of detail. Watch out: false only means not yet, so ask again in a later frame. Kiln's own way: none for meshes; Queries.RaycastVoxels and Queries.GroundHeight read the terrain itself.

- Stable id: `0x00360329`
- Symbol: `render/TerrainRequest` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: terrain: opaquePtr (rcx), bounds: constOpaquePtr (rdx), level: u32 (r8d)
- Returns: `bool`

### `render.terrainMarkDirty`

Marks the pieces of the terrain mesh inside a box to be made again. area holds the minimum as f32[3] at 0, the maximum as f32[3] at 0x10 and a flag byte at 0x20. Watch out: it calls itself for every piece below node, so a hook sees many calls for one change. Kiln's own way: Terrain.Apply, which has the mesh made again for you.

- Stable id: `0x0036032a`
- Symbol: `render/TerrainMarkDirty` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: mesher: opaquePtr (rcx), node: opaquePtr (rdx), area: constOpaquePtr (r8)
- Returns: `void`

### `render.scopeBegin`

Starts recording work for the graphics card in a scope and returns the scope. scope is memory of the caller's, a few hundred bytes. Watch out: every scope needs its render.scopeEnd in the same frame. Kiln's own way: Render.DrawSurface and Render.OverrideSurface.

- Stable id: `0x0036032b`
- Symbol: `render/ScopeBegin` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scope: opaquePtr (rcx), graph: opaquePtr (rdx), flag: u8 (r8b)
- Returns: `opaquePtr`

### `render.scopePlan`

Starts the list of pictures a scope reads and writes and returns the list. frame is the frame's number. Watch out: name every picture with render.scopePlanImage before the first pass begins. Kiln's own way: Render.DrawSurface names the pictures itself.

- Stable id: `0x0036032c`
- Symbol: `render/ScopePlan` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: plan: opaquePtr (rcx), scope: opaquePtr (rdx), frame: u32 (r8d), reserved: u64 (r9), flag: u8 (stack0)
- Returns: `opaquePtr`

### `render.scopePlanImage`

Adds a picture to a scope's plan together with what it is used for. Watch out: a picture used in a way the plan doesn't name can flicker or crash the graphics driver. Kiln's own way: Render.DrawSurface names the pictures itself.

- Stable id: `0x0036032d`
- Symbol: `render/ScopePlanImage` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: plan: opaquePtr (rcx), image: opaquePtr (rdx), use: constOpaquePtr (r8)
- Returns: `void`

### `render.scopeCommit`

Hands a scope's work to the graphics queue. It writes the result to resultOut and returns it; ticketOut receives a u32 that names the work for render.ticketRelease. Watch out: after this no more work can be recorded in the scope. Kiln's own way: Render.DrawSurface hands its work in itself.

- Stable id: `0x0036032e`
- Symbol: `render/ScopeCommit` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scope: opaquePtr (rcx), resultOut: opaquePtr (rdx), ticketOut: opaquePtr (r8), queue: opaquePtr (r9)
- Returns: `opaquePtr`

### `render.scopeEnd`

Ends a scope and frees what it held. Watch out: call it once for each render.scopeBegin, also when the work wasn't handed in. Kiln's own way: Render.DrawSurface ends its scope itself.

- Stable id: `0x0036032f`
- Symbol: `render/ScopeEnd` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scope: opaquePtr (rcx)
- Returns: `void`

### `render.ticketRelease`

Gives back the ticket of work handed in with render.scopeCommit. ticket points to the u32, which is set to 0. Watch out: give each ticket back once; the u32 is cleared, so a second call does nothing. Kiln's own way: Render.DrawSurface gives its tickets back itself.

- Stable id: `0x00360330`
- Symbol: `render/TicketRelease` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: queue: opaquePtr (rcx), ticket: opaquePtr (rdx)
- Returns: `void`

### `render.passBegin`

Starts a pass that draws into a picture. target names the picture, attachment says how it is loaded and stored, name is a text for graphics tools. Watch out: every pass needs its render.passEnd before the next one starts. Kiln's own way: Render.DrawSurface with a SurfacePass.

- Stable id: `0x00360331`
- Symbol: `render/PassBegin` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scope: opaquePtr (rcx), target: constOpaquePtr (rdx), attachment: constOpaquePtr (r8), name: constOpaquePtr (r9)
- Returns: `void`

### `render.depthPassBegin`

Starts a pass that writes only depth. depth names the picture, operations says how it is loaded and stored, name is a text for graphics tools. Watch out: every pass needs its render.passEnd before the next one starts. Kiln's own way: Render.DrawSurface with a SurfacePass.

- Stable id: `0x00360332`
- Symbol: `render/DepthPassBegin` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scope: opaquePtr (rcx), depth: constOpaquePtr (rdx), operations: constOpaquePtr (r8), name: constOpaquePtr (r9)
- Returns: `void`

### `render.passEnd`

Ends the pass begun last with render.passBegin or render.depthPassBegin. Watch out: call it once for each pass. Kiln's own way: Render.DrawSurface ends its pass itself.

- Stable id: `0x00360333`
- Symbol: `render/PassEnd` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scope: opaquePtr (rcx)
- Returns: `void`

### `render.copyImage`

Copies a picture into another one on the graphics card. destinationState and sourceState are the states the two pictures are in, regions is the list of areas to copy. Watch out: it can't run inside a pass, and both pictures need pixels of the same size in bytes. Kiln's own way: RenderTexture.Capture and RenderTexture.CaptureWorld.

- Stable id: `0x00360334`
- Symbol: `render/CopyImage` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: commands: opaquePtr (rcx), destination: opaquePtr (rdx), destinationState: u8 (r8b), source: opaquePtr (r9), sourceState: u8 (stack0), regions: constOpaquePtr (stack1)
- Returns: `void`

### `render.mapVertices`

Returns memory for count vertices of the next draw. layout says how long a vertex is. Watch out: the memory belongs to this frame's scope; write it once and don't read it back, because it is slow to read. Kiln's own way: Render.CreateFaces for flat faces in the world.

- Stable id: `0x00360335`
- Symbol: `render/MapVertices` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scope: opaquePtr (rcx), layout: opaquePtr (rdx), count: s32 (r8d)
- Returns: `opaquePtr`

### `render.uploadRange`

Returns memory for data of this frame's draws and writes to range where the graphics card finds it. use is the number of the buffer's usage bit (the game mostly passes 4), bytes the size, options 16 bytes with the alignment (u64) first. Watch out: range is 0x30 bytes, and it is all zeros when there was no room. Kiln's own way: Render.DrawSurface with a SurfacePass.

- Stable id: `0x00360336`
- Symbol: `render/UploadRange` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scope: opaquePtr (rcx), range: opaquePtr (rdx), use: u8 (r8b), bytes: u64 (r9), options: constOpaquePtr (stack0)
- Returns: `opaquePtr`

### `render.descriptorSet`

Makes the set of pictures and buffers a draw reads, for this frame, and returns it. Watch out: a set is good for one frame only. Kiln's own way: Render.DrawSurface with a SurfacePass.

- Stable id: `0x00360337`
- Symbol: `render/DescriptorSet` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: graphics: opaquePtr (rcx), pool: opaquePtr (rdx), set: constOpaquePtr (r8)
- Returns: `opaquePtr`

### `render.bindingLayoutCreate`

Makes a layout for descriptor sets from {pointer to the entries, u64 count} and returns it. Watch out: make a layout once and keep it, and give it back with render.bindingLayoutRelease. Kiln's own way: Render.DrawSurface with a SurfacePass.

- Stable id: `0x00360338`
- Symbol: `render/BindingLayoutCreate` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: graphics: opaquePtr (rcx), entries: constOpaquePtr (rdx)
- Returns: `opaquePtr`

### `render.bindingLayoutRelease`

Gives a binding layout back. layout points to the pointer. Watch out: only when no frame uses it any more. Kiln's own way: Render.DrawSurface keeps its layouts itself.

- Stable id: `0x00360339`
- Symbol: `render/BindingLayoutRelease` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: graphics: opaquePtr (rcx), layout: opaquePtr (rdx)
- Returns: `void`

### `render.vertexLayoutCreate`

Makes a vertex layout from {pointer to the entries, u64 count} and returns it. Watch out: make a layout once and keep it, not in every frame. Kiln's own way: Render.CreateFaces for flat faces in the world.

- Stable id: `0x0036033a`
- Symbol: `render/VertexLayoutCreate` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: graphics: opaquePtr (rcx), entries: constOpaquePtr (rdx)
- Returns: `opaquePtr`

### `render.meshBuffer`

Finds the buffer of a range returned by render.uploadRange. The texture resolver uses a different table. The range belongs to the current frame.

- Stable id: `0x003603ea`
- Symbol: `render/MeshBuffer` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: range: constOpaquePtr (rcx)
- Returns: `opaquePtr`

### `render.meshLayoutCreate`

Creates a pipeline layout on the Vulkan backend from the frame renderer's layout record. Check the actual backend vtable before calling. Return a non-null result with render.meshObjectRelease.

- Stable id: `0x003603eb`
- Symbol: `render/MeshLayoutCreate` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: backend: opaquePtr (rcx), description: constOpaquePtr (rdx)
- Returns: `opaquePtr`

### `render.meshPipelineCreate`

Creates a graphics pipeline on the Vulkan backend. The pipeline description, program and fixed outputs must agree. Return a non-null result with render.meshObjectRelease.

- Stable id: `0x003603ec`
- Symbol: `render/MeshPipelineCreate` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: backend: opaquePtr (rcx), description: constOpaquePtr (rdx)
- Returns: `opaquePtr`

### `render.meshObjectRelease`

Drops a pipeline or pipeline layout reference under the graphics lock and clears its pointer. The game queues the last reference for deferred deletion. A binding layout has its own cache and needs render.bindingLayoutRelease.

- Stable id: `0x003603ed`
- Symbol: `render/MeshObjectRelease` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: graphics: opaquePtr (rcx), object: opaquePtr (rdx)
- Returns: `void`

### `render.frameStampsReset`

Clears the time stamps of the graphics work of an earlier frame, just before its frame slot is used again. The game has read them by then and the graphics card is done with them, so this is the moment to read them too. Kiln's own way: Render.ReadFrameCost.

- Stable id: `0x003603fe`
- Symbol: `render/FrameStampsReset` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: device: opaquePtr (rcx), pool: opaquePtr (rdx), first: u32 (r8d), count: u32 (r9d)
- Returns: `void`

### `render.graphClose`

The renderer is about to release the graph owner's last stock images and destroy its tables. The argument points to the owning slot. Observe the beginning to release graph images before the slot goes away. Never submit work or wait for a later frame here.

- Stable id: `0x003603ee`
- Symbol: `render/GraphClose` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: ownerSlot: opaquePtr (rcx)
- Returns: `void`

### `render.meshDepth`

Copies the current scene depth reference to a caller-owned pair of words. Check the active view, selector index, reference and texture before use. The result belongs to this frame.

- Stable id: `0x003603ef`
- Symbol: `render/MeshDepth` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: destination: opaquePtr (rcx), state: constOpaquePtr (rdx)
- Returns: `opaquePtr`

### `render.markerBegin`

Opens a named, timed section of the frame for graphics tools and returns marker. marker is memory of the caller's. Watch out: marker needs more than 0x900 bytes, and every section needs its render.markerEnd. Kiln's own way: none; Kiln has no call for graphics tools' sections.

- Stable id: `0x0036033b`
- Symbol: `render/MarkerBegin` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: marker: opaquePtr (rcx), commands: opaquePtr (rdx), name: constOpaquePtr (r8)
- Returns: `opaquePtr`

### `render.markerEnd`

Closes a section opened with render.markerBegin. Watch out: close the sections in the reverse order. Kiln's own way: none; Kiln has no call for graphics tools' sections.

- Stable id: `0x0036033c`
- Symbol: `render/MarkerEnd` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: marker: opaquePtr (rcx)
- Returns: `void`

### `render.importImage`

Makes a picture made outside the renderer usable in its passes. viewOut receives {pointer, u64 number} and is returned; it is all zeros when image is null. Watch out: the picture has to live as long as a frame uses it. Kiln's own way: Render.CreateTexture.

- Stable id: `0x0036033d`
- Symbol: `render/ImportImage` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: viewOut: sretPtr (rcx), graphics: opaquePtr (rdx), image: opaquePtr (r8), format: u8 (r9b), flags: u64 (stack0)
- Returns: `opaquePtr`

### `render.downloadCreate`

Makes a buffer that brings pictures back from the graphics card to memory and returns it. description holds a u8 at 0, a pointer at 8 and a u64 count at 0x10. Watch out: whoever makes one gives it back with render.downloadDestroy. Kiln's own way: RenderTexture.ReadPixels and RenderTexture.TryReadPixels.

- Stable id: `0x0036033e`
- Symbol: `render/DownloadCreate` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: allocator: opaquePtr (rcx), description: constOpaquePtr (rdx)
- Returns: `opaquePtr`

### `render.downloadImage`

Records the copy of a picture into a download buffer and returns resultOut ({u8 code, 0 when it worked, u32 at 4}). region is 0x28 bytes, tag 16 bytes that come back with the finished picture. Watch out: the pixels are there only frames later, take them with render.downloadPop. Kiln's own way: RenderTexture.Capture with readBack and RenderTexture.ReadPixels.

- Stable id: `0x0036033f`
- Symbol: `render/DownloadImage` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scope: opaquePtr (rcx), resultOut: opaquePtr (rdx), download: opaquePtr (r8), image: constOpaquePtr (r9), region: constOpaquePtr (stack0), tag: constOpaquePtr (stack1)
- Returns: `opaquePtr`

### `render.downloadPop`

Takes the next finished download out of the buffer into resultOut; false while there is none. Watch out: ask once a frame, never in a loop that waits. Kiln's own way: RenderTexture.PixelsReady and RenderTexture.TryReadPixels.

- Stable id: `0x00360340`
- Symbol: `render/DownloadPop` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: resultOut: opaquePtr (rcx), download: opaquePtr (rdx)
- Returns: `bool`

### `render.downloadDestroy`

Destroys a download buffer. download points to the pointer. Watch out: take what is finished out of it first, the rest is lost. Kiln's own way: RenderTexture.Dispose for a texture of Kiln's.

- Stable id: `0x00360341`
- Symbol: `render/DownloadDestroy` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: download: opaquePtr (rcx)
- Returns: `void`

### `render.shaderModuleCreate`

Makes a shader module from SPIR-V code. code is {pointer to the u32 words, u64 number of bytes}, moduleOut receives the module. It returns 0 when it worked, else a code; without words it returns 0 and makes nothing. Watch out: the game makes its shaders while it starts, much of that before a mod's code runs. Kiln's own way: Render.OverrideSurface and Render.DrawSurface.

- Stable id: `0x00360342`
- Symbol: `render/ShaderModuleCreate` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: device: opaquePtr (rcx), moduleOut: opaquePtr (rdx), code: constOpaquePtr (r8)
- Returns: `u8`

### `render.pipelineShaderCreate`

Makes the shader of a compute pipeline from SPIR-V code and returns it, null when it failed. description holds the name at 0, the pointer to the words at 0x10 and the number of bytes at 0x18. Watch out: the game makes its shaders while it starts, much of that before a mod's code runs. Kiln's own way: Render.OverrideSurface and Render.DrawSurface.

- Stable id: `0x00360343`
- Symbol: `render/PipelineShaderCreate` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: graphics: opaquePtr (rcx), description: constOpaquePtr (rdx)
- Returns: `opaquePtr`

### `render.memoryAllocate`

Takes memory from the renderer's pool, and never from anywhere else, and returns it; null when the pool is full. bytes is the size, alignment a power of two, options one byte. Watch out: it runs thousands of times a second on every thread, so a C# hook here slows the whole game down, and an override has to hand out memory the game can give back to the same pool. Kiln's own way: none; Kiln has no call for the game's memory pools.

- Stable id: `0x00360344`
- Symbol: `render/MemoryAllocateStrict` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: allocator: opaquePtr (rcx), bytes: u64 (rdx), alignment: u64 (r8), options: constOpaquePtr (r9)
- Returns: `opaquePtr`

### `build.tlsfAllocate`

Takes memory from a pool allocator, writes {pointer, two words} to resultOut and returns it. bytes is the size, alignment a power of two; flag 8 asks for zeroed memory. A full pool takes general memory, unless flag 4 says the request may fail (the answer is then empty) or flag 2 keeps it to this pool. Watch out: it runs thousands of times a second on every thread, so a C# hook here slows the whole game down; it calls itself once when it takes general memory, and the game ends when a request that may not fail finds none. Kiln's own way: none; Kiln has no call for the game's memory pools.

- Stable id: `0x00360345`
- Symbol: `build/TlsfAllocatorAllocInternal` (both, any, win64)
- Stability: service; capability: `-`
- Parameters: self: opaquePtr (rcx), resultOut: opaquePtr (rdx), bytes: u64 (r8), alignment: u64 (r9), flags: u8 (stack0), b: u8 (stack1)
- Returns: `opaquePtr`

### `core.taskSystemCreate`

Makes the pool of task queues and returns it. The number of queues is a u32 at 0x20 of the description (32). Watch out: it runs once, when the game starts, and that is before most mods are loaded. Kiln's own way: none; Kiln has no call for the game's task system.

- Stable id: `0x00360346`
- Symbol: `core/TaskSystemCreate` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: allocator: opaquePtr (rcx), description: opaquePtr (rdx)
- Returns: `opaquePtr`

### `ui.meshAllocate`

Takes room for vertices and indices of this frame's interface drawing, writes it to meshOut and returns false when there is none left. One mesh holds at most 65536 vertices, because its indices are u16. Watch out: the room is good for this frame only; hand it in with ui.meshSubmit. Kiln's own way: UiDraw and RenderFrameEvent's Draw.

- Stable id: `0x00360347`
- Symbol: `ui/MeshAllocate` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: meshOut: opaquePtr (rcx), renderer: opaquePtr (rdx), vertices: u64 (r8), indices: u64 (r9)
- Returns: `bool`

### `ui.meshSubmit`

Draws a mesh filled after ui.meshAllocate. Watch out: hand each mesh in once, in the frame it was made in. Kiln's own way: UiDraw and RenderFrameEvent's Draw.

- Stable id: `0x00360348`
- Symbol: `ui/MeshSubmit` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: renderer: opaquePtr (rcx), mesh: constOpaquePtr (rdx)
- Returns: `void`

### `ui.opacityPop`

Takes back the opacity set last with ui.opacityPush, so the drawing that follows on uiContext has the opacity from before. Watch out: each push needs exactly one pop in the same draw, and a pop without a push takes away an opacity of the game's. Kiln's own way: Ui.Window and UiDraw.

- Stable id: `0x00360349`
- Symbol: `ui/OpacityPop` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: uiContext: opaquePtr (rcx)
- Returns: `void`

### `ui.clipPop`

Takes back the clip rectangle set last with ui.clipPush, so the drawing that follows on uiContext is cut to the rectangle from before. Watch out: each push needs exactly one pop in the same draw, and a pop without a push takes away a rectangle of the game's. Kiln's own way: Map.AddLayer and UiDraw.

- Stable id: `0x0036034a`
- Symbol: `ui/ClipPop` (client, clientMain, win64)
- Stability: service; capability: `-`
- Parameters: uiContext: opaquePtr (rcx)
- Returns: `void`

### `world.actorRotation`

The game's program actor_rotation: it turns actors, a gliding player's steering among them. Listed for the named calls inside it.

- Stable id: `0x00360406`
- Symbol: `world/ActorRotationSystem` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `world.actorRotation#gliderItem` | Actor Rotation: Glider Item Lookup | `content.itemRegistryFind` | both | `world/ActorRotationSystem.GliderItemCall` | Looks up the item of the glider the actor is turning with. |

### `items.areaDepositTrigger`

The game's program area_deposit_trigger: it starts the deposit of a station into the chests around it. Listed for the named calls inside it.

- Stable id: `0x00360407`
- Symbol: `items/AreaDepositTriggerSystem` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `items.areaDepositTrigger#depositEvents` | Area Deposit Trigger: Deposit Events | `world.collectEvents` | both | `items/AreaDepositTriggerSystem.DepositEventsCall` | Collects the area deposit events. |
| `items.areaDepositTrigger#stationProp` | Area Deposit Trigger: Station Prop Lookup | `world.entityRecord` | both | `items/AreaDepositTriggerSystem.StationPropCall` | Looks up the depositing station's prop. |

### `players.controlLocomotion`

The game's program player_control_locomotion: it runs a player's movement from their input, gliding among it. Listed for the named calls inside it.

- Stable id: `0x00360408`
- Symbol: `players/ControlLocomotionSystem` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `players.controlLocomotion#glidingCheck` | Control Locomotion: Gliding Check | `combat.actorStateTest` | both | `players/ControlLocomotionSystem.GlidingCheckCall` | Whether the player is gliding, before the dive is handled. |
| `players.controlLocomotion#firstGlideRoll` | Control Locomotion: Glide Roll Start (First Place) | `abilities.triggerSequence` | both | `players/ControlLocomotionSystem.FirstGlideRollCall` | The first of the two places that start the glide roll. |
| `players.controlLocomotion#secondGlideRoll` | Control Locomotion: Glide Roll Start (Second Place) | `abilities.triggerSequence` | both | `players/ControlLocomotionSystem.SecondGlideRollCall` | The second of the two places that start the glide roll. |

### `world.locomotionImpulse`

The game's program locomotion_impulse: it applies the pushes waiting on a body. Listed for the named calls inside it.

- Stable id: `0x00360409`
- Symbol: `world/LocomotionImpulseSystem` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `world.locomotionImpulse#firstRow` | Locomotion Impulse: First Row | `world.iterNext` | both | `world/LocomotionImpulseSystem.FirstRowCall` | Asks for the first row before the loop. |
| `world.locomotionImpulse#nextRow` | Locomotion Impulse: Next Row | `world.iterNext` | both | `world/LocomotionImpulseSystem.NextRowCall` | Asks for the next row at the end of the loop. |

### `items.lootSourceInventory`

Looks up the inventory loot comes out of and returns it, or null. Listed so that a named call to it can be wrapped.

- Stable id: `0x0036040a`
- Symbol: `items/LootSourceInventory` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: context: opaquePtr (rcx), source: opaquePtr (rdx), reader: opaquePtr (r8)
- Returns: `opaquePtr`

### `render.bufferFill`

Fills size bytes of a graphics buffer from offset with a 32-bit value, inside a command scope.

- Stable id: `0x0036040b`
- Symbol: `render/BufferFill` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scope: opaquePtr (rcx), buffer: opaquePtr (rdx), offset: u64 (r8), size: u64 (r9), value: u32 (stack0)
- Returns: `void`

### `render.cullPixelScale`

Works out, from a view's matrix and its target's size (two u32, width first), the scale the culling uses, times factor.

- Stable id: `0x0036040c`
- Symbol: `render/CullPixelScale` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: matrix: constOpaquePtr (rcx), targetSize: u64 (rdx), factor: f32 (xmm2)
- Returns: `f32`

### `render.cullViewCopy`

Copies a culling view's 0x60 bytes from view to viewOut.

- Stable id: `0x0036040d`
- Symbol: `render/CullViewCopy` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: viewOut: opaquePtr (rcx), view: opaquePtr (rdx), arg2: u64 (r8), arg3: u64 (r9)
- Returns: `opaquePtr`

### `render.sceneInstanceTransform`

The render scene's way to render.instanceTransform: it passes scene's renderer and no teleport on. handles and transforms are slices {pointer, count}.

- Stable id: `0x0036040e`
- Symbol: `body/InstanceSetTransformsThunk` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: scene: opaquePtr (rcx), handles: constOpaquePtr (rdx), transforms: constOpaquePtr (r8)
- Returns: `void`

### `render.matrixClear`

Writes zero over the 64 bytes of a matrix and returns it.

- Stable id: `0x0036040f`
- Symbol: `render/MatrixClear` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: matrixOut: opaquePtr (rcx)
- Returns: `opaquePtr`

### `render.vfxPass`

Records one pass of the effects into a command scope.

- Stable id: `0x00360410`
- Symbol: `render/VfxPass` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scope: opaquePtr (rcx), state: opaquePtr (rdx), description: opaquePtr (r8)
- Returns: `opaquePtr`

### `client.inputDigital`

Builds the buttons of the local player's input for a frame into input. Twelve arguments; only the first is known.

- Stable id: `0x00360411`
- Symbol: `client/InputDigital` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: input: opaquePtr (rcx), arg1: u64 (rdx), arg2: u64 (r8), arg3: u64 (r9), arg4: u64 (stack0), arg5: u64 (stack1), arg6: u64 (stack2), mode: u64 (stack3), arg8: u64 (stack4), arg9: u64 (stack5), arg10: u64 (stack6), arg11: u64 (stack7)
- Returns: `u64`

### `players.isLocalPlayer`

Whether the player number is the one of the player at this machine.

- Stable id: `0x00360412`
- Symbol: `IsLocalPlayer` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: player: u32 (ecx), localPlayers: constOpaquePtr (rdx)
- Returns: `bool`

### `combat.graphNodeEval`

Evaluates one node of an animation graph into context. False when the node cannot be read.

- Stable id: `0x00360413`
- Symbol: `combat/GraphNodeEval` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: node: u32 (ecx), context: opaquePtr (rdx)
- Returns: `bool`

### `render.perspectiveProjection`

Builds a perspective projection matrix into projectionOut and returns it.

- Stable id: `0x00360414`
- Symbol: `render/PerspectiveProjection` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: projectionOut: opaquePtr (rcx), viewAngle: f32 (xmm1), aspect: f32 (xmm2), nearDistance: f32 (xmm3), farDistance: f32 (stack0)
- Returns: `opaquePtr`

### `build.voxelReadBatch`

Reads a slice of voxel regions {pointer, count} from a voxel grid.

- Stable id: `0x00360415`
- Symbol: `build/VoxelReadBatch` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: regions: opaquePtr (rcx), grid: opaquePtr (rdx)
- Returns: `u8`

### `render.sceneMesher`

Runs the terrain mesher for a frame, around the focus point. Has one caller.

- Stable id: `0x00360416`
- Symbol: `render/SceneMesher` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: mesher: opaquePtr (rcx), focus: constOpaquePtr (rdx), parameters: opaquePtr (r8), arg3: u64 (r9)
- Returns: `opaquePtr`

### `render.brickFocus`

Updates where the voxel world's fine detail is centred. Has one caller.

- Stable id: `0x00360417`
- Symbol: `render/BrickFocus` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: arg0: opaquePtr (rcx), arg1: opaquePtr (rdx), focus: opaquePtr (r8)
- Returns: `opaquePtr`

### `render.waterRaster`

Records the water raster pass. Has one caller.

- Stable id: `0x00360418`
- Symbol: `render/WaterRaster` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scope: opaquePtr (rcx), object: opaquePtr (rdx), description: opaquePtr (r8)
- Returns: `opaquePtr`

### `render.preWater`

Records the pass drawn before the water. Has one caller.

- Stable id: `0x00360419`
- Symbol: `render/PreWater` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scope: opaquePtr (rcx), object: opaquePtr (rdx), description: opaquePtr (r8)
- Returns: `opaquePtr`

### `render.glowPre`

Records the preparation of the glow. Has one caller.

- Stable id: `0x0036041a`
- Symbol: `render/GlowPre` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scope: opaquePtr (rcx), object: opaquePtr (rdx), description: opaquePtr (r8)
- Returns: `opaquePtr`

### `render.veinProcess`

Processes the terrain mesher's surface after it has run. Has one caller.

- Stable id: `0x0036041b`
- Symbol: `render/VeinProcess` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: mesher: opaquePtr (rcx)
- Returns: `void`

### `render.hideThreshold`

The threshold below which the renderer hides an instance. Has one caller.

- Stable id: `0x0036041c`
- Symbol: `render/HideThreshold` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `f32`

### `render.viewCulling`

Sets up the culling of a frame's views. Listed for the named calls inside it.

- Stable id: `0x0036041d`
- Symbol: `render/ViewCulling` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `render.viewCulling#cameraPixelScale` | View Culling Setup: Camera Pixel Scale | `render.cullPixelScale` | client | `render/ViewCulling.CameraPixelScaleCall` | Works out the culling scale for the camera view. |
| `render.viewCulling#subViewCopy` | View Culling Setup: Sub View Copy | `render.cullViewCopy` | client | `render/ViewCulling.SubViewCopyCall` | Copies a culling sub view's camera into the list of views. |

### `render.sceneDraw`

Draws a view's scene for a frame. Listed for the named calls inside it.

- Stable id: `0x0036041e`
- Symbol: `preview/SceneRender` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `render.sceneDraw#instanceStage` | Scene Draw: Instance Stage | `render.instanceStage` | client | `preview/SceneRender.InstanceStageCall` | Prepares the scene's model instances for this view. |
| `render.sceneDraw#sceneProjection` | Scene Draw: Scene Projection | `render.projectionMatrix` | client | `preview/SceneRender.SceneProjectionCall` | Builds a projection matrix for the frame being drawn. |
| `render.sceneDraw#firstEffectPass` | Scene Draw: First Effect Pass | `render.vfxPass` | client | `preview/SceneRender.FirstEffectPassCall` | Records the first of the three effect passes. |
| `render.sceneDraw#secondEffectPass` | Scene Draw: Second Effect Pass | `render.vfxPass` | client | `preview/SceneRender.SecondEffectPassCall` | Records the second of the three effect passes. |
| `render.sceneDraw#thirdEffectPass` | Scene Draw: Third Effect Pass | `render.vfxPass` | client | `preview/SceneRender.ThirdEffectPassCall` | Records the third of the three effect passes. |

### `vfx.effectTick`

Steps the effects for a frame's view. Has one caller.

- Stable id: `0x0036041f`
- Symbol: `vfx/EffectTick` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: out: opaquePtr (rcx), viewPart: opaquePtr (rdx), scope: opaquePtr (r8), viewParameters: opaquePtr (r9)
- Returns: `opaquePtr`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `vfx.effectTick#tableReset` | Effect Frame Tick: Table Reset | `render.bufferFill` | client | `vfx/EffectTick.TableResetCall` | Fills an effect table's buffer with 0xFFFFFFFF before it is written. |

### `render.viewSetup`

Builds a view's projection for a frame. Listed for the named calls inside it.

- Stable id: `0x00360420`
- Symbol: `render/ViewSetup` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `render.viewSetup#projectionClear` | View Projection Setup: Projection Clear | `render.matrixClear` | client | `render/ViewSetup.ProjectionClearCall` | Clears the frame's projection matrix before it is built. |
| `render.viewSetup#cameraProjection` | View Projection Setup: Camera Projection | `render.projectionMatrix` | client | `render/ViewSetup.CameraProjectionCall` | Builds the camera's projection matrix. |

### `build.voxelMeshJob`

The job that meshes voxels. Listed for the named calls inside it.

- Stable id: `0x00360421`
- Symbol: `build/VoxelMeshJob` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `build.voxelMeshJob#regionRead` | Voxel Mesh Job: Region Read | `build.voxelReadBatch` | client | `build/VoxelMeshJob.RegionReadCall` | Reads the voxel regions a mesh is built from: the first of two places. |

### `client.cursorEntity`

The game's program client_cursor_entity. Listed for the named calls inside it.

- Stable id: `0x00360422`
- Symbol: `client/CursorEntitySystem` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `client.cursorEntity#rowsBegin` | Cursor Entity System: Rows Begin | `world.iterBegin` | client | `client/CursorEntitySystem.RowsBeginCall` | Starts the walk over the program's rows. |

### `client.interactionToggle`

The game's program client_interaction_toggle_new. Listed for the named calls inside it.

- Stable id: `0x00360423`
- Symbol: `client/InteractionToggleSystem` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `client.interactionToggle#rowsBegin` | Interaction Toggle System: Rows Begin | `world.iterBegin` | client | `client/InteractionToggleSystem.RowsBeginCall` | Starts the walk over the program's rows. |

### `camera.playerTransform`

The game's program player_camera_transform. Listed for the named calls inside it.

- Stable id: `0x00360424`
- Symbol: `camera/PlayerCameraSystem` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `camera.playerTransform#firstRow` | Player Camera System: First Row | `world.iterNext` | client | `camera/PlayerCameraSystem.FirstRowCall` | Asks for the first row before the loop. |
| `camera.playerTransform#localPlayerCheck` | Player Camera System: Local Player Check | `players.isLocalPlayer` | client | `camera/PlayerCameraSystem.LocalPlayerCheckCall` | Whether the row's player is the one at this machine. |
| `camera.playerTransform#cameraView` | Player Camera System: Camera View | `camera.transform` | client | `camera/PlayerCameraSystem.CameraViewCall` | Works out where the player's camera is. |
| `camera.playerTransform#nextRow` | Player Camera System: Next Row | `world.iterNext` | client | `camera/PlayerCameraSystem.NextRowCall` | Asks for the next row at the end of the loop. |

### `players.useInteraction`

The part of the player system that carries out a use of something in the world. Listed for the named calls inside it.

- Stable id: `0x00360425`
- Symbol: `players/UseInteraction` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `players.useInteraction#useEvent` | Player Use Interaction: Use Event | `gameplay.emitEvent` | client | `players/UseInteraction.UseEventCall` | Sends the event of the use. |

### `combat.rangedAimSnap`

The game's program server_player_ranged_weapon_aim_snap. Listed for the named calls inside it.

- Stable id: `0x00360426`
- Symbol: `combat/RangedAimSnapSystem` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `combat.rangedAimSnap#aimProjection` | Ranged Aim Snap System: Aim Projection | `render.perspectiveProjection` | client | `combat/RangedAimSnapSystem.AimProjectionCall` | Builds the projection the aim snap works with. |

### `world.renderTransformLerp`

The game's program lerp_render_transform. Listed for the named calls inside it.

- Stable id: `0x00360427`
- Symbol: `world/LerpRenderTransformSystem` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `world.renderTransformLerp#rowsBegin` | Render Transform Smoothing: Rows Begin | `world.iterBegin` | client | `world/LerpRenderTransformSystem.RowsBeginCall` | Starts the walk over the program's rows. |

### `visuals.moveModel`

The game's program move_model. Listed for the named calls inside it.

- Stable id: `0x00360428`
- Symbol: `visuals/MoveModelSystem` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `visuals.moveModel#modelTransform` | Model Movement System: Model Transform | `render.sceneInstanceTransform` | client | `visuals/MoveModelSystem.ModelTransformCall` | Writes a moved model's transform to the render scene. |

### `visuals.renderTransform`

The game's program render_transform. Listed for the named calls inside it.

- Stable id: `0x00360429`
- Symbol: `visuals/RenderTransformSystem` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `visuals.renderTransform#rowsBegin` | Render Transform System: Rows Begin | `world.iterBegin` | client | `visuals/RenderTransformSystem.RowsBeginCall` | Starts the walk over the program's rows. |

### `visuals.staticRenderModel`

The game's program static_render_model. Listed for the named calls inside it.

- Stable id: `0x0036042a`
- Symbol: `visuals/StaticRenderModelSystem` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `visuals.staticRenderModel#firstRow` | Static Render Model System: First Row | `world.iterNext` | client | `visuals/StaticRenderModelSystem.FirstRowCall` | Asks for the first row before the loop. |
| `visuals.staticRenderModel#nextRow` | Static Render Model System: Next Row | `world.iterNext` | client | `visuals/StaticRenderModelSystem.NextRowCall` | Asks for the next row at the end of the loop. |

### `ui.possibleInteractions`

The game's program ui_possible_interactions. Listed for the named calls inside it.

- Stable id: `0x0036042b`
- Symbol: `ui/PossibleInteractionsSystem` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.possibleInteractions#rowsBegin` | Possible Interactions System: Rows Begin | `world.iterBegin` | client | `ui/PossibleInteractionsSystem.RowsBeginCall` | Starts the walk over the program's rows. |

### `visuals.animationPose`

The game's program update_animation_graph_pose_2. Listed for the named calls inside it.

- Stable id: `0x0036042c`
- Symbol: `visuals/AnimationPoseSystem` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `visuals.animationPose#poseSubmit` | Animation Pose System: Pose Submit | `render.skeletonSubmit` | client | `visuals/AnimationPoseSystem.PoseSubmitCall` | Sends an entity's finished pose to the renderer. |

### `ui.dataUpdate`

The game's program update_ui_data. Listed for the named calls inside it.

- Stable id: `0x0036042d`
- Symbol: `ui/UpdateDataSystem` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.dataUpdate#rowsBegin` | UI Data System: Rows Begin | `world.iterBegin` | client | `ui/UpdateDataSystem.RowsBeginCall` | Starts the walk over the program's rows. |

### `client.inputSample`

Takes the local player's input for a frame. Listed for the named calls inside it.

- Stable id: `0x0036042e`
- Symbol: `client/InputSample` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `client.inputSample#digitalInput` | Input Sample: Button Input | `client.inputDigital` | client | `client/InputSample.DigitalInputCall` | Builds the buttons of the frame's input. |

### `ui.entityScreenMarkers`

Places the markers drawn over entities on the screen. Listed for the named calls inside it.

- Stable id: `0x0036042f`
- Symbol: `ui/EntityScreenMarkers` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.entityScreenMarkers#markerProjection` | Entity Screen Markers: Marker Projection | `render.perspectiveProjection` | client | `ui/EntityScreenMarkers.MarkerProjectionCall` | Builds the projection the markers are placed with. |

### `render.graphFrameView`

Prepares a view's camera numbers for the render graph. Listed for the named calls inside it.

- Stable id: `0x00360430`
- Symbol: `render/GraphFrameView` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `render.graphFrameView#viewProjection` | Frame Graph View: View Projection | `render.perspectiveProjection` | client | `render/GraphFrameView.ViewProjectionCall` | Builds the view's projection for the render graph. |

### `camera.viewRecordRefresh`

Refreshes a view's camera record. Listed for the named calls inside it.

- Stable id: `0x00360431`
- Symbol: `camera/ViewRecordRefresh` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `camera.viewRecordRefresh#projection` | View Record Refresh: Projection | `render.perspectiveProjection` | client | `camera/ViewRecordRefresh.ProjectionCall` | Builds the record's projection. |

### `camera.viewRecordRead`

Reads a view's camera record into a copy. Listed for the named calls inside it.

- Stable id: `0x00360432`
- Symbol: `camera/ViewRecordRead` (client, any, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `camera.viewRecordRead#projection` | View Record Read: Projection | `render.perspectiveProjection` | client | `camera/ViewRecordRead.ProjectionCall` | Builds the copy's projection. |

### `ui.airborneHints`

Draws the key hints shown in the air. Listed for the named calls inside it.

- Stable id: `0x00360433`
- Symbol: `ui/AirborneHints` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.airborneHints#cancelHint` | Airborne Action Hints: Cancel Hint | `ui.hintRow` | client | `ui/AirborneHints.CancelHintCall` | Draws the second of the four key hints: cancel. |

### `ui.collectionMenu`

Draws the Collection Menu. Listed for the named calls inside it.

- Stable id: `0x00360434`
- Symbol: `ui/CollectionMenu` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.collectionMenu#hintBar` | Collection Menu: Hint Bar | `ui.actionHints` | client | `ui/CollectionMenu.HintBarCall` | Draws the window's key hints. |

### `ui.survivalMeters`

Draws the survival meters and their warnings. Listed for the named calls inside it.

- Stable id: `0x00360435`
- Symbol: `ui/SurvivalMeters` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.survivalMeters#shroudTimer` | Survival Meters: Shroud Timer | `ui.hudShroudTimer` | client | `ui/SurvivalMeters.ShroudTimerCall` | Draws the Shroud timer: the first of the two places. |
| `ui.survivalMeters#shroudMessage` | Survival Meters: Draw the message below the timer | `ui.hudShroudMessage` | client | `ui/SurvivalMeters.ShroudMessageCall` | Draw the message below the timer. |

### `ui.itemDetailFooter`

Draws the bottom area of an item's details. Listed for the named calls inside it.

- Stable id: `0x00360436`
- Symbol: `ui/ItemDetailFooter` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.itemDetailFooter#hintBar` | Item Detail Footer: Hint Bar | `ui.actionHints` | client | `ui/ItemDetailFooter.HintBarCall` | Draws the window's key hints. |

### `ui.travelPrompt`

Draws the prompt of a fast travel, with why it is refused. Listed for the named calls inside it.

- Stable id: `0x00360437`
- Symbol: `ui/TravelPrompt` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.travelPrompt#travelCheck` | Travel Prompt: Travel Check | `players.travelRefusal` | client | `ui/TravelPrompt.TravelCheckCall` | Whether the player may fast travel now. |

### `ui.loreMenu`

Draws the lore menu. Listed for the named calls inside it.

- Stable id: `0x00360438`
- Symbol: `ui/LoreMenu` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.loreMenu#hintBar` | Lore Menu: Hint Bar | `ui.actionHints` | client | `ui/LoreMenu.HintBarCall` | Draws the window's key hints. |

### `ui.mainMenu`

Draws the main menu before a game. Listed for the named calls inside it.

- Stable id: `0x00360439`
- Symbol: `ui/PregameMainMenu` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.mainMenu#playEntry` | Main Menu: Play Entry | `ui.mainMenuEntry` | client | `ui/PregameMainMenu.PlayEntryCall` | Draws the main menu's Play entry. |

### `ui.mapControlHints`

Draws the control hints at the bottom of the map. Listed for the named calls inside it.

- Stable id: `0x0036043a`
- Symbol: `ui/MapControlHints` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.mapControlHints#travelCheck` | Map Control Hints: Travel Check | `players.travelRefusal` | client | `ui/MapControlHints.TravelCheckCall` | Whether the player may fast travel now. |

### `ui.mapTravelNote`

Draws the map menu's note about fast travel. Listed for the named calls inside it.

- Stable id: `0x0036043b`
- Symbol: `ui/MapTravelNote` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.mapTravelNote#travelCheck` | Map Travel Note: Travel Check | `players.travelRefusal` | client | `ui/MapTravelNote.TravelCheckCall` | Whether the player may fast travel now. |

### `ui.materialCatalog`

Draws the material catalog. Listed for the named calls inside it.

- Stable id: `0x0036043c`
- Symbol: `ui/MaterialCatalog` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.materialCatalog#hintBar` | Material Catalog: Hint Bar | `ui.actionHints` | client | `ui/MaterialCatalog.HintBarCall` | Draws the window's key hints. |

### `ui.playSelectMenu`

Draws the menu in which a game is picked. Listed for the named calls inside it.

- Stable id: `0x0036043d`
- Symbol: `ui/PlaySelectMenu` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.playSelectMenu#tileFocus` | Play Menu: Tile Focus Group | `ui.focusGroupBegin` | client | `ui/PlaySelectMenu.TileFocusCall` | Starts the focus group of the tiles. |
| `ui.playSelectMenu#tileRow` | Play Menu: Space Between Tiles | `ui.tileRowBegin` | client | `ui/PlaySelectMenu.TileRowCall` | Opens the row containing Start and Join. |
| `ui.playSelectMenu#tileSize` | Play Menu: Tile Size | `ui.frameSetSize` | client | `ui/PlaySelectMenu.TileSizeCall` | Sets the size of the tile the game calls sessionStarterTile. |
| `ui.playSelectMenu#joinTileSize` | Play Menu: Join Tile Size | `ui.frameSetSize` | client | `ui/PlaySelectMenu.JoinTileSizeCall` | Sets the size of the Join tile. |
| `ui.playSelectMenu#sessionStarterTile` | Play Menu: Session Starter Tile | `ui.uiScopeOpen` | client | `ui/PlaySelectMenu.SessionStarterTileCall` | Opens the box of the tile the game calls sessionStarterTile. |

### `ui.savedWorldInspector`

Draws the window with a saved world's details. Listed for the named calls inside it.

- Stable id: `0x0036043e`
- Symbol: `ui/SavedWorldInspector` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.savedWorldInspector#hintBar` | Saved World Inspector: Hint Bar | `ui.actionHints` | client | `ui/SavedWorldInspector.HintBarCall` | Draws the window's key hints. |

### `ui.textInputDialog`

Draws the dialog that asks for a text (0 open, 1 cancel, 2 confirm). Also lists the named calls inside it.

- Stable id: `0x0036043f`
- Symbol: `ui/TextInputDialog` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: desc: opaquePtr (rcx)
- Returns: `s32`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.textInputDialog#titleText` | Text Input Dialog: Title | `ui.nativeTextLine` | client | `ui/TextInputDialog.TitleTextCall` | Builds the title above the input field. |
| `ui.textInputDialog#emptyHint` | Text Input Dialog: Empty Field Hint | `ui.nativeTextLine` | client | `ui/TextInputDialog.EmptyHintCall` | Builds the hint shown when the input field is empty. |
| `ui.textInputDialog#messageLine` | Text Input Dialog: Message Line | `ui.nativeTextLine` | client | `ui/TextInputDialog.MessageLineCall` | Builds each line of the dialog message inside the line loop. |
| `ui.textInputDialog#firstFieldState` | Text Input Dialog: First Field State | `chat.textInputState` | client | `ui/TextInputDialog.FirstFieldStateCall` | Fetches the text field's state, the first of five places in the dialog that do. |
| `ui.textInputDialog#secondFieldState` | Text Input Dialog: Second Field State | `chat.textInputState` | client | `ui/TextInputDialog.SecondFieldStateCall` | Fetches the text field's state, the second of five places in the dialog that do. |
| `ui.textInputDialog#thirdFieldState` | Text Input Dialog: Third Field State | `chat.textInputState` | client | `ui/TextInputDialog.ThirdFieldStateCall` | Fetches the text field's state, the third of five places in the dialog that do. |
| `ui.textInputDialog#buttonRowEnd` | Text Input Dialog: Button Row End | `ui.uiScopeClose` | client | `ui/TextInputDialog.ButtonRowEndCall` | Closes the row of the dialog's buttons. |
| `ui.textInputDialog#fourthFieldState` | Text Input Dialog: Fourth Field State | `chat.textInputState` | client | `ui/TextInputDialog.FourthFieldStateCall` | Fetches the text field's state, the fourth of five places in the dialog that do. |
| `ui.textInputDialog#fifthFieldState` | Text Input Dialog: Fifth Field State | `chat.textInputState` | client | `ui/TextInputDialog.FifthFieldStateCall` | Fetches the text field's state, the fifth of five places in the dialog that do. |

### `players.localTravelRefusal`

Whether the player at this machine may fast travel now. Listed for the named calls inside it.

- Stable id: `0x00360440`
- Symbol: `players/LocalTravelRefusal` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `players.localTravelRefusal#travelCheck` | Local Travel Refusal: Travel Check | `players.travelRefusal` | client | `players/LocalTravelRefusal.TravelCheckCall` | Whether the player may fast travel now. |

### `world.travelChecks`

Scope anchor for the two places in the player system where a travel request is judged. Kiln's own way: PlayerRules.TravelFromShroud and the other travel rules.

- Stable id: `0x00360384`
- Symbol: `world/TravelGateRet` (both, jobWorker, win64)
- Stability: internal; capability: `world.travel_rules`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `gate` | `world/TravelGateRet` | observe (mutates memory) | yes | `world.travel_rules` | frameBase:opaquePtr (rbp), programCtx:opaquePtr (rsi) | - |
| `stateTest` | `world/TravelStateTest` | modify | yes | `world.travel_rules.glide` | mayStart:u8 (al), frameBase:opaquePtr (rbp), programCtx:opaquePtr (rsi) | mayStart:u8 (al) |

### `world.travelCasts`

Scope anchor for the three places in the player system where a travel request is read, started and left. Kiln's own way: Teleport.Cast and TeleportCastEvent.

- Stable id: `0x00360385`
- Symbol: `world/TravelAsk` (both, jobWorker, win64)
- Stability: internal; capability: `world.travel_casts`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `ask` | `world/TravelAsk` | observe (mutates memory) | yes | `world.travel_casts` | input:opaquePtr (rdi), control:opaquePtr (r13), programCtx:opaquePtr (rsi) | - |
| `started` | `world/TravelStarted` | observe | yes | `world.travel_casts` | input:opaquePtr (rdi), programCtx:opaquePtr (rsi) | - |
| `passEnd` | `world/TravelPassEnd` | observe (mutates memory) | yes | `world.travel_casts` | frameBase:opaquePtr (rbp) | - |

### `client.cursor`

The game's program client_cursor. Listed for the named calls inside it.

- Stable id: `0x00360474`
- Symbol: `client/CursorSystem` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `client.cursor#rowsBegin` | Cursor System: Rows Begin | `world.iterBegin` | client | `client/CursorSystem.RowsBeginCall` | Starts the walk over the program's rows. |

### `items.actionbarSetup`

The game's program setup_actionbar. Listed for the named calls inside it.

- Stable id: `0x00360475`
- Symbol: `items/ActionbarSetupSystem` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `items.actionbarSetup#rowsBegin` | Action Bar Setup System: Rows Begin | `world.iterBegin` | both | `items/ActionbarSetupSystem.RowsBeginCall` | Starts the walk over the program's rows. |

### `visuals.collectionModels`

The game's program render_collection_models. Listed for the named calls inside it.

- Stable id: `0x00360476`
- Symbol: `visuals/CollectionModelsSystem` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `visuals.collectionModels#rowsBegin` | Collection Models System: Rows Begin | `world.iterBegin` | client | `visuals/CollectionModelsSystem.RowsBeginCall` | Starts the walk over the program's rows. |

### `items.inventorySetup`

The game's program inventory_setup. Listed for the named calls inside it.

- Stable id: `0x00360477`
- Symbol: `items/InventorySetupSystem` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `items.inventorySetup#rowsBegin` | Inventory Setup System: Rows Begin | `world.iterBegin` | both | `items/InventorySetupSystem.RowsBeginCall` | Starts the walk over the program's rows. |

### `items.inventorySetupInit`

The game's program inventory_setup_init. Listed for the named calls inside it.

- Stable id: `0x00360478`
- Symbol: `items/InventorySetupInitSystem` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `items.inventorySetupInit#rowsBegin` | Inventory Setup Init System: Rows Begin | `world.iterBegin` | both | `items/InventorySetupInitSystem.RowsBeginCall` | Starts the walk over the program's rows. |

### `ui.unlockedRecipes`

The game's program unlocked_recipes_ui. Listed for the named calls inside it.

- Stable id: `0x00360479`
- Symbol: `ui/UnlockedRecipesSystem` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.unlockedRecipes#rowsBegin` | Unlocked Recipes UI System: Rows Begin | `world.iterBegin` | client | `ui/UnlockedRecipesSystem.RowsBeginCall` | Starts the walk over the program's rows. |

### `ui.adaptiveTriggers`

The effect that the game requests in each step for the controller's adaptive triggers, for the local player (weapon, spell and fishing actions). On PC the game passes the effect to a function that does nothing. Scope anchor for its picked tap. Kiln's own way: PadTriggers.

- Stable id: `0x00360441`
- Symbol: `triggers/AdaptiveTriggers` (client, clientMain, win64)
- Stability: service; capability: `ui.pad_triggers.game`
- Parameters: context: opaquePtr (rcx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `picked` | `triggers/AdaptiveTriggersPicked` | observe | no | `ui.pad_triggers.game` | effect:u64 (rbx), settings:opaquePtr (rdi) | - |

### `ui.settingOptionBool`

Draws a Settings-style two-choice option row (doSettingOptionWidget<bool>) into the current widget; reads and writes the u8 choice value and returns true when changed.

- Stable id: `0x003603b1`
- Symbol: `ui/SettingOptionBool` (client, clientMain, win64)
- Stability: internal; capability: `ui.native_pass.option`
- Parameters: desc: opaquePtr (rcx), value: opaquePtr (rdx)
- Returns: `bool`

### `ui.playStateUiOpacity`

Scope anchor for PlayStateUi's outer opacity scope push used by Ui.GameHud.HidePlayDisplay to hide the whole in-game play display without affecting menus, dialogs, chat, or the death screen.

- Stable id: `0x00360492`
- Symbol: `ui/PlayStateUiOpacity` (client, clientMain, win64)
- Stability: internal; capability: `ui.game_hud_play_hide`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `opacity` | `ui/PlayStateUiOpacity` | modify | no | `ui.game_hud_play_hide` | - | opacity:f32 (xmm0) |

### `gameplay.offerDistance`

Squared collider distance in the game's interaction picker. Only the call from its range and angle check takes an offer's own reach.

- Stable id: `0x00360493`
- Symbol: `gameplay/OfferDistance` (both, jobWorker, win64)
- Stability: internal; capability: `gameplay.offer_reach`
- Parameters: query: opaquePtr (rcx), hits: opaquePtr (rdx), root: u32 (r8), feet: opaquePtr (r9)
- Returns: `f32`

### `world.shroudSet`

Changes one patch in the mapping's removed set. Zero clears it. Only on the thread updating this mapping.

- Stable id: `0x003604e2`
- Symbol: `world/ShroudSet` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: mapping: opaquePtr (rcx), patch: u32 (edx), shroudOn: u8 (r8b)
- Returns: `void`

### `world.shroudUpdate`

Applies removed patches to the Shroud levels and cleared bits of one mapping.

- Stable id: `0x003604e3`
- Symbol: `world/ShroudUpdate` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: mapping: opaquePtr (rcx)
- Returns: `void`

### `saves.checkHeader`

Checks the header of a save being read. The returned header belongs to the game.

- Stable id: `0x003604e4`
- Symbol: `saves/CheckHeader` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: bytes: opaquePtr (rcx)
- Returns: `opaquePtr`

### `saves.start`

Starts writing a save, including its key and world or character id.

- Stable id: `0x003604e5`
- Symbol: `saves/Start` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: output: opaquePtr (rcx), writer: opaquePtr (rdx), key: constOpaquePtr (r8), id: constOpaquePtr (r9), name: opaquePtr (stack0), account: u64 (stack1)
- Returns: `opaquePtr`

### `saves.writePiece`

Writes one placed thing into the save being built. Its template's family picks the writer.

- Stable id: `0x00360503`
- Symbol: `saves/WritePiece` (both, any, win64)
- Stability: internal; capability: `saves.furniture_layout`
- Parameters: out: sretPtr (rcx), piece: opaquePtr (rdx), record: opaquePtr (r8), family: u8 (r9)
- Returns: `opaquePtr`

### `build.tilePoll`

Takes one finished read from the queue. The output is valid only on success.

- Stable id: `0x003604e6`
- Symbol: `build/TilePoll` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: output: opaquePtr (rcx), queue: opaquePtr (rdx)
- Returns: `bool`

### `build.tileReads`

Collects finished voxel tile reads, from the first poll through the end of the queue.

- Stable id: `0x003604e7`
- Symbol: `build/TileReads` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `build.tileReads#firstPoll` | Finished Tile Reads: First finished tile | `build.tilePoll` | both | `build/TileReads.FirstPollCall` | First finished tile. |
| `build.tileReads#nextPoll` | Finished Tile Reads: Next finished tile | `build.tilePoll` | both | `build/TileReads.NextPollCall` | Next finished tile. |

### `render.fogUpdate`

Updates the renderer's fog state. Listed for the named call inside it.

- Stable id: `0x003604ff`
- Symbol: `fog/client.FogUpdate` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `render.fogUpdate#fogModelLoad` | Fog Update: Load Fog Model | `render.fogModelLoad` | client | `fog/client.FogUpdate.FogModelLoadCall` | Loads the fog model selected by the renderer. |

### `render.sceneLevelUpdate`

Updates the scene for a level. Listed for the named call inside it.

- Stable id: `0x00360500`
- Symbol: `render/SceneLevelUpdate` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `render.sceneLevelUpdate#fogModelUpdate` | Scene Level Update: Update Fog Models | `render.fogModelUpdate` | client | `render/SceneLevelUpdate.FogModelUpdateCall` | Updates the scene's fog models for this level. |

### `render.fogModelLoad`

Loads a fog model for drawing. The handle is borrowed.

- Stable id: `0x003604e8`
- Symbol: `render/FogModelLoad` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: manager: opaquePtr (rcx), handle: constOpaquePtr (rdx)
- Returns: `void`

### `render.fogModelUpdate`

Updates the fog models of the scene for one level.

- Stable id: `0x003604e9`
- Symbol: `render/FogModelUpdate` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: scene: opaquePtr (rcx), level: constOpaquePtr (rdx)
- Returns: `void`

### `ui.mapPictureJob`

Loads pictures for the map. Listed for the copy inside the job.

- Stable id: `0x003604ea`
- Symbol: `ui/MapPictureJob` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.mapPictureJob#copy` | Map Picture Loading Job: Copy the loaded picture | `ui.mapPictureCopy` | client | `ui/MapPictureJob.CopyCall` | Copy the loaded picture. |

### `ui.mapPictureCopy`

Copies picture data in a loading job.

- Stable id: `0x003604eb`
- Symbol: `ui/MapPictureCopy` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: job: opaquePtr (rcx)
- Returns: `void`

### `ui.mapPicture`

Looks up one picture for the map canvas.

- Stable id: `0x003604ec`
- Symbol: `ui/MapPicture` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: ui: opaquePtr (rcx), image: opaquePtr (rdx), key: constOpaquePtr (r8)
- Returns: `opaquePtr`

### `ui.hudShroudMessage`

Draws the message below the Shroud timer.

- Stable id: `0x003604ed`
- Symbol: `ui/HudShroudMessage` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: state: opaquePtr (rcx), animation: opaquePtr (rdx)
- Returns: `void`

### `ui.shroudSounds`

Plays the sounds on entering normal or deadly Shroud.

- Stable id: `0x003604ee`
- Symbol: `ui/ShroudSounds` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.shroudSounds#deadly` | Shroud Sounds: Enter deadly Shroud | `ui.playSound` | client | `ui/ShroudSounds.DeadlyCall` | Enter deadly Shroud. |
| `ui.shroudSounds#enter` | Shroud Sounds: Enter normal Shroud | `ui.playSoundPaused` | client | `ui/ShroudSounds.EnterCall` | Enter normal Shroud. |

### `ui.playSoundPaused`

Plays a UI sound with a wait before it may play again.

- Stable id: `0x003604ef`
- Symbol: `ui/PlaySoundPaused` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: last: opaquePtr (rcx), sound: opaquePtr (rdx), wait: s64 (r8)
- Returns: `u64`

### `quests.playerHas`

Tests one knowledge entry for a player in the current registry.

- Stable id: `0x003604f0`
- Symbol: `quests/PlayerHas` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: registry: opaquePtr (rcx), knowledge: constOpaquePtr (rdx), player: s32 (r8d)
- Returns: `bool`

### `assets.resourceGet`

Holds a loaded resource. Release a successful result with assets.resourceRelease on the same registry.

- Stable id: `0x003604f1`
- Symbol: `assets/ResourceGet` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: output: opaquePtr (rcx), registry: opaquePtr (rdx), handle: u32 (r8d)
- Returns: `opaquePtr`

### `assets.resourceRelease`

Releases one hold returned by assets.resourceGet.

- Stable id: `0x003604f2`
- Symbol: `assets/ResourceRelease` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: registry: opaquePtr (rcx), handle: u32 (edx)
- Returns: `void`

### `ui.pinEditor`

Draws the name editor for a custom map pin. Returns true while open.

- Stable id: `0x003604f3`
- Symbol: `ui/PinEditor` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: anchor: opaquePtr (rcx), pin: opaquePtr (rdx)
- Returns: `bool`

### `ui.altarRename`

Draws the game’s rename window for one Flame Altar. Returns true while open.

- Stable id: `0x003604f4`
- Symbol: `ui/AltarRename` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: unused: opaquePtr (rcx), entity: u32 (edx), name: constOpaquePtr (r8)
- Returns: `bool`

### `ui.lootHud`

Draws the loot window, including the pointed item.

- Stable id: `0x003604f5`
- Symbol: `ui/LootHud` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `ui.lootHud#itemView` | Loot Window: Show the selected item | `ui.itemView` | client | `ui/LootHud.ItemViewCall` | Show the selected item. |

### `ui.itemView`

Prepares and draws the details of one item.

- Stable id: `0x003604f6`
- Symbol: `ui/ItemView` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: request: opaquePtr (rcx), b: u64 (rdx), c: u64 (r8), d: u64 (r9)
- Returns: `u64`

### `world.shroudStep`

Updates the server world’s Shroud mapping.

- Stable id: `0x003604f7`
- Symbol: `world/ShroudStep` (both, serverTick, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `world.shroudStep#update` | World Shroud Step: Apply the world mapping | `world.shroudUpdate` | both | `world/ShroudStep.UpdateCall` | Apply the world mapping. |

### `world.shroudCreate`

Creates a new Shroud mapping for a world or a player.

- Stable id: `0x003604f8`
- Symbol: `world/ShroudCreate` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `world.shroudCreate#update` | Create Shroud Mapping: First update of a new mapping | `world.shroudUpdate` | both | `world/ShroudCreate.UpdateCall` | First update of a new mapping. |

### `world.shroudClientStep`

Updates the player’s own Shroud mapping.

- Stable id: `0x003604f9`
- Symbol: `world/ShroudClientStep` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `world.shroudClientStep#update` | Client Shroud Step: Apply the client mapping | `world.shroudUpdate` | client | `world/ShroudClientStep.UpdateCall` | Apply the client mapping. |

### `world.shroudRootGone`

The game's program server_remove_fog_init. Listed for the named call that clears a Shroud Root's patch.

- Stable id: `0x003604fa`
- Symbol: `world/ShroudRootGone` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `world.shroudRootGone#clear` | World Shroud Root Gone: Clear Patch | `world.shroudSet` | both | `world/ShroudRootGone.ClearCall` | Clear the root's patch in the server world. |

### `world.shroudClientRootGone`

The game's program client_remove_fog_init. Listed for the named call that clears a Shroud Root's patch.

- Stable id: `0x003604fb`
- Symbol: `world/ShroudClientRootGone` (client, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `world.shroudClientRootGone#clear` | Client Shroud Root Gone: Clear Patch | `world.shroudSet` | client | `world/ShroudClientRootGone.ClearCall` | Clear the root's patch in the player's own world. |

### `render.primaryFrame`

Draws the player's own view for a frame. Listed for the named call inside it.

- Stable id: `0x003604fc`
- Symbol: `render/PrimaryFrame` (client, render, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Named call | Display name | Goes to | Side | Symbol | Notes |
|---|---|---|---|---|---|
| `render.primaryFrame#primaryView` | Primary Frame: Primary View | `render.view` | client | `render/PrimaryFrame.PrimaryViewCall` | Draw the player's main view into its frame target. |

### `world.recordTemplatePart`

Finds one part of an entity's template from the entity's storage record, through a program's accessor, and returns a pointer to it, or null when the template has no such part. Listed for the named calls to it. Kiln's own way: EcsProgramContext and Content.Templates.

- Stable id: `0x0036050d`
- Symbol: `world/RecordTemplatePart` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: record: opaquePtr (rcx), accessor: opaquePtr (rdx)
- Returns: `opaquePtr`

### `world.recordPart`

Finds one part of an entity from the entity's storage record, through a program's accessor. It writes a pointer and a size into resultOut (both 0 when the entity has no such part) and returns resultOut. Listed for the named calls to it. Kiln's own way: World.TryRead and EcsProgramContext.TryGetOther.

- Stable id: `0x0036050e`
- Symbol: `world/RecordPart` (both, any, win64)
- Stability: internal; capability: `-`
- Parameters: resultOut: sretPtr (rcx), record: opaquePtr (rdx), accessor: opaquePtr (r8)
- Returns: `opaquePtr`

### `gameplay.inventoryActions`

Scope anchor for the mid-function taps in gameplay/InventoryActions, the game's handling of the players' inventory requests (sigdbScopeOnly).

- Stable id: `0x0036050f`
- Symbol: `gameplay/InventoryActions` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `upgradeStorage` | `items/UpgradeStorage` | modify | yes | `items.container_upgrade` | frameBase:opaquePtr (rbp), action:constOpaquePtr (rdi), programCtx:constOpaquePtr (r13), mayEdit:u8 (bl) | mayEdit:u8 (bl) |
| `upgradePaid` | `items/UpgradePaid` | modify (mutates memory) | yes | `items.container_upgrade` | frameBase:opaquePtr (rbp), paid:u8 (dil) | paid:u8 (dil) |

### `items.spawnRandomLoot`

Puts one loose item on the ground beside a destroyed entity, thrown up a little, as the game does for a barrel's loot. The amount is one byte.

- Stable id: `0x00360521`
- Symbol: `gather/SpawnLoot` (both, jobWorker, win64)
- Stability: internal; capability: `items.gathering`
- Parameters: args: opaquePtr (rcx), item: opaquePtr (rdx), level: u32 (r8d)
- Returns: `void`

### `world.jobCommandBuffer`

Returns the command buffer the running program puts its spawns and events into.

- Stable id: `0x00360522`
- Symbol: `world/JobCmdBuf` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: ctx: opaquePtr (rcx)
- Returns: `opaquePtr`

### `visuals.chainUpdate`

The game gives the swinging lines (chains2) of one drawn model their colliders and their gravity, once a frame before they are simulated. Watch out: it runs for each such model on several threads at once, so a hook here may neither wait nor allocate. Kiln's own way: the wind field of a chain in physics.json.

- Stable id: `0x00360531`
- Symbol: `models/ChainUpdate` (client, jobWorker, win64)
- Stability: internal; capability: `visuals.line_wind`
- Parameters: render: opaquePtr (rcx), instance: opaquePtr (rdx), model: constOpaquePtr (r8), pose: constOpaquePtr (r9)
- Returns: `void`

### `visuals.chainWindDirect`

Sets the air speed (f32[3], metres a second in the world's axes) a swinging line meets, straight in the lines' pool. index is the low 16 bits of the line's id, less one. A line with a dragCoefficient of 0 feels nothing of it. Watch out: any index but 0xffff is written to without a check, so call it only after visuals.chainUpdate, with an index of that model's own lines. Kiln's own way: the wind field of a chain in physics.json.

- Stable id: `0x00360532`
- Symbol: `models/ChainWindDirect` (client, jobWorker, win64)
- Stability: internal; capability: `visuals.line_wind`
- Parameters: pool: opaquePtr (rcx), index: u32 (edx), air: constOpaquePtr (r8)
- Returns: `void`

### `visuals.chainWindQueued`

visuals.chainWindDirect for a scene with a line queue (the player's world): takes the line's id as it is, and does nothing for a line that isn't being simulated. Watch out: not internally locked; call it only after visuals.chainUpdate, for that model's own lines. Kiln's own way: the wind field of a chain in physics.json.

- Stable id: `0x00360533`
- Symbol: `models/ChainWindQueued` (client, jobWorker, win64)
- Stability: internal; capability: `visuals.line_wind`
- Parameters: queue: opaquePtr (rcx), line: u32 (edx), air: constOpaquePtr (r8)
- Returns: `void`

### `visuals.breezeDirection`

Writes where the game's fixed breeze blows to directionOut (f32[3], a unit vector in the world's axes) and returns the pointer. Cloth follows this direction all the time; the real weather doesn't change it. Kiln's own way: none; it is the same vector in every world.

- Stable id: `0x00360534`
- Symbol: `models/BreezeDirection` (client, any, win64)
- Stability: internal; capability: `visuals.line_wind`
- Parameters: directionOut: opaquePtr (rcx)
- Returns: `opaquePtr`

