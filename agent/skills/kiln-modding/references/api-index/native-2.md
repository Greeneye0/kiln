# Native ABI rows (mod API 1.0.0): part 2 of 5

One line per row: header, `Table.row`, @offset, mod API, comment (native.md says more).

## services/kiln_creature_control.h — service `kiln.creature_control`
### KilnCreatureControlApi — 200 bytes
- kiln_creature_control.h `KilnCreatureControlApi.bind_body` @8 `0.2.3` — One binding reference of 'owner' to the body (idempotent per owner; other owners may share the key).
- kiln_creature_control.h `KilnCreatureControlApi.acquire_control` @16 `0.2.3` — Admission.
- kiln_creature_control.h `KilnCreatureControlApi.query_control` @24 `0.2.3` — The complete state of a lease (any owner may read).
- kiln_creature_control.h `KilnCreatureControlApi.can_drive` @32 `0.2.3` — *out = 1 only while 'lease' is the body's Active winner, belongs to 'owner', and key and...
- kiln_creature_control.h `KilnCreatureControlApi.release_control` @40 `0.2.3` — Releases the owner's lease: drive permission ends at once, then the body is restored when no lease is...
- kiln_creature_control.h `KilnCreatureControlApi.notices` @48 `0.2.3` — Takes up to 'capacity' notices of the owner's leases, oldest first (each exactly a KilnControlState...
- kiln_creature_control.h `KilnCreatureControlApi.quarantine` @56 `0.2.3` — Latches the body's quarantine (cause KILN_CONTROL_CAUSE_*): every lease loses authority at once and its...
- kiln_creature_control.h `KilnCreatureControlApi.body_retired` @64 `0.2.3` — The owner destroyed the body: the broker checks it is gone at a job barrier, keeps its root denied for the...
- kiln_creature_control.h `KilnCreatureControlApi.root_policy` @72 `0.2.3` — 1: deny every outgoing effect of hits whose root is this entity (a quarantined or retired body of this...
- kiln_creature_control.h `KilnCreatureControlApi.next_request` @80 `0.2.3` — A new request id for the owner (unique, increasing; allocate just before acquire_control).
- kiln_creature_control.h `KilnCreatureControlApi.release_body` @88 `0.2.3` — Drops the owner's binding reference.
- kiln_creature_control.h `KilnCreatureControlApi.drive_ground` @96 `0.2.58` — Queues a command under the caller's exact winning input lease.
- kiln_creature_control.h `KilnCreatureControlApi.spawn_mover` @104 `0.2.58` — Spawn and bind a transient ground mover as the owner's exclusive body, then request its Vehicle lease.
- kiln_creature_control.h `KilnCreatureControlApi.retire_mover` @112 `0.2.58` — Revoke authority now, retire the exact owned body at the next safe Pre.
- kiln_creature_control.h `KilnCreatureControlApi.start_flight` @120 `0.2.58` — Flight operations are tick-thread only.
- kiln_creature_control.h `KilnCreatureControlApi.drive_flight` @128 `0.2.58`
- kiln_creature_control.h `KilnCreatureControlApi.inspect_flight` @136 `0.2.58`
- kiln_creature_control.h `KilnCreatureControlApi.land_flight` @144 `0.2.58` — Fly down to a caller-selected supported surface within 3 m horizontally and 32 m below.
- kiln_creature_control.h `KilnCreatureControlApi.take_off` @152 `0.2.74` — Since 0.2.0-dev.33.28.
- kiln_creature_control.h `KilnCreatureControlApi.drive_flight_velocity` @160 `0.2.74` — One server step at a velocity.
- kiln_creature_control.h `KilnCreatureControlApi.read_flight` @168 `0.2.74` — The newest reading of the flight, prepared by the server each step: costs no query.
- kiln_creature_control.h `KilnCreatureControlApi.check_landing` @176 `0.2.74` — Whether a landing would be accepted now: right below (landing NULL), or as the landing says.
- kiln_creature_control.h `KilnCreatureControlApi.land` @184 `0.2.74` — Starts a landing, or says why not.
- kiln_creature_control.h `KilnCreatureControlApi.cancel_landing` @192 `0.2.74` — Breaks a landing off; the body flies on.

## services/kiln_creature_model.h — service `kiln.internal.creature_model`
### KilnCreatureModelApi — 16 bytes
- kiln_creature_model.h `KilnCreatureModelApi.why` @8 `0.2.77` — One line of plain English about this creature's change in this game: which of the two ways it is drawn...

## services/kiln_creatures.h — service `kiln.creatures`
### KilnCreaturesApi — 632 bytes
- kiln_creatures.h `KilnCreaturesApi.status` @8 — any thread
- kiln_creatures.h `KilnCreaturesApi.template_count` @16 — catalog (thread-safe) ----
- kiln_creatures.h `KilnCreaturesApi.template_at` @24 — sorted by name
- kiln_creatures.h `KilnCreaturesApi.template_get` @32
- kiln_creatures.h `KilnCreaturesApi.template_find` @40 — name, display name, GUID text
- kiln_creatures.h `KilnCreaturesApi.inspect` @48 — NOT_FOUND: no such entity.
- kiln_creatures.h `KilnCreaturesApi.set` @56 — Sets a value as 'owner''s layer (owner 0 = a direct write without layer: not reverted by anyone).
- kiln_creatures.h `KilnCreaturesApi.get` @64 — The current value.
- kiln_creatures.h `KilnCreaturesApi.reset` @72 — Drops owner's layer(s): field 0 = all fields of that entity; entity 0 = all entities.
- kiln_creatures.h `KilnCreaturesApi.ai_set` @80 — component: template component short name ("Enemy01BehaviorState"; one that exists per entity only, such as...
- kiln_creatures.h `KilnCreaturesApi.ai_get` @88 — Text of the field as this entity reads it now (its copy, else the shared template). *is_private = 1 when...
- kiln_creatures.h `KilnCreaturesApi.ai_reset` @96 — Drops owner's field overrides (component/path empty = all).
- kiln_creatures.h `KilnCreaturesApi.ai_refresh` @104 — Rebuilds the private copies of one entity (0 = all) from the shared template's current bytes and...
- kiln_creatures.h `KilnCreaturesApi.ai_fields` @112 — Field list of a template component as JSON ([{"path","type","offset","bytes"}...]); thread-safe once the...
- kiln_creatures.h `KilnCreaturesApi.release_owner` @120 — Drops everything 'owner' set (values, copies, readiness): a mod unloading.
- kiln_creatures.h `KilnCreaturesApi.set_listener` @128 — One listener (the managed Kiln.Creatures).
- kiln_creatures.h `KilnCreaturesApi.command` @136 — Queues a command (tick).
- kiln_creatures.h `KilnCreaturesApi.set_ready` @144 — Lab readiness switch (tick).
- kiln_creatures.h `KilnCreaturesApi.arsenal_of` @152 — The arsenal GUID an entity's enemy AI reads now (its private EnemyArsenalReference copy or the...
- kiln_creatures.h `KilnCreaturesApi.npc_command` @160 — Appended: sends the game's NpcCommandEvent in the next sim step (any thread).
- kiln_creatures.h `KilnCreaturesApi.arsenal_define` @168 — What these are and how a mod uses them: docs/kiln/services/creatures.md "Rules and arsenals".
- kiln_creatures.h `KilnCreaturesApi.arsenal_remove` @176 — Drops owner's additions (guid NULL: all of them).
- kiln_creatures.h `KilnCreaturesApi.arsenal_info` @184 — The arsenal as the AI reads it now, as JSON: { "guid", "kiln", "attacks": [{ "index", "guid", "sequence"...
- kiln_creatures.h `KilnCreaturesApi.arsenal_refresh` @192 — Rebuilds Kiln's arsenals from the game's current data (after a kiln.content change).
- kiln_creatures.h `KilnCreaturesApi.arsenal_selftest` @200 — Reads every arsenal of the registry and writes it back through the writer in memory; counts those not...
- kiln_creatures.h `KilnCreaturesApi.rules_drain` @208 — Work for the tick side: actions the job threads queued, conditions a creature asked for.
- kiln_creatures.h `KilnCreaturesApi.rules_condition_set` @216 — Publishes a condition's value for one creature.
- kiln_creatures.h `KilnCreaturesApi.rules_condition_clear` @224 — Forgets a condition slot on every creature, and its counters.
- kiln_creatures.h `KilnCreaturesApi.rules_condition_stats` @232 — Times a slot was evaluated on job threads, and came out true.
- kiln_creatures.h `KilnCreaturesApi.rules_pump` @240 — flags bit 0: run the listener every Pre (conditions and picks due on a schedule); bit 1: time the...
- kiln_creatures.h `KilnCreaturesApi.rules_phase_set` @248 — The creature's Kiln phase: FNV-1a of a phase GUID, 0 = none.
- kiln_creatures.h `KilnCreaturesApi.rules_phase_get` @256
- kiln_creatures.h `KilnCreaturesApi.rules_status` @264 — Counters and what resolved.
- kiln_creatures.h `KilnCreaturesApi.rules_job_handler` @272 — Handler for KILN_RC_JOB / KILN_RA_JOB kinds, on the game's job threads inside the sim step: read only what...
- kiln_creatures.h `KilnCreaturesApi.attack_override` @280 — Attack override of 'owner' for one creature; the newest owner's wins. override NULL drops owner's.
- kiln_creatures.h `KilnCreaturesApi.attack_pick_arsenal` @288 — Marks an arsenal as "picked by code": until a creature using it has an override (even an empty one), its...
- kiln_creatures.h `KilnCreaturesApi.ai_switch` @296 — The game's AI switch for one creature (DynamicEnemy01BehaviorState.enabled), a layer of 'owner': off while...
- kiln_creatures.h `KilnCreaturesApi.ai_switch_get` @304 — 1 when the AI runs, 0 when it is off.
- kiln_creatures.h `KilnCreaturesApi.target_prefer` @312 — Holds 'target' as the creature's combat target for 'seconds': the game keeps a target while its next...
- kiln_creatures.h `KilnCreaturesApi.villager_brain` @320 `0.2.30` — A villager's enemy brain on (on 1) or off (0) as a layer of 'owner': on while any owner wants it on and no...
- kiln_creatures.h `KilnCreaturesApi.villager_brains_status` @328 `0.2.30` — The gate's state and counters.
- kiln_creatures.h `KilnCreaturesApi.gate_set` @336 `0.2.33` — since 0.2.0-dev.32 round 3 (the Gate; check header.size >= offsetof(KilnCreaturesApi, gate_below) +...
- kiln_creatures.h `KilnCreaturesApi.gate_below` @344 `0.2.33` — The value beneath the Gate's layer: the top owner layer, else the value before the first change, else the...
- kiln_creatures.h `KilnCreaturesApi.npc_motion` @352 `0.2.47` — 0.2.47.
- kiln_creatures.h `KilnCreaturesApi.npc_go_to` @360 `0.2.47` — Tick thread.
- kiln_creatures.h `KilnCreaturesApi.npc_go_to_drop` @368 `0.2.47` — Tick thread.
- kiln_creatures.h `KilnCreaturesApi.calm` @376 `0.2.47` — Synchronous, tick thread between steps: clear player-only/all fights through attributed synchronous Gate...
- kiln_creatures.h `KilnCreaturesApi.calm_ready` @384 `0.2.47` — Tick thread: readiness of calm, with a process-lifetime reason.
- kiln_creatures.h `KilnCreaturesApi.anim_state_set` @392 `0.2.54` — Tick thread.
- kiln_creatures.h `KilnCreaturesApi.anim_state_get` @400 `0.2.54` — Tick thread.
- kiln_creatures.h `KilnCreaturesApi.anim_state_status` @408 `0.2.54` — Any thread.
- kiln_creatures.h `KilnCreaturesApi.villager_return_to_post` @416 `0.2.58` — Tick thread (since 0.2.0-dev.33).
- kiln_creatures.h `KilnCreaturesApi.target_forget` @424 `0.2.60` — Tick thread (since 0.2.0-dev.33.2; CreatureRef.ForgetTarget, VillagerCombat.ClearTarget).
- kiln_creatures.h `KilnCreaturesApi.control_target` @432 `0.2.74` — Tick thread (since 1.0; CreatureRef.ControlledTarget): the target 'entity' holds through...
- kiln_creatures.h `KilnCreaturesApi.rules_job_handler_get` @440 `0.2.74` — What rules_job_handler holds, by the same id.
- kiln_creatures.h `KilnCreaturesApi.rules_job_handlers` @448 `0.2.74`
- kiln_creatures.h `KilnCreaturesApi.graph_input_hold` @456 `0.2.74` — since 0.2.0-dev.33.28: numbers of a creature's animation graph, held by mods (appended; a reader checks...
- kiln_creatures.h `KilnCreaturesApi.graph_input_set` @464 `0.2.74`
- kiln_creatures.h `KilnCreaturesApi.graph_input_release` @472 `0.2.74`
- kiln_creatures.h `KilnCreaturesApi.graph_input_hold_state` @480 `0.2.74`
- kiln_creatures.h `KilnCreaturesApi.graph_input_get` @488 `0.2.74`
- kiln_creatures.h `KilnCreaturesApi.graph_state_get` @496 `0.2.74`
- kiln_creatures.h `KilnCreaturesApi.graph_of` @504 `0.2.74`
- kiln_creatures.h `KilnCreaturesApi.graph_input_show` @512 `0.2.74` — since 0.2.0-dev.33.28: this screen's own creature graphs (appended; a reader checks header.size >= 536)...
- kiln_creatures.h `KilnCreaturesApi.graph_input_hide` @520 `0.2.74`
- kiln_creatures.h `KilnCreaturesApi.graph_screen_get` @528 `0.2.74`
- kiln_creatures.h `KilnCreaturesApi.hit_shapes_bind` @536 `0.2.80` — since mod API 0.2.80 (0.2.0-dev.33.37): joint-attached creature hit shapes (appended; check header.size >=...
- kiln_creatures.h `KilnCreaturesApi.hit_shapes_unbind` @544 `0.2.80`
- kiln_creatures.h `KilnCreaturesApi.hit_shapes_set_enabled` @552 `0.2.80`
- kiln_creatures.h `KilnCreaturesApi.hit_shapes_get` @560 `0.2.80`
- kiln_creatures.h `KilnCreaturesApi.hit_shapes_status` @568 `0.2.80`
- kiln_creatures.h `KilnCreaturesApi.make_noise` @576 `0.2.80` — make_noise: tick thread, server world.
- kiln_creatures.h `KilnCreaturesApi.last_noise` @584 `0.2.80`
- kiln_creatures.h `KilnCreaturesApi.circle_set` @592 `0.2.80` — circle_set: 'owner''s order on 'entity' (the newest order on a creature wins and the earlier one is gone).
- kiln_creatures.h `KilnCreaturesApi.circle_stop` @600 `0.2.80`
- kiln_creatures.h `KilnCreaturesApi.circle_get` @608 `0.2.80`
- kiln_creatures.h `KilnCreaturesApi.graph_time_get` @616 `0.2.80` — since mod API 0.2.80 (0.2.0-dev.33.37): where in its clip a creature is (appended; check header.size >=...
- kiln_creatures.h `KilnCreaturesApi.graph_screen_time_get` @624 `0.2.80`

## services/kiln_decisions.h — service `kiln.decisions`
### KilnDecisionsApiV1 — 192 bytes
- kiln_decisions.h `KilnDecisionsApiV1.supported_kinds` @8 `0.2.4` — Bit n is set when kind n has a producer that is on: for a hooked kind (1, 2) its symbols resolved, and its...
- kiln_decisions.h `KilnDecisionsApiV1.attach` @16 `0.2.4` — Makes 'dispatcher' the one consumer.
- kiln_decisions.h `KilnDecisionsApiV1.resolve_entity` @24 `0.2.4` — Refreshes and returns the metadata row of one entity without a discovery scan. position may be null.
- kiln_decisions.h `KilnDecisionsApiV1.interest` @32 `0.2.4` — Replaces the consumer's interest in one kind: all entities, or a copied list (at most...
- kiln_decisions.h `KilnDecisionsApiV1.enqueue_prepared` @40 `0.2.4` — Pre adapters only, kinds 16, 17, 18: copies the request and assigns request_id, world_epoch, capture_step...
- kiln_decisions.h `KilnDecisionsApiV1.begin_requests` @48 `0.2.4`
- kiln_decisions.h `KilnDecisionsApiV1.read_requests` @56 `0.2.4`
- kiln_decisions.h `KilnDecisionsApiV1.ack_requests` @64 `0.2.4`
- kiln_decisions.h `KilnDecisionsApiV1.answer` @72 `0.2.4` — Answers one request. receipt->accepted is 1 when this call decided it, 0 when it was terminal already or...
- kiln_decisions.h `KilnDecisionsApiV1.begin_outcomes` @80 `0.2.4`
- kiln_decisions.h `KilnDecisionsApiV1.read_outcomes` @88 `0.2.4`
- kiln_decisions.h `KilnDecisionsApiV1.ack_outcomes` @96 `0.2.4`
- kiln_decisions.h `KilnDecisionsApiV1.reevaluate_pickup` @104 `0.2.4` — Forgets what the walk-over producer remembers about (drop, receiver) so the next exposure asks again.
- kiln_decisions.h `KilnDecisionsApiV1.detach` @112 `0.2.4` — Releases every pending hold and the consumer's interests.
- kiln_decisions.h `KilnDecisionsApiV1.window_begin` @120 `0.2.4` — Core only: after all Pre subscribers / after WaitWorldJobs, before the Post subscribers.
- kiln_decisions.h `KilnDecisionsApiV1.window_end` @128 `0.2.4`
- kiln_decisions.h `KilnDecisionsApiV1.set_death_guard` @136 `0.2.4` — ======== appended: the native guard seam (19d-pets).
- kiln_decisions.h `KilnDecisionsApiV1.enqueue_native` @144 `0.2.4` — ======== appended: the verdict route of native Pre adapters (kind 18, kiln.items' equipment sets).
- kiln_decisions.h `KilnDecisionsApiV1.prepare_kind` @152 `0.2.4` — ======== appended since 0.2.0-dev.29: producers that start when a mod listens, and the core's window calls.
- kiln_decisions.h `KilnDecisionsApiV1.window_wanted` @160 `0.2.4` — Core only, after the last Pre subscriber of a step: nonzero when the step needs window_begin and...
- kiln_decisions.h `KilnDecisionsApiV1.window_faulted` @168 `0.2.4` — Core only: a window call of this service faulted ('code' is the exception code); the core makes no further...
- kiln_decisions.h `KilnDecisionsApiV1.is_stopped` @176 `0.2.4` — Any thread, lock-free.
- kiln_decisions.h `KilnDecisionsApiV1.answer_by` @184 `0.2.33` — ======== appended since 0.2.0-dev.32 (the Gate, lane G10).

## services/kiln_eml.h — service `kiln.eml`
### KilnEmlApi — 40 bytes
- kiln_eml.h `KilnEmlApi.add_mod` @8 `0.2.0` — Adds one EML mod folder (with mod.json) or .zip to this start's run, from an engine plugin that owns the...
- kiln_eml.h `KilnEmlApi.phase` @16 `0.2.0` — KILN_EML_*
- kiln_eml.h `KilnEmlApi.state_json` @24 `0.2.0` — The run's result as JSON, the same text as \<game>/kiln/state/eml.json (format 1: mods[] with id, version...
- kiln_eml.h `KilnEmlApi.stand_aside` @32 `0.2.0` — v2: reserve the startup data writer for a runtime that runs EML itself.

## services/kiln_eml_archive.h — service `kiln.eml.archive`
### KilnEmlArchiveApiV1 — 152 bytes
- kiln_eml_archive.h `KilnEmlArchiveApiV1.acquire` @8 `0.2.12` — Four-slot OFFSETS remain 8/16/24/32 (40-byte extent), NOT old call ABI.
- kiln_eml_archive.h `KilnEmlArchiveApiV1.identity` @16 `0.2.12`
- kiln_eml_archive.h `KilnEmlArchiveApiV1.resource_json` @24 `0.2.12` — kiln.boot query grammar (boot_service.cpp:210-251): resource:\<lowercase canonical GUID>/\<8 hex qualified...
- kiln_eml_archive.h `KilnEmlArchiveApiV1.release` @32 `0.2.12`
- kiln_eml_archive.h `KilnEmlArchiveApiV1.registry_metadata` @40 `0.2.12` — since sfi -- immutable read subset. limit=0: header only (types=[]). first/limit are ordered registry...
- kiln_eml_archive.h `KilnEmlArchiveApiV1.find_resource` @48 `0.2.12` — since sfi -- find/read include finalized staged entries in this generation; list is reference-catalog...
- kiln_eml_archive.h `KilnEmlArchiveApiV1.list_resources` @56 `0.2.12` — capacity/required in ELEMENTS; fixed sizeof(KilnAssetKey) stride.
- kiln_eml_archive.h `KilnEmlArchiveApiV1.read_resource` @64 `0.2.12`
- kiln_eml_archive.h `KilnEmlArchiveApiV1.content_read_range` @72 `0.2.12` — Game-reference contents only, never new staged content or arbitrary files.
- kiln_eml_archive.h `KilnEmlArchiveApiV1.list_contents` @80 `0.2.12` — Entire reference-catalog suffix from first, capacity/required in ELEMENTS, fixed sizeof(KilnContentHash)...
- kiln_eml_archive.h `KilnEmlArchiveApiV1.value_decode` @88 `0.2.12` — since sfi -- stateless neutral-tree codecs; registry is an issued view.
- kiln_eml_archive.h `KilnEmlArchiveApiV1.value_encode` @96 `0.2.12`
- kiln_eml_archive.h `KilnEmlArchiveApiV1.loaded_field` @104 `0.2.12`
- kiln_eml_archive.h `KilnEmlArchiveApiV1.attribute_catalog` @112 `0.2.12` — since sfi -- immutable metadata/calculation over caller-owned scalar bits. selector_json has its OWN...
- kiln_eml_archive.h `KilnEmlArchiveApiV1.attribute_resolve` @120 `0.2.12`
- kiln_eml_archive.h `KilnEmlArchiveApiV1.attribute_evaluate` @128 `0.2.12`
- kiln_eml_archive.h `KilnEmlArchiveApiV1.error_copy` @136 `0.2.12` — since sfi -- pure immutable error transport, never IO/codec replay.
- kiln_eml_archive.h `KilnEmlArchiveApiV1.error_release` @144 `0.2.12`

## services/kiln_eml_startup.h
### KilnEmlStartupApiV1 — 56 bytes
- kiln_eml_startup.h `KilnEmlStartupApiV1.attach` @8 `0.2.12`
- kiln_eml_startup.h `KilnEmlStartupApiV1.witness_wait` @16 `0.2.12`
- kiln_eml_startup.h `KilnEmlStartupApiV1.witness_recheck` @24 `0.2.12`
- kiln_eml_startup.h `KilnEmlStartupApiV1.native_terminal` @32 `0.2.12`
- kiln_eml_startup.h `KilnEmlStartupApiV1.outcome` @40 `0.2.12`
- kiln_eml_startup.h `KilnEmlStartupApiV1.published_identity` @48 `0.2.12`

## services/kiln_eml_values.h — service `kiln.eml.values`
### KilnEmlValuesApiV1 — 144 bytes
- kiln_eml_values.h `KilnEmlValuesApiV1.arena_create` @8 `0.2.12` — Returns a creator-host CONTROL lease, not the public identity.arena ID.
- kiln_eml_values.h `KilnEmlValuesApiV1.arena_close` @16 `0.2.12`
- kiln_eml_values.h `KilnEmlValuesApiV1.arena_collect` @24 `0.2.12`
- kiln_eml_values.h `KilnEmlValuesApiV1.value_open` @32 `0.2.12`
- kiln_eml_values.h `KilnEmlValuesApiV1.value_info` @40 `0.2.12`
- kiln_eml_values.h `KilnEmlValuesApiV1.value_read` @48 `0.2.12`
- kiln_eml_values.h `KilnEmlValuesApiV1.value_child` @56 `0.2.12`
- kiln_eml_values.h `KilnEmlValuesApiV1.value_set` @64 `0.2.12`
- kiln_eml_values.h `KilnEmlValuesApiV1.value_clone` @72 `0.2.12`
- kiln_eml_values.h `KilnEmlValuesApiV1.value_export` @80 `0.2.12` — selected_type empty: convert this already-validated graph's exact type.
- kiln_eml_values.h `KilnEmlValuesApiV1.value_close` @88 `0.2.12` — Closes ANY lease kind: value, iterator, immutable result/payload/error.
- kiln_eml_values.h `KilnEmlValuesApiV1.value_result_copy` @96 `0.2.12` — Immutable retained result only: no second lookup/stringify/pop/next.
- kiln_eml_values.h `KilnEmlValuesApiV1.value_array_push` @104 `0.2.12`
- kiln_eml_values.h `KilnEmlValuesApiV1.value_array_insert` @112 `0.2.12`
- kiln_eml_values.h `KilnEmlValuesApiV1.value_array_pop` @120 `0.2.12`
- kiln_eml_values.h `KilnEmlValuesApiV1.value_array_remove` @128 `0.2.12`
- kiln_eml_values.h `KilnEmlValuesApiV1.value_array_clear` @136 `0.2.12`

## services/kiln_engine.h — service `kiln.engine`
### KilnEngineApi — 24 bytes
- kiln_engine.h `KilnEngineApi.identity` @8 `0.2.10` — The image and the selected profile.
- kiln_engine.h `KilnEngineApi.gate_stats` @16 `0.2.10` — A copy of the counters.

## services/kiln_example.h — service `kiln.example`
### KilnExampleApi — 16 bytes
- kiln_example.h `KilnExampleApi.steps` @8

## services/kiln_fishing.h — service `kiln.fishing`
### KilnFishingApi — 104 bytes
- kiln_fishing.h `KilnFishingApi.available` @8 `1.0.0` — 1 when fishing.catch_count resolved on this build and has not faulted.
- kiln_fishing.h `KilnFishingApi.set_rule` @16 `1.0.0` — Adds an owner-scoped catch count rule and lazily installs the hook.
- kiln_fishing.h `KilnFishingApi.remove_rule` @24 `1.0.0` — Removes a rule by handle.
- kiln_fishing.h `KilnFishingApi.clear_owner` @32 `1.0.0` — Drops every rule and catch-event subscriber owned by owner.
- kiln_fishing.h `KilnFishingApi.get_rule` @40 `1.0.0` — Reads a single active rule by handle (KILN_ERR_NOT_FOUND if absent).
- kiln_fishing.h `KilnFishingApi.list_rules` @48 `1.0.0` — Lists all active rules; writes total count to out_count (may pass capacity=0 to query count).
- kiln_fishing.h `KilnFishingApi.set_registry_factor` @56 `1.0.0` — Registry back-end setter for fishing.catchCountFactor: factor \< 0 removes the registry layer for...
- kiln_fishing.h `KilnFishingApi.get_registry_factor` @64 `1.0.0` — Reads the registry catchCountFactor for template_guid (*out_has_registry = 0 and *out_factor = 1.0f if unset).
- kiln_fishing.h `KilnFishingApi.register_catch_template` @72 `1.0.0` — Registers catch kind (KILN_FISHING_KIND_*) for a catch template GUID (optional metadata cache).
- kiln_fishing.h `KilnFishingApi.subscribe_catch` @80 `1.0.0` — Subscribes to cancelable/mutable catch events on the tick thread; lazily installs hook.
- kiln_fishing.h `KilnFishingApi.unsubscribe_catch` @88 `1.0.0` — Removes a catch-event subscription by handle.
- kiln_fishing.h `KilnFishingApi.status` @96 `1.0.0` — Diagnostics snapshot.

## services/kiln_gamedata.h — service `kiln.gamedata`
### KilnGamedataApi — 176 bytes
- kiln_gamedata.h `KilnGamedataApi.status` @8 — JSON {ready, sections: {name: {available, count, changed}}, configs, externals, definitions, detail}.
- kiln_gamedata.h `KilnGamedataApi.count` @16
- kiln_gamedata.h `KilnGamedataApi.entry_at` @24
- kiln_gamedata.h `KilnGamedataApi.find` @32 — key: name (exact, then ignoring case), "0x" id, GUID ("\<guid>#k" sub-sequences), "template:\<name>"...
- kiln_gamedata.h `KilnGamedataApi.get` @40 — A leaf's current value and the game's original.
- kiln_gamedata.h `KilnGamedataApi.get_json` @48 — Any node as JSON: {"path", "type", "value", "original" (leaves), "writable", "address", "config"}.
- kiln_gamedata.h `KilnGamedataApi.set` @56
- kiln_gamedata.h `KilnGamedataApi.set_json` @64 — value_json: any JSON value for the path (fans out over [*] and objects). report: {"applied", "errors"}.
- kiln_gamedata.h `KilnGamedataApi.reset` @72 — Takes owner's layers of that path (and below) off.
- kiln_gamedata.h `KilnGamedataApi.fields` @80 — Every leaf below 'prefix' (empty: the whole entry) as a JSON array [{"path", "type", "value"...
- kiln_gamedata.h `KilnGamedataApi.dump` @88 — Writes entries as JSON (key empty: the whole section, one entry per line) to path (empty...
- kiln_gamedata.h `KilnGamedataApi.configs` @96 — The config vocabulary: [{"id": "0xaf236ece", "names": ["ManaCost"], "programs": n, "type": "..."}].
- kiln_gamedata.h `KilnGamedataApi.register_section` @104
- kiln_gamedata.h `KilnGamedataApi.unregister_section` @112
- kiln_gamedata.h `KilnGamedataApi.define` @120 — Clones (data-pack "add" lists): a JSON object {"guid", "name", "base", "fields": {...}}; report as...
- kiln_gamedata.h `KilnGamedataApi.definitions` @128
- kiln_gamedata.h `KilnGamedataApi.buff_budget` @136 `0.2.4` — buff clones that answer: appended since 0.2.0-dev.29 (version stays 1).
- kiln_gamedata.h `KilnGamedataApi.define_buff_result` @144 `0.2.4` — Defines a buff clone (clone_json as define(): {"guid", "name", "base", "fields", "displayName"...
- kiln_gamedata.h `KilnGamedataApi.buff_registration` @152 `0.2.4` — The answer for registration_id now (what became of the definition since: registered, superseded by a later...
- kiln_gamedata.h `KilnGamedataApi.creature_budget` @160 `0.2.74` — the room left for creatures: appended since 0.2.0-dev.33.28 (version stays 1).
- kiln_gamedata.h `KilnGamedataApi.waiting` @168 `0.2.75` — the pack sections that wait: appended since 0.2.0-dev.33.29 (version stays 1).

## services/kiln_gameplay.h — service `kiln.gameplay`
### KilnGameplayApi — 160 bytes
- kiln_gameplay.h `KilnGameplayApi.subscribe` @8 — kinds_mask: bit (1 \<\< KILN_GAMEPLAY_*).
- kiln_gameplay.h `KilnGameplayApi.unsubscribe` @16
- kiln_gameplay.h `KilnGameplayApi.zone_add` @24 — Zones. *out_id never 0.
- kiln_gameplay.h `KilnGameplayApi.zone_update` @32
- kiln_gameplay.h `KilnGameplayApi.zone_remove` @40
- kiln_gameplay.h `KilnGameplayApi.zone_denies` @48 — Would 'action' (one KILN_GAMEPLAY_DENY_* bit) by 'player' at 'position' be denied? *out_zone = the zone.
- kiln_gameplay.h `KilnGameplayApi.inject` @56 — Queues one request event; Kiln's program sends it in the next step, so it is seen (and may be canceled) in...
- kiln_gameplay.h `KilnGameplayApi.watch` @64 — Adds / removes an entity to the teleport watch list (players are always watched).
- kiln_gameplay.h `KilnGameplayApi.status` @72
- kiln_gameplay.h `KilnGameplayApi.recipe` @80 — Recipes.
- kiln_gameplay.h `KilnGameplayApi.workshop_recipes` @88 — The recipe ids a workshop offers; *out_count = how many (BUFFER_TOO_SMALL when more than capacity).
- kiln_gameplay.h `KilnGameplayApi.entity_filter` @96 — Which KILN_GAMEPLAY_ENTITY_* categories ENTITY_JOINED / ENTITY_LEFT report (0 = none: the hooks only test...
- kiln_gameplay.h `KilnGameplayApi.spawn_replace` @104 — Natural-spawn template replacement, decided inside random_spawner's QueueSpawn call (worker thread, from...
- kiln_gameplay.h `KilnGameplayApi.spawn_replace_clear` @112 — Removes every replacement rule of 'owner' (a mod unloading).
- kiln_gameplay.h `KilnGameplayApi.component_change` @120 `0.2.0` — Queues one change of an interaction-offer component on 'entity' (never a player).
- kiln_gameplay.h `KilnGameplayApi.request_build` @128 `0.2.4` — First-use build interest, AnyThread.
- kiln_gameplay.h `KilnGameplayApi.request_hooks` @136 `0.2.4` — AnyThread.
- kiln_gameplay.h `KilnGameplayApi.zone_denies_sphere` @144 `0.2.44` — --- added later in v1 (since 0.2.0-dev.32.16): check header.size --- Would 'action' (one...
- kiln_gameplay.h `KilnGameplayApi.terraform_exempt` @152 `0.2.56` — --- added later in v1 (since 0.2.0-dev.32.37): check header.size --- Kiln's zones do not refuse the...

## services/kiln_gameplay_hammer.h — service `kiln.gameplay.hammer`
### KilnGameplayHammerApi — 40 bytes
- kiln_gameplay_hammer.h `KilnGameplayHammerApi.set` @8 `0.2.44` — Sets 'player''s material (a voxel material id, 1..255) for the hammer's placements in the live server world.
- kiln_gameplay_hammer.h `KilnGameplayHammerApi.clear` @16 `0.2.44` — Takes away 'player''s material if 'owner' set it (player 0: every one 'owner' set).
- kiln_gameplay_hammer.h `KilnGameplayHammerApi.get` @24 `0.2.44` — 'player''s material and the owner that set it (either out may be NULL).
- kiln_gameplay_hammer.h `KilnGameplayHammerApi.status` @32 `0.2.44` — A copy of the counters.

## services/kiln_gameplay_protect.h — service `kiln.gameplay.protect`
### KilnGameplayProtectApi — 104 bytes
- kiln_gameplay_protect.h `KilnGameplayProtectApi.zone_kinds` @8 `0.2.30` — Limits zone 'zone_id''s INTERACT, LOOT and TRANSFER denies to hosts of 'kinds' (KILN_GAMEPLAY_KIND_*; ALL...
- kiln_gameplay_protect.h `KilnGameplayProtectApi.object_add` @16 `0.2.30` — Protects one object, owned by 'owner'. *out_id never 0.
- kiln_gameplay_protect.h `KilnGameplayProtectApi.object_update` @24 `0.2.30` — Replaces a protection (same entity rules).
- kiln_gameplay_protect.h `KilnGameplayProtectApi.object_remove` @32 `0.2.30`
- kiln_gameplay_protect.h `KilnGameplayProtectApi.object_denies` @40 `0.2.30` — Would 'action' (one KILN_GAMEPLAY_DENY_* bit) by 'player' on 'entity' be refused by an object?
- kiln_gameplay_protect.h `KilnGameplayProtectApi.object_active` @48 `0.2.30` — 1: the protection is active; 0: inactive (its entity is gone) or no such id.
- kiln_gameplay_protect.h `KilnGameplayProtectApi.kind_of` @56 `0.2.30` — KILN_GAMEPLAY_KIND_* of an entity (NONE for a player or an entity with no offer that fits no kind).
- kiln_gameplay_protect.h `KilnGameplayProtectApi.status` @64 `0.2.30` — Any thread.
- kiln_gameplay_protect.h `KilnGameplayProtectApi.host_denies` @72 `0.2.45` — --- since 0.2.0-dev.32.17: check header.size --- Would 'action' (one KILN_GAMEPLAY_DENY_* bit) by 'player'...
- kiln_gameplay_protect.h `KilnGameplayProtectApi.denies_any` @80 `0.2.45` — The bits of 'actions' (KILN_GAMEPLAY_DENY_*) that some zone or some protected object denies now (to...
- kiln_gameplay_protect.h `KilnGameplayProtectApi.held_input` @88 `0.2.46` — --- since 0.2.0-dev.32.18: check header.size --- The client actions judged from a held copy, 0..n-1...
- kiln_gameplay_protect.h `KilnGameplayProtectApi.held_decide` @96 `0.2.46` — Judges one held action of held_input 'index': 'payload' = the action's struct as the client sent it...

## services/kiln_gate.h — service `kiln.gate`
### KilnGateApi — 216 bytes
- kiln_gate.h `KilnGateApi.status` @8 `0.2.33` — where one world's Gate stands (set out->size and out->world_kind).
- kiln_gate.h `KilnGateApi.resolve` @16 `0.2.33` — a text ref -> its field (out, size set by the caller) and, when the ref names a key, the key (key_out may...
- kiln_gate.h `KilnGateApi.read` @24 `0.2.33` — a scalar field's value as mods see it (resolved: the Gate's writes and holds included)
- kiln_gate.h `KilnGateApi.read_json` @32 `0.2.33` — any field by text ref, as JSON (lists, ids, enums by name)
- kiln_gate.h `KilnGateApi.write` @40 `0.2.33` — queue one write; *ticket (never 0) names it in result() and notices
- kiln_gate.h `KilnGateApi.hold` @48 `0.2.33` — hold a field; *out: the hold's handle (release); *ticket (may be NULL): its first application's result.
- kiln_gate.h `KilnGateApi.release` @56 `0.2.33` — end a hold (removal: KILN_GATE_REMOVAL_DEFAULT = the hold's own; REVERT; KEEP).
- kiln_gate.h `KilnGateApi.set_removal` @64 `0.2.33` — change the removal choice for a field the owner wrote or holds
- kiln_gate.h `KilnGateApi.result` @72 `0.2.33` — a ticket's result (out->size set).
- kiln_gate.h `KilnGateApi.txn_begin` @80 `0.2.33` — several writes in one turn, all or nothing: writes with KilnGateWrite.txn = *txn wait until txn_commit...
- kiln_gate.h `KilnGateApi.txn_commit` @88 `0.2.33`
- kiln_gate.h `KilnGateApi.txn_abort` @96 `0.2.33`
- kiln_gate.h `KilnGateApi.frame_open` @104 `0.2.33` — per-frame reads, no copies ---- frame_open: a lease on one world's live state (out->size set), on that...
- kiln_gate.h `KilnGateApi.frame_component` @112 `0.2.33`
- kiln_gate.h `KilnGateApi.frame_close` @120 `0.2.33`
- kiln_gate.h `KilnGateApi.raw_read` @128 `0.2.33` — n bytes of game memory by text ref (raw[...] form, or "sym:..."/"addr:..." alone) or, with ref empty, by...
- kiln_gate.h `KilnGateApi.event_write` @136 `0.2.33` — per-cast writes from inside an event's dispatch ---- event_context: what the event handler received (the...
- kiln_gate.h `KilnGateApi.journal_json` @144 `0.2.33` — journal_json: one field's journal (base, last, writers, holds, the game's coalesced changes); for a...
- kiln_gate.h `KilnGateApi.report_json` @152 `0.2.33`
- kiln_gate.h `KilnGateApi.subscribe` @160 `0.2.33` — results as notices (mask: bit (1u \<\< outcome); KILN_GATE_NOTICE_ALL_OWNERS), on the world's thread in Pre....
- kiln_gate.h `KilnGateApi.unsubscribe` @168 `0.2.33`
- kiln_gate.h `KilnGateApi.request` @176 `0.2.33` — a client's write request for a server-owned field (write() on a client does this itself): sent to the...
- kiln_gate.h `KilnGateApi.declare_generation` @184 `0.2.33` — declare_generation: plugins and native mods say which generation they are (KILN_GATE_GEN_*); others are...
- kiln_gate.h `KilnGateApi.bind_foreign` @192 `0.2.33`
- kiln_gate.h `KilnGateApi.hold_status` @200 `1.0.0` — since 1.0: KILN_OK while the Gate holds this hold of the owner's (from hold() on, also while its key is...
- kiln_gate.h `KilnGateApi.declare_in_place` @208 `1.0.0` — since 1.0: the owner says, once, that its own code writes this field inside the game's own step (a hook of...

## services/kiln_gate_actions.h — service `kiln.gate.actions`
### KilnGateActionsApi — 40 bytes
- kiln_gate_actions.h `KilnGateActionsApi.catalog_json` @8 `0.2.33` — every action of every registered binder, as JSON: [{"action": "creatureState.damage", "ref"...
- kiln_gate_actions.h `KilnGateActionsApi.find` @16 `0.2.33` — one action by name ("creatureState.damage") or, with name empty, by its field handle (out->size set).
- kiln_gate_actions.h `KilnGateActionsApi.receipt_json` @24 `0.2.33` — one call's receipt as JSON, kept independently of result reads for up to 10 minutes (latest 16,384).
- kiln_gate_actions.h `KilnGateActionsApi.records_json` @32 `0.2.33` — the action records: {"actions": [{"action", "who", "calls", "noted", "refused", "pending", "lastStep"...

## services/kiln_gate_functions.h — service `kiln.gate.functions`
### KilnGateFunctionsApi — 248 bytes
- kiln_gate_functions.h `KilnGateFunctionsApi.find` @8 `0.2.55` — Lookup and enumeration (any thread).
- kiln_gate_functions.h `KilnGateFunctionsApi.find_by_symbol` @16 `0.2.55`
- kiln_gate_functions.h `KilnGateFunctionsApi.info` @24 `0.2.55`
- kiln_gate_functions.h `KilnGateFunctionsApi.count` @32 `0.2.55`
- kiln_gate_functions.h `KilnGateFunctionsApi.at` @40 `0.2.55`
- kiln_gate_functions.h `KilnGateFunctionsApi.tap_info` @48 `0.2.55`
- kiln_gate_functions.h `KilnGateFunctionsApi.subscribe` @56 `0.2.55` — Owner-scoped entry and tap subscriptions.
- kiln_gate_functions.h `KilnGateFunctionsApi.subscribe_tap` @64 `0.2.55`
- kiln_gate_functions.h `KilnGateFunctionsApi.unsubscribe` @72 `0.2.55`
- kiln_gate_functions.h `KilnGateFunctionsApi.revoke_owner` @80 `0.2.55`
- kiln_gate_functions.h `KilnGateFunctionsApi.call` @88 `0.2.55` — Invocation through the registry (runs through the active fake or real target).
- kiln_gate_functions.h `KilnGateFunctionsApi.call_original` @96 `0.2.55`
- kiln_gate_functions.h `KilnGateFunctionsApi.set_fake` @104 `0.2.55` — Offline / host testing seams.
- kiln_gate_functions.h `KilnGateFunctionsApi.clear_fake` @112 `0.2.55`
- kiln_gate_functions.h `KilnGateFunctionsApi.invoke_hook_for_test` @120 `0.2.55`
- kiln_gate_functions.h `KilnGateFunctionsApi.trigger_tap_for_test` @128 `0.2.55`
- kiln_gate_functions.h `KilnGateFunctionsApi.resolve_address` @136 `0.2.55` — Diagnostics and reporting (any thread).
- kiln_gate_functions.h `KilnGateFunctionsApi.report_json` @144 `0.2.55`
- kiln_gate_functions.h `KilnGateFunctionsApi.call_ex` @152 `0.2.55` — Extended invocation (v1 tail append; check header.size >= offsetof(call_ex) + sizeof(call_ex)): - flags ==...
- kiln_gate_functions.h `KilnGateFunctionsApi.state` @160 `0.2.55` — Runtime state (v1 tail append; check header.size >= offsetof(state) + sizeof(state), resp. tap_state): -...
- kiln_gate_functions.h `KilnGateFunctionsApi.tap_state` @168 `0.2.55`
- kiln_gate_functions.h `KilnGateFunctionsApi.address` @176 `0.2.55` — Fast address and direct-call preparation (v1 tail append; check header.size >= offsetof(member) +...
- kiln_gate_functions.h `KilnGateFunctionsApi.tap_address` @184 `0.2.55`
- kiln_gate_functions.h `KilnGateFunctionsApi.prepare_call` @192 `0.2.55`
- kiln_gate_functions.h `KilnGateFunctionsApi.note_call_fault` @200 `0.2.55`
- kiln_gate_functions.h `KilnGateFunctionsApi.wrap` @208 `1.0.0` — A chained wrapper on a cataloged function (v1 tail append; check header.size >= offsetof(wrap) +...
- kiln_gate_functions.h `KilnGateFunctionsApi.wrap_call` @216 `1.0.0` — Named calls (v1 tail append; check header.size >= offsetof(wrap_call) + sizeof(wrap_call), and the same...
- kiln_gate_functions.h `KilnGateFunctionsApi.find_call` @224 `1.0.0`
- kiln_gate_functions.h `KilnGateFunctionsApi.call_at` @232 `1.0.0`
- kiln_gate_functions.h `KilnGateFunctionsApi.call_link` @240 `1.0.0`

## services/kiln_gather.h — service `kiln.gather`
### KilnGatherApi — 32 bytes
- kiln_gather.h `KilnGatherApi.listen` @8 `1.0.0` — fn and out required.
- kiln_gather.h `KilnGatherApi.unlisten` @16 `1.0.0` — NOT_FOUND for a removed or unknown handle
- kiln_gather.h `KilnGatherApi.status` @24 `1.0.0`

## services/kiln_gemcraft.h — service `kiln.gemcraft`
### KilnGemcraftApi — 120 bytes
- kiln_gemcraft.h `KilnGemcraftApi.status` @8 `0.2.5`
- kiln_gemcraft.h `KilnGemcraftApi.submit` @16 `0.2.5` — Queues a code action.
- kiln_gemcraft.h `KilnGemcraftApi.cancel` @24 `0.2.5` — Drops a code action's callback (the action may still run).
- kiln_gemcraft.h `KilnGemcraftApi.hold` @32 `0.2.5` — Holds players' new forge actions for the next 'steps' steps (1..250; 0 stops at once: what is held runs).
- kiln_gemcraft.h `KilnGemcraftApi.held` @40 `0.2.5` — The actions held since the last call (each once). *out_count = how many were written...
- kiln_gemcraft.h `KilnGemcraftApi.decide` @48 `0.2.5` — The answer for a held action (player, version): cancel 1 = refuse it, 0 = let it run.
- kiln_gemcraft.h `KilnGemcraftApi.watch` @56 `0.2.5` — 1: players' actions that ran are reported by crafted() (code actions always are).
- kiln_gemcraft.h `KilnGemcraftApi.crafted` @64 `0.2.5` — The actions that ran since the last call, players' (while watched) and code's (DONE only), and every...
- kiln_gemcraft.h `KilnGemcraftApi.extras` @72 `0.2.7` — appended in 0.2.0-dev.29.15 (header.size covers them) ---- Which appended parts run here...
- kiln_gemcraft.h `KilnGemcraftApi.offer` @80 `0.2.7` — Offers gems to players (any number of players and holders in one call): each gets a new token and its expiry.
- kiln_gemcraft.h `KilnGemcraftApi.withdraw` @88 `0.2.7` — Withdraws the owner's offers (owner 0: every owner's) to 'player' (0: every player) in 'holder' (0: every...
- kiln_gemcraft.h `KilnGemcraftApi.sources` @96 `0.2.7` — The live offers to 'player' (every owner's), in offer order.
- kiln_gemcraft.h `KilnGemcraftApi.payers` @104 `0.2.7` — Who would pay for 'player' with pay_from / pay_holder now, in order (what a request resolves in the step...
- kiln_gemcraft.h `KilnGemcraftApi.forge_material` @112 `0.2.7` — The forge's own upgrade material (ShroudForge.upgradeMaterial), what payers other than the player pay in.

## services/kiln_grapple.h — service `kiln.gameplay.grapple`
### KilnGameplayGrappleApi — 32 bytes
- kiln_grapple.h `KilnGameplayGrappleApi.set_decider` @8 `0.2.61` — Adds 'fn' (owner-scoped; asked after every decider set before it).
- kiln_grapple.h `KilnGameplayGrappleApi.clear` @16 `0.2.61` — Removes a decider.
- kiln_grapple.h `KilnGameplayGrappleApi.status` @24 `0.2.61` — A copy of the state and counters.

## services/kiln_hit_shapes_internal.h — service `kiln.internal.hit_shapes`
### KilnHitShapesInternalApi — 32 bytes
- kiln_hit_shapes_internal.h `KilnHitShapesInternalApi.lookup_part` @8 `0.2.80` — Any thread.
- kiln_hit_shapes_internal.h `KilnHitShapesInternalApi.any_active` @16 `0.2.80` — Any thread.
- kiln_hit_shapes_internal.h `KilnHitShapesInternalApi.can_run` @24 `0.2.80` — Any thread, after on_ready.

## services/kiln_hooks.h — service `kiln.hooks`
### KilnHooksApi — 392 bytes
- kiln_hooks.h `KilnHooksApi.image_base` @8
- kiln_hooks.h `KilnHooksApi.image_size` @16
- kiln_hooks.h `KilnHooksApi.symbol` @24
- kiln_hooks.h `KilnHooksApi.constant` @32
- kiln_hooks.h `KilnHooksApi.scan` @40 — Scans the image's .text with sigdb pattern syntax (holes act as wildcards).
- kiln_hooks.h `KilnHooksApi.scan_hole` @48 — Reads a named hole from a pattern matched at 'match' (rel32 holes give the absolute target).
- kiln_hooks.h `KilnHooksApi.load_symbols` @56 — mod-shipped symbol fragments ---- Loads a JSON sigdb file (same format as sigdb/server.json) as fragment...
- kiln_hooks.h `KilnHooksApi.unload_symbols` @64
- kiln_hooks.h `KilnHooksApi.read` @72 — memory (SEH-guarded; through kiln.gate's raw tier since 0.2.0-dev.32, see the top of this file) ---- read...
- kiln_hooks.h `KilnHooksApi.write` @80
- kiln_hooks.h `KilnHooksApi.patch` @88 — Overwrites n bytes at addr, remembering the originals; restored on unpatch, revoke or revoke_owner.
- kiln_hooks.h `KilnHooksApi.unpatch` @96 — KILN_ERR_INTERNAL: the bytes could not go back (the memory is gone or guarded).
- kiln_hooks.h `KilnHooksApi.detour` @104 — detour: install (or join) an inline detour on 'target'; higher priority runs first. mid: a mid-function...
- kiln_hooks.h `KilnHooksApi.mid` @112
- kiln_hooks.h `KilnHooksApi.call_original` @120
- kiln_hooks.h `KilnHooksApi.revoke` @128
- kiln_hooks.h `KilnHooksApi.revoke_owner` @136
- kiln_hooks.h `KilnHooksApi.stats` @144
- kiln_hooks.h `KilnHooksApi.raw_detour` @152 `0.2.0` — ======== v2 (KILN_HOOKS_VERSION 2): check header.size covers these before calling ======== The registry...
- kiln_hooks.h `KilnHooksApi.caller` @160 `0.2.0`
- kiln_hooks.h `KilnHooksApi.detour2` @168 `0.2.0`
- kiln_hooks.h `KilnHooksApi.call_original2` @176 `0.2.0`
- kiln_hooks.h `KilnHooksApi.mid2` @184 `0.2.0`
- kiln_hooks.h `KilnHooksApi.map_json` @192 `0.2.0`
- kiln_hooks.h `KilnHooksApi.detour_typed` @200 `0.2.3` — ======== typed links (since 0.2.0-dev.28): check header.size covers these before calling ========...
- kiln_hooks.h `KilnHooksApi.call_original_frame` @208 `0.2.3`
- kiln_hooks.h `KilnHooksApi.call_with_frame` @216 `0.2.3`
- kiln_hooks.h `KilnHooksApi.fingerprint` @224 `0.2.3`
- kiln_hooks.h `KilnHooksApi.typed_refusal` @232 `0.2.3`
- kiln_hooks.h `KilnHooksApi.subscribe_owner_retiring` @240 `0.2.3` — ======== owner cleanup (since 0.2.0-dev.28): check header.size covers these before calling ======== A...
- kiln_hooks.h `KilnHooksApi.unsubscribe_owner_retiring` @248 `0.2.3`
- kiln_hooks.h `KilnHooksApi.mid2_checked` @256 `0.2.4` — ======== checked mid installation (since 0.2.0-dev.29, package 07): check header.size covers it ========...
- kiln_hooks.h `KilnHooksApi.validate_typed` @264 `0.2.4` — ======== typed safety extension (since 0.2.0-dev.29): check header.size covers each member before reading...
- kiln_hooks.h `KilnHooksApi.sig_status` @272 `0.2.4`
- kiln_hooks.h `KilnHooksApi.typed_install_ready` @280 `0.2.4`
- kiln_hooks.h `KilnHooksApi.detour_typed_checked` @288 `0.2.4` — ======== checked typed installation (since 0.2.0-dev.29): check header.size covers it before calling...
- kiln_hooks.h `KilnHooksApi.read_original` @296 `0.2.11` — ======== original code (since 0.2.0-dev.29.19): check header.size covers each member before reading it...
- kiln_hooks.h `KilnHooksApi.code_state` @304 `0.2.11`
- kiln_hooks.h `KilnHooksApi.open_module` @312 `0.2.11` — ======== hooks inside other modules (since 0.2.0-dev.29.19): check header.size covers each member ========...
- kiln_hooks.h `KilnHooksApi.module_scan` @320 `0.2.11`
- kiln_hooks.h `KilnHooksApi.write_owned` @328 `0.2.33` — ======== the Native tier through the Gate (since 0.2.0-dev.32): check header.size covers each member...
- kiln_hooks.h `KilnHooksApi.read_owned` @336 `0.2.33`
- kiln_hooks.h `KilnHooksApi.note_owned` @344 `0.2.33` — note_owned (since 0.2.0-dev.32 round 3, lane G5b): n bytes the caller ALREADY wrote at addr for 'owner'...
- kiln_hooks.h `KilnHooksApi.raw_detour_ex` @352 `1.0.0` — ======== a hook that brings its own first instructions (since 1.0): check header.size covers it ========...
- kiln_hooks.h `KilnHooksApi.patch_group` @360 `1.0.0` — ======== several code patches switched together (since 1.0): check header.size covers each member ========...
- kiln_hooks.h `KilnHooksApi.group_set` @368 `1.0.0`
- kiln_hooks.h `KilnHooksApi.group_state` @376 `1.0.0`
- kiln_hooks.h `KilnHooksApi.last_refusal` @384 `1.0.0` — last_refusal (since 1.0): why the last raw_detour_ex, patch_group or group_set on this thread was refused...

## services/kiln_item_costs.h — service `kiln.item_costs`
### KilnItemCostsApi — 56 bytes
- kiln_item_costs.h `KilnItemCostsApi.submit` @8 `0.2.33` — Queues one cost; *ticket = its ticket (never 0).
- kiln_item_costs.h `KilnItemCostsApi.peek` @16 `0.2.33` — The receipt now (QUEUED until it ran).
- kiln_item_costs.h `KilnItemCostsApi.acknowledge` @24 `0.2.33` — The owner has the receipt: it is let go (its request id stays closed).
- kiln_item_costs.h `KilnItemCostsApi.status` @32 `0.2.33` — What can be submitted now, and the counters.
- kiln_item_costs.h `KilnItemCostsApi.export_settled` @40 `0.2.54` — durable receipts: appended since 0.2.0-dev.32.35 (version stays 1).
- kiln_item_costs.h `KilnItemCostsApi.import_settled` @48 `0.2.54` — A world's saved list comes back: it replaces every entry this owner restored before (count 0: none is kept).

## services/kiln_items.h — service `kiln.items`
### KilnItemsApi — 576 bytes
- kiln_items.h `KilnItemsApi.give` @8 — Queues a give / take. *out_ticket (optional) = the request's ticket (never 0).
- kiln_items.h `KilnItemsApi.take` @16
- kiln_items.h `KilnItemsApi.cancel` @24 — Drops a request's callback (the transaction may still run if it already started).
- kiln_items.h `KilnItemsApi.cancel_owner` @32 — Drops the callbacks of every request of 'owner' and ends its fuel_keep entries and its transfer rules...
- kiln_items.h `KilnItemsApi.read` @40 — The inventory of 'entity': *info (optional) and up to 'capacity' slots (every slot of every linked 8-slot...
- kiln_items.h `KilnItemsApi.find_inventories` @48 — Entities with an initialized InventorySetup matching 'flags' (KILN_ITEMS_FIND_*; 0 = all), in no...
- kiln_items.h `KilnItemsApi.item_count` @56 — Catalog (the server world's item registry; empty until it has loaded, a few steps after the world starts).
- kiln_items.h `KilnItemsApi.item_at` @64 — index \< item_count(), sorted by name
- kiln_items.h `KilnItemsApi.item_info` @72
- kiln_items.h `KilnItemsApi.find_item` @80 — debug name: exact, else case-insensitive
- kiln_items.h `KilnItemsApi.item_id_of_guid` @88 — FNV-1a-32, as the game
- kiln_items.h `KilnItemsApi.status` @96
- kiln_items.h `KilnItemsApi.fuel` @104 `0.2.0` — Queues a Fuel write; it runs in the next sim step inside the program, 'done' (optional) in the Pre after.
- kiln_items.h `KilnItemsApi.fuel_read` @112 `0.2.0` — An entity's water: *current and *max in units (optional).
- kiln_items.h `KilnItemsApi.fuel_keep` @120 `0.2.0` — A refill policy: every sim step, inside the program after the game's fill and pour, the containers of...
- kiln_items.h `KilnItemsApi.fuel_keep_end` @128 `0.2.0` — KILN_ERR_NOT_FOUND: no such keep
- kiln_items.h `KilnItemsApi.move` @136 `0.2.0` — Queues a move (see "moves"). *out_ticket (optional) = its ticket.
- kiln_items.h `KilnItemsApi.container_name` @144 `0.2.0` — The custom name a player gave an object with the Rename button (a chest, a station...), as UTF-8...
- kiln_items.h `KilnItemsApi.transfer_rule` @152 `0.2.0` — Transfer rules, handlers and reports (see "transfer events and rules").
- kiln_items.h `KilnItemsApi.transfer_listen` @160 `0.2.0`
- kiln_items.h `KilnItemsApi.transfer_report` @168 `0.2.0`
- kiln_items.h `KilnItemsApi.transfer_end` @176 `0.2.0` — Ends a rule, handler or report listener; the hooks stay installed (they are never removed, so another...
- kiln_items.h `KilnItemsApi.status2` @184 `0.2.0`
- kiln_items.h `KilnItemsApi.peek_result` @192 `0.2.0` — Appended v3: copies a committed give/take result before its callback is delivered, or while its callback...
- kiln_items.h `KilnItemsApi.read_instances` @200 `0.2.1` — Reads 'count' item entities: items[i].entity in, every other field out (zeroed first).
- kiln_items.h `KilnItemsApi.read_holder` @208 `0.2.1` — Every item entity in 'holder''s inventories (Virtual links expanded), as read_instances reads it, in...
- kiln_items.h `KilnItemsApi.instances_status` @216 `0.2.1` — The stamps' state.
- kiln_items.h `KilnItemsApi.equip` @224 `0.2.2` — Queues an equip or unequip (see "equipment"). *out_ticket (optional) = its ticket.
- kiln_items.h `KilnItemsApi.equip_status` @232 `0.2.2` — any thread
- kiln_items.h `KilnItemsApi.set_capture` @240 `0.2.4` — Captures a snapshot of 'player''s inventory for 'owner' (see "equipment sets"); out->size in.
- kiln_items.h `KilnItemsApi.set_release_snapshot` @248 `0.2.4` — Releases a snapshot 'owner' captured.
- kiln_items.h `KilnItemsApi.set_status` @256 `0.2.4` — The state of equipment sets.
- kiln_items.h `KilnItemsApi.set_plan` @264 `0.2.4` — Plans 'count' entries (KilnSetOpV1, kiln_decisions.h; omitted slots stay as they are) against the snapshot...
- kiln_items.h `KilnItemsApi.equip_set` @272 `0.2.4` — Queues a set (see "Applying"). *ticket (optional) = its ticket, from the service's one ticket counter.
- kiln_items.h `KilnItemsApi.set_cancel` @280 `0.2.4` — Ends a queued set (not started) Dropped at the next Pre; its callback is kept and runs once.
- kiln_items.h `KilnItemsApi.socket_roll` @288 `0.2.5` — Sets 'owner''s socket rolls (see "gem sockets"); NULL or every chance 0 ends them.
- kiln_items.h `KilnItemsApi.gear_write` @296 `0.2.12` — Queues a gear write (see "gear"). *out_ticket (optional) = its ticket.
- kiln_items.h `KilnItemsApi.gear_read` @304 `0.2.12` — An item entity's gear now, through GetComponent (no write): *out zeroed, then filled. stamp 0 = any...
- kiln_items.h `KilnItemsApi.gear_status` @312 `0.2.12` — any thread
- kiln_items.h `KilnItemsApi.rarity_rolls` @320 `0.2.12` — Replaces 'owner''s rules (see "rarity rolls"): 'count' entries of 'roll_size' bytes...
- kiln_items.h `KilnItemsApi.roll_status` @328 `0.2.12` — any thread
- kiln_items.h `KilnItemsApi.gear_upgrade` @336 `0.2.12` — Queues an upgrade. *out_ticket (optional) = its ticket.
- kiln_items.h `KilnItemsApi.gear_scale` @344 `0.2.12` — Sets an item entity's power and/or armour scale (s->flags names which; 1 = the item's own value, which...
- kiln_items.h `KilnItemsApi.gear_scale_read` @352 `0.2.12` — An item entity's scales: *out zeroed, then filled (size, entity, stamp, flags = the scales other than 1...
- kiln_items.h `KilnItemsApi.scale_status` @360 `0.2.12` — any thread
- kiln_items.h `KilnItemsApi.container_rename` @368 `0.2.13` — Checks the request now and queues the rename for the next Pre, where it runs through the game's own rename.
- kiln_items.h `KilnItemsApi.rename_status` @376 `0.2.13` — any thread
- kiln_items.h `KilnItemsApi.give_equip` @384 `0.2.15` — Since 0.2.0-dev.30.6; appended at 384, table end 392.
- kiln_items.h `KilnItemsApi.gear_scale_by` @392 `0.2.33` — since 0.2.0-dev.32 (check header.size): gear_scale with the caller's owner (the Gate, lane G8): the scales...
- kiln_items.h `KilnItemsApi.read_marked` @400 `0.2.40` — since 0.2.0-dev.32.12 (check header.size: a table without it ends at 400): read() with the move mark of...
- kiln_items.h `KilnItemsApi.perk_slots_read` @408 `0.2.57` — Since 0.2.0-dev.32.38, still v9.
- kiln_items.h `KilnItemsApi.perk_slots_write` @416 `0.2.57`
- kiln_items.h `KilnItemsApi.item_configs_read` @424 `0.2.63` — Appended to v9 after perk_slots_write (offsets 424 and 432; check header.size >= 440).
- kiln_items.h `KilnItemsApi.item_configs_write` @432 `0.2.63`
- kiln_items.h `KilnItemsApi.loot_status` @440 `1.0.0` — Appended to v9 (1.0): the loot of the server world (check header.size >= offsetof(loot_knowledge_take) + 8).
- kiln_items.h `KilnItemsApi.loot_filter_add` @448 `1.0.0`
- kiln_items.h `KilnItemsApi.loot_filter_end` @456 `1.0.0`
- kiln_items.h `KilnItemsApi.loot_player_set` @464 `1.0.0`
- kiln_items.h `KilnItemsApi.loot_left` @472 `1.0.0`
- kiln_items.h `KilnItemsApi.loot_judge_container` @480 `1.0.0`
- kiln_items.h `KilnItemsApi.loot_knowledge_ask` @488 `1.0.0`
- kiln_items.h `KilnItemsApi.loot_knowledge_take` @496 `1.0.0`
- kiln_items.h `KilnItemsApi.salvage_status` @504 `1.0.0` — Since 1.0, after the loot members: salvage (check header.size first).
- kiln_items.h `KilnItemsApi.salvage` @512 `1.0.0` — Queues the salvage of the gear in 'slot' (inventory entity in the low 32 bits, index 0-7 from bit 32) of...
- kiln_items.h `KilnItemsApi.salvage_take` @520 `1.0.0` — The answer of one request (state KILN_SALVAGE_PENDING while it waits); taking a final state forgets the...
- kiln_items.h `KilnItemsApi.transfer_kept_amount` @528 `1.0.0` — Since 1.0.
- kiln_items.h `KilnItemsApi.deposit_targets` @536 `1.0.0` — Tick thread, server world.
- kiln_items.h `KilnItemsApi.deposit_area` @544 `1.0.0`
- kiln_items.h `KilnItemsApi.deposit_take` @552 `1.0.0` — A short buffer leaves the answer in place.
- kiln_items.h `KilnItemsApi.station_listen` @560 `1.0.0` — Since 1.0.
- kiln_items.h `KilnItemsApi.station_listening` @568 `1.0.0`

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
