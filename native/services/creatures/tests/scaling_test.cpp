// SPDX-License-Identifier: MIT
// Native tests for DynamicEnemyScaling invalidation in layers.cpp + refl.cpp.
// Exercises a faithful simulation of the game's enemy_scaling ECS program (verified against server 27235125 0x131a10
// and client 27234833 0x3743e0): nextUpdateTime gate, lastTargets/lastLevel skip guard, prevLastLevel == 0 full-heal
// init branch vs prevLastLevel != 0 proportional scaling branch, allowDownScaling high-water mark, and
// lastDamageMultiplier preservation.
#include <cmath>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <limits>
#include <map>
#include <string>
#include <strings.h>
#include <unordered_map>
#include <vector>

#define _strnicmp strncasecmp
#include "../refl.cpp"
#include "../layers.cpp"

// Windows stubs declared in stubs/windows.h.
void GetSystemInfo(SYSTEM_INFO* si) { si->dwAllocationGranularity = 0x10000; }
size_t VirtualQuery(const void*, MEMORY_BASIC_INFORMATION*, size_t) { return 0; }
void* VirtualAlloc(void*, size_t, uint32_t, uint32_t) { return nullptr; }
bool VirtualFree(void*, size_t, uint32_t) { return false; }
void* _aligned_malloc(size_t size, size_t align) {
    void* p = nullptr;
    if (posix_memalign(&p, align < sizeof(void*) ? sizeof(void*) : align, size) != 0) return nullptr;
    return p;
}
void _aligned_free(void* p) { std::free(p); }
int _stricmp(const char* a, const char* b) { return strcasecmp(a, b); }

namespace kcr {

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
uint64_t g_step = 1;
Layout L;
Fns fn;
Features F;

std::vector<std::string> g_logs, g_log;  // every line; the warnings alone
void logf(int level, const char* fmt, ...) {
    char buf[512];
    va_list a;
    va_start(a, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, a);
    va_end(a);
    g_logs.emplace_back(buf);
    if (level == KILN_LOG_WARN) g_log.emplace_back(buf);
}
bool parse_guid(std::string_view, uint8_t*) { return false; }
std::string guid_text(const uint8_t*) { return {}; }
void ai_release_owner(KilnOwner) {}
void rules_release_owner(KilnOwner) {}
void brains_release_owner(KilnOwner) {}
void anim_state_release_owner(KilnOwner) {}
void hit_shapes_release_owner(KilnOwner) {}
void circling_release_owner(KilnOwner) {}
// an order that holds fire has the Combat bit of one creature: what layers.cpp writes is kept for the order's end
KilnEntity g_held_entity = 0;
uint32_t g_held_bit = 0, g_held_on = 0, g_held_off = 0;  // the bits the creature has without the order
uint32_t circling_mask_own(KilnEntity e, bool enabled, uint32_t mask) {
    return e != g_held_entity ? mask : (mask & ~g_held_bit) | (enabled ? g_held_on : g_held_off);
}
uint32_t circling_mask_put(KilnEntity e, bool enabled, uint32_t mask) {
    if (e != g_held_entity) return mask;
    (enabled ? g_held_on : g_held_off) = mask & g_held_bit;
    return (mask & ~g_held_bit) | (enabled ? 0 : g_held_bit);
}
int64_t rules_ai_switch_offset() { return -1; }

namespace test {

struct ScalingOffsets {
    uint32_t next_update = 0;
    uint32_t last_targets = 8;
    uint32_t last_level = 12;
    uint32_t last_damage_mult = 16;
    uint32_t total_size = 40;
};

struct EnemyScalingData {
    int64_t updateInterval = 5'000'000'000LL;  // 5 s in ns
    uint8_t scaleHealth = 1;
    uint8_t scaleDamage = 1;
    uint8_t scaleStamina = 1;
    uint8_t _pad0 = 0;
    float healthScaling = 0.48f;
    float damageScaling = 0.05f;
    float staminaScaling = 0.25f;
    uint8_t allowDownScaling = 0;
    uint8_t minPlayerCount = 1;
    uint8_t _pad1[2] = {};
    float healthScaleFactor = 1.0f;
    float staminaScaleFactor = 1.0f;
    uint8_t _pad2[4] = {};
};
static_assert(sizeof(EnemyScalingData) == 40);

struct BehaviorData {
    float aggroRange = 10.0f;
    uint8_t _pad[12] = {};
};

struct Entity {
    uintptr_t template_info = 0x1000;
    bool alive = true;
    // Level attribute component: header(8) + Level(u32 +8) + Level_Max(u32 +12)
    uint8_t level_comp[16] = {};
    // Scale component: float(+0)
    uint8_t scale_comp[4] = {};
    // Resist component: header(8) + 19 * float(+8)
    uint8_t resist_comp[8 + 4 * 19] = {};
    // Movement attribute component: header(8) + 18 speeds (dataStorage; 3 = walk, 4 = run)
    uint8_t movement_comp[80] = {};
    float run_speed() const {
        float v = 0;
        std::memcpy(&v, movement_comp + 8 + 4 * 4, 4);
        return v;
    }
    // DamageMod attribute component: header(8) + DamageMod(+8) + Base(+12) + Mult(+16) + Adder(+20)
    uint8_t damage_comp[24] = {};
    uint8_t health_comp[16] = {};
    // keen::ecs::Actor: the current state flags at +8
    uint8_t actor_comp[16] = {};
    // DynamicEnemyScaling component (resizable for shifted-offset tests)
    std::vector<uint8_t> scaling_comp;
    // Health and stamina state updated by enemy_scaling
    int32_t health_base = 0;
    int32_t health_adder = 0;
    int32_t health_max = 0;
    int32_t health_cur = 0;
    int32_t stamina_base = 0;
    int32_t stamina_max = 0;
    int32_t stamina_cur = 0;
    // Per-entity template slots
    void* scaling_slot = nullptr;
    void* behavior_slot = nullptr;
    // enemy01's own state and the optional EnemySettings a spawner (or a villager's combat body) gives it: empty = absent
    std::vector<uint8_t> dyn_comp;
    std::vector<uint8_t> settings_comp;

    uint32_t level() const {
        uint32_t v = 0;
        std::memcpy(&v, level_comp + 8, 4);
        return v;
    }
    void set_level_raw(uint32_t lv, uint32_t mx = 105) {
        std::memcpy(level_comp + 8, &lv, 4);
        std::memcpy(level_comp + 12, &mx, 4);
    }
    float damage_mult() const {
        float v = 0;
        std::memcpy(&v, damage_comp + 16, 4);
        return v;
    }
    void set_damage_raw(float base, float mult, float adder = 0.0f) {
        float val = base * mult + adder;
        std::memcpy(damage_comp + 8, &val, 4);
        std::memcpy(damage_comp + 12, &base, 4);
        std::memcpy(damage_comp + 16, &mult, 4);
        std::memcpy(damage_comp + 20, &adder, 4);
    }
};

// keen::ecs::DynamicEnemy01BehaviorState and EnemySettings as the tests lay them out (not the game's offsets: layers.cpp
// reads them from the reflection)
struct BrainOffsets {
    uint32_t state = 4, home = 12, enabled = 32, disabled = 36, dyn_size = 48;
    uint32_t set_enabled = 8, set_disabled = 12, leash = 20, set_size = 28;
    bool has_leash = true;  // false: a build whose EnemySettings lacks maxTargetDistanceToHomeZone
};

struct World {
    std::map<KilnEntity, Entity> ents;
    BrainOffsets brain;
    std::unordered_map<uint32_t, uintptr_t> types;
    std::deque<std::string> names;
    std::deque<std::vector<uint8_t>> records;
    EnemyScalingData shared_scaling;
    BehaviorData shared_behavior;
    ScalingOffsets offsets;

    template <class T>
    static void put(std::vector<uint8_t>& b, size_t at, T v) {
        std::memcpy(b.data() + at, &v, sizeof v);
    }

    struct FieldSpec {
        const char* name;
        uintptr_t type;
        uint64_t offset;
    };

    uintptr_t reg_type(const char* qname, uint32_t kind, uint32_t size, std::vector<FieldSpec> fields = {}) {
        auto& qn = names.emplace_back(qname);
        auto& fr = records.emplace_back(std::max<size_t>(fields.size(), 1) * 48);
        for (size_t i = 0; i < fields.size(); ++i) {
            auto& fname = names.emplace_back(fields[i].name);
            put(fr, i * 48 + 0, reinterpret_cast<uintptr_t>(fname.data()));
            put(fr, i * 48 + 8, static_cast<uint64_t>(fname.size()));
            put(fr, i * 48 + 16, fields[i].type);
            put(fr, i * 48 + 24, fields[i].offset);
        }
        auto& t = records.emplace_back(128);
        const uint32_t h = fnv1a(qname);
        put(t, 32, reinterpret_cast<uintptr_t>(qn.data()));
        put(t, 40, static_cast<uint64_t>(qn.size()));
        put(t, 56, uintptr_t{0});
        put(t, 64, size);
        put(t, 72, static_cast<uint32_t>(fields.size()));
        put(t, 76, kind);
        put(t, 80, h);
        put(t, 88, fields.empty() ? uintptr_t{0} : reinterpret_cast<uintptr_t>(fr.data()));
        const uintptr_t addr = reinterpret_cast<uintptr_t>(t.data());
        types[h] = addr;
        return addr;
    }

    void build_reflection(ScalingOffsets off = {}) {
        offsets = off;
        types.clear();
        names.clear();
        records.clear();
        L.type_hash = 80;
        const uintptr_t t_bool = reg_type("keen::bool", 0x01, 1);
        const uintptr_t t_u8 = reg_type("keen::uint8", 0x02, 1);
        const uintptr_t t_u32 = reg_type("keen::uint32", 0x06, 4);
        const uintptr_t t_s32 = reg_type("keen::sint32", 0x07, 4);
        const uintptr_t t_f32 = reg_type("keen::float32", 0x0A, 4);
        const uintptr_t t_time = reg_type("keen::Time", 0x12, 8);
        const uintptr_t t_pcs = reg_type("keen::ecs::PlayerCountScaling", 0x12, 20, {
            {"scaleHealth", t_bool, 0},
            {"scaleDamage", t_bool, 1},
            {"scaleStamina", t_bool, 2},
            {"healthScaling", t_f32, 4},
            {"damageScaling", t_f32, 8},
            {"staminaScaling", t_f32, 12},
            {"allowDownScaling", t_bool, 16},
            {"minPlayerCount", t_u8, 17},
        });
        const uintptr_t t_els = reg_type("keen::ecs::EnemyLevelScaling", 0x12, 8, {
            {"healthScaleFactor", t_f32, 0},
            {"staminaScaleFactor", t_f32, 4},
        });
        reg_type("keen::ecs::EnemyScaling", 0x12, 40, {
            {"updateInterval", t_time, 0},
            {"playerCountScaling", t_pcs, 8},
            {"enemyLevelScaling", t_els, 28},
        });
        reg_type("keen::ecs::DynamicEnemyScaling", 0x12, off.total_size, {
            {"nextUpdateTime", t_time, off.next_update},
            {"lastTargets", t_u32, off.last_targets},
            {"lastLevel", t_u32, off.last_level},
            {"lastDamageMultiplier", t_f32, off.last_damage_mult},
            {"initialBaseMaxHealth", t_s32, off.last_damage_mult + 4},
        });
        reg_type("keen::ecs::Enemy01BehaviorState", 0x12, 16, {
            {"aggroRange", t_f32, 0},
        });
        reg_type("keen::ecs::Health", 0x12, 16, {{"Health", t_s32, 8}});           // per entity only
        reg_type("keen::ecs::EnemyPhases", 0x12, 16, {{"phaseCount", t_u32, 0}});  // a template part, not this creature's
        const uintptr_t t_f3 = reg_type("keen::float3", 0x12, 12, {{"x", t_f32, 0}, {"y", t_f32, 4}, {"z", t_f32, 8}});
        reg_type("keen::ecs::DynamicEnemy01BehaviorState", 0x12, brain.dyn_size, {
            {"state", t_u8, brain.state},
            {"homeZonePosition", t_f3, brain.home},
            {"enabledFeatures", t_u32, brain.enabled},
            {"disabledFeatures", t_u32, brain.disabled},
        });
        std::vector<FieldSpec> set = {{"enabledFeatures", t_u32, brain.set_enabled}, {"disabledFeatures", t_u32, brain.set_disabled}};
        if (brain.has_leash) set.push_back({"maxTargetDistanceToHomeZone", t_f32, brain.leash});
        reg_type("keen::ecs::EnemySettings", 0x12, brain.set_size, set);
        L.dyn_enabled = brain.enabled;
        L.dyn_disabled = brain.disabled;
    }

    template <class T>
    static T rd(const std::vector<uint8_t>& c, uint32_t off) {
        T v{};
        std::memcpy(&v, c.data() + off, sizeof v);
        return v;
    }
    template <class T>
    static void wr(std::vector<uint8_t>& c, uint32_t off, T v) {
        std::memcpy(c.data() + off, &v, sizeof v);
    }

    // A creature with enemy01, its brain in `state`; settings: it has an EnemySettings (zeroed)
    Entity& add_brain(KilnEntity id, uint8_t state, bool settings) {
        Entity& e = add_entity(id);
        e.dyn_comp.assign(brain.dyn_size, 0);
        wr<uint8_t>(e.dyn_comp, brain.state, state);
        if (settings) e.settings_comp.assign(brain.set_size, 0);
        return e;
    }

    // enemy01's first update (server 27410843): entering Start (1) copies EnemySettings' two masks over its own
    // (0x1258d6-0x1258e2, only with the component), and entering Spawning (4) makes where it stands its home
    // (0x13c781-0x13c78f).
    void enter_start(KilnEntity id) {
        Entity& e = ents.at(id);
        if (!e.settings_comp.empty()) {
            wr(e.dyn_comp, brain.enabled, rd<uint32_t>(e.settings_comp, brain.set_enabled));
            wr(e.dyn_comp, brain.disabled, rd<uint32_t>(e.settings_comp, brain.set_disabled));
        }
        wr<uint8_t>(e.dyn_comp, brain.state, 1);
    }
    void enter_spawning(KilnEntity id, float x, float y, float z) {
        Entity& e = ents.at(id);
        wr(e.dyn_comp, brain.home, x);
        wr(e.dyn_comp, brain.home + 4, y);
        wr(e.dyn_comp, brain.home + 8, z);
        wr<uint8_t>(e.dyn_comp, brain.state, 4);
    }
    void first_step(KilnEntity id, float x, float y, float z) {
        enter_start(id);
        enter_spawning(id, x, y, z);
    }

    Entity& add_entity(KilnEntity id, uint32_t level = 1, uint32_t level_max = 105) {
        Entity& e = ents[id];
        e = Entity{};
        e.template_info = 0x1000 + id;
        e.set_level_raw(level, level_max);
        float one = 1.0f;
        std::memcpy(e.scale_comp, &one, 4);
        for (int i = 0; i < 19; ++i) std::memcpy(e.resist_comp + 8 + 4 * i, &one, 4);
        for (int i = 0; i < 16; ++i) {
            float spd = 5.0f;
            std::memcpy(e.movement_comp + 8 + 4 * i, &spd, 4);
        }
        e.set_damage_raw(1.0f, 1.0f, 0.0f);
        e.scaling_comp.assign(offsets.total_size, 0);
        e.scaling_slot = &shared_scaling;
        e.behavior_slot = &shared_behavior;
        return e;
    }

    template <class T>
    T rd_scaling(const Entity& e, uint32_t off) const {
        T v{};
        std::memcpy(&v, e.scaling_comp.data() + off, sizeof v);
        return v;
    }
    template <class T>
    void wr_scaling(Entity& e, uint32_t off, T v) {
        std::memcpy(e.scaling_comp.data() + off, &v, sizeof v);
    }

    // Faithful simulation of enemy_scaling (server 27235125 0x131a10 / client 27234833 0x3743e0).
    // Returns true if scaling recalculated Health/Stamina, false if skipped by time or cache guard.
    bool run_enemy_scaling(KilnEntity id, int64_t world_time, uint32_t player_targets = 0) {
        auto it = ents.find(id);
        if (it == ents.end() || !it->second.alive) return false;
        Entity& e = it->second;
        const auto* tpl = static_cast<const EnemyScalingData*>(e.scaling_slot);
        if (!tpl) return false;

        // 0x131b49: cmp qword ptr [rax], rbx; jg skip
        const int64_t next_time = rd_scaling<int64_t>(e, offsets.next_update);
        if (next_time > world_time) return false;
        wr_scaling<int64_t>(e, offsets.next_update, world_time + tpl->updateInterval);

        // 0x131c3c: currentLevel from Level attribute
        const uint32_t cur_level = e.level();

        // 0x131e19..0x131e99: target count with minPlayerCount, allowDownScaling, and >= 1 clamp
        uint32_t targets = std::max<uint32_t>(player_targets, tpl->minPlayerCount);
        const uint32_t last_targets = rd_scaling<uint32_t>(e, offsets.last_targets);
        if (!tpl->allowDownScaling && targets < last_targets) targets = last_targets;
        if (targets < 1) targets = 1;

        // 0x131ecc..0x131f04: skip if both lastTargets == targets and lastLevel == currentLevel
        const uint32_t last_level = rd_scaling<uint32_t>(e, offsets.last_level);
        if (last_targets == targets && cur_level == last_level) return false;

        // 0x131f39..0x131f9c: save prevLastLevel, store new lastTargets & lastLevel
        const uint32_t prev_last_level = last_level;
        wr_scaling<uint32_t>(e, offsets.last_targets, targets);
        wr_scaling<uint32_t>(e, offsets.last_level, cur_level);

        const int32_t old_hp_max = e.health_max;
        const int32_t old_hp_cur = e.health_cur;
        const int32_t old_st_max = e.stamina_max;
        const int32_t old_st_cur = e.stamina_cur;

        // 0x132221..0x132378: DamageMod_Multiplier updated only when |new - lastDamageMultiplier| > eps
        float new_dmg_mult = 1.0f;
        if (tpl->scaleDamage) new_dmg_mult *= (static_cast<float>(targets - 1) * tpl->damageScaling + 1.0f);
        const float last_dmg = rd_scaling<float>(e, offsets.last_damage_mult);
        const float eps = 1e-5f * std::max({1.0f, std::fabs(new_dmg_mult), std::fabs(last_dmg)});
        if (std::fabs(new_dmg_mult - last_dmg) > eps) {
            e.set_damage_raw(1.0f, new_dmg_mult, 0.0f);
            wr_scaling<float>(e, offsets.last_damage_mult, new_dmg_mult);
        }

        // 0x13237d..0x1323e2: compute newHealthMaxBase & newStaminaMaxBase
        float hf = tpl->healthScaleFactor;
        if (tpl->scaleHealth) hf *= (static_cast<float>(targets - 1) * tpl->healthScaling + 1.0f);
        float sf = tpl->staminaScaleFactor;
        if (tpl->scaleStamina) sf *= (static_cast<float>(targets - 1) * tpl->staminaScaling + 1.0f);
        const uint32_t lvl = cur_level == 0 ? 1u : cur_level;
        const int32_t new_hp_base = std::max<int32_t>(1, static_cast<int32_t>(std::trunc(100.0f * static_cast<float>(lvl) * hf)));
        const int32_t new_st_base = std::max<int32_t>(1, static_cast<int32_t>(std::trunc(30.0f * static_cast<float>(lvl) * sf)));

        // 0x1323e5..0x132651: Health update
        e.health_base = new_hp_base;
        e.health_max = new_hp_base + e.health_adder;
        if (prev_last_level != 0 && old_hp_max != 0) {
            e.health_cur = static_cast<int32_t>(std::trunc((static_cast<float>(new_hp_base) / static_cast<float>(old_hp_max)) *
                                                           static_cast<float>(old_hp_cur)));
        } else {
            e.health_cur = new_hp_base;
        }

        // 0x132656..0x1328c7: Stamina update
        e.stamina_base = new_st_base;
        e.stamina_max = new_st_base;
        if (prev_last_level != 0 && old_st_max != 0) {
            e.stamina_cur = static_cast<int32_t>(std::trunc((static_cast<float>(new_st_base) / static_cast<float>(old_st_max)) *
                                                            static_cast<float>(old_st_cur)));
        } else {
            e.stamina_cur = new_st_base;
        }
        return true;
    }
};

World g_w;

void free_all_copies() {
    for (auto& [id, st] : g_ents)
        for (auto& c : st.copies) free_copy(c.data, c.nearby);
    for (auto& p : g_free) free_copy(p.p, p.nearby);
    g_ents.clear();
    g_free.clear();
}

void reset_state(ScalingOffsets off = {}, BrainOffsets brain = {}) {
    free_all_copies();
    marks_clear();
    g_scaling = ScalingLayout{};
    g_scaling_pending.clear();
    g_field_warned.clear();
    g_logs.clear();
    g_dyn_resolved = false;
    g_settings_resolved = false;
    g_off_home = g_off_guard = g_off_enabled = g_off_state = g_off_leash = g_off_set_on = g_off_set_off = -1;
    g_step = 1;
    g_w = World{};
    g_w.brain = brain;
    g_w.build_reflection(off);
    F = Features{};
    F.components = true;
    F.slots = true;
    F.reflection = true;
}

}  // namespace test

uintptr_t world() { return 1; }

void* component(KilnEntity e, uint32_t hash, uint32_t* size) {
    if (size) *size = 0;
    auto it = test::g_w.ents.find(e);
    if (it == test::g_w.ents.end() || !it->second.alive) return nullptr;
    if (hash == H::Level) {
        if (size) *size = sizeof(it->second.level_comp);
        return it->second.level_comp;
    }
    if (hash == H::Scale) {
        if (size) *size = sizeof(it->second.scale_comp);
        return it->second.scale_comp;
    }
    if (hash == H::Resist) {
        if (size) *size = sizeof(it->second.resist_comp);
        return it->second.resist_comp;
    }
    if (hash == H::Movement) {
        if (size) *size = sizeof(it->second.movement_comp);
        return it->second.movement_comp;
    }
    if (hash == H::Damage) {
        if (size) *size = sizeof(it->second.damage_comp);
        return it->second.damage_comp;
    }
    if (hash == H::Scaling) {
        if (size) *size = static_cast<uint32_t>(it->second.scaling_comp.size());
        return it->second.scaling_comp.data();
    }
    for (auto [h, c] : {std::pair{H::Dyn, &it->second.dyn_comp}, std::pair{ecs_hash("EnemySettings"), &it->second.settings_comp}})
        if (hash == h && !c->empty()) {
            if (size) *size = static_cast<uint32_t>(c->size());
            return c->data();
        }
    if (hash == H::Actor) {
        if (size) *size = sizeof it->second.actor_comp;
        return it->second.actor_comp;
    }
    if (hash == ecs_hash("Health")) {
        if (size) *size = sizeof it->second.health_comp;
        return it->second.health_comp;
    }
    return nullptr;
}

bool entity_exists(KilnEntity e) {
    auto it = test::g_w.ents.find(e);
    return it != test::g_w.ents.end() && it->second.alive;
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
bool seh_record_template(uintptr_t, uint32_t e, uintptr_t* out) {
    auto it = test::g_w.ents.find(e);
    if (it == test::g_w.ents.end() || !it->second.alive) return false;
    *out = it->second.template_info;
    return true;
}
bool seh_template_slot(uintptr_t, uint32_t hash, uint32_t e, void*** out) {
    auto it = test::g_w.ents.find(e);
    if (it == test::g_w.ents.end() || !it->second.alive) return false;
    if (hash == ecs_hash("EnemyScaling")) {
        *out = &it->second.scaling_slot;
        return true;
    }
    if (hash == H::Tpl) {
        *out = &it->second.behavior_slot;
        return true;
    }
    return true;  // the creature is there and has no such slot
}
bool seh_template_component(uintptr_t w, uint32_t hash, uint32_t e, void** out) {
    void** s = nullptr;
    if (!seh_template_slot(w, hash, e, &s) || !s) return false;
    *out = *s;
    return true;
}
bool seh_type_by_hash(uint32_t hash, uintptr_t* out) {
    auto it = test::g_w.types.find(hash);
    if (it == test::g_w.types.end()) return false;
    *out = it->second;
    return true;
}

}  // namespace kcr

namespace {

int checks = 0, failures = 0;
#define CHECK(c)                                                             \
    do {                                                                     \
        ++checks;                                                            \
        if (!(c)) {                                                          \
            ++failures;                                                      \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c);         \
        }                                                                    \
    } while (0)

constexpr KilnOwner kVillagerOwner = 100;
constexpr KilnOwner kModOwner = 200;
constexpr const char* kHealthScalePath = "enemyLevelScaling.healthScaleFactor";

// Mimics GameVillagerCombat.Values: reset HealthScale, set own * factor when != 1, set Level.
void apply_fight_values(KilnEntity e, int level, double health_factor, double damage_factor = 1.0) {
    KilnCreatureValue dmg{};
    dmg.number = damage_factor;
    CHECK(kcr::layer_set(kVillagerOwner, e, KILN_CF_DAMAGE, 0, &dmg) == KILN_OK);
    CHECK(kcr::copy_reset(kVillagerOwner, e, "EnemyScaling", kHealthScalePath, nullptr) == KILN_OK);
    if (health_factor != 1.0) {
        std::string own_s;
        CHECK(kcr::copy_get(e, "EnemyScaling", kHealthScalePath, &own_s, nullptr) == KILN_OK);
        const double own = std::strtod(own_s.c_str(), nullptr);
        char buf[64];
        std::snprintf(buf, sizeof buf, "%.9g", own * health_factor);
        CHECK(kcr::copy_set(kVillagerOwner, e, "EnemyScaling", kHealthScalePath, buf) == KILN_OK);
    }
    KilnCreatureValue lv{};
    lv.number = level;
    CHECK(kcr::layer_set(kVillagerOwner, e, KILN_CF_LEVEL, 0, &lv) == KILN_OK);
}

// Mimics GameVillagerCombat.Clear -> CreatureRef.Reset: drops owner's layers and private copies.
void apply_stand(KilnEntity e) {
    CHECK(kcr::layer_reset(kVillagerOwner, e, 0, 0, nullptr) == KILN_OK);
    CHECK(kcr::copy_reset(kVillagerOwner, e, "", "", nullptr) == KILN_OK);
}

void test_same_level_health_factor_change_and_reset_to_one() {
    kcr::test::reset_state();
    auto& ent = kcr::test::g_w.add_entity(10, 1);
    int64_t t = 1'000'000'000LL;
    // Initial spawn scaling at level 1, factor 1.0 -> 100/100 HP
    CHECK(kcr::test::g_w.run_enemy_scaling(10, t));
    CHECK(ent.health_max == 100 && ent.health_cur == 100);

    // Fight 1: level 4, factor 1.25 -> 500/500 HP
    t += 40'000'000LL;
    apply_fight_values(10, 4, 1.25, 2.5);
    CHECK(kcr::test::g_w.run_enemy_scaling(10, t));
    CHECK(ent.health_max == 500 && ent.health_cur == 500);
    CHECK(std::fabs(ent.damage_mult() - 2.5f) < 1e-4f);  // DamageFactor preserved

    // Fight 2 (same level 4, new factor 6.04, no Stand) -> 2416/2416 HP on the very next step!
    t += 40'000'000LL;
    apply_fight_values(10, 4, 6.04, 2.5);
    CHECK(kcr::test::g_w.run_enemy_scaling(10, t));
    CHECK(ent.health_max == 2416 && ent.health_cur == 2416);
    CHECK(std::fabs(ent.damage_mult() - 2.5f) < 1e-4f);

    // Fight 3 (same level 4, returning HealthFactor back to 1.0) -> 400/400 HP!
    t += 40'000'000LL;
    apply_fight_values(10, 4, 1.0, 2.5);
    CHECK(kcr::test::g_w.run_enemy_scaling(10, t));
    CHECK(ent.health_max == 400 && ent.health_cur == 400);
    CHECK(std::fabs(ent.damage_mult() - 2.5f) < 1e-4f);
}

void test_stand_then_fight_same_tick_and_later_tick() {
    kcr::test::reset_state();
    auto& ent = kcr::test::g_w.add_entity(11, 1);
    int64_t t = 1'000'000'000LL;
    CHECK(kcr::test::g_w.run_enemy_scaling(11, t));
    CHECK(ent.health_max == 100);

    // Fight at level 4, factor 1.2275 (~491 HP)
    t += 40'000'000LL;
    apply_fight_values(11, 4, 1.2275);
    CHECK(kcr::test::g_w.run_enemy_scaling(11, t));
    CHECK(ent.health_max == 491 && ent.health_cur == 491);

    // Stand + Fight on the SAME tick (before enemy_scaling runs in between) with same level 4 and factor 6.04!
    t += 40'000'000LL;
    apply_stand(11);
    apply_fight_values(11, 4, 6.04);
    CHECK(kcr::test::g_w.run_enemy_scaling(11, t));
    CHECK(ent.health_max == 2416 && ent.health_cur == 2416);

    // Stand alone when fight level == original level (1 == 1): max health must return to civilian baseline!
    auto& ent2 = kcr::test::g_w.add_entity(12, 1);
    CHECK(kcr::test::g_w.run_enemy_scaling(12, t));
    CHECK(ent2.health_max == 100);

    t += 40'000'000LL;
    apply_fight_values(12, 1, 6.04);
    CHECK(kcr::test::g_w.run_enemy_scaling(12, t));
    CHECK(ent2.health_max == 604);

    t += 40'000'000LL;
    apply_stand(12);
    CHECK(kcr::test::g_w.run_enemy_scaling(12, t));
    CHECK(ent2.health_max == 100);

    // Later Fight after Stand when original level == fight level (1 == 1) with a new factor
    t += 40'000'000LL;
    apply_fight_values(12, 1, 3.5);
    CHECK(kcr::test::g_w.run_enemy_scaling(12, t));
    CHECK(ent2.health_max == 350);
}

void test_proportional_health_no_heal_to_full_and_never_scaled_init() {
    kcr::test::reset_state();
    // Case A: never-scaled entity (lastTargets == 0, lastLevel == 0) keeps initial full-heal fill
    auto& fresh = kcr::test::g_w.add_entity(20, 4);
    fresh.health_max = 100;  // non-zero template health, injured to 10 before first enemy_scaling
    fresh.health_cur = 10;
    CHECK(kcr::copy_set(kModOwner, 20, "EnemyScaling", kHealthScalePath, "2.0") == KILN_OK);
    // lastLevel must remain 0 because entity has never been scaled yet
    CHECK(kcr::test::g_w.rd_scaling<uint32_t>(fresh, kcr::test::g_w.offsets.last_level) == 0);
    CHECK(kcr::test::g_w.run_enemy_scaling(20, 1'000'000'000LL));
    CHECK(fresh.health_max == 800 && fresh.health_cur == 800);  // initial full fill preserved

    // Case B: already-scaled injured entity must scale proportionally, NEVER heal to full
    fresh.health_cur = 400;  // 50% HP (400 / 800)
    fresh.stamina_cur = 60;  // 50% stamina (60 / 120)
    CHECK(kcr::copy_set(kModOwner, 20, "EnemyScaling", kHealthScalePath, "4.0") == KILN_OK);
    CHECK(kcr::test::g_w.run_enemy_scaling(20, 1'040'000'000LL));
    CHECK(fresh.health_max == 1600 && fresh.health_cur == 800);  // stays 50%
    CHECK(fresh.stamina_max == 120 && fresh.stamina_cur == 60);  // stays 50%

    // Case C: dead entity (0 HP) stays dead (0 HP), never resurrected
    fresh.health_cur = 0;
    CHECK(kcr::copy_set(kModOwner, 20, "EnemyScaling", kHealthScalePath, "2.0") == KILN_OK);
    CHECK(kcr::test::g_w.run_enemy_scaling(20, 1'080'000'000LL));
    CHECK(fresh.health_max == 800 && fresh.health_cur == 0);
}

void test_direct_enemy_scaling_edits_same_level_write_and_edge_cases() {
    kcr::test::reset_state();
    auto& ent = kcr::test::g_w.add_entity(30, 5);
    int64_t t = 1'000'000'000LL;
    CHECK(kcr::test::g_w.run_enemy_scaling(30, t, 3));  // 3 players, allowDownScaling == 0 -> lastTargets == 3
    // 5 * 100 * (1 + 2 * 0.48) = 500 * 1.96 = 980
    CHECK(ent.health_max == 980);
    CHECK(kcr::test::g_w.rd_scaling<uint32_t>(ent, kcr::test::g_w.offsets.last_targets) == 3);

    // 1. Direct c.Ai.Set("EnemyScaling...") without setting Level triggers rescale AND preserves lastTargets = 3
    t += 40'000'000LL;
    CHECK(kcr::copy_set(kModOwner, 30, "EnemyScaling", kHealthScalePath, "2.0") == KILN_OK);
    CHECK(kcr::test::g_w.run_enemy_scaling(30, t, 1));  // 1 player now, but allowDownScaling == 0 keeps targets == 3
    CHECK(ent.health_max == 1960);
    CHECK(kcr::test::g_w.rd_scaling<uint32_t>(ent, kcr::test::g_w.offsets.last_targets) == 3);

    // 2. Setting EnemyScaling to the exact same value does NOT spuriously trigger enemy_scaling
    t += 40'000'000LL;
    CHECK(kcr::copy_set(kModOwner, 30, "EnemyScaling", kHealthScalePath, "2.0") == KILN_OK);
    CHECK(!kcr::test::g_w.run_enemy_scaling(30, t, 1));

    // 3. Editing a non-EnemyScaling template component does NOT invalidate scaling
    t += 40'000'000LL;
    CHECK(kcr::copy_set(kModOwner, 30, "Enemy01BehaviorState", "aggroRange", "25.0") == KILN_OK);
    CHECK(!kcr::test::g_w.run_enemy_scaling(30, t, 1));

    // 4. A Level write of the level he has clears nextUpdateTime only (as before this lane): enemy_scaling sees a changed
    // Level by itself, and an unchanged one has nothing to re-scale (a re-run at the same base would put a creature with a
    // max-health Adder at its share of the base: test_noop_changes_keep_a_raised_max_health)
    t += 40'000'000LL;
    CHECK(kcr::copy_reset(kModOwner, 30, "EnemyScaling", kHealthScalePath, nullptr) == KILN_OK);
    CHECK(kcr::test::g_w.run_enemy_scaling(30, t, 1));
    CHECK(ent.health_max == 980);
    t += 40'000'000LL;
    kcr::test::g_w.wr_scaling<int64_t>(ent, kcr::test::g_w.offsets.next_update, t + 5'000'000'000LL);
    KilnCreatureValue same_lv{};
    same_lv.number = 5;
    CHECK(kcr::layer_set(kModOwner, 30, KILN_CF_LEVEL, 0, &same_lv) == KILN_OK);
    CHECK(kcr::test::g_w.rd_scaling<int64_t>(ent, kcr::test::g_w.offsets.next_update) == 0);
    CHECK(kcr::test::g_w.rd_scaling<uint32_t>(ent, kcr::test::g_w.offsets.last_level) == 5);
    CHECK(!kcr::test::g_w.run_enemy_scaling(30, t, 1));
    CHECK(ent.health_max == 980);
    CHECK(kcr::layer_reset(kModOwner, 30, KILN_CF_LEVEL, 0, nullptr) == KILN_OK);

    // 5. Already-scaled entity whose Level == 0 (lastTargets == 1, lastLevel == 0) still rescales proportionally
    auto& lv0 = kcr::test::g_w.add_entity(31, 0);
    CHECK(kcr::test::g_w.run_enemy_scaling(31, t));
    CHECK(lv0.health_max == 100 && lv0.health_cur == 100);
    CHECK(kcr::test::g_w.rd_scaling<uint32_t>(lv0, kcr::test::g_w.offsets.last_level) == 0);
    CHECK(kcr::test::g_w.rd_scaling<uint32_t>(lv0, kcr::test::g_w.offsets.last_targets) == 1);
    lv0.health_cur = 50;
    t += 40'000'000LL;
    CHECK(kcr::copy_set(kModOwner, 31, "EnemyScaling", kHealthScalePath, "2.0") == KILN_OK);
    CHECK(kcr::test::g_w.run_enemy_scaling(31, t));
    CHECK(lv0.health_max == 200 && lv0.health_cur == 100);  // proportional, not healed to 200

    // 6. Mod unload (release_owner_now) drops EnemyScaling override and rescales back
    t += 40'000'000LL;
    CHECK(kcr::release_owner_now(kModOwner) > 0);
    CHECK(kcr::test::g_w.run_enemy_scaling(31, t));
    CHECK(lv0.health_max == 100 && lv0.health_cur == 50);

    // 7. copy_refresh invalidates scaling when shared template changed
    t += 40'000'000LL;
    CHECK(kcr::copy_set(kModOwner, 31, "EnemyScaling", "enemyLevelScaling.staminaScaleFactor", "2.0") == KILN_OK);
    CHECK(kcr::test::g_w.run_enemy_scaling(31, t));
    CHECK(lv0.stamina_max == 60 && lv0.health_max == 100);
    kcr::test::g_w.shared_scaling.healthScaleFactor = 2.5f;
    t += 40'000'000LL;
    uint32_t refreshed = 0;
    CHECK(kcr::copy_refresh(31, &refreshed) == KILN_OK && refreshed == 1);
    CHECK(kcr::test::g_w.run_enemy_scaling(31, t));
    CHECK(lv0.health_max == 250);
    kcr::test::g_w.shared_scaling.healthScaleFactor = 1.0f;

    // 8. Extreme Level == UINT32_MAX uses UINT32_MAX - 1 sentinel
    auto& extreme = kcr::test::g_w.add_entity(32, std::numeric_limits<uint32_t>::max(), std::numeric_limits<uint32_t>::max());
    kcr::test::g_w.wr_scaling<uint32_t>(extreme, kcr::test::g_w.offsets.last_targets, 1);
    kcr::test::g_w.wr_scaling<uint32_t>(extreme, kcr::test::g_w.offsets.last_level, std::numeric_limits<uint32_t>::max());
    CHECK(kcr::copy_set(kModOwner, 32, "EnemyScaling", kHealthScalePath, "2.0") == KILN_OK);
    CHECK(kcr::test::g_w.rd_scaling<uint32_t>(extreme, kcr::test::g_w.offsets.last_level) == std::numeric_limits<uint32_t>::max() - 1);
}

void test_shifted_reflection_offsets_and_fallback() {
    // 1. Move DynamicEnemyScaling fields to non-default offsets to prove layers.cpp reads them from reflection.
    kcr::test::ScalingOffsets shifted;
    shifted.next_update = 8;
    shifted.last_targets = 20;
    shifted.last_level = 24;
    shifted.last_damage_mult = 28;
    shifted.total_size = 48;
    kcr::test::reset_state(shifted);
    auto& ent = kcr::test::g_w.add_entity(40, 4);
    int64_t t = 1'000'000'000LL;
    CHECK(kcr::test::g_w.run_enemy_scaling(40, t));
    CHECK(ent.health_max == 400);

    t += 40'000'000LL;
    apply_fight_values(40, 4, 2.5);
    CHECK(kcr::test::g_w.run_enemy_scaling(40, t));
    CHECK(ent.health_max == 1000);

    // 2. Multi-owner stack on EnemyScaling + direct owner==0 write + layers_pre slot re-point.
    kcr::test::reset_state();
    auto& e2 = kcr::test::g_w.add_entity(41, 4);
    t = 1'000'000'000LL;
    CHECK(kcr::test::g_w.run_enemy_scaling(41, t));
    CHECK(e2.health_max == 400);

    t += 40'000'000LL;
    CHECK(kcr::copy_set(kVillagerOwner, 41, "EnemyScaling", kHealthScalePath, "2.0") == KILN_OK);
    CHECK(kcr::copy_set(kModOwner, 41, "EnemyScaling", kHealthScalePath, "5.0") == KILN_OK);
    CHECK(kcr::test::g_w.run_enemy_scaling(41, t));
    CHECK(e2.health_max == 2000);

    // Dropping the lower shadowed owner leaves effective factor 5.0 unchanged: no spurious rescale.
    t += 40'000'000LL;
    CHECK(kcr::copy_reset(kVillagerOwner, 41, "EnemyScaling", kHealthScalePath, nullptr) == KILN_OK);
    CHECK(!kcr::test::g_w.run_enemy_scaling(41, t));
    CHECK(e2.health_max == 2000);

    // Direct owner==0 edit into the existing private copy invalidates scaling.
    t += 40'000'000LL;
    CHECK(kcr::copy_set(0, 41, "EnemyScaling", kHealthScalePath, "3.0") == KILN_OK);
    CHECK(kcr::test::g_w.run_enemy_scaling(41, t));
    CHECK(e2.health_max == 1200);

    // Engine resets the template slot back to shared data; layers_pre re-points it and invalidates scaling.
    e2.scaling_slot = &kcr::test::g_w.shared_scaling;
    t += 40'000'000LL;
    kcr::layers_pre();
    CHECK(e2.scaling_slot != &kcr::test::g_w.shared_scaling);
    CHECK(kcr::test::g_w.run_enemy_scaling(41, t));
    CHECK(e2.health_max == 1200);

    // 3. Fallback when reflection is unavailable: KILN_CF_LEVEL clears offset 0 (nextUpdateTime) only, never corrupts lastLevel.
    kcr::test::reset_state();
    kcr::F.reflection = false;
    auto& e3 = kcr::test::g_w.add_entity(42, 4);
    kcr::test::g_w.wr_scaling<int64_t>(e3, 0, 9'999'999'999LL);
    kcr::test::g_w.wr_scaling<uint32_t>(e3, 8, 1);
    kcr::test::g_w.wr_scaling<uint32_t>(e3, 12, 4);
    KilnCreatureValue lv5{};
    lv5.number = 5;
    CHECK(kcr::layer_set(kModOwner, 42, KILN_CF_LEVEL, 0, &lv5) == KILN_OK);
    CHECK(kcr::test::g_w.rd_scaling<int64_t>(e3, 0) == 0);
    CHECK(kcr::test::g_w.rd_scaling<uint32_t>(e3, 12) == 4);  // untouched without reflection
}

// Review (12-09): a change that leaves the EnemyScaling the entity reads as enemy_scaling last scaled it never re-runs
// enemy_scaling. A re-run at the same base sets Health to trunc(base x current / max), its share of the base: a villager
// with a max-health Adder (Combat.RaiseMaxHealth) drops to a third, and kiln.combat corrects that only after the base changed.
void test_noop_changes_keep_a_raised_max_health() {
    kcr::test::reset_state();
    auto& w = kcr::test::g_w;
    auto& ent = w.add_entity(50, 1);
    int64_t t = 1'000'000'000LL;
    CHECK(w.run_enemy_scaling(50, t));
    t += 40'000'000LL;
    apply_fight_values(50, 4, 2.0);
    CHECK(w.run_enemy_scaling(50, t));
    CHECK(ent.health_base == 800 && ent.health_cur == 800);
    CHECK(kcr::g_scaling_pending.size() == 1);
    kcr::layers_pre();  // enemy_scaling took the invalidation: nothing waits any more
    CHECK(kcr::g_scaling_pending.empty());
    // Combat.RaiseMaxHealth to 2400: kiln.combat's share in the Adder, and he is at full health
    ent.health_adder = 1600;
    ent.health_max = 2400;
    ent.health_cur = 2400;

    // 1. The same order again (VillagerCombat.Order, or Fight with the same options): Values resets the factor, sets the
    // same one and writes the same Level
    t += 40'000'000LL;
    apply_fight_values(50, 4, 2.0);
    CHECK(!w.run_enemy_scaling(50, t));
    CHECK(ent.health_max == 2400 && ent.health_cur == 2400);
    CHECK(w.rd_scaling<uint32_t>(ent, w.offsets.last_level) == 4);

    // 2. Stand and a Fight with the same options in one tick
    t += 40'000'000LL;
    apply_stand(50);
    apply_fight_values(50, 4, 2.0);
    CHECK(!w.run_enemy_scaling(50, t));
    CHECK(ent.health_max == 2400 && ent.health_cur == 2400);

    // 3. A Level write of the level he has (another mod's layer on top, then dropped)
    t += 40'000'000LL;
    KilnCreatureValue lv4{};
    lv4.number = 4;
    CHECK(kcr::layer_set(kModOwner, 50, KILN_CF_LEVEL, 0, &lv4) == KILN_OK);
    CHECK(!w.run_enemy_scaling(50, t));
    t += 40'000'000LL;
    CHECK(kcr::layer_reset(kModOwner, 50, KILN_CF_LEVEL, 0, nullptr) == KILN_OK);
    CHECK(!w.run_enemy_scaling(50, t));
    CHECK(ent.health_cur == 2400);

    // 4. A change that comes back within the tick (another mod's factor on top, then dropped) restores lastLevel
    t += 40'000'000LL;
    CHECK(kcr::copy_set(kModOwner, 50, "EnemyScaling", kHealthScalePath, "5.0") == KILN_OK);
    CHECK(w.rd_scaling<uint32_t>(ent, w.offsets.last_level) != 4);
    CHECK(kcr::copy_reset(kModOwner, 50, "EnemyScaling", kHealthScalePath, nullptr) == KILN_OK);
    CHECK(w.rd_scaling<uint32_t>(ent, w.offsets.last_level) == 4);
    CHECK(!w.run_enemy_scaling(50, t));
    CHECK(ent.health_cur == 2400);

    // 5. A real change still re-scales, also after a no-op in the same tick, and also once enemy_scaling took the last one
    t += 40'000'000LL;
    apply_fight_values(50, 4, 2.0);
    apply_fight_values(50, 4, 3.0);
    CHECK(w.run_enemy_scaling(50, t));
    CHECK(ent.health_base == 1200 && ent.health_max == 2800);
    t += 40'000'000LL;
    apply_fight_values(50, 4, 2.0);
    CHECK(w.run_enemy_scaling(50, t));
    CHECK(ent.health_base == 800 && ent.health_max == 2400);
    // the game's own re-scale: the next step's no-op order leaves him alone again
    t += 40'000'000LL;
    ent.health_cur = 2400;
    apply_fight_values(50, 4, 2.0);
    CHECK(!w.run_enemy_scaling(50, t));
    CHECK(ent.health_cur == 2400);

    // 6. The engine re-initialized his slot to the shared data while it held the same bytes as his copy: nothing to re-scale
    t += 40'000'000LL;
    CHECK(kcr::copy_set(kVillagerOwner, 50, "EnemyScaling", kHealthScalePath, "1.0") == KILN_OK);
    CHECK(w.run_enemy_scaling(50, t));
    CHECK(ent.health_base == 400);
    ent.health_cur = ent.health_max;
    ent.scaling_slot = &w.shared_scaling;
    t += 40'000'000LL;
    kcr::layers_pre();
    CHECK(ent.scaling_slot != &w.shared_scaling);
    CHECK(!w.run_enemy_scaling(50, t));
    CHECK(ent.health_cur == ent.health_max);
}

// ---- the chase leash (EnemySettings.maxTargetDistanceToHomeZone), and what enemy01's first step writes over

constexpr uint32_t kCombat = 1u << 12, kPatrol = 1u << 7, kRun = 1u << 16;  // keen::ecs::EnemyFeature bits

KilnResult set_number(KilnOwner o, KilnEntity e, uint32_t field, double v) {
    KilnCreatureValue c{};
    c.number = v;
    return kcr::layer_set(o, e, field, 0, &c);
}
float leash_of(const kcr::test::Entity& e) { return kcr::test::World::rd<float>(e.settings_comp, kcr::test::g_w.brain.leash); }
uint32_t mask_of(const kcr::test::Entity& e) { return kcr::test::World::rd<uint32_t>(e.dyn_comp, kcr::test::g_w.brain.enabled); }
float home_x(const kcr::test::Entity& e) { return kcr::test::World::rd<float>(e.dyn_comp, kcr::test::g_w.brain.home); }

void test_leash_layers() {
    kcr::test::reset_state();
    auto& ent = kcr::test::g_w.add_brain(50, 2, true);
    kcr::test::World::wr(ent.settings_comp, kcr::test::g_w.brain.leash, 60.0f);  // a spawner's own limit
    CHECK(set_number(kModOwner, 50, KILN_CF_LEASH, 40) == KILN_OK);
    CHECK(leash_of(ent) == 40.0f);
    CHECK(set_number(kVillagerOwner, 50, KILN_CF_LEASH, 12.5) == KILN_OK);
    CHECK(leash_of(ent) == 12.5f);  // the last one to set it wins
    KilnCreatureValue v{};
    CHECK(kcr::layer_get(50, KILN_CF_LEASH, 0, &v) == KILN_OK && v.number == 12.5);
    CHECK(kcr::layer_reset(kVillagerOwner, 50, KILN_CF_LEASH, 0, nullptr) == KILN_OK);
    CHECK(leash_of(ent) == 40.0f);
    CHECK(!kcr::marks_pending());  // never marked: a layer's value must not reach the save
    CHECK(kcr::release_owner_now(kModOwner) == 1);
    CHECK(leash_of(ent) == 60.0f);  // the spawner's own again
    CHECK(set_number(kModOwner, 50, KILN_CF_LEASH, 0) == KILN_OK && leash_of(ent) == 0.0f);  // 0: no limit
    for (double bad : {-1.0, std::numeric_limits<double>::quiet_NaN(), std::numeric_limits<double>::infinity(), 1e300}) {
        CHECK(set_number(kModOwner, 50, KILN_CF_LEASH, bad) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(leash_of(ent) == 0.0f || leash_of(ent) == 60.0f);
    }
}

void test_leash_refusals_change_nothing_else() {
    kcr::test::reset_state();
    auto& bare = kcr::test::g_w.add_brain(51, 2, false);  // a creature no spawner gave an EnemySettings
    KilnCreatureValue v{};
    CHECK(set_number(kModOwner, 51, KILN_CF_LEASH, 40) == KILN_ERR_UNAVAILABLE);
    CHECK(kcr::layer_get(51, KILN_CF_LEASH, 0, &v) == KILN_ERR_UNAVAILABLE);
    CHECK(set_number(kModOwner, 99, KILN_CF_LEASH, 40) == KILN_ERR_NOT_FOUND);
    CHECK(set_number(kModOwner, 51, KILN_CF_COUNT, 40) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(set_number(kModOwner, 51, KILN_CF_FEATURES_ON, kCombat) == KILN_OK && mask_of(bare) == kCombat);

    // a build without the field: the leash is refused, the rest of the body still works
    kcr::test::BrainOffsets old;
    old.has_leash = false;
    kcr::test::reset_state({}, old);
    auto& ent = kcr::test::g_w.add_brain(52, 2, true);
    const auto before = ent.settings_comp;
    CHECK(set_number(kModOwner, 52, KILN_CF_LEASH, 40) == KILN_ERR_UNAVAILABLE);
    CHECK(ent.settings_comp == before);
    CHECK(set_number(kModOwner, 52, KILN_CF_FEATURES_ON, kCombat) == KILN_OK && mask_of(ent) == kCombat);

    // other offsets than the usual ones
    kcr::test::BrainOffsets moved;
    moved.leash = 24;
    moved.state = 0;
    moved.home = 20;
    kcr::test::reset_state({}, moved);
    auto& far = kcr::test::g_w.add_brain(53, 2, true);
    CHECK(set_number(kModOwner, 53, KILN_CF_LEASH, 33) == KILN_OK && leash_of(far) == 33.0f);
}

// The trap of giving a body an EnemySettings: enemy01's first step copies its (zero) masks over the features an order set.
void test_combat_stays_on_after_the_first_step() {
    for (const uint8_t state : {uint8_t{0}, uint8_t{1}}) {
        kcr::test::reset_state();
        auto& ent = kcr::test::g_w.add_brain(60, state, true);
        CHECK(set_number(kVillagerOwner, 60, KILN_CF_FEATURES_ON, kCombat) == KILN_OK);
        kcr::layers_pre();
        CHECK(mask_of(ent) == kCombat);
        kcr::test::g_w.first_step(60, 1, 2, 3);
        CHECK(mask_of(ent) == 0);  // what the game did
        kcr::layers_pre();
        CHECK(mask_of(ent) == kCombat);
        kcr::test::World::wr<uint8_t>(ent.dyn_comp, kcr::test::g_w.brain.state, 6);
        kcr::layers_pre();
        CHECK(mask_of(ent) == kCombat);
        CHECK(kcr::layer_reset(kVillagerOwner, 60, KILN_CF_FEATURES_ON, 0, nullptr) == KILN_OK);
        CHECK(mask_of(ent) == 0);
    }
}

void test_a_spawners_own_features_stay_its_own() {
    kcr::test::reset_state();
    auto& ent = kcr::test::g_w.add_brain(61, 0, true);
    kcr::test::World::wr(ent.settings_comp, kcr::test::g_w.brain.set_enabled, kPatrol | kRun);
    CHECK(set_number(kModOwner, 61, KILN_CF_FEATURES_ON, kRun | kCombat) == KILN_OK);
    CHECK(set_number(kModOwner, 61, KILN_CF_FEATURES_OFF, kPatrol) == KILN_OK);
    kcr::test::g_w.first_step(61, 0, 0, 0);
    kcr::layers_pre();
    CHECK(mask_of(ent) == (kPatrol | kRun | kCombat));
    CHECK(kcr::test::World::rd<uint32_t>(ent.dyn_comp, kcr::test::g_w.brain.disabled) == kPatrol);
    // the mod lets go: the spawner's two bits are the creature's, Run too (the mod had asked for it before the step)
    CHECK(kcr::release_owner_now(kModOwner) == 2);
    CHECK(mask_of(ent) == (kPatrol | kRun));
    CHECK(kcr::test::World::rd<uint32_t>(ent.dyn_comp, kcr::test::g_w.brain.disabled) == 0);
}

// A layer set between the two: the copy is done, so the bits it adds are Kiln's and go with it.
void test_features_set_between_start_and_spawning_go_again() {
    for (const bool settings : {true, false}) {
        kcr::test::reset_state();
        auto& ent = kcr::test::g_w.add_brain(65, 0, settings);
        if (settings) kcr::test::World::wr(ent.settings_comp, kcr::test::g_w.brain.set_enabled, kPatrol);
        const uint32_t own = settings ? kPatrol : 0;
        kcr::test::g_w.enter_start(65);
        CHECK(set_number(kModOwner, 65, KILN_CF_FEATURES_ON, kPatrol | kCombat) == KILN_OK);
        kcr::layers_pre();
        kcr::test::g_w.enter_spawning(65, 0, 0, 0);
        kcr::layers_pre();
        CHECK(mask_of(ent) == (kPatrol | kCombat));
        CHECK(kcr::release_owner_now(kModOwner) == 1);
        CHECK(mask_of(ent) == own);
    }
}

// A circle order holds fire (circling.cpp has the creature's Combat bit off): Features.Disable(Combat) set meanwhile is
// there when the order ends, and an Enable(Combat) taken back meanwhile is not.
void test_feature_layers_under_hold_fire() {
    kcr::test::reset_state();
    auto& ent = kcr::test::g_w.add_brain(66, 2, false);
    const auto& b = kcr::test::g_w.brain;
    auto disabled_of = [&] { return kcr::test::World::rd<uint32_t>(ent.dyn_comp, b.disabled); };
    kcr::test::World::wr<uint32_t>(ent.dyn_comp, b.enabled, kPatrol);
    CHECK(set_number(kModOwner, 66, KILN_CF_FEATURES_ON, kCombat) == KILN_OK && mask_of(ent) == (kPatrol | kCombat));
    // the order comes: the bit is held off in both masks
    kcr::g_held_entity = 66;
    kcr::g_held_bit = kCombat;
    kcr::g_held_on = kCombat;
    kcr::g_held_off = 0;
    kcr::test::World::wr<uint32_t>(ent.dyn_comp, b.enabled, kPatrol);
    kcr::test::World::wr<uint32_t>(ent.dyn_comp, b.disabled, kCombat);
    CHECK(kcr::layer_reset(kModOwner, 66, KILN_CF_FEATURES_ON, 0, nullptr) == KILN_OK);
    CHECK(mask_of(ent) == kPatrol && kcr::g_held_on == 0);
    CHECK(set_number(kModOwner, 66, KILN_CF_FEATURES_OFF, kCombat | kRun) == KILN_OK);
    CHECK(disabled_of() == (kCombat | kRun) && kcr::g_held_off == kCombat);
    // the order ends: its bits come back
    kcr::g_held_entity = 0;
    kcr::test::World::wr<uint32_t>(ent.dyn_comp, b.enabled, kPatrol | kcr::g_held_on);
    kcr::test::World::wr<uint32_t>(ent.dyn_comp, b.disabled, kRun | kcr::g_held_off);
    CHECK(kcr::layer_reset(kModOwner, 66, KILN_CF_FEATURES_OFF, 0, nullptr) == KILN_OK);
    CHECK(mask_of(ent) == kPatrol && disabled_of() == 0);
}

void test_a_home_set_before_the_first_step_stays() {
    kcr::test::reset_state();
    auto& ent = kcr::test::g_w.add_brain(62, 0, true);
    KilnCreatureValue post{};
    post.vec = KilnVec3{100, 20, 300};
    CHECK(kcr::layer_set(kVillagerOwner, 62, KILN_CF_HOME, 0, &post) == KILN_OK);
    kcr::layers_pre();
    kcr::test::g_w.first_step(62, 7, 8, 9);
    CHECK(home_x(ent) == 7.0f);
    kcr::layers_pre();
    CHECK(home_x(ent) == 100.0f);
    // from here on the game and other code may move it: Kiln wrote it once, it does not hold it
    kcr::test::World::wr(ent.dyn_comp, kcr::test::g_w.brain.home, 55.0f);
    kcr::layers_pre();
    CHECK(home_x(ent) == 55.0f);
    CHECK(kcr::layer_reset(kVillagerOwner, 62, KILN_CF_HOME, 0, nullptr) == KILN_OK);
    CHECK(home_x(ent) == 7.0f);  // where the game put it

    // no layer at the step: nothing is written
    auto& plain = kcr::test::g_w.add_brain(63, 0, true);
    kcr::test::g_w.first_step(63, 7, 8, 9);
    const auto bytes = plain.dyn_comp;
    kcr::layers_pre();
    CHECK(plain.dyn_comp == bytes);

    // a brain already past its first step: the original is the one read when the layer was set
    auto& late = kcr::test::g_w.add_brain(64, 2, true);
    kcr::test::World::wr(late.dyn_comp, kcr::test::g_w.brain.home, 5.0f);
    CHECK(kcr::layer_set(kVillagerOwner, 64, KILN_CF_HOME, 0, &post) == KILN_OK);
    kcr::test::World::wr(late.dyn_comp, kcr::test::g_w.brain.home, 6.0f);
    kcr::layers_pre();
    CHECK(home_x(late) == 6.0f);
    CHECK(kcr::layer_reset(kVillagerOwner, 64, KILN_CF_HOME, 0, nullptr) == KILN_OK && home_x(late) == 5.0f);
}

void test_soft_limits_and_level_max_warning() {
    kcr::test::reset_state();
    auto& ent = kcr::test::g_w.add_entity(70, 5, 35);
    const auto has_log = [](const char* needle) {
        for (const auto& line : kcr::g_logs)
            if (line.find(needle) != std::string::npos) return true;
        return false;
    };

    // W19: level above levelMax stays clamped (the game pulls Level back to Level_Max), warns once naming creatures.levelMax.
    CHECK(set_number(kModOwner, 70, KILN_CF_LEVEL, 50) == KILN_OK);
    CHECK(ent.level() == 35);
    CHECK(has_log("creatures.levelMax"));
    CHECK(set_number(kModOwner, 70, KILN_CF_LEVEL, 0) == KILN_OK);   // below 1 counts as 1, as in 33.x
    CHECK(set_number(kModOwner, 70, KILN_CF_LEVEL, -5) == KILN_OK);
    CHECK(set_number(kModOwner, 70, KILN_CF_LEVEL, std::numeric_limits<double>::quiet_NaN()) == KILN_ERR_INVALID_ARGUMENT);

    // W20: scale outside (0.01, 100) succeeds with warning; <= 0 / NaN refused.
    CHECK(set_number(kModOwner, 70, KILN_CF_SCALE, 0.005) == KILN_OK);
    CHECK(set_number(kModOwner, 70, KILN_CF_SCALE, 200.0) == KILN_OK);
    float sc = 0;
    std::memcpy(&sc, ent.scale_comp, 4);
    CHECK(sc == 200.0f);
    CHECK(set_number(kModOwner, 70, KILN_CF_SCALE, 0.0) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(set_number(kModOwner, 70, KILN_CF_SCALE, -1.0) == KILN_ERR_INVALID_ARGUMENT);

    // W21: resist outside [0, 100] succeeds with warning; NaN / index >= 19 refused.
    KilnCreatureValue rv{};
    rv.number = -1.5;
    CHECK(kcr::layer_set(kModOwner, 70, KILN_CF_RESIST, 0, &rv) == KILN_OK);
    rv.number = 200.0;
    CHECK(kcr::layer_set(kModOwner, 70, KILN_CF_RESIST, 0, &rv) == KILN_OK);
    float res = 0;
    std::memcpy(&res, ent.resist_comp + 8, 4);
    CHECK(res == 200.0f);
    rv.number = std::numeric_limits<double>::quiet_NaN();
    CHECK(kcr::layer_set(kModOwner, 70, KILN_CF_RESIST, 0, &rv) == KILN_ERR_INVALID_ARGUMENT);
    rv.number = 1.0;
    CHECK(kcr::layer_set(kModOwner, 70, KILN_CF_RESIST, 19, &rv) == KILN_ERR_INVALID_ARGUMENT);

    // W22: speed factor > 20 succeeds with warning; negative / NaN / float32 overflow refused.
    CHECK(set_number(kModOwner, 70, KILN_CF_SPEED, 50.0) == KILN_OK);
    float spd = 0;
    std::memcpy(&spd, ent.movement_comp + 8 + 4 * 4, 4);
    CHECK(spd == 250.0f);
    CHECK(set_number(kModOwner, 70, KILN_CF_SPEED, -1.0) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(set_number(kModOwner, 70, KILN_CF_SPEED, 1e38) == KILN_ERR_INVALID_ARGUMENT);

    // W23: damage multiplier > 1000 succeeds with warning; negative / NaN / float32 overflow refused.
    CHECK(set_number(kModOwner, 70, KILN_CF_DAMAGE, 5000.0) == KILN_OK);
    CHECK(ent.damage_mult() == 5000.0f);
    CHECK(set_number(kModOwner, 70, KILN_CF_DAMAGE, -1.0) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(set_number(kModOwner, 70, KILN_CF_DAMAGE, 1e39) == KILN_ERR_INVALID_ARGUMENT);
}

// A copy that was given up is freed after 10 s of play, at 25 steps a second as at 60 (kiln::play_clock).
uint64_t g_fake_ms = 1000;
void test_a_copy_waits_ten_seconds_at_any_step_rate() {
    kiln::play_clock.now = +[]() -> uint64_t { return g_fake_ms; };
    kcr::layers_pre();  // the clock's first look
    for (const uint64_t step_ms : {16u, 40u}) {  // about 60 and 25 steps a second
        kcr::test::free_all_copies();
        kcr::g_free.push_back({static_cast<uint8_t*>(std::malloc(16)), kiln::play_clock.ms() + kcr::kFreeDelayMs, false});
        const uint64_t from = g_fake_ms;
        while (g_fake_ms - from < 9900) g_fake_ms += step_ms, kcr::layers_pre();
        CHECK(kcr::g_free.size() == 1);
        while (g_fake_ms - from < 10100) g_fake_ms += step_ms, kcr::layers_pre();
        CHECK(kcr::g_free.empty());
    }
    kiln::play_clock.now = &kiln::PlayClock::steady_ms;
}

// Ai.Set and Ai.Get with a component that has no template settings: refused, and the reason is in kiln.log once for each
// component. A creature that merely lacks the component is an ordinary answer, and nothing is logged.
void test_a_component_without_template_settings_is_said_once() {
    kcr::test::reset_state();
    kcr::test::g_w.add_entity(60);
    kcr::g_log.clear();
    std::string out = "untouched";
    CHECK(kcr::copy_get(60, "EnemyPhases", "phaseCount", &out, nullptr) == KILN_ERR_UNAVAILABLE);
    CHECK(kcr::g_log.empty());
    for (int i = 0; i < 3; ++i) {
        CHECK(kcr::copy_get(60, "Health", "Health", &out, nullptr) == KILN_ERR_UNAVAILABLE);
        CHECK(kcr::copy_set(kVillagerOwner, 60, "Health", "Health", "5") == KILN_ERR_UNAVAILABLE);
    }
    CHECK(out == "untouched");
    CHECK(kcr::g_log.size() == 1 && kcr::g_log[0].find("Health") != std::string::npos &&
          kcr::g_log[0].find("per creature only") != std::string::npos);
    CHECK(kcr::copy_get(61, "Health", "Health", &out, nullptr) == KILN_ERR_NOT_FOUND);
    CHECK(kcr::g_log.size() == 1);
}

// ---- a top speed (since mod API 0.2.80): beside the speed factor, from the same original speeds ----

constexpr int kSlots[] = {2, 3, 4, 5, 6, 7, 8, 9, 12, 13, 14, 15};
// sneak, walk, run, sprint, combat, custom, patrol, flee, then the swim and dive speeds
constexpr float kOwn[] = {.5f, 2.f, 7.f, 10.f, 5.f, 3.f, 1.5f, 8.f, 1.f, 2.f, 1.5f, 3.f};

float speed_slot(const kcr::test::Entity& e, int slot) {
    float v = 0;
    std::memcpy(&v, e.movement_comp + 8 + 4 * slot, 4);
    return v;
}
void give_speeds(kcr::test::Entity& e) {
    for (int i = 0; i < 16; ++i) {
        const float other = 100.f + static_cast<float>(i);  // a slot that is no speed
        std::memcpy(e.movement_comp + 8 + 4 * i, &other, 4);
    }
    for (size_t i = 0; i < std::size(kSlots); ++i) std::memcpy(e.movement_comp + 8 + 4 * kSlots[i], &kOwn[i], 4);
}
// Every speed against its own: none above the top, the sprint at it, the factor on top, the other slots untouched.
bool speeds_are(const kcr::test::Entity& e, double top, double factor = 1) {
    for (size_t i = 0; i < std::size(kSlots); ++i) {
        double want = kOwn[i];
        if (top >= 0) want = kSlots[i] == 5 ? top : std::min<double>(want, top);
        if (std::abs(speed_slot(e, kSlots[i]) - want * factor) > 1e-4) return false;
    }
    for (const int other : {0, 1, 10, 11})
        if (speed_slot(e, other) != 100.f + static_cast<float>(other)) return false;
    return true;
}
double read_number(KilnEntity e, uint32_t field) {
    KilnCreatureValue v{};
    v.number = -99;
    CHECK(kcr::layer_get(e, field, 0, &v) == KILN_OK);
    return v.number;
}
double speed_info(KilnEntity e) {
    KilnCreatureInfo i{};
    i.speed_factor = 1;
    kcr::layers_info(e, &i);
    return i.speed_factor;
}

void test_a_top_speed_beside_the_speed_factor() {
    constexpr KilnOwner kA = 301, kB = 302;
    for (const bool factor_first : {false, true}) {
        kcr::test::reset_state();
        auto& e = kcr::test::g_w.add_entity(80);
        give_speeds(e);
        CHECK(read_number(80, KILN_CF_TOP_SPEED) < 0);  // none
        if (factor_first) CHECK(set_number(kB, 80, KILN_CF_SPEED, 0.5) == KILN_OK);
        CHECK(set_number(kA, 80, KILN_CF_TOP_SPEED, 4) == KILN_OK);
        if (!factor_first) CHECK(set_number(kB, 80, KILN_CF_SPEED, 0.5) == KILN_OK);
        CHECK(speeds_are(e, 4, 0.5));
        CHECK(read_number(80, KILN_CF_TOP_SPEED) == 4 && read_number(80, KILN_CF_SPEED) == 0.5 && speed_info(80) == 0.5);
        CHECK(set_number(kA, 80, KILN_CF_TOP_SPEED, 14) == KILN_OK);  // faster than its own sprint
        CHECK(speeds_are(e, 14, 0.5));
        CHECK(set_number(kB, 80, KILN_CF_TOP_SPEED, 3) == KILN_OK);  // two mods: the newest counts
        CHECK(speeds_are(e, 3, 0.5) && read_number(80, KILN_CF_TOP_SPEED) == 3);
        CHECK(kcr::layer_reset(kB, 80, KILN_CF_TOP_SPEED, 0, nullptr) == KILN_OK);  // then the one before
        CHECK(speeds_are(e, 14, 0.5) && read_number(80, KILN_CF_TOP_SPEED) == 14);
        CHECK(set_number(kB, 80, KILN_CF_TOP_SPEED, 2) == KILN_OK);
        CHECK(set_number(kA, 80, KILN_CF_TOP_SPEED, 9) == KILN_OK);  // set again: newest again
        CHECK(speeds_are(e, 9, 0.5));
        CHECK(kcr::release_owner_now(kB) == 2);  // a mod's unload: its top speed and its factor
        CHECK(speeds_are(e, 9) && read_number(80, KILN_CF_SPEED) == 1);
        CHECK(kcr::release_owner_now(kA) == 1);
        CHECK(speeds_are(e, -1) && read_number(80, KILN_CF_TOP_SPEED) < 0);
    }
    // the factor goes while the top speed stays
    kcr::test::reset_state();
    auto& e = kcr::test::g_w.add_entity(81);
    give_speeds(e);
    CHECK(set_number(kA, 81, KILN_CF_SPEED, 2) == KILN_OK);
    CHECK(set_number(kA, 81, KILN_CF_TOP_SPEED, 6) == KILN_OK);
    CHECK(kcr::layer_reset(kA, 81, KILN_CF_SPEED, 0, nullptr) == KILN_OK);
    CHECK(speeds_are(e, 6) && read_number(81, KILN_CF_SPEED) == 1);
    CHECK(kcr::layer_reset(kA, 81, 0, 0, nullptr) == KILN_OK);
    CHECK(speeds_are(e, -1));
    // 0 holds it in place
    CHECK(set_number(kA, 81, KILN_CF_TOP_SPEED, 0) == KILN_OK);
    CHECK(speeds_are(e, 0) && read_number(81, KILN_CF_TOP_SPEED) == 0);
    CHECK(kcr::layer_reset(kA, 81, KILN_CF_TOP_SPEED, 0, nullptr) == KILN_OK);
    CHECK(speeds_are(e, -1));
    // what each body with a top speed goes at, for the jump: the top speed times the factor
    std::vector<kcr::TopSpeed> tops;
    kcr::layers_top_speeds(&tops);
    CHECK(tops.empty());
    CHECK(set_number(kA, 81, KILN_CF_TOP_SPEED, 6) == KILN_OK && set_number(kB, 81, KILN_CF_SPEED, 0.5) == KILN_OK);
    kcr::layers_top_speeds(&tops);
    CHECK(tops.size() == 1 && tops[0].entity == 81 && tops[0].cap == 3.f);
}

void test_a_top_speed_that_is_refused_changes_nothing() {
    kcr::test::reset_state();
    auto& e = kcr::test::g_w.add_entity(82);
    give_speeds(e);
    for (const double bad : {-1.0, std::numeric_limits<double>::quiet_NaN(), std::numeric_limits<double>::infinity(), 1e39})
        CHECK(set_number(kModOwner, 82, KILN_CF_TOP_SPEED, bad) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(set_number(0, 82, KILN_CF_TOP_SPEED, 5) == KILN_ERR_INVALID_ARGUMENT);  // a top speed is somebody's
    CHECK(speeds_are(e, -1) && read_number(82, KILN_CF_TOP_SPEED) < 0);
    // beyond what was tried: said once, used
    kcr::g_log.clear();
    CHECK(set_number(kModOwner, 82, KILN_CF_TOP_SPEED, 80) == KILN_OK);
    CHECK(set_number(kModOwner, 82, KILN_CF_TOP_SPEED, 90) == KILN_OK);
    CHECK(speeds_are(e, 90) && kcr::g_log.size() == 1);
    // a factor the two can't be worked out with is refused and the top speed stays
    CHECK(set_number(kModOwner, 82, KILN_CF_SPEED, 1e38) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(speeds_are(e, 90));
    CHECK(set_number(kModOwner, 999, KILN_CF_TOP_SPEED, 5) == KILN_ERR_NOT_FOUND);
}

// The Gate's factor stays above every mod's: a mod's own value is still looked at, warned about and kept beneath it.
void test_a_speed_set_beneath_the_gates_is_checked_too() {
    kcr::test::reset_state();
    auto& e = kcr::test::g_w.add_entity(85);
    give_speeds(e);
    KilnCreatureValue gate{};
    gate.number = 2;
    CHECK(kcr::layer_gate_set(85, KILN_CF_SPEED, 0, &gate) == KILN_OK && speeds_are(e, -1, 2));
    for (const double bad : {-1.0, std::numeric_limits<double>::quiet_NaN(), 1e39})
        CHECK(set_number(kModOwner, 85, KILN_CF_SPEED, bad) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(speeds_are(e, -1, 2));
    kcr::g_log.clear();
    CHECK(set_number(kModOwner, 85, KILN_CF_SPEED, 30) == KILN_OK);
    CHECK(speeds_are(e, -1, 2) && kcr::g_log.size() == 1);
    // a top speed beside a factor somebody else was warned about says nothing about the factor
    CHECK(set_number(kVillagerOwner, 85, KILN_CF_TOP_SPEED, 4) == KILN_OK && kcr::g_log.size() == 1);
    CHECK(speeds_are(e, 4, 2));
    CHECK(kcr::layer_gate_set(85, KILN_CF_SPEED, 0, nullptr) == KILN_OK);
    CHECK(speeds_are(e, 4, 30));
    CHECK(set_number(kVillagerOwner, 85, KILN_CF_TOP_SPEED, 5) == KILN_OK && kcr::g_log.size() == 1);
    // a refused value leaves what the same mod had set
    CHECK(set_number(kModOwner, 85, KILN_CF_SPEED, -1) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(speeds_are(e, 5, 30));
}

void test_a_top_speed_ends_with_the_creature() {
    kcr::test::reset_state();
    kcr::L.actor_state = 8;
    auto& e = kcr::test::g_w.add_entity(83);
    give_speeds(e);
    CHECK(set_number(kModOwner, 83, KILN_CF_TOP_SPEED, 4) == KILN_OK);
    CHECK(set_number(kVillagerOwner, 83, KILN_CF_TOP_SPEED, 6) == KILN_OK);
    CHECK(set_number(kModOwner, 83, KILN_CF_SPEED, 2) == KILN_OK);
    kcr::layers_pre();
    CHECK(speeds_are(e, 6, 2));
    const uint64_t dead = 1ull << 7;
    std::memcpy(e.actor_comp + 8, &dead, 8);
    kcr::layers_pre();  // gone at death, for every mod; the factor is not a top speed and stays
    CHECK(speeds_are(e, -1, 2) && read_number(83, KILN_CF_TOP_SPEED) < 0 && read_number(83, KILN_CF_SPEED) == 2);
    std::vector<kcr::TopSpeed> tops;
    kcr::layers_top_speeds(&tops);
    CHECK(tops.empty());
    // the creature goes: nothing is left of it, nothing is written into what is there now
    auto& other = kcr::test::g_w.add_entity(84);
    give_speeds(other);
    CHECK(set_number(kModOwner, 84, KILN_CF_TOP_SPEED, 4) == KILN_OK);
    other.template_info = 0x2000;  // the id names another creature now
    kcr::layers_pre();
    kcr::layers_top_speeds(&tops);
    CHECK(tops.empty());
    CHECK(speed_slot(other, 5) == 4.f);
    kcr::L.actor_state = -1;
}

// kiln.creature_control's flight limits: the run speed from before Kiln's first speed change, whatever the changes say.
void test_the_run_speed_from_before_a_speed_change() {
    kcr::test::reset_state();
    auto& e = kcr::test::g_w.add_entity(70);
    const float walk = 3, run = 9;
    std::memcpy(e.movement_comp + 8 + 4 * 3, &walk, 4);
    std::memcpy(e.movement_comp + 8 + 4 * 4, &run, 4);
    float own = -1;
    CHECK(!kcr::layers_own_run(70, &own));
    KilnCreatureValue factor{};
    factor.number = 0;  // held
    CHECK(kcr::layer_set(kModOwner, 70, KILN_CF_SPEED, 0, &factor) == KILN_OK);
    CHECK(e.run_speed() == 0 && kcr::layers_own_run(70, &own) && own == 9);
    factor.number = 3;  // another mod, faster, on top
    CHECK(kcr::layer_set(kVillagerOwner, 70, KILN_CF_SPEED, 0, &factor) == KILN_OK);
    CHECK(e.run_speed() == 27 && kcr::layers_own_run(70, &own) && own == 9);
    CHECK(kcr::layer_reset(kModOwner, 70, KILN_CF_SPEED, 0, nullptr) == KILN_OK);
    CHECK(kcr::layer_reset(kVillagerOwner, 70, KILN_CF_SPEED, 0, nullptr) == KILN_OK);
    CHECK(e.run_speed() == 9 && !kcr::layers_own_run(70, &own));
}

}  // namespace

int main() {
    test_a_copy_waits_ten_seconds_at_any_step_rate();
    test_same_level_health_factor_change_and_reset_to_one();
    test_stand_then_fight_same_tick_and_later_tick();
    test_proportional_health_no_heal_to_full_and_never_scaled_init();
    test_direct_enemy_scaling_edits_same_level_write_and_edge_cases();
    test_shifted_reflection_offsets_and_fallback();
    test_noop_changes_keep_a_raised_max_health();
    test_leash_layers();
    test_leash_refusals_change_nothing_else();
    test_combat_stays_on_after_the_first_step();
    test_a_spawners_own_features_stay_its_own();
    test_features_set_between_start_and_spawning_go_again();
    test_feature_layers_under_hold_fire();
    test_a_home_set_before_the_first_step_stays();
    test_soft_limits_and_level_max_warning();
    test_a_component_without_template_settings_is_said_once();
    test_a_top_speed_beside_the_speed_factor();
    test_a_top_speed_that_is_refused_changes_nothing();
    test_a_speed_set_beneath_the_gates_is_checked_too();
    test_a_top_speed_ends_with_the_creature();
    test_the_run_speed_from_before_a_speed_change();
    kcr::test::free_all_copies();
    std::printf("scaling: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
