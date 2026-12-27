# Game data at run time: templates, arsenals, sequences, buffs, perks, skills, clones (evidence for kiln.gamedata)

Perk and buff clones (section 5, "Perks and buffs") were done on svn 1287369 (server 26430253, client 26430625).

Build: dedicated server svn 1285601 (`enshrouded_server.exe` sha256 `c5c9fe50…`, image base 0x140000000, RVAs below),
client Steam 26404966 (`enshrouded.exe` sha256 `ce6fdba6…`; RVAs in brackets). Sources: the game's own reflection
(TypeByHash at run time; offline `tools/kfc` over the client exe), decoded resources (`tools/kfc decode`), capstone and
Ghidra 12.1.2 over read-only copies, the research in
`docs/re/abilities.md` and `docs/re/creatures.md`, and the lab `gamedata` (port 26100, a copied world, no
player; `mods/tests/gamedata-test`). Nothing from kfc-parser. Tags: **[refl]** reflection, **[data]** decoded
resources, **[dis]** disassembly / decompile, **[rt]** lab runtime (kiln.log quoted), **[hyp]** hypothesis.

## Short answers
- **Every number is reachable without an entity.** The ability and creature data are resident resources: a
  TemplateResource, an ActorSequenceResource, the one EnemyArsenalRegistryResource, BuffTypeCollectionResource,
  SkillTreeResource, the Perk resources. kiln.assets' `resource_list` / `resource_data` (or the resource service's
  slots) give their live bytes; the game's reflection walks them (struct bases, BlobArrays, BlobVariants, optionals).
  **[rt]** "gamedata ready (server world, through kiln.assets) in 17 ms: 12269 templates, 201 arsenals, 2162
  sub-sequences, 274 buffs, 365 perks, 243 skill nodes, 4213 items".
- **Template data is the resource blob itself .** `GetTemplateComponent(world, Enemy01BehaviorState,
  entity)` of a spawned Vukah returns the address of that component inside the Vukah's TemplateResource blob, so a
  write there is what the AI reads. **[rt]** "GetTemplateComponent(Enemy01BehaviorState) = 0x61E633B8 = the template
  data Kiln changed (0x61E633B8); the AI reads viewRange 30". The research's Ghidra pass agrees: TemplateInfo span
  entries are `{u16 typeIndex, void* data}` with `data = variant + 4 + offset` (pointers into the blob, no copy)
  **[dis]**.
- **Read-only private memory**, the same allocation as items: "template data at 000000005FD6D210: protect 0x2,
  MEM_PRIVATE, allocation 000000005CE50000" **[rt]**; kiln.content's writer handles it ("22 to read-only resource pages
  (18 VirtualProtect pairs)").
- **Dynamic components take their template value at spawn.** A Fireball projectile spawned after `LifeTime.lifeTime`
  was set to 8 s had its own (dynamic) LifeTime of 8 s **[rt]**; a clone spawned with `Level.dataStorage[0]` 20 and
  `ScaleComponent.uniformScale` 1.4 had those in its own components **[rt]**.
- **Sequence events must stay sorted** (the walker stops at the first event at or after the window's end) **[dis]**.
- **New templates can be registered at run time** with the game's own per-template call **[dis] [rt]**.

## 1. Reading the data
### Resources
- kiln.assets v1 `resource_data(key, &ptr, &len)` (zero-copy; the game's resident copy unless a mod overrides it) and
  `resource_list(type)`; without it, the resource service `S = *(g38_items::ItemRegistry + 8)`: the ItemRegistry
  constructor stores S at `+8` (`mov [rax+8], rsi` at 0x925747) and calls the Find wrapper 0x829cd0 (`mov rax,
  [rdx+0x7d8]; call rax`) with it **[dis]**. Slots `+0x7d0` by type, `+0x7d8` key → handle, `+0x7e8` handle → data
  (feature `assets.resources`, docs/re/resources.md). Kiln checks `*(S + svc.by_key) == assets/ResourceByKey`.
- Type hashes = FNV-1a-32 of the qualified name: TemplateResource 0x39768775, actor::ActorSequenceResource 0x9fd4a561,
  enemy::EnemyArsenalRegistryResource 0xf67d6fc3 (the `Dev…` variant 0x74b3e434 has the same GUID; the game uses the
  plain one), BuffTypeCollectionResource 0x1be67cef, SkillTreeResource 0xe4b6994f, Perk 0x6084515a, ImpactProgram
  0xd4922d88 **[refl] [data]**.

### Reflection (record layout: docs/re/content.md §2)
- A struct record's `+0x38` is its **base** (`keen::impact::FloatImpactConfig` → `ImpactConfig`,
  `actor::ActorSubSequenceResource` → `SequenceResource`, `ecs::Faction` → `ecs::Component`); its field list holds only
  its own fields, so the walker prepends the base chain **[refl]** (kiln.content's flattener did not need it: ItemInfo
  has no base).
- Blob kinds, offsets relative to the field: BlobArray `{i32 rel, u32 count}` (0x18), BlobString (0x19), BlobOptional
  `{i32 rel}` (0x1A), BlobVariant `{u32 type hash, i32 rel from +4, u32 size}` (0x1B), ObjectReference (0x1C, 16 B),
  Guid (0x1D) **[refl] [data]**. A template is `{name BlobString, family, …, components BlobArray<BlobVariant<ecs::Component>>}`.
- One-field structs (`HashKey32 {value}`, `ProgramId`) are shown as their scalar; `keen::Time` (8 B, ns) in seconds.

## 2. Config values, aliases, tooltips
- `impact::Configurations {simple, scaled}` = two `BlobArray<BlobVariant<impact::ImpactConfig>>`. Every config derives
  from `ImpactConfig` (76 B: `locaTag` 16 B, `isSigned`, `valueFormat`, `id`, `configId` +0x24, `type` +0x28,
  `configGuid`, `objectId`) and adds `value` (+0x4c; scaled ones `scaleFactor`, `function`, `source`, `value` +0x68)
  **[refl]**.
- Aliases: config-bound `ImpactVariable`s (24 B: `name`, `configId` +4, `type`, `size`, `offsetInBytes`, `dbgName`
  BlobString +0x10) of the 571 programs, `dbgName` up to `::` ("PushBackStrength::value"), generic `impact_nodes.*`
  names skipped, plus the C++-read costs. **[rt]** "config vocabulary: 289 config ids with names (459 aliases) from 571
  impact programs and 6 C++-read ids".
- Tooltips: `ImpactUiValue` (40 B: `locaId`, `valueFormat`, `value` s32, `scaleData`, `isSigned`, `isScaled`) pairs
  with the config whose `locaTag` hashes (FNV-1a over the 16 bytes) to `locaId`, value scaled by
  `ImpcatValueNumberFormat` (Normal 0, Percentage 1, Duration 2, DurationMilliseconds 3, Float 4, Numberless 5): Fireball
  I ManaCost 53 → 53, `0x579b2657` 2.5 (Duration) → 2500, `0x63d242a0` 2.6 (Float) → 260 **[data]**. **[rt]** "the
  tooltip value followed (uiValues[0].value 30, original 53); the duration one stayed 2500".
- Program references: `BuffType.impact` etc. are `ImpactProgramReference` = `ObjectReference<keen::ImpactDefinition>`;
  the GUID is the ImpactProgram resource's (`programGuid`), so Kiln checks it against ImpactProgram resources **[refl]
  [rt]** ("a buff's program reference (buff_cdbe9c80 impact 91715e7c-…) takes a loaded ImpactProgram GUID").
  New programs' config ids are FNV-1a-32 of their config name (tools/impact, docs/kiln/modding/impact.md).
- Adding a config: `PushBackStrength` (`0xe5254945`, a `PushBackForceConfig`, enum None/Small/Normal/Big/VeryBig/
  VerySmall/PullSmall/PullNormal) is not in `Explosion_Player_Spell_Fireball_1`'s configs; its program 80a2448f reads
  the variable from `data` (default byte at +704 = 1, Small) **[data]**. An exemplar (the first entry of that id in
  items, perks, buffs, skills, sequence events, templates; "config exemplars: 285 config ids found in the game data (56
  ms)" **[rt]**) gives the variant type and bytes; Kiln re-points the `simple` header at a copy with the new element
  (loca tag cleared). **[rt]** "PushBackStrength Big (added: the template had no such config)"; unload: "(absent)".
- impact_initialize (0x197250) copies configs into each new instance by configId **[dis]** (docs/re/abilities.md §1),
  so a config change applies to the next instance. The instance-side read-back (variable values of a running program)
  needs a hook on the binding (0x98c7f0) and stays a client check.

## 3. Sequences
- `ActorSequenceResource {resourceId Guid, subSequences BlobArray<ActorSubSequenceResource 72 B>}`; a sub-sequence is
  `SequenceResource {events SequenceEvents = BlobArray<BlobVariant<SequenceEvent>>, length Time, loop, name BlobString}`
  + `triggerRequirements`, `sourceSubSequenceId`, `majorDirection`, `mask` **[refl]**. Every event type starts with
  `time` and `duration` (`ActionSequenceEvent`).
- **Sorted events [dis].** The window walker 0x34620 (called through 0x34520 by actor_spawn_entity, actor_pay_usage_cost,
  …) loops over the events (stride 12) and at `0x3474c: cmp rcx, rdi; jge 0x34801` returns at the first event whose
  time is ≥ the window's end. An event moved before earlier ones would never be inside a window when it is reached.
  Kiln keeps the list sorted: after time changes the sub-sequence's `events` header points at a stable-sorted copy of
  the 12-byte variant headers (offsets rebased to the same event data). **[rt]** "SpawnEntityEvent at 0.45 s (original
  0.65), PayUsageCost at 0.45; the 25 events stay sorted by time (the spawn is event 11 now)"; unload: back to 0.65.
- The registry (`ActionSequenceRegistry`, id map `+0x90` u32 FNV(GUID) → `ActorSequenceResource*`, Find 0x9327d0
  [0xe8b5a0]) holds pointers to the resources, so in-place edits reach it **[dis]** (research report, below).

## 4. Arsenals, buffs, perks, skills
- `EnemyArsenalRegistryResource {arsenals BlobArray<EnemyArsenalResource 32 B {guid, attacks, behaviors}>}`; attacks
  `AttackDesscriptionResource` (`description.{actionSequence, selectionChance, minRange, maxRange, threat, cooldownGroupID,
  …}`, constraint/command variant lists), rules `BehaviorDesscriptionResource` **[refl] [data]**. **[rt]** "arsenal of
  Enemy_Vukah_Melee attacks[0].description.maxRange 3.5 (original 2.5)".
- BuffTypeCollection `{buffMap BuffTypeMap 24 B, buffs BlobArray<BuffType 184 B>}`, `buffTypeId` u32 id;
  SkillTree `{nodes BlobArray<SkillTreeNode 140 B>, links}`, node `id` u32, `activeSkillUnlock` ItemId (the
  `Ability_DoubleJump` node is `0xffd5f940`: costs 2) **[refl] [data]**. **[rt]** "code: buff_cdbe9c80 defaultLifeTime
  10s (original 5s)", "skill node … costs 1 (original 2)", "Perk_Damage_Ice damageModifier.distribution.magicalIceDamage
  0.2 (x2)".

## 5. Clones
Static RE (Ghidra + capstone), confirmed in the lab for
templates.

### Templates **[dis] [rt]**
- The per-world template-info init `0x667c10` [0x9cbb80] lists every TemplateResource through ResourcesByType
  (`0x82a9a0`), resolves each (ByKey 0x829cd0, Data 0x829810) and calls **`RegisterTemplateInfo` 0x6671d0** [0x9cb140]
  `TemplateInfo* (holder = world + world.storage, const TemplateResource* data, const Guid*, bool force)` at 0x667dbd,
  then logs "[ecs%c] Initialized %,u template infos". It runs once per world, in the world's first frame (0x671910: `if (*R ==
  1 && init(R)) *R = 2`), after the frame's registry loader step and before SimStep, so before Kiln's first Pre and a dedicated
  server's `OnLoad`; not at app start. The table keeps pointers into the data it was given then (content.md "Two loader shapes").
- RegisterTemplateInfo: map `storage+0x745810` (HashMap GUID → TemplateInfo*, made for 13,000 without an allocator: it cannot grow), TemplateInfo array
  inline at `storage+0x280` `{data, count +8, cap +0x10 = 13000, grow callback +0x18}` (growing it would move the array:
  every TemplateInfo* would dangle), span arena `storage+0x2155e8` (`SmallDynamicArray<ComponentSpanEntry, 340000>`,
  `0x53020` entries * 16 B inline at `+0x28`, `alloc +0x20 = 0`). `force` 0 returns an existing GUID's info unchanged.
  TemplateInfo (0xA8 B, `gamedata/tinfo.size` since 0.2.0-dev.33.28): GUID, interned name, family, component bitset, two spans (`+0x78`, `+0x88`) of
  `{typeIndex, data pointer into the blob}`, own index `+0x98`.
- **Template room (since 0.2.0-dev.33.29)** **[dis]**, signatures checked on all 13 recorded builds (sigdb feature
  `gamedata.template_table_layout`): 13,000 is in the storage constructor, the table's `SetCapacity` and world
  creation (which sizes the GUID map and the name table). The constructor, `RegisterTemplateInfo`, `SetCapacity` and the
  savegame's number-to-GUID reader use the table's memory, all through `data`; the reader computes
  `data + (number - 1) * 0xA8`, so the table is one block. The GUID map at `storage+0x745810` has 32,768 slots,
  `{limit, count}` at `+0x50` (one 8-byte word) and no allocator. `DestroyTemplateStorage` destroys that map, then
  the span arena, then calls `SetCapacity(table, 0)`: with `cap <= 13000` it zeroes three words, above it frees
  through `alloc`, which is 0. So Kiln (`gamedata_template_room.{h,cpp}`) writes `data`, the map's limit and then
  `cap` before a world's first template, only when the table is as the game made it, and puts `cap`, `count` and
  `data` back before the destructor runs, from the span arena's two hooks. Saves hold GUIDs (the number is looked up as
  the save's own GUID table is written, server 27410843 0x65f910; the loader checks every GUID of that table against the
  world's map and blanks those it does not have, 0x7cc035; that table is made for 8,192 different templates in one save,
  0x91eaf0, less than the game's own 13,000 places, so the larger table changes nothing there; what happens past 8,192
  was not followed), and a replication message carries the template's GUID (0x601be7: an unknown one is logged and
  skipped). The name table at `storage+0x745868` is made for 13,000 as well, but
  with room for 16,384 and an allocator: it grows. The game destroys the storage in two places, a world's end (server
  0x641ae0, client 0x9a8ce0) and the end of the object that holds it (server 0x5ed536, client 0x954c46), both through
  `DestroyTemplateStorage`. Its loop does not look at what `RegisterTemplateInfo` returns, so leaving a template out with
  0 is safe. Not tried in a running game yet.
- **Template span arena overflow (#272, since 0.2.0-dev.33)** **[dis]**: across all five measured clients (`26430625`–`27234833`) and all
  four measured servers (`26430253`–`27235125`), `storage+0x2155e8` (`gamedata/span.arena`) is referenced only in
  `storage_ctor` (init inline buffer at `+0x28`, cap `0x53020`, `alloc = 0`) and twice in `RegisterTemplateInfo`
  (`SpanArenaAlloc` client `0x9e4ed0` / server `0x67de50` on `27234833`/`27235125`), and `TemplateStorage+0x215368`
  (`span.arena - tmpl.array`) only in `DestroyTemplateStorage` (`TemplateStorage::~dtor`, client `0x964730` / server
  `0x5fd260`), which calls `SpanArenaSetCapacity(arena, 0, false)` (client `0xa05340` / server `0x69f370`). Each element
  of `TemplateResource.components` (`+0x14`) produces at most 2 span entries: one in the `+0x78` or the `+0x88` span,
  plus, for a `+0x88` component whose type has `[desc+0x48] != 0`, a default entry in the `+0x78` span (client
  `0x9d2220..0x9d257b`); an unknown component type returns 0 before either `SpanArenaAlloc`. In
  `SpanArenaSetCapacity`, whenever `oldCap <= inline_cap (0x53020)` and `(alloc & 1) == 0`, `newCap == 0` takes an
  inline-reset fast path (`+0x62..+0x7a`) that zeroes `{data, count, cap}` and jumps directly to `mov al, 1; ... ret`
  without calling `allocator->free`; the copy path frees the old buffer only when `oldCap > inline_cap` (`+0x150`), and
  a grow past `oldCap` with `alloc == 0` stops at the same `No allocator set` fatal as vanilla (`+0x18e`) without
  touching the inline buffer. Kiln (`gamedata_span_arena.{h,cpp}`, sigdb feature
  `gamedata.template_span_layout`, service capability `gamedata.template_span_overflow`) verifies those bytes and hooks
  `RegisterTemplateInfo` (before) and `DestroyTemplateStorage` (after): when `cap - count < 2 * components`, it leaves
  the inline buffer and prior slabs untouched in place and switches `{data, count=0, cap}` to a Kiln-owned slab with
  `cap <= inline_cap` (65,536 usable entries by default, `alloc` still `0`). Each allocation backs the larger of the old
  and new capacities. At 16 bytes per entry the first spill needs 5,440,000 bytes per storage, enough for the
  original 340,000-entry capacity if publication stops after the pointer changes. Further ordinary spills need
  1 MiB each. The ceiling of 5,440,000 bytes applies to each slab individually. All live slabs count toward
  process memory. Kiln writes the pointer, count and capacity in that order and restores in reverse order on failure
  so a partial switch leaves earlier spans intact. Kiln frees the slabs only after it verifies that
  `DestroyTemplateStorage` has reset the arena.
- createEntity (0x623ce0) locks the resource by GUID (0x5f3aa0: ByKey + Data of `{guid, 0x39768775}`) and gets the info
  from the map; template-only components get the blob pointer in the entity's template slot, dynamic ones a copy.
- Kiln's clone: the base resource's bytes (self-contained: every offset in it is self-relative) with the name appended,
  `resource_put(NEW)` through kiln.assets (so the lock finds it, and later worlds' init registers it), then
  RegisterTemplateInfo on the world thread when `count < cap`, then the definition's fields as layers. Sigdb
  `gamedata/RegisterTemplateInfo` + `@…fields` capturing `tmpl.array` 0x280, `tarr.count` 8, `tarr.cap` 0x10 (unique on
  both exes: `sigdb_check.py` ok). **[rt]** "template Kiln_Test_Elite_Vukah (0b7f5a1e-…, clone of Enemy_Vukah_Melee)
  registered in the server world: TemplateInfo 00000000B2607FD8, 12270 of 13000 template infos";
  "spawned the clone Kiln_Test_Elite_Vukah 2544: GetTemplateComponent(Enemy01BehaviorState) = 0x7DB53148 = the
  clone's own data (0x7DB53148); its AI reads viewRange 40"; "the clone's own Level 20 and ScaleComponent 1.4";
  kiln.creatures' catalog: "1 not in the catalog, e.g. Kiln_Test_Elite_Vukah" (it reads the engine's map).
- kiln.spawn resolves a GUID against its engine template list read earlier and refreshes that list only for name
  lookups, so a clone is spawned by name until its GUID path refreshes too (requested change).

### Sequences **[dis] [rt]**
- `ActionSequenceRegistry` (systems +0x250), loader 0x9669f0, id map `+0x90` (u32 FNV(GUID) → `ActorSequenceResource*`;
  bits +0x98, cap +0xa0, keys +0xb8, values +0xd0, count +0xe4), Find 0x9327d0 [0xe8b5a0]. `ItemSequence {sequenceId
  u32 +0, sequence ActorSequenceReference +4, triggeredBy, …}`: `sequenceId` = FNV(sequence GUID) (Ability_DoubleJump
  `0xf8f5ecbe` = FNV(`e7b5dbb5-…`)) **[refl] [data]**.
- Kiln finds the id map without a fixed offset: the HashMap in the `ActionSequenceRegistry` singleton whose entries
  are the sequences' resource data, then inserts the clone (FNV(GUID) → kiln.assets' copy of the cloned resource,
  `resourceId` set to the new GUID). **[rt]** "the world's sequence registry: id map at +0x90, 2157 entries (2157
  checked against the resources)"; "sequence Kiln_Test_Fireball_Cast (2a9c4e71-…, clone of
  Attack_Player_Staff_FixedAnim_Fireball_fast) registered in the server world's sequence registry"; "Ammo_T1_Spell_
  Fire_Ball_lvl10 sequences[0].sequence -> 2a9c4e71-… (the clone), sequenceId 0x230a43e9 = FNV-1a of its GUID".
  That the game plays the clone when the item is used is a client check.

### Perks and buffs (server 26430253 / client 26430625, svn 1287369)
Evidence from the current exes (read-only copies), capstone over a full `.text` sweep, `tools/kfc` decodes of the
client's data, and a lab and a hosted client. Tags as above.

**Ids are FNV-1a of the GUID** **[data]**: in every ItemInfo, `perkIds[i]` = FNV-1a(`perkReferences[i]`) (6090 of 6090
filled slots), and every `BuffTypeReference` found in items and perks (35 GUIDs: `BuffImpactConfig.value`) hashes to a
`buffTypeId` of the collection. BuffType records store only the id; Kiln learns the game's buff GUIDs from those
references (configs, `ApplyBuffEvent.buffTypeOverride`, `onTimeout.followUp`).

**Perks** **[dis] [rt]**
- `PerkRegistry` is registered as the world singleton `"PerkRegistry"` (systems +0x298; the singleton list is built at
  server 0x235d0d, next to `"BuffRegistry"` = systems +0x248). PerkRegistryFind (server 0x93f8e0, client 0xe986a0) is
  the same engine HashMap find as the ActionSequenceRegistry's (0x9327c0 / 0xe8b680): map at +0x90, bits +0x98, cap
  +0xa0, keys +0xb8, values +0xd0, count +0xe4; values are the Perk resources' data.
- **[rt]** "the server world's perk registry: id map at +0x90, 365 entries (365 checked against the resources)";
  "perk Kiln_Test_Frostbite_Perk (9c4f2e81-…, id 0xb8349cd4, …) registered in the server world's perk registry (366
  perks)"; hosted client: the same in the client world's registry.
- A clone = the base Perk resource copied (self-contained blob; `debugName` re-pointed at the appended name, `name` /
  `description` LocaTagReferences = derived GUIDs) served by kiln.assets as NEW, then one map insert per world.

**Buffs** **[dis] [rt]**
- getBuffType (server 0x933700, client 0xe8c5c0; old 0x933710; unique pattern, sigdb `gamedata/GetBuffType`)
  `BuffType* (u32 id, BuffRegistry* r)`: `coll = *(r + 0x20)` (`gamedata/buffreg.collection`); bucket = `id &
  (buffMap.entries.count - 1)`; `entries[bucket]` = u64 {start, count}; scans `keys[start..start+count)`; `index =
  values[k]`; refuses `index > buffs.count` (`ja`: index == count passes, an off-by-one); returns `buffs + index *
  0xb8`. getBuffTypeByGuid (0x9335d0) hashes the GUID (0x40720) and does the same. No runtime map: the collection
  resource is the data.
- The other 0xb8-stride readers in `.text` (0x9336d0, 0x729a78: the save path's `isSaved` check, given the collection
  as an argument) are the same map lookup; none iterates `buffs` directly (searched: `imul …, 0xb8` near `+0x18` /
  `+0x1c` reads). The BuffRegistry loader (0x924380) resolves the BuffTypeCollectionResource (type 0x1be67cef) through
  the resource service.
- **Character capture table swap (0.2.0-dev.33.39; server 27410843 / client 27410447) [dis] [host]:**
  `saves/CapturesDone` (S `0x721640`, C `0xe24570`) locks the original `BuffTypeCollectionResource` (`0x1be67cef`) into
  `[rbp+0x67]` / `r12` and passes it in `r8` to `characters/Capture` (S `0x731cd0`, C `0xe38680`), whose five loops
  (Food 4, Buff 16, Debuff 16, Rested 1, TerrainDebuff 1) call `CaptureOne` (S `0x730200`, C `0xe35fb0`) to look up
  `buffTypeId` and read `isSaved` (`+0x4a`). The writer takes the ID from the effect row.
  The mid-hook at `gamedata/BuffCaptureCall` (S `0x721867`, C `0xe24797`) follows `mov r8, r12`. It replaces
  only `r8` when both registers match the published original resource. The post-loop unlock still uses the
  original `r12` and `[rbp+0x67]`. A failed check, an unready world or no eligible clones leaves `r8` unchanged.
  The filtered table owns its map and 0xb8-stride records. Only the IDs and flags are needed. Kiln copies the
  game flags from the original resource and includes active explicitly saved clones. A change to a definition
  or its layers, even a new layer with identical bytes, invalidates the selection. The slot policy shares it.
  An atomic shared pointer pairs the original address with the immutable table. The saving thread pins that
  snapshot through `characters/Capture` and its observers. AFTER permits reuse on the next call. Nested calls
  pass through. There is one published table and at most one retained snapshot per saving thread, with no
  allocation per save or lock held into the game. Verified by host tests and five-loop instruction replay on
  both builds. The hook and thread lifetime still need a real game check.
- Kiln's mirror: the records copied to Kiln's memory near the collection (8 self-relative offsets per 184-byte record
  rebased; they are the BlobArrays `impactValues.simple` / `.scaled`, `uiValues`, `onCreate`, `whileApplied` and
  `vfxResourceReferences.meshes` / `.models` / `.jointCollections`), clone records appended (since 0.2.0-dev.33.33 with copies of
  those lists; nothing below them holds a list or a string, the variants in `impactValues` are plain configs **[refl]**. Server
  27410843, 278 buffs: 493 simple configs, none scaled, 275 tooltip rows, 39 onCreate, 171 whileApplied, 3 joint collections; the
  copies of one buff's lists take 323 bytes on average, 2,912 in 24 blocks at most, none for 59 **[data]**), a new header + map (same bucket count while the load stays under 3/4), the
  registry's +0x20 swapped (InterlockedExchange; the slot is found as the qword holding the collection and checked
  against the sigdb constant). **[rt]** "Kiln's copy of the buff collection at … (274 game buffs, room for 256
  clones; 8 self-relative offsets per 184-byte record; the game's collection …, 512 map buckets)"; "the server world's
  BuffRegistry (… +0x20) reads Kiln's buff collection: 275 buffs (1 clones)"; "the game's getBuffType(0x9887fff3) in
  the server world = 000000007EC6C4F0 (the clone's record); a game buff 0xcdbe9c80 = 000000007EC60000 (Kiln's copy)".
- The game uses the clone: `Abilities.ApplyBuff` (the game's applyBuff native) on a spawned Vukah made a buff entity
  with `BuffNetworkData.buffTypeId` 0x9887fff3 and lifeTime 7 s (the clone's; the base 5 s), listed in the Vukah's
  `BuffContainer` **[rt]**. A code layer on a game buff (0xc0c267ae defaultLifeTime 3 → 9 s) applied with 9 s: the game
  reads Kiln's copy, which follows the game's records after each change **[rt]**.
- Client (hosted, 26430625): the client world's BuffRegistry swapped the same way; the buff list drew the clone's name
  from the replicated id **[rt]**.

#### Buff capacity recheck (dev.28; server 26430253 / client 26430625)

S `f0d824be…`, C `5d9ef2f1…`; dossier chapter 17.2 and caps VERIFY claims 3–4 confirmed.
The earlier 256-clone log above is historical. **[source]** Current `gamedata_clones.cpp` reserves **1024 clones**
(`kBuffRoom`), not an engine 10-bit index or per-entity buff limit. GetBuffType S `0x933700` / C `0xe8c5c0`
(`caps.buff.lookup` scratch guard, also resolves on old svn 1273043) consumes u32 ids/map indices and 0xb8-byte
records, collection at registry `+0x20`; id 0 is null. The `index==count` off-by-one acceptance remains, so generated
maps must never emit it. **[static]**

**[refl]** Collection header 32 B: entry/key/value BlobArrays `+0/+8/+0x10`, buff records `+0x18`; BlobArray is
`{i32 selfRelative,u32 count}`. BuffType fields: id `+0`, isSaved `+0x4a`, configurations `+0x60`, uiValues `+0x70`,
onCreate `+0x78`, whileApplied `+0x80`, onTimeout `+0x88`. BuffNetworkData is 24 B: Time `+0`, endOfLife `+8`,
**u32 BuffTypeId `+0x10`**, level `+0x14`; the wire identity is not a 1024-slot index. **[data]** Both archives contain
274 vanilla buffs / 512 initial buckets.

**[lab]** 1025 definitions yielded **1024 registrations and one safe refusal**, total 1298 records; 1024 real
GetBuffType self-checks returned clone records. No raised-quota run or large client-sync test was done. Mirror growth
is constrained by allocation, u32 counts/indices and **signed-i32 self-relative reach**, not just record count.
Published immutable headers/maps are retained for readers; a one-header byte estimate does not bound repeated
publication memory. The quota is Kiln policy; do not claim an arbitrary new cap or reclaimed live records.

**Tooling note** **[rt]**: clang-cl's `__try` covers calls, not plain loads in the guarded block: a scan that read a
junk map header's arrays directly (`map_copy`) faulted the tick despite its `__try`. Kiln now checks both ends of a
candidate map's arrays with `rd()` (a guarded copy through a call) before walking it.

#### Perk room (0.2.0-dev.33; server 27235125 / client 27234833) **[dis] [host]**
Pawz's report (33.1 dedicated server, 33.2 client): about 600 mod perks; the server logged "the perk registry is full"
past the cap and the client's join was refused ("perks.add level-scaler-debug.health-300: the perk registry is full").

- **The cap is the game's.** The PerkRegistry loader (S `0x97e5c0` / C `0xee5e80`) makes its id map in its first-load
  branch only (while the list handle at registry+0x20 is null; the call at S `0x97e78d` / C `0xee604d`, sigdb
  `@gamedata/PerkRegistryLoad.create`): the engine's HashMap create (S `0x96f670` / C `0xed6f30`, sigdb
  `gamedata/PerkMapCreate`) with the map at registry+`0x90` (`gamedata/perkreg.map`), the registry's allocator
  (`[registry+0]`), the perk list's count (`[list+4]`) and halfLimit 1. The create first frees what the header holds
  (S `0x93a630`: each array only when its pointer is set, so a zeroed header frees nothing: the bits through their
  allocator's vtbl+0x10, keys and values through S `0x55fda0(allocator, ptr)`), then n = max(16, count) rounded up to a
  power of two, **2n slots**, the bits cleared (`0xbe2fe0`), keys (4 bytes a slot, `+0x28`) and values (8 bytes, `+0x40`)
  through the allocator (alloc `0x54a000`), the limit n at `+0x50` (`gamedata/perkmap.limit`), the count at `+0x54`.
  The header (0x58 bytes, S 27235125, read from the create and the destroy **[dis]**): `+0x00` the allocator (written
  with halfLimit), `+0x08` bits, `+0x10` capacity (the bit count), `+0x18` the bits' allocator, `+0x20` the keys'
  allocator, `+0x28` keys, `+0x30` their bytes, `+0x38` the values' allocator, `+0x40` values, `+0x48` their bytes,
  `+0x50` limit (u32), `+0x54` count (u32); the create sets all four allocators to its argument, and the destroy frees
  through the three array allocators, so arrays a create made with the registry's allocator are freed with the world
  whichever header they came from. The same template body is stamped about 121 times
  on the server and 182 on the client, so only the loader's call names the perk map's create (the body is byte-identical
  on every build in sigdb).
- 372 game perks on Patch #2, both sides (lab logs): 1,024 slots, limit 512, **room for 140 mod perks**. Later loader
  calls insert loaded Perk resources through the slot finder (S `0x961a50`, `slot < cap`) with no load check. The game
  has an insert that grows such a map at its limit (read on 27410843 / 27410447: insert S `0x961c30` / C `0xeca030`,
  grow S `0x973ee0` / C `0xedb690`), but Kiln writes its entries itself, so for Kiln's perks the limit is the room.
- **Who writes it** **[dis]** (review 2026-12-14, S 27235125 / C 27234833). Only the loader: its pending loop (while
  byte registry+`0xe8` and u32 registry+`0xe0`; the pending set at registry+`0x40`) asks for each perk resource again
  and inserts it at S `0x97e6a6` (bit, count, key, value; the header is read again at each insert). The loader runs on
  the thread that steps its world: on the server from the GameServer frame (S `0x7b85b0` (pacing/ServerWait's function)
  → `0x7c7e70` → `0x7c6710` → `0x23e8d0` → the loader); on the client from the app's state update (the `[app]` state
  table at C `0x1da6250`: `0x858210` / `0x85ae00` / `0x85e450` → `0x8795e0` → `0x880b90` → `0x3b3370` → the loader) for
  the client world, and from the hosted server's own thread (thread function C `0xe72fd0`, started at C `0xe6e0f8` with
  the name "GameServer" → `0xe81fc0` → `0xe80920` → `0x4a8870` → the loader) for the server world. So it never inserts
  while Kiln's Pre of the same world runs on that thread.
- **Who reads it.** PerkRegistryFind (S `0x951020` / C `0xeb9540`; S `0x93f8e0` / C `0xe986a0` on 26430253): the count
  (registry+`0xe4`) first, 0 → null; then the capacity, bits and keys at each probe and the value on a match; it
  returns the Perk* value, never a pointer into the arrays. Callers **[dis]** (each traced to its entry, review
  2026-12-14):
  - server 4: `0x145326` armour, `0x147eec` equip, `0x1953ce` / `0x195559` damage. Their functions are reached only
    from the update functions of three ECS programs (each referenced once, from its program descriptor next to its
    name): `apply_armor` (S `0x149630`, descriptor `0x1371d20`), `equipment_impacts` (`0x149cd0`, `0x1372280`) and
    `impact_initialize` (`0x19a520`, `0x1377480`). They run inside StepPrograms (RunInitPrograms for an INIT
    program), so never during Kiln's Pre of their world.
  - client 9: the same three programs (`0x387e46` in `apply_armor`, descriptor C `0x1e3bc60`; `0x38acac` in
    `equipment_impacts`, `0x1e3c1c0`; `0x3f632e` / `0x3f64b9` in `impact_initialize`, `0x1e41370`), in whichever world
    steps them (the client world, or the hosted server world on the GameServer thread); and 5 UI sites (`0xb25159` in
    ui/DetailStatsBuild under ui/ItemDetail, `0xc09fc4` under ui/ItemSlot, `0xdbc9e6`, and the two tail jumps
    `0xd5932d` / `0xd5933d` of the small helper `0xd59310`). Every UI site takes the registry as
    `[[[[UiApp]+0xd0]]+0x38]+0x469e10`: UiApp → GameUiData → state → G38UiPlayData (a client-world singleton,
    [game-ui.md](game-ui.md)) → its PerkRegistry pointer, so the client world's registry, read in GameUiFrame on the
    main thread, the thread that steps the client world.
  - Kiln: items.gear.perks calls PerkRegistryFind only on the server world's tick thread (`on_tick_thread`) and keeps
    the PerkRegistry pointer, not the arrays; its three hooks change the id the game looks up, not the map.

  Nobody keeps a pointer into the arrays across a call, and every reader and writer of a world's map runs on that
  world's thread outside Kiln's Pre (programs: inside StepPrograms, which waits for its tasks; UI and the loader: other
  calls on the same thread).
- **Why the client ran out first.** The two sides have the same room (same game count). The server's map holds the
  game's perks and the definitions the server registered (its mods' and the placeholders of its world). A joined Kiln
  client's holds the game's perks, every definition of its own mods (also ones the server refused) and the server's
  list from the content sync, placeholders included: a larger set in the same room, so the client hit 512 first and
  its content apply answered the server with the refusal.
- **Kiln grows it** (gamedata_clones.cpp "perk room", sigdb feature `gamedata.perk_map_layout`, capability row
  `gamedata.perk_room`). When a perk clone finds the map full, at Kiln's Pre of that world on its own thread (no program
  of the world runs: StepPrograms waits for its tasks, "World stop and the world's jobs" in [world.md](world.md)), Kiln
  calls the game's create on a zeroed 0x58-byte header of its own with the registry's allocator (checked equal to the
  map's own `+0`) and a count of the next power of two of max(entries + perks still to register, the old capacity), so
  the limit at least doubles and the half load factor stays; it copies every entry in by the game's probe, checks that
  the game's find reaches each one with its value, then writes the header into the registry: the count 0 first (a find
  that starts now returns null), the other fields with the capacity after the array pointers, the limit, the count last.
  The game's allocator owns the new arrays, so the game frees them with the world. Elsewhere than at that Pre the perk
  waits ("waiting", "… it grows at the world's next step") and registers at the next one.
  A reader that ran during the swap anyway (none does, above) would at worst mix the two headers: the capacity is
  written after the arrays, so a new capacity always comes with the new arrays (x86 keeps stores and loads in order),
  and an old capacity indexes the bigger arrays with the smaller mask; old bits or values with new keys can return no
  perk or another perk for that one call, never an index out of bounds and never freed memory.
- **The replaced table is freed a step later** (0.2.0-dev.33.4; sigdb feature `gamedata.perk_map_free`, gate function
  `gamedata.perkMapDestroy`). The create's first call is the map's destroy (S `0x93a630` / C `0xea2c10` on 27235125 /
  27234833; the `call` at create+`0x24`, captured by `@gamedata/PerkMapCreate.entry` as `gamedata/PerkMapDestroy`) **[dis]**.
  It takes the header in rcx only and: zeroes the count (`+0x54`); with bits set (`+0x08`) frees them through the allocator
  at `+0x18` (`mov rax, [rcx]; call [rax+0x10]` with rdx = the bits and r8 = 0); zeroes `+0x08`, `+0x10`, `+0x18`; with keys
  set (`+0x28`) calls S `0x55fda0` / C `0x8a2e70` (the engine's free) with the allocator at `+0x20` and the pointer; zeroes
  `+0x20`, `+0x28`, `+0x30`; the same for the values (`+0x40`, allocator `+0x38`; zeroes `+0x38`, `+0x40`, `+0x48`); zeroes
  `[+0x00]` (the allocator) and the limit (`+0x50`). It frees nothing it was not given and leaves the header it was given
  empty. `@gamedata/PerkMapDestroy.body` pins that body, with the offsets as the same `gamedata/perkmap.*` captures the
  grow uses (bits, keys, values, limit; the `+0x18`/`+0x20`/`+0x38` allocators, `+0x30`/`+0x48` sizes and the count at
  `+0x54` are literal bytes: a build that moves one fails the anchor and keeps the table). Resolved on all 12 builds in
  sigdb (server 26430253 `0x928f20`, 27054986 `0x93a210`, 27094742 `0x93a7a0`, 27235125 `0x93a630`, `c5c9fe50…`
  `0x928f30`, `f0d824be…` `0x928f20`; client 26430625 `0xe81da0`, 27054636 `0xea1770`, 27063612 `0xea2250`, 27093864
  `0xea28e0`, 27234833 `0xea2c10`, `ce6fdba6…` `0xe81cc0`; `dev33/out/b334-perkroom-followups/sigcheck12.log`).
  Kiln never calls it on the live map. Before the swap it copies the live header (0x58 bytes) into memory of its own, after
  checking the copy names the arrays the map's view named and that its three allocators are the registry's own; after the
  swap that copy is the old table's handle. At the world's **next Pre after the growth's** (a later `QuietPoint`, the
  outermost one of that world, on its thread) it calls the destroy on the copy: the game frees the old arrays through the
  allocators that made them, and the copy comes back zeroed. Why that Pre is quiet **[dis]**: the same reading as the swap
  (above): every reader of the world's map runs on the world's thread outside Kiln's Pre (programs inside StepPrograms,
  which waits for its tasks; the UI sites and the loader are other calls on that thread), none keeps a pointer into the
  arrays across a call, and a whole step has passed since the swap, so nothing that began before the swap is still running.
  It is refused (the table stays allocated, one `kiln.log` warning) when the registry's map still points into the table
  (a bits, keys or values pointer equal, or no bigger capacity), when the copy's allocators are not the registry's, or when
  the destroy fails; a world that stops first drops the copy unfreed (its allocator goes with the world). On a build where
  `gamedata.perk_map_free` does not resolve the table is kept as before: the old bound applies. Bound where kept: the old
  table each growth, cap × 12 + cap / 8 bytes (1,024 slots: 12,416 bytes); the limit at least doubles, so a world keeps
  less than its final table: 12,416 bytes for 600 mod perks (one growth), 186,240 bytes on the way to 16,384 slots (four
  growths); a world loaded again starts from the game's 1,024 slots, so a reload costs the same again. The status shows
  `keptBytes` (still allocated) and `freedBytes` per world, and `canFree` / `freeWhy`. **Not run against a real game
  client** (see the lane's REPORT): the host test emulates the destroy and poisons what it frees.
On a build where the layout does not verify the perk is refused:
  "the game's perk list is full (512 of 512: 372 of the game's own, the rest added by mods and kept for mods that are
  gone); Kiln cannot make the game's perk list bigger on this game build …" (plain words: it is a join refusal's text;
  the boot line and the status's `detail` name the sigdb parts). The ceiling is map_view's 2^24 slots.
- **What saved data holds of a perk, and what a placeholder is for** (0.2.0-dev.33.4, the follow-up that looked for a sound
  rule to free a removed mod's perk placeholders; no placeholder is freed yet) **[dis]**:
  - A saved item or character holds **no perk id**. An item copy's perk state is `PerkContainerNew{availablePerks,
    unlockedPerks}`, two counts (docs/re/items.md "PerkContainerNew", [player-storage.md](player-storage.md) `perks` at `+0x3c`);
    the ids come from the item *type*, `ItemInfo.perkIds[5]` (`+0x658`, `+0x65c` since 27054636) and are looked up in
    `PerkRegistryFind` each time; the client's item detail "has no perk ids of its own" either ([game-ui.md](game-ui.md)).
    So the earlier reason for keeping every placeholder, "an offline player's character carries the id", does not hold for
    anything the game itself saves.
  - What can name a perk clone: (1) an item *type* that lists it, which a mod's packs or `itemdata` give (a type of a mod
    that is loaded; the removed mod's own item types are gone with it, "Missing mod item"); (2) Kiln's per-copy overrides,
    `Items.SetPerk` (docs/re/items.md section 28), which store **names** (`kiln-gear:perk-overrides`,
    `PerkKeptData.Slots`, Kiln.Blocks `PerkKeep.cs`) in the item's instance data, saved with the item (the world's data
    for items in the world, the character's for items a player carries); (3) a mod's code by name.
  - What a perk id the registry lacks does: the server's four callers of PerkRegistryFind (armour `0x145326`, equip
    `0x147eec`, damage `0x1953ce` / `0x195559`) each test the result and skip a null **[dis]**, so on the server an unknown
    perk does nothing, as an inert placeholder does. (The client's nine callers were not traced for null handling; the item
    detail's walks skip a null.)
  - Why none is freed: a placeholder is freed soundly only when nothing of (1)-(3) names it. (1) is scannable at world load
    (every loaded item type's five `perkIds` against the recorded clones' ids), but the placeholders are made before the
    mods' handlers run (GameData.cs), so an item type of a loaded mod that names a removed mod's perk resolves to the
    placeholder today, and dropping it would turn that into an unresolved reference. (2) is Kiln's own data, but a copy carried by an offline player
    lives in that player's character (it is uploaded at login: docs/kiln/services/server-characters.md), so the server cannot
    list the names a character holds without the player there. The sound design is therefore on demand, not a scan: a
    recorded perk clone gets a placeholder only when something asks for its id or name (a loaded item type's slot, a
    per-copy override restored for a copy the player brings, `gd_perk_named`), so what nothing names costs nothing, and a
    world's record can drop a clone no override of this world ever named (Kiln writes every override name; the world's
    record could keep the set of names ever stored). That changes when placeholders are made, `Items.SetPerk`'s store and
    Kiln.Saves' parked records: a design change of its own, not done in 0.2.0-dev.33.4. Until then a placeholder costs one Perk
    resource copy in near memory and 12 bytes of the map, takes no mod's room where the list grows, and stays while the
    world's record has it.
- **[host]** `native/services/content/tests/perkroom_test.cpp` (the real gamedata_clones.cpp over made-up maps with an
  emulation of this create and of PerkRegistryFind): 600 clones past the cap of 512 in one growth (1,024 → 2,048
  slots), 5,000 one at a time (1,024 → 16,384 in four), every game entry found after each growth, the load factor after
  every insert, the old table whole, server and client in one process (67 placeholders, 600 mod perks, 10 client-only)
  growing to the same 4,096 slots, and the refusals (a build that cannot grow, another allocator, a failed or wrong-sized
  create, the ceiling) leaving the map untouched. Since 0.2.0-dev.33.4 also: the replaced table freed by an emulation of
  the destroy (it poisons what it frees) at a later Pre of its world and not in the growth's own, outside a Pre, in another
  world's Pre or a nested one; each of four growths freed once with its own table; the refusals that keep the table (no
  sigdb feature, no resolved function, another allocator, a destroy that fails, a map that still reads the table);
  a stopped world dropping its copies; a perk that waited registering at the next Pre; no stale reason left.
- Other id maps Kiln inserts into: the ActionSequenceRegistry's (the same HashMap: 2,170 sequences → 8,192 slots, about
  1,926 free), the items map (4,335 → 16,384, about 3,857), the recipes map (2,570 → 8,192, about 1,526); Kiln's own
  workshop map (its 3/4 rule over 0x80 slots, 46 taken: about 50); the template array (13,000 with 12,454 the
  game's; growing it would move the array, `gamedata/tmpl.array`, so Kiln swaps in 16,384 places before the first
  template when mods need them, "Template room" above); buffs are Kiln's own collection (4,096). Only
  the perk map had the small room.

### Sequence room (since 0.2.0-dev.33.29)

The ActionSequenceRegistry's id map is the engine's same `HashMap<u32, T>` as the perk registry's, so "Perk room" above
serves both (`gamedata_clones.cpp` "id map room"; `tests/seqroom_test.cpp`). Not tried in a running game yet.

- **The same code** **[dis]**, signatures on all 13 recorded builds (sigdb feature `gamedata.sequence_map_layout`): the
  loader's first-load branch creates the map at registry+`gamedata/seqreg.map` with the registry's allocator, the list's
  count and halfLimit 1; that create and the destroy it calls are byte for byte the perk map's, with the same
  `gamedata/perkmap.*` offsets. So Kiln grows this map with the perk map's two game functions
  (`gamedata.perkMapCreate`, `gamedata.perkMapDestroy`); no new game function.
- **Room.** 2,170 game sequences on Patch #2: 8,192 slots, limit 4,096, 1,926 for mods. The game's own insert grows the
  map at that limit; Kiln writes its entries itself and grows it itself, between two steps of that world.
- **When.** Only when a sequence does not fit: `ensure_seq` then asks for room for every definition and animation this
  world does not hold yet. Outside Kiln's `Pre` of that world the sequence is `waiting` (no failed try is counted) and the
  next `Pre` tries it again, player animations included.
- **Who reads it** **[dis]** (server 27410843, client 27410447). The registry's find gives back the stored resource
  pointer, never a place in the arrays. Every caller of it that is itself called ends in an ECS program (49 on the
  server, 55 on the client), and each of those declares `ActionSequenceRegistry`: they run inside a step, and the step
  waits for its tasks before it returns. No function on the way has its address taken in code (no callback). Client
  prediction uses the client world's own registry object, by pointer. So nothing reads the map during `Pre`.
- **Who writes it** **[dis]**. Only the registry's loader (the server's frame; on the client three app states and the
  hosted game's server thread, as for the perk registry). It reads the map's header again for every insert, and that
  insert grows the map at its limit with the header's own allocator, so it carries on from a map Kiln has grown.
- **Checks before a growth,** on top of the perk room's: the singleton `ActionSequenceRegistry` + `seqreg.map` is the
  map Kiln found by its contents, its limit is half its slots, its three array allocators are the registry's. A failed
  check, create or copy leaves the game's map, is not tried again in that world, and the refusal says why. So does the
  player's `expandedRoom: false`.
- **Teardown.** Nothing to put back: the new arrays come from the registry's own allocator, and the registry's destructor
  hands registry+`seqreg.map` to the same destroy, which frees through the allocators in that header **[dis]**.
- **An id held by another sequence** is refused in the grown map as in the game's own.
- **Joining.** A player whose Kiln cannot grow the map meets the game's room: each definition past it fails in their
  game with that reason (their `kiln.log`), and the join is refused where a failed content state refuses one (a server
  that adds buffs). A joining player whose list still has to grow registers the server's sequences at the next step; a
  server-only routed weapon move checked in the same content state sees them as not registered yet and keeps the base
  moves until that state is sent again.
- **Creature room.** Where the map grows, the sequences are no part of the almost-full warning or of "run out first"
  ([room for creatures](../kiln/services/gamedata.md#room-for-creatures)).

## 6. In a client **[rt]**
- Hosted: the same registrations in the server world and, through the client world's own tick, in the hosted client
  world (each world has its own template table: "12270 of 13000" in both). Joined: the content state (27 changes,
  clone definition first) applied on the client; item tooltips follow the synced config value.
- A clone resource kiln.assets served for an earlier world stays served for the process, so the next world's registry
  lists it among the resources; Kiln now treats a GUID it built itself as its own.

## 7. Open questions
1. Whether the server sends template indices (`TemplateInfo+0x98`, `ecs::TemplateMessage`) to clients: if so, a client
   must register the same clones in the same order before it joins (the content sync registers them after the join).
2. What a vanilla client does with an entity of an unknown template (modSync refuses vanilla clients for mods with
   clones, so only relevant for misconfigured servers).
3. The client's cost prediction with a changed ManaCost (docs/re/abilities.md §8.1).
4. The arsenal's GUID → id step for `actionSequence` (not traced): decides whether an attack can point at a cloned
   sequence.
5. ~~Span arena headroom at run time (`*(storage+0x2155f0)`); Kiln checks only the TemplateInfo count.~~ Resolved in
   `gamedata_span_arena.{h,cpp}` (#272): `gamedata.template_span_overflow` spills the arena into Kiln-owned slabs on
   world load and runtime clones, and `ensure_info` refuses cleanly when overflow is inactive or OOM. Live-client
   verification with an 85-template creature pack still pending.

## 8. Lab results (lab `gamedata`) **[rt]**
```
gamedata-test done: 30 PASS, 0 FAIL                     (fresh; mods/tests/gamedata-test)
gamedata-test done: 4 PASS, 0 FAIL                      (reload gamedata-test: code layers off, the pack stayed)
OBSERVE … PushBackStrength: "Big" -> (absent)           (unload: every value back, the added config gone)
OBSERVE … events[SpawnEntityEvent#0].time: 0.650000013 -> 0.45   (load again)
gamedata-test done: 3 PASS, 0 FAIL                      (restart: the pack at world load, code re-applied)
sync: round trip: ok: 27 change(s) exported, 28 re-applied unchanged, 27 put back for a vanilla server, 4.6 ms
[mod:spelltweaks] Fireball I: mana 30 (vanilla 53), leaves the staff at 0.45 s (vanilla 0.65s), explosion radius 3.9 (vanilla 2.6), push-back Big; double jump stamina 5 (vanilla 10)
[mod:creaturetweaks] Vukah view range 27 m (vanilla 18; 11 Vukah templates changed); Kiln_Elite_Vukah (6b1e0c52-…) registered: level 20, scale 1.4, view range 36 m
```
A bug found on the way: on a re-application kiln.content drops the pack owners' layers but writes them out only at the
end, so paths that go through list headers (added configs, sorted events) were resolved in stale memory and the add
was lost; Kiln now flushes before it resolves.

## 9. Action follow-ups versus pose exits (dev.28; server 26430253 / client 26430625)

S `f0d824be…`, C `5d9ef2f1…`; dossier chapter 16c, blocks-a VERIFY claims 11–12 confirmed. [refl] [data]
ActorSequenceResource 0x18 B: GUID `+0`, subSequences `+0x10`; ActorSubSequenceResource 0x48 B: events `+0`,
length Time `+8`, loop `+0x10`, name `+0x14`, requirements `+0x20`, source GUID `+0x30`, direction/mask `+0x40/+0x41`.

`SetActionOportunity` (engine spelling) is 0xd8 B/align8: time/duration `+0/+8`, required tag GUID `+0x10`,
forbidden tags[4] `+0x20`, trigger **u16** `+0x60`, required/forbidden skill GUID `+0x64/+0x74`, followUpTime
signed ns `+0x88`, eventGuid `+0x90`, override `+0xa0`, **followUp GUID `+0xa8`**, costImpact `+0xb8`, values `+0xc8`.
ClearActionOportunity is 0x68 B. Parry **input=9**, Parried **outcome=23**, ParriedOverride=26; do not conflate them.
A single trigger may have several skill-conditioned rows with different follow-up times. Empty-GUID evade/cancel
opportunities are not the same as nonempty sequence links. [source] The existing rewriter intentionally skips them.

The 2,944-node player AnimationGraphResource2_0 uses fromState/toState transition nodes for **pose exits**, not next
weapon sequence selection. Weapon ItemInfo.sequences chooses entry; timed opportunities choose follow-up. Held
Ability_Block has loop=false but a timed LoopEvent; setting the subsequence loop flag is not equivalent. Staff cast
can combine overlay/full-body events and loops, not a single generic primary pose. [source] Retiming only the clip leaves
sequence/impact/followUpTime windows unchanged. No new native hook is needed to expose existing resource links;
full examples, route policy and compiler-extension-only chapter 16d remain in the dossier.
