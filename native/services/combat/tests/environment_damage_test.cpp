// SPDX-License-Identifier: MIT
// Production slice wrapping and multicast observations over fake qualified health/world leaves.
#include "../environment_damage.cpp"
#include <map>
#include <stdexcept>
namespace kc::environment {
bool guarded(KilnEnvironmentDamageFn fn, const KilnEnvironmentDamage *e, void *u) {
    try {
        fn(e, u);
        return true;
    } catch (...) {
        return false;
    }
}
} // namespace kc::environment
using namespace kc::environment;
static int checks = 0, failures = 0;
#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        ++checks;                                                                                                      \
        if (!(x)) {                                                                                                    \
            ++failures;                                                                                                \
            std::printf("FAIL %d: %s\n", __LINE__, #x);                                                                \
        }                                                                                                              \
    } while (0)
static KilnWorldApi fake_world{};
static KilnCapsApi fake_caps{};
static uint32_t reported = KILN_CAP_PENDING;
static uint32_t fake_session = 1;
static uintptr_t fake_world_ptr = 0x1000;
static bool programs_missing = true;
static bool fail_report = false;
static uint64_t fake_revision = 1;
static uint64_t KILN_CALL read_revision() { return fake_revision; }
static KilnWorldWrapRevisionApi fake_revisions{{sizeof(KilnWorldWrapRevisionApi), 1}, &read_revision};
static bool disabled_wrap = false;
static bool pending_wrap = false;
static int wrap_info_calls = 0;
static KilnCapsChangedFn caps_changed_fn = nullptr;
static void *caps_changed_user = nullptr;
static int caps_unsub_calls = 0;
struct Wrap {
    uint32_t program;
    int32_t stage;
    KilnWrapStageFn fn;
    void *user;
    bool removed = false;
};
static std::map<KilnHandle, Wrap> wraps;
static std::map<KilnEntity, int32_t> health;
static std::vector<KilnEnvironmentDamage> seen;
static int faulty_calls = 0;
static void KILN_CALL observer(const KilnEnvironmentDamage *e, void *) { seen.push_back(*e); }
static void KILN_CALL faulty(const KilnEnvironmentDamage *, void *) {
    ++faulty_calls;
    throw std::runtime_error("fixture");
}
static bool read_health(KilnEntity entity, uint32_t kind, Snapshot *out) {
    const auto it = health.find(entity);
    if (it == health.end())
        return false;
    out->health = it->second;
    out->instant = kind == 4;
    out->instant_known = true;
    return true;
}
static void stage_for(uint32_t program, int32_t stage, KilnGameSlice &slice) {
    slice.stage = stage;
    for (auto &[handle, w] : wraps)
        if (w.program == program && w.stage == stage && !w.removed)
            w.fn(&slice, w.user);
}
static uintptr_t g_bound_world = 1;
static void reset_world(const char *) { g_bound_world = 0; }
#include "environment_world_event.h"
int main() {
    KilnApi core{};
    core.size = sizeof core;
    core.service = [](KilnStr n, uint32_t) -> const void * {
        const std::string name(n.ptr, n.len);
        if (name == kWorldWrapRevision) return &fake_revisions;
        if (name == KILN_WORLD_SERVICE) return &fake_world;
        if (name == KILN_CAPS_SERVICE) return &fake_caps;
        return nullptr;
    };
    core.session = [](KilnSessionInfo *out) -> KilnResult {
        out->worlds[0] = fake_world_ptr;
        out->sessions[0] = fake_session;
        return KILN_OK;
    };
    fake_caps.header.size = sizeof fake_caps;
    fake_caps.report = [](KilnOwner, KilnStr, uint32_t state, uint32_t, KilnStr) -> KilnResult {
        if (fail_report) return KILN_ERR_UNAVAILABLE;
        reported = state;
        return KILN_OK;
    };
    fake_caps.subscribe = [](KilnOwner, KilnCapsChangedFn fn, void *user, KilnHandle *out) -> KilnResult {
        caps_changed_fn = fn;
        caps_changed_user = user;
        *out = 77;
        return KILN_OK;
    };
    fake_caps.unsubscribe = [](KilnHandle h) -> KilnResult {
        if (h == 77) {
            ++caps_unsub_calls;
            caps_changed_fn = nullptr;
            caps_changed_user = nullptr;
        }
        return KILN_OK;
    };
    fake_world.header.size = sizeof fake_world;
    fake_world.game_program_find = [](uint32_t, KilnStr n) -> int32_t {
        if (programs_missing) return -1;
        for (int i = 0; i < 4; ++i)
            if (std::string(n.ptr, n.len) == programs[i].name)
                return i;
        return -1;
    };
    fake_world.game_program_wrap = [](KilnOwner o, uint32_t kind, int32_t index, int32_t stage, int32_t,
                                      KilnWrapStageFn fn, void *user, KilnHandle *out) -> KilnResult {
        CHECK(o == 9 && kind == KILN_WORLD_SERVER);
        *out = wraps.size() + 1;
        wraps[*out] = {uint32_t(index), stage, fn, user};
        return KILN_OK;
    };
    fake_world.game_program_unwrap = [](KilnHandle h) -> KilnResult {
        wraps.at(h).removed = true;
        return KILN_OK;
    };
    fake_world.game_wrap_info = [](KilnHandle h, KilnGameWrapInfo *out) -> KilnResult {
        ++wrap_info_calls;
        out->state = wraps.at(h).removed ? KILN_WRAP_REMOVED : (pending_wrap ? KILN_WRAP_PENDING : KILN_WRAP_ACTIVE);
        out->disabled = disabled_wrap ? KILN_WRAP_BUDGET : 0;
        out->running = 0;
        return KILN_OK;
    };
    core.size = offsetof(KilnApi, session); // the process core can predate session(), even with a new world service
    ready(&core, 9, &read_health, true);
    uint32_t older = 99;
    CHECK(status(&older) == KILN_ERR_UNAVAILABLE && !older);
    core.size = sizeof core;
    ready(&core, 9, &read_health, true);
    // Programs can become visible after many Pres without a change to systems.wraps.
    for (int i = 0; i < 12; ++i) tick();
    CHECK(wraps.empty());
    programs_missing = false;
    // Wraps starting PENDING keep polling until ACTIVE, then steady idle ticks make 0 game_wrap_info calls.
    pending_wrap = true;
    wrap_info_calls = 0;
    tick();
    uint32_t active = 0;
    CHECK(status(&active) == KILN_OK && active == 0 && wrap_info_calls == 8);
    pending_wrap = false;
    fail_report = true;
    tick();
    CHECK(reported == KILN_CAP_UNAVAILABLE);
    fail_report = false;
    tick();
    CHECK(status(&active) == KILN_OK && active == 30 && reported == KILN_CAP_AVAILABLE && wrap_info_calls == 24);
    CHECK(wraps.size() == 8);
    const int after_settle = wrap_info_calls;
    for (int i = 0; i < 100; ++i) tick();
    CHECK(wrap_info_calls == after_settle);  // 0 locked wrap_info calls across 100 steady idle steps
    fake_world_ptr += 0x1000;
    tick();
    CHECK(wrap_info_calls == after_settle + 8);
    // A mod subscribing at runtime triggers an immediate re-check on the very next step.
    KilnHandle a = 0, b = 0;
    CHECK(subscribe(1, &observer, nullptr, &a) == KILN_OK);
    CHECK(subscribe(2, &faulty, nullptr, &b) == KILN_OK);
    const int before_sub_tick = wrap_info_calls;
    tick();
    CHECK(wrap_info_calls == before_sub_tick + 8 && status(&active) == KILN_OK && active == 30);
    // Steady ticks with active subscribers need no periodic polling either.
    const int after_sub_tick = wrap_info_calls;
    for (int i = 0; i < 120; ++i) tick();
    CHECK(wrap_info_calls == after_sub_tick);
    // A single worker stage can be disabled without a systems.wraps capability change.
    disabled_wrap = true;
    ++fake_revision;
    tick();
    CHECK(status(&active) == KILN_OK && active == 0 && reported == KILN_CAP_UNAVAILABLE);
    disabled_wrap = false;
    ++fake_revision;
    tick();
    CHECK(status(&active) == KILN_OK && active == 30 && reported == KILN_CAP_AVAILABLE);
    // A kiln.caps notification on systems.wraps triggers a re-check on the very next step.
    CHECK(caps_changed_fn != nullptr);
    disabled_wrap = true;
    KilnCapRow caps_row{};
    caps_row.size = sizeof caps_row;
    caps_row.name = KilnStr{"systems.wraps", 13};
    caps_changed_fn(&caps_row, KILN_CAP_CHANGE_SET, caps_changed_user);
    tick();
    CHECK(status(&active) == KILN_OK && active == 0 && reported == KILN_CAP_UNAVAILABLE);
    disabled_wrap = false;
    caps_changed_fn(&caps_row, KILN_CAP_CHANGE_SET, caps_changed_user);
    tick();
    CHECK(status(&active) == KILN_OK && active == 30 && reported == KILN_CAP_AVAILABLE);
    std::array<uint32_t, 4> ids = {2000, 0, 0, 0};
    KilnGameSlice slice{};
    slice.size = sizeof slice;
    slice.world_kind = KILN_WORLD_SERVER;
    slice.program_ctx = reinterpret_cast<KilnProgramCtx *>(0x1000);
    slice.step = 1;
    slice.entity_ids = ids.data();
    slice.entity_stride = 16;
    slice.count = 1;
    for (uint32_t kind = 0; kind < 4; ++kind) {
        health[2000] = 20;
        stage_for(kind, KILN_WRAP_BEFORE, slice);
        health[2000] = -5;
        stage_for(kind, KILN_WRAP_AFTER, slice);
        CHECK(seen.size() == kind + 1);
        const auto &e = seen.back();
        CHECK(e.kind == kind + 1 && e.entity == 2000 && e.session == 1 && e.amount == 25);
        CHECK(e.health_before == 20 && e.health_after == -5 && (e.flags & KILN_ENV_DAMAGE_KILLED) && e.display_name[0]);
        CHECK(bool(e.flags & KILN_ENV_DAMAGE_INSTANT) == (kind == 3));
    }
    CHECK(faulty_calls == 1); // a fault disables only that subscriber
    const auto count = seen.size();
    health[2000] = 10;
    stage_for(0, KILN_WRAP_BEFORE, slice);
    health[2000] = 20;
    stage_for(0, KILN_WRAP_AFTER, slice);
    CHECK(seen.size() == count);
    health[2000] = INT32_MAX;
    stage_for(0, KILN_WRAP_BEFORE, slice);
    health[2000] = INT32_MIN;
    stage_for(0, KILN_WRAP_AFTER, slice);
    CHECK(seen.back().amount == INT32_MAX);
    const auto before = seen.size();
    health[2000] = 10;
    stage_for(0, KILN_WRAP_BEFORE, slice);
    health[2000] = 0;
    ++fake_session;
    tick();
    stage_for(0, KILN_WRAP_AFTER, slice);
    CHECK(seen.size() == before);
    health[2000] = 10;
    stage_for(0, KILN_WRAP_BEFORE, slice);
    health[2000] = 0;
    ++slice.step;
    stage_for(0, KILN_WRAP_AFTER, slice);
    CHECK(seen.size() == before);
    CHECK(unsubscribe(2, a) == KILN_ERR_NOT_FOUND);
    const int before_unsub_tick = wrap_info_calls;
    CHECK(unsubscribe(2, b) == KILN_OK);
    tick();
    CHECK(wrap_info_calls == before_unsub_tick + 8);
    CHECK(release(1) == KILN_OK);
    CHECK(subscribe(1, &observer, nullptr, &a) == KILN_ERR_REVOKED);
    // No more server Pre callbacks occur between STOPPING and the main menu.
    KilnWorldEvent stopping{}; stopping.kind = KILN_WORLD_SERVER; stopping.event = KILN_WORLD_STOPPING;
    on_world_event(&stopping, nullptr);
    CHECK(status(&active) == KILN_OK && active == 0);
    CHECK(reported == KILN_CAP_UNAVAILABLE);
    disabled_wrap = true;
    tick();
    CHECK(status(&active) == KILN_OK && active == 0);
    // An older world table or missing caps observer must keep the original next-step polling.
    fake_revisions.header.size = sizeof(KilnServiceHeader);
    ready(&core, 9, &read_health, true);
    tick();
    disabled_wrap = false;
    tick();
    CHECK(status(&active) == KILN_OK && active == 30);
    fake_revisions.header.size = sizeof fake_revisions;
    fake_caps.subscribe = nullptr;
    ready(&core, 9, &read_health, true);
    tick();
    disabled_wrap = true;
    tick();
    CHECK(status(&active) == KILN_OK && active == 0);
    shutdown();
    CHECK(caps_unsub_calls == 2);
    for (const auto &[h, w] : wraps)
        CHECK(w.removed);
    CHECK(status(&active) == KILN_ERR_UNAVAILABLE && active == 0);
    std::printf("environment_damage_test: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
