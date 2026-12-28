# Native ABI rows (mod API 1.0.0): part 4 of 5

One line per row: header, `Table.row`, @offset, mod API, comment (native.md says more).

## services/kiln_render.h — service `kiln.render`
### KilnRenderApi — 624 bytes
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
- kiln_render.h `KilnRenderApi.surface_probe` @480 `1.0.0` — 1.0.
- kiln_render.h `KilnRenderApi.surface_probe_read` @488 `1.0.0`
- kiln_render.h `KilnRenderApi.stages_watch` @496 `1.0.0` — 1.0.
- kiln_render.h `KilnRenderApi.stages_read` @504 `1.0.0`
- kiln_render.h `KilnRenderApi.mesh_draw` @512 `1.0.0` — 1.0. mesh_draw copies all inputs.
- kiln_render.h `KilnRenderApi.mesh_read` @520 `1.0.0`
- kiln_render.h `KilnRenderApi.mesh_material` @528 `1.0.0` — Cook against this model's depth and texture layout.
- kiln_render.h `KilnRenderApi.texture_photo` @536 `1.0.0` — 1.0.
- kiln_render.h `KilnRenderApi.terrain_watch` @544 `1.0.0` — 1.0, any thread.
- kiln_render.h `KilnRenderApi.terrain_read` @552 `1.0.0`
- kiln_render.h `KilnRenderApi.camera_photo` @560 `1.0.0` — Since 1.0.
- kiln_render.h `KilnRenderApi.outline_set_color` @568 `1.0.0` — outline_set_color: another colour for a running request, every frame if wanted.
- kiln_render.h `KilnRenderApi.outline_color` @576 `1.0.0`
- kiln_render.h `KilnRenderApi.outline_colors` @584 `1.0.0`
- kiln_render.h `KilnRenderApi.outline_copy` @592 `1.0.0`
- kiln_render.h `KilnRenderApi.mesh_texture` @600 `1.0.0` — mesh_texture: the mesh shows this render texture's picture of the world (KILN_RENDER_CAPTURE_WORLD, one or...
- kiln_render.h `KilnRenderApi.mesh_texture_read` @608 `1.0.0`
- kiln_render.h `KilnRenderApi.work_read` @616 `1.0.0`

## services/kiln_repl.h — service `kiln.repl`, `kiln.repl.lab`, `kiln.repl.net`
### KilnReplApi — 104 bytes
- kiln_repl.h `KilnReplApi.capabilities` @8 `0.2.3`
- kiln_repl.h `KilnReplApi.stats_enable` @16 `0.2.3` — Reference-counted per owner (an owner holds one reference; enabling twice is once): the first enable of...
- kiln_repl.h `KilnReplApi.peer_stats` @24 `0.2.3` — One row per machine and channel with anything counted; *count = the rows (also with...
- kiln_repl.h `KilnReplApi.watch` @32 `0.2.3` — What 'peer_or_all' (KILN_REPL_ALL_MACHINES, or a peer handle as peer_stats names it, a fake's too) is sent...
- kiln_repl.h `KilnReplApi.remove` @40 `0.2.3` — Any handle this service returned; any thread.
- kiln_repl.h `KilnReplApi.component_info` @48 `0.2.3` — The registry's facts about a component, from the live world (cached at its first Pre).
- kiln_repl.h `KilnReplApi.capture` @56 `0.2.3` — Since 0.2.0-dev.31: writes everything 'peer' is sent for 'seconds' (1..600) as JSON lines...
- kiln_repl.h `KilnReplApi.lab_add_fakes` @64 `0.2.3` — lab: the loopback harness; since 0.2.0-dev.28; check header.size ---- Adds 'count' (1..16) fakes on the...
- kiln_repl.h `KilnReplApi.lab_force_relevant` @72 `0.2.3` — Makes 'entity' relevant to fake 'machine' on both channels, from the next frame on (at most 64 per fake).
- kiln_repl.h `KilnReplApi.lab_remove_fakes` @80 `0.2.3` — Stops the fakes and lets the game free their replication objects (the world's slot bits go).
- kiln_repl.h `KilnReplApi.lab_stats` @88 `0.2.3`
- kiln_repl.h `KilnReplApi.lab_decoded` @96 `0.2.3` — The newest state the harness decoded for 'entity' on fake 'machine''s client channel: the bytes of...
### KilnReplLabApi — 24 bytes
- kiln_repl.h `KilnReplLabApi.payload` @8 `0.2.17` — The payload (the bytes after the message header) of the newest message of 'kind' (KILN_REPL_KIND_CREATE or...
- kiln_repl.h `KilnReplLabApi.hook_cost` @16 `0.2.17` — What kiln.repl's own hook code costs (measured on lab servers only), since the last call with reset =...
### KilnReplNetApi — 152 bytes
- kiln_repl.h `KilnReplNetApi.capabilities` @8 `0.2.17`
- kiln_repl.h `KilnReplNetApi.remove` @16 `0.2.17` — Any handle this table returned (track, filter, message hook); any thread; takes effect before the next...
- kiln_repl.h `KilnReplNetApi.track` @24 `0.2.17` — Tracking.
- kiln_repl.h `KilnReplNetApi.peer_entities` @32 `0.2.17` — The entities in the peer's client-channel state map (relevant to it now). *count = how many (also with...
- kiln_repl.h `KilnReplNetApi.filter_add` @40 `0.2.17` — Filters: fn edits component component_hash of every snapshot sent to peers (peer_count 0 = every peer) on...
- kiln_repl.h `KilnReplNetApi.filter_set_peers` @48 `0.2.17` — Another peer set for a filter; touches the entities whose output changes.
- kiln_repl.h `KilnReplNetApi.touch` @56 `0.2.17` — Marks e for re-sending on the client channel without changing a byte (the touch program runs in the next...
- kiln_repl.h `KilnReplNetApi.remap_set` @64 `0.2.17` — The item remap.
- kiln_repl.h `KilnReplNetApi.remap_peers` @72 `0.2.17` — The peers the remap applies to (vanilla peers, Kiln peers without the content); touches what changes.
- kiln_repl.h `KilnReplNetApi.remap_stats` @80 `0.2.17`
- kiln_repl.h `KilnReplNetApi.message_hook` @88 `0.2.17` — Message hooks on the game's channels (not 4, 5, 12, 14, 17): directions KILN_REPL_SEND | KILN_REPL_RECEIVE.
- kiln_repl.h `KilnReplNetApi.message_inject` @96 `0.2.17` — Sends data to peer on channel as a game message: the schema channels a peer's machine socket carries (1...
- kiln_repl.h `KilnReplNetApi.schema_find` @104 `0.2.17` — The game's message codec. schema_find: a message schema by its name (*out_size its struct's bytes).
- kiln_repl.h `KilnReplNetApi.schema_fields` @112 `0.2.17`
- kiln_repl.h `KilnReplNetApi.schema_decode` @120 `0.2.17` — Decodes length bytes into out (zeroed first; out_size at least the schema's size).
- kiln_repl.h `KilnReplNetApi.schema_encode` @128 `0.2.17`
- kiln_repl.h `KilnReplNetApi.peers` @136 `0.2.17` — Each machine's peer as the last Pre saw it (kiln_repl.h "Machines and peers"): out_peers[m] the peer...
- kiln_repl.h `KilnReplNetApi.message_inject_by` @144 `0.2.33` — since 0.2.0-dev.32 (the Gate, lane G10).

## services/kiln_resource_copies.h — service `kiln.resource_copies`
### KilnResourceCopiesApi — 16 bytes
- kiln_resource_copies.h `KilnResourceCopiesApi.state` @8 `0.2.80`

## services/kiln_routines.h — service `kiln.routines`
### KilnRoutinesApi — 144 bytes
- kiln_routines.h `KilnRoutinesApi.assign` @8 `0.2.17` — Queues "bind this plan to the villager".
- kiln_routines.h `KilnRoutinesApi.remove` @16 `0.2.17` — Queues "take the routine off the villager".
- kiln_routines.h `KilnRoutinesApi.resume` @24 `0.2.17` — Queues "end the manual suspension".
- kiln_routines.h `KilnRoutinesApi.inspect` @32 `0.2.17` — The villager's snapshot as JSON (not NUL-terminated).
- kiln_routines.h `KilnRoutinesApi.revoke_owner` @40 `0.2.17` — The owner is going (its mod unloads): at the next Pre its queued changes are dropped without a call and...
- kiln_routines.h `KilnRoutinesApi.subscribe_events` @48 `0.2.17` — Framework only (Kiln.Blocks): the events above.
- kiln_routines.h `KilnRoutinesApi.unsubscribe_events` @56 `0.2.17`
- kiln_routines.h `KilnRoutinesApi.restore` @64 `0.2.17` — Framework only (Kiln.Blocks, when a world is ready after a restart): queues "bind this saved assignment...
- kiln_routines.h `KilnRoutinesApi.set_revision_floor` @72 `0.2.17` — Framework only: the next revision the world gives is above floor (the highest revision a saved world ever...
- kiln_routines.h `KilnRoutinesApi.claim_mod` @80 `0.2.17` — Framework only: 'owner' is the owner mod 'mod_id''s calls come with (see Owners above).
- kiln_routines.h `KilnRoutinesApi.hold` @88 `0.2.30` — Holds the villager from the next Pre; holding one that is held already keeps the one hold (the owner...
- kiln_routines.h `KilnRoutinesApi.release` @96 `0.2.30` — Ends the hold from the next Pre: the game decides for the villager again (or its routine, unless it is...
- kiln_routines.h `KilnRoutinesApi.hold_flags` @104 `0.2.30` — The hold flags this kiln.routines takes (KILN_ROUTINES_HOLD_SKIP_WORKER; KILN_ROUTINES_HOLD_GET_UP...
- kiln_routines.h `KilnRoutinesApi.set_place` @112 `1.0.0` — Sets the place 'name' stands for, for the villager, in the owner's mod's plans: a position (place->why 0)...
- kiln_routines.h `KilnRoutinesApi.settle_job` @120 `1.0.0` — Settles the job the villager works now (the invocation of its task events): why KILN_ROUTINE_WHY_NONE done...
- kiln_routines.h `KilnRoutinesApi.travel_flags` @128 `1.0.0` — KILN_ROUTINES_TRAVEL_GOTO and KILN_ROUTINES_TRAVEL_JOB when they serve here (routines.decisions on, the...
- kiln_routines.h `KilnRoutinesApi.worker_rests` @136 `1.0.0` — Whether a villager held with KILN_ROUTINES_HOLD_REST_WORKER is at rest: KILN_OK when nothing wanted...

## services/kiln_rules.h — service `kiln.rules`
### KilnRulesApi — 88 bytes
- kiln_rules.h `KilnRulesApi.set` @8 `0.2.0` — Server world: the rules of player entity 'entity' (a player 1..1023, or up to 16 other player characters...
- kiln_rules.h `KilnRulesApi.clear` @16 `0.2.0` — Clears every player's rules (a server world closing does this too).
- kiln_rules.h `KilnRulesApi.get` @24 `0.2.0` — The rules last set for 'entity' (defaults when none).
- kiln_rules.h `KilnRulesApi.set_local` @32 `0.2.0` — Client: the local player's rules (prediction world and the client's cursor).
- kiln_rules.h `KilnRulesApi.status` @40 `0.2.0`
- kiln_rules.h `KilnRulesApi.map_reveal` @48 `0.2.0` — since 0.2.0-dev.16 (check header.size): client only.
- kiln_rules.h `KilnRulesApi.creative` @56 `0.2.0`
- kiln_rules.h `KilnRulesApi.noclip` @64 `0.2.2` — since 0.2.0-dev.27 (check header.size): what the NoClip hook did for 'entity' (a player or one of the...
- kiln_rules.h `KilnRulesApi.set_by` @72 `0.2.33` — since 0.2.0-dev.32 (check header.size): 'set' with the caller's owner (the Gate, lane G8): each rule it...
- kiln_rules.h `KilnRulesApi.landing` @80 `0.2.45` — since 0.2.0-dev.32.17 (check header.size): collision readiness, the teleport count and the protection in...

## services/kiln_saves.h — service `kiln.saves`
### KilnSavesApi — 72 bytes
- kiln_saves.h `KilnSavesApi.status` @8 — any thread
- kiln_saves.h `KilnSavesApi.request` @16 — any thread.
- kiln_saves.h `KilnSavesApi.next_event` @24 — any thread.
- kiln_saves.h `KilnSavesApi.set_pump` @32 — One pump (the managed Kiln.Saves). fn = NULL removes it.
- kiln_saves.h `KilnSavesApi.path` @40 — any thread.
- kiln_saves.h `KilnSavesApi.set_pump_interval` @48 — Also call the pump every 'steps' server-world steps in Pre, with kind 0 (0 = only for events).
- kiln_saves.h `KilnSavesApi.stage_progress` @56 `0.2.4` — Appended v1 (0.2.0-dev.29.3; check header.size, and KILN_SAVES_CAN_STAGE_BARRIER in status.features).
- kiln_saves.h `KilnSavesApi.gate_table` @64 `0.2.33` — Appended (0.2.0-dev.32, the Gate; check header.size).

## services/kiln_screen.h — service `kiln.screen`
### KilnScreenApi — 80 bytes
- kiln_screen.h `KilnScreenApi.status` @8
- kiln_screen.h `KilnScreenApi.play` @16 — 0: refused (off, or KILN_SCREEN_MAX_EFFECTS already playing).
- kiln_screen.h `KilnScreenApi.stop` @24 — immediate: gone from the next frame.
- kiln_screen.h `KilnScreenApi.set_strength` @32 — Changes 'strength' while it plays: for what follows a value (health, depth).
- kiln_screen.h `KilnScreenApi.is_playing` @40 — 1 while it plays (fading out counts), else 0.
- kiln_screen.h `KilnScreenApi.stop_owner` @48 — Stops all of an owner's effects, fading unless immediate.
- kiln_screen.h `KilnScreenApi.backdrop` @56 `0.2.35` — the backdrop (appended in 0.2.0-dev.32.2; check header.size >= offsetof(KilnScreenApi, backdrop_status) +...
- kiln_screen.h `KilnScreenApi.backdrop_status` @64 `0.2.35`
- kiln_screen.h `KilnScreenApi.effect_info` @72 `1.0.0` — effect_info: what an effect plays at (the get of play's strength and set_strength) and how much of it the...

## services/kiln_settings.h — service `kiln.settings`
### KilnSettingsApi — 96 bytes
- kiln_settings.h `KilnSettingsApi.status` @8
- kiln_settings.h `KilnSettingsApi.count` @16 — Number of settings (0 until ready).
- kiln_settings.h `KilnSettingsApi.info` @24 — Everything about one setting, with its current value.
- kiln_settings.h `KilnSettingsApi.find` @32 — Index of a setting by its enshrouded_server.json name (case-insensitive).
- kiln_settings.h `KilnSettingsApi.option` @40 — ENUM options: name and value of option 'ordinal' (0-based, in the game's order).
- kiln_settings.h `KilnSettingsApi.get` @48
- kiln_settings.h `KilnSettingsApi.set` @56 — Writes the value into the live block and (unless SET_NO_RESEND) asks the game to send the block to every...
- kiln_settings.h `KilnSettingsApi.reset` @64 — Back to the world's own value ('initial'); index UINT32_MAX = every setting.
- kiln_settings.h `KilnSettingsApi.resend` @72 — Asks the game to send the settings block to every player with the next server-info message.
- kiln_settings.h `KilnSettingsApi.save` @80 — Writes the live values into enshrouded_server.json (status.config_path) with "gameSettingsPreset"...
- kiln_settings.h `KilnSettingsApi.last_error` @88 — The calling thread's last refusal or error text of set/reset/save ("" if none).

## services/kiln_skills_canvas.h — service `kiln.skills.canvas`
### KilnSkillsCanvasApi — 48 bytes
- kiln_skills_canvas.h `KilnSkillsCanvasApi.state` @8 `0.2.42`
- kiln_skills_canvas.h `KilnSkillsCanvasApi.nodes` @16 `0.2.42`
- kiln_skills_canvas.h `KilnSkillsCanvasApi.glide` @24 `0.2.42`
- kiln_skills_canvas.h `KilnSkillsCanvasApi.cancel` @32 `0.2.42`
- kiln_skills_canvas.h `KilnSkillsCanvasApi.labels` @40 `0.2.62` — v2 (0.2.0-dev.33.4)

## services/kiln_skills_client.h — service `kiln.skills.client`
### KilnSkillsClientApi — 32 bytes
- kiln_skills_client.h `KilnSkillsClientApi.state` @8 `0.2.22`
- kiln_skills_client.h `KilnSkillsClientApi.nodes` @16 `0.2.22`
- kiln_skills_client.h `KilnSkillsClientApi.links` @24 `0.2.22`

## services/kiln_spawn.h — service `kiln.spawn`
### KilnSpawnApi — 216 bytes
- kiln_spawn.h `KilnSpawnApi.spawn` @8 — tick.
- kiln_spawn.h `KilnSpawnApi.spawn_item` @16 — tick.
- kiln_spawn.h `KilnSpawnApi.destroy` @24 — tick.
- kiln_spawn.h `KilnSpawnApi.entity_info` @32 — tick.
- kiln_spawn.h `KilnSpawnApi.find` @40 — tick.
- kiln_spawn.h `KilnSpawnApi.template_find` @48 — templates (thread-safe) ----
- kiln_spawn.h `KilnSpawnApi.template_get` @56
- kiln_spawn.h `KilnSpawnApi.template_count` @64
- kiln_spawn.h `KilnSpawnApi.template_at` @72 — 0..count-1, sorted by name
- kiln_spawn.h `KilnSpawnApi.tracked_count` @80 — thread-safe
- kiln_spawn.h `KilnSpawnApi.tracked_at` @88 — thread-safe
- kiln_spawn.h `KilnSpawnApi.cleanup` @96 — tick.
- kiln_spawn.h `KilnSpawnApi.refresh` @104 — tick.
- kiln_spawn.h `KilnSpawnApi.world_key` @112 — thread-safe.
- kiln_spawn.h `KilnSpawnApi.world_state` @120 — thread-safe.
- kiln_spawn.h `KilnSpawnApi.capabilities` @128 — thread-safe.
- kiln_spawn.h `KilnSpawnApi.spawn_by` @136 `0.2.33` — since 0.2.0-dev.32 (the Gate; check header.size): spawn and destroy for 'owner', the same calls at once...
- kiln_spawn.h `KilnSpawnApi.destroy_by` @144 `0.2.33`
- kiln_spawn.h `KilnSpawnApi.origin` @152 `0.2.40` — since 0.2.0-dev.32.12 (check header.size).
- kiln_spawn.h `KilnSpawnApi.spawn_item_ex` @160 `0.2.47` — Appended for mod API 0.2.47.
- kiln_spawn.h `KilnSpawnApi.owner_player_of` @168 `0.2.51` — Appended: deterministic ownership for game-spawned entities (totems, projectiles, summons, skills, impacts).
- kiln_spawn.h `KilnSpawnApi.spawner_of` @176 `0.2.51`
- kiln_spawn.h `KilnSpawnApi.owner_info` @184 `0.2.51`
- kiln_spawn.h `KilnSpawnApi.set_owner_listener` @192 `0.2.51`
- kiln_spawn.h `KilnSpawnApi.owner_items` @200 `0.2.56` — Appended since 0.2.0-dev.32.37 (check header.size): the items a game-spawned entity was made with, from...
- kiln_spawn.h `KilnSpawnApi.loot_node_at` @208 `1.0.0` — Appended since 1.0 (check header.size): the loot node a spawn at 'at' gets (*node): that of the nearest...

## services/kiln_special_ability.h — service `kiln.special_ability`
### KilnSpecialAbilityApi — 32 bytes
- kiln_special_ability.h `KilnSpecialAbilityApi.status` @8 `0.2.56`
- kiln_special_ability.h `KilnSpecialAbilityApi.copy_recent` @16 `0.2.56` — Records with seq > after_seq, oldest first (capacity at most); *out_last_seq = the newest seq so far.
- kiln_special_ability.h `KilnSpecialAbilityApi.fire` @24 `0.2.56` — entity 0 = the first entity the world's test runs for (the prediction storage predicts one character: the...

## services/kiln_start_guard.h — service `kiln.start_guard`
### KilnStartGuardApi — 56 bytes
- kiln_start_guard.h `KilnStartGuardApi.begin` @8 `1.0.0` — Before the mod's start code. *skip KILN_START_SKIPPED_*: do not start it, and say why in the words above....
- kiln_start_guard.h `KilnStartGuardApi.end` @16 `1.0.0` — The start returned (or failed without taking the game down).
- kiln_start_guard.h `KilnStartGuardApi.count` @24 `1.0.0` — The mods this side skips now.
- kiln_start_guard.h `KilnStartGuardApi.get` @32 `1.0.0`
- kiln_start_guard.h `KilnStartGuardApi.clear` @40 `1.0.0` — "Try again": takes one off the list.
- kiln_start_guard.h `KilnStartGuardApi.crashing` @48 `1.0.0` — For a host of its own runtime (.NET, a script engine) whose unhandled error ends the process where no...

## services/kiln_station_menus.h — service `kiln.stationmenus`
### KilnStationMenusApi — 72 bytes
- kiln_station_menus.h `KilnStationMenusApi.info` @8 `0.2.17`
- kiln_station_menus.h `KilnStationMenusApi.define` @16 `0.2.17` — Stores 'record' as owner's layer for its definition id. *out: the layer's handle (the same for a...
- kiln_station_menus.h `KilnStationMenusApi.remove` @24 `0.2.17` — Removes a layer.
- kiln_station_menus.h `KilnStationMenusApi.export_layouts` @32 `0.2.17` — The effective local layouts: {"format":1,"generation":N,"menus":[records sorted by workshopId]}. *out_len...
- kiln_station_menus.h `KilnStationMenusApi.remote_replace` @40 `0.2.17` — Replaces the whole remote collection with 'snapshot' ({"format":1,"generation":N,"menus":[records]})...
- kiln_station_menus.h `KilnStationMenusApi.remote_clear` @48 `0.2.17` — No remote collection any more (left the server): local layers show again.
- kiln_station_menus.h `KilnStationMenusApi.set_pending` @56 `0.2.17` — on 1: a mod's own workshops list nothing (waiting for the server's menus); 0: as their layouts say.
- kiln_station_menus.h `KilnStationMenusApi.drain_applied` @64 `0.2.17` — What the menu hook built or refused since the last call, oldest first: a JSON array of {"definition"...

## services/kiln_stations.h — service `kiln.stations`
### KilnStationsApi — 376 bytes
- kiln_stations.h `KilnStationsApi.status` @8 `0.2.6`
- kiln_stations.h `KilnStationsApi.base_count` @16 `0.2.6` — The game's bases. base_at: index 0..count-1. base_of: the base the entity stands in (KILN_ERR_NOT_FOUND...
- kiln_stations.h `KilnStationsApi.base_at` @24 `0.2.6`
- kiln_stations.h `KilnStationsApi.base_of` @32 `0.2.6`
- kiln_stations.h `KilnStationsApi.base_at_position` @40 `0.2.6`
- kiln_stations.h `KilnStationsApi.base_storage` @48 `0.2.6` — A base's crafting-stock containers / water sources in the game's order; its stock summed per item (stock...
- kiln_stations.h `KilnStationsApi.base_water` @56 `0.2.6`
- kiln_stations.h `KilnStationsApi.base_stock` @64 `0.2.6`
- kiln_stations.h `KilnStationsApi.stations` @72 `0.2.6` — Production stations: base_index -1 = all, else those in that base.
- kiln_stations.h `KilnStationsApi.station_read` @80 `0.2.6` — KILN_ERR_NOT_FOUND: the entity has no FactoryStation.
- kiln_stations.h `KilnStationsApi.recipe` @88 `0.2.6` — Recipes: KILN_ERR_NOT_FOUND for an unknown id. recipe_inputs: the game's own resolution with choices (NULL...
- kiln_stations.h `KilnStationsApi.recipe_inputs` @96 `0.2.6`
- kiln_stations.h `KilnStationsApi.category` @104 `0.2.6` — Ingredient categories (22 in the game's data): the options of one (item, scaling); category_at walks them.
- kiln_stations.h `KilnStationsApi.category_at` @112 `0.2.6`
- kiln_stations.h `KilnStationsApi.workshop_recipes` @120 `0.2.6` — The recipes of a workshop (a station's Crafting.workshopId).
- kiln_stations.h `KilnStationsApi.plan` @128 `0.2.6` — What a FILL request would do now (no game function runs).
- kiln_stations.h `KilnStationsApi.submit` @136 `0.2.6` — Queues an action.
- kiln_stations.h `KilnStationsApi.cancel` @144 `0.2.6` — Drops an action's callback (the action may still run).
- kiln_stations.h `KilnStationsApi.watch` @152 `0.2.6` — Events are collected while any watch is on (each on() needs an off()); they cost a scan every 32 steps and...
- kiln_stations.h `KilnStationsApi.events` @160 `0.2.6` — Events with seq > after, oldest first (the last 1024 are kept).
- kiln_stations.h `KilnStationsApi.last_seq` @168 `0.2.6`
- kiln_stations.h `KilnStationsApi.set_output_source` @176 `0.2.9` — since 0.2.0-dev.29.17 (header.size tells whether these are here) ---- Station outputs as crafting stock...
- kiln_stations.h `KilnStationsApi.output_sources` @184 `0.2.9` — The opted-in stations, in the order a fill uses them (entity order).
- kiln_stations.h `KilnStationsApi.max_chests` @192 `0.2.9` — KILN_STATIONS_MAX_CHESTS.
- kiln_stations.h `KilnStationsApi.collect` @200 `0.2.9` — Moves a station's finished stacks, each through kiln.items' move (the game's slot transfer...
- kiln_stations.h `KilnStationsApi.base_stock_with_stations` @208 `0.2.9` — base_stock plus the finished outputs still in this base's production stations (Bases.StockWithStations).
- kiln_stations.h `KilnStationsApi.set_craft_stock` @216 `0.2.9` — A Kiln client's snapshot of the crafting stock its crafting menu may count: per item, the player's bag...
- kiln_stations.h `KilnStationsApi.craft_items` @224 `0.2.9` — The items a Kiln client must have counted to raise a recipe's count with station outputs: every input (an...
- kiln_stations.h `KilnStationsApi.set_fill_answers` @232 `0.2.11` — the station screen's fill buttons for Kiln clients, GitHub #68 (since 0.2.0-dev.29.19; header.size tells)...
- kiln_stations.h `KilnStationsApi.fill_asks` @240 `0.2.11` — The fills the station screen asked the game about while the snapshot was on, that the game refused for...
- kiln_stations.h `KilnStationsApi.add_source` @248 `0.2.15` — player crafting sources, since 0.2.0-dev.30.6; capability crafting.sources ---- Tick thread, server world.
- kiln_stations.h `KilnStationsApi.remove_source` @256 `0.2.15` — Any thread.
- kiln_stations.h `KilnStationsApi.cancel_sources` @264 `0.2.15` — Any thread: remove this owner's registrations (also called by kiln.items.cancel_owner).
- kiln_stations.h `KilnStationsApi.source_stock` @272 `0.2.15` — Tick thread: the registered sources' filtered extra counts, beyond the bag, current base stock and...
- kiln_stations.h `KilnStationsApi.set_dye_stock` @280 `0.2.15` — Since 0.2.0-dev.30.6: a Kiln server's supported dye-source announcement for the local player.
- kiln_stations.h `KilnStationsApi.set_lock_stock` @288 `0.2.21` — locks from linked sources, since 0.2.0-dev.31.12 (GitHub #147; capability items.lock_sources; header.size...
- kiln_stations.h `KilnStationsApi.lock_asks` @296 `0.2.21` — A Kiln client: the lock items its lock checks (the press and the locked prompt) met while the snapshot was...
- kiln_stations.h `KilnStationsApi.set_build_stock` @304 `0.2.21` — block placements from linked sources, since 0.2.0-dev.31.12 (GitHub #132; capability...
- kiln_stations.h `KilnStationsApi.fill_flags` @312 `0.2.23` — since 0.2.0-dev.31.16 (GitHub #132; header.size tells whether this is here) ---- The KILN_STATION_FILL_*...
- kiln_stations.h `KilnStationsApi.set_respec_stock` @320 `0.2.25` — the skill tree's respec from linked sources, since 0.2.0-dev.31.18 (GitHub #150; capability...
- kiln_stations.h `KilnStationsApi.base_stock_lists` @328 `0.2.36` — the bases' crafting stock after the start, since 0.2.0-dev.32.3 (storage.craftingStock live; capability...
- kiln_stations.h `KilnStationsApi.set_base_stock_lists` @336 `0.2.36` — A joined Kiln client: the server's lists (replacing the last ones; 0 and 0 clears them).
- kiln_stations.h `KilnStationsApi.respec_sources` @344 `0.2.39` — the skill reset's price data, since 0.2.0-dev.32.11 (respec-apis; header.size tells whether it is here)...
- kiln_stations.h `KilnStationsApi.set_gem_stock` @352 `0.2.51` — A Kiln client: the server's linked gem-forge stock for the local player while the Shroud Forge is open. on...
- kiln_stations.h `KilnStationsApi.set_altar_stock` @360 `0.2.51` — A Kiln client: the server's altar-upgrade snapshot for the local player while AltarUpgrade or FlameUpgrade...
- kiln_stations.h `KilnStationsApi.base_altars` @368 `0.2.67` — every altar of a base, since 0.2.0-dev.33.17 (header.size tells whether this is here) ---- All the flame...

## services/kiln_stations_client.h — service `kiln.stations.client`
### KilnStationsClientApi — 32 bytes
- kiln_stations_client.h `KilnStationsClientApi.status` @8 `0.2.22`
- kiln_stations_client.h `KilnStationsClientApi.stations` @16 `0.2.22`
- kiln_stations_client.h `KilnStationsClientApi.station` @24 `0.2.22`

## services/kiln_steamguard.h — service `kiln.steamguard`
### KilnSteamGuardApi — 40 bytes
- kiln_steamguard.h `KilnSteamGuardApi.status` @8 `0.2.1` — The guard's state.
- kiln_steamguard.h `KilnSteamGuardApi.latch` @16 `0.2.1` — Turns the guard on until the game exits (the first call puts the detour in).
- kiln_steamguard.h `KilnSteamGuardApi.hold` @24 `0.2.1` — Turns the guard on while the returned token is held (the first call puts the detour in).
- kiln_steamguard.h `KilnSteamGuardApi.release` @32 `0.2.1` — Releases one hold.

## services/kiln_surfaces.h — service `kiln.surfaces`
### KilnSurfacesApi — 24 bytes
- kiln_surfaces.h `KilnSurfacesApi.state` @8
- kiln_surfaces.h `KilnSurfacesApi.status_json` @16 — JSON: state, each surface with its slot and status, errors, warnings, the streamed-texture count.

## services/kiln_survivors.h — service `kiln.survivors`
### KilnSurvivorsApi — 104 bytes
- kiln_survivors.h `KilnSurvivorsApi.status` @8 `0.2.17` — any thread
- kiln_survivors.h `KilnSurvivorsApi.count` @16 `0.2.17` — Roster entries (count(): 0 before the world's catalog is built).
- kiln_survivors.h `KilnSurvivorsApi.at` @24 `0.2.17`
- kiln_survivors.h `KilnSurvivorsApi.get` @32 `0.2.17` — By NpcId.
- kiln_survivors.h `KilnSurvivorsApi.of_entity` @40 `0.2.17` — The NpcId of a live NPC entity.
- kiln_survivors.h `KilnSurvivorsApi.bed_occupant` @48 `0.2.17` — The NpcId a bed is assigned to (the bed's side), 0 when free.
- kiln_survivors.h `KilnSurvivorsApi.base_at` @56 `0.2.17` — The base whose build zone holds 'position': its id (for SUMMON) and its altar; *abandoned 1 when abandoned.
- kiln_survivors.h `KilnSurvivorsApi.submit` @64 `0.2.17` — KILN_ERR_UNAVAILABLE: the operation's capability is off (status() says why).
- kiln_survivors.h `KilnSurvivorsApi.result` @72 `0.2.17` — KILN_ERR_NOT_FOUND while it runs, and after it was forgotten (10 minutes, the last 256).
- kiln_survivors.h `KilnSurvivorsApi.progress` @80 `0.2.17`
- kiln_survivors.h `KilnSurvivorsApi.events` @88 `0.2.17` — Events with sequence > after, oldest first; *out_count written.
- kiln_survivors.h `KilnSurvivorsApi.set_staff` @96 `0.2.63` — Optional v1 tail.

## services/kiln_tasks.h — service `kiln.tasks`
### KilnTasksApi — 56 bytes
- kiln_tasks.h `KilnTasksApi.submit` @8 `0.2.10` — Accept a task for 'owner': body and done both required.
- kiln_tasks.h `KilnTasksApi.cancel` @16 `0.2.10` — Queued (or AFTER_STEP waiting): CANCELLED now, its done delivered on a worker (never inline on this thread).
- kiln_tasks.h `KilnTasksApi.status` @24 `0.2.10` — *state = KILN_TASK_*; NOT_FOUND (state NONE) for an unknown, foreign or released handle.
- kiln_tasks.h `KilnTasksApi.release` @32 `0.2.10` — Terminal only: KILN_OK and the record (and its capacity slot) is gone; KILN_OK again for a handle this...
- kiln_tasks.h `KilnTasksApi.drain_owner` @40 `0.2.10` — Seal the owner FOREVER (no new submissions), cancel its queued tasks (each still gets its done), signal...
- kiln_tasks.h `KilnTasksApi.submit_in` @48 `0.2.10` — submit, bound to 'world''s 'session' (see "World-bound submission" above).

## services/kiln_time.h — service `kiln.time`
### KilnTimeApi — 200 bytes
- kiln_time.h `KilnTimeApi.get` @8 — Current state.
- kiln_time.h `KilnTimeApi.set_time_of_day` @16 — Sets the time of day (hours, wrapped into 0..24).
- kiln_time.h `KilnTimeApi.reset_weather` @24 — Ends every weather phenomenon and makes each weather layer pick a new one on the server's next weather...
- kiln_time.h `KilnTimeApi.set_time_scale` @32 `0.2.0` — Later additions: check header.size before calling.
- kiln_time.h `KilnTimeApi.time_scale_hold` @40 `0.2.0` — The speed Kiln holds; -1 when the game decides; -2 when this build cannot hold it.
- kiln_time.h `KilnTimeApi.weather_table` @48 `0.2.2` — The game's phenomenon table, 'capacity' records of 'item_size' bytes (at least the v2 size; the stride)....
- kiln_time.h `KilnTimeApi.weather_layers` @56 `0.2.2` — Every layer's state, as weather_table writes records.
- kiln_time.h `KilnTimeApi.weather_set` @64 `0.2.2` — Queues a choice or a release for one layer; it runs in the server's next weather update (the same frame...
- kiln_time.h `KilnTimeApi.weather_room` @72 `0.2.2` — How many more requests weather_set takes now (0..256).
- kiln_time.h `KilnTimeApi.weather_change_seq` @80 `0.2.2` — The seq of the newest KilnTimeWeatherChange (0: none yet).
- kiln_time.h `KilnTimeApi.weather_changes` @88 `0.2.2` — The changes after 'after_seq', oldest first, 'capacity' records of 'item_size' bytes (at least...
- kiln_time.h `KilnTimeApi.set_time_of_day_by` @96 `0.2.33` — set_time_of_day and set_time_scale as before (the same write at once, the same rules), and the Gate's...
- kiln_time.h `KilnTimeApi.set_time_scale_by` @104 `0.2.33`
- kiln_time.h `KilnTimeApi.client_get` @112 `0.2.40` — The client world's clock as of the end of its last step with a good read (out->step; a step whose read was...
- kiln_time.h `KilnTimeApi.time_scale_holder` @120 `1.0.0` — The owner the held speed comes from: the newest hold's, or the Gate pin's over it. *out_owner = 0 when...
- kiln_time.h `KilnTimeApi.time_scale_held_by` @128 `1.0.0` — What 'owner' holds itself: its speed, -1 when it holds none, -2 when this build cannot hold it.
- kiln_time.h `KilnTimeApi.release_time_scales` @136 `1.0.0` — Ends every owner's speed hold, for admin tools ('owner': who asked, for the Gate's journal).
- kiln_time.h `KilnTimeApi.weather_holder` @144 `1.0.0` — A weather layer's hold: *out_holder = the owner it comes from (0: none held, or the holder named none)...
- kiln_time.h `KilnTimeApi.weather_change_owner` @152 `1.0.0` — Who made the weather change 'seq' (KilnTimeWeatherChange.seq): the owner of the choice, of the hold a held...
- kiln_time.h `KilnTimeApi.reset_weather_by` @160 `1.0.0` — reset_weather naming its caller, so that the changes its rolls make name it.
- kiln_time.h `KilnTimeApi.client_weather` @168 `1.0.0` — The last sample (at most a few tenths of a second old).
- kiln_time.h `KilnTimeApi.set_local` @176 `1.0.0` — v7, since 1.0.
- kiln_time.h `KilnTimeApi.clear_local` @184 `1.0.0`
- kiln_time.h `KilnTimeApi.get_local` @192 `1.0.0`

## services/kiln_tools.h — service `kiln.tools`
### KilnToolsApi — 72 bytes
- kiln_tools.h `KilnToolsApi.status` @8 `0.2.14` — Any thread.
- kiln_tools.h `KilnToolsApi.register_action` @16 `0.2.14` — Reserved ABI slot.
- kiln_tools.h `KilnToolsApi.unregister_action` @24 `0.2.14` — Reserved ABI slot.
- kiln_tools.h `KilnToolsApi.define_family` @32 `0.2.14` — Tick thread/before first tick.
- kiln_tools.h `KilnToolsApi.remove_family` @40 `0.2.14` — Tick thread/before first tick.
- kiln_tools.h `KilnToolsApi.material_snapshot` @48 `0.2.14` — Any thread; observation only, never payment/edit authority.
- kiln_tools.h `KilnToolsApi.presentation_status` @56 `0.2.14` — Any thread.
- kiln_tools.h `KilnToolsApi.hotbar_slot` @64 `0.2.71` — Since 0.2.0-dev.33.23 (Kiln.Client GameInput.HotbarSlot); a table before it ends here: check header.size.

## services/kiln_toolwear.h — service `kiln.toolwear`
### KilnToolWearApi — 48 bytes
- kiln_toolwear.h `KilnToolWearApi.define` @8 `0.2.3` — A rule of 'owner' for 'item': every qualifying debit costs 'per_debit' (0..32767).
- kiln_toolwear.h `KilnToolWearApi.remove` @16 `0.2.3` — Removes 'caller''s rule.
- kiln_toolwear.h `KilnToolWearApi.changes` @24 `0.2.3` — Drains up to 'capacity' change records of 'stride' bytes each into 'out' (the smaller of stride and the...
- kiln_toolwear.h `KilnToolWearApi.status` @32 `0.2.3` — The state for 'item' (0: only the capability's and the counters).
- kiln_toolwear.h `KilnToolWearApi.rule_changes` @40 `0.2.3` — appended in 0.2.0-dev.28 (check header.size before calling) ---- The rule changes after generation...

## services/kiln_types.h — service `kiln.types`
### KilnTypesApi — 224 bytes
- kiln_types.h `KilnTypesApi.status` @8 `0.2.0`
- kiln_types.h `KilnTypesApi.type_count` @16 `0.2.0`
- kiln_types.h `KilnTypesApi.type_at` @24 `0.2.0`
- kiln_types.h `KilnTypesApi.type_by_hash` @32 `0.2.0`
- kiln_types.h `KilnTypesApi.type_by_name` @40 `0.2.0` — "keen::ecs::Health" exactly; a name without "::" is tried as "keen::ecs::\<name>", then as the only type...
- kiln_types.h `KilnTypesApi.type_info` @48 `0.2.0`
- kiln_types.h `KilnTypesApi.type_field` @56 `0.2.0` — Own field i (0-based, \< field_count) of a struct.
- kiln_types.h `KilnTypesApi.type_enum` @64 `0.2.0` — Value i of an enum or bitmask.
- kiln_types.h `KilnTypesApi.component_type_count` @72 `0.2.0` — The game's lists of ECS component types and event types (687 / 132 on svn 1287369).
- kiln_types.h `KilnTypesApi.component_type_at` @80 `0.2.0`
- kiln_types.h `KilnTypesApi.event_type_count` @88 `0.2.0`
- kiln_types.h `KilnTypesApi.event_type_at` @96 `0.2.0`
- kiln_types.h `KilnTypesApi.system_count` @104 `0.2.0`
- kiln_types.h `KilnTypesApi.system_info` @112 `0.2.0`
- kiln_types.h `KilnTypesApi.system_find` @120 `0.2.0` — index, or -1
- kiln_types.h `KilnTypesApi.system_set_enabled` @128 `0.2.0` — Only stamina_depletion_sprint and fall_damage_infliction may be disabled (unique update functions only)....
- kiln_types.h `KilnTypesApi.profile` @136 `0.2.0` — On: starts timing from zero.
- kiln_types.h `KilnTypesApi.event_each` @144 `0.2.0` — Every event of type 'hash' the world produced in the step that just ended.
- kiln_types.h `KilnTypesApi.event_post` @152 `0.2.0` — Queues exactly the registered type's bytes; inline scalars/structs/static arrays/GUIDs/references only...
- kiln_types.h `KilnTypesApi.system_release_owner` @160 `0.2.0` — Appended in v1: release all of this owner's disable requests (tick thread).
- kiln_types.h `KilnTypesApi.system_hook` @168 `0.2.0` — Appended in v1: before/after the named system's update (one pair per slice).
- kiln_types.h `KilnTypesApi.system_unhook` @176 `0.2.0` — Any thread outside a system-hook callback.
- kiln_types.h `KilnTypesApi.external_runner` @184 `0.2.3` — Appended in 0.2.0-dev.28: whether another runtime owns the program runner, so that a program can no longer...
- kiln_types.h `KilnTypesApi.type_impact_name` @192 `0.2.3` — Since 0.2.0-dev.28 (check header.size): the name Impact scripts use for 'type' ("ecs.Health" for...
- kiln_types.h `KilnTypesApi.in_system_callback` @200 `0.2.3` — Since 0.2.0-dev.28 (check header.size): 1 while the calling thread runs a system_hook callback (before or...
- kiln_types.h `KilnTypesApi.ecs_registry` @208 `0.2.10` — Appended to v1 (check header.size): the engine's component registration catalog for 'world_kind'...
- kiln_types.h `KilnTypesApi.event_post_by` @216 `0.2.33` — Since 0.2.0-dev.32 (the Gate, lane G10): event_post owned by the caller's KilnOwner. system_set_enabled...

## services/kiln_ui.h — service `kiln.ui`, `kiln.ui.tick`, `kiln.craftmenu`
### KilnUiApi — 1184 bytes
- kiln_ui.h `KilnUiApi.status` @8
- kiln_ui.h `KilnUiApi.subscribe_frame` @16
- kiln_ui.h `KilnUiApi.subscribe_key` @24
- kiln_ui.h `KilnUiApi.unsubscribe` @32 — Ends a subscription of this table or of kiln.ui.input.
- kiln_ui.h `KilnUiApi.set_demand` @40 — Things to draw (HUD lines, windows, toasts).
- kiln_ui.h `KilnUiApi.set_capture` @48 — Interactive Kiln windows open: > 0 = Kiln takes mouse and keyboard (as when the Kiln menu is open).
- kiln_ui.h `KilnUiApi.set_menu` @56 — The Kiln menu: -1 toggle, 0 close, 1 open.
- kiln_ui.h `KilnUiApi.set_menu_key` @64
- kiln_ui.h `KilnUiApi.key_name` @72 — Name of a virtual key ("F8", "Insert", "A", "Mouse4", "MouseMiddle"; "WheelUp" for KILN_UI_VK_WHEEL_UP...
- kiln_ui.h `KilnUiApi.begin` @80
- kiln_ui.h `KilnUiApi.end` @88
- kiln_ui.h `KilnUiApi.text` @96
- kiln_ui.h `KilnUiApi.text_colored` @104
- kiln_ui.h `KilnUiApi.text_wrapped` @112
- kiln_ui.h `KilnUiApi.text_disabled` @120
- kiln_ui.h `KilnUiApi.button` @128
- kiln_ui.h `KilnUiApi.small_button` @136
- kiln_ui.h `KilnUiApi.checkbox` @144
- kiln_ui.h `KilnUiApi.slider_float` @152
- kiln_ui.h `KilnUiApi.slider_int` @160
- kiln_ui.h `KilnUiApi.input_text` @168 — 'buffer' holds NUL-terminated UTF-8 and is edited in place.
- kiln_ui.h `KilnUiApi.collapsing_header` @176
- kiln_ui.h `KilnUiApi.tree_node` @184
- kiln_ui.h `KilnUiApi.tree_pop` @192
- kiln_ui.h `KilnUiApi.selectable` @200
- kiln_ui.h `KilnUiApi.separator` @208
- kiln_ui.h `KilnUiApi.separator_text` @216
- kiln_ui.h `KilnUiApi.same_line` @224
- kiln_ui.h `KilnUiApi.spacing` @232
- kiln_ui.h `KilnUiApi.push_id` @240
- kiln_ui.h `KilnUiApi.pop_id` @248
- kiln_ui.h `KilnUiApi.set_next_window_pos` @256
- kiln_ui.h `KilnUiApi.set_next_window_size` @264
- kiln_ui.h `KilnUiApi.set_next_window_bg_alpha` @272
- kiln_ui.h `KilnUiApi.progress_bar` @280
- kiln_ui.h `KilnUiApi.begin_table` @288
- kiln_ui.h `KilnUiApi.table_setup_column` @296
- kiln_ui.h `KilnUiApi.table_headers_row` @304
- kiln_ui.h `KilnUiApi.table_next_row` @312
- kiln_ui.h `KilnUiApi.table_next_column` @320
- kiln_ui.h `KilnUiApi.end_table` @328
- kiln_ui.h `KilnUiApi.begin_tab_bar` @336
- kiln_ui.h `KilnUiApi.begin_tab_item` @344
- kiln_ui.h `KilnUiApi.end_tab_item` @352
- kiln_ui.h `KilnUiApi.end_tab_bar` @360
- kiln_ui.h `KilnUiApi.begin_child` @368
- kiln_ui.h `KilnUiApi.end_child` @376
- kiln_ui.h `KilnUiApi.is_item_hovered` @384
- kiln_ui.h `KilnUiApi.set_tooltip` @392
- kiln_ui.h `KilnUiApi.draw_text` @400 — Foreground (HUD) drawing in pixels; size 0 = the default font size.
- kiln_ui.h `KilnUiApi.draw_rect` @408
- kiln_ui.h `KilnUiApi.text_size` @416
- kiln_ui.h `KilnUiApi.take_pressed_key` @424 — The next key pressed (for "press a key" remapping): returns its vk once, 0 while none.
- kiln_ui.h `KilnUiApi.screen` @432 — screen: the state the game's UI built in its last frame (KilnUiScreen; set out->size first).
- kiln_ui.h `KilnUiApi.subscribe_screen` @440
- kiln_ui.h `KilnUiApi.subscribe_ui_tick` @448
- kiln_ui.h `KilnUiApi.menu_add` @456 — menu_add: an entry drawn by the game's own menu-entry renderer (its look, sounds, focus and...
- kiln_ui.h `KilnUiApi.menu_set` @464
- kiln_ui.h `KilnUiApi.push_style` @472 — push_style: KILN_UI_STYLE_GAME (the game's colours and, once loaded, the game's own UI font read from its...
- kiln_ui.h `KilnUiApi.pop_style` @480
- kiln_ui.h `KilnUiApi.image_load` @488 — image_load: decodes a PNG (bytes, copied) into a texture Kiln uploads at the next frame.
- kiln_ui.h `KilnUiApi.image_size` @496
- kiln_ui.h `KilnUiApi.image` @504
- kiln_ui.h `KilnUiApi.image_button` @512
- kiln_ui.h `KilnUiApi.image_free` @520
- kiln_ui.h `KilnUiApi.set_next_window_focus` @528 — set_next_window_focus: focus the next window begun (a screen that opens takes the keyboard). combo: a...
- kiln_ui.h `KilnUiApi.combo` @536
- kiln_ui.h `KilnUiApi.input_multiline` @544
- kiln_ui.h `KilnUiApi.dummy` @552
- kiln_ui.h `KilnUiApi.window_rect` @560
- kiln_ui.h `KilnUiApi.set_hover_capture` @568 — set_hover_capture: Kiln panels that sit next to a game screen (e.g. a crafting info panel) take the mouse...
- kiln_ui.h `KilnUiApi.subscribe_pre_overlay` @576 — full-screen work at present, under the overlay ---- subscribe_pre_overlay: fn runs at each present of the...
- kiln_ui.h `KilnUiApi.set_pre_overlay_demand` @584
- kiln_ui.h `KilnUiApi.add_swapchain_usage` @592
- kiln_ui.h `KilnUiApi.is_item_clicked` @600 `0.2.0` — is_item_clicked: true on the frame the mouse 'button' (KILN_UI_MOUSE_*) went down over the item drawn last...
- kiln_ui.h `KilnUiApi.wheel_open` @608 `0.2.0` — One wheel at a time, drawn in the middle of the screen over everything (windows below it get no input).
- kiln_ui.h `KilnUiApi.wheel_close` @616 `0.2.0`
- kiln_ui.h `KilnUiApi.wheel_active` @624 `0.2.0`
- kiln_ui.h `KilnUiApi.push_font_size` @632 `0.2.0` — push_font_size: text drawn until pop_font_size uses this size, in pixels at UI scale 1 (the UI scale is...
- kiln_ui.h `KilnUiApi.pop_font_size` @640 `0.2.0`
- kiln_ui.h `KilnUiApi.begin_child_ex` @648 `0.2.0` — begin_child_ex: a child region of width x height (0 = the rest, \< 0 = the rest minus that much) with...
- kiln_ui.h `KilnUiApi.set_next_item_width` @656 `0.2.0` — set_next_item_width: the width of the next widget (> 0 pixels; \< 0 = the rest of the line minus that much).
- kiln_ui.h `KilnUiApi.cursor` @664 `0.2.0` — cursor: where the next widget goes and the space left (KilnUiCursor; set out->size first). set_cursor_pos...
- kiln_ui.h `KilnUiApi.set_cursor_pos` @672 `0.2.0`
- kiln_ui.h `KilnUiApi.item` @680 `0.2.0` — item: the rectangle and state of the widget drawn last (KilnUiItem; set out->size first).
- kiln_ui.h `KilnUiApi.selectable_ex` @688 `0.2.0` — selectable_ex: a selectable row of width x height (0 = the rest of the line / one text line) with...
- kiln_ui.h `KilnUiApi.set_keyboard_focus_here` @696 `0.2.0` — set_keyboard_focus_here: the keyboard goes to the next widget (offset 0) or the one after (1)... use it on...
- kiln_ui.h `KilnUiApi.set_item_default_focus` @704 `0.2.0`
- kiln_ui.h `KilnUiApi.draw_rect_in` @712 `0.2.0` — draw_rect_in / draw_text_in: like draw_rect / draw_text on a KILN_UI_LAYER_*: WINDOW = the current...
- kiln_ui.h `KilnUiApi.draw_text_in` @720 `0.2.0`
- kiln_ui.h `KilnUiApi.text_size_ex` @728 `0.2.0` — text_size_ex: like text_size, wrapped at wrap_width when > 0.
- kiln_ui.h `KilnUiApi.push_color` @736 `0.2.0` — push_color: a colour of the current look (KILN_UI_COLOR_*) until pop_color(count) takes 'count' pushes...
- kiln_ui.h `KilnUiApi.pop_color` @744 `0.2.0`
- kiln_ui.h `KilnUiApi.push_var` @752 `0.2.0`
- kiln_ui.h `KilnUiApi.pop_var` @760 `0.2.0`
- kiln_ui.h `KilnUiApi.key_pressed` @768 `0.2.0` — key_pressed: KILN_UI_KEY_* went down this frame (keyboard or gamepad; only while Kiln has the input).
- kiln_ui.h `KilnUiApi.key_mods` @776 `0.2.0`
- kiln_ui.h `KilnUiApi.set_scroll_here_y` @784 `0.2.0` — set_scroll_here_y: scrolls the current window so the cursor sits at ratio (0 top, 0.5 middle, 1 bottom).
- kiln_ui.h `KilnUiApi.menu_page` @792 `0.2.0` — menu_page: the main-menu page's state (KilnUiMenuPage; set out->size first).
- kiln_ui.h `KilnUiApi.menu_page_drawn` @800 `0.2.0`
- kiln_ui.h `KilnUiApi.menu_page_leave` @808 `0.2.0`
- kiln_ui.h `KilnUiApi.menu_page_host` @816 `0.2.0`
- kiln_ui.h `KilnUiApi.push_font` @824 `0.2.0` — push_font: text drawn until pop_font uses a KILN_UI_FONT_* font at the current size.
- kiln_ui.h `KilnUiApi.pop_font` @832 `0.2.0`
- kiln_ui.h `KilnUiApi.subscribe_window_input` @840 `0.2.0` — subscribe_window_input: fn(record) for the game window's own input records, for a native plugin that keeps...
- kiln_ui.h `KilnUiApi.menu_shown` @848 `0.2.2` — menu_shown: KILN_UI_MENU_SHOW_* (Kiln.Ui sets it from Kiln's setting "modEntries" in...
- kiln_ui.h `KilnUiApi.menu_entries` @856 `0.2.2`
- kiln_ui.h `KilnUiApi.menu_activate` @864 `0.2.2`
- kiln_ui.h `KilnUiApi.menu_scroll` @872 `0.2.2` — menu_scroll: KILN_UI_SCROLL_* (any thread).
- kiln_ui.h `KilnUiApi.subscribe_key_ex` @880 `0.2.2` — v7 (0.2.0-dev.27; check header.size >= offsetof(KilnUiApi, subscribe_key_ex) + sizeof(void*)) ----...
- kiln_ui.h `KilnUiApi.set_next_window_size_constraints` @888 `0.2.4` — Additive size-guarded tail: inside a frame callback, constrain the next window in screen pixels.
- kiln_ui.h `KilnUiApi.menu_footer` @896 `0.2.5` — Additive size-guarded tail (0.2.0-dev.29.11; check header.size through this member and its non-null...
- kiln_ui.h `KilnUiApi.image_load_rgba` @904 `0.2.7` — Additive size-guarded tail (0.2.0-dev.29.15; check header.size >= offsetof(KilnUiApi, image_load_rgba) +...
- kiln_ui.h `KilnUiApi.screen_target` @912 `0.2.7` — Additive size-guarded tail (0.2.0-dev.29.15; check header.size >= offsetof(KilnUiApi, screen_target) +...
- kiln_ui.h `KilnUiApi.image_state` @920 `0.2.7` — Additive size-guarded tail (0.2.0-dev.29.15; check header.size >= offsetof(KilnUiApi, image_state) +...
- kiln_ui.h `KilnUiApi.theme_create` @928 `0.2.8` — Additive size-guarded tail (0.2.0-dev.29.16; check header.size >= offsetof(KilnUiApi, x) + sizeof(void*)...
- kiln_ui.h `KilnUiApi.theme_free` @936 `0.2.8`
- kiln_ui.h `KilnUiApi.push_theme` @944 `0.2.8`
- kiln_ui.h `KilnUiApi.set_look` @952 `0.2.8`
- kiln_ui.h `KilnUiApi.look_info` @960 `0.2.8`
- kiln_ui.h `KilnUiApi.font_load` @968 `0.2.8`
- kiln_ui.h `KilnUiApi.font_free` @976 `0.2.8`
- kiln_ui.h `KilnUiApi.push_font_handle` @984 `0.2.8`
- kiln_ui.h `KilnUiApi.image_ex` @992 `0.2.8` — Additive size-guarded tail (0.2.0-dev.29.16; check header.size >= offsetof(KilnUiApi, x) + sizeof(void*)...
- kiln_ui.h `KilnUiApi.image_opaque_rect` @1000 `0.2.8`
- kiln_ui.h `KilnUiApi.set_texts` @1008 `0.2.8` — Additive size-guarded tail (0.2.0-dev.29.16; check header.size >= offsetof(KilnUiApi, set_texts) +...
- kiln_ui.h `KilnUiApi.graphics_set` @1016 `0.2.10` — Additive size-guarded tail (0.2.0-dev.29.18; check header.size >= offsetof(KilnUiApi, x) + sizeof(void*)...
- kiln_ui.h `KilnUiApi.graphics_status` @1024 `0.2.10`
- kiln_ui.h `KilnUiApi.chat_completion` @1032 `0.2.11` — Appended internal-only slot (issue #44).
- kiln_ui.h `KilnUiApi.subscribe_pointer_press` @1040 `0.2.12` — Additive size-guarded tail (0.2.0-dev.30; check header.size >= offsetof(KilnUiApi...
- kiln_ui.h `KilnUiApi.chat_search` @1048 `0.2.13` — Phase 1c: append-only internal Kiln.Ui slot.
- kiln_ui.h `KilnUiApi.pointer` @1056 `0.2.13` — Additive size-guarded tail (0.2.0-dev.30.3; check header.size >= offsetof(KilnUiApi, x) + sizeof(void*)...
- kiln_ui.h `KilnUiApi.drag_source` @1064 `0.2.13`
- kiln_ui.h `KilnUiApi.drop_target` @1072 `0.2.13`
- kiln_ui.h `KilnUiApi.popups` @1080 `0.2.19` — Additive size-guarded tail (0.2.0-dev.31.9; check header.size >= offsetof(KilnUiApi, popups) +...
- kiln_ui.h `KilnUiApi.window_state` @1088 `0.2.23` — Additive size-guarded tail (0.2.0-dev.31.16, GitHub issue 149; check header.size >= offsetof(KilnUiApi...
- kiln_ui.h `KilnUiApi.claim_back` @1096 `0.2.35` — Additive size-guarded tail (0.2.0-dev.32.2, the Kiln shell's Back stack; check header.size >=...
- kiln_ui.h `KilnUiApi.chat_lines` @1104 `0.2.39` — Additive size-guarded tail (GitHub issue 44 phase 2; check header.size >= offsetof(KilnUiApi, chat_lines)...
- kiln_ui.h `KilnUiApi.draw_scope_begin` @1112 `0.2.45` — Additive size-guarded tail (0.2.0-dev.32.17; check header.size >= offsetof(KilnUiApi, draw_scope_end) +...
- kiln_ui.h `KilnUiApi.draw_scope_end` @1120 `0.2.45`
- kiln_ui.h `KilnUiApi.is_window_hovered` @1128 `0.2.50` — Additive size-guarded tail (0.2.0-dev.32.28; check header.size >= offsetof(KilnUiApi, is_window_hovered) +...
- kiln_ui.h `KilnUiApi.mod_keys_blocked` @1136 `0.2.57` — Any thread.
- kiln_ui.h `KilnUiApi.table_sort_specs` @1144 `1.0.0` — Additive size-guarded tail (check header.size >= offsetof(KilnUiApi, table_sort_specs) + sizeof(void*) and...
- kiln_ui.h `KilnUiApi.wheel_open_tree` @1152 `1.0.0` — Additive size-guarded tail (since 1.0; check header.size >= offsetof(KilnUiApi, wheel_open_tree) +...
- kiln_ui.h `KilnUiApi.wheel_rings_shown` @1160 `1.0.0` — Additive size-guarded tail (since 1.0; check header.size >= offsetof(KilnUiApi, wheel_rings_shown) +...
- kiln_ui.h `KilnUiApi.text_strike` @1168 `1.0.0` — Additive size-guarded tail (since 1.0; check header.size >= offsetof(KilnUiApi, text_strike) +...
- kiln_ui.h `KilnUiApi.outer_window_rect` @1176 `1.0.0` — Additive size-guarded tail (since 1.0; check header.size >= offsetof(KilnUiApi, outer_window_rect) +...
### KilnUiTickApi — 32 bytes
- kiln_ui.h `KilnUiTickApi.subscribe` @8
- kiln_ui.h `KilnUiTickApi.unsubscribe` @16
- kiln_ui.h `KilnUiTickApi.in_menu` @24 — true while no world steps (boot, main menu, loading) and the UI frames still run
### KilnCraftMenuApi — 64 bytes
- kiln_ui.h `KilnCraftMenuApi.subscribe` @8
- kiln_ui.h `KilnCraftMenuApi.set_add` @16
- kiln_ui.h `KilnCraftMenuApi.tab_add` @24
- kiln_ui.h `KilnCraftMenuApi.remove` @32 — removes a set / tab / subscription
- kiln_ui.h `KilnCraftMenuApi.describe` @40 — JSON: per workshop the tabs and subcategories (labels as tag ids, recipe counts) and Kiln's additions
- kiln_ui.h `KilnCraftMenuApi.set_add_to` @48 `0.2.71` — v2 (since 0.2.0-dev.33.23; Kiln.Ui Ui.Crafting.AddSubcategoryTo): set_add into the Kiln tab 'tab' (a...
- kiln_ui.h `KilnCraftMenuApi.tabs` @56 `0.2.71` — v2 (since 0.2.0-dev.33.23; Kiln.Ui Ui.Crafting.Tabs): JSON of the tabs of 'workshop' (0 = the player's own...

## services/kiln_ui_activity.h — service `kiln.ui.activity`
### KilnUiActivityApi — 16 bytes
- kiln_ui_activity.h `KilnUiActivityApi.read` @8 `1.0.0` — KILN_OK with *out filled (set out->size first); KILN_ERR_UNAVAILABLE where the game's screens cannot be...

## services/kiln_ui_ammo.h — service `kiln.ui.ammo`
### KilnUiAmmoApi — 40 bytes
- kiln_ui_ammo.h `KilnUiAmmoApi.publish` @8 `0.2.15` — Client main/UI thread.
- kiln_ui_ammo.h `KilnUiAmmoApi.context` @16 `0.2.15` — Any thread, owned copy, set out->size.
- kiln_ui_ammo.h `KilnUiAmmoApi.take_picks` @24 `0.2.15` — Client main/UI thread.
- kiln_ui_ammo.h `KilnUiAmmoApi.list` @32 `0.2.71` — v2.

## services/kiln_ui_blocks.h — service `kiln.ui.blocks`
### KilnUiBlocksApi — 56 bytes
- kiln_ui_blocks.h `KilnUiBlocksApi.begin_tab_item_ex` @8 `0.2.17`
- kiln_ui_blocks.h `KilnUiBlocksApi.set_next_item_open` @16 `0.2.17`
- kiln_ui_blocks.h `KilnUiBlocksApi.item_state` @24 `0.2.17`
- kiln_ui_blocks.h `KilnUiBlocksApi.input_text_ex` @32 `0.2.17`
- kiln_ui_blocks.h `KilnUiBlocksApi.input_flags` @40 `0.2.30` — appended in 0.2.0-dev.31.33 (header.size >= 48)
- kiln_ui_blocks.h `KilnUiBlocksApi.button_ex` @48 `0.2.67` — appended in 0.2.0-dev.33.17 (header.size >= 56)

## services/kiln_ui_chest.h — service `kiln.ui.chest`
### KilnUiChestApi — 24 bytes
- kiln_ui_chest.h `KilnUiChestApi.subscribe` @8 `0.2.17` — OK+out.ok=0: budget (REGISTRATION_BUDGET/TEXT_BUDGET) or duplicate caption (REJECTED).
- kiln_ui_chest.h `KilnUiChestApi.unsubscribe` @16 `0.2.17`

## services/kiln_ui_chrome.h — service `kiln.ui.chrome`
### KilnUiChromeApi — 88 bytes
- kiln_ui_chrome.h `KilnUiChromeApi.begin` @8 `0.2.35` — begin: begins an ImGui window in the game look's frame at the scale of the look in effect (push...
- kiln_ui_chrome.h `KilnUiChromeApi.end` @16 `0.2.35` — end: the frame over the window, then ImGui's End.
- kiln_ui_chrome.h `KilnUiChromeApi.toasts` @24 `0.2.35` — toasts: draws this frame's notices ('list' oldest first) at their places, newest nearest the place's edge...
- kiln_ui_chrome.h `KilnUiChromeApi.hud` @32 `0.2.35` — hud: one box of 'count' lines at a KILN_UI_ANCHOR_*: each its icon, text and bold value (a line with none...
- kiln_ui_chrome.h `KilnUiChromeApi.set_options` @40 `0.2.35` — set_options: the player's choices (KilnUiChromeOptions).
- kiln_ui_chrome.h `KilnUiChromeApi.scale_here` @48 `0.2.35` — scale_here: pixels per UI unit of the look in effect here (inside a frame callback: the look pushed now...
- kiln_ui_chrome.h `KilnUiChromeApi.push_classic` @56 `0.2.35` — push_classic: as kiln.ui's push_style, but KILN_UI_STYLE_GAME is the game look as it was before...
- kiln_ui_chrome.h `KilnUiChromeApi.toasts_avoiding` @64 `0.2.57` — Optional v1 suffix.
- kiln_ui_chrome.h `KilnUiChromeApi.hud_layout` @72 `0.2.57` — As hud, measuring this frame's group and optionally placing it.
- kiln_ui_chrome.h `KilnUiChromeApi.hud_layout_avoiding` @80 `1.0.0` — Since 1.0: as hud_layout, stepping aside from the visible panel rectangles in overlay pixels for just this...
