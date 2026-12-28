# gameFunctions (function registry, internal)

<!-- Generated from schema/registry/gameFunctions.json by tools/registrygen/registrygen.py. Do not edit. -->

Internal: the game's symbols, registers and types behind every entry, for Kiln's maintainers. This page is not published; mods use the public page, `docs/kiln/modding/registries/gameFunctions.md`, which names none of them.

Canonical registry of game functions and mid-function taps exposed through kiln.gate.functions. Every cataloged function carries its sigdb symbol, process side, thread expectation, stability tier, allowed entry modes, Win64 parameter signature, and declared mid-function register taps.

- Version: 0.1.58, stable
- C ABI service: `kiln.gate.functions` (`native/core/abi/services/kiln_gate_functions.h`)
- C++20 typed bindings: per-area headers `native/core/abi/game_functions/<area>.g.h` or umbrella `native/core/abi/game_functions.g.h` (`namespace kiln::gate::functions`)

## Functions

| Id | Display name | Side | Thread | Stability | Modes | Capability | Symbol | Taps |
|---|---|---|---|---|---|---|---|---|
| `ui.gameUiFrame` | Game UI Frame | client | clientMain | service | observe, before, after | `-` | `ui/GameUiFrame` | slotLoaded, confirmInsert |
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
| `chat.textInputProcess` | Chat Text Input Process | client | clientMain | internal | before, after | `-` | `chatui/TextInputProcess` | - |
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
| `render.outlineSetGroups` | Outline Set Groups | client | clientMain | internal | call | `ui.world_outline` | `outline/SetGroups` | - |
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
| `items.slotTransfer` | Inventory Slot Transfer | both | jobWorker | service | call | `items.move` | `items/SlotTransfer` | - |
| `items.slotTransferAmount` | Inventory Slot Transfer Amount | both | jobWorker | service | call | `items.move` | `items/SlotTransferAmount` | - |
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
| `items.recordFromStack` | Record From Stack | both | serverTick | internal | call | `items.storage` | `items/RecordFromStack` | - |
| `items.recordWrite` | Record Write | both | serverTick | internal | call | `items.storage` | `items/RecordWrite` | - |
| `items.recordRead` | Record Read | both | serverTick | internal | call | `items.storage` | `items/RecordRead` | - |
| `items.pideFromRecord` | PIDE From Record | both | serverTick | internal | call | `items.storage` | `items/PideFromRecord` | - |
| `items.createEntity` | World Create Entity Wrapper | both | serverTick | internal | call | `items.storage` | `items/CreateEntity` | - |
| `characters.capture` | Character Save Capture | both | serverTick | internal | observe, after | `items.storage` | `characters/Capture` | - |
| `characters.read` | Character Save Read | both | serverTick | internal | observe, after | `items.storage` | `characters/Read` | - |
| `characters.joinApply` | Character Join Apply | both | serverTick | internal | observe, before, after | `items.storage` | `characters/JoinApply` | - |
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
| `pins.create` | Pins: Create | client | clientMain | service | call | `markers.personal_pins` | `pins/Create` | - |
| `pins.remove` | Pins: Remove | client | clientMain | service | call | `markers.personal_pins` | `pins/Remove` | - |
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
| `ui.actionHints` | Action Hints Bar | client | clientMain | internal | taps only | `-` | `ui/ActionHints` | entry, actionRowEnd |
| `ui.actionHint` | Single Action Hint Draw | client | clientMain | internal | taps only | `ui.game_hints` | `ui/ActionHint` | entry, copied |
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
| `render.outlinePalette0` | Outline Colour Palette Pass 0 | client | render | internal | taps only | `ui.world_outline` | `outline/Palette0.Group1` | group1, group2 |
| `render.outlinePalette1` | Outline Colour Palette Pass 1 | client | render | internal | taps only | `ui.world_outline` | `outline/Palette1.Group1` | group1, group2 |
| `render.instanceUpload` | Render Instance Data Upload | client | render | internal | taps only | `ui.mesh_glow` | `outline/InstanceUpload` | upload |
| `items.createPide` | Items: Create Pide | both | jobWorker | internal | taps only | `-` | `items/CreatePide` | pideSpawn, pideRarity |
| `items.armorSlot` | Items: Armor Slot | both | jobWorker | internal | taps only | `items.gear.armor` | `items/ArmorSlot` | armorSlotBase, armorSlotEnd |
| `gameplay.inventorySort` | Gameplay: Inventory Sort | both | jobWorker | internal | taps only | `-` | `gameplay/InventorySort` | sortTxReady, sortTake, sortPut |
| `items.actorSpawnUpdate` | Items: Actor Spawn Update | both | jobWorker | internal | taps only | `items.tool_wear_debit` | `items/ActorSpawnUpdate` | spawnWearCall, releaseCount, releaseSpawn, castImpactCount |
| `items.areaDeposit` | Items: Area Deposit | both | jobWorker | internal | taps only | `-` | `items/AreaDeposit` | areaDepositStockRet |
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
| `creatureFlight.flyingStep` | Flying Creature Movement | both | jobWorker | internal | taps only | `creature_flight.velocity_stores` | `creature-flight/FlyingStep` | activeVelocityStore, neutralVelocityStore |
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
| `world.riderContact` | World: Rider Contact | both | jobWorker | internal | taps only | `world.rider_mount_ids` | `world/RiderContactId` | secondEntity, sweepHits, pushLookup |
| `world.insideVoxelCollision` | World: Inside Voxel Collision | both | jobWorker | internal | observe, before, after, cancel | `world.rider_rock_check` | `world/InsideVoxelCollision` | - |
| `creatureFlight.bodySweep` | Creature Flight: Body Sweep | both | jobWorker | internal | taps only | `creature_flight.body_sweep` | `creature-flight/BodySweep` | shape |
| `npcai.sightRange` | Npcai: Sight Range | both | jobWorker | internal | taps only | `npcai.sight` | `npcai/SightRange` | seenFrom |
| `ui.playStateUiOpacity` | Play State UI Opacity Scope | client | clientMain | internal | taps only | `ui.game_hud_play_hide` | `ui/PlayStateUiOpacity` | opacity |
| `gameplay.offerDistance` | Interaction Offer Distance | both | jobWorker | internal | after | `gameplay.offer_reach` | `gameplay/OfferDistance` | - |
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

Makes a render instance of a model at a place and returns its handle, 0 on failure. guid: the model's 16 bytes. transform: the game's render transform, 56 bytes (position, rotation, scale). It takes the instance's own model reference. Call only from inside a client render program that holds RenderScene (the world's thread).

- Stable id: `0x003602ab`
- Symbol: `visuals/CreateInstance` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: renderer: opaquePtr (rcx), guid: opaquePtr (rdx), transform: opaquePtr (r8)
- Returns: `u32`

### `render.removeInstances`

Removes the render instances of a list of handles and gives their model references back. handles: { u32* data; u64 count }. Call only from inside a client render program that holds RenderScene (the world's thread).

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

Moves a stack (mode 0 all, 1 half, 2 one) from src slot to dst slot inside a transaction.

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

Called only on client Pre under SEH guard after verifying all 20 captured pins/* layout constants. Result byte 0 = success, 0x27 = alloc failure; returns outResult.

- Stable id: `0x0036015d`
- Symbol: `pins/Create` (client, clientMain, win64)
- Stability: service; capability: `markers.personal_pins`
- Parameters: outResult: sretPtr (rcx), registry: opaquePtr (rdx), position: opaquePtr (r8), type: u32 (r9d), colour: u8 (stack0), nameView: opaquePtr (stack1)
- Returns: `opaquePtr`

### `pins.remove`

UNSAFE for unchecked handles: bitmap dereference precedes slot-count check! pins_watch validates epoch, serial, bounds, and occupancy before calling on client Pre.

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

Draws the HUD action-hint bar (Greeneye's doActionHints). Entry mid-hook replaces the entry span pointer in RCX; mid-hook ActionRowEnd appends chest action buttons.

- Stable id: `0x003601d2`
- Symbol: `ui/ActionHints` (client, clientMain, win64)
- Stability: internal; capability: `-`
- Parameters: span: opaquePtr (rcx), options: constOpaquePtr (rdx)
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `entry` | `ui/ActionHints` | modify | no | `ui.game_hints` | span:opaquePtr (rcx), stackPtr:opaquePtr (rsp) | span:opaquePtr (rcx) |
| `actionRowEnd` | `ui/ActionRowEnd` | observe | no | `ui.chest.buttons` | - | - |

### `ui.actionHint`

Draws one action hint item in the HUD hint bar (Greeneye's doActionHint).

- Stable id: `0x003601d3`
- Symbol: `ui/ActionHint` (client, clientMain, win64)
- Stability: internal; capability: `ui.game_hints`
- Parameters: entry: constOpaquePtr (rcx), params: constOpaquePtr (rdx)
- Returns: `u64`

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

Scope anchor for mid-function tap(s) in items/AreaDeposit (unhookedParentFunction).

- Stable id: `0x003601f5`
- Symbol: `items/AreaDeposit` (both, jobWorker, win64)
- Stability: internal; capability: `-`
- Parameters: none
- Returns: `void`

| Tap | Symbol | Mode | Checked | Capability | Reads | Writes |
|---|---|---|---|---|---|---|
| `areaDepositStockRet` | `stations/AreaDepositStockRet` | observe (mutates memory) | no | `stations.stock_overlay_guard` | frameBase:opaquePtr (rbp) | - |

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

Updates a flying creature during the server movement step. Active input and neutral input use separate velocity stores. Flight control requires both.

- Stable id: `0x00360253`
- Symbol: `creature-flight/FlyingStep` (both, jobWorker, win64)
- Stability: internal; capability: `creature_flight.velocity_stores`
- Parameters: none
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

