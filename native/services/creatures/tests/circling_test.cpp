// SPDX-License-Identifier: MIT
// Circle orders (circling.cpp, since 1.0): an order writes the game's own circling values and only what it gives, keeps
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
                   kHeight = 0x220, kEnabled = 0x498, kFeatOn = 0x4bc, kFeatOff = 0x4c0, kOuter = 0x808;
constexpr uint32_t kCombatBit = 1u << 12, kOtherBit = 1u << 23;

struct Creature {
    std::vector<uint8_t> dyn, actor, tpl;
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
    {"AttackExecution", 3}, {"MoveContinuously", 2}};
int64_t g_combat_feature = 12;

int failures = 0, checks = 0;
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
    if (!p) return false;
    std::memcpy(out, p, n);
    return true;
}
bool seh_write(void* p, const void* in, size_t n) {
    if (!p) return false;
    std::memcpy(p, in, n);
    return true;
}
bool entity_exists(KilnEntity e) { return g_world_entities.count(e) != 0; }
void* component(KilnEntity e, uint32_t hash, uint32_t* size) {
    auto it = g_world_entities.find(e);
    if (it == g_world_entities.end()) return nullptr;
    Creature& c = it->second;
    std::vector<uint8_t>* v = nullptr;
    static uint8_t steering[4];
    if (hash == H::Dyn && c.ai) v = &c.dyn;
    else if (hash == H::Actor) v = &c.actor;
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
bool seh_transform(uintptr_t, uint32_t e, int64_t** out) {
    auto it = g_world_entities.find(e);
    if (it == g_world_entities.end()) return false;
    *out = it->second.pos;
    return true;
}
bool seh_record_template(uintptr_t, uint32_t e, uintptr_t* out) {
    auto it = g_world_entities.find(e);
    if (it == g_world_entities.end()) return false;
    *out = it->second.record;
    return true;
}
int64_t rules_ai_switch_offset() { return kEnabled; }
bool type_info(std::string_view qname, TypeInfo* out, std::string*) {
    out->qname = std::string(qname);
    return true;
}
// enum_type 1: the states (and their nested ones), 2: the feature bits
bool resolve_path(const TypeInfo& t, std::string_view path, FieldRef* out, std::string*) {
    out->enum_type = t.qname == "keen::ecs::EnemySettings" && path == "enabledFeatures" ? 2 : 1;
    return true;
}
bool enum_value(uintptr_t enum_type, std::string_view name, int64_t* out) {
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
        put<uint8_t>(c.dyn, kCombat, 1);  // Move
        circling_pre();
        CHECK(get<uint8_t>(c.dyn, kState) == 26 && read(5).phase == KILN_CIRCLE_PHASE_CIRCLING);
        // the game's attack rules switch a feature of their own meanwhile
        put<uint32_t>(c.dyn, kFeatOff, get<uint32_t>(c.dyn, kFeatOff) | 32);
        circle_stop_api(7, 5);
        CHECK(get<uint32_t>(c.dyn, kFeatOn) == (kCombatBit | kOtherBit));
        CHECK(get<uint32_t>(c.dyn, kFeatOff) == (4 | 32));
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
        const auto o = order(100, 0, 0);
        CHECK(circle_set_api(7, 5, &o, &why) == KILN_OK);
        circle_stop_api(7, 5);
        CHECK(get<uint8_t>(c.dyn, kState) == 26 && centre_x(c) == 1);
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
