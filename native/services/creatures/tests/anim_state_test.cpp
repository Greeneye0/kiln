// SPDX-License-Identifier: MIT
// Animation state holds (anim_state.cpp): per-owner animationStateId overrides applied in an After stage on
// locomotion_animation, with one-shot retriggerCount bumps, root-motion mask clearing, multi-owner layers, fast slice
// skip, despawn/world-stop/owner-release cleanup, and fail-closed behaviour when reflection or slot views are absent.
// And the held graph numbers the same stage writes into the game's per-step float places (since 0.2.0-dev.33.28).
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <vector>

#include "../anim_state.cpp"

namespace kcr {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
uint64_t g_step = 0;
Layout L;
Fns fn;
Features F;
std::vector<std::pair<int, std::string>> g_logs;
void logf(int level, const char* fmt, ...) {
    char buf[512];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    g_logs.emplace_back(level, buf);
}
}  // namespace kcr

namespace {
int failures = 0, checks = 0;
#define CHECK(c)                                                     \
    do {                                                             \
        ++checks;                                                    \
        if (!(c)) {                                                  \
            ++failures;                                              \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c); \
        }                                                            \
    } while (0)

constexpr uint32_t kOffRootMotion = 0x228;
constexpr uint32_t kOffStateId = 0x22c;
constexpr uint32_t kOffRetrigger = 0x230;
constexpr uint32_t kIdle = 0x1490bed7u;
constexpr uint32_t kDieFullBody = 0x5e840c07u;
constexpr uint32_t kDeathLoop = 0x7af03811u;

constexpr uint32_t kOffNumbers = 16, kPlaces = 16, kPlaceSize = 8;

struct Entity {
    uint8_t anim[1104] = {};
    bool graph = true, moves = true;                   // ServerAnimationGraphInput; the Locomotion template component
    bool player = false;                               // PlayerState: player_daytime_animation_input_2 runs for it
    uintptr_t template_info = 0x7000;
    uint32_t generation = 1;
    uint8_t graph_guid[16] = {0xAB, 0xCD};             // AnimationGraphResourceComponent2.animationGraph
    std::vector<std::pair<uint32_t, float>> engine;    // the numbers the game writes each step
    uint32_t state() const {
        uint32_t v = 0;
        std::memcpy(&v, anim + kOffStateId, 4);
        return v;
    }
    void set_state(uint32_t v) { std::memcpy(anim + kOffStateId, &v, 4); }
    uint32_t retrigger() const {
        uint32_t v = 0;
        std::memcpy(&v, anim + kOffRetrigger, 4);
        return v;
    }
    uint8_t& root_motion() { return anim[kOffRootMotion]; }
    // server_clear_animation_graph_inputs empties the places, then the game's writers fill them from the front
    void engine_step() {
        std::memset(anim + kOffNumbers, 0, kPlaces * kPlaceSize);
        for (uint32_t i = 0; i < engine.size() && i < kPlaces; ++i) {
            std::memcpy(anim + kOffNumbers + i * kPlaceSize, &engine[i].first, 4);
            std::memcpy(anim + kOffNumbers + i * kPlaceSize + 4, &engine[i].second, 4);
        }
    }
    // player_daytime_animation_input_2, after locomotion_animation and its stages: false when no place is left for it
    bool daytime_step(uint32_t id, float value) {
        for (uint32_t i = 0; i < kPlaces; ++i) {
            uint32_t h = 0;
            std::memcpy(&h, anim + kOffNumbers + i * kPlaceSize, 4);
            if (h) continue;
            std::memcpy(anim + kOffNumbers + i * kPlaceSize, &id, 4);
            std::memcpy(anim + kOffNumbers + i * kPlaceSize + 4, &value, 4);
            return true;
        }
        return false;
    }
    std::vector<std::pair<uint32_t, float>> numbers() const {
        std::vector<std::pair<uint32_t, float>> out;
        for (uint32_t i = 0; i < kPlaces; ++i) {
            uint32_t h = 0;
            float v = 0;
            std::memcpy(&h, anim + kOffNumbers + i * kPlaceSize, 4);
            std::memcpy(&v, anim + kOffNumbers + i * kPlaceSize + 4, 4);
            if (!h) break;
            out.emplace_back(h, v);
        }
        return out;
    }
};

struct Fake {
    std::map<KilnEntity, Entity> ents;
    bool world = true, tick = true;
    bool refl_ok = true;
    bool body_row = true;
    bool directory = true;
    bool refuse_wrap = false;
    bool no_slot = false;
    int wrap_state = -1;
    int32_t wrap_stage = -1, wrap_priority = 0;
    KilnWrapStageFn stage_fn = nullptr;
    std::string view_detail;
    int iter_calls = 0;
    bool generations = true;  // kiln.world has one for an entity
    bool read_refused = false;  // kiln.world's gate is busy: no answer about any entity this time
    int marks = 0;
} g;

}  // namespace

namespace kcr {
bool on_tick() { return g.tick; }
uintptr_t world() { return g.world ? 0x2000 : 0; }
bool entity_exists(KilnEntity e) { return g.ents.count(e) != 0; }
void* component(KilnEntity e, uint32_t hash, uint32_t* size) {
    const auto it = g.ents.find(e);
    if (it != g.ents.end() && hash == ecs_hash("PlayerState") && it->second.player) return &it->second.player;
    if (it == g.ents.end() || hash != ecs_hash("ServerAnimationGraphInput") || !it->second.graph) return nullptr;
    if (size) *size = sizeof it->second.anim;
    return it->second.anim;
}
bool seh_record_template(uintptr_t, uint32_t e, uintptr_t* out) {
    const auto it = g.ents.find(e);
    *out = it == g.ents.end() ? 0 : it->second.template_info;
    return it != g.ents.end();
}
bool seh_template_component(uintptr_t, uint32_t hash, uint32_t e, void** out) {
    *out = nullptr;
    const auto it = g.ents.find(e);
    if (it == g.ents.end()) return false;
    if (hash == ecs_hash("Locomotion") && it->second.moves) *out = &it->second.moves;
    if (hash == ecs_hash("AnimationGraphResourceComponent2") && it->second.graph) *out = it->second.graph_guid;
    return *out != nullptr;
}
bool seh_read(const void* p, void* out, size_t n) {
    std::memcpy(out, p, n);
    return true;
}
bool type_info(std::string_view qname, TypeInfo* out, std::string* err) {
    uint32_t size = 0;
    if (qname == "keen::ecs::ServerAnimationGraphInput") size = 1104;
    if (qname == "keen::AnimationGraphFloatInput") size = kPlaceSize;
    if (qname == "keen::ecs::AnimationGraphResourceComponent2") size = 40;
    if (!g.refl_ok || !size) {
        if (err) *err = "missing type";
        return false;
    }
    out->qname = std::string(qname);
    out->size = size;
    out->record = 1;
    return true;
}
bool field_layout(const TypeInfo& t, std::string_view name, uint32_t* offset, uint32_t* size) {
    if (!g.refl_ok) return false;
    auto at = [&](uint32_t o, uint32_t n) {
        *offset = o;
        *size = n;
        return true;
    };
    if (t.qname == "keen::AnimationGraphFloatInput")
        return name == "hash" ? at(0, 4) : name == "value" ? at(4, 4) : false;
    if (t.qname == "keen::ecs::AnimationGraphResourceComponent2") return name == "animationGraph" ? at(0, 16) : false;
    if (t.qname != "keen::ecs::ServerAnimationGraphInput") return false;
    if (name == "animationInputs.floatInputs") return at(kOffNumbers, kPlaces * kPlaceSize);
    if (name == "animationStateId") {
        *offset = kOffStateId;
        *size = 4;
        return true;
    }
    if (name == "retriggerCount") {
        *offset = kOffRetrigger;
        *size = 4;
        return true;
    }
    if (name == "animationRootMotionMask") {
        *offset = kOffRootMotion;
        *size = 1;
        return true;
    }
    return false;
}
}  // namespace kcr

namespace {
using namespace kcr;

int32_t KILN_CALL f_program_find(uint32_t kind, KilnStr name) {
    return kind == KILN_WORLD_SERVER && g.directory && sv(name) == "locomotion_animation" ? 77 : -1;
}
int32_t KILN_CALL f_program_list(uint32_t, int32_t index, int32_t list, KilnStr* names, uint32_t cap) {
    static const char* write[] = {"ClientLocomotion", "ServerAnimationGraphInput"};
    if (index != 77 || list != KILN_GAME_LIST_WRITE) return 0;
    for (uint32_t i = 0; i < 2 && i < cap; ++i) names[i] = kstr(write[i]);
    return 2;
}
KilnResult KILN_CALL f_wrap(KilnOwner, uint32_t kind, int32_t index, int32_t st, int32_t prio, KilnWrapStageFn fn_, void*, KilnHandle* out) {
    if (g.refuse_wrap || kind != KILN_WORLD_SERVER || index != 77) return KILN_ERR_UNAVAILABLE;
    g.wrap_state = KILN_WRAP_PENDING;
    g.wrap_stage = st;
    g.wrap_priority = prio;
    g.stage_fn = fn_;
    *out = 9;
    return KILN_OK;
}
KilnResult KILN_CALL f_wrap_info(KilnHandle h, KilnGameWrapInfo* out) {
    if (h != 9 || g.wrap_state < 0) return KILN_ERR_NOT_FOUND;
    out->state = static_cast<uint32_t>(g.wrap_state);
    out->disabled = KILN_WRAP_OK;
    std::snprintf(out->detail, sizeof out->detail, "%s",
                  g.wrap_state == KILN_WRAP_ACTIVE ? g.view_detail.c_str() : "pending");
    return KILN_OK;
}

struct FakeSlice {
    KilnGameSlice s{};
    std::vector<KilnEntity> ids;
    std::vector<uint32_t> strided;  // stride 16 bytes (4 uint32_ts per entity)
};

KilnResult KILN_CALL f_slice_iterate(KilnGameSlice* s, KilnSliceEntityFn each_, void* user) {
    ++g.iter_calls;
    auto* fs = reinterpret_cast<FakeSlice*>(s);
    for (uint32_t row = 0; row < fs->ids.size(); ++row) {
        uint64_t iter[2] = {row, 0};
        if (each_(iter, row, fs->ids[row], user)) break;
    }
    return KILN_OK;
}
void* KILN_CALL f_slice_slot(KilnGameSlice* s, const uint64_t* iter, int32_t list, int32_t i, uint32_t* size, uint8_t* writable) {
    auto* fs = reinterpret_cast<FakeSlice*>(s);
    if (g.no_slot || list != KILN_GAME_LIST_WRITE || i != 1) return nullptr;
    Entity& x = g.ents[fs->ids[iter[0]]];
    *size = sizeof x.anim;
    *writable = 1;
    return x.anim;
}
KilnResult KILN_CALL f_slice_mark(KilnGameSlice*, const uint64_t*, int32_t, int32_t) {
    ++g.marks;
    return KILN_ERR_UNAVAILABLE;  // untracked component (exact engine behaviour for ServerAnimationGraphInput)
}
KilnResult KILN_CALL f_entity_open(KilnOwner, uint64_t, uint32_t, uint64_t, KilnEntity e, KilnObjectRef* out) {
    const auto it = g.ents.find(e);
    if (g.read_refused) return KILN_ERR_UNAVAILABLE;
    if (it == g.ents.end()) return KILN_ERR_NOT_FOUND;
    out->entity = e;
    out->generation = g.generations ? it->second.generation : 0;
    return KILN_OK;
}

KilnWorldApi g_world_api{};
KilnCapsApi g_caps_api{};
KilnApi g_core{};
KilnWorldEventFn g_world_fn = nullptr;

KilnResult KILN_CALL c_find(KilnStr name, KilnCapRow* out) {
    if (sv(name) != "villagers.combat.body" || !g.body_row) return KILN_ERR_NOT_FOUND;
    out->state = KILN_CAP_AVAILABLE;
    return KILN_OK;
}
struct Row {
    uint32_t state = UINT32_MAX, reason = 0;
    std::string text;
    int reports = 0;
} g_row;
KilnResult KILN_CALL c_report(KilnOwner, KilnStr name, uint32_t state, uint32_t reason, KilnStr text) {
    CHECK(sv(name) == "creatures.animation");
    CHECK((reason == KILN_CAP_REASON_NONE) == (state == KILN_CAP_AVAILABLE));
    g_row = Row{state, reason, std::string(sv(text)), g_row.reports + 1};
    return KILN_OK;
}
const void* KILN_CALL a_service(KilnStr name, uint32_t) {
    if (sv(name) == KILN_WORLD_SERVICE) return &g_world_api;
    if (sv(name) == KILN_CAPS_SERVICE) return &g_caps_api;
    return nullptr;
}
KilnResult KILN_CALL a_subscribe_world(KilnOwner, KilnWorldEventFn f, void*, KilnHandle* h) {
    g_world_fn = f;
    *h = 1;
    return KILN_OK;
}

void boot() {
    g_world_api.header.size = sizeof g_world_api;
    g_world_api.game_program_find = &f_program_find;
    g_world_api.game_program_list = &f_program_list;
    g_world_api.game_program_wrap = &f_wrap;
    g_world_api.game_wrap_info = &f_wrap_info;
    g_world_api.game_slice_iterate = &f_slice_iterate;
    g_world_api.game_slice_slot = &f_slice_slot;
    g_world_api.game_slice_mark = &f_slice_mark;
    g_world_api.entity_open = &f_entity_open;
    g_caps_api.header.size = sizeof g_caps_api;
    g_caps_api.find = &c_find;
    g_caps_api.report = &c_report;
    g_core.size = sizeof g_core;
    g_core.service = &a_service;
    g_core.subscribe_world = &a_subscribe_world;
    g_api = &g_core;
    anim_state_init(&g_core);
}

void fresh(Fake f = Fake{}) {
    g = std::move(f);
    kcr::g_holds.clear();
    kcr::g_layout_tried = false;
    kcr::g_off_state = -1;
    kcr::g_off_retrigger = -1;
    kcr::g_off_root_motion = -1;
    kcr::g_layout_err.clear();
    kcr::g_numbers.clear();
    kcr::g_number_of.clear();
    kcr::g_numbers_tried = false;
    kcr::g_off_numbers = -1;
    kcr::g_numbers_err.clear();
    kcr::g_state = KILN_VILLAGER_BRAINS_OFF;
    kcr::s_state = KILN_VILLAGER_BRAINS_OFF;
    kcr::g_armed = -1;
    kcr::g_wrap = 0;
    kcr::g_list = -1;
    kcr::g_slot = -1;
    kcr::g_logs.clear();
    kcr::s_slices = 0;
    kcr::s_writes = 0;
    kcr::s_retriggers = 0;
    kcr::s_slot_misses = 0;
    kcr::s_held = 0;
    kcr::g_left.clear();
    kcr::g_restarts.clear();
    kcr::g_row_state = kcr::kNoReport;
    g_row = Row{};
    kcr::publish();
}

void run_locomotion_slice(std::vector<KilnEntity> ids, uint32_t loco_state = kIdle) {
    // Simulate locomotion_animation writing its normal locomotion state first, then our After stage runs.
    for (KilnEntity e : ids) {
        g.ents[e].engine_step();
        g.ents[e].set_state(loco_state);
    }
    FakeSlice fs{};
    fs.ids = ids;
    fs.strided.resize(ids.size() * 4, 0);
    for (size_t i = 0; i < ids.size(); ++i) fs.strided[i * 4] = ids[i];
    fs.s.size = sizeof fs.s;
    fs.s.world_kind = KILN_WORLD_SERVER;
    fs.s.count = static_cast<uint32_t>(ids.size());
    fs.s.entity_ids = fs.strided.empty() ? nullptr : fs.strided.data();
    fs.s.entity_stride = 16;
    fs.s.stage = KILN_WRAP_AFTER;
    if (g.stage_fn) g.stage_fn(&fs.s, nullptr);
}

KilnAnimStateStatus status() {
    KilnAnimStateStatus s{};
    s.size = sizeof s;
    CHECK(anim_state_status_api(&s) == KILN_OK);
    return s;
}

void test_downed_fall_idle_clear_and_retrigger() {
    fresh();
    g.ents[1268].root_motion() = 3;  // interrupted mid-swing attack with root motion active
    anim_state_pre();
    CHECK(g.wrap_stage == KILN_WRAP_AFTER);
    CHECK(status().state == KILN_VILLAGER_BRAINS_PENDING);
    g.wrap_state = KILN_WRAP_ACTIVE;
    anim_state_pre();
    CHECK(status().state == KILN_VILLAGER_BRAINS_ACTIVE);

    // Enter Downed: Fall (Die_FullBody) with RETRIGGER
    CHECK(anim_state_set_api(10, 1268, kDieFullBody, KILN_ANIM_STATE_RETRIGGER) == KILN_OK);
    uint32_t got = 0;
    CHECK(anim_state_get_api(1268, &got) == KILN_OK && got == kDieFullBody);

    // Tick 1: overwrites Idle with Die_FullBody, bumps retriggerCount once, clears root motion mask
    run_locomotion_slice({1268});
    CHECK(g.ents[1268].state() == kDieFullBody);
    CHECK(g.ents[1268].retrigger() == 1);
    CHECK(g.ents[1268].root_motion() == 0);

    // Tick 2: still overwrites Idle with Die_FullBody, does NOT bump retriggerCount again
    run_locomotion_slice({1268});
    CHECK(g.ents[1268].state() == kDieFullBody);
    CHECK(g.ents[1268].retrigger() == 1);

    // Transition to Death_Loop (no RETRIGGER): overwrites state, does NOT bump retriggerCount
    CHECK(anim_state_set_api(10, 1268, kDeathLoop, 0) == KILN_OK);
    run_locomotion_slice({1268});
    CHECK(g.ents[1268].state() == kDeathLoop);
    CHECK(g.ents[1268].retrigger() == 1);

    // Unrelated slice is fast-skipped before calling game_slice_iterate
    g.ents[2000].set_state(kIdle);
    const int before_iter = g.iter_calls;
    run_locomotion_slice({2000});
    CHECK(g.iter_calls == before_iter);
    CHECK(g.ents[2000].state() == kIdle);

    // Exit Downed (clear hold): locomotion_animation's Idle survives untouched
    CHECK(anim_state_set_api(10, 1268, 0, 0) == KILN_OK);
    CHECK(anim_state_get_api(1268, &got) == KILN_OK && got == 0);
    run_locomotion_slice({1268});
    CHECK(g.ents[1268].state() == kIdle);
    CHECK(g.ents[1268].retrigger() == 1);

    // Second downing retriggers Die_FullBody cleanly
    CHECK(anim_state_set_api(10, 1268, kDieFullBody, KILN_ANIM_STATE_RETRIGGER) == KILN_OK);
    run_locomotion_slice({1268});
    CHECK(g.ents[1268].state() == kDieFullBody);
    CHECK(g.ents[1268].retrigger() == 2);
}

void test_multi_owner_and_cleanup() {
    fresh();
    g.ents[50];
    anim_state_pre();
    g.wrap_state = KILN_WRAP_ACTIVE;
    anim_state_pre();

    // Owner 1 holds Die_FullBody (retrigger consumed)
    CHECK(anim_state_set_api(1, 50, kDieFullBody, KILN_ANIM_STATE_RETRIGGER) == KILN_OK);
    run_locomotion_slice({50});
    CHECK(g.ents[50].state() == kDieFullBody && g.ents[50].retrigger() == 1);

    // Owner 2 overrides with Death_Loop (retrigger consumed)
    CHECK(anim_state_set_api(2, 50, kDeathLoop, KILN_ANIM_STATE_RETRIGGER) == KILN_OK);
    run_locomotion_slice({50});
    CHECK(g.ents[50].state() == kDeathLoop && g.ents[50].retrigger() == 2);

    // Owner 2 releases: Owner 1 comes back WITHOUT retriggering Owner 1 again
    anim_state_release_owner(2);
    run_locomotion_slice({50});
    CHECK(g.ents[50].state() == kDieFullBody && g.ents[50].retrigger() == 2);

    // Revoked owner cannot set new hold, but clearing still succeeds
    kiln::retire::mark(300);
    CHECK(anim_state_set_api(300, 50, kDeathLoop, 0) == KILN_ERR_REVOKED);
    CHECK(anim_state_set_api(300, 50, 0, 0) == KILN_OK);

    // Despawn cleanup in anim_state_pre
    g.ents.erase(50);
    anim_state_pre();
    uint32_t got = 1;
    CHECK(anim_state_get_api(50, &got) == KILN_OK && got == 0);
    CHECK(status().held == 0);

    // World stop clears all holds
    g.ents[51];
    CHECK(anim_state_set_api(1, 51, kDieFullBody, 0) == KILN_OK);
    CHECK(status().held == 1);
    const KilnWorldEvent stop{sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, KILN_WORLD_SERVER, 1, 0x2000};
    g_world_fn(&stop, nullptr);
    CHECK(status().held == 0);
    CHECK(anim_state_get_api(51, &got) == KILN_OK && got == 0);
}

void test_errors_and_fail_closed() {
    fresh();
    g.ents[99];

    // Thread / argument / entity validation
    g.tick = false;
    CHECK(anim_state_set_api(1, 99, kDieFullBody, 0) == KILN_ERR_WRONG_THREAD);
    g.tick = true;
    CHECK(anim_state_set_api(0, 99, kDieFullBody, 0) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(anim_state_set_api(1, 0, kDieFullBody, 0) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(anim_state_set_api(1, 9999, kDieFullBody, 0) == KILN_ERR_NOT_FOUND);

    // Missing reflection fails closed
    fresh();
    g.refl_ok = false;
    g.ents[99];
    CHECK(anim_state_set_api(1, 99, kDieFullBody, 0) == KILN_ERR_UNAVAILABLE);

    // No slot view fails closed
    fresh();
    g.ents[99];
    anim_state_pre();
    g.wrap_state = KILN_WRAP_ACTIVE;
    g.view_detail = "no slot view: mismatch";
    anim_state_pre();
    CHECK(status().state == KILN_VILLAGER_BRAINS_FAILED);
    CHECK(anim_state_set_api(1, 99, kDieFullBody, 0) == KILN_ERR_UNAVAILABLE);
}

// A restart of whatever the graph shows: one bump, no hold, the state stays the game's.
void test_restart_the_shown_state() {
    fresh();
    g.ents[70];
    g.ents[71];
    anim_state_pre();
    g.wrap_state = KILN_WRAP_ACTIVE;
    anim_state_pre();

    CHECK(anim_state_set_api(10, 70, 0, KILN_ANIM_STATE_RESTART_SHOWN) == KILN_OK);
    CHECK(anim_state_set_api(11, 70, 0, KILN_ANIM_STATE_RESTART_SHOWN) == KILN_OK);  // twice in one step: one restart
    uint32_t got = 1;
    CHECK(anim_state_get_api(70, &got) == KILN_OK && got == 0);  // nothing is held
    CHECK(status().held == 0);
    run_locomotion_slice({70, 71});
    CHECK(g.ents[70].state() == kIdle && g.ents[70].retrigger() == 1);
    CHECK(g.ents[71].retrigger() == 0);
    run_locomotion_slice({70});
    CHECK(g.ents[70].retrigger() == 1);  // once
    anim_state_pre();                    // taken: forgotten
    CHECK(kcr::g_restarts.empty());

    // a restart drops no hold, and beside a hold it restarts the held state
    CHECK(anim_state_set_api(10, 70, kDeathLoop, 0) == KILN_OK);
    CHECK(anim_state_set_api(10, 70, 0, KILN_ANIM_STATE_RESTART_SHOWN) == KILN_OK);
    CHECK(anim_state_get_api(70, &got) == KILN_OK && got == kDeathLoop);
    run_locomotion_slice({70});
    CHECK(g.ents[70].state() == kDeathLoop && g.ents[70].retrigger() == 2);

    // asked again after it was taken: again
    anim_state_pre();
    CHECK(anim_state_set_api(10, 70, 0, KILN_ANIM_STATE_RESTART_SHOWN) == KILN_OK);
    run_locomotion_slice({70});
    CHECK(g.ents[70].retrigger() == 3);

    // refusals, and a creature that goes away takes its restart with it
    CHECK(anim_state_set_api(10, 9999, 0, KILN_ANIM_STATE_RESTART_SHOWN) == KILN_ERR_NOT_FOUND);
    kiln::retire::mark(301);
    CHECK(anim_state_set_api(301, 70, 0, KILN_ANIM_STATE_RESTART_SHOWN) == KILN_ERR_REVOKED);
    CHECK(anim_state_set_api(10, 71, 0, KILN_ANIM_STATE_RESTART_SHOWN) == KILN_OK);
    g.ents.erase(71);
    anim_state_pre();
    CHECK(kcr::g_restarts.empty());
}

// ---- held graph numbers ----

constexpr uint32_t kTurn = 0x11111111u, kClimb = 0x22222222u, kLeanYaw = 0x399D81A5u;

// A creature the game gives twelve numbers each step, as a moving one.
void moving_creature(KilnEntity e) {
    Entity& x = g.ents[e];
    x.engine.clear();
    x.engine.emplace_back(kLeanYaw, 0.25f);
    for (uint32_t i = 1; i < 12; ++i) x.engine.emplace_back(0x1000u + i, static_cast<float>(i));
}

void arm() {
    anim_state_pre();
    g.wrap_state = KILN_WRAP_ACTIVE;
    anim_state_pre();
}

struct Held {
    KilnResult rc;
    uint64_t id;
    std::string why;
};
Held hold(KilnOwner owner, KilnEntity e, uint32_t input, float value, int32_t priority = 0) {
    uint64_t id = 99;
    KilnStr why{};
    const KilnResult rc = graph_input_hold_api(owner, e, input, value, priority, &id, &why);
    return {rc, id, std::string(sv(why))};
}
uint32_t state_of(KilnOwner owner, uint64_t id) {
    uint32_t s = 99;
    CHECK(graph_input_hold_state_api(owner, id, &s) == KILN_OK);
    return s;
}
// The graph's number, or a mark no test writes when nothing gives it.
float number_of(KilnEntity e, uint32_t input) {
    float v = -1234.f;
    const KilnResult rc = graph_input_get_api(e, input, &v);
    return rc == KILN_OK ? v : rc == KILN_ERR_NOT_FOUND ? -1234.f : -5678.f;
}
int places_of(KilnEntity e, uint32_t input) {
    int n = 0;
    for (const auto& [h, v] : g.ents[e].numbers()) n += h == input;
    return n;
}

void test_numbers_hold_set_release() {
    fresh();
    moving_creature(7);
    const auto engine = g.ents[7].engine;

    const Held turn = hold(1, 7, kTurn, 0.5f);
    CHECK(turn.rc == KILN_OK && turn.id != 0 && turn.why.empty());
    CHECK(g.wrap_stage == KILN_WRAP_AFTER);  // the first hold asks for the stage
    CHECK(state_of(1, turn.id) == KILN_GRAPH_INPUT_WAITING);
    CHECK(number_of(7, kTurn) == -1234.f);  // from the next step on
    arm();

    g.marks = 0;
    run_locomotion_slice({7});
    CHECK(number_of(7, kTurn) == 0.5f);
    CHECK(state_of(1, turn.id) == KILN_GRAPH_INPUT_APPLIED);
    CHECK(g.ents[7].numbers().size() == 13 && g.marks == 1);
    for (size_t i = 0; i < engine.size(); ++i) CHECK(g.ents[7].numbers()[i] == engine[i]);
    CHECK(g.ents[7].state() == kIdle && g.ents[7].retrigger() == 0);  // a number alone leaves the state alone

    CHECK(graph_input_set_api(1, turn.id, -1.0f) == KILN_OK);
    run_locomotion_slice({7});
    CHECK(number_of(7, kTurn) == -1.0f && places_of(7, kTurn) == 1);
    CHECK(graph_input_set_api(1, turn.id, 0.0f) == KILN_OK);  // 0 is a number like any other
    run_locomotion_slice({7});
    CHECK(number_of(7, kTurn) == 0.0f && g.ents[7].numbers().size() == 13);

    CHECK(graph_input_release_api(1, turn.id) == KILN_OK);
    CHECK(graph_input_release_api(1, turn.id) == KILN_ERR_NOT_FOUND);
    CHECK(graph_input_set_api(1, turn.id, 1.0f) == KILN_ERR_NOT_FOUND);
    run_locomotion_slice({7});
    CHECK(number_of(7, kTurn) == -1234.f && g.ents[7].numbers().size() == 12);
}

void test_numbers_over_the_games_and_priorities() {
    fresh();
    moving_creature(8);
    const Held lean = hold(1, 8, kLeanYaw, 1.0f);
    arm();
    run_locomotion_slice({8});
    CHECK(number_of(8, kLeanYaw) == 1.0f && places_of(8, kLeanYaw) == 1 && g.ents[8].numbers().size() == 12);
    CHECK(graph_input_release_api(1, lean.id) == KILN_OK);
    run_locomotion_slice({8});
    CHECK(number_of(8, kLeanYaw) == 0.25f);  // the game's again, nothing written back

    // Equal priority keeps the first; a higher one wins; its release gives the number back
    const Held a = hold(1, 8, kTurn, 1.0f), b = hold(2, 8, kTurn, 2.0f);
    CHECK(a.rc == KILN_OK && b.rc == KILN_OK && a.id != b.id);
    run_locomotion_slice({8});
    CHECK(number_of(8, kTurn) == 1.0f);
    CHECK(state_of(1, a.id) == KILN_GRAPH_INPUT_APPLIED && state_of(2, b.id) == KILN_GRAPH_INPUT_OUTRANKED);
    CHECK(graph_input_set_api(2, b.id, 2.5f) == KILN_OK);  // a waiting hold keeps its value for later
    const Held c = hold(3, 8, kTurn, 3.0f, 5);
    run_locomotion_slice({8});
    CHECK(number_of(8, kTurn) == 3.0f && places_of(8, kTurn) == 1);
    CHECK(state_of(1, a.id) == KILN_GRAPH_INPUT_OUTRANKED && state_of(3, c.id) == KILN_GRAPH_INPUT_APPLIED);
    CHECK(graph_input_release_api(3, c.id) == KILN_OK);
    CHECK(state_of(1, a.id) == KILN_GRAPH_INPUT_WAITING);  // its turn, from the next step on
    run_locomotion_slice({8});
    CHECK(number_of(8, kTurn) == 1.0f);
    CHECK(graph_input_release_api(1, a.id) == KILN_OK);
    run_locomotion_slice({8});
    CHECK(number_of(8, kTurn) == 2.5f && state_of(2, b.id) == KILN_GRAPH_INPUT_APPLIED);

    // another owner's hold is not there for this one
    uint32_t s = 0;
    CHECK(graph_input_set_api(1, b.id, 9.0f) == KILN_ERR_NOT_FOUND);
    CHECK(graph_input_release_api(1, b.id) == KILN_ERR_NOT_FOUND);
    CHECK(graph_input_hold_state_api(1, b.id, &s) == KILN_ERR_NOT_FOUND);
}

void test_numbers_places() {
    fresh();
    moving_creature(9);
    arm();
    run_locomotion_slice({9});  // the game's twelve are in the component
    Held own[4];
    for (uint32_t i = 0; i < 4; ++i) {
        own[i] = hold(1, 9, 0x2000u + i, 1.0f);
        CHECK(own[i].rc == KILN_OK);
    }
    const Held fifth = hold(1, 9, 0x2004u, 1.0f);
    CHECK(fifth.rc == KILN_ERR_BUFFER_TOO_SMALL && fifth.id == 0 && fifth.why.find("no place free") == 0);
    CHECK(hold(2, 9, 0x2000u, 4.0f).rc == KILN_OK);    // a number already held needs no new place
    CHECK(hold(1, 9, kLeanYaw, 0.5f).rc == KILN_OK);  // nor does one the game gives
    run_locomotion_slice({9});
    CHECK(g.ents[9].numbers().size() == 16);
    for (uint32_t i = 0; i < 4; ++i) CHECK(state_of(1, own[i].id) == KILN_GRAPH_INPUT_APPLIED);

    // The game takes every place itself: ours are not written, and none of the game's is overwritten
    g.ents[9].engine.clear();
    for (uint32_t i = 0; i < 16; ++i) g.ents[9].engine.emplace_back(0x3000u + i, static_cast<float>(i));
    run_locomotion_slice({9});
    CHECK(g.ents[9].numbers() == g.ents[9].engine);
    for (uint32_t i = 0; i < 4; ++i) CHECK(state_of(1, own[i].id) == KILN_GRAPH_INPUT_NO_PLACE);
    // one place free again: the hold that was first in line takes it
    g.ents[9].engine.pop_back();
    run_locomotion_slice({9});
    CHECK(state_of(1, own[0].id) == KILN_GRAPH_INPUT_APPLIED && state_of(1, own[1].id) == KILN_GRAPH_INPUT_NO_PLACE);
}

// The one number the game adds after the stage goes to players: a hold never takes its place.
void test_numbers_leave_a_player_the_games_last_place() {
    constexpr uint32_t kDaytime = 0x5151u;
    fresh();
    moving_creature(20);
    Entity& p = g.ents[20];
    p.player = true;
    for (uint32_t i = 12; i < 14; ++i) p.engine.emplace_back(0x1000u + i, 1.0f);  // fourteen before the stage
    arm();
    const Held a = hold(1, 20, kTurn, 0.5f), b = hold(1, 20, kClimb, 0.5f);
    CHECK(a.rc == KILN_OK && b.rc == KILN_OK);
    run_locomotion_slice({20});
    CHECK(state_of(1, a.id) == KILN_GRAPH_INPUT_APPLIED && state_of(1, b.id) == KILN_GRAPH_INPUT_NO_PLACE);
    CHECK(p.daytime_step(kDaytime, 0.75f) && number_of(20, kDaytime) == 0.75f);
    // with the game's number in the table, a further one is refused at once
    CHECK(graph_input_release_api(1, b.id) == KILN_OK);
    CHECK(hold(1, 20, kClimb, 0.5f).rc == KILN_ERR_BUFFER_TOO_SMALL);
    // a number the game gives needs no place, also on a full table
    p.engine.emplace_back(0x2222u, 1.0f);
    const Held lean = hold(1, 20, kLeanYaw, 0.5f);
    run_locomotion_slice({20});
    CHECK(state_of(1, lean.id) == KILN_GRAPH_INPUT_APPLIED && state_of(1, a.id) == KILN_GRAPH_INPUT_NO_PLACE);
    CHECK(p.daytime_step(kDaytime, 0.75f));
    // a creature has no such program: it gives all of its places
    moving_creature(21);
    for (uint32_t i = 12; i < 15; ++i) g.ents[21].engine.emplace_back(0x1000u + i, 1.0f);
    const Held c = hold(1, 21, kTurn, 0.5f);
    run_locomotion_slice({21});
    CHECK(state_of(1, c.id) == KILN_GRAPH_INPUT_APPLIED && g.ents[21].numbers().size() == 16);
}

// A released number is still in the places until the next step: it doesn't count against the next hold.
void test_numbers_release_frees_the_place_at_once() {
    fresh();
    moving_creature(22);
    arm();
    Held own[4];
    for (uint32_t i = 0; i < 4; ++i) own[i] = hold(1, 22, 0x2000u + i, 1.0f);
    const Held lean = hold(1, 22, kLeanYaw, 1.0f);
    run_locomotion_slice({22});
    CHECK(hold(1, 22, kTurn, 1.0f).rc == KILN_ERR_BUFFER_TOO_SMALL);
    CHECK(graph_input_release_api(1, lean.id) == KILN_OK);  // the game's own number: no place comes free
    CHECK(hold(1, 22, kTurn, 1.0f).rc == KILN_ERR_BUFFER_TOO_SMALL);
    CHECK(graph_input_release_api(1, own[0].id) == KILN_OK);
    const Held next = hold(1, 22, kTurn, 1.0f);
    CHECK(next.rc == KILN_OK && hold(1, 22, kClimb, 1.0f).rc == KILN_ERR_BUFFER_TOO_SMALL);
    run_locomotion_slice({22});
    CHECK(state_of(1, next.id) == KILN_GRAPH_INPUT_APPLIED && number_of(22, 0x2000u) == -1234.f);
}

// kiln.world may refuse a read once (its gate is busy): that is no despawn.
void test_a_refused_read_keeps_the_holds() {
    fresh();
    moving_creature(23);
    const Held h = hold(1, 23, kTurn, 1.0f);
    CHECK(anim_state_set_api(1, 23, kDeathLoop, 0) == KILN_OK);
    arm();
    g.read_refused = true;
    anim_state_pre();
    run_locomotion_slice({23});
    CHECK(number_of(23, kTurn) == 1.0f && g.ents[23].state() == kDeathLoop);
    // held while the read was refused: its generation is learned later, and still tells a new creature apart
    const Held late = hold(1, 23, kClimb, 1.0f);
    moving_creature(24);
    const Held blind = hold(1, 24, kTurn, 1.0f);
    g.read_refused = false;
    anim_state_pre();
    CHECK(graph_input_set_api(1, late.id, 2.0f) == KILN_OK && graph_input_set_api(1, blind.id, 2.0f) == KILN_OK);
    ++g.ents[24].generation;
    anim_state_pre();
    CHECK(graph_input_set_api(1, blind.id, 2.0f) == KILN_ERR_NOT_FOUND && graph_input_set_api(1, h.id, 2.0f) == KILN_OK);
    // the same creature after its template was made anew: its generation says it is the same
    g.ents[23].template_info = 0x9000;
    anim_state_pre();
    CHECK(graph_input_set_api(1, h.id, 2.0f) == KILN_OK);
}

// A held state belongs to its creature, not to the number the game gives the next one.
void test_a_reused_id_has_no_held_state() {
    fresh();
    g.ents[60];
    arm();
    CHECK(anim_state_set_api(1, 60, kDeathLoop, 0) == KILN_OK);
    ++g.ents[60].generation;
    anim_state_pre();
    run_locomotion_slice({60});
    uint32_t got = 1;
    CHECK(g.ents[60].state() == kIdle && anim_state_get_api(60, &got) == KILN_OK && got == 0 && status().held == 0);
    // set again before the Pre that would notice: the old creature's holds of every owner go
    CHECK(anim_state_set_api(1, 60, kDeathLoop, 0) == KILN_OK);
    ++g.ents[60].generation;
    CHECK(anim_state_set_api(2, 60, kDieFullBody, 0) == KILN_OK);
    CHECK(anim_state_set_api(2, 60, 0, 0) == KILN_OK);
    CHECK(anim_state_get_api(60, &got) == KILN_OK && got == 0);
}

// A mod's program may hold and release on the tick thread while the step's other slices read the snapshot.
void test_a_snapshot_lives_until_the_next_pre() {
    fresh();
    moving_creature(25);
    const Held h = hold(1, 25, kTurn, 1.0f);
    arm();
    const Snapshot* read = g_live.load();
    for (int i = 0; i < 4; ++i) {
        const Held x = hold(1, 25, kClimb, 1.0f);
        CHECK(graph_input_release_api(1, x.id) == KILN_OK);
    }
    bool kept = false;
    for (const auto& r : kcr::g_retired) kept |= r.get() == read;
    CHECK(kept && kcr::g_retired.size() >= 8);
    anim_state_pre();
    CHECK(kcr::g_retired.empty() && graph_input_set_api(1, h.id, 2.0f) == KILN_OK);
}

void test_the_capability_row() {
    fresh();
    g.body_row = false;
    g.directory = false;
    anim_state_pre();
    CHECK(g_row.reports == 0);  // nothing to say before the world lists its programs (init said: pending)
    g.directory = true;
    anim_state_pre();
    CHECK(g_row.state == KILN_CAP_AVAILABLE && g_row.reports == 1 && g.wrap_state < 0);  // known without a hold, and no stage for it
    moving_creature(26);
    const Held h = hold(1, 26, kTurn, 1.0f);
    arm();
    CHECK(g_row.reports == 1);
    // the stage breaks: the row says so, and so does a hold that nothing writes any more
    g.view_detail = "no slot view: mismatch";
    anim_state_pre();
    CHECK(g_row.state == KILN_CAP_UNAVAILABLE && g_row.reason == KILN_CAP_REASON_FAULTED);
    CHECK(g_row.text.find("are not written: ") != std::string::npos && g_row.text.find("no slot view") != std::string::npos);
    uint32_t s = 0;
    CHECK(graph_input_hold_state_api(1, h.id, &s) == KILN_ERR_UNAVAILABLE);
    CHECK(graph_input_release_api(1, h.id) == KILN_OK);

    fresh();
    g.body_row = false;
    g.refl_ok = false;
    anim_state_pre();
    CHECK(g_row.state == KILN_CAP_UNAVAILABLE && g_row.reason == KILN_CAP_REASON_SYMBOL_MISSING && g_row.text.find("reflection unavailable") != std::string::npos);
}

void test_numbers_refusals_and_life() {
    fresh();
    moving_creature(10);
    CHECK(hold(0, 10, kTurn, 1.0f).rc == KILN_ERR_INVALID_ARGUMENT);
    CHECK(hold(1, 0, kTurn, 1.0f).rc == KILN_ERR_INVALID_ARGUMENT);
    CHECK(hold(1, 10, 0, 1.0f).rc == KILN_ERR_INVALID_ARGUMENT);
    CHECK(hold(1, 10, kTurn, std::nanf("")).rc == KILN_ERR_INVALID_ARGUMENT);
    CHECK(hold(1, 10, kTurn, INFINITY).why == "the value must be a finite number");
    CHECK(graph_input_hold_api(1, 10, kTurn, 1.0f, 0, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    g.tick = false;
    CHECK(hold(1, 10, kTurn, 1.0f).rc == KILN_ERR_WRONG_THREAD);
    g.tick = true;
    g.world = false;
    CHECK(hold(1, 10, kTurn, 1.0f).rc == KILN_ERR_UNAVAILABLE);
    g.world = true;
    CHECK(hold(1, 4242, kTurn, 1.0f).why == "no such creature");
    g.ents[11].graph = false;
    CHECK(hold(1, 11, kTurn, 1.0f).why == "this body has no animation graph");
    g.ents[12].moves = false;
    const Held still = hold(1, 12, kTurn, 1.0f);
    CHECK(still.rc == KILN_ERR_NOT_FOUND && still.why.find("no Locomotion") != std::string::npos);
    kiln::retire::mark(301);
    CHECK(hold(301, 10, kTurn, 1.0f).rc == KILN_ERR_REVOKED);
    float v = 0;
    CHECK(graph_input_get_api(11, kTurn, &v) == KILN_ERR_NOT_FOUND);

    const Held h = hold(1, 10, kTurn, 1.0f);
    CHECK(h.rc == KILN_OK && graph_input_set_api(1, h.id, std::nanf("")) == KILN_ERR_INVALID_ARGUMENT);

    // despawn: the hold goes at the next Pre
    g.ents.erase(10);
    anim_state_pre();
    CHECK(graph_input_set_api(1, h.id, 2.0f) == KILN_ERR_NOT_FOUND);

    // the id names another creature (same template, a new generation): it does not get the number
    moving_creature(10);
    const Held old = hold(1, 10, kTurn, 1.0f);
    arm();
    ++g.ents[10].generation;
    anim_state_pre();
    CHECK(graph_input_set_api(1, old.id, 2.0f) == KILN_ERR_NOT_FOUND);
    run_locomotion_slice({10});
    CHECK(number_of(10, kTurn) == -1234.f);
    // without a generation the template tells them apart
    g.generations = false;
    const Held bare = hold(1, 10, kTurn, 1.0f);
    g.ents[10].template_info = 0x8000;
    anim_state_pre();
    CHECK(graph_input_set_api(1, bare.id, 2.0f) == KILN_ERR_NOT_FOUND);
    g.generations = true;
    // and a hold made for the new creature before that Pre drops the old one's
    const Held before = hold(1, 10, kTurn, 1.0f);
    ++g.ents[10].generation;
    const Held after = hold(2, 10, kTurn, 7.0f);
    CHECK(graph_input_set_api(1, before.id, 2.0f) == KILN_ERR_NOT_FOUND);
    run_locomotion_slice({10});
    CHECK(number_of(10, kTurn) == 7.0f && state_of(2, after.id) == KILN_GRAPH_INPUT_APPLIED);

    // the owner goes: its numbers go, the other's stay
    const Held other = hold(3, 10, kClimb, 0.5f);
    anim_state_release_owner(2);
    run_locomotion_slice({10});
    CHECK(number_of(10, kTurn) == -1234.f && number_of(10, kClimb) == 0.5f);
    CHECK(graph_input_set_api(2, after.id, 1.0f) == KILN_ERR_NOT_FOUND);

    // world stop clears every hold
    const KilnWorldEvent stop{sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, KILN_WORLD_SERVER, 1, 0x2000};
    g_world_fn(&stop, nullptr);
    CHECK(graph_input_set_api(3, other.id, 1.0f) == KILN_ERR_NOT_FOUND);
    run_locomotion_slice({10});
    CHECK(number_of(10, kClimb) == -1234.f);
    CHECK(hold(3, 10, kClimb, 0.5f).id > other.id);  // ids are never used again
}

void test_numbers_beside_states_and_reads() {
    fresh();
    moving_creature(13);
    CHECK(anim_state_set_api(1, 13, kDeathLoop, 0) == KILN_OK);
    const Held h = hold(1, 13, kTurn, 1.0f);
    arm();
    run_locomotion_slice({13});
    CHECK(g.ents[13].state() == kDeathLoop && number_of(13, kTurn) == 1.0f && status().held == 1);
    uint32_t state = 0;
    CHECK(graph_state_get_api(13, &state) == KILN_OK && state == kDeathLoop);
    CHECK(anim_state_set_api(1, 13, 0, 0) == KILN_OK);
    run_locomotion_slice({13});
    CHECK(g.ents[13].state() == kIdle && number_of(13, kTurn) == 1.0f && status().held == 0);
    CHECK(graph_state_get_api(13, &state) == KILN_OK && state == kIdle);
    CHECK(graph_input_release_api(1, h.id) == KILN_OK);
    CHECK(graph_state_get_api(4242, &state) == KILN_ERR_NOT_FOUND && state == 0);

    KilnGuid graph{};
    CHECK(graph_of_api(13, &graph) == KILN_OK && graph.b[0] == 0xAB && graph.b[1] == 0xCD && graph.b[2] == 0);
    CHECK(graph_of_api(4242, &graph) == KILN_ERR_NOT_FOUND && graph.b[0] == 0);
    g.ents[14].graph = false;
    CHECK(graph_of_api(14, &graph) == KILN_ERR_NOT_FOUND);

    // a build without the fields refuses, and says so
    fresh();
    g.refl_ok = false;
    moving_creature(15);
    const Held none = hold(1, 15, kTurn, 1.0f);
    CHECK(none.rc == KILN_ERR_UNAVAILABLE && none.why.find("not available on this game build") != std::string::npos);
    float v = 0;
    CHECK(graph_input_get_api(15, kTurn, &v) == KILN_ERR_UNAVAILABLE);
}

}  // namespace

int main() {
    boot();
    CHECK(g_row.state == KILN_CAP_PENDING && g_row.reason == KILN_CAP_REASON_SESSION);
    test_downed_fall_idle_clear_and_retrigger();
    test_multi_owner_and_cleanup();
    test_errors_and_fail_closed();
    test_restart_the_shown_state();
    test_numbers_hold_set_release();
    test_numbers_over_the_games_and_priorities();
    test_numbers_places();
    test_numbers_leave_a_player_the_games_last_place();
    test_numbers_release_frees_the_place_at_once();
    test_a_refused_read_keeps_the_holds();
    test_a_reused_id_has_no_held_state();
    test_a_snapshot_lives_until_the_next_pre();
    test_the_capability_row();
    test_numbers_refusals_and_life();
    test_numbers_beside_states_and_reads();
    std::printf("kiln.creatures anim_state: %d checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
