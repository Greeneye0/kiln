// SPDX-License-Identifier: MIT
// gate: binder localRender (only the client-world Hide byte of attached VisualEquipment)
// The game's replicated Hide already hides the whole player, including on their own client.
// Leave it alone. Re-showing the body for a local dissolve exposed it fully because player
// materials skip that effect (docs/re/player-state.md, "Invisible players").
//
// What remains separate is equipment drawn as entities, including a mod's copies.
// Client Pre checks the local player's persistent Invisible bit. After render_equipment_models_ag2
// we read ClientActor for every player to find other invisible owners. The last After stage of
// local_visual_equipment_hide runs on workers too, before dynamic_render_model draws. A mod's
// later write is overridden before the next draw. Only entities hidden here are restored here.
// See self_invisible_logic.h for the owner walk and the shared step tables.
#include <atomic>
#include <cstdint>
#include <cstring>
#include <initializer_list>
#include <string>
#include <vector>

#include "kiln_game_enum.hpp"
#include "self_invisible_logic.h"
#include "services/kiln_caps.h"
#include "services/kiln_client.h"
#include "services/kiln_world.h"
#include "ui.h"

namespace {
using namespace kui;
namespace inv = kui::invisible;

constexpr uint64_t kEpoch = 1;
// The tables the stages share: the invisible players this client has, the entities linked to them (for the entities
// under those; every entity of an invisible player is noted there, so it is as large as the next), the entities Kiln hid.
// A full table refuses a new entry (nothing evicted): an entity Kiln could not note is left shown rather than hidden for
// good.
// kiln-game-value: not a game value: Kiln's own table sizes (players in one client world, entities drawn on them)
constexpr uint32_t kInvMax = 64, kLinkMax = 512, kHidMax = 512;
// An entry is put every step while it holds; it counts for kFresh steps and goes after kKeep steps (its entity is gone).
// kiln-game-value: not a game value: Kiln's own windows, in client steps
constexpr uint64_t kFresh = 3, kKeep = 8;
// The attachment stage's place among the After stages of local_visual_equipment_hide: the outermost one, so the last.
// kiln-game-value: not a game value: kiln.world's wrap priority (higher is outer; INT32_MAX: the last After)
constexpr int32_t kLastAfter = INT32_MAX;

enum Phase : int { kOff = 0, kWaiting = 1, kRunning = 2, kFailed = 3 };
std::atomic<int> g_phase{kOff};
const KilnWorldApi* g_world = nullptr;    // main thread sets it once
const KilnClientApi* g_client = nullptr;  // main thread
// kiln.types' layouts (main thread, before the stages read them through the atomics below)
uint32_t g_actor_hash = 0, g_hide_hash = 0;
uint64_t g_state_off = 0, g_hidden_off = 0, g_parent_off = 0;
int g_bit = -1;
bool g_parent_ok = false;
std::vector<uint8_t> g_actor;  // a copy of the local player's ClientActor
// the stages' slots (main thread writes them before wrapping)
std::atomic<int32_t> g_actor_slot{-1};
std::atomic<int32_t> g_link_slot{-1}, g_vhide_slot{-1};
std::atomic<uint32_t> g_hidden_at{0}, g_parent_at{0}, g_state_at{0}, g_bit_at{0};
// The local player while invisible, and whether the attachment stage has any work this step.
auto& g_local = kui::invisible::hidden_local;
std::atomic<bool> g_attach_on{false};
std::atomic<uint64_t> g_att_hid{0}, g_att_full{0};
KilnHandle g_wrap_equip = 0, g_wrap_att = 0;
bool g_att_off = false;  // main thread: the attachment stage is not on this build (said once)
uint32_t g_wrap_tries = 0;
KilnObjectRef g_ref{};
bool g_ref_open = false;
uint64_t g_session = 0, g_pre = 0;
bool g_said_on = false, g_said_att = false, g_said_full = false, g_said_detect = false;

inv::Shared<kInvMax, kLinkMax, kHidMax> g_t;  // the invisible players, the entities linked to them, what Kiln hid

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

void report(bool on, const std::string& why) {
    if (const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(ks(KILN_CAPS_SERVICE), 1))) {
        if (on) caps->report(g_owner, ks("ui.self_invisible"), KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, KilnStr{"", 0});
        else caps->report(g_owner, ks("ui.self_invisible"), KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, KilnStr{why.data(), why.size()});
    }
}

// Main thread (never inside a stage): the stages go, the row says why. What the attachment stage hid stays hidden until
// the server or the mod that drew it writes its Hide again.
void fail(const std::string& why) {
    if (g_phase.exchange(kFailed) == kFailed) return;
    g_local.store(0);
    g_attach_on.store(false);
    if (g_world) {
        for (KilnHandle h : {g_wrap_equip, g_wrap_att})
            if (h) g_world->game_program_unwrap(h);
    }
    g_wrap_equip = g_wrap_att = 0;
    logf(KILN_LOG_WARN, "render: client-side hiding of invisible players' attached items is off: %s", why.c_str());
    report(false, why);
}

// ---- the stages (the client world's slices: its thread or a game task worker, self_invisible_logic.h) ----
uint32_t KILN_CALL equip_one(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    if (!inv::is_player(e)) return 0;
    auto* slice = static_cast<KilnGameSlice*>(user);
    uint32_t size = 0;
    uint8_t writable = 0;
    const auto* actor = static_cast<const uint8_t*>(
        g_world->game_slice_slot(slice, iter, KILN_GAME_LIST_READ, g_actor_slot.load(), &size, &writable));
    const uint32_t at = g_state_at.load();
    uint64_t state = 0;
    if (actor && at + sizeof state <= size) {
        std::memcpy(&state, actor + at, sizeof state);
        g_t.detect(e, state, g_bit_at.load(), slice->step);
    }
    return 0;
}

void KILN_CALL stage_equip(KilnGameSlice* slice, void*) {
    if (!slice || slice->world_kind != KILN_WORLD_CLIENT || !slice->count || g_actor_slot.load() < 0) return;
    g_world->game_slice_iterate(slice, &equip_one, slice);
}

struct AttachFind {
    KilnGameSlice* slice;
    uint32_t local;
    uint64_t step;
};

// One entity drawn on a character: hidden while its owner is invisible, shown again after if Kiln hid it
// (self_invisible_logic.h attach_entity).
uint32_t KILN_CALL attach_one(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    auto* f = static_cast<AttachFind*>(user);
    uint32_t size = 0;
    uint8_t writable = 0;
    const auto* link = static_cast<const uint8_t*>(
        g_world->game_slice_slot(f->slice, iter, KILN_GAME_LIST_READ, g_link_slot.load(), &size, &writable));
    const uint32_t pat = g_parent_at.load();
    uint32_t parent = 0;
    if (!link || pat + sizeof parent > size) return 0;
    std::memcpy(&parent, link + pat, sizeof parent);
    const inv::Done done = inv::attach_entity(g_t, e, parent, f->local, f->step, kFresh, [&]() -> uint8_t* {
        uint32_t hsize = 0;
        uint8_t hwritable = 0;
        auto* hide = static_cast<uint8_t*>(
            g_world->game_slice_slot(f->slice, iter, KILN_GAME_LIST_WRITE, g_vhide_slot.load(), &hsize, &hwritable));
        const uint32_t at = g_hidden_at.load();
        return hide && hwritable && at < hsize ? hide + at : nullptr;  // the client world's own copy: never saved or sent
    });
    if (done == inv::Done::Hid) g_att_hid.fetch_add(1, std::memory_order_relaxed);
    else if (done == inv::Done::Full) g_att_full.fetch_add(1, std::memory_order_relaxed);
    return 0;
}

// After local_visual_equipment_hide (the outermost After): on any thread; only the slice's own Hide and atomics.
void KILN_CALL stage_attach(KilnGameSlice* slice, void*) {
    if (!g_attach_on.load(std::memory_order_relaxed) || !slice || slice->world_kind != KILN_WORLD_CLIENT || !slice->count)
        return;
    AttachFind f{slice, g_local.load(std::memory_order_relaxed), slice->step};
    g_world->game_slice_iterate(slice, &attach_one, &f);
}

// ---- the client world's Pre (main thread) ----
int32_t slot_of(int32_t program, int32_t list, const char* name) {
    KilnStr names[32];
    const int32_t n = g_world->game_program_list(KILN_WORLD_CLIENT, program, list, names, 32);
    const size_t len = std::strlen(name);
    for (int32_t i = 0; i < n && i < 32; ++i)
        if (names[i].len == len && std::memcmp(names[i].ptr, name, len) == 0) return i;
    return -1;
}

// kiln.world, kiln.client and kiln.types' layouts, once. False while something is not there yet (asked again).
bool ready() {
    if (g_world && g_client && g_bit >= 0) return true;
    if (!g_world) {
        const auto* w = static_cast<const KilnWorldApi*>(g_api->service(ks(KILN_WORLD_SERVICE), 4));
        if (!w || w->header.size < offsetof(KilnWorldApi, game_slice_slot) + sizeof(void*) ||
            w->header.size < offsetof(KilnWorldApi, ecs_snapshot) + sizeof(void*)) {
            fail("kiln.world is missing or older than 0.2.0-dev.29 (client-world wraps and ECS reads)");
            return false;
        }
        if (!(w->capabilities() & KILN_WORLD_CAP_ECS_READ)) {
            fail("kiln.world cannot read the client world's entities on this build (ECS reads off)");
            return false;
        }
        g_world = w;
        g_actor_hash = w->component_hash(ks("ClientActor"));
        g_hide_hash = w->component_hash(ks("Hide"));
    }
    if (!g_client) {
        g_client = static_cast<const KilnClientApi*>(g_api->service(ks(KILN_CLIENT_SERVICE), KILN_CLIENT_VERSION));
        if (!g_client) return false;
    }
    const KilnTypesApi* t = kiln::game_enum::types(g_api);
    if (!t) return false;  // kiln.types loads after some services: asked again next step
    uint32_t sz = 0, hsz = 0, psz = 0;
    const bool state = kiln::game_enum::field(t, "keen::ecs::ClientActor", "currentState", &g_state_off, &sz) ||
                       kiln::game_enum::field(t, "keen::ecs::BaseActor", "currentState", &g_state_off, &sz);
    const bool hidden = kiln::game_enum::field(t, "keen::ecs::Hide", "isHidden", &g_hidden_off, &hsz);
    const int64_t bit = kiln::game_enum::value(t, "keen::actor::StateFlag", "Invisible");
    if (!state || sz != 8 || !hidden || hsz != 1 || bit < 0 || bit > 63) {
        fail("the game's reflection does not have ClientActor.currentState, Hide.isHidden "
             "and StateFlag.Invisible as Kiln knows them on this build");
        return false;
    }
    // the entities drawn on a character (optional: without it their Hide is left as the server sends it)
    // kiln-game-value: not a game value: 4 is the byte size Kiln reads this 32-bit field as (the reflection gives the build's)
    g_parent_ok = kiln::game_enum::field(t, "keen::ecs::DespawnLink", "parentEntityId", &g_parent_off, &psz) && psz == 4;
    g_hidden_at.store(static_cast<uint32_t>(g_hidden_off));
    g_parent_at.store(static_cast<uint32_t>(g_parent_off));
    g_state_at.store(static_cast<uint32_t>(g_state_off));
    g_bit_at.store(static_cast<uint32_t>(bit));
    g_bit = static_cast<int>(bit);
    return true;
}

bool wrap_one(const char* program, KilnWrapStageFn fn, int32_t priority, KilnHandle* out) {
    const int32_t idx = g_world->game_program_find(KILN_WORLD_CLIENT, ks(program));
    if (idx < 0) return false;  // the client world's directory is not read yet
    const KilnResult rc = g_world->game_program_wrap(g_owner, KILN_WORLD_CLIENT, idx, KILN_WRAP_AFTER, priority, fn, nullptr, out);
    if (rc == KILN_ERR_UNAVAILABLE) {
        fail("kiln.world cannot wrap the client world's programs here (systems.wraps.client off, or native SET is loaded)");
        return false;
    }
    if (rc != KILN_OK) {
        if (++g_wrap_tries >= 5) fail(std::string("kiln.world refused the stage on ") + program + " (" + std::to_string(rc) + ")");
        return false;
    }
    g_wrap_tries = 0;
    return true;
}

// Find invisible owners using the ClientActor READ slot. The Pre still covers the local player without it.
bool wrap_equip() {
    if (g_wrap_equip) return true;
    const int32_t equip = g_world->game_program_find(KILN_WORLD_CLIENT, ks("render_equipment_models_ag2"));
    if (equip < 0) return false;
    const int32_t a = slot_of(equip, KILN_GAME_LIST_READ, "ClientActor");
    if (a < 0 && !g_said_detect) {
        g_said_detect = true;
        logf(KILN_LOG_INFO, "render: other invisible players' weapons and back items are left as the server sends them here: "
                            "render_equipment_models_ag2 no longer reads ClientActor");
    }
    g_actor_slot.store(a);
    return wrap_one("render_equipment_models_ag2", &stage_equip, 0, &g_wrap_equip);
}

// local_visual_equipment_hide, from the client world's first steps (idle until anyone is invisible): their weapons and back
// items hidden here. Made early so that an After of the same priority made later still runs before it. Off for good, with
// a line, on a build whose program or reflection is not as Kiln knows it.
bool wrap_attach() {
    if (g_wrap_att) return true;
    if (g_att_off) return false;
    const int32_t vis = g_world->game_program_find(KILN_WORLD_CLIENT, ks("local_visual_equipment_hide"));
    if (vis < 0) return false;
    const int32_t l = slot_of(vis, KILN_GAME_LIST_READ, "DespawnLink");
    const int32_t h = slot_of(vis, KILN_GAME_LIST_WRITE, "Hide");
    if (l < 0 || h < 0 || !g_parent_ok) {
        g_att_off = true;
        logf(KILN_LOG_INFO, "render: invisible players' weapons and back items are left as the server sends them here: "
                            "local_visual_equipment_hide or DespawnLink.parentEntityId is not as Kiln knows it on this build");
        return false;
    }
    g_link_slot.store(l);
    g_vhide_slot.store(h);
    return wrap_one("local_visual_equipment_hide", &stage_attach, kLastAfter, &g_wrap_att);
}

void check_stage(KilnHandle h, const char* program) {
    if (!h) return;
    KilnGameWrapInfo w{};
    w.size = sizeof w;
    if (g_world->game_wrap_info(h, &w) != KILN_OK) return;
    if (w.state == KILN_WRAP_REFUSED || w.state == KILN_WRAP_REMOVED || w.disabled != KILN_WRAP_OK)
        fail(std::string("the stage on ") + program + " stopped: " + (w.detail[0] ? w.detail : "refused or disabled"));
}

// The server holds the local player invisible now: the persistent Invisible bit of its ClientActor. While no local hold
// is active, the two bytes of its Hide are read first: a player the game does not hide is not invisible, and the 3 KB copy of
// ClientActor is left for the steps that need it.
bool local_invisible(KilnEntity local, bool active) {
    if (g_ref_open && g_ref.entity == local) {
        KilnObjectInfo info{};
        info.size = sizeof info;
        if (g_world->entity_validate(g_owner, &g_ref, &info) != KILN_OK) g_ref_open = false;
    } else {
        g_ref_open = false;
    }
    if (!g_ref_open) {
        KilnObjectRef ref{};
        ref.size = sizeof ref;
        if (g_world->entity_open(g_owner, kEpoch, KILN_WORLD_CLIENT, 0, local, &ref) != KILN_OK) return false;
        g_ref = ref;
        g_ref_open = true;
    }
    uint32_t need = 0;
    if (!active) {
        uint8_t hide[16] = {};  // kiln-game-value: not a game value: a buffer larger than keen::ecs::Hide (ecs_snapshot gives its size)
        if (g_world->ecs_snapshot(g_owner, &g_ref, g_hide_hash, hide, sizeof hide, &need) != KILN_OK || need <= g_hidden_off ||
            !hide[g_hidden_off])
            return false;
    }
    if (g_actor.empty()) g_actor.resize(4096);
    KilnResult rc = g_world->ecs_snapshot(g_owner, &g_ref, g_actor_hash, g_actor.data(), static_cast<uint32_t>(g_actor.size()), &need);
    if (rc == KILN_ERR_BUFFER_TOO_SMALL && need > g_actor.size() && need < (1u << 20)) {
        g_actor.resize(need);
        rc = g_world->ecs_snapshot(g_owner, &g_ref, g_actor_hash, g_actor.data(), static_cast<uint32_t>(g_actor.size()), &need);
    }
    if (rc != KILN_OK || need < g_state_off + 8) return false;
    uint64_t state = 0;
    std::memcpy(&state, g_actor.data() + g_state_off, sizeof state);
    return (state >> g_bit) & 1;
}

void KILN_CALL on_client_pre(const KilnTickInfo* tick, void*) {
    if (g_phase.load() == kFailed || !tick || !ready()) return;
    ++g_pre;
    const uint64_t step = tick->step;  // the step the slices of this client step carry (KilnGameSlice.step)
    const uint64_t session = g_world->game_world_session(KILN_WORLD_CLIENT);
    if (session != g_session) {  // another world: its entities are new, the stages are applied again by name
        g_session = session;
        g_ref_open = false;
        g_local.store(0);
        g_attach_on.store(false);
        g_t.clear();
    }
    if (!wrap_equip()) return;  // the finder of invisible players: on from the first steps
    const bool attach = wrap_attach();  // made early, idle while no one is invisible
    if (g_phase.load() == kFailed) return;
    g_t.purge(step, kKeep);  // between steps: the entries of entities no longer stepped go
    KilnClientState st{};
    st.size = sizeof st;
    const KilnEntity local = g_client->state(&st) == KILN_OK ? st.local_player : 0;
    const bool invisible = local && local_invisible(local, g_local.load() == local);
    // the attachment stage: while anyone is invisible, and until what Kiln hid is shown again
    g_attach_on.store(attach && g_t.attach_wanted(invisible, step, kFresh));
    g_local.store(invisible ? local : 0);
    if (invisible && !g_said_on) {
        g_said_on = true;
        g_phase.store(kRunning);
        logf(KILN_LOG_INFO, "render: local player has the server's Invisible state and Hide flag; "
                            "body visibility left to the game");
    }
    if (!g_said_att && g_att_hid.load(std::memory_order_relaxed)) {
        g_said_att = true;
        logf(KILN_LOG_INFO, "render: an invisible player's weapons and back items are hidden here (every entity drawn on them, "
                            "a mod's too; shown again when they are visible)");
    }
    if (!g_said_full && g_att_full.load(std::memory_order_relaxed)) {
        g_said_full = true;
        logf(KILN_LOG_WARN, "render: more than %u entities drawn on invisible players at once: the rest are left shown here",
             static_cast<unsigned>(kHidMax));
    }
    if (g_pre % 30 == 0) {
        check_stage(g_wrap_equip, "render_equipment_models_ag2");
        check_stage(g_wrap_att, "local_visual_equipment_hide");
    }
}

}  // namespace

namespace kui {

// No renderer calls. The sigdb feature still lists the dissolve symbols: it also gates the internal gameFunctions
// render.outlineSetDissolve*/SetTransparency (ids 588-590, locked; kept for dev.33's self-view silhouette).
bool self_invisible_init() {
    if (g_api->side() != KILN_SIDE_CLIENT) return false;
    if (!g_api->feature(ks("ui.self_invisible"))) {
        logf(KILN_LOG_INFO, "render: client-side hiding of invisible players' attached items is off on this build (ui.self_invisible)");
        return false;
    }
    KilnHandle h = 0;
    if (g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr, &h) != KILN_OK) {
        fail("the client world's tick could not be subscribed");
        return false;
    }
    g_phase.store(kWaiting);
    return true;
}

}  // namespace kui
