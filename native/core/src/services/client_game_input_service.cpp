// SPDX-License-Identifier: MIT
// gate: binder localPlayer (the game client's world session, local player, input writer and game input kiln.client
// reads and emits through the local player's own input path: the client-owned kind localPlayer,
// schema/registry/localPlayer.json; DESIGN 8.1 G15)
// kiln.client.game_input v4 (abi/services/kiln_client_game_input.h): the table, the live facts and the hooks. The rules
// are client_game_input.cpp's (host-tested); this file gives them the game:
//  - the samples: kiln.client's observation of the local input writer (client_input.h; one link shared with building
//    input, client/InputObserved), which hands each visit of the local player here (set_consumer);
//  - the stale press guard: one kiln.hooks mid link at client/InputMessageCopy, in the input message right before it
//    copies the record (r13 = the record, edi = its entity, the message's step in the build's register: r14d on
//    26430625, r12d on 27054636, captured per build as client/msg.step_modrm);
//  - the gates, from kiln.ui (its screen and status) and the foreground window, at each client world Pre;
//  - the held item's slot and kind from kiln.items' catalog, or, where that has no such item (it is the server world's: empty on
//    a client that joined a server), from the client world's own item registry; and the bow's draw from the local player's
//    NetworkRangedWeapon in the client world (the game's GetComponent);
//  - v2's action-bar hold: the record's actionbarSelection from sigdb client.actionbar_input (its own feature: without it
//    only that hold is refused), checked against the build's reflection at the first use (resolve_names);
//  - that hold's page swap: one kiln.hooks mid link in the action-bar update, right after it asks for the swap's action
//    (sigdb client.actionbar_page, its own feature: without it the hold works and the page can change), put in at the
//    first action-bar hold;
//  - v3's play stick: the record's movementStick from sigdb client.movement_input (its own feature: without it only
//    KILN_GAME_STEP_STICK is refused), checked against the reflection at the first use too, and the plays' done callbacks
//    under a structured-exception guard (client_game_input_seh.cpp).
// AimToo can also request the two links. The game input consumer itself stays lazy until its own first use.
#include <atomic>
#include <cstring>
#include <mutex>
#include <string>

#include "../api.h"
#include "../gates.h"
#include "../guard.h"
#include "../image.h"
#include "../log.h"
#include "../registry.h"
#include "../sigdb.h"
#include "../tick.h"
#include "../worldinfo.h"
#include "client_game_input.h"
#include "client_gate_build.h"
#include "client_input.h"
#include "game_functions/client.g.h"
#include "game_functions/content.g.h"
#include "game_functions/world.g.h"
#include "game_functions_host.h"
#include "hooks_chain.h"
#include "hooks_internal.h"
#include "hooks_patch_policy.h"
#include "kiln_game_enum.hpp"
#include "services/kiln_client_game_input.h"
#include "services/kiln_hooks.h"
#include "services/kiln_items.h"
#include "services/kiln_ui.h"
#include "services/kiln_ui_input.h"
#include "service.h"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

namespace kiln::hooks::seh {
bool copy(void* dst, const void* src, size_t n);  // hooks_seh.cpp: a write that may fault returns false
}  // namespace kiln::hooks::seh

namespace kiln::game_input_seh {
bool call(KilnGameInputFn fn, KilnGameInputSample* sample, void* user, unsigned long* code);
bool call_cond(KilnGameInputCondFn fn, const KilnGameInputSample* sample, void* user, bool* out, unsigned long* code);
bool done(KilnGameInputDoneFn fn, const KilnGameInputResult* result, void* user, unsigned long* code);
bool decided(KilnGameInputTapHoldFn fn, uint32_t decision, const KilnGameInputSample* sample, void* user,
             unsigned long* code);
}  // namespace kiln::game_input_seh

namespace kiln {
namespace {

namespace gi = game_input;
namespace gf = gate::functions;

struct GameInputSub {
    gf::Subscription message_copy;
};
GameInputSub& game_input_sub() {
    static auto* s = new GameInputSub();
    return *s;
}

constexpr const char* kCap = "client.game_input";
constexpr const char* kFeature = "client.game_input_sites";
constexpr const char* kActionbarCap = "client.actionbar_hold";
constexpr const char* kActionbarFeature = "client.actionbar_input";
constexpr const char* kSwapCap = "client.actionbar_page_hold";
constexpr const char* kSwapFeature = "client.actionbar_page";
constexpr const char* kStickCap = "client.game_input_stick";
constexpr const char* kStickFeature = "client.movement_input";

uintptr_t g_message = 0;   // client/InputMessageCopy
uint32_t g_step_reg = 0;   // the message's step register there (client/msg.step_modrm; gi::step_register)
gi::Layout g_layout_ready{};
// keen::ecs::NetworkRangedWeapon (sigdb client.game_input_sites constants)
struct RangedLayout {
    uint32_t hash, state, type, charge, start, item, size;
} g_rw{};
gi::ItemLayout g_item_layout{};   // keen::ItemInfo by name (resolve_names, before the first sample)
std::atomic<bool> g_live{false};  // the hooks are in: the client Pre reads the gate facts
// client.actionbar_input's two captures (ready_actionbar; 0: not on this build), checked at the first use
int64_t g_actionbar_selection = 0, g_actionbar_value = 0;
// client.movement_input's two captures (ready_stick; 0: not on this build), checked at the first use
int64_t g_stick_x = 0, g_stick_y = 0;
uintptr_t g_swap_query = 0;  // client/ActionbarPageQuery (ready_swap; 0: not on this build)

// ---- the game, guarded ----
bool read(void* dst, uintptr_t src, size_t n) { return src && guard::copy(dst, src, n); }
bool write(uintptr_t dst, const void* src, size_t n) { return dst && hooks::seh::copy(reinterpret_cast<void*>(dst), src, n); }

bool ranged(uintptr_t world, KilnEntity entity, gi::Ranged* out) {
    const KilnGateFunctionsApi* gf_api = gate::game_functions::table();
    if (!gf_api || !world || !entity) return false;
    struct Slice {
        const void* ptr;
        uint64_t size;
    } s = {nullptr, 0};
    if (!gf::world::getComponent::call(gf_api, 0, &s, reinterpret_cast<void*>(world), g_rw.hash, entity) || !s.ptr)
        return false;
    const uintptr_t c = reinterpret_cast<uintptr_t>(s.ptr);
    uint8_t raw[0x70] = {};
    if (g_rw.size > sizeof raw || !guard::copy(raw, c, g_rw.size)) return false;
    gi::Ranged r{};
    r.present = true;
    r.state = raw[g_rw.state];
    r.weapon_type = raw[g_rw.type];
    std::memcpy(&r.charge, raw + g_rw.charge, 8);
    std::memcpy(&r.start, raw + g_rw.start, 8);
    std::memcpy(&r.item, raw + g_rw.item, 4);
    *out = r;
    return true;
}

// kiln.items is published by kiln-items.dll, not an in-core service (ui_values_service.cpp asks the same way).
bool catalog_item(uint32_t id, gi::ItemFacts* out) {
    static std::atomic<const KilnItemsApi*> items{nullptr};
    const KilnItemsApi* t = items.load(std::memory_order_acquire);
    if (!t) {
        t = static_cast<const KilnItemsApi*>(api()->service(KilnStr{KILN_ITEMS_SERVICE, sizeof(KILN_ITEMS_SERVICE) - 1}, 1));
        if (!t || t->header.size < offsetof(KilnItemsApi, item_info) + sizeof(void*) || !t->item_info) return false;
        items.store(t, std::memory_order_release);
    }
    KilnItemInfo info{};
    info.size = sizeof info;
    if (t->item_info(id, &info) != KILN_OK) return false;
    *out = {true, info.equip_slot, gi::names_bow(info.name.ptr, info.name.len), info.item_flags};
    return true;
}

// The client world's own item registry, the one the game's input writer looks the held item up in (docs/re/game-input.md).
bool client_world_item(uint32_t id, gi::ItemFacts* out) {
    const KilnGateFunctionsApi* gf_api = gate::game_functions::table();
    if (!gf_api || !g_item_layout.slot) return false;
    const uintptr_t registry = worldinfo::singleton(worldinfo::world(KILN_WORLD_CLIENT), "g38_items::ItemRegistry");
    if (!registry) return false;
    const auto found = gf::content::itemRegistryFind::call(gf_api, 0, id, reinterpret_cast<void*>(registry));
    return found.ok() && gi::item_facts(g_item_layout, reinterpret_cast<uintptr_t>(found.value), &read, out);
}

// kiln.items' catalog is the server world's: empty on a client that joined a server, and for the first seconds of a world
// this game hosts.
bool item(uint32_t id, gi::ItemFacts* out) { return catalog_item(id, out) || client_world_item(id, out); }

bool call(KilnGameInputFn fn, KilnGameInputSample* sample, void* user) {
    unsigned long code = 0;
    return game_input_seh::call(fn, sample, user, &code);
}
bool call_cond(KilnGameInputCondFn fn, const KilnGameInputSample* sample, void* user, bool* out) {
    unsigned long code = 0;
    return game_input_seh::call_cond(fn, sample, user, out, &code);
}

bool call_decided(KilnGameInputTapHoldFn fn, uint32_t decision, const KilnGameInputSample* sample, void* user) {
    unsigned long code = 0;
    return game_input_seh::decided(fn, decision, sample, user, &code);
}

const gi::Game kGame{&read, &write, &ranged, &item, &call, &call_cond, &call_decided};

bool done_guarded(KilnGameInputDoneFn fn, const KilnGameInputResult* result, void* user) {
    unsigned long code = 0;
    return game_input_seh::done(fn, result, user, &code);
}

uint32_t live_client_session() {
    KilnSessionInfo s{};
    s.size = sizeof s;
    if (tick::session(&s) != KILN_OK) return 0;
    const bool in_game = s.state == KILN_SESSION_HOST || s.state == KILN_SESSION_REMOTE;
    return in_game && s.worlds[KILN_WORLD_CLIENT] ? s.sessions[KILN_WORLD_CLIENT] : 0;
}

// kiln.client's observation, for the local player only (client_input.cpp's visit).
void on_visit(uintptr_t record, uintptr_t input, uintptr_t world, KilnEntity entity, uint32_t session, uint32_t version) {
    gi::observe({record, input, world, entity, session, version}, kGame);
}

// At client/InputMessageCopy: messageObj (r13) = the record the message copies next, inputSrc (rdi low32) = its entity,
// step in the build's register (message_ready). Both consumers share this decoder and the message tap.
uint32_t step_from_event(const gf::client::inputMessage::tap_copy::Event& ev, uint32_t reg) {
    switch (reg) {
        case 8: return ev.stepR8;
        case 9: return ev.stepR9;
        case 10: return ev.stepR10;
        case 11: return ev.stepR11;
        case 12: return ev.stepR12;
        case 13: return static_cast<uint32_t>(reinterpret_cast<uintptr_t>(ev.messageObj) & 0xffffffffu);
        case 14: return ev.stepR14;
        case 15: return ev.stepR15;
        default: return 0;
    }
}

// ---- the gates: kiln.ui's screen and status, and the foreground window, at each client world Pre ----
const KilnUiApi* ui_table() {
    static std::atomic<const KilnUiApi*> ui{nullptr};
    const KilnUiApi* t = ui.load(std::memory_order_acquire);
    if (t) return t;
    t = static_cast<const KilnUiApi*>(api()->service(KilnStr{KILN_UI_SERVICE, sizeof(KILN_UI_SERVICE) - 1}, 1));
    if (!t || t->header.size < offsetof(KilnUiApi, screen) + sizeof(void*) || !t->screen || !t->status) return nullptr;
    ui.store(t, std::memory_order_release);
    return t;
}

// kiln.ui.input's movement share, the one thing of a share this service writes (kiln_ui_input.h KILN_UI_SHARE_MOVEMENT)
void pull_movement_share() {
    static std::atomic<const KilnUiInputApi*> input{nullptr};
    const KilnUiInputApi* t = input.load(std::memory_order_acquire);
    if (!t) {
        t = static_cast<const KilnUiInputApi*>(
            api()->service(KilnStr{KILN_UI_INPUT_SERVICE, sizeof(KILN_UI_INPUT_SERVICE) - 1}, 1));
        if (!t || t->header.size < offsetof(KilnUiInputApi, share_movement) + sizeof(void*) || !t->share_movement) return;
        input.store(t, std::memory_order_release);
    }
    float xy[2] = {};
    const bool on = t->share_movement(xy) == KILN_OK;
    gi::publish_movement_share(on, xy[0], xy[1]);
}

bool game_window_focused() {
    const HWND w = GetForegroundWindow();
    DWORD pid = 0;
    return w && GetWindowThreadProcessId(w, &pid) && pid == GetCurrentProcessId();
}

uint64_t g_faults_seen = 0;
bool g_gate_logged = false;

void KILN_CALL on_client_pre(const KilnTickInfo*, void*) {
    if (!g_live.load(std::memory_order_acquire)) return;
    gi::GateFacts f{};
    if (const KilnUiApi* ui = ui_table()) {
        KilnUiScreen screen{};
        screen.size = sizeof screen;
        KilnUiStatus status{};
        status.size = sizeof status;
        if (ui->screen(&screen) == KILN_OK && screen.available && ui->status(&status) == KILN_OK) {
            f.known = true;
            f.playing = screen.ui_state == KILN_UI_STATE_PLAY && live_client_session() != 0;
            f.hud = screen.hud_screen;
            f.kiln_ui = status.menu_open || status.capturing;
            f.focused = game_window_focused();
        }
    }
    gi::publish_gate(f);
    pull_movement_share();
    gi::client_step();
    if (!f.known && !g_gate_logged) {
        g_gate_logged = true;
        KLOG_W("client.game_input: kiln.ui's screen state is not available (kiln-ui.dll missing or its feature ui.screens "
               "off on this build): game input subscribers are never asked (samples are still read)");
    }
    const uint64_t faults = gi::stats().sub_faults;
    if (faults != g_faults_seen) {
        KLOG_W("client.game_input: %llu game input subscriber(s) or repeat condition(s) faulted and were removed",
               static_cast<unsigned long long>(faults - g_faults_seen));
        g_faults_seen = faults;
    }
}

void KILN_CALL on_world(const KilnWorldEvent* ev, void*) {
    if (ev->kind == KILN_WORLD_CLIENT && ev->event == KILN_WORLD_STOPPING) gi::session_ended(ev->session);
}

void KILN_CALL on_owner_retiring(KilnOwner owner, void*) {
    clientgate::client_gate_input_owner_gone(owner);  // the Gate's open input requests of it, first: its plays end silently
    gi::owner_gone(owner);
}

}  // namespace

namespace client_input {

// The guard needs just the copy point and its step register. No play, item or action layout is needed for aim.
bool message_ready(const char** why) {
    static const bool ready = [] {
        int64_t modrm = 0;
        return hooks_enabled() && sigdb::feature(kFeature) && sigdb::symbol("client/InputMessageCopy", &g_message) &&
               g_message && sigdb::constant("client/msg.step_modrm", &modrm) && gi::step_register(modrm, &g_step_reg);
    }();
    if (!ready && why) *why = "the input message copy or its step register is unavailable";
    return ready;
}

Link ensure_message(const char** why) {
    if (!message_ready(why)) return Link::Failed;
    static std::mutex mutex;
    std::lock_guard lock(mutex);
    auto& subs = game_input_sub();
    if (!subs.message_copy) {
        const KilnGateFunctionsApi* gf_api = gate::game_functions::table();
        gf::Subscription sub = gf_api
            ? gf::client::inputMessage::tap_copy::observe(
                  gf_api, 0,
                  [](const gf::client::inputMessage::tap_copy::Event& ev) {
                      const auto record = reinterpret_cast<uintptr_t>(ev.messageObj);
                      const auto entity = static_cast<KilnEntity>(reinterpret_cast<uintptr_t>(ev.inputSrc) & 0xffffffffu);
                      const uint32_t step = step_from_event(ev, g_step_reg), session = live_client_session();
                      if (g_live.load(std::memory_order_acquire)) gi::message(record, entity, step, session, kGame);
                      aim_message(record, entity, session, step);
                  },
                  0, 0, "kiln.client.game_input/InputMessageCopy", &aim_disabled)
            : gf::Subscription{};
        const KilnResult rc = sub.status();
        if (rc == static_cast<KilnResult>(KILN_HOOKS_ERR_UNCHECKED)) {
            KLOG_W("client.game_input: hooking the input message (client/InputMessageCopy) was refused: thread(s) "
                   "could not be checked; a later use tries again");
            if (why) *why = "hooking the input message was refused: threads could not be checked (kiln.log says which)";
            return Link::Again;
        }
        if (!sub) {
            KLOG_E("client.game_input: hooking the input message (client/InputMessageCopy) failed (%d); game input stays "
                   "off until the game restarts", rc);
            if (why) *why = "hooking the input message failed at the first use (kiln.log says why)";
            return Link::Failed;
        }
        subs.message_copy = std::move(sub);
    }
    return Link::Bound;
}

}  // namespace client_input

namespace {
// The lazy installer: the first use's thread, under client_game_input's install mutex. The guard first, so no
// synthetic press can go out before it is in; then the observation (shared with building input; it may be in already).
const char* resolve_names(gi::Layout* l);  // below, with read_layout

gi::Install install_producer(gi::Layout* layout, const char** why) {
    static gi::Layout named{};  // under the install mutex; filled once
    static bool have_names = false;
    if (!have_names) {
        named = g_layout_ready;
        if (const char* bad = resolve_names(&named)) {
            *why = bad;
            return gi::Install::Failed;
        }
        have_names = true;
    }
    switch (client_input::ensure_message(why)) {
        case client_input::Link::Again: return gi::Install::Again;
        case client_input::Link::Failed: return gi::Install::Failed;
        case client_input::Link::Bound: break;
    }
    switch (client_input::ensure_link(why)) {
        case client_input::Link::Again:
            return gi::Install::Again;
        case client_input::Link::Failed:
            return gi::Install::Failed;
        case client_input::Link::Bound:
            break;
    }
    *layout = named;
    client_input::set_consumer(&on_visit);
    g_live.store(true, std::memory_order_release);
    KLOG_I("client.game_input: hooked at the first use (input message +0x%llx; digitalInput %u, play +0x%x, held item "
           "+0x%x, period +0x%x, action bar +0x%x, movement stick +0x%x)",
           static_cast<unsigned long long>(g_message - image().base), layout->digital, layout->play, layout->held,
           layout->period, layout->actionbar, layout->stick);
    return gi::Install::Bound;
}

// The build's constants, each inside its type; nullptr when all resolved, else the reason. The action bits are the
// build's PlayerInputType numbers by name, read at the first use (install_producer: kiln.types loads after kiln.client),
// and digitalInput is checked against its reflected ClientPlayerInput there too.
const char* read_layout(gi::Layout* l) {
    struct Want {
        const char* name;
        int64_t lo, hi;
        int64_t value;
    };
    Want want[] = {
        {"client/cpi.digital", 0, 0xffff, 0},           {"client/input.play", 0, 0x10000, 0},
        {"client/play.held_item", 0, 0x100000, 0},       {"client/input.step", 0, 0x7ffffff0, 0},
        {"client/world.period", 0, 0x7ffffff0, 0},       {"client/nrw.hash", 1, 0xffffffffll, 0},
        {"client/nrw.size", 0x40, 0x70, 0},              {"client/nrw.state", 0, 0x6f, 0},
        {"client/nrw.type", 0, 0x6f, 0},                 {"client/nrw.charge", 0, 0x68, 0},
        {"client/nrw.start", 0, 0x68, 0},                {"client/nrw.item", 0, 0x6c, 0},
    };
    for (Want& w : want)
        if (!sigdb::constant(w.name, &w.value) || w.value < w.lo || w.value > w.hi)
            return "a client.game_input_sites layout constant did not resolve or is outside its type";
    auto v = [&](size_t i) { return static_cast<uint32_t>(want[i].value); };
    gi::Layout layout{};
    layout.digital = v(0);
    layout.play = v(1);
    layout.held = v(2);
    layout.step = v(3);
    layout.period = v(4);
    g_rw = {v(5), v(7), v(8), v(9), v(10), v(11), v(6)};
    if (g_rw.charge + 8 > g_rw.size || g_rw.start + 8 > g_rw.size || g_rw.item + 4 > g_rw.size ||
        g_rw.state >= g_rw.size || g_rw.type >= g_rw.size)
        return "a client.game_input_sites NetworkRangedWeapon offset is outside the component";
    *l = layout;
    return nullptr;
}

// At the first use, before anything is hooked: the action masks from the build's own PlayerInputType numbers (by name,
// kiln.types) and digitalInput inside its reflected ClientPlayerInput. nullptr when ready, else the reason.
const char* resolve_names(gi::Layout* l) {
    const KilnTypesApi* t = game_enum::types(api());
    gi::Bits bits{};
    std::string missing;
    if (!gi::resolve_bits(t, &bits, &missing)) {
        KLOG_W("client.game_input: stays off: %s%s", t ? "this build lacks " : "kiln.types is not loaded",
               missing.c_str());
        return t ? "a keen::ecs::PlayerInputType name game input reads is not on this game build (kiln.log names it)"
                 : "kiln.types is not loaded: the game's PlayerInputType numbers can't be read on this build";
    }
    const uint32_t record = game_enum::type_size(t, "keen::ecs::ClientPlayerInput");
    if (!record || l->digital + 8 > record)
        return "client.game_input_sites' digitalInput lies outside this build's keen::ecs::ClientPlayerInput";
    if (!gi::make_layout(bits, l)) return "a keen::ecs::PlayerInputType number is above 63";
    // the action-bar hold's offset (after game input's own checks; a mismatch turns only that hold off)
    l->actionbar = 0;
    if (g_actionbar_selection) {
        uint64_t base = 0, at = 0;
        uint32_t base_size = 0, size = 0;
        const bool found =
            game_enum::field(t, "keen::ecs::ClientPlayerInput", "clientOnlyPlayerInput", &base, &base_size) &&
            game_enum::field(t, "keen::ecs::ClientOnlyPlayerInput", "actionbarSelection", &at, &size);
        const char* bad = nullptr;
        l->actionbar = gi::actionbar_layout(g_actionbar_selection, g_actionbar_value, found ? base + at : 0,
                                            found ? size : 0, record, &bad);
        if (!l->actionbar) {
            gi::actionbar_refused(bad);
            KLOG_W("client.game_input: the action-bar hold stays off: %s (sigdb +0x%llx)", bad,
                   static_cast<unsigned long long>(g_actionbar_selection));
        }
    }
    // the play stick's offset (v3), the same way: a mismatch turns only KILN_GAME_STEP_STICK off
    l->stick = 0;
    if (g_stick_x) {
        uint64_t data = 0, at = 0;
        uint32_t data_size = 0, size = 0;
        const bool found = game_enum::field(t, "keen::ecs::ClientPlayerInput", "data", &data, &data_size) &&
                           game_enum::field(t, "keen::ecs::ClientPlayerInputData", "movementStick", &at, &size);
        const char* bad = nullptr;
        l->stick = gi::stick_layout(g_stick_x, g_stick_y, found ? data + at : 0, found ? size : 0, record, &bad);
        if (!l->stick) {
            gi::stick_refused(bad);
            KLOG_W("client.game_input: the play stick stays off: %s (sigdb +0x%llx)", bad,
                   static_cast<unsigned long long>(g_stick_x));
        }
    }
    g_item_layout = gi::item_layout(t);
    if (!g_item_layout.slot)
        KLOG_W("client.game_input: this build's reflection lacks keen::ItemInfo's equipment.slot, flags or debugName: on a "
               "server this client joins, the item in hand has no kind and GameAction.SecondaryAttack is always RangedCombatArm");
    KLOG_I("client.game_input: PlayerInputType MainhandAction %u, ContextualAction %u, Block %u, Evade %u, Jump %u, "
           "RangedCombatArm %u, RangedCombatShoot %u, RangedCombatShoot_Tap %u",
           static_cast<unsigned>(bits.mainhand), static_cast<unsigned>(bits.contextual), static_cast<unsigned>(bits.block),
           static_cast<unsigned>(bits.evade), static_cast<unsigned>(bits.jump), static_cast<unsigned>(bits.ranged_arm),
           static_cast<unsigned>(bits.ranged_shoot), static_cast<unsigned>(bits.ranged_shoot_tap));
    if (bits.special == gi::kNoBit || bits.special_tap == gi::kNoBit || bits.special_hold == gi::kNoBit)
        KLOG_W("client.game_input: this build has no PlayerInputType SpecialAbility, _Tap and _Hold: GameAction.Special "
               "has no bits here (plays refuse it)");
    else
        KLOG_I("client.game_input: PlayerInputType SpecialAbility %u, _Tap %u, _Hold %u", static_cast<unsigned>(bits.special),
               static_cast<unsigned>(bits.special_tap), static_cast<unsigned>(bits.special_hold));
    return nullptr;
}

// The action-bar hold's sigdb part (client.actionbar_input: the selection captured from the input sample's call of its
// fill and from the action-bar update's read, which must agree), with game input ready. Without it only the hold is off.
void ready_actionbar() {
    int64_t selection = 0, value = 0;
    if (!sigdb::feature(kActionbarFeature) || !sigdb::constant("client/cpi.actionbar_selection", &selection) ||
        !sigdb::constant("client/cpi.actionbar_selection_value", &value)) {
        KLOG_W("client.game_input: the action-bar hold is unavailable: sigdb %s is not resolved on this game build",
               kActionbarFeature);
        return;  // the default reason (client_game_input.cpp)
    }
    if (gates::is_held(kActionbarCap)) {
        gi::actionbar_unbound("held by the client gate until its guided client checks pass (kiln.json \"preview\" lifts it)");
        return;
    }
    g_actionbar_selection = selection;
    g_actionbar_value = value;
    gi::actionbar_unbound(nullptr);
}

// The page swap's mid link: at the instruction after the action-bar update's question about the swap's action
// (al = its answer, r12 = the update's context).
void KILN_CALL on_swap_query(KilnRegisters* r, void*) {
    const bool fired = (r->rax & 0xff) != 0;
    if (!gi::swap_query(r->r12, fired, kGame) && fired) r->rax &= ~uintptr_t{0xff};
}

// The first action-bar hold's install (client_game_input.cpp install_swap): written only when every thread could be
// checked, else a later hold tries again.
gi::Install install_swap_hook(const char** why) {
    if (!hooks::ensure_ready()) {
        *why = "hooks are not available";
        return gi::Install::Failed;
    }
    hooks::chain::Order o;
    o.label = "kiln.client.game_input/ActionbarPageQuery";
    KilnHandle h = 0;
    uint32_t unchecked = 0;
    const KilnResult rc = hooks::chain::checked_install_result(
        hooks::chain::install_mid(0, g_swap_query, o, &on_swap_query, nullptr, &h, &unchecked), unchecked);
    if (rc == static_cast<KilnResult>(KILN_HOOKS_ERR_UNCHECKED)) {
        KLOG_W("client.game_input: hooking the action bar's page swap was refused: thread(s) could not be checked; a "
               "later hold tries again");
        return gi::Install::Again;
    }
    if (rc != KILN_OK) {
        KLOG_E("client.game_input: hooking the action bar's page swap failed (%d); a held action bar can still change "
               "its page until the game restarts", rc);
        return gi::Install::Failed;
    }
    KLOG_I("client.game_input: the action bar's page swap is hooked (+0x%llx)",
           static_cast<unsigned long long>(g_swap_query - image().base));
    return gi::Install::Bound;
}

// The page swap's sigdb part (client.actionbar_page: the question's place and where the input mapper keeps "a binding is
// down"), with the action-bar hold ready. Without it the hold works and the page can change.
void ready_swap() {
    int64_t mapper = 0, first = 0, stride = 0, pad = 0, down = 0, action = 0, count = 0;
    if (!sigdb::feature(kSwapFeature) || !sigdb::symbol("client/ActionbarPageQuery", &g_swap_query) || !g_swap_query ||
        !sigdb::constant("client/swap.mapper", &mapper) || !sigdb::constant("client/action.first", &first) ||
        !sigdb::constant("client/action.stride", &stride) || !sigdb::constant("client/action.pad", &pad) ||
        !sigdb::constant("client/action.down", &down) || !sigdb::constant("client/action.swap_page", &action) ||
        !sigdb::constant("client/action.count", &count)) {
        KLOG_W("client.game_input: a held action bar can still change its page: sigdb %s is not resolved on this game "
               "build", kSwapFeature);
        return;  // the default reason (client_game_input.cpp)
    }
    if (gates::is_held(kSwapCap)) {
        gi::swap_unbound("held by the client gate until its guided client checks pass (kiln.json \"preview\" lifts it)");
        return;
    }
    gi::SwapLayout layout{};
    const char* bad = nullptr;
    if (!gi::swap_layout(mapper, first, stride, pad, down, action, count, &layout, &bad)) {
        KLOG_W("client.game_input: a held action bar can still change its page: %s", bad);
        gi::swap_unbound(bad);
        return;
    }
    gi::set_swap_layout(layout);
    gi::swap_unbound(nullptr);
    gi::set_swap_installer(&install_swap_hook);
}

// The play stick's sigdb part (client.movement_input: the input sample's stores of movementStick's x and y), with game
// input ready. Without it only KILN_GAME_STEP_STICK is refused.
void ready_stick() {
    int64_t x = 0, y = 0;
    if (!sigdb::feature(kStickFeature) || !sigdb::constant("client/cpi.move_stick", &x) ||
        !sigdb::constant("client/cpi.move_stick_y", &y)) {
        KLOG_W("client.game_input: the play stick is unavailable: sigdb %s is not resolved on this game build",
               kStickFeature);
        return;  // the default reason (client_game_input.cpp)
    }
    if (gates::is_held(kStickCap)) {
        gi::stick_unbound("held by the client gate until its guided client checks pass (kiln.json \"preview\" lifts it)");
        return;
    }
    g_stick_x = x;
    g_stick_y = y;
    gi::stick_unbound(nullptr);
}

// Once, from init() on the game client: readies the lazy producer (nothing is hooked here), or leaves it unbound with
// the reason kiln.caps shows and one kiln.log line.
void ready_producer() {
    const char* why = nullptr;
    uintptr_t gc = 0;
    if (!hooks_enabled()) {
        why = "hooks are off (safe idle)";
    } else if (!client_input::observation_ready(&why)) {
        // why: the observation point's own reason (no local player, no client.input_observation on this build)
    } else if (!client_input::message_ready(&why) ||
               !sigdb::symbol("GetComponent", &gc) || !gc) {
        gi::unbound_reason(nullptr);  // the default reason: no verified sites on this build
        KLOG_W("client.game_input: unavailable: sigdb %s is not resolved on this game build (GameInput stays off)",
               kFeature);
        return;
    } else if (gates::is_held(kCap)) {
        why = "held by the client gate until its guided client checks pass (kiln.json \"preview\" lifts it)";
    } else {
        why = read_layout(&g_layout_ready);
    }
    if (why) {
        gi::unbound_reason(why);
        KLOG_W("client.game_input: not available: %s", why);
        return;
    }
    ready_actionbar();
    ready_swap();
    ready_stick();
    gi::set_installer(&install_producer);
    KLOG_I("client.game_input: ready on this build (input message +0x%llx); hooked at the first use",
           static_cast<unsigned long long>(g_message - image().base));
}

gi::Env env() { return {image().side == KILN_SIDE_CLIENT, hooks_enabled(), live_client_session(), &reg::owner_alive}; }

KilnResult KILN_CALL c_last(KilnGameInputSample* out, uint32_t* reason) { return gi::last(env(), out, reason); }
KilnResult KILN_CALL c_subscribe(KilnOwner owner, KilnGameInputFn fn, void* user, KilnHandle* out) {
    return gi::subscribe(env(), owner, fn, user, out);
}
KilnResult KILN_CALL c_repeat(KilnOwner owner, uint32_t action, uint32_t interval_ms, KilnGameInputCondFn cond,
                              void* user, KilnHandle* out) {
    const KilnResult rc = gi::repeat(env(), owner, action, interval_ms, cond, user, out);
    // the Gate (G15): game input Kiln emits for a mod, recorded under it as localPlayer's input (client_gate_kinds.cpp)
    if (owner) clientgate::client_gate_noted(owner, 1, "kiln.client.game_input repeat", rc, 0);
    return rc;
}
KilnResult KILN_CALL c_unsubscribe(KilnHandle handle) { return gi::unsubscribe(handle); }
KilnResult KILN_CALL c_hold(KilnOwner owner, const KilnGameInputHold* hold, KilnHandle* out) {
    const KilnResult rc = gi::hold(env(), owner, hold, out);
    // the Gate (G15): a hold changes the local player's input for a mod at every sample, as a repeat does
    if (owner) clientgate::client_gate_noted(owner, 1, "kiln.client.game_input hold", rc, 0);
    return rc;
}

KilnResult KILN_CALL c_subscribe2(KilnOwner owner, uint32_t flags, KilnGameInputFn fn, void* user, KilnHandle* out) {
    return gi::subscribe2(env(), owner, flags, fn, user, out);
}
KilnResult KILN_CALL c_play(KilnOwner owner, uint32_t flags, KilnGameInputDoneFn done, KilnHandle* out) {
    const KilnResult rc = gi::play(env(), owner, flags, done, out);
    // the Gate (G15): a play's steps are game input Kiln emits for a mod, as a repeat's presses
    if (owner) clientgate::client_gate_noted(owner, 1, "kiln.client.game_input play", rc, 0);
    return rc;
}
KilnResult KILN_CALL c_play_step(KilnHandle play, const KilnGameInputStep* step, void* user, KilnGameInputResult* out) {
    return gi::play_step(env(), play, step, user, out);
}
KilnResult KILN_CALL c_play_held(KilnHandle play, uint32_t* out_down) { return gi::play_held(env(), play, out_down); }
KilnResult KILN_CALL c_held_in_game(uint32_t* out_held) { return gi::held_in_game(env(), out_held); }
KilnResult KILN_CALL c_movement(KilnGameInputMovement* out) { return gi::movement(env(), out); }
KilnResult KILN_CALL c_tap_or_hold(KilnOwner owner, const KilnGameInputTapHold* cfg, KilnGameInputCondFn cond,
                                   KilnGameInputTapHoldFn decided, void* user, KilnHandle* out) {
    const KilnResult rc = gi::tap_or_hold(env(), owner, cfg, cond, decided, user, out);
    // the Gate (G15): it changes the local player's input for a mod, as a hold does
    if (owner) clientgate::client_gate_noted(owner, 1, "kiln.client.game_input tap_or_hold", rc, 0);
    return rc;
}

const KilnClientGameInputApi kTable = {
    {sizeof(KilnClientGameInputApi), KILN_CLIENT_GAME_INPUT_VERSION},
    &c_last,
    &c_subscribe,
    &c_repeat,
    &c_unsubscribe,
    &c_hold,
    &c_subscribe2,
    &c_play,
    &c_play_step,
    &c_play_held,
    &c_held_in_game,
    &c_movement,
    &c_tap_or_hold,
};

bool init() {
    if (!tick::installed()) return false;
    if (image().side != KILN_SIDE_CLIENT) return true;  // the table answers: every member is unavailable on a server
    KilnHandle h = 0;
    tick::subscribe_world(0, &on_world, nullptr, &h);
    tick::subscribe_world_tick(0, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr, &h);
    reg::add_owner_retiring(0, &on_owner_retiring, nullptr, &h);
    gi::set_done_guard(&done_guarded);
    ready_producer();
    return true;
}

}  // namespace
}  // namespace kiln

// localPlayer.input's binder (client_gate_input.h): the plays as the table gives them, without its record (the Gate's dispatch
// records each request once)
namespace kiln::clientgate {
KilnResult game_input_play(KilnOwner owner, uint32_t flags, KilnGameInputDoneFn done, KilnHandle* out) {
    return game_input::play(::kiln::env(), owner, flags, done, out);
}
KilnResult game_input_play_step(KilnHandle play, const KilnGameInputStep* step, void* user, KilnGameInputResult* out) {
    return game_input::play_step(::kiln::env(), play, step, user, out);
}
KilnResult game_input_unsubscribe(KilnHandle handle) { return game_input::unsubscribe(handle); }
}  // namespace kiln::clientgate

KILN_SERVICE(client_game_input, KILN_CLIENT_GAME_INPUT_SERVICE, KILN_CLIENT_GAME_INPUT_VERSION, &kiln::kTable,
             &kiln::init);
