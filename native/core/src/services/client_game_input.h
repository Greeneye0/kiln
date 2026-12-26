// SPDX-License-Identifier: MIT
// kiln.client.game_input: the local player's game actions at the game's own input writer (abi/services/
// kiln_client_game_input.h, docs/kiln/services/client.md "Game input"). This part has no game in it: the action bits,
// the decode and the write, the gates' rule, the held item's kind and the bow's draw, the sample store, the subscriber
// and repeat lists and their dispatch, v3's plays (their steps, the game mapper's hold, tap and release bits, the stick,
// the action bar's and the ammunition's selection, the results), the stale press guard, and the lazy installer's state.
// The hooks and the service table are client_game_input_service.cpp's; host tests:
// native/core/tests/client_game_input_test.cpp.
//
// The game side (docs/re/game-input.md, client 26430625): the local input writer 0x3af340 fills the local player's
// keen::ecs::ClientPlayerInput once per client world step on the main thread; kiln.client's observation (client_input.h,
// client/InputObserved) sees it right after digitalInput and the camera are written, and hands the visit here
// (observe). The input message 0x3a8970 copies the record next; its link (client/InputMessageCopy) calls message() right
// before that copy.
//
// Threads. observe() and message() run on the game's main thread (the client frame) and session_ended() there too; they
// allocate nothing and wait for no mod thread longer than a bounded spin (a dispatch that cannot get the list skips its
// subscribers for that sample: stats().skipped). publish_gate() and client_step() come from the client world's Pre (the
// main thread).
// last, subscribe, repeat, hold, subscribe2, play, play_step, unsubscribe and owner_gone: any thread. A play's done
// callbacks run under the list's lock (so unsubscribe returns only after its last one), with the list marked as this
// thread's (a play_step or unsubscribe from inside one only touches the list, as from inside a subscriber).
#pragma once
#include <cstddef>
#include <cstdint>
#include <string>

#include "services/kiln_client_game_input.h"
#include "services/kiln_hooks.h"
#include "services/kiln_types.h"

namespace kiln::game_input {

constexpr uint32_t kMaxSubscriptions = 64;
constexpr uint8_t kSlotMelee = 1;   // keen::EquipmentSlotType MeleeWeapon
constexpr uint8_t kSlotTool = 2;    // Tool (axes, but also the fishing rods, instruments and the camera)
constexpr uint8_t kSlotBuildTool = 3;  // BuildTool: pickaxes, but also the Construction Hammer, blueprints, water containers
constexpr uint8_t kSlotMidRange = 4;  // MidRangeWeapon (wands, throwables)
constexpr uint8_t kSlotRanged = 5;  // RangeWeapon (bows and staffs; wands are MidRangeWeapon 4)
// keen::ItemFlag bits (KilnItemInfo.item_flags): a BuildTool item is a tool when it is gear that digs (HasPIDE and
// IsTerraformer: pickaxes), as kiln.combat.speed classifies it (native/services/combat/speed_core.h item_kind_of)
constexpr uint32_t kFlagHasPide = 1u << 1, kFlagTerraformer = 1u << 7;
constexpr uint8_t kHudInGame = 1;   // keen::HudScreenType InGame
constexpr uint8_t kRangedAimAndCharge = 2;  // keen::ranged_weapon::State AimAndCharge
constexpr uint8_t kWeaponBow = 0;           // keen::ranged_weapon::WeaponType Bow

// The build's PlayerInputType bit numbers (by name from its reflection: resolve_bits), 0..63 each; kNoBit: an optional name
// this build does not have (only the action it belongs to has no bits).
constexpr uint8_t kNoBit = 0xff;  // kiln-game-value: not a game value: Kiln's marker for "this build has no such bit" (real bits are 0..63)
struct Bits {
    uint8_t mainhand, mainhand_tap, mainhand_hold, mainhand_release;
    uint8_t contextual, contextual_tap, contextual_hold;
    uint8_t block, evade, jump;
    uint8_t ranged_arm, ranged_shoot, ranged_shoot_tap;
    uint8_t sneak;  // since 0.2.0-dev.32.37 (positional initializers of the older fields stay as they were)
    uint8_t sprint;  // since 0.2.0-dev.33.4 (last, for the same reason)
    // since 0.2.0-dev.33.18, optional (kNoBit: KILN_GAME_ACTION_SPECIAL has no bits on the build): SpecialAbility, _Tap, _Hold
    uint8_t special = kNoBit, special_tap = kNoBit, special_hold = kNoBit;
    // since 0.2.0-dev.33.22, optional, for SECONDARY_ATTACK's aim: ClientPlayerInput's inputMode (keen::InputMode, 1 byte) and
    // toggleConfig.configuredAsToggle (one bit per PlayerInputType) as offsets in the record (0: not on this build), and
    // InputMode's KeyboardMouse
    uint32_t input_mode = 0, toggles = 0;
    uint8_t keyboard_mouse = kNoBit;
    // since 0.2.0-dev.33.22, optional, for KILN_GAME_STEP_SELECT_AMMO: ClientPlayerInput's
    // clientOnlyPlayerInput.inventoryStockSelection (keen::ecs::SelectionInput, 2 bytes) as an offset (0: not on this build)
    uint32_t ammo = 0;
    // since 1.0, optional: Glider (KILN_GAME_ACTION_GLIDE; kNoBit: the action has no bits)
    uint8_t glider = kNoBit;
};

// The game's input mapper times (docs/re/game-input.md "Holds, taps and releases"; client 27410447 0xeb3510, the same
// numbers on every supported client: tools/sigport/tests/test_client_play_input.py): a Hold trigger is active while the key
// has been down longer than its time, a Tap trigger at the key's release when it was down no longer than its time.
constexpr int64_t kMainhandTimeNs = 250'000'000;    // MainhandAction_Tap, MainhandAction_Hold
constexpr int64_t kContextualTimeNs = 600'000'000;  // ContextualAction_Tap/_Hold, SpecialAbility_Tap/_Hold (the default)

// Where the bound build keeps what observe reads, and the action masks.
struct Layout {
    uint64_t down[KILN_GAME_ACTION_COUNT];    // bits that mean the action's input is held
    uint64_t family[KILN_GAME_ACTION_COUNT];  // every bit the game derives from that input (down included)
    uint32_t digital;  // ClientPlayerInput.data.digitalInput (client/cpi.digital)
    uint32_t play;     // the input object's play state pointer (client/input.play)
    uint32_t held;     // the play state's held item id (client/play.held_item)
    uint32_t step;     // the client world's step counter (client/input.step)
    uint32_t period;   // the client world's step period, keen::Time (client/world.period)
    // ClientPlayerInput.clientOnlyPlayerInput.actionbarSelection (keen::ecs::SelectionInput, 2 bytes), the action bar's
    // selection input KILN_GAME_HOLD_ACTIONBAR zeroes (sigdb client.actionbar_input, checked against the reflection at the
    // first use: actionbar_layout); 0 = not on this build (only that hold is refused)
    uint32_t actionbar;
    // v3 plays: what the game's input mapper adds to a real key of each action (make_layout)
    uint64_t hold_bits[KILN_GAME_ACTION_COUNT];  // set while it has been down longer than hold_ns
    uint64_t tap_bits[KILN_GAME_ACTION_COUNT];   // set at the up sample of a press down no longer than tap_ns
    uint64_t up_bits[KILN_GAME_ACTION_COUNT];    // set at the up sample (Release triggers)
    int64_t hold_ns[KILN_GAME_ACTION_COUNT];
    int64_t tap_ns[KILN_GAME_ACTION_COUNT];
    // ClientPlayerInput.data.movementStick (keen::float2: x, y), KILN_GAME_STEP_STICK's field (sigdb client.movement_input,
    // checked against the reflection at the first use: stick_layout); 0 = not on this build (only the stick is refused)
    uint32_t stick;
    // SECONDARY_ATTACK's aim (Bits' last ones; aim_layout): 0 = not on this build (it stays RangedCombatArm; a play's aim
    // follows the player's toggle setting)
    uint32_t input_mode, toggles;
    uint8_t keyboard_mouse;
    uint32_t ammo;  // KILN_GAME_STEP_SELECT_AMMO's field (Bits::ammo); 0 = not on this build (only that step is refused)
};
// SECONDARY_ATTACK is the game's aim, and which input aims depends on the sample (docs/re/game-input.md "Aiming"). With
// keyboard and mouse and a bow, a staff or a wand in hand the game aims that item by Block, the right mouse button's bit:
// `block_aims`, the layout whose SECONDARY_ATTACK presses Block (its family keeps RangedCombatArm, the game's other aim
// key). Otherwise (a controller, anything else in hand) it is RangedCombatArm: the layout as it is.
Layout aim_layout(const Layout& l, bool block_aims);
// SECONDARY_BUTTON is the button itself, not what the item does with it: RangedCombatArm in the layout as it is (the pad's
// trigger), Block with keyboard and mouse (`keyboard`: the right mouse button's bit). `item_aims` as aim_layout's, which
// only counts with keyboard and mouse.
Layout sample_layout(const Layout& l, bool keyboard, bool item_aims);
// The actions held in `word` for a sample with layout `l` (sample_layout of `base`): every aim input counts for
// SECONDARY_ATTACK (base's and l's), SECONDARY_BUTTON only the sample's own device.
uint32_t held_actions(const Layout& base, const Layout& l, uint64_t word);
// The action-bar hold's offset: the sigdb capture of the selection (`selection`) and of its value byte (`value`, the
// writer's second read), checked against the build's reflection (`reflected`: clientOnlyPlayerInput + actionbarSelection,
// `size` its type's size, `record` the ClientPlayerInput's size). The offset, or 0 with *why set.
uint32_t actionbar_layout(int64_t selection, int64_t value, uint64_t reflected, uint32_t size, uint32_t record,
                          const char** why);
// The movement stick's offset: the sigdb captures of its x and y stores (`x`, `y`: x + 4), checked against the build's
// reflection (`reflected`: data + movementStick, `size` its keen::float2's size, `record` the ClientPlayerInput's size).
// The offset, or 0 with *why set.
uint32_t stick_layout(int64_t x, int64_t y, uint64_t reflected, uint32_t size, uint32_t record, const char** why);
// The masks from the bit numbers (docs: kiln_client_game_input.h, "The actions" and "Plays"). False: a required number
// above 63 (an optional one at kNoBit leaves its action without bits).
bool make_layout(const Bits& bits, Layout* out);
// The bit numbers of the build's keen::ecs::PlayerInputType by name (kiln.types, `types` null: not loaded;
// kiln_game_enum.hpp), never compiled in: game update 27054636 inserted BuildingModeFlyHorizonLock at 40 (RangedCombatArm,
// RangedCombatShoot, RangedCombatShoot_Tap 50-52 -> 51-53). False when kiln.types is missing or a name is not on this
// build; *missing names those. The optional names (Bits' last ones) never fail it: absent, they stay kNoBit.
bool resolve_bits(const KilnTypesApi* types, Bits* out, std::string* missing);

uint32_t decode(const Layout& l, uint64_t digital);  // the actions held in a digitalInput word
// The word with `release`'s families cleared, then `press`'s families cleared and their down bits set.
uint64_t apply(const Layout& l, uint64_t digital, uint32_t press, uint32_t release);

// keen::Time as the game computes it: INT64_MAX and INT64_MIN are +- infinity. The client world's time (0x9bd9a0):
// step 0 gives 0, an infinite period itself, else step * period. elapsed (0x25c1e0): now - start with the infinities.
int64_t world_time(uint32_t step, int64_t period);
int64_t elapsed(int64_t now, int64_t start);

// The facts the gates are made of (client_game_input_service.cpp reads them from kiln.ui and the window at each
// client world Pre).
struct GateFacts {
    bool known;    // kiln.ui's screen state is there (kiln-ui.dll and its feature ui.screens)
    bool playing;  // in a world, the game's UI state PLAY
    uint8_t hud;   // keen::HudScreenType
    bool kiln_ui;  // Kiln's menu shows or a Kiln window captures input
    bool focused;  // the game window is the foreground window
};
uint32_t gate_reason(const GateFacts& f);  // KILN_GAME_INPUT_GATE_*
void publish_gate(const GateFacts& f);     // the gate the next samples use
// At each client world Pre, on the main thread, whether or not the game's writer samples a player: a play's step that
// waited a second for the session's first sample ends REFUSED NO_PLAYER, through its done.
void client_step();
uint32_t gate();                           // the gate now

// keen::ecs::NetworkRangedWeapon of the local player, the fields Kiln reads.
struct Ranged {
    bool present;
    uint8_t state;        // currentState
    uint8_t weapon_type;  // weaponParameters.weaponType
    int64_t charge;       // weaponParameters.chargeDuration (keen::Time)
    int64_t start;        // stateStartTime
    uint32_t item;        // weaponInstance.itemId
};
// One item: from kiln.items' catalog, or from the client world's item registry (item_facts) when that does not know it.
struct ItemFacts {
    bool found;
    uint8_t equip_slot;  // keen::EquipmentSlotType
    bool bow_name;       // its name has "Bow" in it
    uint32_t item_flags; // keen::ItemFlag bits
};
// keen::ItemInfo as item_facts reads it, by name from the build's reflection (kiln.types): offsets in the struct. All 0 when
// one of them is not there as Kiln reads it (no facts from an ItemInfo then).
struct ItemLayout {
    uint32_t slot = 0;   // equipment.slot (keen::EquipmentSlotType, 1 byte)
    uint32_t flags = 0;  // flags (4 bytes)
    uint32_t name = 0;   // debugName (keen::BlobString: i32 offset from the field itself, u32 length)
};
ItemLayout item_layout(const KilnTypesApi* types);
// The facts of the ItemInfo at `info`; false when it could not be read.
bool item_facts(const ItemLayout& l, uintptr_t info, bool (*read)(void* dst, uintptr_t src, size_t n), ItemFacts* out);
bool names_bow(const char* name, size_t len);  // ItemFacts.bow_name of an item's debug name
int32_t held_kind(uint32_t held_item, const ItemFacts& item, const Ranged& ranged);  // KILN_GAME_HELD_*
bool bow_drawn(int32_t kind, uint32_t held_item, const Ranged& ranged, int64_t now);

// Repeat timing: one repeat's state across samples.
enum class Phase : uint8_t { Idle, Pressed, Waiting };
enum class Step : uint8_t { None, Press, Release };
struct RepeatState {
    Phase phase = Phase::Idle;
    uint64_t pressed_at_ms = 0;
};
// One sample: inactive (cond false or gate closed) writes nothing and starts over; else a press, then releases until
// interval_ms after that press, then a press again.
Step repeat_step(RepeatState& s, bool active, uint64_t now_ms, uint32_t interval_ms);

// The game's memory and the calls observe needs (the service gives guarded ones; tests give fakes).
struct Game {
    bool (*read)(void* dst, uintptr_t src, size_t n);
    bool (*write)(uintptr_t dst, const void* src, size_t n);
    bool (*ranged)(uintptr_t world, KilnEntity entity, Ranged* out);  // false: none (or it could not be read)
    bool (*item)(uint32_t id, ItemFacts* out);                        // false: nothing here knows it (asked again later)
    // A subscriber's or a condition's call under a structured-exception guard: false when it faulted.
    bool (*call)(KilnGameInputFn fn, KilnGameInputSample* sample, void* user);
    bool (*call_cond)(KilnGameInputCondFn fn, const KilnGameInputSample* sample, void* user, bool* out);
    // since 1.0, a tap or hold's decision, as call (nullptr in a test: called as it is)
    bool (*call_decided)(KilnGameInputTapHoldFn fn, uint32_t decision, const KilnGameInputSample* sample, void* user) = nullptr;
};

// One visit of kiln.client's observation to the local player's record.
struct Observation {
    uintptr_t record;  // the ClientPlayerInput
    uintptr_t input;   // the client game's input object (the writer's rbp)
    uintptr_t world;   // the client world
    KilnEntity entity;
    uint32_t session;  // the client session
    uint32_t version;  // the step the game stamps this input with
};
void observe(const Observation& o, const Game& g);
// The input message's link, before it copies the record: r13 = record, edi = entity, `step` = the message's step (read
// from the build's step register: step_register, step_of).
void message(uintptr_t record, KilnEntity entity, uint32_t step, uint32_t live_session, const Game& g);
// The input message's step register, per build: `modrm` is the ModRM byte of its `cmp r?d, [slot + 0xc]` early return
// (sigdb client/msg.step_modrm; the REX 45 before it, REX.R and REX.B, is pinned by every strategy, so the register is
// r8..r15 = 8 + ModRM.reg). r14d on 26430625, r12d on 27054636 (where r14 holds the input object). False when the byte is
// not a [base + disp8] operand (mod 01) or not a byte.
bool step_register(int64_t modrm, uint32_t* reg);
// The low dword of x86 register `reg` (8..15 = r8..r15) at a mid link; 0 for any other number.
uint32_t step_of(const KilnRegisters& r, uint32_t reg);
// The client world's STOPPING: no sample of that session is given again; repeats and the guard start over.
void session_ended(uint32_t session);

// The facts the members check (client_game_input_service.cpp).
struct Env {
    bool client_side;
    bool hooks;
    uint32_t live_session;  // the live client session, 0 = none
    bool (*owner_alive)(KilnOwner);  // nullptr: every owner is
};
KilnResult last(const Env& env, KilnGameInputSample* out, uint32_t* out_reason);
KilnResult subscribe(const Env& env, KilnOwner owner, KilnGameInputFn fn, void* user, KilnHandle* out);
KilnResult repeat(const Env& env, KilnOwner owner, uint32_t action, uint32_t interval_ms, KilnGameInputCondFn cond,
                  void* user, KilnHandle* out);
// v2: a hold (kiln_client_game_input.h "Holds"). ACTIONBAR needs the action-bar offset (Layout.actionbar) once bound;
// before the first use it is refused while actionbar_usable() says no.
KilnResult hold(const Env& env, KilnOwner owner, const KilnGameInputHold* hold, KilnHandle* out);
// v3: subscribe with flags (KILN_GAME_INPUT_WHILE_UNFOCUSED), a play and its steps (kiln_client_game_input.h "Plays").
KilnResult subscribe2(const Env& env, KilnOwner owner, uint32_t flags, KilnGameInputFn fn, void* user, KilnHandle* out);
KilnResult play(const Env& env, KilnOwner owner, uint32_t flags, KilnGameInputDoneFn done, KilnHandle* out);
KilnResult play_step(const Env& env, KilnHandle play, const KilnGameInputStep* step, void* user,
                     KilnGameInputResult* out_now);
// v4: the actions the play keeps down as of its last sample (its channels; kiln_client_game_input.h play_held).
KilnResult play_held(const Env& env, KilnHandle play, uint32_t* out_down);
// v5: the actions down in the input the game goes on with at the newest step (kiln_client_game_input.h held_in_game).
KilnResult held_in_game(const Env& env, uint32_t* out_held);
// since 1.0: the movement input at the newest sample, and a tap or hold (kiln_client_game_input.h).
KilnResult movement(const Env& env, KilnGameInputMovement* out);
KilnResult tap_or_hold(const Env& env, KilnOwner owner, const KilnGameInputTapHold* cfg, KilnGameInputCondFn cond,
                       KilnGameInputTapHoldFn decided, void* user, KilnHandle* out);
// kiln.ui.input's movement share at this client world step (the service's Pre); on false: the player's own input.
void publish_movement_share(bool on, float x, float y);
// A play's done callback under a structured-exception guard (the service's; nullptr: called directly, the host tests):
// false when it faulted (that play ends without further calls).
using DoneGuard = bool (*)(KilnGameInputDoneFn fn, const KilnGameInputResult* result, void* user);
void set_done_guard(DoneGuard guard);
KilnResult unsubscribe(KilnHandle handle);
void owner_gone(KilnOwner owner);  // a revoked owner: its subscriptions end

// The lazy installer, as kiln.client.crosshair's (client_crosshair.h): the service gives one at its start; the first
// last, subscribe or repeat that passes its own checks calls it, once at a time. Again (nothing written, threads that
// could not be checked) lets a later call try again, at least kInstallRetryNs later and up to kInstallAttempts in all;
// meanwhile last answers NO_SAMPLE and subscribe/repeat UNAVAILABLE. Anything else, or the last attempt, is final.
enum class Install { Bound, Again, Failed };
constexpr uint32_t kInstallAttempts = 3;
constexpr int64_t kInstallRetryNs = 1'000'000'000;
using Installer = Install (*)(Layout* layout, const char** why);
void set_installer(Installer install);  // nullptr: none; clears install_failed()
void unbound_reason(const char* why);   // usable()'s reason while there is neither installer nor binding (static string)
bool usable(const char** why, bool* installed);
// The action-bar hold (row client.actionbar_hold): game input usable and the action-bar offset ready (sigdb, before the
// first use) or checked (after it). The service sets the reason before the first use (actionbar_unbound: nullptr = ready
// here); the first use's reflection check may turn it off (the installer's Layout.actionbar 0, actionbar_refused).
bool actionbar_usable(const char** why);
void actionbar_unbound(const char* why);  // static string; nullptr: the sigdb part is ready (checked at the first use)
void actionbar_refused(const char* why);  // static string: the first use's check failed (installer, under its mutex)
// The play stick (row client.game_input_stick), as the action-bar hold: game input usable and the stick's offset ready
// (sigdb client.movement_input, before the first use) or checked (Layout.stick, after it).
bool stick_usable(const char** why);
void stick_unbound(const char* why);  // static string; nullptr: the sigdb part is ready (checked at the first use)
void stick_refused(const char* why);  // static string: the first use's check failed
bool install_failed();
uint64_t generation();  // grows at every change of usable()'s answer (kiln.caps' row client.game_input)

// ---- the action bar's page swap (sigdb client.actionbar_page; docs/re/game-input.md "The action bar's page") ----
// The swap is not a selection input, so the zero above does not reach it: before it reads the selection, the game's
// action-bar update asks its own action list for the swap's action and, when that fired, submits the other page's slot.
// A binding fires at the press or up to 250 ms after the release, by its own rule. So a hold answers that question:
// while a hold asks for the action bar the swap does not happen, and a binding that was down during the hold stays
// without effect until it is up again and its action has stopped firing. A press that starts after the hold is the
// player's own. No game memory is written.

// Where a build keeps "a binding of the swap's action is down": the update's context holds the input mapper, whose
// record of each action has a keyboard and mouse block and then a controller block.
struct SwapLayout {
    uint32_t mapper;  // the update's context: the input mapper
    uint32_t first;   // the mapper: the first action's record
    uint32_t stride;  // one record
    uint32_t pad;     // a record: the controller's block (the keyboard and mouse's is at 0)
    uint32_t down;    // a block: the "a binding is down" byte
    uint32_t action;  // the game's number of ActionbarSwapPage
};
// The sigdb captures (client.actionbar_page) checked against each other; false with *why (a static string) set.
bool swap_layout(int64_t mapper, int64_t first, int64_t stride, int64_t pad, int64_t down, int64_t action, int64_t count,
                 SwapLayout* out, const char** why);
void set_swap_layout(const SwapLayout& l);  // before the hook goes in
// The game's question about the swap's action, `fired` its own answer: what the game goes on with. `context` is the
// update's. The game client's thread; reads the game only while a hold asks or a press from one is not over.
bool swap_query(uintptr_t context, bool fired, const Game& g);
// The hook's installer, as the producer's: the first action-bar hold calls it (and again after Again). Without one, or
// where it fails, a hold still holds the selection; the page can change.
using SwapInstaller = Install (*)(const char** why);
void set_swap_installer(SwapInstaller install);  // nullptr: none
void swap_unbound(const char* why);              // static string; nullptr: the sigdb part is ready
// The row client.actionbar_page_hold: ready (hooked at the first action-bar hold) or hooked; else *why.
bool swap_usable(const char** why, bool* hooked);

struct Stats {
    uint64_t samples;     // samples published
    uint64_t writes;      // samples whose digitalInput Kiln changed
    uint64_t cleared;     // stale presses the guard cleared
    uint64_t skipped;     // dispatches skipped: the list was busy
    uint64_t faults;      // guarded reads or writes that faulted
    uint64_t sub_faults;  // subscribers or conditions that faulted (removed)
    uint64_t installs;    // installer calls that returned
    uint64_t actionbar;   // samples whose action-bar selection input a hold zeroed (it held something)
    uint64_t plays;       // samples a play wrote something into (bits, stick or selection)
    uint64_t refused;     // play steps refused (at once or later)
};
Stats stats();

// Host tests.
void set_clock_for_tests(int64_t (*ns)());  // nullptr: the steady clock
void reset_for_tests();  // no samples, gate UNKNOWN, no subscriptions or plays, unbound (default reason), no installer,
                         // zero stats, the action-bar hold's and the stick's reasons back to their defaults, no done guard
uint32_t subscriptions_for_tests();

}  // namespace kiln::game_input
