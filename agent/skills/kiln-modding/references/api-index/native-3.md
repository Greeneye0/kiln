# Native ABI rows (mod API 1.0.0): part 3 of 5

One line per row: header, `Table.row`, @offset, mod API, comment (native.md says more).

## services/kiln_items_client.h — service `kiln.items.client`
### KilnItemsClientApi — 104 bytes
- kiln_items_client.h `KilnItemsClientApi.status` @8 `0.2.41` — Any thread.
- kiln_items_client.h `KilnItemsClientApi.read` @16 `0.2.41` — The reads: the client world's thread.
- kiln_items_client.h `KilnItemsClientApi.find_inventories` @24 `0.2.41`
- kiln_items_client.h `KilnItemsClientApi.container_name` @32 `0.2.41` — KILN_OK: the name in buf (NUL-terminated, cut to capacity - 1), *out_len its full length.
- kiln_items_client.h `KilnItemsClientApi.position` @40 `0.2.41`
- kiln_items_client.h `KilnItemsClientApi.submit` @48 `0.2.41` — The moves: any thread; none waits for the game.
- kiln_items_client.h `KilnItemsClientApi.move_status` @56 `0.2.41` — A copy of one of the caller's moves; UNKNOWN for an equip id, an id of another owner or one no longer kept.
- kiln_items_client.h `KilnItemsClientApi.cancel` @64 `0.2.41` — *cancelled 1 when the caller's move or equip was still QUEUED (now CANCELLED); 0 otherwise (a SENT command...
- kiln_items_client.h `KilnItemsClientApi.status2` @72 `0.2.52` — v2, since 0.2.0-dev.32.33 (check header.size >= sizeof(KilnItemsClientApi) before reading): equips ----...
- kiln_items_client.h `KilnItemsClientApi.submit_equip` @80 `0.2.52` — The equips: any thread; none waits for the game.
- kiln_items_client.h `KilnItemsClientApi.equip_status` @88 `0.2.52` — A copy of one of the caller's equips; UNKNOWN for a move id, another owner's id, or one no longer kept.
- kiln_items_client.h `KilnItemsClientApi.storage_cells` @96 `0.2.56` — v3, since 0.2.0-dev.32.37 (check header.size >= sizeof(KilnItemsClientApi) before reading) ---- Replaces...

## services/kiln_items_inventory_kinds.h — service `kiln.items.inventory_kinds`
### KilnItemsInventoryKindsApi — 16 bytes
- kiln_items_inventory_kinds.h `KilnItemsInventoryKindsApi.find` @8 `0.2.17`
### KilnItemsChestApi — 24 bytes
- kiln_items_inventory_kinds.h `KilnItemsChestApi.check_chest` @16 `1.0.0`

## services/kiln_items_layout.h — service `kiln.items.layout`
### KilnItemsLayoutApiV1 — 32 bytes
- kiln_items_layout.h `KilnItemsLayoutApiV1.status` @8 `0.2.34` — Whether layouts can run now (available: equipment sets can, the game's selection removal and slot transfer...
- kiln_items_layout.h `KilnItemsLayoutApiV1.apply` @16 `0.2.34` — Checks the request now (tick thread, Pre or Post: KILN_ERR_WRONG_THREAD otherwise) against the player's...

## services/kiln_items_received.h — service `kiln.items.received`
### KilnItemsReceivedApi — 48 bytes
- kiln_items_received.h `KilnItemsReceivedApi.listen` @8 `0.2.39`
- kiln_items_received.h `KilnItemsReceivedApi.end` @16 `0.2.39`
- kiln_items_received.h `KilnItemsReceivedApi.status` @24 `0.2.39`
- kiln_items_received.h `KilnItemsReceivedApi.listen_v2` @32 `0.2.39` — v2 (0.2.0-dev.32.11; check header.size): listen with KilnItemsReceivedV2 rows. record_size must be...
- kiln_items_received.h `KilnItemsReceivedApi.listen_v3` @40 `0.2.40` — v3 (0.2.0-dev.32.12; check header.size): listen with KilnItemsReceivedV3 rows (the source's origin)....

## services/kiln_items_storage.h — service `kiln.items.storage`
### KilnItemsStorageApi — 136 bytes
- kiln_items_storage.h `KilnItemsStorageApi.register_storage` @8 `0.2.16` — Registers one storage for every player.
- kiln_items_storage.h `KilnItemsStorageApi.holder` @16 `0.2.16` — The player's holder of a registration.
- kiln_items_storage.h `KilnItemsStorageApi.state` @24 `0.2.16` — The player's state of a registration (any status).
- kiln_items_storage.h `KilnItemsStorageApi.set_ref` @32 `0.2.16` — Points the player's reference slot equip_slot (keen::EquipmentSlot 12, 14, 15 or 16) at the storage's cell...
- kiln_items_storage.h `KilnItemsStorageApi.status` @40 `0.2.16` — The service's state.
- kiln_items_storage.h `KilnItemsStorageApi.list` @48 `0.2.16` — Every key of the player: its registrations (any status) and its parked keys, sorted by key.
- kiln_items_storage.h `KilnItemsStorageApi.next_event` @56 `0.2.16` — The oldest event with seq > after_seq (the queue keeps the newest 1024).
- kiln_items_storage.h `KilnItemsStorageApi.return_parked` @64 `0.2.16` — Rebuilds every parked record of 'key' (any reason) into 'target', in the next sim step: the player itself...
- kiln_items_storage.h `KilnItemsStorageApi.persist_bind` @72 `0.2.16` — Claims the persist rows for 'owner' and sets its stage function (fn = NULL keeps the claim without one...
- kiln_items_storage.h `KilnItemsStorageApi.take_frozen` @80 `0.2.16` — Copies batch 'tag': its header, captures, entries and records.
- kiln_items_storage.h `KilnItemsStorageApi.release_frozen` @88 `0.2.16` — Drops batch 'tag': Kiln.Saves has it, committed or staged on its own.
- kiln_items_storage.h `KilnItemsStorageApi.witness_of` @96 `0.2.16` — The current join of the game's player slot 'slot': W_g and the character the game read.
- kiln_items_storage.h `KilnItemsStorageApi.restore` @104 `0.2.16` — Restores the chosen document for join 'join' of slot 'slot' (once per join, at any time after the game...
- kiln_items_storage.h `KilnItemsStorageApi.park` @112 `0.2.16` — Parks the player's storage 'key' in the next sim step: its holder's contents are frozen into a PARKED...
- kiln_items_storage.h `KilnItemsStorageApi.unpark` @120 `0.2.16` — Puts the player's parked records of 'key' (any reason) back into its holder in the next sim step: each...
- kiln_items_storage.h `KilnItemsStorageApi.carried_map` @128 `1.0.0` — Carried pairs (items.storage.carried; the persistence owner only).

## services/kiln_jump.h — service `kiln.jump`
### KilnJumpApi — 32 bytes
- kiln_jump.h `KilnJumpApi.listen` @8 `0.2.35` — fn and out are required.
- kiln_jump.h `KilnJumpApi.unlisten` @16 `0.2.35` — NOT_FOUND for a removed/unknown handle
- kiln_jump.h `KilnJumpApi.status` @24 `0.2.35`

## services/kiln_labbot.h — service `kiln.labbot`
### KilnLabBotApi — 72 bytes
- kiln_labbot.h `KilnLabBotApi.status` @8 `0.2.33` — Any thread.
- kiln_labbot.h `KilnLabBotApi.join` @16 `0.2.33` — Starts a bot's join; *out_id names it.
- kiln_labbot.h `KilnLabBotApi.leave` @24 `0.2.33` — Ends the bot's game (KILN_LABBOT_LEAVE_*): a logout unless DROP.
- kiln_labbot.h `KilnLabBotApi.info` @32 `0.2.33` — Any thread.
- kiln_labbot.h `KilnLabBotApi.list` @40 `0.2.33` — Every remembered bot (live ones and the last LEFT/FAILED of each slot), newest first; *count = how many...
- kiln_labbot.h `KilnLabBotApi.input` @48 `0.2.33` — since dev.32 labbot-2: check header.size ---- Sets parts of the bot's client input (KILN_LABBOT_INPUT_*).
- kiln_labbot.h `KilnLabBotApi.drive` @56 `0.2.58` — dev.33.
- kiln_labbot.h `KilnLabBotApi.drive_sample` @64 `0.2.58` — dev.33.

## services/kiln_launch.h — service `kiln.launch`
### KilnLaunchApi — 24 bytes
- kiln_launch.h `KilnLaunchApi.status` @8 `0.2.12` — The frozen record.
- kiln_launch.h `KilnLaunchApi.notice_copy` @16 `0.2.12` — The notice for the player about this start's selection, for a loader that has to show it itself when...

## services/kiln_log.h — service `kiln.log`
### KilnLogApi — 16 bytes
- kiln_log.h `KilnLogApi.line_time` @8 `0.2.4` — In a KilnLogLineFn callback, on Kiln's log thread: when the game logged the line being delivered (see above).

## services/kiln_loot.h — service `kiln.loot`
### KilnLootApi — 32 bytes
- kiln_loot.h `KilnLootApi.listen` @8 `0.2.35` — fn and out required.
- kiln_loot.h `KilnLootApi.unlisten` @16 `0.2.35` — NOT_FOUND for a removed/unknown handle
- kiln_loot.h `KilnLootApi.status` @24 `0.2.35`

## services/kiln_map.h — service `kiln.map`
### KilnMapApi — 224 bytes
- kiln_map.h `KilnMapApi.view` @8 `0.2.33` — The view of the last completed UI frame (out->size set first).
- kiln_map.h `KilnMapApi.state` @16 `0.2.39` — v2 (0.2.0-dev.32.11): check header.size >= offsetof(KilnMapApi, request) + sizeof(void*) ---- The screen...
- kiln_map.h `KilnMapApi.request` @24 `0.2.39` — Asks for 'req' (above).
- kiln_map.h `KilnMapApi.fog` @32 `0.2.41` — v3 (0.2.0-dev.32.13): check header.size >= offsetof(KilnMapApi, zoom_steps) + sizeof(void*) ---- The...
- kiln_map.h `KilnMapApi.fog_read` @40 `0.2.41` — Copies the texels of columns [column, column + width) and rows [row, row + height) (fog()'s grid) into...
- kiln_map.h `KilnMapApi.fog_reveal` @48 `0.2.41` — Reveals the disc 'req' names on the explored map: the player's progress, saved with the character (above).
- kiln_map.h `KilnMapApi.fog_range` @56 `0.2.41` — Scales the discovery range the game paints round the local player at each step by 'scale' (in...
- kiln_map.h `KilnMapApi.zoom_steps` @64 `0.2.41` — The map's zoom steps (above): 'scales' in the order the zoom goes, from the widest view (the smallest...
- kiln_map.h `KilnMapApi.invalidate_markers` @72 `0.2.41` — v3 optional tail (since 0.2.0-dev.32.13): header.size must cover this member.
- kiln_map.h `KilnMapApi.cursor` @80 `0.2.47` — Optional tail (0.2.0-dev.32.23): current OS pointer projected through the last map frame.
- kiln_map.h `KilnMapApi.fog_extent` @88 `0.2.47` — Optional tail (0.2.0-dev.32.23): unrounded FogOfWar float2 extent, captured with fog() under map.fog's...
- kiln_map.h `KilnMapApi.layer_create` @96 `0.2.49` — v4 (kiln#184): world-map layers; check header.size >= KILN_MAP_V4_SIZE ---- Every call answers...
- kiln_map.h `KilnMapApi.layer_update` @104 `0.2.49` — Changes everything in desc, from the next frame on.
- kiln_map.h `KilnMapApi.layer_destroy` @112 `0.2.49` — Never blocks.
- kiln_map.h `KilnMapApi.layer_draw_tile` @120 `0.2.49` — Inside the draw callback only, on the game's main thread: draws the tile 'key' over 'bounds' this frame...
- kiln_map.h `KilnMapApi.layer_supply` @128 `0.2.49` — Copies the pixels of 'key' for the layer's tile generation 'generation' (a draw frame's) and queues them...
- kiln_map.h `KilnMapApi.layer_release_tile` @136 `0.2.49` — Forgets one key (MISSING from now on; the GPU image is recycled once the GPU is done with it) / every key...
- kiln_map.h `KilnMapApi.layer_clear` @144 `0.2.49`
- kiln_map.h `KilnMapApi.layer_info` @152 `0.2.49` — The layer as set and its tiles; layer 0: the service as a whole (available, reason, totals over every layer).
- kiln_map.h `KilnMapApi.canvas_create` @160 `0.2.61` — v5 (since 0.2.0-dev.33.3): map canvases and pan limits; check header.size >= KILN_MAP_V5_SIZE (the version...
- kiln_map.h `KilnMapApi.canvas_update` @168 `0.2.61` — Everything in desc, from the next UI frame on.
- kiln_map.h `KilnMapApi.canvas_destroy` @176 `0.2.61` — Gone at once: not drawn in any UI frame that starts after this returns.
- kiln_map.h `KilnMapApi.canvas_info` @184 `0.2.61` — The canvas as set and as last drawn; canvas 0: the service (state OFF with reason, or WAITING/DRAWN...
- kiln_map.h `KilnMapApi.pan_limit` @192 `0.2.61` — A pan limit owned by 'owner': from the next frame of the world map on, the map keeps what it shows inside...
- kiln_map.h `KilnMapApi.pan_limit_remove` @200 `0.2.61` — Ends a limit: the map moves freely again from the next frame unless other limits remain.
- kiln_map.h `KilnMapApi.pan_info` @208 `0.2.61` — The limits in force.
- kiln_map.h `KilnMapApi.pan_limit_info` @216 `1.0.0` — One pan limit as kiln.map holds it now: its owner, bounds and flags.

## services/kiln_map_actions.h — service `kiln.map.actions`
### KilnMapActionsApi — 40 bytes
- kiln_map_actions.h `KilnMapActionsApi.set` @8 `0.2.47` — Add or replace only this owner's id.
- kiln_map_actions.h `KilnMapActionsApi.remove` @16 `0.2.47` — NOT_FOUND: no such action owned by this owner.
- kiln_map_actions.h `KilnMapActionsApi.visit` @24 `0.2.47` — Immutable declaration snapshot in registration order, callbacks outside registry lock, with its revision....
- kiln_map_actions.h `KilnMapActionsApi.dispatch` @32 `0.2.47` — Trusted host bridge, not a network endpoint.

## services/kiln_markers.h — service `kiln.markers`, `kiln.markers.bridge`
### KilnMarkersApi — 216 bytes
- kiln_markers.h `KilnMarkersApi.bind_owner` @8 `0.2.17` — bind_owner: KILN_OK (also again with the same namespace); KILN_ERR_INVALID_ARGUMENT: owner 0, a namespace...
- kiln_markers.h `KilnMarkersApi.release_owner` @16 `0.2.17`
- kiln_markers.h `KilnMarkersApi.catalog_count` @24 `0.2.17` — The icon catalog: 0 and 0 while it warms up. catalog_at: KILN_ERR_NOT_FOUND past the end. catalog_resolve...
- kiln_markers.h `KilnMarkersApi.catalog_at` @32 `0.2.17`
- kiln_markers.h `KilnMarkersApi.catalog_resolve` @40 `0.2.17`
- kiln_markers.h `KilnMarkersApi.world_epoch` @48 `0.2.17` — world_epoch: the service's epoch of that world kind's current world, 0 when there is none.
- kiln_markers.h `KilnMarkersApi.capture_anchor` @56 `0.2.17`
- kiln_markers.h `KilnMarkersApi.release_anchor` @64 `0.2.17`
- kiln_markers.h `KilnMarkersApi.set_local` @72 `0.2.17` — The local store (client): validate, reserve, intern and commit under a short lock; no game call, no callback.
- kiln_markers.h `KilnMarkersApi.remove_local` @80 `0.2.17`
- kiln_markers.h `KilnMarkersApi.clear_local` @88 `0.2.17`
- kiln_markers.h `KilnMarkersApi.send` @96 `0.2.17` — Server layers (recipient 0 = the broadcast layer).
- kiln_markers.h `KilnMarkersApi.unsend` @104 `0.2.17`
- kiln_markers.h `KilnMarkersApi.clear_sent` @112 `0.2.17`
- kiln_markers.h `KilnMarkersApi.suppress_sent` @120 `0.2.17`
- kiln_markers.h `KilnMarkersApi.subscribe` @128 `0.2.17` — subscribe: every change of every publisher, as immutable copies valid for the call.
- kiln_markers.h `KilnMarkersApi.unsubscribe` @136 `0.2.17`
- kiln_markers.h `KilnMarkersApi.set_local_ex` @144 `0.2.47` — Optional tail: atomic appearance-bearing counterparts.
- kiln_markers.h `KilnMarkersApi.send_ex` @152 `0.2.47`
- kiln_markers.h `KilnMarkersApi.get_local` @160 `1.0.0` — Any thread: each takes the store's or the link's lock only, never calls a game function or a callback, and...
- kiln_markers.h `KilnMarkersApi.list_client` @168 `1.0.0`
- kiln_markers.h `KilnMarkersApi.list_sent` @176 `1.0.0`
- kiln_markers.h `KilnMarkersApi.set_compass_scale` @184 `1.0.0` — Client only (KILN_ERR_UNAVAILABLE on a dedicated server or while markers.compass is off).
- kiln_markers.h `KilnMarkersApi.get_compass_scale` @192 `1.0.0`
- kiln_markers.h `KilnMarkersApi.set_compass_limit` @200 `1.0.0`
- kiln_markers.h `KilnMarkersApi.get_compass_limit` @208 `1.0.0`
### KilnMarkersBridgeApi — 48 bytes
- kiln_markers.h `KilnMarkersBridgeApi.attach` @8 `0.2.17`
- kiln_markers.h `KilnMarkersBridgeApi.peer_up` @16 `0.2.17`
- kiln_markers.h `KilnMarkersBridgeApi.peer_down` @24 `0.2.17`
- kiln_markers.h `KilnMarkersBridgeApi.receive` @32 `0.2.17`
- kiln_markers.h `KilnMarkersBridgeApi.pump` @40 `0.2.17`

## services/kiln_markers_lab.h — service `kiln.markers.lab`
### KilnMarkersLabApi — 32 bytes
- kiln_markers_lab.h `KilnMarkersLabApi.follow_now` @8 `0.2.17` — The follow read of the owner's lease now, as a world's Post does it for a stored record (the lease's world...
- kiln_markers_lab.h `KilnMarkersLabApi.stats` @16 `0.2.17` — Counters (any thread).
- kiln_markers_lab.h `KilnMarkersLabApi.create_raw` @24 `0.2.17` — The game's immediate create on the server world with requested_id (0: the engine picks one), the template...

## services/kiln_markers_map.h — service `kiln.markers.map`
### KilnMarkersMapApi — 56 bytes
- kiln_markers_map.h `KilnMarkersMapApi.rows` @8 `0.2.33`
- kiln_markers_map.h `KilnMarkersMapApi.set_game_rules` @16 `0.2.41` — v2 (0.2.0-dev.32.13): check header.size >= offsetof(KilnMarkersMapApi, game_rows) + sizeof(void*) ----...
- kiln_markers_map.h `KilnMarkersMapApi.game_rows` @24 `0.2.41` — The game's rows of the normal map list at the last client step, as the game wrote them, with what the...
- kiln_markers_map.h `KilnMarkersMapApi.game_rows_detail` @32 `0.2.47` — v3 (upcoming mod API): check header.size before calling.
- kiln_markers_map.h `KilnMarkersMapApi.set_pin_scale` @40 `1.0.0` — 'owner''s size for the player's own map pins (1: the game's size), in place of the one it set before; 0...
- kiln_markers_map.h `KilnMarkersMapApi.pin_scale` @48 `1.0.0` — The scale in force.

## services/kiln_mod_values.h — service `kiln.mod-values`
### KilnModValuesApi — 72 bytes
- kiln_mod_values.h `KilnModValuesApi.owner_namespace` @8 `0.2.17` — The owner's namespace as UTF-8 with a NUL. *required (not NULL) gets the bytes it needs, NUL included (at...
- kiln_mod_values.h `KilnModValuesApi.describe` @16 `0.2.17` — Makes local_id known in the owner's namespace without activating it (labels, formats, kind for UI before...
- kiln_mod_values.h `KilnModValuesApi.define` @24 `0.2.17` — Describes and activates local_id (stats.own, server tick thread).
- kiln_mod_values.h `KilnModValuesApi.read` @32 `0.2.17` — A character's value, also of a character that is offline (stats.own, server tick thread).
- kiln_mod_values.h `KilnModValuesApi.change` @40 `0.2.17` — Changes a value of the owner's own namespace for a character in game (stats.own, server tick thread)....
- kiln_mod_values.h `KilnModValuesApi.read_synced` @48 `0.2.17` — Client, any thread (stats.sync): this player's copy of a value as the server last sent it, read with the...
- kiln_mod_values.h `KilnModValuesApi.subscribe` @56 `0.2.17` — fn(change, user) for each event of event_scope whose key passes qualified_filter: "namespace:id" (one...
- kiln_mod_values.h `KilnModValuesApi.unsubscribe` @64 `0.2.17` — Any thread.

## services/kiln_model_ref.h — service `kiln.internal.model_ref`
### KilnModelRefApi — 40 bytes
- kiln_model_ref.h `KilnModelRefApi.resolve` @8 `0.2.61`
- kiln_model_ref.h `KilnModelRefApi.generation` @16 `0.2.61` — Any thread.
- kiln_model_ref.h `KilnModelRefApi.status` @24 `0.2.61`
- kiln_model_ref.h `KilnModelRefApi.describe` @32 `0.2.79` — Since 0.2.0-dev.33.35.

## services/kiln_native_image.h — service `kiln.ui.native_image`
### KilnNativeImageApi — 72 bytes
- kiln_native_image.h `KilnNativeImageApi.pool_create` @8 `0.2.49` — 8 any thread
- kiln_native_image.h `KilnNativeImageApi.pool_destroy` @16 `0.2.49` — 16 any thread
- kiln_native_image.h `KilnNativeImageApi.supply` @24 `0.2.49` — 24 any thread
- kiln_native_image.h `KilnNativeImageApi.release` @32 `0.2.49` — 32 any thread
- kiln_native_image.h `KilnNativeImageApi.clear` @40 `0.2.49` — 40 any thread
- kiln_native_image.h `KilnNativeImageApi.resolve` @48 `0.2.49` — 48 main thread, draw pass
- kiln_native_image.h `KilnNativeImageApi.set_idle` @56 `0.2.49` — 56 hint: hidden layer, evict first
- kiln_native_image.h `KilnNativeImageApi.status` @64 `0.2.49` — 64 any thread

## services/kiln_net.h — service `kiln.net`
### KilnNetApi — 184 bytes
- kiln_net.h `KilnNetApi.status` @8
- kiln_net.h `KilnNetApi.subscribe` @16 — Every frame and peer event (either callback may be NULL).
- kiln_net.h `KilnNetApi.unsubscribe` @24
- kiln_net.h `KilnNetApi.send` @32 — One frame (1..max_frame bytes).
- kiln_net.h `KilnNetApi.peers` @40 — Peers up right now; 'count' gets the total even when it exceeds 'capacity'.
- kiln_net.h `KilnNetApi.peer_info` @48
- kiln_net.h `KilnNetApi.kick` @56 — Server side: refuse a game peer with the game's own login-failure message (reason =...
- kiln_net.h `KilnNetApi.peer_of_entity` @64 — The peer of a connected player's entity (server side).
- kiln_net.h `KilnNetApi.gate_set` @72 — KILN_NET_GATE_OFF lets held peers go on.
- kiln_net.h `KilnNetApi.gate_info` @80
- kiln_net.h `KilnNetApi.gate_release` @88 — Lets a held peer go on: its Gameplay Ready is processed in the next receive step.
- kiln_net.h `KilnNetApi.entity_withheld` @96 — 1 when this server-world entity is withheld from peers without proof, 0 when not, -1 when it can't be read.
- kiln_net.h `KilnNetApi.template_kiln_only` @104 — 1 when this template GUID (game byte order) is one only Kiln has, 0 when not, -1 without kiln.assets.
- kiln_net.h `KilnNetApi.withhold_set` @112 — Whether Kiln-only entities are kept from this peer ('on': a default for a new peer).
- kiln_net.h `KilnNetApi.lab_selftest` @120 — Lab transport only (else KILN_ERR_UNAVAILABLE), tick thread: drives the game's own code on the server...
- kiln_net.h `KilnNetApi.steam_status` @128 `0.2.12` — Steam peer-to-peer messages (see KilnSteamMessagesStatus); added v1 in 0.2.0-dev.30.3 (appended), check...
- kiln_net.h `KilnNetApi.steam_open` @136 `0.2.12`
- kiln_net.h `KilnNetApi.steam_close` @144 `0.2.12`
- kiln_net.h `KilnNetApi.steam_maintain` @152 `0.2.12`
- kiln_net.h `KilnNetApi.steam_send` @160 `0.2.12`
- kiln_net.h `KilnNetApi.steam_receive` @168 `0.2.12`
- kiln_net.h `KilnNetApi.steam_accept` @176 `0.2.12`

## services/kiln_net_holds.h — service `kiln.net.holds`
### KilnNetHoldsApi — 32 bytes
- kiln_net_holds.h `KilnNetHoldsApi.status` @8 `0.2.44`
- kiln_net_holds.h `KilnNetHoldsApi.hold` @16 `0.2.44` — Holds 'entity' back from every player's game but the local machine's and those of 'seen_by' (player...
- kiln_net_holds.h `KilnNetHoldsApi.release` @24 `0.2.44` — Lets 'entity' go: the games it was kept from get it queued again (when it is still relevant to them).

## services/kiln_nightlight.h — service `kiln.nightlight`
### KilnNightLightApi — 24 bytes
- kiln_nightlight.h `KilnNightLightApi.set` @8 `0.2.79` — The night to draw from now on, reached linearly over fade_seconds (0..3600, clamped). values NULL: the...
- kiln_nightlight.h `KilnNightLightApi.status` @16 `0.2.79`

## services/kiln_npcai.h — service `kiln.npcai`
### KilnNpcAiApi — 120 bytes
- kiln_npcai.h `KilnNpcAiApi.owner_open` @8 `0.2.0` — An owner for a mod's settings: the same name gives the same owner.
- kiln_npcai.h `KilnNpcAiApi.owner_release` @16 `0.2.0` — Drops everything the owner set.
- kiln_npcai.h `KilnNpcAiApi.relation_set` @24 `0.2.0` — Faction a toward faction b (0..255).
- kiln_npcai.h `KilnNpcAiApi.relation_get` @32 `0.2.0` — The table's relation of a toward b (KILN_REL_GAME when none).
- kiln_npcai.h `KilnNpcAiApi.entity_row` @40 `0.2.0` — Entity e toward every faction: 256 relations (KILN_REL_*), or NULL to clear.
- kiln_npcai.h `KilnNpcAiApi.pair_set` @48 `0.2.0` — Entity e toward entity other, for 'seconds' (0..86400, finite; 0: until cleared).
- kiln_npcai.h `KilnNpcAiApi.pair_clear` @56 `0.2.0` — Clears every pair and mark of e this owner set.
- kiln_npcai.h `KilnNpcAiApi.query` @64 `0.2.0` — What the game's checks answer for entity a about entity b, as the hooks answer them (Kiln's relation, else...
- kiln_npcai.h `KilnNpcAiApi.query_factions` @72 `0.2.0` — The same by faction value, the table, else HostileValue(a, b) and FriendValue(a, b).
- kiln_npcai.h `KilnNpcAiApi.status` @80 `0.2.0` — Thread-safe; entity counts and mapped count describe the last Pre.
- kiln_npcai.h `KilnNpcAiApi.entity_lifetime` @88 `0.2.0` — Added in v1; check header.size.
- kiln_npcai.h `KilnNpcAiApi.tick_step` @96 `0.2.0` — Added in v1; check header.size.
- kiln_npcai.h `KilnNpcAiApi.sight_set` @104 `0.2.74` — Added in v1 (0.2.0-dev.33.28); check header.size.
- kiln_npcai.h `KilnNpcAiApi.sight_get` @112 `0.2.74` — What counts for e now, a setting made in this step included.

## services/kiln_npcspeech.h — service `kiln.npcspeech`
### KilnNpcSpeechApi — 96 bytes
- kiln_npcspeech.h `KilnNpcSpeechApi.set` @8 `0.2.23` — The effective override of one NPC (the caller resolves owners and priorities). mode KILN_SPEECH_*; tags/n...
- kiln_npcspeech.h `KilnNpcSpeechApi.say` @16 `0.2.23` — One tag in the NPC's bubble for ms (1..KILN_SPEECH_MAX_SAY_MS); tag 0 or ms 0 ends a running Say.
- kiln_npcspeech.h `KilnNpcSpeechApi.text` @24 `0.2.23` — The texts of a loca tag: "text" or {"en": "...", "de": "..."} ("*" = every language), UTF-8 JSON.
- kiln_npcspeech.h `KilnNpcSpeechApi.clear_all` @32 `0.2.23` — Ends every override and Say (a world's end, a reset).
- kiln_npcspeech.h `KilnNpcSpeechApi.status` @40 `0.2.23` — Any thread.
- kiln_npcspeech.h `KilnNpcSpeechApi.set_lines` @48 `0.2.33` — since 0.2.0-dev.32 (appended; check header.size >= offsetof(KilnNpcSpeechApi, dialog_status) +...
- kiln_npcspeech.h `KilnNpcSpeechApi.next` @56 `0.2.33` — PICK_HOST lines: the index (0..n-1) the next open of that kind shows, or KILN_SPEECH_LINE_GAME; it stays...
- kiln_npcspeech.h `KilnNpcSpeechApi.events` @64 `0.2.33` — Up to max events since the last call, oldest first (*n of them).
- kiln_npcspeech.h `KilnNpcSpeechApi.dialog_status` @72 `0.2.33` — Any thread.
- kiln_npcspeech.h `KilnNpcSpeechApi.menu_say` @80 `0.2.33` — One text (a tag) in the speech box of the NPC's dialogue menu on this game: now if it is open, else when...
- kiln_npcspeech.h `KilnNpcSpeechApi.topics` @88 `0.2.33` — The NPC's Kiln topics (0..KILN_SPEECH_MAX_TOPICS; replaces the last call's, n 0 clears): rows after the...

## services/kiln_own_bones.h — service `kiln.internal.own_bones`
### KilnOwnBonesApi — 72 bytes
- kiln_own_bones.h `KilnOwnBonesApi.set_sets` @8 `0.2.79` — This owner's bone sets (count 0: none).
- kiln_own_bones.h `KilnOwnBonesApi.set_clips` @16 `0.2.79` — This owner's clips, the same way.
- kiln_own_bones.h `KilnOwnBonesApi.set_player_skeleton` @24 `0.2.79` — The parents of the player skeleton's 102 joints (0xffff: none), for where a bone is in the character.
- kiln_own_bones.h `KilnOwnBonesApi.set_playing` @32 `0.2.79` — The clips this owner plays on one character (count 0: none).
- kiln_own_bones.h `KilnOwnBonesApi.set_turns` @40 `0.2.79` — The bones this owner turns on one character (count 0: none).
- kiln_own_bones.h `KilnOwnBonesApi.drawn` @48 `0.2.79` — Where a bone of one character's set is.
- kiln_own_bones.h `KilnOwnBonesApi.clear_owner` @56 `0.2.79` — Forgets everything 'owner' gave.
- kiln_own_bones.h `KilnOwnBonesApi.status` @64 `0.2.79`

## services/kiln_pacing.h — service `kiln.pacing`
### KilnPacingApi — 48 bytes
- kiln_pacing.h `KilnPacingApi.sites` @8 `0.2.0` — The places this build has (KILN_PACING_*).
- kiln_pacing.h `KilnPacingApi.set_receiver` @16 `0.2.0` — The one receiver of loop and server waits (the managed half; either may be NULL).
- kiln_pacing.h `KilnPacingApi.arm` @24 `0.2.0` — Which places deliver now (KILN_PACING_LOOP_WAIT | MESSAGE_WAIT | SERVER_WAIT).
- kiln_pacing.h `KilnPacingApi.cap_task_workers` @32 `0.2.0` — Caps the worker threads each task group starts with (0: leave a group).
- kiln_pacing.h `KilnPacingApi.status` @40 `0.2.0`

## services/kiln_pets.h — service `kiln.pets`
### KilnPetsApi — 128 bytes
- kiln_pets.h `KilnPetsApi.bind` @8 `0.2.33` — A guard row for a body the owner bound in kiln.creature_control.
- kiln_pets.h `KilnPetsApi.activate` @16 `0.2.33` — A staging row becomes a pet's guarded body (its final lease is Active).
- kiln_pets.h `KilnPetsApi.inspect_body` @24 `0.2.33` — The row now.
- kiln_pets.h `KilnPetsApi.collect_dirty` @32 `0.2.33` — Up to 'capacity' rows with DownPending or ProtectionLost, oldest latch first; *needs_rescan = 1 when more...
- kiln_pets.h `KilnPetsApi.retire_binding` @40 `0.2.33` — The owner destroyed the body: its row goes (the broker keeps its root denied for the world epoch).
- kiln_pets.h `KilnPetsApi.death_policy` @48 `0.2.33` — kiln.decisions' native death guard: KILN_DEATH_GUARD_SKIP (1) for a guarded body (latching DownPending...
- kiln_pets.h `KilnPetsApi.hit_policy` @56 `0.2.33` — The pet target rule for one hit: KILN_PET_HIT_DENY (1) denies the whole hit before ApplyHit (no health...
- kiln_pets.h `KilnPetsApi.involved` @64 `0.2.33` — 1 when the entity is a guarded pet body of this world epoch (kiln.combat asks before it reads anything).
- kiln_pets.h `KilnPetsApi.set_owner_entity` @72 `0.2.33` — The owner's player entity changed (a login): owner heals and hostile pairs follow it.
- kiln_pets.h `KilnPetsApi.set_hostile` @80 `0.2.33` — Declares (on 1) or ends (on 0) a consensual hostility between two player entities, for pets of the...
- kiln_pets.h `KilnPetsApi.withdraw` @88 `0.2.33` — Two-phase protection loss, phase 1: every row is marked ProtectionLost at once (and stays guarded); new...
- kiln_pets.h `KilnPetsApi.state_publish` @96 `0.2.33` — since 0.2.0-dev.32 round 3, the Gate (appended; check header.size >= offsetof(KilnPetsApi, state_noted) +...
- kiln_pets.h `KilnPetsApi.state_noted` @104 `0.2.33`
- kiln_pets.h `KilnPetsApi.state_take` @112 `1.0.0` — petState's actions asked through the Gate (summon, dismiss, command, revive, release). kiln.pets checks...
- kiln_pets.h `KilnPetsApi.state_answer` @120 `1.0.0`

## services/kiln_pins.h — service `kiln.pins`
### KilnPinsApi — 56 bytes
- kiln_pins.h `KilnPinsApi.status` @8 `0.2.35` — UNAVAILABLE on a dedicated server or with no supported personal-pin capability; fills diagnostics for a...
- kiln_pins.h `KilnPinsApi.snapshot` @16 `0.2.35` — Copies one consistent published snapshot. *count is the total required, not the number copied.
- kiln_pins.h `KilnPinsApi.subscribe` @24 `0.2.35` — No initial replay: obtain the initial state from snapshot.
- kiln_pins.h `KilnPinsApi.unsubscribe` @32 `0.2.35` — Waits for a callback running elsewhere, so the callback must return; inside its own callback it removes it...
- kiln_pins.h `KilnPinsApi.create` @40 `0.2.35` — Both queue calls copy their inputs and return immediately.
- kiln_pins.h `KilnPinsApi.remove` @48 `0.2.35`

## services/kiln_player_action_holds.h — service `kiln.player_action_holds`
### KilnPlayerActionHoldsApi — 48 bytes
- kiln_player_action_holds.h `KilnPlayerActionHoldsApi.status` @8 `0.2.58`
- kiln_player_action_holds.h `KilnPlayerActionHoldsApi.acquire` @16 `0.2.58`
- kiln_player_action_holds.h `KilnPlayerActionHoldsApi.release` @24 `0.2.58`
- kiln_player_action_holds.h `KilnPlayerActionHoldsApi.is_installed` @32 `0.2.58` — True if this live hold is installed locally or confirmed by its current peer.
- kiln_player_action_holds.h `KilnPlayerActionHoldsApi.acquire_ex` @40 `1.0.0` — Appended in 1.0 (check header.size >= 48): acquire with KILN_PLAYER_HOLD_FLAG_* (e.g. cut already-running...

## services/kiln_playeranim.h — service `kiln.playeranim`
### KilnPlayerAnimApi — 224 bytes
- kiln_playeranim.h `KilnPlayerAnimApi.state` @8 `0.2.1` — KILN_PA_*
- kiln_playeranim.h `KilnPlayerAnimApi.graph_hash` @16 `0.2.1` — 16 hex digits: the first 8 bytes of SHA-256 over the served graph's bytes.
- kiln_playeranim.h `KilnPlayerAnimApi.game_state` @24 `0.2.1` — name: "State", "Machine/State", or "0x" plus eight hex digits (entry id).
- kiln_playeranim.h `KilnPlayerAnimApi.game_state_ids` @32 `0.2.1` — Every id that enters that state (out_count is set even when capacity is too small).
- kiln_playeranim.h `KilnPlayerAnimApi.mod_state` @40 `0.2.1` — KILN_ERR_NOT_FOUND: the mod defines no such state.
- kiln_playeranim.h `KilnPlayerAnimApi.state_count` @48 `0.2.1` — Every state mods define, by mod id, then name (UTF-8 bytes).
- kiln_playeranim.h `KilnPlayerAnimApi.state_at` @56 `0.2.1`
- kiln_playeranim.h `KilnPlayerAnimApi.define_json` @64 `0.2.1` — A transient OnBoot declaration: {"mod","generation","name","playerState"} (a player-states.json entry...
- kiln_playeranim.h `KilnPlayerAnimApi.prune_pending` @72 `0.2.1` — Reserved, currently returns KILN_ERR_UNAVAILABLE.
- kiln_playeranim.h `KilnPlayerAnimApi.status_json` @80 `0.2.1` — JSON: state, hash, the states with status and reason, the machines touched, bytes before and after, the...
- kiln_playeranim.h `KilnPlayerAnimApi.game_state_at` @88 `0.2.1` — The index-th state with that name, in the graph's order (index \< the *out_matches game_state gives). name...
- kiln_playeranim.h `KilnPlayerAnimApi.game_state_ids_at` @96 `0.2.1` — Every id that enters the index-th state with that name (out_count is set even when capacity is too small).
- kiln_playeranim.h `KilnPlayerAnimApi.villager_state` @104 `0.2.30` — the villager graph (appended in 0.2.0-dev.31.33, villager combat; check header.size before calling) ----...
- kiln_playeranim.h `KilnPlayerAnimApi.villager_graph_hash` @112 `0.2.30` — 16 hex digits of the served villager graph (as graph_hash); "0000000000000000" when it is the game's own.
- kiln_playeranim.h `KilnPlayerAnimApi.villager_enters` @120 `0.2.30` — 1: the served villager graph enters a state on this state-input id (the FNV-1a-32 of the state GUID a...
- kiln_playeranim.h `KilnPlayerAnimApi.capture` @128 `0.2.58` — Runtime actor animation.
- kiln_playeranim.h `KilnPlayerAnimApi.locomotion` @136 `0.2.58`
- kiln_playeranim.h `KilnPlayerAnimApi.sequence_asset` @144 `0.2.58` — Looks up a registered actor or pose sequence by its full GUID.
- kiln_playeranim.h `KilnPlayerAnimApi.sequence_frame` @152 `0.2.58`
- kiln_playeranim.h `KilnPlayerAnimApi.sequence_change` @160 `0.2.58` — Start a proven sequence when idle or when the given ticket still owns the actor.
- kiln_playeranim.h `KilnPlayerAnimApi.pose_info` @168 `0.2.74` — a pose's numbers (appended in 0.2.0-dev.33.28; check header.size before calling) ---- Any thread.
- kiln_playeranim.h `KilnPlayerAnimApi.pose_numbers` @176 `0.2.74` — Server tick outside programs.
- kiln_playeranim.h `KilnPlayerAnimApi.clock` @184 `0.2.74` — Server tick outside programs.
- kiln_playeranim.h `KilnPlayerAnimApi.graph_info` @192 `0.2.78` — any animation graph (appended in 0.2.0-dev.33.33; check header.size before calling) ---- Any thread. guid...
- kiln_playeranim.h `KilnPlayerAnimApi.graph_enters` @200 `0.2.78` — Any thread. *out = 1 when the served graph enters a state on this state-input id (the FNV-1a-32 of the...
- kiln_playeranim.h `KilnPlayerAnimApi.villager_legacy_hash` @208 `1.0.0` — Since 1.0.
- kiln_playeranim.h `KilnPlayerAnimApi.villager_crafter_hash` @216 `1.0.0` — Since 1.0.

## services/kiln_players.h — service `kiln.players`
### KilnPlayersApi — 120 bytes
- kiln_players.h `KilnPlayersApi.status` @8
- kiln_players.h `KilnPlayersApi.list` @16 — Players of the last scan, in slot order. *out_count = how many there are; when that is more than capacity...
- kiln_players.h `KilnPlayersApi.get` @24 — By player entity id (any state).
- kiln_players.h `KilnPlayersApi.find_name` @32 — By name: exact match first, then ASCII case-insensitive; an in-game player wins over one joining/leaving.
- kiln_players.h `KilnPlayersApi.find_steam_id` @40
- kiln_players.h `KilnPlayersApi.position` @48 — Position in metres.
- kiln_players.h `KilnPlayersApi.events` @56 — Events with seq > after_seq, oldest first, from a ring of the last 64. *out_count = how many were written...
- kiln_players.h `KilnPlayersApi.last_seq` @64
- kiln_players.h `KilnPlayersApi.subscribe` @72
- kiln_players.h `KilnPlayersApi.unsubscribe` @80
- kiln_players.h `KilnPlayersApi.raw_slot` @88 — Tick thread: one record + BasicPlayerInfos entry, raw.
- kiln_players.h `KilnPlayersApi.replay_log` @96 — Testing: runs a fresh log tracker (the same code the service uses on the live log) over 'lines' (one game...
- kiln_players.h `KilnPlayersApi.probe_position` @104 — Diagnostics, tick thread: the position path used for players (GetEntityTransform on the captured server...
- kiln_players.h `KilnPlayersApi.character_name` @112 `0.2.47` — Appended for mod API 0.2.47.

## services/kiln_playerstate.h — service `kiln.playerstate`
### KilnPlayerStateApi — 264 bytes
- kiln_playerstate.h `KilnPlayerStateApi.status` @8 `0.2.9`
- kiln_playerstate.h `KilnPlayerStateApi.source_info` @16 `0.2.9` — The sources (index 1..KILN_PLAYERSTATE_SOURCES-1) and the names of their values, as this build has them.
- kiln_playerstate.h `KilnPlayerStateApi.enum_entry` @24 `0.2.9`
- kiln_playerstate.h `KilnPlayerStateApi.scan` @32 `0.2.9` — Reads 'count' players into 'out' (each with out[i].size set by the caller).
- kiln_playerstate.h `KilnPlayerStateApi.equipment` @40 `0.2.9`
- kiln_playerstate.h `KilnPlayerStateApi.equipment_slot_name` @48 `0.2.9`
- kiln_playerstate.h `KilnPlayerStateApi.buffs` @56 `0.2.9`
- kiln_playerstate.h `KilnPlayerStateApi.slot_item` @64 `0.2.9` — An item stack in a slot (InventorySlotId as in KilnPlayerAction.used_slot).
- kiln_playerstate.h `KilnPlayerStateApi.item_info` @72 `0.2.9`
- kiln_playerstate.h `KilnPlayerStateApi.sequence_name` @80 `0.2.9` — The running sub-sequence's name in the game's data: "UseItem_Food_Buff", "Movement_Tool_HangGlider_Start".
- kiln_playerstate.h `KilnPlayerStateApi.cancel_action` @88 `0.2.9` — Stops the sequence the actor runs, the way the game ends one whose keep-alive failed, if it is still this...
- kiln_playerstate.h `KilnPlayerStateApi.lab_use_item` @96 `0.2.9` — Test labs only (environment KILN_PLAYERSTATE_LAB=1, else KILN_ERR_UNAVAILABLE): starts a sequence with a...
- kiln_playerstate.h `KilnPlayerStateApi.local_player` @104 `0.2.9` — A joined client's or a host's own player; 0 on a dedicated server, in the menu.
- kiln_playerstate.h `KilnPlayerStateApi.client_action_info` @112 `0.2.9` — The versioned client actions of this build, 0..n-1; KILN_ERR_NOT_FOUND past the end.
- kiln_playerstate.h `KilnPlayerStateApi.client_action_bytes` @120 `0.2.9` — The action's struct as PlayerInput holds it now.
- kiln_playerstate.h `KilnPlayerStateApi.client_action_cancel` @128 `0.2.9` — Cancels the held action (entity, index): client_action_decide with cancel 1 for its version.
- kiln_playerstate.h `KilnPlayerStateApi.client_action_hold` @136 `0.2.9` — Holding client actions, so a listener can cancel them.
- kiln_playerstate.h `KilnPlayerStateApi.client_action_held` @144 `0.2.9` — The held actions not listed before (each out[i].size set by the caller).
- kiln_playerstate.h `KilnPlayerStateApi.client_action_decide` @152 `0.2.9` — cancel 0: let it run; 1: cancel it.
- kiln_playerstate.h `KilnPlayerStateApi.aim` @160 `0.2.9` — since 0.2.0-dev.27: check header.size ---- The player's camera (KilnPlayerAim).
- kiln_playerstate.h `KilnPlayerStateApi.client_action_interest` @168 `0.2.9` — since 0.2.0-dev.29: check header.size ---- A selective hold (kiln.decisions' typed equipment verdict)...
- kiln_playerstate.h `KilnPlayerStateApi.attributes_field` @176 `0.2.56` — since 0.2.0-dev.32.37: check header.size ---- The game's Attributes screen...
- kiln_playerstate.h `KilnPlayerStateApi.attributes_bytes` @184 `0.2.56`
- kiln_playerstate.h `KilnPlayerStateApi.input_fields` @192 `0.2.58` — Read-only server input. input_fields is the build's supported field mask (0 when intake is unavailable).
- kiln_playerstate.h `KilnPlayerStateApi.input_session` @200 `0.2.58`
- kiln_playerstate.h `KilnPlayerStateApi.read_input` @208 `0.2.58`
- kiln_playerstate.h `KilnPlayerStateApi.gear_visibility` @216 `0.2.58` — Per-slot gear visibility read and tracked write (PlayerState.playerStateMask Hide* bits). gear_visibility...
- kiln_playerstate.h `KilnPlayerStateApi.set_gear_visibility` @224 `0.2.58`
- kiln_playerstate.h `KilnPlayerStateApi.release_gear_visibility` @232 `0.2.62` — since 0.2.0-dev.33.4: check header.size ---- release_gear_visibility: server world thread (Pre/Post) only.
- kiln_playerstate.h `KilnPlayerStateApi.auto_collect` @240 `1.0.0` — The player's own game option "auto-collect loose loot" (PlayerSettingFlags.AutoCollectLooseLoot), which...
- kiln_playerstate.h `KilnPlayerStateApi.set_auto_collect` @248 `1.0.0`
- kiln_playerstate.h `KilnPlayerStateApi.updraft` @256 `1.0.0` — The glider's updraft on a player.

## services/kiln_preview.h — service `kiln.preview`
### KilnPreviewApi — 80 bytes
- kiln_preview.h `KilnPreviewApi.create` @8 `0.2.35`
- kiln_preview.h `KilnPreviewApi.resize` @16 `0.2.35`
- kiln_preview.h `KilnPreviewApi.info` @24 `0.2.35`
- kiln_preview.h `KilnPreviewApi.release` @32 `0.2.35`
- kiln_preview.h `KilnPreviewApi.image` @40 `0.2.35`
- kiln_preview.h `KilnPreviewApi.status` @48 `0.2.35`
- kiln_preview.h `KilnPreviewApi.set_rotation` @56 `0.2.51` — Queues a yaw rotation in radians (0 = default front view); last value wins on the next frame. v2...
- kiln_preview.h `KilnPreviewApi.create_entity` @64 `0.2.63` — Optional v2 tail (0.2.0-dev.33.7).
- kiln_preview.h `KilnPreviewApi.local_silhouette` @72 `1.0.0` — Optional v2 tail (1.0).

## services/kiln_profile.h — service `kiln.profile`
### KilnProfileApi — 96 bytes
- kiln_profile.h `KilnProfileApi.mode` @8 — KILN_PROFILE_*
- kiln_profile.h `KilnProfileApi.id` @16 — profile "id" (launcher profile id), empty for LEGACY / NO_MODS / INVALID
- kiln_profile.h `KilnProfileApi.name` @24 — profile "name" for logs and the launcher, empty when none
- kiln_profile.h `KilnProfileApi.generation` @32
- kiln_profile.h `KilnProfileApi.count` @40
- kiln_profile.h `KilnProfileApi.get` @48 — KILN_ERR_NOT_FOUND past the end or for an unknown kind; KILN_ERR_INVALID_ARGUMENT when out is NULL or its...
- kiln_profile.h `KilnProfileApi.dropins` @56 — Bit (1u \<\< KILN_PROFILE_KIND_*) set: also load what sits in that kind's drop-in folder (kiln/mods...
- kiln_profile.h `KilnProfileApi.config_dir` @64 — mod configs: profile "configDir", else \<game>/kiln/config
- kiln_profile.h `KilnProfileApi.data_dir` @72 — per-mod data root: profile "dataDir", else \<game>/kiln/data
- kiln_profile.h `KilnProfileApi.json` @80 — the profile file's text as read (INVALID: the error), empty when none
- kiln_profile.h `KilnProfileApi.known_mods` @88 `1.0.0` — Appended (1.0, kiln#389): check header.size >= sizeof(KilnProfileApi) before calling.

## services/kiln_progress.h — service `kiln.progress`
### KilnProgressApi — 48 bytes
- kiln_progress.h `KilnProgressApi.begin` @8 `0.2.0` — Starts a task with a title (the window's heading: "Preparing the game data for EML mods").
- kiln_progress.h `KilnProgressApi.update` @16 `0.2.0` — The line under the title and the bar: done of total (any unit; total 0 = no total known, the bar moves on...
- kiln_progress.h `KilnProgressApi.end` @24 `0.2.0` — The task is over.
- kiln_progress.h `KilnProgressApi.step` @32 `0.2.2` — v2, since 0.2.0-dev.27: what the start is doing, \<game>/kiln/state/progress.json ---- Check header.size >=...
- kiln_progress.h `KilnProgressApi.mark` @40 `0.2.2`

## services/kiln_queries.h — service `kiln.queries`, `kiln.queries.cells`
### KilnQueriesApi — 240 bytes
- kiln_queries.h `KilnQueriesApi.ray_voxels` @8 `0.2.3`
- kiln_queries.h `KilnQueriesApi.entities` @16 `0.2.3`
- kiln_queries.h `KilnQueriesApi.path_submit` @24 `0.2.3`
- kiln_queries.h `KilnQueriesApi.path_cancel` @32 `0.2.3`
- kiln_queries.h `KilnQueriesApi.path_poll` @40 `0.2.3`
- kiln_queries.h `KilnQueriesApi.path_retire` @48 `0.2.3`
- kiln_queries.h `KilnQueriesApi.ray_voxels_by` @56 `0.2.33` — since 0.2.0-dev.32 (the Gate, lane G10).
- kiln_queries.h `KilnQueriesApi.entities_by` @64 `0.2.33`
- kiln_queries.h `KilnQueriesApi.water` @72 `0.2.42` — since 0.2.0-dev.32.14.
- kiln_queries.h `KilnQueriesApi.water_add` @80 `0.2.45` — since 0.2.0-dev.32.17.
- kiln_queries.h `KilnQueriesApi.water_remove` @88 `0.2.45`
- kiln_queries.h `KilnQueriesApi.water_clear_box` @96 `0.2.45`
- kiln_queries.h `KilnQueriesApi.path_submit_ex` @104 `0.2.47` — Tick thread, between steps.
- kiln_queries.h `KilnQueriesApi.path_poll_ex` @112 `0.2.47` — Any thread, one consumer per owner.
- kiln_queries.h `KilnQueriesApi.door_bind` @120 `0.2.47` — Door state/set/lock: server tick thread, outside programs.
- kiln_queries.h `KilnQueriesApi.door_state` @128 `0.2.47`
- kiln_queries.h `KilnQueriesApi.door_set` @136 `0.2.47`
- kiln_queries.h `KilnQueriesApi.door_lock` @144 `0.2.47`
- kiln_queries.h `KilnQueriesApi.door_release_owner` @152 `0.2.47`
- kiln_queries.h `KilnQueriesApi.playable_bounds` @160 `0.2.51` — playable_bounds: any thread (a copy of what the game's setter last gave).
- kiln_queries.h `KilnQueriesApi.shroud_sample` @168 `0.2.51`
- kiln_queries.h `KilnQueriesApi.placement_origins_by` @176 `0.2.58` — Since dev.33.
- kiln_queries.h `KilnQueriesApi.placement_volume_by` @184 `0.2.58` — Checked overworld body volume. checks bit 0 requests all intersecting voxel cells and bit 1 the live...
- kiln_queries.h `KilnQueriesApi.coverage` @192 `0.2.61` — Tick thread, between steps (as ray_voxels).
- kiln_queries.h `KilnQueriesApi.water_lakes` @200 `0.2.63` — since 0.2.0-dev.33.7 at offset 200 (check header.size; queries.water_lakes). ---- water_lakes: tick...
- kiln_queries.h `KilnQueriesApi.water_lake_set` @208 `0.2.63`
- kiln_queries.h `KilnQueriesApi.ray_usage` @216 `1.0.0` — ray_usage: tick thread.
- kiln_queries.h `KilnQueriesApi.colliders_by` @224 `1.0.0` — colliders_by: tick thread.
- kiln_queries.h `KilnQueriesApi.entities_with_by` @232 `1.0.0` — As entities_by, of the entities that also have the per-entity component 'component', a name as...
### KilnQueriesCellsApi — 32 bytes
- kiln_queries.h `KilnQueriesCellsApi.ground` @8 `0.2.74` — 'owner': the asking mod's KilnOwner, 0: none.
- kiln_queries.h `KilnQueriesCellsApi.cast` @16 `0.2.74`
- kiln_queries.h `KilnQueriesCellsApi.box` @24 `1.0.0` — Since 1.0 (check header.size).

## services/kiln_registry.h — service `kiln.registry`
### KilnRegistryApi — 112 bytes
- kiln_registry.h `KilnRegistryApi.status` @8 `0.2.17` — Where the registry stands, as one snapshot.
- kiln_registry.h `KilnRegistryApi.schema_json` @16 `0.2.17` — The registry schemas (schema/registry/\<registry>.json: registries, fields with type, range, unit, applies...
- kiln_registry.h `KilnRegistryApi.field_info` @24 `0.2.17` — One field: "\<registry>.\<field>" ("items.maxStack", "items.damage.fire").
- kiln_registry.h `KilnRegistryApi.subscribe_stage` @32 `0.2.17` — A mod's turn in each stage (the native form of C#'s Mod.OnRegistry; Kiln.Host uses it for every Kiln mod...
- kiln_registry.h `KilnRegistryApi.submit` @40 `0.2.17` — One IR batch (schema/registry-ir.schema.json) of owner's.
- kiln_registry.h `KilnRegistryApi.read` @48 `0.2.17` — One field of one entry in a view (KILN_REGISTRY_VIEW_*), as JSON (a number, true/false, a name, an id, a...
- kiln_registry.h `KilnRegistryApi.select` @56 `0.2.17` — The ids a selector names in a view, as a JSON array in the registry's order. selector_json: an IR...
- kiln_registry.h `KilnRegistryApi.report_json` @64 `0.2.17` — The body of state/registry.json for the current generation (schema/state-registry.schema.json): every...
- kiln_registry.h `KilnRegistryApi.subscribe_ready` @72 `0.2.17` — fn runs at START, on the stage thread right after the stage, and at each WORLDLOAD (each application of...
- kiln_registry.h `KilnRegistryApi.unsubscribe` @80 `0.2.17` — Removes a subscription of subscribe_stage or subscribe_ready.
- kiln_registry.h `KilnRegistryApi.set_names` @88 `0.2.33` — The names state/registry.json gives its rows (fields, conflicts, refused, added, removed: "displayName"...
- kiln_registry.h `KilnRegistryApi.lore_notes` @96 `0.2.76` — The game's lore notes and what mods show in them, since 0.2.0-dev.33.30 (appended after set_names: check...
- kiln_registry.h `KilnRegistryApi.decode_progress` @104 `1.0.0` — Wait-free snapshot of the registry stage's base game-data decode progress, since 1.0 (appended after...

## services/kiln_registry_declared.h — service `kiln.registry.declared`
### KilnRegistryDeclaredApi — 80 bytes
- kiln_registry_declared.h `KilnRegistryDeclaredApi.declare` @8 `0.2.33` — Declares a registry from its schema document, as owner's mod (a native mod's or a plugin's owner...
- kiln_registry_declared.h `KilnRegistryDeclaredApi.entries` @16 `0.2.33` — A binder registry's entries, {"\<kiln id>": {"\<field>": \<value>, ...}}, replacing the ones given before...
- kiln_registry_declared.h `KilnRegistryDeclaredApi.resolved_json` @24 `0.2.33` — One declared registry's resolved values: {"registry", "generation", "backend", "staged", "entries"...
- kiln_registry_declared.h `KilnRegistryDeclaredApi.read` @32 `0.2.33` — One value as JSON. view: KILN_REGISTRY_VIEW_BASE (0) or KILN_REGISTRY_VIEW_RESOLVED (2).
- kiln_registry_declared.h `KilnRegistryDeclaredApi.change` @40 `0.2.33` — A live change of declared registries after the stage: one IR document of owner's mod (kiln.registry's edit...
- kiln_registry_declared.h `KilnRegistryDeclaredApi.revert` @48 `0.2.33`
- kiln_registry_declared.h `KilnRegistryDeclaredApi.subscribe` @56 `0.2.33` — fn gets a declared registry's resolved values at the stage's end and after every change ("*": every...
- kiln_registry_declared.h `KilnRegistryDeclaredApi.unsubscribe` @64 `0.2.33`
- kiln_registry_declared.h `KilnRegistryDeclaredApi.list_json` @72 `0.2.33` — Every declaration: [{"registry", "declaredBy", "source", "backend", "schema"}], and the refused ones.

## services/kiln_registry_live.h — service `kiln.registry.live`
### KilnRegistryLiveApi — 56 bytes
- kiln_registry_live.h `KilnRegistryLiveApi.begin` @8 `0.2.17`
- kiln_registry_live.h `KilnRegistryLiveApi.submit` @16 `0.2.17`
- kiln_registry_live.h `KilnRegistryLiveApi.commit` @24 `0.2.17`
- kiln_registry_live.h `KilnRegistryLiveApi.revert` @32 `0.2.17`
- kiln_registry_live.h `KilnRegistryLiveApi.read` @40 `0.2.17`
- kiln_registry_live.h `KilnRegistryLiveApi.status` @48 `0.2.17`

## services/kiln_registry_view.h — service `kiln.registry.view`
### KilnRegistryViewApi — 64 bytes
- kiln_registry_view.h `KilnRegistryViewApi.views_json` @8 `0.2.33` — Every view: {"format": 1, "views": [{"name", "tier": "stable" | "advanced", "fields": n, "registry"?...
- kiln_registry_view.h `KilnRegistryViewApi.fields_json` @16 `0.2.33` — One view's fields: {"view", "tier", "fields": [{"path", "type": "int" | "float" | "bool" | "enum" |...
- kiln_registry_view.h `KilnRegistryViewApi.read` @24 `0.2.33` — One field of one entry, as JSON.
- kiln_registry_view.h `KilnRegistryViewApi.select` @32 `0.2.33` — The ids a selector names, as a JSON array in the view's order: an id, a case-insensitive glob over ids...
- kiln_registry_view.h `KilnRegistryViewApi.entry_json` @40 `0.2.33` — Every field of one entry: {"view", "id", "tier", "fields": {"\<path>": value}, "refused": {"\<path>"...
- kiln_registry_view.h `KilnRegistryViewApi.kind_fields_json` @48 `0.2.33` — (since 0.2.0-dev.32 J1d; header.size >= 56) The fields of one kind of a variant field, kind =...
- kiln_registry_view.h `KilnRegistryViewApi.read_many_json` @56 `0.2.33` — (since 0.2.0-dev.32; header.size >= 64) Many fields of many entries in one call, each value and each...

## services/kiln_render.h — service `kiln.render`
### KilnRenderApi — 480 bytes
- kiln_render.h `KilnRenderApi.status` @8 `0.2.0`
- kiln_render.h `KilnRenderApi.acquire_frames` @16 `0.2.0`
- kiln_render.h `KilnRenderApi.release` @24 `0.2.0`
- kiln_render.h `KilnRenderApi.camera` @32 `0.2.0` — camera: KILN_ERR_UNAVAILABLE when feature render.camera is off (out->available = 0, the rest zero)....
- kiln_render.h `KilnRenderApi.world_to_screen` @40 `0.2.0`
- kiln_render.h `KilnRenderApi.line` @48 `0.2.0`
- kiln_render.h `KilnRenderApi.rect` @56 `0.2.0`
- kiln_render.h `KilnRenderApi.circle` @64 `0.2.0` — segments 0 = automatic
- kiln_render.h `KilnRenderApi.triangle` @72 `0.2.0`
- kiln_render.h `KilnRenderApi.polyline` @80 `0.2.0` — xy = count pairs; filled draws a convex polygon
- kiln_render.h `KilnRenderApi.text` @88 `0.2.0` — size 0 = the default font size; flags KILN_RENDER_TEXT_*
- kiln_render.h `KilnRenderApi.text_size` @96 `0.2.0`
- kiln_render.h `KilnRenderApi.image` @104 `0.2.0` — an image from kiln.ui image_load, stretched over the rectangle; uv 0..1; tint 0xFFFFFFFF = as is
- kiln_render.h `KilnRenderApi.outline` @112 `0.2.13` — outlines (v2, since 0.2.0-dev.30.3; check header.size, see "Outlines" above; any thread) ---- outline: a...
- kiln_render.h `KilnRenderApi.outline_info` @120 `0.2.13`
- kiln_render.h `KilnRenderApi.outline_remove` @128 `0.2.13`
- kiln_render.h `KilnRenderApi.outline_clear` @136 `0.2.13`
- kiln_render.h `KilnRenderApi.outline_status` @144 `0.2.13`
- kiln_render.h `KilnRenderApi.text_styled` @152 `0.2.35` — styled text (v4, since 0.2.0-dev.32.2; inside a frame callback) ---- Check header.size >=...
- kiln_render.h `KilnRenderApi.outline_shape` @160 `0.2.41` — mesh shapes (v5, since 0.2.0-dev.32.13; any thread) ---- Check header.size >= offsetof(KilnRenderApi...
- kiln_render.h `KilnRenderApi.outline_shape_status` @168 `0.2.41`
- kiln_render.h `KilnRenderApi.image_quad` @176 `0.2.42` — v6 (since 0.2.0-dev.32.14; check header.size >= offsetof(KilnRenderApi, texture_status) + sizeof(void*))...
- kiln_render.h `KilnRenderApi.texture_create` @184 `0.2.42`
- kiln_render.h `KilnRenderApi.texture_capture` @192 `0.2.42`
- kiln_render.h `KilnRenderApi.texture_info` @200 `0.2.42`
- kiln_render.h `KilnRenderApi.texture_image` @208 `0.2.42`
- kiln_render.h `KilnRenderApi.texture_read` @216 `0.2.42`
- kiln_render.h `KilnRenderApi.texture_release` @224 `0.2.42`
- kiln_render.h `KilnRenderApi.texture_clear` @232 `0.2.42`
- kiln_render.h `KilnRenderApi.texture_status` @240 `0.2.42`
- kiln_render.h `KilnRenderApi.faces_create` @248 `0.2.44` — v7 (since 0.2.0-dev.32.16; check header.size >= offsetof(KilnRenderApi, faces_status) + sizeof(void*))...
- kiln_render.h `KilnRenderApi.faces_set` @256 `0.2.44`
- kiln_render.h `KilnRenderApi.faces_options` @264 `0.2.44`
- kiln_render.h `KilnRenderApi.faces_info` @272 `0.2.44`
- kiln_render.h `KilnRenderApi.faces_release` @280 `0.2.44`
- kiln_render.h `KilnRenderApi.faces_clear` @288 `0.2.44`
- kiln_render.h `KilnRenderApi.faces_status` @296 `0.2.44`
- kiln_render.h `KilnRenderApi.gpu_frames` @304 `0.2.45` — v8 (since 0.2.0-dev.32.17; check header.size >= offsetof(KilnRenderApi, gpu_frames) + sizeof(void*)) ----...
- kiln_render.h `KilnRenderApi.surface_create` @312 `0.2.61` — scene surfaces (0.2.0-dev.33.3, appended without a version bump: check header.size >=...
- kiln_render.h `KilnRenderApi.surface_info` @320 `0.2.61`
- kiln_render.h `KilnRenderApi.surface_release` @328 `0.2.61`
- kiln_render.h `KilnRenderApi.surface_clear` @336 `0.2.61`
- kiln_render.h `KilnRenderApi.surface_status` @344 `0.2.61`
- kiln_render.h `KilnRenderApi.glow_set` @352 `0.2.65` — held-weapon mesh glow (0.2.0-dev.33.10, appended without a version bump: check header.size >=...
- kiln_render.h `KilnRenderApi.glow_clear` @360 `0.2.65`
- kiln_render.h `KilnRenderApi.glow_clear_owner` @368 `0.2.65`
- kiln_render.h `KilnRenderApi.glow_status` @376 `0.2.65`
- kiln_render.h `KilnRenderApi.overlay_image_create` @384 `1.0.0` — whole-character overlays (1.0, appended without a version bump: check header.size >=...
- kiln_render.h `KilnRenderApi.overlay_image_destroy` @392 `1.0.0`
- kiln_render.h `KilnRenderApi.overlay_set` @400 `1.0.0`
- kiln_render.h `KilnRenderApi.overlay_clear_owner` @408 `1.0.0`
- kiln_render.h `KilnRenderApi.overlay_status` @416 `1.0.0`
- kiln_render.h `KilnRenderApi.model_colors_set` @424 `0.2.74` — colours of one entity's model (0.2.0-dev.33.28, appended without a version bump: check header.size >=...
- kiln_render.h `KilnRenderApi.model_colors_clear` @432 `0.2.74`
- kiln_render.h `KilnRenderApi.model_colors_clear_owner` @440 `0.2.74`
- kiln_render.h `KilnRenderApi.model_colors_status` @448 `0.2.74`
- kiln_render.h `KilnRenderApi.texture_set_pixels` @456 `1.0.0` — pixel upload (1.0, issue #440, appended at 456 without a version bump: check header.size >=...
- kiln_render.h `KilnRenderApi.texture_set_png` @464 `1.0.0`
- kiln_render.h `KilnRenderApi.texture_reads` @472 `1.0.0`
