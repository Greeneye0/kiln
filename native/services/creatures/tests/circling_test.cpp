// SPDX-License-Identifier: MIT
// Circle orders (circling.cpp, since 0.2.0-dev.33.42): an order writes the game's own circling values and only what it gives, keeps
// what the game writes meanwhile and puts it back, takes a creature out of its fight only with hold fire and not in the
// middle of an attack, and says in words why a creature cannot take one. Over a fake world; no game.
#include <cstdarg>
#include <cstdio>
#include <map>
#include <string>
#include <vector>

#include "../circling.cpp"

namespace kcr {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
uint64_t g_step = 0;
Layout L;
Fns fn;
Features F;
std::vector<std::string> g_logs;
void logf(int, const char* fmt, ...) {
    char buf[512];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    g_logs.emplace_back(buf);
}
}  // namespace kcr

namespace {

constexpr uint32_t kDynSize = 0x4e8, kActorSize = 0x10, kTplSize = 0x900;
constexpr uint32_t kState = 0, kCombat = 0xc4, kCState = 0x1f0, kCenter = 0x1f8, kRadius = 0x210, kDirection = 0x214,
                   kHeight = 0x220, kEnabled = 0x498, kFeatOn = 0x4bc, kFeatOff = 0x4c0, kOuter = 0x808, kChanged = 8,
                   kAttackIndex = 0x40, kReachable = 0x150, kTargetCounter = 0x2f8, kExecuted = 0x428;
constexpr uint32_t kCombatBit = 1u << 12, kOtherBit = 1u << 23;

struct Creature {
    std::vector<uint8_t> dyn, actor, tpl, flight = std::vector<uint8_t>(32, 0);
    int64_t pos[3] = {};
    uintptr_t record = 0x1000;
    bool ai = true, steering = true, flies = true;
};
std::map<KilnEntity, Creature> g_world_entities;
uintptr_t g_fake_world = 1;
bool g_tick = true, g_layout_ok = true;
// the fake reflection's numbers, the measured builds' own; a test changes them to show they are read by name
std::map<std::string, int64_t> g_names = {
    {"Invalid", 0},         {"Start", 1},          {"Idle", 2},            {"Dead", 3},
    {"Spawning", 4},        {"Investigate", 5},    {"Combat", 6},          {"ReturnHome", 7},
    {"FleeHome", 8},        {"WaitAtHome", 9},     {"ReactToNoise", 10},   {"Patrol", 11},
    {"TurnAfterPatrol", 12}, {"WaitAfterPatrol", 13}, {"Roaming", 15},     {"Flee", 16},
    {"WaitAfterFlee", 17},  {"Guard", 20},         {"Circling", 26},       {"Attack", 2},
    {"AttackExecution", 3}, {"Block", 4},          {"None", 0},            {"MoveContinuously", 2}};
int64_t g_combat_feature = 12;
std::string g_missing;  // a field or enum name this build does not have
bool g_take_off_on = true;
std::vector<KilnEntity> g_take_offs;
int64_t g_now = 5'000'000'000;

int failures = 0, checks = 0;
uint64_t g_calls = 0;  // reads and writes of the game, any creature
#define CHECK(c)                                                     \
    do {                                                             \
        ++checks;                                                    \
        if (!(c)) {                                                  \
            ++failures;                                              \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c); \
        }                                                            \
    } while (0)

template <class T>
T get(const std::vector<uint8_t>& v, uint32_t off) {
    T t{};
    std::memcpy(&t, v.data() + off, sizeof t);
    return t;
}
template <class T>
void put(std::vector<uint8_t>& v, uint32_t off, T t) {
    std::memcpy(v.data() + off, &t, sizeof t);
}

// A flyer in Idle, airborne, with its own circle: centre (1,2,3) m, radius 50, height 75, to the right.
Creature& make(KilnEntity e) {
    Creature c;
    c.dyn.assign(kDynSize, 0);
    c.actor.assign(kActorSize, 0);
    c.tpl.assign(kTplSize, 0);
    put<uint8_t>(c.dyn, kState, 2);
    put<uint8_t>(c.dyn, kEnabled, 1);
    put<uint8_t>(c.dyn, kDirection, 1);
    put<float>(c.dyn, kRadius, 50.0f);
    put<float>(c.dyn, kHeight, 75.0f);
    const int64_t centre[3] = {kcr::m_to_fixed(1), kcr::m_to_fixed(2), kcr::m_to_fixed(3)};
    std::memcpy(c.dyn.data() + kCenter, centre, sizeof centre);
    put<uint64_t>(c.actor, 0, uint64_t{1} << 39);
    return g_world_entities[e] = std::move(c);
}

KilnCreatureCircleOrder order(double x, double y, double z, uint32_t flags = 0, float radius = 0, float height = 0) {
    KilnCreatureCircleOrder o{};
    o.size = sizeof o;
    o.center = KilnVec3{x, y, z};
    o.flags = flags;
    o.radius = radius;
    o.height = height;
    return o;
}

double centre_x(const Creature& c) { return kcr::fixed_to_m(get<int64_t>(c.dyn, kCenter)); }

KilnCreatureCircleState read(KilnEntity e) {
    KilnCreatureCircleState s{};
    s.size = sizeof s;
    CHECK(kcr::circle_get_api(e, &s) == KILN_OK);
    return s;
}

bool says(const KilnStr& s, const char* part) { return std::string(kcr::sv(s)).find(part) != std::string::npos; }

void reset_world() {
    kcr::circling_release_owner(7);
    kcr::circling_release_owner(8);
    g_world_entities.clear();
}

}  // namespace

namespace kcr {
bool on_tick() { return g_tick; }
uintptr_t world() { return g_fake_world; }
int64_t m_to_fixed(double m) { return static_cast<int64_t>(std::llround(m * 4294967296.0)); }
bool seh_read(const void* p, void* out, size_t n) {
    ++g_calls;
    if (!p) return false;
    std::memcpy(out, p, n);
    return true;
}
bool seh_write(void* p, const void* in, size_t n) {
    ++g_calls;
    if (!p) return false;
    std::memcpy(p, in, n);
    return true;
}
bool entity_exists(KilnEntity e) { return g_world_entities.count(e) != 0; }
void* component(KilnEntity e, uint32_t hash, uint32_t* size) {
    ++g_calls;
    auto it = g_world_entities.find(e);
    if (it == g_world_entities.end()) return nullptr;
    Creature& c = it->second;
    std::vector<uint8_t>* v = nullptr;
    static uint8_t steering[4];
    if (hash == H::Dyn && c.ai) v = &c.dyn;
    else if (hash == H::Actor) v = &c.actor;
    else if (hash == ecs_hash("DynamicFlying") && c.flies) v = &c.flight;
    else if (hash == ecs_hash("SteeringAgent") && c.steering) return steering;
    if (!v) return nullptr;
    if (size) *size = static_cast<uint32_t>(v->size());
    return v->data();
}
bool seh_template_component(uintptr_t, uint32_t hash, uint32_t e, void** out) {
    auto it = g_world_entities.find(e);
    *out = nullptr;
    if (it == g_world_entities.end()) return false;
    if (hash == H::Tpl && it->second.ai) *out = it->second.tpl.data();
    if (hash == ecs_hash("Flying") && it->second.flies) *out = it->second.tpl.data();
    return true;
}
const void* template_value(KilnEntity e, uint32_t hash) {
    auto it = g_world_entities.find(e);
    if (it == g_world_entities.end() || hash != H::Tpl || !it->second.ai) return nullptr;
    return it->second.tpl.data();
}
bool seh_transform(uintptr_t, uint32_t e, int64_t** out) {
    ++g_calls;
    auto it = g_world_entities.find(e);
    if (it == g_world_entities.end()) return false;
    *out = it->second.pos;
    return true;
}
bool seh_record_template(uintptr_t, uint32_t e, uintptr_t* out) {
    ++g_calls;
    auto it = g_world_entities.find(e);
    if (it == g_world_entities.end()) return false;
    *out = it->second.record;
    return true;
}
int64_t rules_ai_switch_offset() { return kEnabled; }
int64_t world_now_ns() { return g_now; }
bool program_take_off_active() { return g_take_off_on; }
void program_take_off(KilnEntity e) { g_take_offs.push_back(e); }
bool type_info(std::string_view qname, TypeInfo* out, std::string*) {
    out->qname = std::string(qname);
    return qname != g_missing;
}
// enum_type 1: the states (and their nested ones), 2: the feature bits, 3: the flight's states, 4: the actor's flags
bool resolve_path(const TypeInfo& t, std::string_view path, FieldRef* out, std::string*) {
    out->enum_type = t.qname == "keen::ecs::EnemySettings" && path == "enabledFeatures" ? 2
                     : t.qname == "keen::ecs::DynamicFlying"                             ? 3
                     : t.qname == "keen::ecs::Actor" && path == "currentState"           ? 4
                                                                                         : 1;
    return true;
}
bool enum_value(uintptr_t enum_type, std::string_view name, int64_t* out) {
    if (name == g_missing) return false;
    if (enum_type == 3) {
        *out = name == "NotFlying";
        return name == "None" || name == "NotFlying";
    }
    if (enum_type == 4) {
        *out = 39;
        return name == "Flying";
    }
    if (enum_type == 2) {
        *out = g_combat_feature;
        return name == "Combat" && g_combat_feature >= 0;
    }
    const auto it = g_names.find(std::string(name));
    if (it == g_names.end()) return false;
    *out = it->second;
    return true;
}
bool field_layout(const TypeInfo& t, std::string_view name, uint32_t* offset, uint32_t* size) {
    struct Row {
        const char* name;
        uint32_t off, size;
    };
    static const Row dyn[] = {{"state", kState, 1},
                              {"stateChangeTime", kChanged, 8},
                              {"targetCounter", kTargetCounter, 2},
                              {"executedStates", kExecuted, 4},
                              {"combatData.selectedAttackIndex", kAttackIndex, 1},
                              {"combatData.isTargetReachable", kReachable, 1},
                              {"combatData.state", kCombat, 1},
                              {"circlingData.state", kCState, 1},
                              {"circlingData.centerPosition", kCenter, 24},
                              {"circlingData.radius", kRadius, 4},
                              {"circlingData.direction", kDirection, 1},
                              {"circlingData.centerHeightOffset", kHeight, 4}};
    if (t.qname == "keen::ecs::Enemy01BehaviorState") {
        *offset = kOuter;
        *size = 1;
        return name == "circlingSetup.useOuterCircleAsCombatPosition";
    }
    if (name == g_missing) return false;
    for (const Row& r : dyn)
        if (name == r.name) {
            *offset = r.off;
            *size = g_layout_ok ? r.size : r.size + 1;
            return true;
        }
    return false;
}
}  // namespace kcr

int main() {
    using namespace kcr;
    L.dyn_enabled = kFeatOn;
    L.dyn_disabled = kFeatOff;
    L.actor_state = 0;
    L.dead_bit = 7;
    circling_pre();  // the world is seen
    KilnStr why{};

    // a build whose fields moved refuses in words, and writes nothing
    {
        Creature& c = make(5);
        g_layout_ok = false;
        const auto o = order(100, 0, 0);
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_ERR_UNAVAILABLE && says(why, "cannot be read"));
        CHECK(centre_x(c) == 1);
        g_layout_ok = true;
        g_tried = false;
        reset_world();
    }
    // a build without one of the names refuses in words and writes nothing; a build that renumbered one is followed
    {
        Creature& c = make(5);
        const auto o = order(100, 0, 0);
        const int64_t circling = g_names["Circling"];
        g_names.erase("Circling");
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_ERR_UNAVAILABLE && says(why, "cannot be read"));
        CHECK(centre_x(c) == 1 && get<uint8_t>(c.dyn, kState) == 2);
        g_names["Circling"] = circling + 1;
        g_tried = false;
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_OK);
        circling_pre();
        CHECK(get<uint8_t>(c.dyn, kState) == circling + 1);
        g_names["Circling"] = circling;
        reset_world();
        g_tried = false;
    }
    // a build without any one of the names it needs: off in words, nothing written, no half
    for (const char* name : {"stateChangeTime", "targetCounter", "executedStates", "combatData.selectedAttackIndex",
                             "combatData.isTargetReachable", "Block", "None", "NotFlying", "Flying", "keen::ecs::EnemySettings",
                             "keen::ecs::Actor", "keen::ecs::DynamicFlying", "switches"}) {
        Creature& c = make(5);
        const auto before = c.dyn;
        const auto o = order(100, 0, 0, KILN_CIRCLE_HOLD_FIRE);
        g_missing = name;
        if (g_missing == "switches") L.dyn_disabled = -1;
        g_tried = false;
        g_f = Fields{};
        g_logs.clear();
        const bool off = circle_set_api(7, 5, &o, &why) == KILN_ERR_UNAVAILABLE && says(why, "cannot be read");
        if (!off || c.dyn != before || g_logs.size() != 1) std::printf("without %s:\n", name);
        CHECK(off && c.dyn == before && g_logs.size() == 1);
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_ERR_UNAVAILABLE && g_logs.size() == 1);  // said once
        L.dyn_disabled = kFeatOff;
        g_missing.clear();
        g_tried = false;
        reset_world();
    }
    // why a creature cannot take an order
    {
        Creature& c = make(5);
        const auto o = order(100, 0, 0);
        c.ai = false;
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_ERR_UNAVAILABLE && says(why, "no enemy AI"));
        c.ai = true;
        put<uint64_t>(c.actor, 0, uint64_t{1} << 7);
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_ERR_UNAVAILABLE && says(why, "dead"));
        put<uint64_t>(c.actor, 0, 0);
        put<uint8_t>(c.dyn, kEnabled, 0);
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_ERR_UNAVAILABLE && says(why, "AI is off"));
        put<uint8_t>(c.dyn, kEnabled, 1);
        c.steering = false;
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_ERR_UNAVAILABLE && says(why, "something else drives"));
        c.steering = true;
        CHECK(circle_set_api(7, 99, &o, &why) == KILN_ERR_NOT_FOUND);
        auto bad = order(100, 0, 0, KILN_CIRCLE_RADIUS, -1);
        CHECK(circle_set_api(7, 5, &bad, &why) == KILN_ERR_INVALID_ARGUMENT);
        bad = order(NAN, 0, 0);
        CHECK(circle_set_api(7, 5, &bad, &why) == KILN_ERR_INVALID_ARGUMENT);
        bad = order(0, 0, 0, 0x80);
        CHECK(circle_set_api(7, 5, &bad, &why) == KILN_ERR_INVALID_ARGUMENT);
        bad = order(0, 0, 0);
        bad.around = 5;
        CHECK(circle_set_api(7, 5, &bad, &why) == KILN_ERR_INVALID_ARGUMENT);
        bad.around = 98;
        CHECK(circle_set_api(7, 5, &bad, &why) == KILN_ERR_NOT_FOUND && says(why, "to circle"));
        g_tick = false;
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_ERR_WRONG_THREAD);
        g_tick = true;
        CHECK(centre_x(c) == 1 && get<uint8_t>(c.dyn, kState) == 2);  // nothing was written
        CHECK(circle_stop_api(7, 5) == KILN_ERR_NOT_FOUND);
        reset_world();
    }
    // an order writes what it gives, and no more; the creature is put into Circling, and back to Idle at the end
    {
        Creature& c = make(5);
        put<uint32_t>(c.dyn, kFeatOn, kOtherBit);
        put<uint8_t>(c.tpl, kOuter, 1);
        const auto o = order(100, 10, -5);
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_OK && why.len == 0);
        CHECK(centre_x(c) == 100);
        CHECK(get<float>(c.dyn, kRadius) == 50 && get<float>(c.dyn, kHeight) == 75 && get<uint8_t>(c.dyn, kDirection) == 1);
        CHECK(get<uint8_t>(c.dyn, kState) == 26 && get<uint8_t>(c.dyn, kCState) == 2);
        CHECK(get<uint32_t>(c.dyn, kFeatOn) == kOtherBit && get<uint32_t>(c.dyn, kFeatOff) == 0);
        const auto s = read(5);
        CHECK((s.flags & KILN_CIRCLE_I_ORDERED) && (s.flags & KILN_CIRCLE_I_CIRCLING) && (s.flags & KILN_CIRCLE_I_FLYING));
        CHECK((s.flags & KILN_CIRCLE_I_FIGHT_USES_CIRCLE) != 0);
        CHECK(s.phase == KILN_CIRCLE_PHASE_CIRCLING && s.owner == 7 && s.center.x == 100 && s.radius == 50);
        // the game recentres it: the order writes again, and keeps the game's value to put back
        const int64_t game_centre = m_to_fixed(42);
        put<int64_t>(c.dyn, kCenter, game_centre);
        circling_pre();
        CHECK(centre_x(c) == 100);
        CHECK(circle_stop_api(8, 5) == KILN_ERR_NOT_FOUND);  // another owner's
        CHECK(circle_stop_api(7, 5) == KILN_OK);
        CHECK(centre_x(c) == 42 && get<uint8_t>(c.dyn, kState) == 2);
        CHECK(read(5).phase == KILN_CIRCLE_PHASE_NONE);
        reset_world();
    }
    // radius, height and direction given: the fight's later values are kept and come back
    {
        Creature& c = make(5);
        auto o = order(100, 0, 0, KILN_CIRCLE_RADIUS | KILN_CIRCLE_HEIGHT | KILN_CIRCLE_DIRECTION, 20, 15);
        o.direction = 0;
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_OK);
        CHECK(get<float>(c.dyn, kRadius) == 20 && get<float>(c.dyn, kHeight) == 15 && get<uint8_t>(c.dyn, kDirection) == 0);
        put<float>(c.dyn, kRadius, 5.0f);  // a phase of its fight
        circling_pre();
        CHECK(get<float>(c.dyn, kRadius) == 20);
        // the same owner asks again without a radius: the game's latest one is back, the rest stays ordered
        const auto again = order(100, 0, 0, KILN_CIRCLE_HEIGHT, 0, 30);
        CHECK(circle_set_api(7, 5, &again, &why) == KILN_OK);
        CHECK(get<float>(c.dyn, kRadius) == 5 && get<float>(c.dyn, kHeight) == 30 && get<uint8_t>(c.dyn, kDirection) == 1);
        circling_release_owner(7);
        CHECK(get<float>(c.dyn, kHeight) == 75 && centre_x(c) == 1);
        reset_world();
    }
    // without hold fire a fighting creature goes on fighting, around the new centre
    {
        Creature& c = make(5);
        put<uint8_t>(c.dyn, kState, 6);
        const auto o = order(100, 0, 0);
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_OK);
        CHECK(centre_x(c) == 100 && get<uint8_t>(c.dyn, kState) == 6 && get<uint32_t>(c.dyn, kFeatOff) == 0);
        CHECK(read(5).phase == KILN_CIRCLE_PHASE_FIGHTING);
        circle_stop_api(7, 5);
        CHECK(get<uint8_t>(c.dyn, kState) == 6);  // never taken out of its fight
        reset_world();
    }
    // hold fire: its Combat switch goes off, the running attack ends first, then it leaves the fight
    {
        Creature& c = make(5);
        put<uint8_t>(c.dyn, kState, 6);
        put<uint8_t>(c.dyn, kCombat, 3);  // AttackExecution
        put<uint32_t>(c.dyn, kFeatOn, kCombatBit | kOtherBit);
        put<uint32_t>(c.dyn, kFeatOff, 4);
        const auto o = order(100, 0, 0, KILN_CIRCLE_HOLD_FIRE);
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_OK);
        CHECK(get<uint8_t>(c.dyn, kState) == 6 && read(5).phase == KILN_CIRCLE_PHASE_WAITING);
        CHECK(get<uint32_t>(c.dyn, kFeatOn) == kOtherBit && get<uint32_t>(c.dyn, kFeatOff) == (4 | kCombatBit));
        put<uint8_t>(c.dyn, kCombat, 4);  // Block: leaving it stops its clip, which only the game does
        circling_pre();
        CHECK(get<uint8_t>(c.dyn, kState) == 6 && read(5).phase == KILN_CIRCLE_PHASE_WAITING);
        put<uint8_t>(c.dyn, kCombat, 1);  // Move
        put<uint8_t>(c.dyn, kAttackIndex, 3);
        circling_pre();
        CHECK(get<uint8_t>(c.dyn, kState) == 26 && read(5).phase == KILN_CIRCLE_PHASE_CIRCLING);
        // what the game's own way out of a fight leaves
        CHECK(get<uint8_t>(c.dyn, kCombat) == 0 && get<uint8_t>(c.dyn, kAttackIndex) == 0xff && get<uint8_t>(c.dyn, kReachable) == 1);
        // the game's attack rules switch a feature of their own meanwhile
        put<uint32_t>(c.dyn, kFeatOff, get<uint32_t>(c.dyn, kFeatOff) | 32);
        circle_stop_api(7, 5);
        CHECK(get<uint32_t>(c.dyn, kFeatOn) == (kCombatBit | kOtherBit));
        CHECK(get<uint32_t>(c.dyn, kFeatOff) == (4 | 32));
        reset_world();
    }
    // a state the order writes leaves what the game's own state change leaves: the time, the states it was in, and a target
    // that counts as new
    {
        Creature& c = make(5);
        put<uint16_t>(c.dyn, kTargetCounter, 9);
        put<uint32_t>(c.dyn, kExecuted, 1u << 1);
        const auto o = order(100, 0, 0);
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_OK);
        CHECK(get<uint16_t>(c.dyn, kTargetCounter) == 0 && get<int64_t>(c.dyn, kChanged) == g_now);
        CHECK(get<uint32_t>(c.dyn, kExecuted) == (1u << 1 | 1u << 26));
        put<uint16_t>(c.dyn, kTargetCounter, 9);  // the game told it of its target meanwhile
        circle_stop_api(7, 5);
        CHECK(get<uint8_t>(c.dyn, kState) == 2 && get<uint16_t>(c.dyn, kTargetCounter) == 0);
        CHECK(get<uint32_t>(c.dyn, kExecuted) == (1u << 1 | 1u << 26 | 1u << 2));
        reset_world();
    }
    // hold fire ends (by a new order, and by the end of the order): a creature that circles by itself fights the target it has
    for (const bool stop : {false, true}) {
        Creature& c = make(5);
        put<uint8_t>(c.dyn, kState, 26);
        const auto held = order(100, 0, 0, KILN_CIRCLE_HOLD_FIRE), open = order(100, 0, 0);
        CHECK(circle_set_api(7, 5, &held, &why) == KILN_OK);
        put<uint16_t>(c.dyn, kTargetCounter, 9);  // TargetSelected came, and was refused
        circling_pre();
        CHECK(get<uint16_t>(c.dyn, kTargetCounter) == 9);
        if (stop) CHECK(circle_stop_api(7, 5) == KILN_OK);
        else CHECK(circle_set_api(7, 5, &open, &why) == KILN_OK);
        CHECK(get<uint32_t>(c.dyn, kFeatOff) == 0 && get<uint16_t>(c.dyn, kTargetCounter) == 0);
        CHECK(get<uint8_t>(c.dyn, kState) == 26);
        reset_world();
    }
    // the service's other writer of the switches, while an order holds fire: it reads the creature's own bit, and what it
    // writes is what the creature has afterwards
    {
        Creature& c = make(5);
        put<uint32_t>(c.dyn, kFeatOn, kCombatBit | kOtherBit);
        const auto o = order(100, 0, 0, KILN_CIRCLE_HOLD_FIRE);
        CHECK(circling_mask_own(5, true, kCombatBit) == kCombatBit && circling_mask_put(5, true, 0) == 0);  // no order
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_OK);
        CHECK(circling_mask_own(5, true, get<uint32_t>(c.dyn, kFeatOn)) == (kCombatBit | kOtherBit));
        CHECK(circling_mask_own(5, false, get<uint32_t>(c.dyn, kFeatOff)) == 0);
        put<uint32_t>(c.dyn, kFeatOn, circling_mask_put(5, true, kOtherBit));     // Enable(Combat) is taken back
        put<uint32_t>(c.dyn, kFeatOff, circling_mask_put(5, false, kCombatBit));  // Disable(Combat)
        circling_pre();
        CHECK(get<uint32_t>(c.dyn, kFeatOn) == kOtherBit && get<uint32_t>(c.dyn, kFeatOff) == kCombatBit);
        circle_stop_api(7, 5);
        CHECK(get<uint32_t>(c.dyn, kFeatOn) == kOtherBit && get<uint32_t>(c.dyn, kFeatOff) == kCombatBit);
        CHECK(circling_mask_own(5, false, kCombatBit) == kCombatBit);
        reset_world();
    }
    // the order ends with the creature's death: its values come back, its state is the game's
    {
        Creature& c = make(5);
        const auto o = order(100, 0, 0, KILN_CIRCLE_HOLD_FIRE);
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_OK && get<uint8_t>(c.dyn, kState) == 26);
        put<uint64_t>(c.actor, 0, uint64_t{1} << 39 | uint64_t{1} << 7);
        circling_pre();
        CHECK(read(5).phase == KILN_CIRCLE_PHASE_NONE && centre_x(c) == 1 && get<uint32_t>(c.dyn, kFeatOff) == 0);
        CHECK(get<uint8_t>(c.dyn, kState) == 26);
        CHECK(circle_stop_api(7, 5) == KILN_ERR_NOT_FOUND);
        reset_world();
    }
    // a creature that flees is left alone until it is done: Circling would let it flee again at once
    {
        Creature& c = make(5);
        put<uint8_t>(c.dyn, kState, 16);
        const auto o = order(100, 0, 0);
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_OK);
        CHECK(get<uint8_t>(c.dyn, kState) == 16 && read(5).phase == KILN_CIRCLE_PHASE_WAITING);
        reset_world();
    }
    // a flyer on the ground takes off, as when the game itself lets it circle: asked once, and again if it stays there
    {
        Creature& c = make(5);
        put<uint64_t>(c.actor, 0, 1);
        put<uint8_t>(c.flight, 0, 1);  // NotFlying
        g_take_offs.clear();
        g_step = 100;
        const auto o = order(100, 0, 0);
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_OK && get<uint8_t>(c.dyn, kState) == 26);
        CHECK(g_take_offs == std::vector<KilnEntity>{5});
        CHECK(std::string(read(5).detail).find("takes off") != std::string::npos);
        for (g_step = 101; g_step < 150; ++g_step) circling_pre();
        CHECK(g_take_offs.size() == 1);
        circling_pre();
        CHECK(g_take_offs.size() == 2);
        put<uint8_t>(c.flight, 0, 7);  // it falls: the game's to finish
        g_step = 300;
        circling_pre();
        CHECK(g_take_offs.size() == 2 && read(5).phase == KILN_CIRCLE_PHASE_WAITING);
        put<uint64_t>(c.actor, 0, uint64_t{1} << 39);
        circling_pre();
        CHECK(g_take_offs.size() == 2 && read(5).phase == KILN_CIRCLE_PHASE_CIRCLING);
        reset_world();
        // a build where Kiln cannot ask for it: its AI keeps its state, else it would sit in Circling on the ground for good
        Creature& b = make(5);
        put<uint64_t>(b.actor, 0, 1);
        g_take_off_on = false;
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_OK && get<uint8_t>(b.dyn, kState) == 2 && g_take_offs.size() == 2);
        CHECK(std::string(read(5).detail).find("ground") != std::string::npos);
        put<uint64_t>(b.actor, 0, uint64_t{1} << 39);
        circling_pre();
        CHECK(get<uint8_t>(b.dyn, kState) == 26 && read(5).phase == KILN_CIRCLE_PHASE_CIRCLING);
        g_take_off_on = true;
        reset_world();
    }
    // busy, appearing and grounded creatures wait, with the reason
    {
        Creature& c = make(5);
        put<uint8_t>(c.dyn, kState, 29);  // Stunned
        const auto o = order(100, 0, 0);
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_OK);
        CHECK(get<uint8_t>(c.dyn, kState) == 29 && read(5).phase == KILN_CIRCLE_PHASE_WAITING);
        put<uint8_t>(c.dyn, kState, 4);  // Spawning
        circling_pre();
        CHECK(get<uint8_t>(c.dyn, kState) == 4 && read(5).phase == KILN_CIRCLE_PHASE_WAITING);
        put<uint8_t>(c.dyn, kState, 15);  // Roaming
        put<uint64_t>(c.actor, 0, 1);     // on the ground
        circling_pre();
        auto s = read(5);
        CHECK(get<uint8_t>(c.dyn, kState) == 26 && s.phase == KILN_CIRCLE_PHASE_WAITING);
        CHECK(std::string(s.detail).find("ground") != std::string::npos);
        c.flies = false;  // a walker walks it
        circling_pre();
        CHECK(read(5).phase == KILN_CIRCLE_PHASE_CIRCLING);
        reset_world();
    }
    // a living target is followed; once it is gone the last place stays
    {
        Creature& c = make(5);
        Creature& t = make(6);
        t.pos[0] = m_to_fixed(10);
        auto o = order(0, 0, 0);
        o.around = 6;
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_OK && centre_x(c) == 10);
        t.pos[0] = m_to_fixed(20);
        circling_pre();
        CHECK(centre_x(c) == 20 && read(5).around == 6);
        g_world_entities.erase(6);
        circling_pre();
        const auto s = read(5);
        CHECK(centre_x(g_world_entities[5]) == 20 && (s.flags & KILN_CIRCLE_I_TARGET_LOST) && s.phase == KILN_CIRCLE_PHASE_CIRCLING);
        make(6).pos[0] = m_to_fixed(500);  // somebody else has the id now
        circling_pre();
        CHECK(centre_x(g_world_entities[5]) == 20 && (read(5).flags & KILN_CIRCLE_I_TARGET_LOST));
        // the same within one step: another creature has the id before the order looked
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_OK && centre_x(g_world_entities[5]) == 500);
        CHECK(!(read(5).flags & KILN_CIRCLE_I_TARGET_LOST));
        g_world_entities[6].record = 0x2000;
        g_world_entities[6].pos[0] = m_to_fixed(900);
        circling_pre();
        CHECK(centre_x(g_world_entities[5]) == 500 && (read(5).flags & KILN_CIRCLE_I_TARGET_LOST));
        reset_world();
    }
    // the newest order wins, and gives back the game's values, not the older order's
    {
        Creature& c = make(5);
        const auto a = order(100, 0, 0), b = order(200, 0, 0);
        CHECK(circle_set_api(7, 5, &a, &why) == KILN_OK);
        CHECK(circle_set_api(8, 5, &b, &why) == KILN_OK && centre_x(c) == 200);
        CHECK(circle_stop_api(7, 5) == KILN_ERR_NOT_FOUND);
        circling_release_owner(8);
        CHECK(centre_x(c) == 1 && get<uint8_t>(c.dyn, kState) == 2);
        reset_world();
    }
    // a creature that was circling by itself goes on circling after the order
    {
        Creature& c = make(5);
        put<uint8_t>(c.dyn, kState, 26);
        put<uint8_t>(c.dyn, kCState, 1);  // on the way to its place on the circle
        const auto o = order(100, 0, 0);
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_OK && get<uint8_t>(c.dyn, kCState) == 2);
        circle_stop_api(7, 5);
        CHECK(get<uint8_t>(c.dyn, kState) == 26 && centre_x(c) == 1 && get<uint8_t>(c.dyn, kCState) == 1);
        reset_world();
    }
    // a reused entity id and a stopped world: nothing is written to what is there now
    {
        make(5);
        const auto o = order(100, 0, 0);
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_OK);
        Creature& other = make(5);
        other.record = 0x2000;
        circling_pre();
        CHECK(centre_x(other) == 1 && read(5).phase == KILN_CIRCLE_PHASE_NONE);
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_OK);
        g_fake_world = 2;
        Creature& fresh = make(5);
        circling_pre();
        CHECK(centre_x(fresh) == 1 && read(5).phase == KILN_CIRCLE_PHASE_NONE);
        reset_world();
    }
    // creatures without an order: a step reads and writes nothing of theirs, with no order at all and beside one
    {
        for (uint32_t e = 10; e < 40; ++e) make(e);
        const auto others = [] {
            std::vector<std::vector<uint8_t>> all;
            for (uint32_t e = 10; e < 40; ++e) all.push_back(g_world_entities[e].dyn);
            return all;
        };
        const auto before = others();
        circling_pre();
        g_calls = 0;
        for (int i = 0; i < 100; ++i) circling_pre();
        CHECK(g_calls == 0 && others() == before);
        CHECK(circling_mask_own(10, true, 0x5000) == 0x5000 && circling_mask_put(10, false, 0x5000) == 0x5000 && g_calls == 0);
        make(5);
        const auto o = order(100, 0, 0, KILN_CIRCLE_HOLD_FIRE);
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_OK);
        g_calls = 0;
        circling_pre();
        const auto one = g_calls;
        for (uint32_t e = 40; e < 400; ++e) make(e);
        g_calls = 0;
        circling_pre();
        CHECK(one > 0 && g_calls == one && others() == before);  // the cost follows the orders, not the creatures
        reset_world();
    }
    // beyond the game's own circles: taken, with one warning
    {
        make(5);
        g_logs.clear();
        const auto o = order(100, 0, 0, KILN_CIRCLE_RADIUS, 500);
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_OK);
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_OK);
        CHECK(g_logs.size() == 1 && g_logs[0].find("not tried") != std::string::npos);
        reset_world();
    }
    std::printf("circling: %d checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
