// SPDX-License-Identifier: MIT
// Execute kiln.rules' tool tuning (tuning.cpp) on a fake Terraforming call and a fake terrain damage function, with the
// real rule snapshots (rules.cpp's store): what the game's function sees, what stays as the game's, and what install()
// turns off and why. Test vectors: tools/impact/data/natives.json and types.json (server 27094742's values).
#define KILN_RULES_HOST_TEST
#include "rules.cpp"
#include "tuning.cpp"
#include "fake_gf.h"
#include "game_functions/rules.g.h"

// rules.cpp's terrain damage link (hk_damage_after, MINE_ANY's re-ask) sits in its Windows-only part: test-rules.sh cuts
// it out into rules_terrain_damage.inc, compiled here with the digging player as rules.cpp keeps it.
namespace {
namespace gf = kiln::gate::functions;
std::atomic<uint64_t> g_digger_arm_epoch{0};
thread_local uint32_t t_digger = 0;
thread_local int t_digger_depth = 0;
thread_local uint64_t t_digger_epoch = 0;
#include "rules_terrain_damage.inc"
}  // namespace

#include <algorithm>
#include <cstdint>
#include <cstdlib>
#include <iterator>
#include <string>
#include <vector>

namespace {
int failures = 0;
void check(bool ok, const char* why) { std::printf("%s %s\n", ok ? "PASS" : "FAIL", why); failures += !ok; }

// ---- a fake kiln.types: the names tool tuning reads ----
struct Field { const char* name; const void* type; uint64_t offset; };
struct Type {
    const char* qname;
    uint8_t kind;
    uint32_t size;
    std::vector<std::pair<const char*, int64_t>> values;
    std::vector<Field> fields;
};
Type sint32{"keen::sint32", KILN_TYPE_S32, 4, {}, {}};
Type kinds{"keen::TerraformingType", KILN_TYPE_ENUM, 1,
           {{"Remove", 0}, {"Add", 1}, {"Flatten", 2}, {"FlattenHorizontal", 3}, {"OvergrowthAdd", 4}, {"OvergrowthRemove", 5},
            {"DecayAdd", 6}, {"DecayRemove", 7}}, {}};
Type hardness{"keen::HardnessCategory", KILN_TYPE_ENUM, 1,
              {{"Soft", 0}, {"SlightlyHard", 1}, {"ModeratelyHard", 2}, {"Hard", 3}, {"VeryHard", 4}, {"Unbreakable", 5}}, {}};
Type setup{"keen::ds::impact::DamageTerraformingSetup", KILN_TYPE_STRUCT, 20, {},
           {{"softDamage", &sint32, 0}, {"slightlyHardDamage", &sint32, 4}, {"moderatelyHardDamage", &sint32, 8},
            {"hardDamage", &sint32, 12}, {"veryHardDamage", &sint32, 16}}};
Type wpos{"keen::WorldPosition", KILN_TYPE_STRUCT, 24, {}, {}};
Type transform{"keen::WorldTransform", KILN_TYPE_STRUCT, 56, {}, {{"position", &wpos, 0}}};
std::vector<Type*> g_types = {&sint32, &kinds, &hardness, &setup, &wpos, &transform};

const KilnType* KILN_CALL t_by_name(KilnStr n) {
    for (Type* t : g_types)
        if (std::string_view(n.ptr, n.len) == t->qname) return reinterpret_cast<const KilnType*>(t);
    return nullptr;
}
KilnResult KILN_CALL t_info(const KilnType* k, KilnTypeInfo* out) {
    const auto* t = reinterpret_cast<const Type*>(k);
    out->kind = t->kind;
    out->type_size = t->size;
    out->field_count = static_cast<uint32_t>(t->kind == KILN_TYPE_STRUCT ? t->fields.size() : t->values.size());
    return KILN_OK;
}
KilnResult KILN_CALL t_enum(const KilnType* k, uint32_t i, KilnStr* name, int64_t* v) {
    const auto* t = reinterpret_cast<const Type*>(k);
    if (i >= t->values.size()) return KILN_ERR_NOT_FOUND;
    *name = KilnStr{t->values[i].first, std::strlen(t->values[i].first)};
    *v = t->values[i].second;
    return KILN_OK;
}
KilnResult KILN_CALL t_field(const KilnType* k, uint32_t i, KilnTypeField* out) {
    const auto* t = reinterpret_cast<const Type*>(k);
    if (i >= t->fields.size()) return KILN_ERR_NOT_FOUND;
    out->name = KilnStr{t->fields[i].name, std::strlen(t->fields[i].name)};
    out->type = static_cast<const KilnType*>(t->fields[i].type);
    out->offset = t->fields[i].offset;
    return KILN_OK;
}
const KilnTypesApi* fake_types() {
    static KilnTypesApi a = [] {
        KilnTypesApi x{};
        x.header.size = sizeof x;
        x.header.version = KILN_TYPES_VERSION;
        x.type_by_name = &t_by_name;
        x.type_info = &t_info;
        x.type_enum = &t_enum;
        x.type_field = &t_field;
        return x;
    }();
    return &a;
}

// ---- a fake KilnApi: sigdb's names and the owner ----
bool feature_radius = true, feature_mine = true;
std::string owner_made;
int64_t arg_base = 0x10, arg_offset = 0xe, arg_stride = 24, arg_range = 5, area_shape = 0x44;

// ---- a fake world: BuildZoneSystem's base list (at iter_ctx + tools/area.access_zones) and kiln.gameplay's zones ----
constexpr int64_t M = int64_t(1) << 32;  // a metre in 32.32 fixed point
struct FakeBase {
    int64_t low[3], high[3];
    uint8_t id[16];
    uint32_t entity;
    uint8_t shape, owner_kind, abandoned, spare;
};
static_assert(sizeof(FakeBase) == 0x48);
std::vector<FakeBase> g_bases;
struct FakeZones {
    uint8_t pad[0x10];
    const FakeBase* data;
    uint64_t count;
} g_zonesys;
alignas(8) uint8_t g_iter[0x100];
void world() {
    g_zonesys.data = g_bases.data();
    g_zonesys.count = g_bases.size();
    const uintptr_t z = reinterpret_cast<uintptr_t>(&g_zonesys);
    std::memcpy(g_iter + 0x88, &z, sizeof z);
}
FakeBase base(double x0, double x1, uint8_t shape = 0) {
    FakeBase b{};
    b.low[0] = int64_t(x0 * double(M)), b.high[0] = int64_t(x1 * double(M));
    b.low[1] = 0, b.high[1] = 20 * M, b.low[2] = 0, b.high[2] = 20 * M;
    b.entity = 99, b.shape = shape;
    return b;
}
bool gameplay_on = true;
uint32_t zone_hit = 0;
KilnEntity zone_player = 0;
KilnVec3 zone_center{};
double zone_radius = 0;
bool KILN_CALL zone_denies_sphere(KilnEntity p, KilnVec3 c, double r, uint32_t action, uint32_t* out) {
    zone_player = p, zone_center = c, zone_radius = r;
    *out = zone_hit;
    return zone_hit != 0 && action == KILN_GAMEPLAY_DENY_TERRAFORM;
}
KilnGameplayApi g_gameplay_table = [] {
    KilnGameplayApi t{};
    t.header.size = sizeof t;
    t.header.version = KILN_GAMEPLAY_VERSION;
    t.zone_denies_sphere = &zone_denies_sphere;
    return t;
}();
kiln_rules_test::GfHost g_gf;
kiln::gate::functions::ScopedFake g_fake_impact;
const void* KILN_CALL service(KilnStr n, uint32_t) {
    const std::string_view s(n.ptr, n.len);
    if (s == KILN_GATE_FUNCTIONS_SERVICE) return g_gf.table();
    return gameplay_on && s == KILN_GAMEPLAY_SERVICE ? &g_gameplay_table : nullptr;
}
void* fake_impact(void* out_raw, void* args_raw, void* ctx_raw);
bool KILN_CALL feature(KilnStr n) {
    const std::string s(n.ptr, n.len);
    return (s == "rules.tool_radius" && feature_radius) || (s == "rules.mine_any" && feature_mine);
}
constexpr uintptr_t kDamageEntry = 0x5100, kDamageCont = 0x5200;  // rules/TerrainDamage and the link below kiln.rules'
KilnResult KILN_CALL symbol(KilnStr n, uintptr_t* out) {
    if (std::string(n.ptr, n.len) == "rules/TerrainDamage") {
        *out = kDamageEntry;
        return KILN_OK;
    }
    if (std::string(n.ptr, n.len) != "gameplay/TerraformImpact") return KILN_ERR_NOT_FOUND;
    *out = reinterpret_cast<uintptr_t>(&fake_impact);
    return KILN_OK;
}
KilnResult KILN_CALL constant(KilnStr n, int64_t* out) {
    const std::string s(n.ptr, n.len);
    if (s == "gameplay/impact.arg_base") *out = arg_base;
    else if (s == "gameplay/impact.arg_offset") *out = arg_offset;
    else if (s == "gameplay/impact.arg_stride") *out = arg_stride;
    else if (s == "rules/terraform.arg_root") *out = 0;
    else if (s == "rules/terraform.arg_type") *out = 2;
    else if (s == "rules/terraform.arg_damage") *out = 3;
    else if (s == "rules/terraform.arg_range") {
        if (arg_range < 0) return KILN_ERR_NOT_FOUND;
        *out = arg_range;
    } else if (s == "rules/terraform.arg_range_flatten") *out = 7;
    else if (s == "rules/terraform.arg_transform") *out = 1;
    else if (s == "tools/area.access_zones") *out = 0x88;
    else if (s == "tools/area.bases") *out = 0x10;
    else if (s == "tools/area.count") *out = 0x18;
    else if (s == "tools/area.shape") *out = area_shape;
    else if (s == "build/zone.stride") *out = 0x48;
    else return KILN_ERR_NOT_FOUND;
    return KILN_OK;
}
KilnOwner KILN_CALL owner_create(KilnStr id) {
    owner_made.assign(id.ptr, id.len);
    return 77;
}
void KILN_CALL log(KilnOwner, int32_t, KilnStr) {}
KilnApi fake_api() {
    KilnApi a{};
    a.size = sizeof a;
    a.feature = &feature;
    a.symbol = &symbol;
    a.constant = &constant;
    a.owner_create = &owner_create;
    a.log = &log;
    a.service = &service;
    return a;
}
void rebuild_gf() {
    g_fake_impact.reset();
    kiln_rules_tuning::g_subs.before.reset();
    kiln_rules_tuning::g_subs.after.reset();
    g_gf.rebuild();
    g_fake_impact = kiln::gate::functions::gameplay::terraformImpact::set_fake(&fake_impact);
}

// ---- a fake Terraforming call: nine arguments bound to their own variables ----
struct Program {
    kab::ImpactVariable vars[9]{};
    std::vector<uint8_t> data = std::vector<uint8_t>(128, 0);
    uint32_t handles[9]{};
    kab::ArgSlice slice{};
    kab::NativeCtx ctx{};
    Program(uint32_t player, uint8_t kind, float range) {
        const struct { uint32_t type; uint16_t size, offset; } a[9] = {
            {kiln_tool_tuning::kEntityType, 4, 0}, {0x9493a8c5u, 56, 64}, {kiln_tool_tuning::kKindType, 1, 4},
            {kiln_tool_tuning::kDamageType, 20, 8}, {0, 0, 0}, {kiln_tool_tuning::kFloatType, 4, 28}, {0, 0, 0},
            {0, 0, 0}, {kiln_tool_tuning::kFloatType, 4, 36}};
        for (uint32_t i = 0; i < 9; ++i) {
            vars[i].type = a[i].type, vars[i].size = a[i].size, vars[i].offset = a[i].offset;
            handles[i] = a[i].type ? (0x10000u | i) : 0;  // a handle's low 16 bits are its variable's index
        }
        std::memcpy(&data[0], &player, 4);
        data[4] = kind;
        const int32_t damage[5] = {100, 80, 60, 40, 0};
        std::memcpy(&data[8], damage, sizeof damage);
        std::memcpy(&data[28], &range, 4);
        const int64_t at[3] = {10 * M, 5 * M, 10 * M};  // the hit's point: (10, 5, 10) m
        std::memcpy(&data[64], at, sizeof at);
        slice = {handles, 9};
        ctx.layout = reinterpret_cast<const uint8_t*>(vars);
        ctx.layout_count = 9;
        ctx.data = data.data();
        ctx.data_size = data.size();
        ctx.program_id = 1234;
        ctx.iter_ctx = reinterpret_cast<uintptr_t>(g_iter);
    }
    uint8_t* call(uint8_t* out) {
        return static_cast<uint8_t*>(
            kiln::gate::functions::gameplay::terraformImpact::invoke_for_test(out, &slice, &ctx).value);
    }
};

// what the game's function saw
struct Seen {
    const void* ctx = nullptr;
    const uint8_t* data = nullptr;
    float range = 0;
    int32_t damage[5]{};
    uint32_t program = 0;
    int calls = 0;
} seen;
std::function<void()> on_impact;
void* fake_impact(void* out_raw, void* args_raw, void* ctx_raw) {
    auto* out = static_cast<uint8_t*>(out_raw);
    const auto* c = static_cast<const kab::NativeCtx*>(ctx_raw);
    const auto* s = static_cast<const kab::ArgSlice*>(args_raw);
    const auto* vars = reinterpret_cast<const kab::ImpactVariable*>(c->layout);
    seen.ctx = ctx_raw, seen.data = c->data, seen.program = c->program_id, ++seen.calls;
    std::memcpy(&seen.range, c->data + vars[s->data[5] & 0xffff].offset, 4);
    std::memcpy(seen.damage, c->data + vars[s->data[3] & 0xffff].offset, 20);
    if (on_impact) {
        auto cb = std::move(on_impact);
        on_impact = nullptr;
        cb();
    }
    out[0] = 0;
    return out;
}

// ---- a fake terrain damage function: {u8 error; u32; float damage} by hardness ----
struct Answer { uint8_t error; float damage; };
Answer answers[6] = {{0, 50}, {0, 40}, {0, 30}, {0, 0}, {0, 0}, {6, 0}};  // this tool deals Hard and VeryHard nothing
std::vector<int> asked;
uint8_t result[16];
uint8_t* ask(void*, uint8_t h) {
    asked.push_back(h);
    std::memset(result, 0, sizeof result);
    result[0] = answers[h].error;
    std::memcpy(result + 8, &answers[h].damage, 4);
    return result;
}
float damage_of(const uint8_t* r) {
    float d;
    std::memcpy(&d, r + 8, 4);
    return d;
}
}  // namespace

int main() {
    namespace tn = kiln_rules_tuning;
    KilnApi api = fake_api();
    g_gf.custom_resolve = [](std::string_view name, uintptr_t* out) {
        return symbol(KilnStr{name.data(), name.size()}, out) == KILN_OK;
    };
    g_gf.custom_feature = [](std::string_view name) {
        return feature(KilnStr{name.data(), name.size()});
    };
    rebuild_gf();
    std::string off;
    world();
    {
        const uint32_t bits = tn::install(&api, fake_types(), true, off);
        check(bits == (KILN_RULES_HOOK_TOOL_RADIUS | KILN_RULES_HOOK_MINE_ANY) && off.empty(), "both are on with every name");
        check(owner_made == "kiln.rules.tuning", "the radius link has its own owner (ordered before kiln.tools)");
        check(tn::g_subs.before && tn::g_subs.after, "the link is on TerraformImpact");
    }
    uint8_t out[16];
    {
        // Verify relative priority ordering in BOTH directions:
        // - before: tuning (priority 200) runs before rules.cpp (priority 100), so priority-100 sees the scaled copy.
        // - after: LIFO runs priority-100 BEFORE priority-200, so the copied NativeCtx/data is still live during
        //   priority-100's after callback and freed only when priority-200's after finishes.
        const void* inner_ctx = nullptr;
        bool inner_after_live = false;
        auto inner_after = kiln::gate::functions::gameplay::terraformImpact::after(
            0,
            [&](kiln::gate::functions::gameplay::terraformImpact::AfterEvent& ev) {
                inner_after_live = tn::t_tune_depth == 1 && tn::t_tune_stack[0].data != nullptr &&
                                   ev.ctx == &tn::t_tune_stack[0].copy;
            },
            100, 0, "test.rules_inner_after");
        auto inner = kiln::gate::functions::gameplay::terraformImpact::before(
            0, [&inner_ctx](kiln::gate::functions::gameplay::terraformImpact::BeforeEvent& ev) { inner_ctx = ev.ctx; },
            100, 0, "test.rules_inner");
        KilnRulesPlayer r_prio = kDefault;
        r_prio.dig_radius = 2;
        store(g_players[7], &r_prio);
        Program p_prio(7, 0, 1.5f);
        p_prio.call(out);
        check(inner_ctx != nullptr && inner_ctx != &p_prio.ctx && inner_ctx == seen.ctx,
              "priority 200 tuning runs outermost before priority 100 rules subscriber");
        check(inner_after_live && tn::t_tune_depth == 0 && tn::t_tune_stack[0].data == nullptr,
              "after runs LIFO (100 before 200) keeping scaled data live for inner after, then freeing on outer after");

        // Higher-priority cancel (250) on a nested call skips tuning's before while still running tuning's after:
        // the cancelled nested call must NOT pop or free the active outer frame's copied data.
        Program p_outer(7, 0, 1.5f);
        Program p_nested(7, 0, 1.5f);
        uint8_t out_nested[16]{};
        bool nested_cancelled = false;
        bool outer_still_live_after_nested = false;
        auto blocker = kiln::gate::functions::gameplay::terraformImpact::before(
            0,
            [&](kiln::gate::functions::gameplay::terraformImpact::BeforeEvent& ev) {
                if (ev.args == &p_nested.slice) {
                    nested_cancelled = true;
                    ev.cancel(ev.resultOut);
                }
            },
            250, 0, "test.high_cancel");
        on_impact = [&] {
            p_nested.call(out_nested);
            outer_still_live_after_nested =
                tn::t_tune_depth == 1 && tn::t_tune_stack[0].data != nullptr &&
                tn::t_tune_stack[0].copy.data == tn::t_tune_stack[0].data.get();
        };
        p_outer.call(out);
        check(nested_cancelled && outer_still_live_after_nested && tn::t_tune_depth == 0 && tn::t_tune_stack[0].data == nullptr,
              "higher-priority cancel on nested terraformImpact does not pop or free outer scaled frame");
        // Top-level higher-priority cancel leaves depth balanced at 0.
        nested_cancelled = false;
        p_nested.call(out_nested);
        check(nested_cancelled && tn::t_tune_depth == 0, "top-level higher-priority cancel leaves tune depth at 0");
        store(g_players[7], nullptr);
        tn::g_scaled.store(0);
    }
    {
        Program p(7, 0, 1.5f);
        p.call(out);
        check(seen.ctx == &p.ctx && seen.range == 1.5f, "without a radius rule the call is the game's own");
        KilnRulesPlayer r = kDefault;
        r.dig_radius = 2;
        store(g_players[7], &r);
        p.call(out);
        check(seen.ctx != &p.ctx && seen.data != p.data.data() && seen.program == 1234, "the chain runs on a copy of the context");
        check(seen.range == 3.0f && seen.damage[0] == 800 && seen.damage[3] == 320 && seen.damage[4] == 0,
              "the dig's radius x2 and its damage x8");
        float kept;
        std::memcpy(&kept, &p.data[28], 4);
        check(kept == 1.5f && p.data[8] == 100, "the program's own data is never written");
        check(tn::scaled() == 1, "the scaled call is counted");
        Program other(8, 0, 1.5f);
        other.call(out);
        check(seen.ctx == &other.ctx && seen.range == 1.5f, "another player's dig is the game's");
        // 0.2.0-dev.32.37: an explosion's call has no root argument (thrown TNT, an unowned blast, Kiln's Terrain.Damage and
        // Explosions.Explode, even one made for player 7): the player's tool rules never scale it
        Program blast(7, 0, 1.5f);
        blast.handles[0] = 0;
        blast.call(out);
        check(seen.ctx == &blast.ctx && seen.range == 1.5f && seen.damage[0] == 100,
              "an explosion's terraforming (root unconnected) is the game's, whoever it acts for");
        Program add(7, 1, 2.0f);
        add.call(out);
        check(seen.ctx == &add.ctx && seen.range == 2.0f, "Add is never scaled");
        Program marker(7, 0xff, 2.0f);
        marker.call(out);
        check(seen.ctx == &marker.ctx, "a Kiln tool family's stroke (its marker kind) is never scaled");
        r = kDefault;
        r.rake_radius = 3, r.decay_radius = 4;
        store(g_players[7], &r);
        Program rake(7, 3, 2.0f), dig(7, 0, 2.0f), decay(7, 7, 1.0f);
        rake.call(out);
        check(seen.range == 6.0f && seen.damage[0] == 100, "FlattenHorizontal follows the rake's factor, damage unchanged");
        dig.call(out);
        check(seen.ctx == &dig.ctx, "a dig with only a rake factor is the game's");
        decay.call(out);
        check(seen.range == 4.0f, "DecayRemove follows the decay factor");
        const uint64_t skipped = tn::skipped();
        Program bad(7, 3, 2.0f);
        bad.vars[5].type = 0x9859f31eu;  // the radius bound to a sint32
        bad.call(out);
        check(seen.ctx == &bad.ctx && tn::skipped() == skipped + 1, "an argument of another type leaves the call and counts it");
        Program wide(7, 3, 2.0f);
        wide.slice.count = 40;
        wide.call(out);
        check(seen.ctx == &wide.ctx && tn::skipped() == skipped + 2, "a call with more arguments than read is left");
        Program unbound(7, 3, 2.0f);
        unbound.ctx.layout_count = 3;  // the radius's variable index is outside the layout
        unbound.call(out);
        check(seen.ctx == &unbound.ctx, "a handle outside the layout reads as unbound");
        store(g_players[7], nullptr);
        Program none(7, 3, 2.0f);
        const int before = seen.calls;
        none.call(out);
        check(seen.calls == before + 1 && seen.ctx == &none.ctx, "with no radius rule left the fast path calls the game");
    }
    {
        // reach (review of K10, work-49's decision): a scaled hit never reaches where the hit's own point could not
        KilnRulesPlayer r = kDefault;
        r.dig_radius = 2;
        store(g_players[7], &r);
        Program p(7, 0, 1.5f);  // at (10, 5, 10): the game's 1.5 m, the larger 3 m
        auto scaled_now = [&](const char* why) {
            const uint64_t was = tn::scaled();
            p.call(out);
            check(seen.ctx != &p.ctx && seen.range == 3.0f && tn::scaled() == was + 1, why);
        };
        auto held = [&](const char* why) {
            const uint64_t was = tn::skipped(), was_scaled = tn::scaled();
            p.call(out);
            check(seen.ctx == &p.ctx && seen.range == 1.5f && tn::skipped() == was + 1 && tn::scaled() == was_scaled, why);
        };
        scaled_now("no base or zone near: the larger dig");
        g_bases = {base(13.5, 30)};
        world();
        scaled_now("a base 3.5 m away is out of the larger dig's reach");
        g_bases = {base(12.5, 30)};
        world();
        held("a base the larger dig would reach from outside it: the game's own call, counted");
        g_bases = {base(0, 11)};
        world();
        scaled_now("a hit inside a base: the game's check at the point decides, the larger dig may cross out of it");
        g_bases = {base(0, 11), base(12, 30)};
        world();
        held("a hit in one base that would reach into another: the game's own call");
        g_bases = {base(100, 110, 1)};
        world();
        held("a base shape this check cannot test: the game's own call (fail closed)");
        g_bases.clear();
        world();
        p.ctx.iter_ctx = 0;
        held("no program context to read the bases from: the game's own call");
        p.ctx.iter_ctx = reinterpret_cast<uintptr_t>(g_iter);
        std::memset(g_iter + 0x88, 0, 8);
        held("no build zone system: the game's own call");
        world();
        p.handles[1] = 0;
        held("no hit point (transform unbound): the game's own call");
        p.handles[1] = 0x10001u;
        zone_hit = 9;
        held("a Kiln zone that denies the player terraforming within the larger dig: the game's own call");
        check(zone_player == 7 && zone_center.x == 10.0 && zone_center.y == 5.0 && zone_center.z == 10.0 && zone_radius == 3.0,
              "kiln.gameplay is asked for the player, the hit's point and the larger radius");
        zone_hit = 0;
        scaled_now("no zone within the larger dig: scaled");
        store(g_players[7], nullptr);
    }
    {
        answers[5] = {6, 0};
        asked.clear();
        uint8_t* r = tn::mine_any(ask(nullptr, 5), 5, &ask, nullptr);
        check(r && r[0] == 0 && damage_of(r) == 30.0f, "Unbreakable answers with the hardest category the tool damages");
        check(asked == std::vector<int>({5, 4, 3, 2}), "asked hardest first, stopping at the first damage");
        check(tn::mines() == 1, "the made-breakable material is counted");
        asked.clear();
        r = tn::mine_any(ask(nullptr, 1), 1, &ask, nullptr);
        check(asked == std::vector<int>({1}) && damage_of(r) == 40.0f, "a material the tool damages is the game's answer");
        for (Answer& a : answers) a = {0, 0};
        answers[5] = {6, 0};
        asked.clear();
        r = tn::mine_any(ask(nullptr, 5), 5, &ask, nullptr);
        check(r[0] == 6 && asked.back() == 5 && tn::mines() == 1, "nothing softer damaged: the game's own answer again");
        asked.clear();
        r = tn::mine_any(ask(nullptr, 0), 0, &ask, nullptr);
        check(asked.size() == 1, "nothing is softer than Soft: no second ask");
    }
    {
        // rules.cpp's MINE_ANY (hk_damage_after) asks the softer categories of the rest of the chain below kiln.rules
        // (the entry continuation), as the RawHook's call did: never of the hooked entry again, which would run every
        // link and subscriber above kiln.rules' once more per category asked.
        namespace gf = kiln::gate::functions;
        uint32_t damage_idx = UINT32_MAX;
        for (uint32_t i = 0;; ++i) {
            KilnGameFuncInfo info{};
            info.size = sizeof info;
            if (g_gf.core->at(i, &info) != KILN_OK) break;
            if (info.stable_id == gf::rules::terrainDamage::kStableId) damage_idx = i;
        }
        const Answer saved[6] = {answers[0], answers[1], answers[2], answers[3], answers[4], answers[5]};
        const Answer tool[6] = {{0, 50}, {0, 40}, {0, 30}, {0, 0}, {0, 0}, {6, 0}};
        std::copy(std::begin(tool), std::end(tool), std::begin(answers));
        int entry_calls = 0, cont_calls = 0, outer_after = 0, inner_after = 0;
        auto game = [](KilnCallFrame* f) {
            f->rax = reinterpret_cast<uint64_t>(ask(nullptr, static_cast<uint8_t>(f->gpr[3])));
            return KILN_OK;
        };
        g_gf.custom_entry_continuation = [](KilnHandle) -> uintptr_t { return kDamageCont; };
        g_gf.custom_call_original_frame = game;
        g_gf.custom_call_with_frame = [&](uintptr_t target, KilnCallFrame* f, uint32_t) -> bool {
            if (target == kDamageEntry) {  // the hooked entry: the whole chain, as the game's own call
                ++entry_calls;
                return g_gf.core->dispatch_entry(damage_idx, f, 0) == KILN_OK;
            }
            if (target != kDamageCont) return false;
            ++cont_calls;
            game(f);
            return true;
        };
        auto damage_after = gf::rules::terrainDamage::after(0, &hk_damage_after, 0, 0, "rules/TerrainDamage");
        auto outer = gf::rules::terrainDamage::after(
            0, [&](const gf::rules::terrainDamage::AfterEvent&) { ++outer_after; }, 10, 0, "outer/TerrainDamage");
        auto inner = gf::rules::terrainDamage::after(
            0, [&](const gf::rules::terrainDamage::AfterEvent&) { ++inner_after; }, -10, 0, "inner/TerrainDamage");
        KilnRulesPlayer r = kDefault;
        r.flags = KILN_RULES_MINE_ANY;
        store(g_players[7], &r);
        t_digger = 7;
        uint8_t game_out[16]{};
        uint64_t stack[1] = {0};
        KilnCallFrame f{};
        f.gpr[0] = reinterpret_cast<uint64_t>(game_out);
        f.gpr[3] = 5;  // Unbreakable
        f.stack = stack;
        asked.clear();
        check(damage_idx != UINT32_MAX && damage_after && outer && inner &&
                  g_gf.core->dispatch_entry(damage_idx, &f, 0) == KILN_OK,
              "the game's terrain damage call runs kiln.rules' MINE_ANY link");
        check(asked == std::vector<int>({5, 4, 3, 2}) && damage_of(reinterpret_cast<const uint8_t*>(f.rax)) == 30.0f,
              "MINE_ANY's answer is the hardest softer category the tool damages");
        check(entry_calls == 0 && cont_calls == 3 && outer_after == 1 && inner_after == 4,
              "MINE_ANY re-asks the chain below kiln.rules only: the hooked entry and the links above it run once");
        // Epoch mismatch in hk_damage_after resets stale t_digger/t_digger_depth and skips MINE_ANY/dig_damage.
        t_digger = 7;
        t_digger_depth = 1;
        t_digger_epoch = 1;
        g_digger_arm_epoch.store(2, std::memory_order_release);
        f.rax = 0;
        f.gpr[3] = 5;
        asked.clear();
        check(g_gf.core->dispatch_entry(damage_idx, &f, 0) == KILN_OK && asked == std::vector<int>({5}) &&
                  t_digger == 0 && t_digger_depth == 0 && t_digger_epoch == 0,
              "epoch mismatch in hk_damage_after discards stale t_digger without applying MINE_ANY");
        // Extreme dig_damage up to FLT_MAX must stay finite (never overflow float32 to +Inf in d *= m).
        g_digger_arm_epoch.store(0, std::memory_order_release);
        KilnRulesPlayer rmax = kDefault;
        rmax.dig_damage = std::numeric_limits<float>::max();
        store(g_players[7], &rmax);
        t_digger = 7;
        t_digger_epoch = 0;
        f.rax = 0;
        f.gpr[3] = 2;  // game returns damage = 30.0f
        check(g_gf.core->dispatch_entry(damage_idx, &f, 0) == KILN_OK &&
                  std::isfinite(damage_of(reinterpret_cast<const uint8_t*>(f.rax))) &&
                  damage_of(reinterpret_cast<const uint8_t*>(f.rax)) > 30.0f,
              "extreme dig_damage (FLT_MAX) scales terrain damage to a finite positive float, never +Inf");
        t_digger = 0;
        store(g_players[7], nullptr);
        inner.reset();
        outer.reset();
        damage_after.reset();
        g_gf.custom_entry_continuation = nullptr;
        g_gf.custom_call_original_frame = nullptr;
        g_gf.custom_call_with_frame = nullptr;
        std::copy(std::begin(saved), std::end(saved), std::begin(answers));
    }
    {
        // install's refusals: each switch holds only what reads it
        auto again = [&](const KilnTypesApi* t, bool dig) {
            off.clear();
            rebuild_gf();
            return tn::install(&api, t, dig, off);
        };
        check(again(nullptr, true) == 0 && off.find("mine any (kiln.types)") != std::string::npos &&
                  off.find("tool radius (kiln.types)") != std::string::npos,
              "without kiln.types neither is on, and both say why");
        check(again(fake_types(), false) == KILN_RULES_HOOK_TOOL_RADIUS && off == "mine any (needs rules.dig)",
              "mine any needs rules.dig's terrain damage hook; the radius does not");
        feature_mine = false;
        check(again(fake_types(), true) == KILN_RULES_HOOK_TOOL_RADIUS && off == "mine any (rules.mine_any)",
              "rules.mine_any off holds mine any alone");
        feature_mine = true, feature_radius = false;
        check(again(fake_types(), true) == KILN_RULES_HOOK_MINE_ANY && off == "tool radius (rules.tool_radius)",
              "rules.tool_radius off holds the radius alone");
        feature_radius = true, arg_range = -1;
        check(again(fake_types(), true) == KILN_RULES_HOOK_MINE_ANY && off == "tool radius (sigdb)",
              "a missing argument place holds the radius");
        arg_range = 5, arg_base = 0x18;
        check(again(fake_types(), true) == KILN_RULES_HOOK_MINE_ANY &&
                  off == "tool radius (this build's impact context differs from Kiln's)",
              "an impact context other than Kiln's mirror holds the radius");
        arg_base = 0x10;
        kinds.qname = "keen::OtherType";
        check(again(fake_types(), true) == KILN_RULES_HOOK_MINE_ANY && off == "tool radius (keen::TerraformingType)",
              "a build without keen::TerraformingType holds the radius");
        kinds.qname = "keen::TerraformingType";
        setup.fields[4].name = "superHardDamage";
        check(again(fake_types(), true) == KILN_RULES_HOOK_MINE_ANY &&
                  off == "tool radius (keen::ds::impact::DamageTerraformingSetup.veryHardDamage)",
              "a damage setup without its fields holds the radius");
        setup.fields[4].name = "veryHardDamage";
        hardness.values[5].first = "Indestructible";
        check(again(fake_types(), true) == KILN_RULES_HOOK_TOOL_RADIUS && off == "mine any (keen::HardnessCategory)",
              "a build without HardnessCategory.Unbreakable holds mine any");
        uint8_t* r = tn::mine_any(ask(nullptr, 5), 5, &ask, nullptr);
        check(r[0] == 6, "mine any off: the game's answer stands");
        hardness.values[5].first = "Unbreakable";
        g_gameplay_table.header.size = offsetof(KilnGameplayApi, zone_denies_sphere);
        check(again(fake_types(), true) == KILN_RULES_HOOK_MINE_ANY && off == "tool radius (kiln.gameplay zone query)",
              "a kiln.gameplay without the sphere zone query holds the radius (zones could not be checked)");
        g_gameplay_table.header.size = sizeof g_gameplay_table;
        gameplay_on = false;
        check(again(fake_types(), true) == (KILN_RULES_HOOK_TOOL_RADIUS | KILN_RULES_HOOK_MINE_ANY) && off.empty(),
              "without kiln.gameplay there are no Kiln zones: the radius stays on");
        gameplay_on = true;
        area_shape = 0x40;
        check(again(fake_types(), true) == KILN_RULES_HOOK_MINE_ANY && off == "tool radius (build zone layout)",
              "a base list layout other than Kiln's holds the radius");
        area_shape = 0x44;
        transform.fields[0].name = "translation";
        check(again(fake_types(), true) == KILN_RULES_HOOK_MINE_ANY && off == "tool radius (keen::WorldTransform.position)",
              "a build without WorldTransform.position holds the radius (no hit point)");
        transform.fields[0].name = "position";
        g_gf.fail_all = true;
        check(again(fake_types(), true) == KILN_RULES_HOOK_MINE_ANY && off == "tool radius (hook failed)",
              "a link that does not go in holds the radius");
        g_gf.fail_all = false;
    }
    std::printf("tuning hook: %d failure(s)\n", failures);
    return failures ? 1 : 0;
}
