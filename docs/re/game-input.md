# Game input: the local player's resolved actions (kiln.client.game_input)

Client 26430625 (`enshrouded.exe` sha256 `5d9ef2f1…`), static only: python and capstone over a read-only copy of the
exe, `sigdb/types/client` for the reflected layouts, `sigdb/programs/client` for the program list. Nothing here ran in a
game. Used by kiln.client.game_input ([services/client-game-input.md](../kiln/services/client-game-input.md); sigdb
feature `client.game_input_sites`, `sigdb/symbols/client.d/client-game-input.json`; checked by
`tools/sigport/tests/test_client_game_input.py`). The frame around these sites (the client frame's order, the writer,
the version, who writes which field) is [client.md, "The local input path"](client.md#the-local-input-path-building-input);
this page adds what game input needs and checks the Combat And Attack Tweaks author's sites 19 and 20 (beta.6 notes,
"HOLD TO LIGHT ATTACK INPUT"). The dedicated server has none of this: it receives the input message.

Tags: **[dis]** disassembly, **[refl]** the game's reflection.

Since 0.2.0-dev.33.18 (plays, kiln#351) this page also covers client 27410447 (`189a2b13…`): how the engine's input
mapper makes the tap, hold and release bits ("Holds, taps and releases") and where the movement stick is written ("The
movement stick"), with the stick's store and the mapper's times checked on every supported client by
`tools/sigport/tests/test_client_play_input.py`.

## Short answers
- **One sample per client world step.** The client frame `0x87a290` calls the local input writer `0x3af340`
  (`0x87a778`) and then the input message `0x3a8970` (`0x87a810`) only when the world's step counter changed, and skips
  the writer while `0x1037b60([r13+0x78])` says input is blocked; the message still goes out then. **[dis]**
- **The digital word is the game's resolved input.** `0x2477d0` (called from the writer's sample `0x3b1e20`) walks all
  56 `PlayerInputType` bits (`cmp rdi, 0x38`) and sets or clears each from the game's input action it maps to (a jump
  table at `0x248528`: bit 0 `MainhandAction` is action `0x0a` ... bit 55 `Sneak` is `0x7a`), after its own binding,
  controller and context handling (`0xe9f780`, `0xea2990`, the blocked set `0x473a40`); `bts`/`btr` on
  `[rsi + 0x3a8]`. **[dis]**
- **Kiln reads and writes at kiln.client's observation point `0x3af55f`** (already a link for building input and
  kiln.rules' camera check). Between it and the writer's `ret` (`0x3af66d`) the only stores into the record (`r14`) are
  the three `mask` stores at `+0x3a0`: a word written at `0x3af55f` is the word the message copies and the client
  programs read. **[dis]**
- **The stale press guard sits at `0x3a8a03`**, the message's first instruction after its "step already sent" early
  return, right before it copies the record: `r13` the record, `edi` the entity, `r14d` the step. **[dis]** Client
  27054636 keeps the step in `r12d` (`mov r12d, r8d` at `0x3ad26f`; `cmp r12d, [r15 + 0xc]`; the link at `0x3ad2c0`)
  and `r14` holds the input object, so Kiln reads the register the early return compares, captured per build as
  `client/msg.step_modrm` (that `cmp`'s ModRM byte), never a fixed one. **[dis]**
- **The author's two sites match** at their RVAs: site 19's pattern at `0x3af639` (their selected `0x3af649`), site 20's
  at `0x3a89f9` (selected `0x3a8a03`, the same instruction as Kiln's guard). Their register contracts agree with the
  disassembly. **[dis]**

## The local input writer, sample by sample (`0x3af340`)
| RVA | What |
|---|---|
| `0x3af35b` | `ebx = [rcx + 0x65c]`: the local player's entity (`client/input.entity`); `rbp = rcx` the client game's input object |
| `0x3af38b` | `GetComponent`-style lookup `0x9b2f20` with the type id at `0x152b58c` (`ClientPlayerInput`), `r14` = the record |
| `0x3af3d3` | the input sample `0x3b1e20`: the version `0x9bd990([rbp+8])` (the client world's step) and `0x2477d0(rcx = r14)`, which writes the whole digital word |
| `0x3af47c..0x3af55b` | the camera block (skipped to `0x3af55f` without a camera object) |
| **`0x3af55f`** | `mov rcx, [rbp + 0x3da8]`: the play state (`client/input.play`); kiln.client's observation, kiln.client.game_input's sample |
| `0x3af56d` | `mov ecx, [rcx + 0x14f68]`: the held item id (`client/play.held_item`) |
| `0x3af573` | `call 0xe94470`: the item registry's find (Kiln's `items/ItemRegistryFind`); `rdi` = the held `ItemInfo` from `0x3af586` |
| `0x3af5a1..0x3af641` | `mask` (+0x3a0, `ClientPlayerStateMask`, `keen::ecs::ClientPlayerFlags`): bit 0 `IsInMultiToolBuildingMenu` from `0x1221a90(hud)`, bit 1 `IsInBlueprintMenu` (HUD screen `0x1d`), bit 3 `IsInLootingMenu` (`0x15`), bit 2 `IsInLogicScrewdriverMode` (the held item's flag `+0x5d8 & 0x40` and `[rsp+0x30] & 4`); the HUD screen is the play state's `+0x1cd8` byte, the one kiln.ui reports |
| `0x3af649` | `mov r14, [rsp + 0xd0]`: the record's register restored (the author's site 19) |

So the writer runs while game screens are open (it records some of them in `mask`): the menu gate is Kiln's to apply to
synthetic input; the game's own bits are already context-filtered.

## The action bits (`keen::ecs::PlayerInputType`, 56 values) **[refl]**
What Kiln names, read by name from the build's own reflection (kiln.types) at the first use, never a fixed number
(0.2.0-dev.32.5; until then `client/pit.*` in sigdb). The numbers below are client 26430625's; client 27054636 inserted
`BuildingModeFlyHorizonLock` at 40, so everything from 40 up is one higher there (`RangedCombatArm` 51, `RangedCombatShoot`
52, `RangedCombatShoot_Tap` 53):

| Kiln action | Down (held) | Family (also cleared by Press/Release) | Notes |
|---|---|---|---|
| `PrimaryAttack` | 0 `MainhandAction`, 51 `RangedCombatShoot`, 52 `RangedCombatShoot_Tap` | + 1 `_Tap`, 2 `_Hold`, 3 `_Release` | the mainhand (melee, tools) and the ranged shot; the press pattern is the one the author's hold-to-repeat writes (beta.6 constant `0x18000000000001`, clear mask `0x1800000000000f`) |
| `SecondaryAttack` | 50 `RangedCombatArm`, or 30 `Block` with keyboard and mouse and a bow, a staff or a wand in hand (since 0.2.0-dev.33.22) | the other of the two in the second case | the aim: "Aiming" below |
| `Block` | 30 `Block` | - | |
| `Dodge` | 31 `Evade` | - | |
| `Jump` | 32 `Jump` | - | |
| `Interact` | 5 `ContextualAction` | + 6 `_Tap`, 7 `_Hold` | building's dismantle uses 5 and 7 |
| `Special` (since 0.2.0-dev.33.18) | 9 `SpecialAbility` | + 10 `_Tap`, 11 `_Hold` | the held weapon's special; optional: a build without the three names has no `Special` |

`SecondaryButton` (since 0.2.0-dev.33.37) is not a bit of its own: 30 `Block` when the record's `inputMode` is `KeyboardMouse`, 50
`RangedCombatArm` otherwise, with anything in hand ("Aiming" says what writes each). The server has the same device
byte beside the word (`keen::ecs::PlayerInput.fromClientInputMode`), so kiln.playerstate reads the button for a player
without anything new on the wire. Not checked in a running game.

The fill looks at the mapper and the consumed mask only, never at the item, a mount or the glider. Two places of the
client's `player_control_action_sequence` (`0x2dfe60`) mark bit 30 as consumed, and the fill then keeps it clear while the
key stays down: `0x2e154e`, where a press of `CancelAction` (13, on the right mouse button by default) ends a running
action that allows it (30, 51 and 13 together), and `0x2c955c`, when the step at `0x2c8eb0` starts an action with
`Block` down (which one was not traced). **[dis]**

`_Tap`, `_Hold` and `_Release` are separate input actions of the game (their own jump-table entries), not derived by the
server: a press Kiln writes for one sample carries no `_Hold`, so a held button turned into one-sample presses gives
light attacks instead of the heavy attack the game's own hold would give. Which server program reads which bit was not
traced (as in client.md). `ClientPlayerInput.toggleConfig` (+0x598, `configuredAsToggle`) and `doubleInputBindings`
(+0x5a0) say which actions the player set to toggle or double-bound; since 0.2.0-dev.33.22 Kiln changes the first while
it presses an aim input ("Aiming"), and it never reads the second.

## The input message (`0x3a8970`)
| RVA | What |
|---|---|
| entry | `r8d` = the step to send (the client frame's `movd r8d, xmm6` at `0x87a7fe`, the low dword of `0x9d5440`'s {counter, time}: the world's step counter, the version the writer stamped); `r9` = the input object |
| `0x3a89a5` | `r12 = r9 + 0x658` (`client/input.slot`): `[r12]` compared with the stream id, `[r12 + 4]` the local entity (= `input.entity`), `[r12 + 0xc]` the last step sent |
| `0x3a89e3` | `GetComponent(out, [r9 + 8], type id at 0x152b58c, edi)`: `r13` = the same `ClientPlayerInput` the writer filled |
| `0x3a89f4` | `cmp r14d, [r12 + 0xc]; jne 0x3a8a03`: a step already sent returns early (`mov byte [rsi], 1`) |
| **`0x3a8a03`** | `lea rcx, [rbp - 0x48]` (4 bytes), then `movaps [rsp + 0xf10], xmm6` (8 bytes): neither rip-relative, no branch lands inside them (the only branch to the area is the `jne` to `0x3a8a03` itself) |
| `0x3a8a80..` | the 952-byte copy of `ClientPlayerInputData` out of `r13`, then the message |

**Why the guard.** While input is blocked the writer is skipped, so the record keeps the last word written, and the
message of the next step sends it again. For the game's own sample that is the game's choice; for a press Kiln wrote, it
would turn a one-sample tap into a held button. At `0x3a8a03` Kiln clears only the bits it set at its last sample,
when the record, the entity, the client session and the whole word are still as it left them and the message's step is
not that sample's (so the message of the sample itself still sends the press). The author's site 20 is the same rule
at the same instruction.

## Time and the bow's draw
- **The client world's time** `0x9bd9a0`: `step = [world + 0xe17e9c]`, `period = [world + 0xe17e80]` (keen::Time per step);
  step 0 gives 0, a period of `INT64_MAX` or `INT64_MIN` (keen's +-infinity) itself, else `step * period`. Programs use
  the same formula on their execution view (`0x9c4dc0`: view `+0x6c` and `+0x50`). **[dis]**
- **Elapsed** `0x25c1e0(now, start)`: `now - start` with the infinities (`+inf - +inf = 0`, `x - +inf = -inf`, ...). **[dis]**
- **The ranged weapon update** `0x478490` (called from `server_player_ranged_weapon`'s body, client copy `0x2ebc70`, after
  the parameter builder `0x476700`): the state machine `Holster 0, Aim 1, AimAndCharge 2, Fire 3, FireEaseOut 4`
  (`keen::ranged_weapon::State`); the fresh parameters are copied into its state only when the state changes from
  Holster or to a lower state (`0x4785db`), so a draw keeps the durations it started with; the charge test
  `0x478260` for AimAndCharge is `elapsed(now, start) >= chargeDuration` (`cmp rax, [rbx + 0x20]; setge`). **[dis]**
- **`keen::ecs::NetworkRangedWeapon`** (hash `0x959918c4`, 112 bytes) **[refl]**: `currentState` +0x00,
  `weaponParameters` +0x08 (`weaponType` +0x08: Bow 0, Staff 1, Wand 2; `chargeDuration` +0x10; `fireDuration` +0x18),
  `stateStartTime` +0x28, `weaponInstance` +0x30 (`itemId` +0x38).
- **Kiln's `BowFullyDrawn`**: the local player's `NetworkRangedWeapon` in the client world (the game's `GetComponent`
  `0x9b2ec0`) holds the held item (`itemId`) as a bow, `currentState` is AimAndCharge, and `elapsed(world time,
  stateStartTime) >= chargeDuration`, with the world time from the sample's step and the world's period. The charge
  duration is the one the game wrote at the draw's start, after skills and after kiln.combat's bow timing (when a
  speed is set). The same reads as the author's `BowRepeat.cs`. **[hyp]** on a joined client the replicated
  `stateStartTime` is the host's clock; that it lines up with the client world's step was not checked statically (the
  author relies on the same).

## The held item's kind
The held item id is the writer's own lookup key (`0x3af56d`). kiln.items' catalog is the server world's, so it is empty on a
client that joined a server (and for the first seconds of a hosted world); since 0.2.0-dev.33.22 Kiln then asks the client
world's own registry (the singleton `g38_items::ItemRegistry` through `content/ItemRegistryFind`) for the `ItemInfo`, as the
writer does itself (`0x3b4103` on 27410447, registry `[input + 0x3e70]`), and reads `equipment.slot`, `flags` and `debugName`
by name. A held item neither knows is asked again every 30 samples. Kiln classifies it by the same slot and flags
(`KilnItemInfo.equip_slot`, `ItemInfo +0x104`, `keen::EquipmentSlotType`): MeleeWeapon (1) is Melee, Tool (2) is Tool
(the axes, and also the fishing rods, instruments and the camera: the game's item table puts them in that slot,
launcher/src/editor/data/items.json), BuildTool (3) is Tool when the item is gear that digs (`KilnItemInfo.item_flags`
HasPIDE 0x2 and IsTerraformer 0x80: the pickaxes, docs/re/actionspeed-audit.md finding 2; the Construction Hammer,
blueprints and water containers share the slot and stay none; since 0.2.0-dev.31.34, before which a held pickaxe read
none), RangeWeapon (5) is Bow when `NetworkRangedWeapon` holds that item as a bow, or, while it holds another item, when
the item's name has "Bow" in it (bows and staffs share RangeWeapon; wands are MidRangeWeapon 4, docs/re/abilities.md).

## Kiln's own input state, and why the two input paths do not fight
- **kiln.ui's raw input** (`native/services/ui/input.cpp`, `input_own.cpp`): window messages and raw input records,
  before the game sees them; it keeps keys from the game while Kiln captures input and owns presses for subscribers
  (docs/re/input-ownership.md). Game input sits after the game's own mapping: a key kiln.ui kept or owned never reaches
  the digital word, so a mod reading `GameInput` never sees it, and a synthetic `Press` never goes through kiln.ui.
- **The gates** are kiln.ui's state, read at each client world Pre: `screen()` (`ui_state` PLAY, `hud_screen` 1 InGame,
  the play state's `+0x1cd8` that the writer itself reads), `status()` (`menu_open`, `capturing`), plus the foreground
  window of the process. kiln.ui has no focus field; the OS foreground is the same fact.

## The action bar's selection (since 0.2.0-dev.32.16)
How the game cycles its action bar (the hotbar), for kiln.client.game_input's `KILN_GAME_HOLD_ACTIONBAR` and
`ToolInputOptions.Hotbar` (sigdb `client.d/client-actionbar.json`, feature `client.actionbar_input`; read statically on
clients 26430625, 27054636, 27063612, 27093864, 27234833 and 27410447, `tools/sigport/tests/test_client_actionbar_input.py`).
The same on all six:

| | 26430625 | 27054636 | 27063612 | 27093864 | 27234833 | 27410447 |
|---|---|---|---|---|---|---|
| `ClientPlayerInput.clientOnlyPlayerInput.actionbarSelection` **[refl]** | 0x5a4 | 0x5ac | 0x5ac | 0x5ac | 0x5ac | 0x5ac |
| the input sample's client-only fill | `0x247270` | `0x249440` | `0x249440` | `0x249570` | `0x249570` | `0x249570` |
| the action-bar update (input action writer) | `0x3af670` | `0x3b3f70` | `0x3b3f70` | `0x3b40a0` | `0x3b4200` | `0x3b4200` |
| its read of the selection | `0x3af81e` | `0x3b4158` | `0x3b4158` | `0x3b4288` | `0x3b43e8` | `0x3b43e8` |

- **The sample.** Inside the local input writer, the input sample hands `&record.clientOnlyPlayerInput` to its client-only
  fill, which first zeroes `actionbarSelection` (`keen::ecs::SelectionInput`, 2 bytes: `isAbsolute`, then the signed
  `selection`), `inventoryStockSelection`, `songSelection` and `zoomInputDelta` (`xor eax, eax; mov [rcx], eax; mov
  [rcx + 4], ax; mov [rcx + 6], al`), then sets the selection from the game's mapped actions: previous and next slot (the
  mouse wheel in the default preset) add up as a relative step; a slot key sets an absolute slot. All of this is before
  kiln.client's observation point (`client/InputObserved`).
- **The update.** The client frame runs the input writer, then the input message, then the input action writer
  (`0x87a778`, `0x87a810`, `0x87a94d` on 26430625). The last reads exactly that field (`cmp byte [r14 + 0x5a4], 0`: absolute
  or relative; `add bl, [r14 + 0x5a5]`: the selection, wrapped in the page) and, when the slot changes, writes
  `data.actionbarSelectionAction` (`+0x64` the index, `+0x60` the version, the client world's step) for the server.
- **So** a zero written at the observation point is the game's own "no selection input this step", whatever the
  binding. kiln.client.game_input writes it only while a hold asks and the gate is open, and only when the field is not
  zero already. Since 0.2.0-dev.33.18 a play's `KILN_GAME_STEP_SELECT` writes a selection there for one sample, as the
  fill does: `isAbsolute` 1 and the slot for a slot key, 0 and the signed step for the wheel; the update clamps or wraps it.
- **The wheel's path.** The game's imports have `GetRawInputData` (and `DirectInput8Create`) but no `GetRawInputBuffer`,
  `GetAsyncKeyState`, `GetKeyState`, `GetKeyboardState` or `SetWindowsHookEx`; dinput's `GUID_SysMouse` bytes are in the
  image with no code reference a byte scan found (`out/k1-input/scripts/` of the shaper wave). The wheel therefore reaches
  the game as raw input records and window messages only, which kiln.ui edits before the game reads them
  (docs/re/input-ownership.md): a notch a `KeyInput` listener keeps never cycles the hotbar. The hold covers the slot keys,
  a pad, and a mixed raw record kiln.ui could not edit.

## The action bar's page (since 1.0.0)

The game's swap to the other bar (`ActionbarSwapPage`, Alt in the default preset) does **not** go through
`actionbarSelection`, so the hold above never stopped it. Read statically on client 27410447 (sigdb
`client.d/client-actionbar.json`, feature `client.actionbar_page`); `test_client_actionbar_input.py` says which of the
other clients resolve it.

- **The question.** The action-bar update (`0x3b4200`) asks, at `0x3b43ac` (`xor edx, edx; lea rcx, [r12 + 0x28]; call
  0x479e00`), whether its local action 0 fired: the global action `0x52` `ActionbarSwapPage` (locals 1 and 2 are
  `ActionbarPreviousSlot` and `ActionbarNextSlot`). The answer is "triggered and not consumed". If true, it submits the
  current slot minus 8, wrapped in 16 (`sub bl, 8; and bl, 0Fh`), and consumes the action (`0x479da0`). All of this is
  **before** the read of the selection at `0x3b43e8`.
- **Press or release** is the binding's own rule in the input mapper, not the update's: trigger type 0 is "down", 1 "let go
  after a short tap", 2 "held long enough", 3 "on release"; 1 and 3 stay true for 250 ms after the release. So the page can
  change on Alt's release (the older reading in docs/re/input-ownership.md).
- **The mapper.** `context + 0x18` points at it; the record of global action `i` is `mapper + 8 + i * 0x118` (0x8e
  actions), its keyboard/mouse block at `+0` and the controller's at `+0x88`, and in each block `+8` says a binding of
  this action is physically down.
- **What Kiln does.** One link on the `test al, al` after the call (`client/ActionbarPageQuery`), installed at the first
  action-bar hold. While a hold asks and the gate is open, the answer is no: the swap is not submitted. A press that was
  down (or firing) during the hold is **latched**: it stays without effect until the binding is up and the action has
  stopped firing, so a release after the hold's end changes nothing. A press that begins after the hold is the player's
  own: tap and release fire only while the key is up, so a new press ends what an older release still fires. Kiln writes only the answer's register, no game memory, and reads the
  mapper only while a hold asks or a latched press is not over. While the gate is closed (a menu, Kiln's UI, no focus)
  nothing is held and the page is the game's, like the slot keys.
- **Not a `GameAction`.** `GameAction` reads the record's digital input (`PlayerInputType`), which has no page bit; this
  action exists only in the input mapper.
- **Not checked in a real game yet**, nor on a controller.

## The ammunition's selection (since 0.2.0-dev.33.22)
How the game chooses the spell of a staff (its spell wheel and number keys), for a play's `KILN_GAME_STEP_SELECT_AMMO`
(`GameInputPlayer.SelectAmmo`, `StepAmmo`). RVAs are client 27410447's; static only. Checked on 27054636, 27063612,
27093864, 27234833 and 27410447 by `tools/sigport/tests/test_client_aim_input.py`.

- **One input for all ammunition.** The game calls it the inventory stock: `ClientPlayerInput.clientOnlyPlayerInput`
  `.inventoryStockSelection` (`keen::ecs::SelectionInput`, 0x5ae on those five builds: `isAbsolute`, then the signed
  `selection` at 0x5af) **[refl]**. Its stock types are Arrow 0, Spell 1, TerrainMaterial 2, two blueprint materials 3 and 4,
  OvergrowthMaterial 5 and FishingBait 6.
- **What it applies to.** The program `client_cycle_inventory_stock` (`0x2b7370`) sets the type from the item in hand (a staff
  is Spell, a bow Arrow, a fishing rod FishingBait, building items their materials) and whether it may cycle: for Arrow and
  Spell only while `NetworkRangedWeapon.currentState` is not `Holster`. **[dis]**
- **The sample.** The client-only fill (`0x249570`) zeroes the field; only while it may cycle does it add
  `AmmunitionSelectPrevious` / `AmmunitionSelectNext` as a relative step and `AmmunitionSelect0`..`7` as an absolute place.
  So the player's number keys choose a spell only while aiming. All before kiln.client's observation point. **[dis]**
- **The update.** The input action writer (`0x3b4200`) reads the field after the input message, at `0x3b45cf..0x3b46a6`:
  - an absolute place needs only a known type and a place inside the list, not that it may cycle;
  - a relative step also needs that it may cycle, and wraps in the list (`0x411760`).

  It takes the entry's item and `0x411590` writes it: `data.inventoryStockCycleAction` {version, `selectedItemId`} for Arrow,
  Spell and FishingBait, `buildingStockCycleAction` for the materials, and the client's own prediction. **[dis]**
- **So** the server gets an item id, not the place. The place is the entry's in the list as the game shows it, in the order
  the player sorts it by; it is not a fixed number of a spell. A place written at the observation point is what a number
  key gives while aiming.
- **The server's side:** "The server's side of a choice" below (since 0.2.0-dev.33.23).

## The ammunition's list (since 0.2.0-dev.33.23)
Which list the selection above reads, so that Kiln's copy of it (kiln.ui.ammo v2 `list`, Kiln.Ui `GameInput.Ammo`) has at
place `i` exactly the item `SelectAmmo(i)` picks. Client 27410447's RVAs; static only. Checked on every pinned client,
26404966 and 26430625 (neither has the selection input), 27054636, 27063612, 27093864, 27234833 and 27410447, by
`tools/sigport/tests/test_ammo_list.py` (26404966's sigdb holds no reflection: its code is checked, not its types).

- **Two selector states.** The player UI's update (`0x2bb458..0x2c1e18`) calls the selector's parent `0x4136f0` at
  `0x2c0119` with the first state at play + `0x14fd0` (`ui/ammo.groups`) and the second at play + `0x196b8`. No branch
  between `0x2c009e` and the call skips it: it runs at every HUD update. **[dis]**
- **One list per stock.** A state is seven lists of `0xa20` bytes (`ui/ammo.group_stride`; `0x648` on 26430625), one
  per stock type in the game's order (Arrow 0, Spell 1, TerrainMaterial 2, BlueprintMaterial_Default 3,
  BlueprintMaterial_Roof 4, OvergrowthMaterial 5, FishingBait 6), then the active list's byte at `7 * stride`
  (`ui/ammo.group_active`). A list: its rows' pointer at +0, the count at +8 (Kiln's `SelectorGroup`), 64 rows inline
  and more on the heap; a row is 24 bytes, the item first and the count at +0x10 (`SelectorRow`); the selected place at
  +0xa00 with its valid byte at +0xa08. **[dis]**
- **The parent.** It finds the item in hand's stock (a bow or a staff by its ammunition type through `0xeacd90`, other
  items by their equipment slot through the table at `0x4137a2`: slots `0xe..0x14` to stocks 0, 1, 6, 2, 3, 4, 5, else
  7 = none) and writes it into both states' active byte (`0x4137cc`, `0x4137d8`). Then it builds every list of the first
  state in full: `0x413a10` (`tools/MaterialSelector`) with currentOnly 0 (`0x4137e1`). Last the second state, the item
  in hand's list only: a copy of the first state's when it is a material list in the same mode, else `0x413a10` with
  currentOnly 1 (`0x4138fc`). **[dis]**
- **The selection reads the first state.** The input action writer (`0x3b4200`) takes the stock type from
  `ClientCycleInventoryStock.inventoryStockType` **[refl]** (`0x3b44cf`; 7 = none), multiplies it by the stride
  (`0x3b44e8`), and for an absolute place `i` tests `i` against the first state's count (`0x3b45fd`, play + groups +
  8), reads row `i`'s item from its rows (`0x3b461c..0x3b4628`) and gives it to `ui/AmmoPick` `0x411590` with the first
  state (`0x3b4698..0x3b46a6`). **[dis]**
- **What a pick sends.** `0x411590` by stock: Arrow, Spell and FishingBait write
  `ClientPlayerInputData.inventoryStockCycleAction` (+0x98 the version, +0x9c `selectedItemId`) **[refl]** and the
  list's pending item and version (+0xa14, +0xa18); the four materials write `buildingStockCycleAction` (+0xa0 the
  version, then one item per material at +0xa4, +0xa8, +0xac, +0xb0) **[refl]**. **[dis]**
- **So** Kiln's hook at the end of the full build (`selector_leave`, the builder's mid hook +0xa8a, the one kiln.ui.ammo's
  rows already use) copies the seven lists of the first state when currentOnly is 0, after Kiln's composed rows and the
  tools' filter: its place `i` is the row `SelectAmmo(i)` reads. It ignores the second state's builds. The list is
  built again at every update, so between Kiln's copy and the next input sample it can change (a list sorted by last use
  or amount, a stack used up): `play.SelectAmmoItem(ItemId)` finds the place when it is called.

## The server's side of a choice (since 0.2.0-dev.33.23)
What the server does with `inventoryStockCycleAction`, for Kiln.Items' `PlayerSelectingAmmoEvent`. Server 27410843's
RVAs; static only. Checked on every pinned server, 26404334, 26430253, 27054986, 27094742, 27235125 and 27410843, by
`tools/sigport/tests/test_ammo_list.py` (26404334's sigdb reflection names none of these types: its code is checked
against 26430253's, the same offsets and slot types).

- **The consumer** `0xb7f90` runs when `PlayerInput.fromClient.inventoryStockCycleAction`'s version (+0xa0: `fromClient`
  at +8 and the action at +0x98) differs from `ServerConsumedPlayerInput.consumedInventoryStockCycleAction` (+0x3c).
  **[refl]** **[dis]**
- **Only for a player ready for gameplay.** Its one caller is the program `player_control_action_sequence` (`0xca800`,
  the call at `0xcbabf`), which first tests the actor's effective state (`0x3c620`, `BaseActor.currentState` +0xbf8)
  for `StateFlag.IsReadyForGameplay` (50, `mov dl, 0x32` at `0xcbaa9`) and skips the consumer without it (`0xcbab2`).
  `actor_is_ready_for_gameplay` sets that flag only when the player's client says it is ready
  (`PlayerInput.fromClientIsReadyForGameplay`) and the terrain at the character is loaded (docs/re/player-state.md, "A
  character with no client"). So a spawned `1_Player` with no client never runs a choice: the version stays pending and
  the slot unchanged (the 33.23 end-phase lab on 7011a758c7: posted by Kiln, never equipped, never consumed). A lab uses a
  lab bot with `LabBots.SetReady` instead (mods/tests/ammo-select-test). Equipment changes (`changeEquipmentAction`) are
  another program, `equipment_actions`, which does not read `Actor` and runs for a spawned character too. **[dis]**
  **[refl]**
- **It reads the item** (`selectedItemId`, +0xa4; `0xb8016`), finds it (`0x94ceb0`; unknown: ignored) and takes its
  equipment slot type (`items/CfgInfo.equipSlot`, +0x104). `0x947b90` gives the slot of a slot type (Arrow `0xe`, Spell
  `0xf`, FishingBait `0x10`, TerrainMaterial `0x11`, BlueprintMaterial_Default `0x12`, BlueprintMaterial_Roof `0x13`,
  OvergrowthMaterial `0x14`) and `0x1b0b70` the stock of a slot (the same table as the client's parent); a stock of 7
  or more (every other slot type) is ignored (`0xb8051`). Then it equips a stack of the item (next point) into that
  slot, answers the client with `UiInventoryStockCycleEvent` {`playerEntityId`, `selectionResult`} **[refl]** and stores
  the version as consumed. **[dis]**
- **It equips only a stack the player carries** (since the 33.23 review). The item id is the client's, and the slot holds
  a place, not an item: `SlotSelection.equipment`'s slots are `InventorySlotId` {`entityId`, `slotIndex` +4} **[refl]**.
  The consumer passes the item as the sixth argument (`[rsp+0x28]`, `0xb80aa`) to `0x940e90` with the player's
  `InventorySetup` (`r8`, `0xb80a6`). That search **[dis]**:
  - answers 0x15 when `InventorySetup.isInitialized` (+0x53) is 0 (`0x940eaa`);
  - walks `linksEntities` (+0, 16 links, `0x940f15`, `0x940feb`) until an entity 0, and a link whose `linksCategories`
    byte (+0x40) is 5 (Virtual) through that entity's own setup (`0x940f25`, `0x940d70`), as kiln.items' read walks
    them (`native/services/items/engine.cpp` `walk`);
  - reads each linked `Inventory`'s eight `ItemStack`s (12 bytes: `id` +0, `data.count` +4) and stops at the first
    whose `id` is the item and whose count is not 0 (`0x941057`..`0x94106c`), answering 0 and that stack's
    `InventorySlotId` (`0x9410c4`); with none it answers 0x11 (`0x941081`). **[refl]** for every layout.

  Back in the consumer (`0xb8243`): with an answer of 0 and the found stack accepted by `0x1be630` it calls `0x1b80f0`
  with that `InventorySlotId` and the slot (the equip); otherwise it calls `0x1bcdf0` with a zero `InventorySlotId`
  (`0xb8275`, 8 zero bytes in `.rdata`), which reads the slot's current place (`0x948680`) and takes its unequip path.
  So a client that names an item its player does not have (or has none left of) never gets it equipped; static reading
  says the slot is cleared instead (the end-phase lab's AMMO-NOT-CARRIED checks what a slot holds after one). **[dis]**
  Kiln's `PlayerSelectingAmmoEvent.Carried` is the server's own count of the item in the same inventories (`Items.Read`
  of the player), so a handler can tell such a choice apart before the game runs it.
- **The server sees an item, not a place**, and nothing of the client's list or its order.
- **Materials** travel in `buildingStockCycleAction` (above), which this consumer does not read; it would still equip a
  material item sent in `inventoryStockCycleAction`, since the stock table covers them.
- **Kiln** maps `keen::EquipmentSlotType` names to `AmmoKinds` as this consumer maps them to stocks (the sigport test
  compares the two for every slot type), and cancels a choice as it does any held client action: Kiln.Players marks the
  version consumed before the game's programs run.
- **Not traced:** the consumer of `buildingStockCycleAction`, and what `0x1be630` refuses of a stack it found.

## Holds, taps and releases: the engine's input mapper (since 0.2.0-dev.33.18)
What a real key gives the digital word over time, for kiln.client.game_input's plays (`KILN_GAME_STEP_PRESS`, `_HOLD`,
`_RELEASE`; `GameInputPlayer`). Client 27410447, static only.

- **The fill.** The input sample's digital fill walks the `PlayerInputType` bits; for bits 0..13 each bit `b` is the
  engine's input action `b + 10` (`MainhandAction` 10, `_Tap` 11, `_Hold` 12, `_Release` 13, `ContextualAction` 15,
  `_Tap` 16, `_Hold` 17, `SpecialAbility` 19, `_Tap` 20, `_Hold` 21). Per bit: `0xec3a00` reads the action's active byte
  from the mapper (`0x249ce1`), `0x479df0` tests the bit in the record's consumed mask (`0x249cf1`; a consumed bit is
  cleared), then `bts`/`btr` on `[rsi + 0x3b0]` (`client/cpi.digital` 0x3b0 on this build; `0x249d05`, `0x249d16`).
  **[dis]**
- **The mapper's actions.** Per action a 0x118-byte record (keyboard and mouse at +0, the pad at +0x88: the trigger
  type, the held state, the press and release times, two bindings each). The event handler `0xee35f0` updates them and
  stores the trigger evaluator's answer `0xeb6ca0` as the action's active byte (`0xee381b`, `mov [rsi + 0x110], al`).
  **[dis]**
- **The four triggers** (`0xeb6ca0`): *pressed*, active while the input is down; *hold*, active while down once it has
  been down longer than the action's time; *tap*, active for 0.25 s (`0xee6b280` ns) after a release that came no later
  than the action's time after its press, unless the input is down again; *release*, active for 0.25 s after the input
  goes up, unless it is down again. Which action has which trigger comes from the game's input configuration, not the
  code; the names (`_Tap`, `_Hold`, `_Release`) say it. **[dis]**
- **The times** (`0xeb3510(action)`, called twice by the evaluator and by the hold progress `0xeb3660`): a byte table
  over the actions from 11 (`0xeb3574`, cases through the jump table `0xeb3560`, values at `0x1deca90..0x1decab0`):
  actions 11 and 12 (`MainhandAction_Tap`, `_Hold`) 250 ms, 18 250 ms, one case 1 s, every other action (16, 17
  `ContextualAction_Tap`, `_Hold`; 20, 21 `SpecialAbility_Tap`, `_Hold`) the default 600 ms. Kiln compiles 250 ms and
  600 ms in (`client_game_input.h` `kMainhandTimeNs`, `kContextualTimeNs`); the sigport test finds the getter by its
  shape on each client and checks those six actions' times there. **[dis]**
- **The consumed mask.** The client's predicted programs mark families of bits used up (`0x47fcb0`: 5-7, 9-11, 0x20 and
  0x25, 0x34 and 0x35), and the fill then keeps them clear while the key stays down (a held jump does not jump again).
  Kiln writes after the fill and does not read that mask (the same as `GameInputSample.Press` since 0.2.0-dev.31.30).
  **[dis]**

So a play gives, per action: its down bits while down; its hold bits once down longer than the time; at the up sample
its release bits, and its tap bits when it was down no longer than the time. The mapper keeps tap and release up for
0.25 s unless the game uses them; a play keeps them for that one up sample (the input message of the next step already
has them, and a long tail would retrigger past a consumed mask Kiln does not read).

## The movement stick (since 0.2.0-dev.33.18)
For a play's direction (`KILN_GAME_STEP_STICK`; `GameInputPlayer.Press(action, direction)`, a dodge that way). sigdb
`client.d/client-movement.json`, feature `client.movement_input`.

- **Where.** `keen::ecs::ClientPlayerInput.data` (+0) `keen::ecs::ClientPlayerInputData.movementStick`
  (`keen::float2`, x right, y forward: 0x2b8 on 27054636 and later) **[refl]**. The digital fill (`client/InputDigital`,
  `0x249ad0` on 27410447) adds the mapped movement keys (a normalized 2D vector) and the pad's stick, then stores y first
  and x next: `addss xmm1, xmm7; addss xmm0, xmm7; movss [rsi + 0x2bc], xmm1; movss [rsi + 0x2b8], xmm0`
  (`F3 0F 58 CF F3 0F 58 C7 F3 0F 11 8E {y} F3 0F 11 86 {x}`, at `0x249e8e` on 27054636 and 27063612, `0x249fbe` on
  27093864, 27234833 and 27410447). All before kiln.client's observation point. **[dis]**
- **So** a stick written at the observation point is what the input message copies for that step (the 952-byte copy of
  `ClientPlayerInputData`), whatever the player bound; the server turns it into the character's move input
  (`ActorInput.desiredLocalMoveInput` x, 0, y). Kiln writes it only while a play's step with a direction keeps its action
  down, reads the game's own value first, and the message guard puts that value back after a skipped writer step.
- **Client 26430625** stores it another way (the pattern does not match): no play stick there (row
  `client.game_input_stick` off, `symbol-missing`).
- The offset is captured from the x store and checked against the reflection (`data` + `movementStick`, 8 bytes) at the
  first use.

## Aiming (since 0.2.0-dev.33.22)
For `SecondaryAttack` (kiln#359). RVAs are client 27410447's. The weapon step, both candidates, the camera's decision, the
toggle and fire rules, the state machine and the message's packer are the same, instruction for instruction, on 27054636,
27063612, 27093864 and 27234833; the preset, the toggle fill and the turn at `0x480080` were compared only at their start.
The fields have the same offsets on all five (`tools/sigport/tests/test_client_aim_input.py`). Static only.

- **What the right mouse button writes.** The default keyboard and mouse preset (`0xeb5f20`) binds it to `Block` (30) and
  `CancelAction` (13). `RangedCombatArm` (51 there) is Q, and a controller's trigger. So a real right click never sets the
  bit Kiln wrote. **[dis]**
- **Who reads it.** The ranged weapon step `0x47d120` (program `server_player_ranged_weapon`) asks two candidates which
  item to aim:
  - `0x47c3c0`, by `Block`: only when the input's `inputMode` is `KeyboardMouse` (0); it takes the item in hand and wants
    its equipment slot (`ItemInfo +0x104`) to be `MidRangeWeapon` (4: wands, throwables) or `RangeWeapon` (5: bows, staffs).
  - `0x47b720`, by `RangedCombatArm`: in both modes; refused with a fishing rod in hand (`ItemInfo +0xcc` is 5); it takes
    the main hand's item only when that is a `RangeWeapon`, else the item in the ranged equipment slot.

  So **a wand in hand is never aimed by `RangedCombatArm`**: it draws the ranged slot's item instead, or nothing. With both
  bits set, `RangedCombatArm`'s candidate wins. **[dis]**
- **What follows from it.** The step's result is the state machine's aim input (`0x47e840`): `Holster` goes to `Aim`, and
  back when it ends. The aim camera's decision `0x47e100` is the same rule again (ranged, and `RangedCombatArm`, or `Block`
  with keyboard and mouse). Both read the input the message carried, so a bit in the record is enough; nothing reads the
  mapper or the mouse. **[dis]**
- **How long.** The bit is needed at every sample the aim should last; one sample enters `Aim`. **[dis]**
- **From the record to the step.** The message copies the digital word (packer `0x3b0570`) and `toggleConfig`,
  `doubleInputBindings` and `inputMode` (`0x3add06..0x3add37`) from the record after kiln.client's observation point; the
  receiving side unpacks them (`0x4a81a0`, `0x4a7010`) and turns the word into the inputs in use (`0x2eedf0`, `0x480080`).
  **[dis]**
- **Toggles.** That turn's rule is `0xea5b90`: an input named in `toggleConfig.configuredAsToggle` flips at each press and stays;
  any other is as held. So with the aim set to toggle, no release ends an aim a press started. The sample rebuilds
  `toggleConfig` (`0x247f50`) and `inputMode` (`0x3b6c21`) before the observation point every time, so a bit cleared there
  counts for that step only. **[dis]**
- **`CancelAction`** is not written: it only consumes the two aim inputs (`0x2e1553`). **[dis]**
- **The cast.** A staff fires only in `AimAndCharge`, once `elapsed >= chargeDuration`, with the fire input still down
  (`0x47a810`). `RangedCombatShoot` for two samples never reaches it. **[dis]**
- **Not explained.** For a staff or bow in hand every step above takes `RangedCombatArm` too, so this reading does not say
  why a held `RangedCombatArm` did not aim the staff in kiln#359.
- **Fields.** `keen::ecs::ClientPlayerInput.toggleConfig` (0x5a0, 8 bytes) and `.inputMode` (0x5a9, 1 byte:
  `keen::InputMode` `KeyboardMouse` 0, `Gamepad` 1) on those five builds, read by name at the first use. **[refl]**

## The writer while the window is unfocused (since 0.2.0-dev.33.18)
For `KILN_GAME_INPUT_WHILE_UNFOCUSED` (`GameInputOptions.WhileUnfocused`): does the game still run its input writer,
and so Kiln's observation, at each step while its window is not in front? Client 27410447, static only.

- **The writer has no focus test.** The client frame's call site `0x879e40` calls the writer `0x3b3ed0` unless
  `0x105f920([this + 0x78])` says input is blocked (then `0xed57a0`, which resets the mapper's 0x118-byte action
  records, instead). The writer returns early only without a local player (`[rcx + 0x65c]` 0) or without its record, and
  otherwise reaches kiln.client's observation point (`0x3b40ef` on this build) every time. **[dis]**
- **The blocked test is the UI's, not focus.** `0x105f920` (`0x1037b60` on 26430625) is `[rcx + 0x1e8] != 0`, or one
  slot's `+0x10` and `+0x14` both set; those fields are kept by `0x1060f90` (it checks the UI's input handles through
  `0x1060eb0`, 0x590-byte records), called from the application update `0x1061300`: a UI layer that captures input.
  **[dis]**
- **The game's own focus test is on its devices.** `GetForegroundWindow` (import `0x13ffa10`) is called at `0xfc73c0`
  and `0xfc7440`; the event pump `0x913590` compares the window `0xfc73b0` returns (`0x9136cc`) with its own and stores
  "the window is in front" in the application's byte `+0x220f1` (`0x9136dc`), which `0x9151e6` and `0x914b20` read to switch the raw device input on or off (`0x109ccf0`) when the
  setting byte `+0x21fa8` is set. So unfocused, the keyboard, mouse and pad stop reaching the mapper (with that
  setting); the writer still samples. **[dis]**
- **The fill's own "no input" case** (`0x249ad0`: the mapper byte `+0xae72` is 1, `0xec61e0`) zeroes the digital word,
  the analog values and the stick and returns, before the observation point: Kiln's writes come after it. **[dis]**

So, read from the code: unfocused, the writer runs each client world step and what a `WhileUnfocused` play writes is
what the input message sends. Not looked at: how often the game steps its client world while in the background (its
frame pacing there; a background frame cap would mean fewer samples), and nothing of this was seen in a game.

## What was not checked
- The server programs that consume each bit (the light/heavy attack decision) were not traced; the press pattern is the
  author's, whose hold-to-repeat predates Kiln's API.
- `0x1037b60`'s blocked condition (`[rcx + 0x1e8]` or one slot's `+0x10`/`+0x14`) was followed on 27410447 only as far
  as `0x1060f90` (the UI's input handles; "The writer while the window is unfocused"), not to what sets the handles.
- The action bar's selection (above) was read statically only: that the game's slot keys and a pad also go through that
  field, and that a zero there leaves the HUD's selected slot alone, are read from the code, not seen.
- Plays (since 0.2.0-dev.33.18), static only: that the game's light/heavy attack, interact hold and weapon special
  decisions read the tap/hold/release bits as the mapper's trigger rules suggest; that a one-sample tap or release tail
  is enough where the mapper keeps them for 0.25 s; that the consumed mask Kiln does not read never makes a played bit
  behave differently from a real key; that the dodge takes its direction from the movement stick at the evade sample; and
  that the writer runs every step while the window is unfocused (read from the code, above; not seen, nor how often the
  game steps in the background).
- The aim (since 0.2.0-dev.33.22), static only: that `Block` written by Kiln aims a staff, a bow and a wand with the
  crosshair and the camera as the right mouse button does, and that a cast follows a held `PrimaryAttack`.
- The ammunition's selection (since 0.2.0-dev.33.22), static only: that a place Kiln writes changes the spell shown and the
  one the server casts, and that an absolute place works with the staff lowered, as the update's code says.
- The ammunition's list and the server's side (since 0.2.0-dev.33.23), static only: that Kiln's copy at the full build's
  end matches the HUD row for row in a game (the native fixture tests copy fixture memory), that a canceled choice
  leaves the slot as it was, and that a choice of an item the player does not carry equips nothing (and clears the slot).
  The server half is the end-phase lab of the 33.23 train.
- Nothing here ran in a game.
