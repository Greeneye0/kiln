// SPDX-License-Identifier: MIT
// Villager brains (brains.cpp, since 0.2.0-dev.31.33): a villager with a combat body has his enemy brain off from his
// first enemy01 update unless an owner turned it on, and the game's enemies are never touched. Over a fake kiln.world (an
// enemy01 program whose slices the test runs, archetypes, the wrap lifecycle) and a fake kiln.caps; no game.
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <map>
#include <set>

#include "../brains.cpp"

namespace kcr {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
uint64_t g_step = 0;
Layout L;
Fns fn;
Features F;
// kiln.log as the gate writes it (since 0.2.0-dev.32.3: "villagers.combat: brain gate ..." when the state or its reason changes)
std::vector<std::pair<int, std::string>> g_logs;
void logf(int level, const char* fmt, ...) {
    char buf[512];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    g_logs.emplace_back(level, buf);
}
bool seh_read(const void* p, void* out, size_t n) {
    if (!p) return false;
    std::memcpy(out, p, n);
    return true;
}
void* fail_write_at = nullptr;
bool seh_write(void* p, const void* in, size_t n) {
    if (!p || p == fail_write_at) return false;
    std::memcpy(p, in, n);
    return true;
}
}  // namespace kcr

namespace {
int failures = 0, checks = 0;
#define CHECK(c)                                                              \
    do {                                                                      \
        ++checks;                                                             \
        if (!(c)) {                                                           \
            ++failures;                                                       \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c);          \
        }                                                                     \
    } while (0)

constexpr uint32_t kNpcHash = 0xA11CE;  // the fake world's hash of DynamicActiveNpcState
constexpr uint32_t kDynState = 0x0;     // DynamicEnemy01BehaviorState.state (1 byte)
constexpr uint32_t kDynHome = 0x10;     // DynamicEnemy01BehaviorState.homeZonePosition (float3, 12 bytes)
constexpr uint32_t kDynTargetValid = 0x1c;  // DynamicEnemy01BehaviorState.movementTargetIsValid (1 byte)
constexpr uint32_t kDynMoveTarget = 0x20;   // DynamicEnemy01BehaviorState.movementTarget (float3, 12 bytes)
constexpr uint32_t kDynSuspPos = 0x248;     // DynamicEnemy01BehaviorState.awarenessData.lastSuspiciousPosition (WorldPosition, 24 bytes)
constexpr uint32_t kDynInvState = 0x270;    // DynamicEnemy01BehaviorState.investigateData.state (1 byte)
constexpr uint32_t kDynInvNext = 0x278;     // DynamicEnemy01BehaviorState.investigateData.nextAllowedInvestigateTime (keen::Time, 8 bytes)
constexpr uint32_t kDynInvFlags = 0x288;    // DynamicEnemy01BehaviorState.investigateData.flags (1 byte)
constexpr uint32_t kDynReturnStart = 0x420; // DynamicEnemy01BehaviorState.returnHomeStartTime (keen::Time, 8 bytes)
constexpr int64_t kEnabled = 0x498;     // DynamicEnemy01BehaviorState.enabled
constexpr uint32_t kSettingsLeash = 0x3c;   // EnemySettings.maxTargetDistanceToHomeZone (float, 4 bytes)
constexpr uint32_t kWalkerState = 0x0;  // DynamicPathWalker.state (1 byte)
constexpr uint32_t kTargetPos = 0xb0;   // DynamicPathWalker.targetPosition (float3, 12 bytes)
constexpr uint32_t kLookAt = 0xbc;      // DynamicPathWalker.lookAtTarget (float3, 12 bytes)
constexpr uint32_t kWalkingActive = 0x124;  // DynamicPathWalker.isWalkingActive
// DynamicPathWalker's walk request (reflection offsets, 41bef0566 / 598f0973) that enemy01's state change resets
constexpr uint32_t kLookAtMove = 0xc8;      // lookAtMovementTarget (1 byte; the reset leaves 1)
constexpr uint32_t kKeepDistance = 0xcc;    // keepDistance (4 bytes)
constexpr uint32_t kQueryCheck = 0xf2;      // pathQueryCheck (1 byte)
constexpr uint32_t kMaxIterations = 0x10c;  // maxIterations (4 bytes)
constexpr uint32_t kFreePathCheck = 0x184;  // checkFreePathToTarget (1 byte)
constexpr uint32_t kScoreType = 0x19d;      // queryScoreType (1 byte)
constexpr uint32_t kQueryPriority = 0x19e;  // queryPriority (1 byte; the reset leaves 1)
constexpr uint32_t kQueryOptions = 0x1a0;   // queryOptions (2 bytes)
constexpr uint32_t kLeashCenter = 0x1a8;    // leashCenter (WorldPosition, 24 bytes)
constexpr uint32_t kLeashLength = 0x1c0;    // leashLength (float, 4 bytes)
constexpr uint32_t kMaxArrive = 0xdc;       // maxArriveTargetDistance (ReturnHome's own; not reset)
constexpr uintptr_t kVillagerArchetype = 1, kEnemyArchetype = 2;

struct Entity {
    bool npc = false, brain = false, has_settings = false;
    uint8_t dyn[1256] = {};
    uint8_t npc_state[136] = {};
    uint8_t walker[456] = {};
    uint8_t settings[68] = {};
    uint8_t& state() { return dyn[kDynState]; }
    uint8_t& target_valid() { return dyn[kDynTargetValid]; }
    uint8_t& enabled() { return dyn[kEnabled]; }
    uint8_t& inv_state() { return dyn[kDynInvState]; }
    uint8_t& inv_flags() { return dyn[kDynInvFlags]; }
    uint8_t& walker_state() { return walker[kWalkerState]; }
    uint8_t& walking() { return walker[kWalkingActive]; }
    void set_leash(float metres) {
        has_settings = true;
        std::memcpy(settings + kSettingsLeash, &metres, 4);
    }
    void set_susp_pos(double x, double y, double z) {
        const int64_t v[3] = {static_cast<int64_t>(std::llround(x * 4294967296.0)),
                              static_cast<int64_t>(std::llround(y * 4294967296.0)),
                              static_cast<int64_t>(std::llround(z * 4294967296.0))};
        std::memcpy(dyn + kDynSuspPos, v, 24);
    }
    bool susp_zero() const { return !kcr::is_nonzero(dyn + kDynSuspPos, 24); }
    void set_inv_next(int64_t t) { std::memcpy(dyn + kDynInvNext, &t, 8); }
    int64_t inv_next() const {
        int64_t t = 0;
        std::memcpy(&t, dyn + kDynInvNext, 8);
        return t;
    }
    void set_home(float x, float y, float z) {
        const float v[3] = {x, y, z};
        std::memcpy(dyn + kDynHome, v, 12);
    }
    void set_move_target(float x, float y, float z) {
        const float v[3] = {x, y, z};
        std::memcpy(dyn + kDynMoveTarget, v, 12);
    }
    void set_return_start(int64_t t) { std::memcpy(dyn + kDynReturnStart, &t, 8); }
    int64_t return_start() const {
        int64_t t = 0;
        std::memcpy(&t, dyn + kDynReturnStart, 8);
        return t;
    }
    bool home_is(float x, float y, float z) const {
        float v[3] = {};
        std::memcpy(v, dyn + kDynHome, 12);
        return std::fabs(v[0] - x) < 1e-3f && std::fabs(v[1] - y) < 1e-3f && std::fabs(v[2] - z) < 1e-3f;
    }
    bool move_target_is(float x, float y, float z) const {
        float v[3] = {};
        std::memcpy(v, dyn + kDynMoveTarget, 12);
        return std::fabs(v[0] - x) < 1e-3f && std::fabs(v[1] - y) < 1e-3f && std::fabs(v[2] - z) < 1e-3f;
    }
    void set_target(float x, float y, float z) {
        const float v[3] = {x, y, z};
        std::memcpy(walker + kTargetPos, v, 12);
    }
    void set_look(float x, float y, float z) {
        const float v[3] = {x, y, z};
        std::memcpy(walker + kLookAt, v, 12);
    }
    bool target_zero() const { return !kcr::is_nonzero(walker + kTargetPos, 12); }
    bool look_zero() const { return !kcr::is_nonzero(walker + kLookAt, 12); }
    // The walk request as another user of the walker leaves it (the villager side's own requests: queryScoreType 7,
    // maxIterations 2000, queryOptions bits; a keep distance, a leash), with its own target and arrive distance.
    void set_other_request() {
        const uint32_t keep = 10, iterations = 2000;
        const uint16_t options = 0x11;
        const float leash = 30.0f, arrive = 1.0f;
        walker[kLookAtMove] = 0;
        std::memcpy(walker + kKeepDistance, &keep, 4);
        walker[kQueryCheck] = 1;
        std::memcpy(walker + kMaxIterations, &iterations, 4);
        walker[kFreePathCheck] = 1;
        walker[kScoreType] = 7;
        walker[kQueryPriority] = 0;
        std::memcpy(walker + kQueryOptions, &options, 2);
        std::memset(walker + kLeashCenter, 0x5a, 24);
        std::memcpy(walker + kLeashLength, &leash, 4);
        std::memcpy(walker + kMaxArrive, &arrive, 4);
        set_target(3.0f, 4.0f, 5.0f);
    }
    // As enemy01's state change leaves it (server 0x16b1c0): no target, lookAtMovementTarget 1, queryPriority 1, rest 0.
    bool request_reset() const {
        return walker[kLookAtMove] == 1 && walker[kQueryPriority] == 1 && walker[kQueryCheck] == 0 &&
               walker[kFreePathCheck] == 0 && walker[kScoreType] == 0 && !kcr::is_nonzero(walker + kKeepDistance, 4) &&
               !kcr::is_nonzero(walker + kMaxIterations, 4) && !kcr::is_nonzero(walker + kQueryOptions, 2) &&
               !kcr::is_nonzero(walker + kLeashCenter, 24) && !kcr::is_nonzero(walker + kLeashLength, 4) && target_zero();
    }
    uint32_t max_iterations() const {
        uint32_t v = 0;
        std::memcpy(&v, walker + kMaxIterations, 4);
        return v;
    }
    float max_arrive() const {
        float v = 0;
        std::memcpy(&v, walker + kMaxArrive, 4);
        return v;
    }
};

struct Fake {
    std::map<KilnEntity, Entity> ents;
    bool world = true, tick = true;
    bool body_row = true;
    bool directory = false;
    bool refuse_wrap = false;
    int wrap_state = -1;  // KILN_WRAP_*: -1 none asked
    int32_t wrap_priority = 0, wrap_stage = -1;
    KilnWrapStageFn stage_fn = nullptr;
    std::set<KilnEntity> ai_off;
    std::vector<KilnEntity> marks;
    std::vector<KilnEntity> walker_marks;
    bool archetype_known = true;
    int finds = 0;
    uint32_t walker_size = sizeof(Entity::walker);
    std::set<std::string> no_fields;  // reflected fields this build's layout lacks
} g;

}  // namespace

namespace kcr {
bool on_tick() { return g.tick; }
uintptr_t world() { return g.world ? 0x1000 : 0; }
void* component(KilnEntity e, uint32_t hash, uint32_t* size) {
    if (size) *size = 0;
    auto it = g.ents.find(e);
    if (it == g.ents.end()) return nullptr;
    if (hash == H::Dyn && it->second.brain) {
        if (size) *size = sizeof it->second.dyn;
        return it->second.dyn;
    }
    if (hash == kNpcHash && it->second.npc) {
        if (size) *size = sizeof it->second.npc_state;
        return it->second.npc_state;
    }
    if (hash == H::PathWalker) {
        if (size) *size = g.walker_size;
        return it->second.walker;
    }
    if (hash == H::Settings && it->second.has_settings) {
        if (size) *size = sizeof it->second.settings;
        return it->second.settings;
    }
    return nullptr;
}
bool entity_exists(KilnEntity e) { return g.ents.count(e) != 0; }
int64_t rules_ai_switch_offset() { return kEnabled; }
bool rules_ai_off(KilnEntity e) { return g.ai_off.count(e) != 0; }
bool type_info(std::string_view qname, TypeInfo* out, std::string*) {
    if (qname == "keen::ecs::DynamicPathWalker") {
        out->qname = std::string(qname);
        out->size = 456;
        out->record = 1;
        return true;
    }
    if (qname == "keen::ecs::DynamicEnemy01BehaviorState") {
        out->qname = std::string(qname);
        out->size = 1256;
        out->record = 2;
        return true;
    }
    if (qname == "keen::ecs::EnemySettings") {
        out->qname = std::string(qname);
        out->size = 68;
        out->record = 3;
        return true;
    }
    return false;
}
bool field_layout(const TypeInfo& t, std::string_view name, uint32_t* offset, uint32_t* size) {
    if (g.no_fields.count(std::string(name))) return false;
    if (t.qname == "keen::ecs::DynamicPathWalker") {
        if (name == "state") {
            *offset = kWalkerState;
            *size = 1;
            return true;
        }
        if (name == "isWalkingActive") {
            *offset = kWalkingActive;
            *size = 1;
            return true;
        }
        if (name == "targetPosition") {
            *offset = kTargetPos;
            *size = 12;
            return true;
        }
        if (name == "lookAtTarget") {
            *offset = kLookAt;
            *size = 12;
            return true;
        }
        static const struct {
            const char* name;
            uint32_t offset, size;
        } request[] = {{"lookAtMovementTarget", kLookAtMove, 1}, {"keepDistance", kKeepDistance, 4},
                       {"pathQueryCheck", kQueryCheck, 1},     {"maxIterations", kMaxIterations, 4},
                       {"checkFreePathToTarget", kFreePathCheck, 1}, {"queryScoreType", kScoreType, 1},
                       {"queryPriority", kQueryPriority, 1},   {"queryOptions", kQueryOptions, 2},
                       {"leashCenter", kLeashCenter, 24},      {"leashLength", kLeashLength, 4}};
        for (const auto& r : request)
            if (name == r.name) {
                *offset = r.offset;
                *size = r.size;
                return true;
            }
        return false;
    }
    if (t.qname == "keen::ecs::DynamicEnemy01BehaviorState") {
        if (name == "state") {
            *offset = kDynState;
            *size = 1;
            return true;
        }
        if (name == "homeZonePosition") {
            *offset = kDynHome;
            *size = 12;
            return true;
        }
        if (name == "movementTargetIsValid") {
            *offset = kDynTargetValid;
            *size = 1;
            return true;
        }
        if (name == "movementTarget") {
            *offset = kDynMoveTarget;
            *size = 12;
            return true;
        }
        if (name == "returnHomeStartTime") {
            *offset = kDynReturnStart;
            *size = 8;
            return true;
        }
        if (name == "awarenessData.lastSuspiciousPosition") {
            *offset = kDynSuspPos;
            *size = 24;
            return true;
        }
        if (name == "investigateData.state") {
            *offset = kDynInvState;
            *size = 1;
            return true;
        }
        if (name == "investigateData.nextAllowedInvestigateTime") {
            *offset = kDynInvNext;
            *size = 8;
            return true;
        }
        if (name == "investigateData.flags") {
            *offset = kDynInvFlags;
            *size = 1;
            return true;
        }
        return false;
    }
    if (t.qname == "keen::ecs::EnemySettings") {
        if (name == "maxTargetDistanceToHomeZone") {
            *offset = kSettingsLeash;
            *size = 4;
            return true;
        }
        return false;
    }
    return false;
}
}  // namespace kcr

namespace {

using namespace kcr;

// ---- the fake kiln.world ----
uint32_t KILN_CALL f_hash(KilnStr name) { return sv(name) == "DynamicActiveNpcState" ? kNpcHash : 0x5150; }
KilnResult KILN_CALL f_find(uint32_t hash, KilnEntity* out, uint32_t cap, uint32_t* count) {
    ++g.finds;
    uint32_t n = 0;
    for (auto& [e, x] : g.ents)
        if (hash == kNpcHash && x.npc) {
            if (n < cap) out[n] = e;
            ++n;
        }
    *count = n;
    return n > cap ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}
int32_t KILN_CALL f_program_find(uint32_t kind, KilnStr name) {
    return kind == KILN_WORLD_SERVER && g.directory && sv(name) == "enemy01" ? 42 : -1;
}
int32_t KILN_CALL f_program_list(uint32_t, int32_t index, int32_t list, KilnStr* names, uint32_t cap) {
    static const char* write[] = {"Actor", "ActorInput", "DynamicEnemy01BehaviorState", "DynamicFleeSensor", "DynamicPathWalker"};
    static const char* read_opt[] = {"Boss", "EnemySettings"};
    if (index != 42) return -1;
    if (list == KILN_GAME_LIST_WRITE) {
        for (uint32_t i = 0; i < 5 && i < cap; ++i) names[i] = kstr(write[i]);
        return 5;
    }
    if (list == KILN_GAME_LIST_READ_OPT) {
        for (uint32_t i = 0; i < 2 && i < cap; ++i) names[i] = kstr(read_opt[i]);
        return 2;
    }
    return 0;
}
KilnResult KILN_CALL f_wrap(KilnOwner, uint32_t kind, int32_t index, int32_t st, int32_t prio, KilnWrapStageFn fn_, void*, KilnHandle* out) {
    if (g.refuse_wrap || kind != KILN_WORLD_SERVER || index != 42) return KILN_ERR_UNAVAILABLE;
    g.wrap_state = KILN_WRAP_PENDING;
    g.wrap_priority = prio;
    g.wrap_stage = st;
    g.stage_fn = fn_;
    *out = 7;
    return KILN_OK;
}
// kiln.world's word on enemy01's view (since 0.2.0-dev.32.3: an ACTIVE stage's detail says why the program has no slot view)
std::string g_view_detail;
KilnResult KILN_CALL f_wrap_info(KilnHandle h, KilnGameWrapInfo* out) {
    if (h != 7 || g.wrap_state < 0) return KILN_ERR_NOT_FOUND;
    out->state = static_cast<uint32_t>(g.wrap_state);
    out->disabled = KILN_WRAP_OK;
    std::snprintf(out->detail, sizeof out->detail, "%s",
                  g.wrap_state == KILN_WRAP_ACTIVE ? g_view_detail.c_str() : "fake");
    return KILN_OK;
}

bool g_no_slot = false;  // kiln.world's view of enemy01 gives no slot

struct FakeSlice {
    KilnGameSlice s{};
    std::vector<KilnEntity> ids;
    uintptr_t archetype = 0;
};

KilnResult KILN_CALL f_slice_archetype(KilnGameSlice* s, uintptr_t* out) {
    auto* fs = reinterpret_cast<FakeSlice*>(s);
    if (!g.archetype_known) return KILN_ERR_UNAVAILABLE;
    *out = fs->archetype;
    return KILN_OK;
}
int32_t KILN_CALL f_archetype_has(uint32_t, uintptr_t layout, uint32_t hash) {
    return hash == kNpcHash ? (layout == kVillagerArchetype ? 1 : 0) : -1;
}
KilnResult KILN_CALL f_slice_iterate(KilnGameSlice* s, KilnSliceEntityFn each_, void* user) {
    auto* fs = reinterpret_cast<FakeSlice*>(s);
    for (uint32_t row = 0; row < fs->ids.size(); ++row) {
        uint64_t iter[2] = {row, 0};
        if (each_(iter, row, fs->ids[row], user)) break;
    }
    return KILN_OK;
}
void* KILN_CALL f_slice_slot(KilnGameSlice* s, const uint64_t* iter, int32_t list, int32_t i, uint32_t* size, uint8_t* writable) {
    auto* fs = reinterpret_cast<FakeSlice*>(s);
    if (g_no_slot) return nullptr;
    Entity& x = g.ents[fs->ids[iter[0]]];
    if (list == KILN_GAME_LIST_READ_OPT && i == 1 && x.has_settings) {
        if (size) *size = sizeof x.settings;
        if (writable) *writable = 0;
        return x.settings;
    }
    if (list != KILN_GAME_LIST_WRITE) return nullptr;
    if (i == 2) {  // DynamicEnemy01BehaviorState is write[2]
        *size = sizeof x.dyn;
        *writable = 1;
        return x.dyn;
    }
    if (i == 4) {  // DynamicPathWalker is write[4]
        *size = g.walker_size;
        *writable = 1;
        return x.walker;
    }
    return nullptr;
}
KilnResult KILN_CALL f_slice_mark(KilnGameSlice* s, const uint64_t* iter, int32_t list, int32_t i) {
    auto* fs = reinterpret_cast<FakeSlice*>(s);
    if (list != KILN_GAME_LIST_WRITE) return KILN_ERR_INVALID_ARGUMENT;
    if (i == 2) {
        g.marks.push_back(fs->ids[iter[0]]);
        return KILN_OK;
    }
    if (i == 4) {
        g.walker_marks.push_back(fs->ids[iter[0]]);
        return KILN_OK;
    }
    return KILN_ERR_INVALID_ARGUMENT;
}

KilnWorldApi g_world_api{};

// ---- the fake kiln.caps ----
KilnResult KILN_CALL c_find(KilnStr name, KilnCapRow* out) {
    if (sv(name) != "villagers.combat.body" || !g.body_row) return KILN_ERR_NOT_FOUND;
    out->state = KILN_CAP_AVAILABLE;
    return KILN_OK;
}
KilnCapsApi g_caps_api{};

// ---- the fake core ----
const void* KILN_CALL a_service(KilnStr name, uint32_t) {
    if (sv(name) == KILN_WORLD_SERVICE) return &g_world_api;
    if (sv(name) == KILN_CAPS_SERVICE) return &g_caps_api;
    return nullptr;
}
KilnWorldEventFn g_world_fn = nullptr;
KilnResult KILN_CALL a_subscribe_world(KilnOwner, KilnWorldEventFn f, void*, KilnHandle* h) {
    g_world_fn = f;
    *h = 1;
    return KILN_OK;
}
uint32_t g_side = KILN_SIDE_SERVER;
uint32_t KILN_CALL a_side() { return g_side; }
// The core's tick clock (KilnTickInfo): the world's ECS time is clock period x clock (docs/re/time.md)
constexpr int64_t kClockPeriod = 16666667;
uint32_t g_clock = 600;  // 10 s into the world
int64_t now_ns() { return kClockPeriod * static_cast<int64_t>(g_clock); }
KilnResult KILN_CALL a_tick_info(KilnTickInfo* out) {
    out->world_kind = 0;
    out->clock = g_clock;
    out->clock_period = kClockPeriod;
    return KILN_OK;
}
KilnApi g_core{};

void boot() {
    g_world_api.header.size = sizeof g_world_api;
    g_world_api.component_hash = &f_hash;
    g_world_api.find = &f_find;
    g_world_api.game_program_find = &f_program_find;
    g_world_api.game_program_list = &f_program_list;
    g_world_api.game_program_wrap = &f_wrap;
    g_world_api.game_wrap_info = &f_wrap_info;
    g_world_api.game_slice_iterate = &f_slice_iterate;
    g_world_api.game_slice_slot = &f_slice_slot;
    g_world_api.game_slice_mark = &f_slice_mark;
    g_world_api.game_slice_archetype = &f_slice_archetype;
    g_world_api.game_archetype_has = &f_archetype_has;
    g_caps_api.header.size = sizeof g_caps_api;
    g_caps_api.find = &c_find;
    g_core.size = sizeof g_core;
    g_core.service = &a_service;
    g_core.subscribe_world = &a_subscribe_world;
    g_core.side = &a_side;
    g_core.tick_info = &a_tick_info;
    g_api = &g_core;
    brains_init(&g_core);
}

void pre() {
    ++g_step;
    brains_pre();
}

void stop_world() {
    const KilnWorldEvent stop{sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, KILN_WORLD_SERVER, 1, 0x1000};
    g_world_fn(&stop, nullptr);
}

// A fresh process for each test: brains.cpp's own state (its anonymous namespace is this file's too).
void fresh(Fake f = Fake{}) {
    g = std::move(f);
    kcr::g_wrap = 0;
    kcr::g_state = KILN_VILLAGER_BRAINS_OFF;
    kcr::s_state = KILN_VILLAGER_BRAINS_OFF;
    kcr::g_armed = -1;
    kcr::g_on.clear();
    kcr::g_returns.clear();
    kcr::g_return_gen = 0;
    kcr::g_bodies.clear();
    kcr::g_scanned = false;
    kcr::g_last_scan = 0;
    kcr::g_detail = "no villager combat bodies in this start";
    kcr::g_logs.clear();
    kcr::g_walker_tried = false;
    kcr::g_off_walker_state = -1;
    kcr::g_off_walking = -1;
    kcr::g_off_target = -1;
    kcr::g_off_look = -1;
    for (auto& r : kcr::g_walker_reset) r.off = -1;
    kcr::g_return_tried = false;
    kcr::g_off_state = -1;
    kcr::g_off_home = -1;
    kcr::g_off_target_valid = -1;
    kcr::g_off_move_target = -1;
    kcr::g_off_return_start = -1;
    kcr::g_settings_list = -1;
    kcr::g_settings_slot = -1;
    kcr::g_investigate_tried = false;
    kcr::g_off_susp_pos = -1;
    kcr::g_off_inv_state = -1;
    kcr::g_off_inv_next = -1;
    kcr::g_off_inv_flags = -1;
    kcr::g_off_leash = -1;
    g_side = KILN_SIDE_SERVER;
    g_clock = 600;
    g_core.tick_info = &a_tick_info;
    kcr::g_now_ns.store(0);
    for (auto* c : {&kcr::s_slices, &kcr::s_villager_slices, &kcr::s_unknown, &kcr::s_stage_writes, &kcr::s_pre_writes, &kcr::s_slot_misses})
        c->store(0);
    kcr::publish();
}

// One enemy01 slice of these entities, as kiln.world runs a Before stage.
void slice(std::vector<KilnEntity> ids, uintptr_t archetype) {
    FakeSlice fs;
    fs.ids = std::move(ids);
    fs.archetype = archetype;
    fs.s.size = sizeof fs.s;
    fs.s.world_kind = KILN_WORLD_SERVER;
    fs.s.count = static_cast<uint32_t>(fs.ids.size());
    fs.s.stage = KILN_WRAP_BEFORE;
    if (g.stage_fn && g.wrap_state == KILN_WRAP_ACTIVE) g.stage_fn(&fs.s, nullptr);
}

KilnEntity villager(KilnEntity e, uint8_t enabled = 1) {
    Entity& x = g.ents[e];
    x.npc = x.brain = true;
    x.enabled() = enabled;  // the game spawns an enemy brain switched on
    return e;
}
KilnEntity enemy(KilnEntity e) {
    Entity& x = g.ents[e];
    x.brain = true;
    x.enabled() = 1;
    return e;
}

KilnVillagerBrainsStatus status() {
    KilnVillagerBrainsStatus s{};
    s.size = sizeof s;
    villager_brains_status_api(&s);
    return s;
}

void test_no_bodies_no_gate() {
    fresh();
    g.body_row = false;
    villager(10);
    pre();
    CHECK(g.ents[10].enabled() == 1);  // nothing touched in a start without bodies
    CHECK(status().state == KILN_VILLAGER_BRAINS_OFF);
    CHECK(villager_brain_api(5, 10, 1) == KILN_ERR_UNAVAILABLE);
    CHECK(g.finds == 0 && g.wrap_state == -1);
    stop_world();
}

void test_off_from_the_first_step() {
    fresh();
    villager(10);
    enemy(20);
    // the first Pre: no program directory yet; Pre writes the switch of the villagers it found
    pre();
    CHECK(status().state == KILN_VILLAGER_BRAINS_WAITING);
    CHECK(g.ents[10].enabled() == 0 && g.ents[20].enabled() == 1);
    CHECK(status().pre_writes == 1 && status().villagers == 1);
    // the directory: the Before stage is asked for, first among the Befores
    g.directory = true;
    pre();
    CHECK(status().state == KILN_VILLAGER_BRAINS_PENDING);
    CHECK(g.wrap_stage == KILN_WRAP_BEFORE && g.wrap_priority > 0);
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();
    CHECK(status().state == KILN_VILLAGER_BRAINS_ACTIVE);
    // a villager who appears in a step (loaded, created): his first enemy01 update has the brain off, marked
    villager(11);
    slice({10, 11}, kVillagerArchetype);
    CHECK(g.ents[11].enabled() == 0 && g.ents[10].enabled() == 0);
    CHECK(g.marks.size() == 1 && g.marks[0] == 11);
    // the game's enemies are never touched, also one with the switch the other way
    g.ents[20].enabled() = 1;
    slice({20}, kEnemyArchetype);
    CHECK(g.ents[20].enabled() == 1 && g.marks.size() == 1);
    CHECK(status().villager_slices == 1 && status().slices == 2 && status().stage_writes == 1);
    // the game turning a villager's switch on again: the next slice puts it back
    g.ents[10].enabled() = 1;
    slice({10, 11}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 0);
    stop_world();
}

void test_owners_turn_it_on() {
    fresh();
    g.directory = true;
    villager(10);
    enemy(20);
    pre();
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();
    // bad calls
    CHECK(villager_brain_api(0, 10, 1) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(villager_brain_api(5, 99, 1) == KILN_ERR_NOT_FOUND);
    CHECK(villager_brain_api(5, 20, 1) == KILN_ERR_UNAVAILABLE);  // an enemy, not a villager with a body
    g.tick = false;
    CHECK(villager_brain_api(5, 10, 1) == KILN_ERR_WRONG_THREAD);
    g.tick = true;
    // on: from the next Pre (test_on_from_the_next_pre), then kept by every slice
    CHECK(villager_brain_api(5, 10, 1) == KILN_OK);
    pre();
    CHECK(g.ents[10].enabled() == 0);  // the stage writes it, before enemy01 reads it
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 1 && status().on == 1);
    // two owners: on while any wants it
    CHECK(villager_brain_api(6, 10, 1) == KILN_OK);
    CHECK(villager_brain_api(5, 10, 0) == KILN_OK);
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 1);
    // an owner's AI switch layer holds him off, also while an owner wants him on
    g.ai_off.insert(10);
    pre();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 0);
    g.ai_off.clear();
    pre();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 1);
    // the last owner released (a mod unloaded): off at once
    brains_release_owner(6);
    CHECK(g.ents[10].enabled() == 0 && status().on == 0);
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 0);
    stop_world();
}

void test_on_from_the_next_pre() {
    // An order comes from managed code, after every native Pre of its step: kiln.routines published that step's holds
    // already, so the worker skip asked with the order starts at the next Pre. The brain goes on with it, never a step
    // before (both brains would move him on that step); off is at once (a step with neither brain is safe).
    fresh();
    g.directory = true;
    villager(10);
    pre();
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();
    CHECK(villager_brain_api(5, 10, 1) == KILN_OK);
    CHECK(g.ents[10].enabled() == 0);
    slice({10}, kVillagerArchetype);  // the rest of this step
    CHECK(g.ents[10].enabled() == 0 && status().on == 0);
    pre();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 1 && status().on == 1);
    // off: written now, and by this step's slices
    CHECK(villager_brain_api(5, 10, 0) == KILN_OK);
    CHECK(g.ents[10].enabled() == 0 && status().on == 0);
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 0);
    // on again: off for the rest of the step; at the next Pre on, and a second owner's on keeps it on
    CHECK(villager_brain_api(5, 10, 1) == KILN_OK);
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 0);
    pre();
    CHECK(villager_brain_api(6, 10, 1) == KILN_OK);
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 1);  // owner 5's on of the step before counts
    // Pre writes (no stage) follow the same rule
    stop_world();
    fresh();
    g.directory = true;
    g.refuse_wrap = true;
    villager(10);
    pre();
    CHECK(villager_brain_api(5, 10, 1) == KILN_OK);
    CHECK(g.ents[10].enabled() == 0);
    pre();
    CHECK(g.ents[10].enabled() == 1);
    stop_world();
}

void test_new_villagers_before_the_stage_runs() {
    // Until the stage runs (a world's first steps: its program directory, then kiln.world's next Pre), only Pre writes the
    // switch: it looks for villagers with a body at each Pre, so one loaded or made in those steps never starts a step
    // with his brain on
    fresh();
    villager(10);
    pre();
    CHECK(status().state == KILN_VILLAGER_BRAINS_WAITING);
    villager(11);
    pre();
    CHECK(g.ents[11].enabled() == 0);
    g.directory = true;
    pre();
    CHECK(status().state == KILN_VILLAGER_BRAINS_PENDING);
    villager(12);
    pre();
    CHECK(g.ents[12].enabled() == 0);
    // the stage runs: a new one is its slices' (Kiln's own look every 250 steps)
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();
    const int finds = g.finds;
    villager(13);
    pre();
    CHECK(g.finds == finds && g.ents[13].enabled() == 1);
    slice({13}, kVillagerArchetype);
    CHECK(g.ents[13].enabled() == 0);
    stop_world();
}

void test_a_released_ai_switch_layer_leaves_the_gates_value() {
    // rules.cpp writes the AI switch back on when a mod's AI switch layer goes (ai_switch on, the owner's release): for a
    // villager with a body it writes his brain's value instead (an on of his would otherwise run his enemy brain, worker
    // and all, until the next Pre or slice put it back)
    fresh();
    g.directory = true;
    g.refuse_wrap = true;  // Pre writes only: nothing else would put it back in this step
    villager(10);
    enemy(20);
    pre();
    CHECK(!brains_switch_for(10));  // no owner wants his brain on
    CHECK(brains_switch_for(20));   // the game's enemies: on, as before
    CHECK(villager_brain_api(5, 10, 1) == KILN_OK);
    CHECK(!brains_switch_for(10));  // his on counts from the next Pre
    pre();
    CHECK(brains_switch_for(10));
    stop_world();
    // a start without bodies: as before
    fresh();
    g.body_row = false;
    villager(10);
    pre();
    CHECK(brains_switch_for(10));
    stop_world();
}

void test_unknown_archetype_gates_the_known() {
    fresh();
    g.directory = true;
    villager(10);
    enemy(20);
    pre();
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();
    g.archetype_known = false;
    g.ents[10].enabled() = 1;
    villager(12);  // not found by a scan yet
    slice({10, 20, 12}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 0);  // the scan's villager
    CHECK(g.ents[20].enabled() == 1);  // the enemy
    CHECK(g.ents[12].enabled() == 1);  // unknown to Kiln and to kiln.world: the next scan's
    CHECK(status().unknown_slices == 1);
    stop_world();
}

void test_world_stop_forgets_and_the_stage_comes_back() {
    fresh();
    g.directory = true;
    villager(10);
    pre();
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();
    CHECK(villager_brain_api(5, 10, 1) == KILN_OK);
    stop_world();  // through the subscription brains_init made
    CHECK(status().on == 0 && status().villagers == 0);
    // kiln.world keeps the stage and applies it again in the next world (pending until its Pre)
    g.wrap_state = KILN_WRAP_PENDING;
    g.ents.clear();
    villager(10);  // the next world's entity 10: his brain is off
    pre();
    CHECK(status().state == KILN_VILLAGER_BRAINS_PENDING);
    CHECK(g.ents[10].enabled() == 0);
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();
    CHECK(status().state == KILN_VILLAGER_BRAINS_ACTIVE);
    stop_world();
}

void test_a_stage_without_a_slot_fails_closed() {
    fresh();
    g.directory = true;
    villager(10);
    pre();
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();
    CHECK(status().state == KILN_VILLAGER_BRAINS_ACTIVE);
    g_no_slot = true;  // kiln.world's view of enemy01 gives no slot
    g.ents[10].enabled() = 1;
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 1);  // the stage could not write
    pre();
    CHECK(status().state == KILN_VILLAGER_BRAINS_FAILED);
    pre();
    CHECK(g.ents[10].enabled() == 0);  // Pre writes again
    g_no_slot = false;
    stop_world();
}

// Since 0.2.0-dev.32.3 (LL #52): kiln.world says why enemy01 has no slot view (its descriptor uses a list the layout does not
// model, the engine's counts differ): the gate fails closed at once, before any villager slice misses, and its reason is
// kiln.world's, whole within the status' 160 bytes (villagers.combat's reason text is "the villager brain gate is off: " + it)
void test_no_slot_view_fails_closed_with_kiln_worlds_reason() {
    fresh();
    g.directory = true;
    villager(10);
    pre();
    g_view_detail = "no slot view: it uses other_write_unser (DynamicEnemyMarker, Velocity), which kiln.world's layout does not model";
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();
    const KilnVillagerBrainsStatus s = status();
    const std::string d = s.detail;
    CHECK(s.state == KILN_VILLAGER_BRAINS_FAILED);
    CHECK(d.find("enemy01") != std::string::npos && d.find("no slot view") != std::string::npos &&
          d.find("other_write_unser (DynamicEnemyMarker, Velocity)") != std::string::npos);
    CHECK(d.find("Pre writes only") != std::string::npos);  // not cut: the whole reason fits the status
    CHECK(s.villager_slices == 0);                           // no villager slice was needed to tell
    g.ents[10].enabled() = 1;
    pre();
    CHECK(g.ents[10].enabled() == 0);  // Pre writes again (every 25 steps it looks for new villagers)
    // a stage whose view is fine says nothing: the gate is active
    fresh();
    g.directory = true;
    villager(10);
    pre();
    g_view_detail.clear();
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();
    CHECK(status().state == KILN_VILLAGER_BRAINS_ACTIVE);
    // a miss found in a slice (the engine's counts differ from the view) names kiln.world's reason too
    g_view_detail = "no slot view: the engine's iterator counts differ from kiln.world's view of the program's descriptor";
    g_no_slot = true;
    slice({10}, kVillagerArchetype);
    pre();
    CHECK(status().state == KILN_VILLAGER_BRAINS_FAILED &&
          std::string(status().detail).find("iterator counts differ") != std::string::npos);
    g_no_slot = false;
    g_view_detail.clear();
    stop_world();
}

void test_a_refused_stage_keeps_pre_writes() {
    fresh();
    g.directory = true;
    g.refuse_wrap = true;
    villager(10);
    pre();
    CHECK(status().state == KILN_VILLAGER_BRAINS_FAILED);
    CHECK(g.ents[10].enabled() == 0);
    g.ents[10].enabled() = 1;  // the game turned it on in a step
    pre();
    CHECK(g.ents[10].enabled() == 0);  // the next Pre puts it back
    CHECK(villager_brain_api(5, 10, 1) == KILN_OK);
    pre();
    CHECK(g.ents[10].enabled() == 1);
    stop_world();
}


// kiln.log's "villagers.combat: brain gate" lines (since 0.2.0-dev.32.3, LL #52): one line when the gate's state or its
// reason changes, naming the world side; a Pre that changes neither writes nothing
std::vector<std::pair<int, std::string>> said() {
    std::vector<std::pair<int, std::string>> r;
    for (auto& l : kcr::g_logs)
        if (l.second.rfind("villagers.combat: brain gate", 0) == 0) r.push_back(l);
    kcr::g_logs.clear();
    return r;
}
bool says(const std::pair<int, std::string>& l, const char* part) { return l.second.find(part) != std::string::npos; }

void test_the_gate_says_why_once_per_change() {
    fresh();
    villager(10);
    pre();
    auto l = said();
    // armed, then waiting for the program directory: two reasons, one line each
    CHECK(l.size() == 2);
    CHECK(l.size() == 2 && says(l[0], "waiting") && says(l[0], "dedicated server") && says(l[0], "every villager's enemy brain is off") &&
          says(l[1], "waiting") && says(l[1], "program directory"));
    pre();
    pre();
    CHECK(said().empty());  // the same state and reason: nothing more
    // the stage asked for, then pending: each reason once, then nothing while it stays
    g.directory = true;
    pre();
    l = said();
    CHECK(l.size() == 2 && says(l[0], "pending") && says(l[0], "is asked for") && says(l[1], "waits for the world's next Pre"));
    pre();
    CHECK(said().empty());
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();
    l = said();
    CHECK(l.size() == 1 && says(l[0], "active") && l[0].first == KILN_LOG_INFO);
    for (int i = 0; i < 300; ++i) pre();  // a scan at 250 steps changes nothing it says
    CHECK(said().empty());
    stop_world();
    l = said();
    CHECK(l.size() == 1 && says(l[0], "pending") && says(l[0], "the server world stops"));
    // a refusal is a warning, on a self-hosted world it says so
    fresh();
    g_side = KILN_SIDE_CLIENT;
    g.directory = true;
    g.refuse_wrap = true;
    villager(10);
    pre();
    l = said();
    CHECK(!l.empty() && says(l.back(), "failed") && says(l.back(), "self-hosted") && l.back().first == KILN_LOG_WARN);
    pre();
    CHECK(said().empty());
    stop_world();
}

void test_a_start_without_bodies_says_so_once() {
    // the gate never arms in a start without villager combat bodies: kiln.log says why once (the row kiln.content left), and
    // the next world of the same kind says nothing new
    fresh();
    g.body_row = false;
    villager(10);
    pre();
    auto l = said();
    CHECK(l.size() == 1 && says(l[0], "no villager combat bodies in this start") && says(l[0], "villagers.combat.body"));
    pre();
    CHECK(said().empty());
    stop_world();
    pre();
    CHECK(said().empty());
    CHECK(status().state == KILN_VILLAGER_BRAINS_OFF);  // logging only: the gate is as before
    stop_world();
}

void test_brain_off_stops_active_path_walker() {
    fresh();
    g.directory = true;
    villager(10, /*enabled=*/0);
    pre();
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();

    // Civilian villager walking with enemy brain already off: stage must not touch DynamicPathWalker.
    g.ents[10].walking() = 1;
    g.ents[10].set_target(10.0f, 20.0f, 30.0f);
    g.ents[10].set_look(1.0f, 0.0f, 0.0f);
    g.walker_marks.clear();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 0);
    CHECK(g.ents[10].walking() == 1);
    CHECK(!g.ents[10].target_zero());
    CHECK(!g.ents[10].look_zero());
    CHECK(g.walker_marks.empty());

    // Turn enemy brain on, then off (downed / Stand) while mid-walk: write_switch zeroes targetPosition and
    // lookAtTarget so path_walking shuts down cleanly, while preserving isWalkingActive == 1.
    CHECK(villager_brain_api(42, 10, 1) == KILN_OK);
    pre();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 1);
    g.ents[10].walking() = 1;
    g.ents[10].set_target(100.0f, 50.0f, 200.0f);
    g.ents[10].set_look(101.0f, 50.0f, 200.0f);
    CHECK(villager_brain_api(42, 10, 0) == KILN_OK);
    CHECK(g.ents[10].enabled() == 0);
    CHECK(g.ents[10].target_zero());
    CHECK(g.ents[10].look_zero());
    CHECK(g.ents[10].walking() == 1);

    // Stage transition 1 -> 0 (newly loaded or ai_switch off) also zeroes targetPosition/lookAtTarget, marks
    // DynamicPathWalker once, and preserves isWalkingActive.
    g.ents[10].enabled() = 1;
    g.ents[10].walking() = 1;
    g.ents[10].set_target(12.0f, 34.0f, 56.0f);
    g.ents[10].set_look(1.0f, 2.0f, 3.0f);
    g.walker_marks.clear();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 0);
    CHECK(g.ents[10].target_zero());
    CHECK(g.ents[10].look_zero());
    CHECK(g.ents[10].walking() == 1);
    CHECK(g.walker_marks.size() == 1 && g.walker_marks[0] == 10);

    // Stage 1 -> 0 when targetPosition and lookAtTarget are already zero does not spuriously mark DynamicPathWalker.
    g.ents[10].enabled() = 1;
    g.walker_marks.clear();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 0);
    CHECK(g.walker_marks.empty());
    stop_world();
}

void test_escort_downed_recover_and_stand_fight_keep_walker_active() {
    fresh();
    g.directory = true;
    villager(10, /*enabled=*/0);
    // Simulate a dormant civilian whose npc_active_behavior cleared isWalkingActive to 0 (>= 150 m away).
    g.ents[10].walking() = 0;
    pre();
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();

    // 1. Fight (Escort): 0 -> 1 restores isWalkingActive = 1 and marks DynamicPathWalker.
    CHECK(villager_brain_api(42, 10, 1) == KILN_OK);
    pre();
    g.walker_marks.clear();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 1);
    CHECK(g.ents[10].walking() == 1);
    CHECK(g.walker_marks.size() == 1 && g.walker_marks[0] == 10);

    // Steady fighting (want == 1, enabled == 1, isWalkingActive == 1): no redundant walker marks.
    g.walker_marks.clear();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 1);
    CHECK(g.ents[10].walking() == 1);
    CHECK(g.walker_marks.empty());

    // 2. Downed mid-walk: brain off stops walker target/look without breaking isWalkingActive.
    g.ents[10].set_target(3320.0f, 914.0f, 3657.0f);
    g.ents[10].set_look(3321.0f, 914.0f, 3657.0f);
    CHECK(villager_brain_api(42, 10, 0) == KILN_OK);
    CHECK(g.ents[10].enabled() == 0);
    CHECK(g.ents[10].target_zero());
    CHECK(g.ents[10].look_zero());
    CHECK(g.ents[10].walking() == 1);
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 0);
    CHECK(g.ents[10].walking() == 1);

    // 3. Recover: brain back on (0 -> 1). Even if something cleared isWalkingActive while downed, stage restores it.
    g.ents[10].walking() = 0;
    CHECK(villager_brain_api(42, 10, 1) == KILN_OK);
    pre();
    g.walker_marks.clear();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 1);
    CHECK(g.ents[10].walking() == 1);
    CHECK(g.walker_marks.size() == 1 && g.walker_marks[0] == 10);

    // Already enabled (1 == 1) with isWalkingActive == 0: stage self-heals isWalkingActive to 1.
    g.ents[10].walking() = 0;
    g.walker_marks.clear();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 1);
    CHECK(g.ents[10].walking() == 1);
    CHECK(g.walker_marks.size() == 1 && g.walker_marks[0] == 10);

    // 4. Stand -> Fight: 1 -> 0 -> 1 leaves walker ready to move immediately.
    g.ents[10].set_target(10.0f, 20.0f, 30.0f);
    CHECK(villager_brain_api(42, 10, 0) == KILN_OK);
    CHECK(g.ents[10].enabled() == 0);
    CHECK(g.ents[10].target_zero());
    CHECK(g.ents[10].walking() == 1);
    CHECK(villager_brain_api(42, 10, 1) == KILN_OK);
    pre();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 1);
    CHECK(g.ents[10].walking() == 1);
    stop_world();

    // 5. Pre-write fallback (before stage is active): write_switch(e, true) also restores isWalkingActive = 1.
    fresh();
    villager(10, /*enabled=*/0);
    g.ents[10].walking() = 0;
    pre();
    CHECK(villager_brain_api(42, 10, 1) == KILN_OK);
    pre();
    CHECK(g.ents[10].enabled() == 1);
    CHECK(g.ents[10].walking() == 1);
    // Already enabled in Pre-write mode with isWalkingActive == 0: restored without inflating s_pre_writes.
    const uint64_t writes_before = status().pre_writes;
    g.ents[10].walking() = 0;
    pre();
    CHECK(g.ents[10].walking() == 1);
    CHECK(status().pre_writes == writes_before);
    stop_world();
}

void test_return_to_post_drives_return_home_from_idle_and_waits_for_start() {
    fresh();
    g.directory = true;
    villager(10, /*enabled=*/0);
    g.ents[10].state() = 0;         // Invalid: first time his enemy brain runs
    g.ents[10].walking() = 0;
    g.ents[10].walker_state() = 8;  // stale TargetReached from a previous walk
    g.ents[10].set_return_start(999999999LL);
    pre();
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();

    const KilnVec3 post{125.5, 42.0, -310.25};
    CHECK(villager_brain_api(42, 10, 1) == KILN_OK);
    CHECK(villager_return_to_post_api(42, 10, &post) == KILN_OK);
    // Same step: brain is still off, so return does not fire yet.
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 0 && g.ents[10].state() == 0 && g.ents[10].walker_state() == 8);

    // Next step: brain turns on (and isWalkingActive = 1), but state is Invalid (0), so Start is NOT skipped.
    pre();
    g.marks.clear();
    g.walker_marks.clear();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 1 && g.ents[10].walking() == 1);
    CHECK(g.ents[10].state() == 0 && g.ents[10].walker_state() == 8);

    // Game runs Invalid -> Start -> Idle (2); next step enters ReturnHome (7) and resets stale walker state.
    g.ents[10].state() = kStateIdle;
    pre();
    g.marks.clear();
    g.walker_marks.clear();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].state() == kStateReturnHome);
    CHECK(g.ents[10].home_is(125.5f, 42.0f, -310.25f));
    CHECK(g.ents[10].move_target_is(125.5f, 42.0f, -310.25f));
    CHECK(g.ents[10].target_valid() == 1);
    CHECK(g.ents[10].return_start() == now_ns());  // since 0.2.0-dev.33.2: the game's 0.5 s give-up counts from now
    CHECK(g.ents[10].walker_state() == kWalkerStateUnknown);
    CHECK(g.marks.size() == 1 && g.marks[0] == 10);
    CHECK(g.walker_marks.size() == 1 && g.walker_marks[0] == 10);

    // Request was consumed: subsequent steps do not re-write or re-mark even if he returns to Idle.
    g.ents[10].state() = kStateIdle;
    g.ents[10].walker_state() = 8;
    pre();
    g.marks.clear();
    g.walker_marks.clear();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].state() == kStateIdle && g.ents[10].walker_state() == 8);
    CHECK(g.marks.empty() && g.walker_marks.empty());

    // WaitAtHome (9) also transitions into ReturnHome cleanly, including on a self-hosted client world.
    g_side = KILN_SIDE_CLIENT;
    g.ents[10].state() = kStateWaitAtHome;
    g.ents[10].walker_state() = 8;
    const KilnVec3 post2{200.0, 50.0, 100.0};
    CHECK(villager_return_to_post_api(42, 10, &post2) == KILN_OK);
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].state() == kStateReturnHome && g.ents[10].move_target_is(200.0f, 50.0f, 100.0f) &&
          g.ents[10].walker_state() == kWalkerStateUnknown);
    stop_world();
}

// Since 0.2.0-dev.33.2 (a Hold 16-20 m away: his brain went Idle -> ReturnHome -> Idle a few times and he never moved):
// ReturnHome's update gives the path walker 0.5 s from returnHomeStartTime before a Stuck or TargetNotReachable answer
// ends the walk in Idle (server 41bef0566 0x13b94b-0x13b970), and the enter the walk skips sets it to now plus a start
// delay (0x13bb3e-0x13bb94). A 0 there made the give-up's clock the world's whole age: the walker's first such answer
// ended the walk at once. The start time is the world's ECS time at the step's Pre (the stage runs later in the step).
void test_return_starts_the_walks_give_up_clock_now() {
    fresh();
    g.directory = true;
    villager(10, /*enabled=*/0);
    g.ents[10].state() = kStateIdle;
    pre();
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();
    CHECK(villager_brain_api(42, 10, 1) == KILN_OK);
    pre();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 1 && g.ents[10].state() == kStateIdle);

    const KilnVec3 post{30.0, 5.0, 40.0};
    CHECK(villager_return_to_post_api(42, 10, &post) == KILN_OK);
    g_clock = 900;  // 15 s
    pre();
    const int64_t at_pre = now_ns();
    g_clock = 902;  // the clock moves on before enemy01's update: the start stays the Pre's (never in the future)
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].state() == kStateReturnHome && g.ents[10].move_target_is(30.0f, 5.0f, 40.0f));
    CHECK(at_pre == 15000000300LL && g.ents[10].return_start() == at_pre);

    // A core without tick_info (or a world before its first step): 0, the walk as before
    g_core.tick_info = nullptr;
    g.ents[10].state() = kStateIdle;
    const KilnVec3 post2{31.0, 5.0, 40.0};
    CHECK(villager_return_to_post_api(42, 10, &post2) == KILN_OK);
    pre();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].state() == kStateReturnHome && g.ents[10].move_target_is(31.0f, 5.0f, 40.0f));
    CHECK(g.ents[10].return_start() == 0);
    g_core.tick_info = &a_tick_info;
    stop_world();
}

void test_return_to_post_never_interrupts_combat_and_updates_post() {
    fresh();
    g.directory = true;
    villager(10, /*enabled=*/0);
    g.ents[10].state() = kStateCombat;
    g.ents[10].walker_state() = 2;  // Walking
    pre();
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();
    CHECK(villager_brain_api(42, 10, 1) == KILN_OK);
    pre();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 1);

    // In Combat: ReturnToPost must NOT interrupt combat, and must be consumed so it does not fire late after combat.
    const KilnVec3 postA{10.0, 20.0, 30.0};
    CHECK(villager_return_to_post_api(42, 10, &postA) == KILN_OK);
    g.marks.clear();
    g.walker_marks.clear();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].state() == kStateCombat && g.ents[10].walker_state() == 2);
    CHECK(g.marks.empty() && g.walker_marks.empty());
    // Later back in Idle after combat: old pre-combat request was consumed and does NOT fire spuriously.
    g.ents[10].state() = kStateIdle;
    pre();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].state() == kStateIdle);

    // Already walking in ReturnHome toward postA: same post does NOT disturb walker state.
    g.ents[10].state() = kStateReturnHome;
    g.ents[10].set_home(10.0f, 20.0f, 30.0f);
    g.ents[10].set_move_target(10.0f, 20.0f, 30.0f);
    g.ents[10].target_valid() = 1;
    g.ents[10].walker_state() = 2;  // Walking
    CHECK(villager_return_to_post_api(42, 10, &postA) == KILN_OK);
    g.marks.clear();
    g.walker_marks.clear();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].state() == kStateReturnHome && g.ents[10].walker_state() == 2);
    CHECK(g.marks.empty() && g.walker_marks.empty());

    // Changing post while already in ReturnHome updates movementTarget/homeZonePosition and resets walker state.
    const KilnVec3 postB{80.0, 20.0, 90.0};
    CHECK(villager_return_to_post_api(42, 10, &postB) == KILN_OK);
    g.marks.clear();
    g.walker_marks.clear();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].state() == kStateReturnHome);
    CHECK(g.ents[10].home_is(80.0f, 20.0f, 90.0f) && g.ents[10].move_target_is(80.0f, 20.0f, 90.0f));
    CHECK(g.ents[10].target_valid() == 1 && g.ents[10].return_start() == now_ns());
    CHECK(g.ents[10].walker_state() == kWalkerStateUnknown);
    CHECK(g.marks.size() == 1 && g.walker_marks.size() == 1);
    stop_world();
}

void test_return_to_post_validation_cleanup_and_pre_fallback() {
    fresh();
    g.directory = true;
    villager(10, /*enabled=*/0);
    enemy(20);
    g.ents[10].state() = kStateIdle;
    pre();
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();

    const KilnVec3 post{50.0, 10.0, 60.0};
    const KilnVec3 bad{std::nan(""), 0.0, 0.0};
    const KilnVec3 too_far{0.0, -1e100, 0.0};  // finite as a double, infinite in the brain's float3
    CHECK(villager_return_to_post_api(42, 10, &too_far) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(villager_return_to_post_api(0, 10, &post) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(villager_return_to_post_api(42, 0, &post) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(villager_return_to_post_api(42, 10, &bad) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(villager_return_to_post_api(42, 99, &post) == KILN_ERR_NOT_FOUND);
    CHECK(villager_return_to_post_api(42, 20, &post) == KILN_ERR_UNAVAILABLE);
    g.tick = false;
    CHECK(villager_return_to_post_api(42, 10, &post) == KILN_ERR_WRONG_THREAD);
    g.tick = true;

    // Clear with nullptr only clears caller's own request, and succeeds even if entity is gone.
    CHECK(villager_brain_api(42, 10, 1) == KILN_OK);
    CHECK(villager_return_to_post_api(42, 10, &post) == KILN_OK);
    CHECK(villager_return_to_post_api(99, 10, nullptr) == KILN_OK);  // different owner: leaves 42's request
    CHECK(kcr::g_returns.count(10) == 1);
    CHECK(villager_return_to_post_api(42, 10, nullptr) == KILN_OK);  // owner 42 clears it
    CHECK(kcr::g_returns.empty());
    CHECK(villager_return_to_post_api(42, 999, nullptr) == KILN_OK); // gone entity: OK

    // Owner release and brain-off clear pending return requests.
    CHECK(villager_return_to_post_api(42, 10, &post) == KILN_OK);
    brains_release_owner(42);
    CHECK(kcr::g_returns.empty());
    CHECK(villager_brain_api(42, 10, 1) == KILN_OK);
    CHECK(villager_return_to_post_api(42, 10, &post) == KILN_OK);
    CHECK(villager_brain_api(42, 10, 0) == KILN_OK);
    CHECK(kcr::g_returns.empty());
    stop_world();

    // Unloading the last brain owner cancels even a different caller's pending post.
    fresh();
    g.directory = true;
    villager(10, /*enabled=*/0);
    g.ents[10].state() = kStateIdle;
    pre();
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();
    CHECK(villager_brain_api(42, 10, 1) == KILN_OK);
    CHECK(villager_return_to_post_api(99, 10, &post) == KILN_OK);
    brains_release_owner(42);
    CHECK(kcr::g_returns.empty());
    CHECK(villager_brain_api(77, 10, 1) == KILN_OK);
    pre();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].state() == kStateIdle);
    stop_world();

    // Pre-write fallback (when stage is not yet active or refused): Pre applies ReturnHome cleanly.
    fresh();
    g.directory = true;
    g.refuse_wrap = true;
    villager(10, /*enabled=*/0);
    g.ents[10].state() = 0;         // Invalid first
    g.ents[10].walker_state() = 8;  // stale TargetReached
    pre();
    CHECK(villager_brain_api(42, 10, 1) == KILN_OK);
    CHECK(villager_return_to_post_api(42, 10, &post) == KILN_OK);
    pre();  // enabled becomes 1, state is 0 -> deferred so Start runs
    CHECK(g.ents[10].enabled() == 1 && g.ents[10].state() == 0);
    g.ents[10].state() = kStateIdle;
    pre();  // now Idle -> Pre applies ReturnHome and resets walker_state
    CHECK(g.ents[10].state() == kStateReturnHome && g.ents[10].move_target_is(50.0f, 10.0f, 60.0f) &&
          g.ents[10].walker_state() == kWalkerStateUnknown);
    CHECK(kcr::g_returns.empty());
    stop_world();
}

void test_return_after_stage_loss() {
    fresh();
    g.directory = true;
    villager(10, /*enabled=*/0);
    g.ents[10].state() = kStateCombat;
    pre();
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();
    CHECK(villager_brain_api(42, 10, 1) == KILN_OK);
    const KilnVec3 post{50, 10, 60};
    CHECK(villager_return_to_post_api(42, 10, &post) == KILN_OK);
    pre();
    slice({10}, kVillagerArchetype);  // the stage dismisses this request in Combat
    CHECK(g.ents[10].state() == kStateCombat);
    g.ents[10].state() = kStateIdle;
    g.wrap_state = KILN_WRAP_REMOVED;
    pre();  // fallback must not replay a request the last slice already consumed
    CHECK(g.ents[10].state() == kStateIdle && g_returns.empty());
    stop_world();
}

// An order that no longer holds the post (another order, Stand, a calm Watch, a downing: VillagerFights' StopOrders)
// ends the brain's walk home at once, so an Escort never first finishes the walk to the old post.
void test_a_null_post_ends_the_walk_home() {
    fresh();
    g.directory = true;
    villager(10, /*enabled=*/0);
    enemy(20);
    g.ents[10].state() = kStateIdle;
    pre();
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();
    CHECK(villager_brain_api(42, 10, 1) == KILN_OK);
    pre();
    const KilnVec3 post{125.5, 42.0, -310.25};
    CHECK(villager_return_to_post_api(42, 10, &post) == KILN_OK);
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].state() == kStateReturnHome && g.ents[10].target_valid() == 1);
    g.ents[10].set_target(125.5f, 42.0f, -310.25f);  // path_walking took the walk
    g.ents[10].walker_state() = 2;                     // Walking

    // the order goes: Idle, no movement target, a zero walker target (path_walking's zero-target branch stops him)
    CHECK(villager_return_to_post_api(42, 10, nullptr) == KILN_OK);
    CHECK(g.ents[10].state() == kStateIdle && g.ents[10].target_valid() == 0 && g.ents[10].target_zero());
    CHECK(g.ents[10].home_is(125.5f, 42.0f, -310.25f));  // the home zone is the order's to reset (StopOrders)
    CHECK(kcr::g_returns.empty());
    // and nothing comes back on the next steps
    pre();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].state() == kStateIdle);

    // never a fight, nor a walk somewhere else than his home zone (not Kiln's walk to a post)
    g.ents[10].state() = kStateCombat;
    g.ents[10].target_valid() = 1;
    g.ents[10].set_target(1.0f, 2.0f, 3.0f);
    CHECK(villager_return_to_post_api(42, 10, nullptr) == KILN_OK);
    CHECK(g.ents[10].state() == kStateCombat && g.ents[10].target_valid() == 1 && !g.ents[10].target_zero());
    g.ents[10].state() = kStateReturnHome;
    g.ents[10].set_move_target(500.0f, 42.0f, 0.0f);
    CHECK(villager_return_to_post_api(42, 10, nullptr) == KILN_OK);
    CHECK(g.ents[10].state() == kStateReturnHome && !g.ents[10].target_zero());

    // a creature that is no villager body, or no entity at all: OK, nothing written
    g.ents[20].state() = kStateReturnHome;
    CHECK(villager_return_to_post_api(42, 20, nullptr) == KILN_OK);
    CHECK(g.ents[20].state() == kStateReturnHome);
    CHECK(villager_return_to_post_api(42, 999, nullptr) == KILN_OK);
    stop_world();
}

// enemy01's state change resets the path walker every time (SetState: 0x16b230 its state Unknown, 0x16b1c0 the walk
// request). A walk to the post starts from that clean request whatever the walker's last user asked (the stage and the
// Pre fallback alike), and a walk under way to the same post keeps the request ReturnHome's update made.
void test_a_walk_to_the_post_starts_from_a_clean_walk_request() {
    fresh();
    g.directory = true;
    villager(10, /*enabled=*/0);
    g.ents[10].state() = kStateIdle;
    pre();
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();
    CHECK(villager_brain_api(42, 10, 1) == KILN_OK);
    pre();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 1);

    // his walker as the villager side left it; its state already Unknown: the request alone still needs the reset
    g.ents[10].set_other_request();
    g.ents[10].walker_state() = kWalkerStateUnknown;
    const KilnVec3 post{125.5, 42.0, -310.25};
    CHECK(villager_return_to_post_api(42, 10, &post) == KILN_OK);
    g.walker_marks.clear();
    // A short walker view cannot reset the whole request. Retry once the view is usable.
    g.walker_size = kQueryOptions;
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].state() == kStateIdle && g.ents[10].max_iterations() == 2000);
    g.walker_size = sizeof g.ents[10].walker;
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].state() == kStateReturnHome && g.ents[10].walker_state() == kWalkerStateUnknown);
    CHECK(g.ents[10].request_reset());
    CHECK(g.ents[10].max_arrive() == 1.0f);  // ReturnHome's update writes it (the post's radius), not the state change
    CHECK(g.walker_marks.size() == 1 && g.walker_marks[0] == 10);

    // under way to the same post: the request ReturnHome's update made stays, nothing marked
    g.ents[10].set_other_request();
    g.ents[10].walker_state() = 2;  // Walking
    CHECK(villager_return_to_post_api(42, 10, &post) == KILN_OK);
    g.walker_marks.clear();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].walker_state() == 2 && g.ents[10].max_iterations() == 2000 && g.walker_marks.empty());
    stop_world();

    // the Pre fallback (the stage refused) resets it the same way
    fresh();
    g.directory = true;
    g.refuse_wrap = true;
    villager(10, /*enabled=*/0);
    g.ents[10].state() = kStateIdle;
    pre();
    CHECK(villager_brain_api(42, 10, 1) == KILN_OK);
    // The walker may still be active from his last civilian walk even when enabling the brain fails.
    g.ents[10].walking() = 1;
    g.ents[10].set_other_request();
    CHECK(villager_return_to_post_api(42, 10, &post) == KILN_OK);
    kcr::fail_write_at = &g.ents[10].enabled();
    pre();
    CHECK(g.ents[10].enabled() == 0 && g.ents[10].state() == kStateIdle && !g_returns.empty());
    CHECK(!g.ents[10].target_zero() && g.ents[10].max_iterations() == 2000);
    kcr::fail_write_at = nullptr;
    pre();
    CHECK(g.ents[10].enabled() == 1);
    CHECK(g.ents[10].state() == kStateReturnHome && g_returns.empty());
    g.ents[10].state() = kStateIdle;
    g.ents[10].set_other_request();
    g.ents[10].walker_state() = 8;  // TargetReached, left by that request
    CHECK(villager_return_to_post_api(42, 10, &post) == KILN_OK);
    g.walker_size = kQueryOptions;
    pre();
    CHECK(g.ents[10].state() == kStateIdle && g.ents[10].walker_state() == 8 && !kcr::g_returns.empty());
    g.walker_size = 0;
    pre();
    CHECK(g.ents[10].state() == kStateIdle && !kcr::g_returns.empty());
    g.walker_size = sizeof g.ents[10].walker;
    g.ents[10].walking() = 0;
    kcr::fail_write_at = g.ents[10].walker + kWalkingActive;
    pre();
    CHECK(g.ents[10].state() == kStateIdle && !kcr::g_returns.empty());
    kcr::fail_write_at = g.ents[10].walker + kMaxIterations;
    pre();
    CHECK(g.ents[10].state() == kStateIdle && g.ents[10].walker_state() == 8 && !kcr::g_returns.empty());
    kcr::fail_write_at = nullptr;
    pre();
    CHECK(g.ents[10].state() == kStateReturnHome && g.ents[10].walker_state() == kWalkerStateUnknown);
    CHECK(g.ents[10].request_reset() && g.ents[10].max_arrive() == 1.0f);
    // Retargeting a walk that is already in ReturnHome must retry a failed write to its start time.
    const KilnVec3 next{42, 10, 15};
    g.ents[10].set_return_start(999999);
    CHECK(villager_return_to_post_api(42, 10, &next) == KILN_OK);
    kcr::fail_write_at = g.ents[10].dyn + kDynReturnStart;
    pre();
    CHECK(!kcr::g_returns.empty() && !g.ents[10].move_target_is(42, 10, 15));
    kcr::fail_write_at = nullptr;
    pre();
    CHECK(kcr::g_returns.empty() && g.ents[10].move_target_is(42, 10, 15) && g.ents[10].return_start() == now_ns());
    stop_world();
}

// A build whose layout lacks a field the walk to a post needs: the call answers UNAVAILABLE, and kiln.log says so once
// (VillagerCombat goes on without the walk, so a Hold would otherwise stay where he stands without a word).
void test_a_layout_without_the_walk_says_so_once(const char* field, const char* label) {
    Fake f;
    f.no_fields = {field};
    fresh(std::move(f));
    g.directory = true;
    villager(10, /*enabled=*/0);
    g.ents[10].state() = kStateIdle;
    pre();
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();
    CHECK(villager_brain_api(42, 10, 1) == KILN_OK);
    pre();
    const KilnVec3 post{1.0, 2.0, 3.0};
    CHECK(villager_return_to_post_api(42, 10, &post) == KILN_ERR_UNAVAILABLE);
    CHECK(villager_return_to_post_api(42, 10, &post) == KILN_ERR_UNAVAILABLE);
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].state() == kStateIdle && kcr::g_returns.empty());
    int lines = 0;
    for (auto& l : kcr::g_logs)
        if (l.second.rfind("villagers.combat: no walk to a post", 0) == 0) {
            ++lines;
            CHECK(l.first == KILN_LOG_WARN && says(l, label));
        }
    CHECK(lines == 1);
    // the brain gate itself goes on
    CHECK(g.ents[10].enabled() == 1);
    stop_world();
}

// Hits from beyond a leashed guard's EnemySettings.maxTargetDistanceToHomeZone must not pull him past his leash via
// Investigate (enemy01's Investigate never reads EnemySettings). Inside the leash, or without one, stays untouched.
void test_investigate_leash_clears_out_of_leash_suspicious_position() {
    fresh();
    g.directory = true;
    villager(10, /*enabled=*/0);
    g.ents[10].state() = kStateIdle;
    g.ents[10].set_home(100.0f, 50.0f, 200.0f);
    g.ents[10].set_leash(20.0f);
    pre();
    g.wrap_state = KILN_WRAP_ACTIVE;
    pre();
    CHECK(villager_brain_api(42, 10, 1) == KILN_OK);
    pre();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].enabled() == 1);

    // Zero suspicious position: nothing touched, nothing marked.
    g.marks.clear();
    slice({10}, kVillagerArchetype);
    CHECK(g.marks.empty());

    // Hit inside the 20 m leash (6 m and 19.9 m): left alone so Investigate turns him toward the attacker.
    g.ents[10].set_susp_pos(106.0, 50.0, 200.0);
    g.ents[10].inv_flags() = 4;
    g.ents[10].set_inv_next(0);
    g.marks.clear();
    slice({10}, kVillagerArchetype);
    CHECK(!g.ents[10].susp_zero() && g.ents[10].inv_flags() == 4 && g.ents[10].inv_next() == 0);
    CHECK(g.marks.empty());

    g.ents[10].set_susp_pos(119.9, 50.0, 200.0);
    slice({10}, kVillagerArchetype);
    CHECK(!g.ents[10].susp_zero() && g.marks.empty());

    // Hit from beyond the 20 m leash (35 m east) while Idle: cleared before enemy01 reads HasBeenHitRecently / NeedsToInvestigate.
    g.ents[10].set_susp_pos(135.0, 50.0, 200.0);
    g.ents[10].inv_flags() = 5;  // bit 0 (other flag) + bit 2 (urgent)
    g.ents[10].set_inv_next(0);
    g.marks.clear();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].susp_zero());
    CHECK(g.ents[10].inv_flags() == 1);  // bit 2 cleared, other bits preserved
    CHECK(g.ents[10].inv_next() >= now_ns() + 3000000000LL);
    CHECK(g.marks.size() == 1 && g.marks[0] == 10);

    // Next slice sees zero suspicious position and does not re-mark.
    g.marks.clear();
    slice({10}, kVillagerArchetype);
    CHECK(g.marks.empty());

    // Straight-line 3D distance (15 m east + 15 m up = 21.2 m > 20 m leash): also cleared.
    g.ents[10].set_susp_pos(115.0, 65.0, 200.0);
    g.ents[10].inv_flags() = 4;
    g.ents[10].set_inv_next(0);
    g.marks.clear();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].susp_zero() && g.ents[10].inv_flags() == 0 && g.marks.size() == 1);

    // Already in Investigate (5) with MoveToSuspiciousPosition (3) when leash shrinks or hit lands beyond leash:
    // resets sub-state to 0 and clears movementTargetIsValid so Investigate::Update(0) finishes to ReturnHome.
    g.ents[10].state() = 5;  // Investigate
    g.ents[10].inv_state() = 3;
    g.ents[10].target_valid() = 1;
    g.ents[10].set_susp_pos(135.0, 50.0, 200.0);
    g.ents[10].inv_flags() = 4;
    g.ents[10].set_inv_next(0);
    g.marks.clear();
    slice({10}, kVillagerArchetype);
    CHECK(g.ents[10].susp_zero() && g.ents[10].inv_state() == 0 && g.ents[10].target_valid() == 0);
    CHECK(g.ents[10].inv_flags() == 0 && g.ents[10].inv_next() >= now_ns() + 3000000000LL);
    CHECK(g.marks.size() == 1);

    // Unlimited leash (0) or no EnemySettings: 35 m hit stays untouched.
    g.ents[10].state() = kStateIdle;
    g.ents[10].set_leash(0.0f);
    g.ents[10].set_susp_pos(135.0, 50.0, 200.0);
    g.ents[10].inv_flags() = 4;
    g.ents[10].set_inv_next(0);
    g.marks.clear();
    slice({10}, kVillagerArchetype);
    CHECK(!g.ents[10].susp_zero() && g.ents[10].inv_flags() == 4 && g.marks.empty());

    g.ents[10].has_settings = false;
    slice({10}, kVillagerArchetype);
    CHECK(!g.ents[10].susp_zero() && g.ents[10].inv_flags() == 4 && g.marks.empty());
    stop_world();

    // Pre fallback (stage refused): enforces the same leash bound.
    fresh();
    g.directory = true;
    g.refuse_wrap = true;
    villager(10, /*enabled=*/0);
    g.ents[10].state() = 5;  // Investigate
    g.ents[10].inv_state() = 3;
    g.ents[10].target_valid() = 1;
    g.ents[10].set_home(100.0f, 50.0f, 200.0f);
    g.ents[10].set_leash(20.0f);
    pre();
    CHECK(villager_brain_api(42, 10, 1) == KILN_OK);
    g.ents[10].set_susp_pos(135.0, 50.0, 200.0);
    g.ents[10].inv_flags() = 4;
    g.ents[10].set_inv_next(0);
    pre();
    CHECK(g.ents[10].enabled() == 1);
    CHECK(g.ents[10].susp_zero() && g.ents[10].inv_state() == 0 && g.ents[10].target_valid() == 0);
    CHECK(g.ents[10].inv_flags() == 0 && g.ents[10].inv_next() >= now_ns() + 3000000000LL);
    stop_world();
}

void test_brains_stop_walker_clears_target_without_villager_bodies() {
    fresh();
    g.body_row = false;  // no villager combat bodies in this start (g_armed == 0)
    pre();
    auto& e = g.ents[20];
    e.exists = true;
    e.villager = false;
    e.dyn_body = true;
    e.enabled() = 1;
    e.walking_active() = 1;
    e.set_target(10.0f, 20.0f, 30.0f);
    e.set_look(1.0f, 2.0f, 3.0f);
    brains_stop_walker(20);
    CHECK(e.target_zero() && e.look_zero() && e.walking_active() == 1);
    brains_stop_walker(20);  // idempotent when already zero
    CHECK(e.target_zero() && e.look_zero() && e.walking_active() == 1);
    stop_world();
}

}  // namespace

int main() {
    boot();
    test_no_bodies_no_gate();
    test_off_from_the_first_step();
    test_owners_turn_it_on();
    test_on_from_the_next_pre();
    test_new_villagers_before_the_stage_runs();
    test_a_released_ai_switch_layer_leaves_the_gates_value();
    test_unknown_archetype_gates_the_known();
    test_world_stop_forgets_and_the_stage_comes_back();
    test_a_stage_without_a_slot_fails_closed();
    test_no_slot_view_fails_closed_with_kiln_worlds_reason();
    test_a_refused_stage_keeps_pre_writes();
    test_the_gate_says_why_once_per_change();
    test_a_start_without_bodies_says_so_once();
    test_brain_off_stops_active_path_walker();
    test_escort_downed_recover_and_stand_fight_keep_walker_active();
    test_return_to_post_drives_return_home_from_idle_and_waits_for_start();
    test_return_starts_the_walks_give_up_clock_now();
    test_return_to_post_never_interrupts_combat_and_updates_post();
    test_return_to_post_validation_cleanup_and_pre_fallback();
    test_return_after_stage_loss();
    test_a_null_post_ends_the_walk_home();
    test_a_walk_to_the_post_starts_from_a_clean_walk_request();
    test_investigate_leash_clears_out_of_leash_suspicious_position();
    test_brains_stop_walker_clears_target_without_villager_bodies();
    test_a_layout_without_the_walk_says_so_once("returnHomeStartTime", "DynamicEnemy01BehaviorState.returnHomeStartTime");
    test_a_layout_without_the_walk_says_so_once("maxIterations", "DynamicPathWalker.maxIterations");
    std::printf("kiln.creatures brains: %d checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
