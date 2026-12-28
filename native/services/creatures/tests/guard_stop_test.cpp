// SPDX-License-Identifier: MIT
// Guard-stop while enemy01 is disabled (layers.cpp layer_clear_guard_if_ai_off + program.cpp program_drop_pending_guard):
// when DynamicEnemy01BehaviorState.enabled == 0 (downed or standing-down villager), enemy01 skips HandleGuardEvents and
// drops StopGuardingEvent. Clearing guardEntityId directly with MK_AI eliminates "StopGuardingEvent sent 4x" spam and
// stale guardEntityId while leaving the normal StopGuardingEvent path untouched when enabled != 0.
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <map>
#include <unordered_map>

#include "../program.cpp"

namespace kcr {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
uint64_t g_step = 10;
Layout L;
Fns fn;
Features F;

void logf(int, const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    std::vprintf(fmt, ap);
    std::printf("\n");
    va_end(ap);
}
int64_t m_to_fixed(double m) { return static_cast<int64_t>(m * 4294967296.0); }
void motion_emit(const std::function<bool(const KilnNpcCommand&)>&) {}

constexpr uint32_t kOffGuard = 0x454;
constexpr uint32_t kOffEnabled = 0x498;

struct FakeEnt {
    uint8_t dyn[1256] = {};
    uint32_t guard() const {
        uint32_t v = 0;
        std::memcpy(&v, dyn + kOffGuard, 4);
        return v;
    }
    void set_guard(uint32_t v) { std::memcpy(dyn + kOffGuard, &v, 4); }
    uint8_t& enabled() { return dyn[kOffEnabled]; }
};
std::map<KilnEntity, FakeEnt> g_fake_ents;

uintptr_t world() { return 0x3000; }
bool on_tick() { return true; }
void* component(KilnEntity e, uint32_t hash, uint32_t* size) {
    if (size) *size = 0;
    auto it = g_fake_ents.find(e);
    if (it == g_fake_ents.end() || hash != H::Dyn) return nullptr;
    if (size) *size = sizeof it->second.dyn;
    return it->second.dyn;
}
bool seh_read(const void* p, void* out, size_t n) {
    if (!p) return false;
    std::memcpy(out, p, n);
    return true;
}
bool seh_write(void* p, const void* in, size_t n) {
    if (!p) return false;
    std::memcpy(p, in, n);
    return true;
}
bool seh_transform(uintptr_t, uint32_t, int64_t**) { return false; }
bool seh_template_slot(uintptr_t, uint32_t, uint32_t, void***) { return false; }
bool seh_record_template(uintptr_t, uint32_t, uintptr_t*) { return false; }
int64_t rules_ai_switch_offset() { return kOffEnabled; }
void ai_release_owner(KilnOwner) {}
void rules_release_owner(KilnOwner) {}
void brains_release_owner(KilnOwner) {}
void anim_state_release_owner(KilnOwner) {}
void hit_shapes_release_owner(KilnOwner) {}
void circling_release_owner(KilnOwner) {}
uint32_t circling_mask_own(KilnEntity, bool, uint32_t mask) { return mask; }
uint32_t circling_mask_put(KilnEntity, bool, uint32_t mask) { return mask; }
std::string component_qname(std::string_view c) { return std::string(c); }
bool type_info(std::string_view qname, TypeInfo* out, std::string*) {
    if (qname != "keen::ecs::DynamicEnemy01BehaviorState") return false;
    out->qname = std::string(qname);
    out->size = 1256;
    out->record = 1;
    return true;
}
bool resolve_path(const TypeInfo& t, std::string_view path, FieldRef* out, std::string*) {
    if (t.qname != "keen::ecs::DynamicEnemy01BehaviorState") return false;
    if (path == "guardEntityId") {
        out->offset = kOffGuard;
        out->bytes = 4;
        out->kind = VKind::Int;
        return true;
    }
    if (path == "enabled") {
        out->offset = kOffEnabled;
        out->bytes = 1;
        out->kind = VKind::Bool;
        return true;
    }
    return false;
}
bool parse_value(const FieldRef&, std::string_view, uint8_t*, std::string*) { return false; }
std::string format_value(const FieldRef&, const uint8_t*) { return {}; }
KilnResult copy_component(const TypeInfo&, const void*, uint8_t*, std::vector<uint32_t>*, std::string*) { return KILN_ERR_UNAVAILABLE; }
bool rebase_relative(uint8_t*, const void*, uint32_t, const std::vector<uint32_t>&) { return false; }
void blank_relative(uint8_t*, uint32_t, const std::vector<uint32_t>&) {}
}  // namespace kcr

namespace {
int checks = 0, failures = 0;
#define CHECK(c)                                                     \
    do {                                                             \
        ++checks;                                                    \
        if (!(c)) {                                                  \
            ++failures;                                              \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c); \
        }                                                            \
    } while (0)
}  // namespace

int main() {
    using namespace kcr;

    // 1. AI disabled (enabled == 0) + matching guardEntityId -> cleared to 0 and MK_AI marked
    g_fake_ents[1268].enabled() = 0;
    g_fake_ents[1268].set_guard(1);
    marks_clear();
    CHECK(layer_clear_guard_if_ai_off(1268, 1) == true);
    CHECK(g_fake_ents[1268].guard() == 0);
    std::unordered_map<KilnEntity, uint32_t> snap;
    mark_snapshot(&snap);
    CHECK(snap.count(1268) == 1 && (snap[1268] & MK_AI) != 0);

    // 2. AI disabled + mismatched target -> untouched, no mark
    g_fake_ents[1268].set_guard(2);
    marks_clear();
    CHECK(layer_clear_guard_if_ai_off(1268, 1) == true);
    CHECK(g_fake_ents[1268].guard() == 2);
    mark_snapshot(&snap);
    CHECK(snap.empty());

    // 3. AI disabled + target 0 -> clears any guard
    CHECK(layer_clear_guard_if_ai_off(1268, 0) == true);
    CHECK(g_fake_ents[1268].guard() == 0);
    mark_snapshot(&snap);
    CHECK(snap.count(1268) == 1 && (snap[1268] & MK_AI) != 0);

    // 4. AI enabled (enabled == 1) -> returns false, leaves guardEntityId for StopGuardingEvent
    g_fake_ents[1268].enabled() = 1;
    g_fake_ents[1268].set_guard(1);
    marks_clear();
    CHECK(layer_clear_guard_if_ai_off(1268, 1) == false);
    CHECK(g_fake_ents[1268].guard() == 1);
    mark_snapshot(&snap);
    CHECK(snap.empty());

    // 5. Missing entity -> returns false
    CHECK(layer_clear_guard_if_ai_off(9999, 1) == false);

    // 6. program_drop_pending_guard drops only matching unsent CMD_GUARD commands
    {
        std::lock_guard lock(g_mu);
        g_queue.clear();
        KilnCreatureCommand g1{sizeof(KilnCreatureCommand), KILN_CREATURE_CMD_GUARD, 1268, 1, 0, 0};
        KilnCreatureCommand g2{sizeof(KilnCreatureCommand), KILN_CREATURE_CMD_GUARD, 1269, 1, 0, 0};
        KilnCreatureCommand atk{sizeof(KilnCreatureCommand), KILN_CREATURE_CMD_ATTACK, 1268, 5, 1000, 0};
        g_queue.push_back(g1);
        g_queue.push_back(g2);
        g_queue.push_back(atk);
    }
    program_drop_pending_guard(1268, 1);
    {
        std::lock_guard lock(g_mu);
        CHECK(g_queue.size() == 2);
        CHECK(g_queue[0].kind == KILN_CREATURE_CMD_GUARD && g_queue[0].entity == 1269);
        CHECK(g_queue[1].kind == KILN_CREATURE_CMD_ATTACK && g_queue[1].entity == 1268);
    }

    std::printf("kiln.creatures guard_stop: %d checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
