# Character editor: the creator, the barber and the barber change (client 27410447, server 27410843)

dev.33 character editor RE sprint, lane **creator** (R1 deep, R2, R6) of
`/mnt/Dongus/kiln-wave/dev33/out/character-editor-proposal/PROPOSAL.md`. Static reads only: nothing was launched.

Marks: **known** = already in the repo (a doc, a reflection or program record); **read** = read in the code at the RVA given
(client 27410447 `189a2b13…` as `C 0x…`, server 27410843 `8fbc801b…` as `S 0x…`); **tested** = seen in a lab. Nothing here is
**tested** yet. The sigdb names (section 9) carry the same facts to the other builds: 27054636 to 27410447 resolve every name,
26430625 and 26430253 only some.

## Short answers

| Question | Answer |
|---|---|
| Where are the creator and the barber? | One page function, `ui/CustomizationPage` `C 0xb78360`, called by the main menu's creation sub-page (`C 0xc7c6d6`, mode 1) and by the ingame customization menu (`ui/BarberPage` `C 0xbfb830`, call `C 0xbfc832`, mode 0). **read** |
| How are tabs and rows built? | Every frame, `ui/BuildCustomizationTabs` `C 0xd73720` fills a list of 10 tabs (0xe50 B each, up to 64 options of 0x38 B) from the UI bundle's `characterCustomizationOptions`. The tab bar and the option grid draw from that list; picking writes a draft. **read** |
| Where is the draft? | Two `CharacterSetup`s side by side: A (+0) is the preset applied, B (+0x2c) is what is shown and saved. Creator: PreGame block +0x178. Barber: its state +0x3c. **read** |
| What does FinishNewCharacter take? | Only the name. The look reaches the save earlier: every change in the creator queues UI command 0x43, which writes the slot record's setup (+0x168). Finish (command 0x10) names the record and moves it from state 3 to 4. **read** |
| The new CharacterId? | Made when the creator opens: command 0x0f → save `BeginNewCharacter` `C 0xe42b40` writes a fresh GUID (`C 0x8955d0`, the platform's GUID call) at record +0x130 and state 3. **read** |
| Camera views? | Per tab type: hair, beard and their colours → `head`; eye and eyebrow colour → `eyeColorView`; preset, skin, voice, name → `fullBody`. Creation uses `characterCustomizationPregame`, the barber `characterCustomizationIngame`. `presetView`, `hairView`, `beardView`, `hairColorView` are not read by this code. **read** |
| Selection screen previews? | `ui/CharacterSelectionPreviews` `C 0x84e6e0`: one 0x8c0 B entry per character slot, `AppearancePrefix` on the slot's stored setup. **read** |
| What does the server check on a barber change (R2)? | Only the seven option ids (hair, beard, five colours) against the unlock map; gender, voice, preset and proportions are written unchecked. No cost. A refused id drops all seven silently. **read** |
| Client prediction? | The client runs the same apply (`C 0x404480`) in its own `inventory_actions`. **read** |
| Preset registry (R6)? | No copy: `CharacterPresetRegistry` +0x20 points at the collection's `presets` BlobArray, scanned linearly by id. Unlocks are an open-addressing map option id → `KnowledgeQueryData`. The creator's tiles use the UI bundle's `previewImage`, not `CharacterPresetPreview`. **read** |

## 1. Where the pages live

- **Main menu.** The PreGame block (**known** `docs/re/game-ui.md` 5b) keeps its sub-page at +0x54. On 27410447 the page
  function `C 0xc7bf30` (chunks `0xc7bf30`, `0xc7c2f5`; called from `C 0xc3a3ae` in `C 0xc37d80`) has 1 = character
  selection, 2 = manage data (window `charManagementContainer `), 3 = creation (window `charCreatContainer `). The 26430625
  numbering (Landing 0, Selection 1, Creation 2) no longer holds. **read**
- **Creation sub-page** (`C 0xc7c4xx..0xc7c7aa`): clears the hint bar (`GameUiData` +0x333e8, count +0x500), logs
  "[GameUi] Character Creation opened", and when PreGame +0x264 is 0 queues command 0x0f (BeginNewCharacter, name
  "(unnamed)", slot) and keeps its result in +0x264. Then it calls the page with result `rbp+0xa0`, view PreGame +0x38,
  draft PreGame +0x178, mode 1, reset 0, and the default name "Character N" (`"%s %u"` of loca `customizationCharacter`
  and the number of the user's characters plus one). Finished → command 0x10 with the name, sub-page = PreGame +0x55,
  +0x264 = 0. Back → command 0x12 for the slot, sound `menu.entryCancel`. **read**
- **Barber.** `ui/BarberPage` `C 0xbfb830` (log "[GameUi] Ingame Customization Menu opened") is called from `C 0xbf474a`
  in `C 0xbf37c0`, whose callers are four menu frames (`C 0xc56ec0`, `C 0xc70ec0`, `C 0xc7abc0`, `C 0xcee560`). **read**

## 2. The shared page `ui/CustomizationPage` (`C 0xb78360`)

Arguments: RCX result `{u8 finished +0, name text +8 (inline capacity 0x40)}`; RDX camera view out, 7 floats (lookAt xyz,
distance, then pitch, yaw, fov converted to radians with the constant 0.017453 at `C 0x1406518`); R8 draft (0x58 B);
R9 hint bar list (0x50 B entries, count byte +0x500, up to 16); stack: name span, mode (1 creation, 0 barber), reset. **read**

State (hash `0x812e58c09344b5b3`, 0x150 B, ctor `C 0xad3460`, from the per-widget store `C 0x11cf860`): +0 selected index
per tab (u64), +0xa8 draft pointer, +0xb0 "modified from the preset", +0xb9 view dirty, +0xc0 current tab, +0xc8 preset id to
re-apply (0 none), +0xd0 name text. **read**

One frame:
1. `BuildCustomizationTabs(list, mode)` (section 3) and the tab bar list `C 0xd2db10` (10 entries: index, label loca, icon
   from `preGame.characterCustomization` tab icons). The bar `ui/CustomizationTabBar` `C 0xb92b30` ("customizationTabs")
   draws 50×50 icons and sets +0xc0 on a click. **read**
2. First frame in creation: draft A's preset = the first preset tile, `ApplyPresetSelect`, +0xb0 = 1, B = A. **read**
3. The camera view for the current tab type (jump table `C 0xb79450`; section "Short answers"). **read**
4. Tab type 0 (body type/preset) adds two buttons, one of them the proportions toggle (draft +0x54 = B.useNewProportions,
   sound `settingWidgetToggle`); type 1 (voice) a play button (`C 0xd8aba0` with B.voicePackId). A next-tab button (loca
   `next`) advances +0xc0 (sound `crafting.entryTrigger`). **read**
5. Current tab ≠ 9: `ui/CustomizationOptionGrid` `C 0xb91980` ("customizationPreviews"); type 0 also draws the Proportions
   selector (Option1 = 1, Option2 = 0, bound to B.useNewProportions). Tiles: colour tabs fill with the option colour, hair,
   beard and preset tiles show the preview image (`warningTriangle` when none), a lock icon when the option is locked; a
   click selects even a locked tile (no lock check on the click path). Re-clicking a voice plays it. Returns changed. **read**
6. Tab 9 (name): text input on +0xd0 (max 15), button `create` (creation) or `finish` (barber) → result.finished = 1. **read**
7. End of frame: a pending preset (+0xc8) is re-applied; on any change `ui/CommitSelections` `C 0xd45b00`; in creation then
   `ui/PushCustomizationUpdate(UiApp, draft, modified)` (command 0x43); B.presetId = A.presetId. **read**

## 3. Tabs, options and lists

**Tab entry** (0xe50 B): +0 type, +1 group (0 preset, 1 option, 2 name), +2 skip-commit byte, +8 label text (ptr, len, fnv64),
+0x20 options (ptr, count, capacity 0x40, grow `C 0xb35d10`, 64 inline), +0xe48 grid columns, +0xe4c tile aspect. **read**

**Option** (0x38 B): +0 label text, +0x18 u32 id, +0x1c preview `UiTexture` (16 B), +0x2c u8 unlocked, +0x30 colour
(`keen::Color`) or 0, +0x34 f32 1.0. **read**

**Fixed order** (`C 0xd73720`, each appended by `C 0xd85c50`):

| # | Type | Loca | List (`CharacterCustomizationResource`) | Filler | Columns | Setup field |
|---|---|---|---|---|---|---|
| 0 | 0 | BodyType | `presets` (label "%02d", id = FNV-1a-32 of the preset GUID, `previewImage`) | inline | 3 creation / 4 barber, aspect 1.5 | presetId +8 |
| 1 | 6 | Skin | `skinColors` | `C 0xb04300` | 8 | skinColor +0x1c |
| 2 | 2 | Hair | `hairItems` | `C 0xd2bd00` | 4 / 5 | hair +0xc |
| 3 | 4 | HairColor | `hairColors` | `C 0xb03af0` | 8 | hairColorId +0x14 |
| 4 | 3 | Beard | `beardItems` | `C 0xd2bd00` | 4 / 5 | beard +0x10 |
| 5 | 5 | BeardColor | `hairColors` | `C 0xb03af0` | 8 | beardColorId +0x18 |
| 6 | 8 | Eye | `eyeColors` | `C 0xb04050` | 8 | eyeColor +0x24 |
| 7 | 7 | EyeBrow | `eyeBrowColors` | `C 0xb03da0` | 8 | eyeBrowColor +0x20 |
| 8 | 1 | Voice | `voices` | `C 0xd2c090` | 5 | voicePackId +4 |
| 9 | 9 | Name | none (group 2) | | 1 | |

All **read**; the type → field map is the jump table `C 0xd99bf8` and `C 0xd45b00`. Body type is not a tab of its own: the
preset tab is it (the preset carries the gender).

**Fillers and unlocks.** An item whose `knowledgeRequirementQuery.knowledgeOrQueryId` is 0 is always listed and unlocked.
With a query: **creation skips the item entirely**; the barber evaluates it with `C 0xf2b9b0` against the knowledge system
(`GameUiData` → +0x38 → +0x469e38) and lists it unlocked, locked, or not at all by the result. Hair and beard labels: a zero
`itemReference` is `customizationOptionNone`, else "%02d"; ids are FNV-1a-32 of the item GUID (`C 0x2259f0`). Skin uses
`colorPresetId` and `uiDisplayColor`×255. **read**

## 4. The draft and presets

- Draft = two `CharacterSetup` (44 B, **known** reflection): **A** +0 holds the preset as applied, **B** +0x2c the shown
  look. Barber state +0x94 keeps the setup the player had on opening. **read**
- `ui/ApplyPresetSelect` `C 0xd99a10(state, tabs, presetId, mode)`: registry = creation `GameUiData` → +0x30 → +0x12f30,
  barber `GameUiData` → +0x38 → +0x469e30; `characters/ApplyPresetToSetup` on A, `characters/PresetVisuals` (24 slot records),
  A.useNewProportions = 1, then each option tab re-selects A's value. **read**
- `characters/ApplyPresetToSetup` `C 0xea7050(setup, presetId, registry)`: registry +0x20 → `BlobArray<CharacterPresetResource>`
  (532 B), key +0x1a8; copies gender +0x1ac, voice +0x1b0, the preset id, hair +0x1cc, beard +0x1d0 and the five colours
  +0x1b4..+0x1c4. Proportions are not in the preset. Not found: returns false, the setup unchanged. **read**
- `ui/CommitSelections` `C 0xd45b00`: the preset tab's pick → +0xc8 = old id, A.presetId = new, re-apply, B.gender = A.gender;
  other tabs → the id into B's field, and +0xb0 = 1 when it differs from A. **read**

## 5. UI commands and the save

Commands go into the queue at `GameUiData` +0x34320 (`{+8 pointer array, +0x10 count, +0x18 capacity, +0x20 grow, +0x30
buffer, +0x40 used}`, 16-byte aligned records, first byte = tag). **read**

| Tag | Size | Fields | Pushed by | App side `ui/AppCommandDispatch` `C 0x87a0b0` |
|---|---|---|---|---|
| 0x0f | 0x40c | +4 user, +8 name (u16 length +0x408), +0x40a slot | `C 0xd87fa0` (creator open) | `C 0xe42990` → `save/BeginNewCharacter`, then select the slot (`C 0xe42210`) |
| 0x10 | 0x404 | +2 name (length +0x402) | creator finish | `save/FinishNewCharacter` `C 0xdffe40` |
| 0x11 | | +8 slot | | select slot `C 0xe42210` |
| 0x12 | 0xc | +4 user, +8 slot | `C 0xd884d0` (creator back) | `C 0xdf8d90`: state 3 → record cleared and slot released; else state 6 |
| 0x13 | | +8 slot, +0xa name | | rename `C 0xe3b6a0` |
| 0x43 | 0x3c | +4 user, +8 A.presetId, +0xc B (44 B), +0x38 has setup | `ui/PushCustomizationUpdate` `C 0xd873e0` | setup = ApplyPresetToSetup(+8), then +0xc.. over it when +0x38 (voice, hair, beard, colours, proportions; **not gender, not presetId**), preset visuals, `save/SetCharacterSetup` |

All **read**. `save/SetCharacterSetup` `C 0xe364a0(save, visuals, setup)` writes the current slot record's setup (+0x168,
44 B) and five equipment visual slots (+0x2c0..+0x3e8) from the preset visuals; a record not in state 3 becomes 4. So the
creator's character is in the save, look and all, from the first frame; `FinishNewCharacter` (`C 0xdffe40`) only checks
state 3, sets the name (`C 0xdf0000`, record +0x10) and state 4. **read**

`save/BeginNewCharacter` `C 0xe42b40(result, save, name, slot)`: record +0x10 name, +0x130 a new 16-byte GUID from the
platform callback (`C 0x8955d0`), +0x158 time, +0x160 = 1, +0x558 slot, state 3. The GUID at +0x130 is the new
`CharacterId` (**known** that a character's id is a GUID in its file, `docs/re/characters.md` 1; the +0x130 = file header link
is **read**-level: the slot record is what the save writes). **read**

## 6. The barber and the barber change (R2)

**Page** (`C 0xbfb830`; state hash `0x313abd4c1b63a1fe`, 0x110 B, ctor `C 0xad2b30`): +0 a start view copied from the bundle
(+0xd708, `characterViews.equipmentBodyPartViews.full`), +0x1c the page's view, +0x3c draft, +0x94 the opened setup (from the
game UI player data +0x1108), +0xc0 B's copy, +0xec a second panel flag, +0xf0 name, +0x108 reset. "Changed" compares
+0x94 with B on every field except presetId. Hint bar actions 0x15 (apply) and 3 (reset) are enabled only when changed.
Apply: `PushCustomizationUpdate(draft, 1)`, close (`C 0xd8e570`), sound `menu.charCustomizationApply`. Reset: draft =
opened setup, reset flag, sound `charCustomizationReset`. Back: unchanged → close; changed → the +0xec panel (likely a
discard prompt; not followed). The barber page calls `characters/PresetVisuals` and `AppearancePrefix` (`C 0xbfc05f`) on
draft B for its preview. **read**

**From the UI to the server:**
1. Command 0x43 with +0x38 set. The game session's dispatcher `ui/GameCommandDispatch` `C 0x863180` (case 0x43,
   `C 0x863c0d`) allocates a `ChangeCustomizationEvent` (0x38 B, **known** reflection) for the local player: voice ← +0x10,
   preset ← +0x14 (B's preset), hair..eye ← +0x18..+0x30, gender ← +0xc, proportions ← +0x34. **read**
2. A client program `C 0x3b4200` (called from `C 0x88129b`) reads the local player's events and writes
   `ClientPlayerInputData.changeCustomizationAction` (+0x140) with a new version (+0x168, `C 0x9c47b0`); site `C 0x3b5b61`. **read**
3. Server `inventory_actions` (**known** program record; function `S 0x1a8db0`, from its descriptor `S 0x137c890`): when
   `PlayerInput` +0x170 ≠ `ServerConsumedPlayerInput` +0x50 it calls `characters/ChangeCustomizationApply` `S 0x1a35b0` on
   `PlayerInput` +0x148 (`S 0x1aa38a`). Result 0 → consumed (+0x50 = version); result 1 → left for the next tick. **read**
4. The apply (`S 0x1a35b0`, the client's copy `C 0x404480` in `C 0x409c70`, version test `C 0x40b24a`):
   - writes `CharacterSetup.gender`, `voicePackId`, `presetId`, `useNewProportions` at once, **no check**;
   - for hair, beard, hair colour, beard colour, skin, eyebrow, eye: `characters/CustomizationUnlockLookup` (`S 0x947820`,
     `C 0xeafd30`) in `CharacterPresetRegistry`; an id with a query is asked of `G38Knowledge` (`S 0xa3f8a0`);
   - an answer still pending → result 1 (retry); all granted → a chosen hair is pushed to `KnowledgeTriggerQueue`
     (16 B `{hair, 2, 1, player}`, `S 0x9b5bd0`; queue full → retry), then the seven ids are written; any refused → the
     seven are dropped **silently**, result 0 (consumed). **read**
   - **No cost.** The loca tag `changeAppearanceCost` (`FbUiBundle` +0xb500, `locatags.menuStrings`) is never read by code
     (no displacement to it in `.text`). **read**
   - An id that is not in the unlock map has no requirement: a mod's hair id is accepted by a vanilla server and written.
5. `ChangeCustomizationEvent` is also listed by `C 0x3a8070`, `C 0x4b30b0` (not followed). The app dispatcher's 0x43 case
   (section 5) writes the save slot; whether one 0x43 in game reaches both dispatchers is open. **read**/open

## 7. The selection screen

`ui/CharacterSelectionPreviews` `C 0x84e6e0(app, result, list, resources, registry, flag)` (called from `C 0x858a75`) asks the
save for the slot list (`C 0xdfca40`) and builds one 0x8c0 B entry per slot: name text and its FNV-64 (+0..+0x10), slot +0x18,
record fields, then the slot's stored look through `AppearancePrefix` (`C 0x84ef75`: out +0x2c, setup at +0x870, the 24
visual records). So the selection screen draws from the save's setup (+0x168); Kiln overlays that the save doesn't hold
are not seen there unless Kiln patches the records after `AppearancePrefix` (as `visuals.colors_preview` does, **known**
`docs/re/building.md` 3.2.1). **read**

## 8. The preset registry (R6)

- `CharacterPresetRegistry` (ECS system singleton; the client world keeps it at +0xffa0, from its creation params +0x170,
  `C 0x3ab0ed`). Readers: `ApplyPresetToSetup` and `PresetVisuals` (+0x20 → the collection's `presets`, linear scan, stride
  0x214), the unlock map (+0x98 occupancy bits, +0xa0 capacity, +0xb8 u32 keys, +0xe4 count; value 12 B
  `KnowledgeQueryData`), programs `apply_charactersetup`, `equipment_visuals`, `render_equipment_models_ag2`,
  `local_player_ui_render_setup`, `fill_ui_npc_directory`, `inventory_actions` (**known** program records). **read**
- The registry holds no copy of the presets: extending the preset list is the `barber.cpp` header swap on the collection's
  `presets` BlobArray (`Game38SharedResources.characterPresetCollection` +0x210 → `CharacterPresetCollection`), and the UI
  bundle's `characterCustomizationOptions.presets` for the tile. An extra unlock needs an entry in the map (its build was
  not found); an option without one is always allowed (section 6). **read**
- **Creator lists come from the UI bundle**, not the registry (section 3). A preset in the registry but not in the bundle
  list can be applied (a 0x43 with its id) but has no tile; a tile whose id is not in the registry applies nothing
  (`ApplyPresetToSetup` returns false; the 0x43 consumer starts from a zero setup). **read**
- `CharacterPresetPreview` is a loaded resource (profiler zone `runG38CharacterPresetPreviewParseInitial`, string
  `C 0x1ce8348`), but none of the code above reads it: the creator's preset tiles are `CustomizationPresetObject.previewImage`
  (a `UiTexture`). `C 0x129a4f0` (the `/build/%k/character_preset_preview.kbf` path) has no direct caller: a tool path. **read**

## 9. sigdb names and the test

`sigdb/symbols/server.d/character-editor.json` (shared, also matches the client) and `client.d/character-editor.json`
(overlay). Features (static qualification; nothing hooks them yet):

| Feature | Names | Builds |
|---|---|---|
| `characters.customization_action` (server) | `characters/ChangeCustomizationApply`, `characters/CustomizationUnlockLookup`, `@characters/ChangeCustomizationConsume` | 27054986, 27094742, 27235125, 27410843 (26430253: the consume site differs) |
| `characters.customization_action` (client) | the three above + `@characters/ChangeCustomizationActionWrite` | 27054636 to 27410447 (26430625 off) |
| `characters.preset_lookup` (client) | `characters/ApplyPresetToSetup`, `characters/PresetVisuals`, `characters/CustomizationUnlockLookup` | every measured client |
| `ui.character_editor` (client) | `ui/CustomizationPage` (+ `.state`), `ui/BuildCustomizationTabs`, `ui/ApplyPresetSelect`, `ui/CommitSelections`, `ui/CustomizationOptionGrid`, `ui/CustomizationTabBar`, `ui/PushCustomizationUpdate` (+ `.contract`), `ui/BarberPage` (+ `.contract`), `@ui/CreatorPage.call`, `ui/AppCommandDispatch`, `ui/GameCommandDispatch` (+ `.customization`), `save/SetCharacterSetup`, `save/BeginNewCharacter`, `save/FinishNewCharacter`, `ui/CharacterSelectionPreviews` | 27054636 to 27410447 (26430625 off) |

Fixed constants (a move turns the feature off): page state 0x150, draft +0xa8, modified +0xb0, shown draft +0x2c, command
size 0x3c, queue `GameUiData` +0x34320, barber state 0x110, barber draft +0x3c, player setup +0x1108, PreGame draft +0x178 and
view +0x38, event 0x38, preset registry +0x20, preset id +0x1a8, stride 0x214, unlock capacity +0xa0, count +0xe4,
`PlayerInput` +0x148/+0x170, consumed +0x50, client input +0x140/+0x168, action gender +0x24.

`native/services/characters/tests/character_editor_sigdb_test.py` (in the characters suite): offline, the reflected layouts
and `inventory_actions` lists of all 11 measured builds; with the archived executables, every name at its pinned RVA per
build (off where listed), the features as qualified, and byte mutations (command tag, shown-draft offset, barber state size,
preset stride, consumed offset) that turn their feature off.

## 10. For native tabs (phase 4)

- **One place for both screens.** `ui/CustomizationPage` runs both; mode tells them apart. A Kiln tab is a tab entry
  appended after `BuildCustomizationTabs` returns (the list is rebuilt every frame, so append every frame), with a type
  the page's jump tables don't know: the camera table, `CommitSelections` and `ApplyPresetSelect` index by type, so a new
  type needs those sites patched or the tab drawn by Kiln (a group-2-like tab with the grid replaced). Index 9 (name) is
  special-cased (`!= 9` draws the grid).
- **Rows** are option records: extending a game list (more hair, more presets) needs no hook beyond the bundle lists
  (`barber.cpp`); a row with Kiln-only meaning (an overlay value) must not reach `CommitSelections`, which writes the id
  into B.
- **Effects.** The draft (A, B) is the single source; the preview follows the save slot in creation (0x43 → +0x168) and the
  barber's own `AppearancePrefix` call. An overlay preview therefore hooks `AppearancePrefix`'s output (as
  `visuals.colors_preview` does), not the draft.
- **Finish.** Creation: the look is already in the slot; Kiln's carried data for the new character can be keyed by the
  GUID at record +0x130 from the moment command 0x0f is consumed. Barber: the change arrives at the server as the action;
  the hook point is `characters/ChangeCustomizationApply` (both sides).

## 11. Opening and closing the barber screen

Client 27410447, read statically; the same shapes on 27054636 to 27410447. sigdb feature `ui.character_editor.open`.

- The barber is HUD screen `keen::HudScreenType.CharacterCustomization` (46). The dialogue's choices (`C 0xd8ffc0`) compare the
  talk partner's workshop id with the barber's (`0xb80ee612`, at `C 0xd90330`) and pick 46 for it, `NpcCrafting` (27) for
  everybody else. The dialogue window (`C 0xc56ec0`) then calls `ui/EntityScreenToggle` (`C 0xd8e570`) with the UiApp and that
  byte at `C 0xc57b22`. Nothing about the villager goes with it, and nothing goes to the server. **read**
- The call at `C 0xc57b31` passes the choice in DL and `*UiApp` in RCX. The toggle reads those two inputs, queues command 1
  with the screen byte, and returns success in AL only (`C 0xd8e69b`, zero at `C 0xd8e6a3` if the command did not fit).
  It does not draw the page or enter another UI frame. **read**
- After the frame, `ui/GameCommandDispatch` either calls the setter directly (`C 0x863291`) or copies the current screen
  target from play +0x2c50 into the open event (`C 0x863274`). The plain HUD clears this target at `C 0x2bdacb`.
  `player_ui` restores the target and calls the setter at `C 0x2bb9db`. No partner is looked up for a zero target
  (`C 0x2bdaaa`). The setter's table byte at `C 0x12514a4 + 46` is zero, taking the unconditional branch at
  `C 0x12513f8`. There is no requirement for a villager. **read**
- `ui/BarberPage` (`C 0xbfb830`, called from the HUD menu `C 0xbf37c0` at `C 0xbf474a`) never reads the talk partner. It shows
  the player's look in a preview render of its own, as the Character page does, with a camera from the UI bundle. **read**
- It closes itself: Apply pushes the change and toggles to `InGame`; Back toggles to `InGame`, after the discard prompt when
  something changed. A world's end resets the screen byte with the play data. **read**
- The server's check of the change (section 6) has no distance, barber, base or price in it. **read**
- `HudScreenType` 46 counts as a full menu like the inventory (`C 0x12510b0`); no condition for combat, a mount or the air was
  found on this way. **read**
- `ui/UiApp` is set only inside GameUiFrame: written at `C 0xbdc8a6`, zero again from `C 0xbdcdc9`. A call from outside the frame
  has no app; `ui/ConfirmFrameInsert` (`C 0xbdcdbb`) lies inside. **read**
- `ui/CustomizationPage` in creation mode has one caller, the main menu's creation page, and its end begins a new character in
  a save slot. It is no HUD screen: a world cannot open it this way. **read**

## 12. Mods' presets as tiles

Client 27410447, read statically; the same shapes on 27054636 to 27410447. sigdb feature `ui.character_editor.presets`,
`native/services/characters/preset_tiles.h`.

- The page keeps the picked tile of each tab as an **index**. `ui/CustomizationOptionGrid` (`C 0xb91980`) writes only that
  index, for mouse, keyboard and controller alike. Its own remembered index is replaced by the page's only when the page's
  +0xb9 is set. **read**
- `ui/CommitSelections` (`C 0xd45b00`) reads the preset out of the option record at that index (stride 0x38, id +0x18) without
  comparing it with the count, and applies it only when it differs from draft A's preset. **read**
- `ui/ApplyPresetSelect` (`C 0xd99a10`) selects every other tab again from the preset's values, never the preset tab.
  `ResetSelections` (`C 0xda68b0`) marks the first record that has the draft's id. **read**
- The tab's options have inline room for 64 records. The game fills 25. No label is drawn on a tile, and there is no
  button for a random choice. **read**
- `ui/BarberPage`: what turns Apply on (`C 0xbfbb3f`, the result in r15b) compares every field of the two drafts but the preset
  id. A face that changes nothing else could not be applied. **read**

**What Kiln does.** A mod's tile is a copy of the option record of its **base**, with the base's id. Kiln tells the tiles apart by
their index alone, so no id the game doesn't know is anywhere in the page, and none can reach the draft, command 0x43, the
component or the save. The records go in after the game built its tabs, the count last. Before the grid Kiln marks the tile
of the draft's preset. After it, it compares the index: a locked tile's or one past the list goes back. If the tile's base is already
the draft's preset, Kiln puts another of the game's own ids into the draft, so the game's commit right after applies the base
again. When the page returns, the index stands on the base's own tile. Pictures and names are drawn at the tile
(`ui/CustomizationTilePictureTap`, `ui/CustomizationTileEndTap`), and `ui/BarberChangedTap` turns Apply on when Kiln's half of
the draft differs.

## 13. Open questions

1. Does a 0x43 pushed in game reach both dispatchers (save write and event), or only the session's? (`C 0x879450`,
   `C 0x879fd0` → `C 0x87a0b0`; `C 0x8572c0` → `C 0x8651e0` → `C 0x863180`.)
2. Where the unlock map is filled from `CharacterPresetCollection.knowledgeUnlocks` (the builder was not found).
3. What the barber's +0xec panel is (assumed: discard prompt).
4. Which code uses `CharacterPresetPreview` at runtime.
5. Where `useNewProportions` is read by the animation graph (lane R5).
6. 26430625/26430253: the UI and consume patterns differ; not ported (older builds).
