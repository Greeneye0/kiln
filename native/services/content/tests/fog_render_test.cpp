// SPDX-License-Identifier: MIT
// kiln.content registry: the fog render back-end (registry/fog_render.cpp) on the host, over a fake fog object laid out as the
// client build 27410447's (sigdb/symbols/client.d/fog-live.json's captures). What it proves: the arithmetic is the registry's
// own (op_result's order, a band's float rounding, refused non-finite results); the update writes only owned places, ORs only
// the owned materials' dirty bits, keeps foreign values, restores only bytes still Kiln's, takes a new baseline when the game
// copies its resource again, evaluates the height pair over the game's fresh sample every update without compounding, drops a
// replaced object without touching it, and that a published snapshot is never freed under a reader (the stress part runs
// under ThreadSanitizer in fog_render_test.sh). No game, no hook: simulated memory only.
#include <windows.h>
#include "../fog_live.cpp"

#include <atomic>
#include <cfloat>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <random>
#include <thread>
#include <vector>
#ifdef __linux__
#include <sys/mman.h>
#include <unistd.h>
#endif

using namespace kc::registry;
using namespace kc::registry::fog;

namespace {

int failures = 0;
#define CHECK(c)                                                                  \
    do {                                                                          \
        if (!(c)) {                                                               \
            std::fprintf(stderr, "%s:%d: CHECK failed: %s\n", __FILE__, __LINE__, #c); \
            ++failures;                                                           \
        }                                                                         \
    } while (0)

// The layout the client 27410447 fog update uses (fog-live.json's captures on that build): test data, not Kiln logic.
Layout client_layout() {
    Layout l;
    l.material = 0x78, l.material_stride = 0x10, l.extinction = 0, l.density = 8, l.noise_blend = 12;
    l.rain = 0xcc, l.snow = 0xd0, l.blizzard = 0xd4, l.barrier_dangerous = 0x128, l.barrier_deadly = 0x140;
    l.height_extinction = 0xd8, l.height_density = 0xe0, l.height_extinction_source = 0x478, l.height_density_source = 0x47c;
    l.camera_fade_slope = 0x110, l.camera_fade_offset = 0x114, l.camera_fade_power = 0x118;
    l.detail_noise_x = 0x58, l.detail_noise_y = 0x5c, l.detail_noise_z = 0x60, l.detail_noise_morph = 0x64;
    l.cloud_noise_inv_tiling = 0x104, l.cloud_noise_wind_scale = 0x108;
    l.barrier_noise_scale = 0x120, l.barrier_noise_morph = 0x124;
    l.dirty = 0xc8, l.generation = 0x50;
    l.materials = l.has_noise_blend = l.height = l.fade = l.noise = true;
    return l;
}

// The game's side of the fake object: what the real update does before the site.
struct FakeFog {
    std::vector<uint8_t> mem = std::vector<uint8_t>(0x500, 0);
    Layout l = client_layout();
    float resource[kResourceFields] = {0.3f, 0.1f, 1.0f, 0.35f, 0.4f, 0.5f, 1.0f, 0.5f, 0.1f, 0.015f, 0.00095f, 0.0018f, 0.0018f, 0.35f, 0.5f};
    float noise_blend[kMaterials] = {0.5f, 0.0f, 0.0f, 1.0f, 0.0f};
    float fade_slope = 0.002655f, fade_offset = 0.05f, fade_power = 1.5f;
    float detail_x = 0.025f, detail_y = 0.03f, detail_z = 0.025f, detail_morph = 0.1f;
    float cloud_tiling = 250.0f, cloud_wind = 0.25f;
    float barrier_scale = 0.05f, barrier_morph = 0.3f;
    uint32_t gen = 0;
    float src_density = 0.0012f, src_extinction = 0.15f;
    uint8_t* p() { return mem.data(); }
    float get(uint32_t off) const {
        float f;
        std::memcpy(&f, mem.data() + off, 4);
        return f;
    }
    void put(uint32_t off, float f) { std::memcpy(mem.data() + off, &f, 4); }
    uint32_t word(uint32_t off) const {
        uint32_t v;
        std::memcpy(&v, mem.data() + off, 4);
        return v;
    }
    void set_word(uint32_t off, uint32_t v) { std::memcpy(mem.data() + off, &v, 4); }
    // the game's update up to the site: on a new resource generation it copies every resource value (a material whose bytes
    // change gets its dirty bit, as 1d0918 / bts does); on every update it stores the height pair from its blended source
    void game_update(bool recopy) {
        if (recopy) {
            ++gen;
            set_word(l.generation, gen);
            for (size_t f = 0; f < kResourceFields; ++f) {
                const uint32_t off = offset_of(l, f);
                if (get(off) != resource[f] && material_of(f) >= 0) set_word(l.dirty, word(l.dirty) | (1u << material_of(f)));
                put(off, resource[f]);
            }
            for (size_t m = 0; m < kMaterials; ++m) {
                const uint32_t off = offset_of(l, DecorativeNoiseBlend + m);
                if (get(off) != noise_blend[m]) set_word(l.dirty, word(l.dirty) | (1u << m));
                put(off, noise_blend[m]);
            }
            put(l.camera_fade_slope, fade_slope), put(l.camera_fade_offset, fade_offset), put(l.camera_fade_power, fade_power);
            put(l.detail_noise_x, detail_x), put(l.detail_noise_y, detail_y), put(l.detail_noise_z, detail_z), put(l.detail_noise_morph, detail_morph);
            put(l.cloud_noise_inv_tiling, 1.0f / cloud_tiling), put(l.cloud_noise_wind_scale, cloud_wind / cloud_tiling);
            put(l.barrier_noise_scale, barrier_scale), put(l.barrier_noise_morph, barrier_morph);
        }
        put(l.height_density_source, src_density), put(l.height_extinction_source, src_extinction);
        put(l.height_density, src_density), put(l.height_extinction, src_extinction);
    }
    void consume_dirty() { set_word(l.dirty, word(l.dirty) & ~0x1fu); }  // the game's dirty consumer, later in its frame
};

ChainRow mul_row(double m) {
    ChainRow r;
    r.op.mul = m;
    return r;
}
ChainRow set_row(double v) {
    ChainRow r;
    r.op.set = true;
    r.op.value = Value::number(v);
    return r;
}
std::shared_ptr<Snapshot> snap(uint64_t world, std::initializer_list<std::pair<size_t, std::vector<ChainRow>>> owned) {
    SnapshotBuilder b;
    for (const auto& [f, rows] : owned) {
        std::vector<Step> steps;
        std::string why;
        if (!compile(rows, &steps, &why)) std::abort();
        b.own(f, steps);
    }
    return b.build(world);
}

void layout_checks() {
    std::string why;
    Layout l = client_layout();
    CHECK(layout_ok(l, &why));
    CHECK(offset_of(l, DeadlyDensity) == 0x78 + 2 * 0x10 + 8);
    CHECK(offset_of(l, TreesExtinction) == 0x78 + 4 * 0x10);
    Layout bad = l;
    bad.rain = bad.snow;
    CHECK(!layout_ok(bad, &why) && why.find("share one place") != std::string::npos);
    bad = l;
    bad.barrier_deadly = 0x141;
    CHECK(!layout_ok(bad, &why));
    bad = l;
    bad.dirty = offset_of(l, CloudDensity);
    CHECK(!layout_ok(bad, &why));
    bad = l;
    bad.material_stride = 0;
    CHECK(!layout_ok(bad, &why));
    Layout part = l;
    part.height = false;
    part.height_density = part.height_extinction = 0;  // not captured: the height part is simply off
    CHECK(layout_ok(part, &why));
    CHECK(available(part, DecorativeDensity) && !available(part, HeightDensity));
    for (size_t f = 0; f < kFields; ++f) CHECK(field_index(field_name(f)) == static_cast<int>(f));
    CHECK(field_index("height.scale") == -1);
}

// evaluate() is ir.cpp op_result over a float field, step by step, with the band's float rounding at its end.
void arithmetic_parity() {
    Step overflow{};
    overflow.mul = 1e308, overflow.has_max = true, overflow.max = 10;
    float result = 0;
    CHECK(!evaluate(&overflow, &overflow + 1, 10, &result));
    overflow.set = true;
    CHECK(!evaluate(&overflow, &overflow + 1, std::numeric_limits<float>::quiet_NaN(), &result));
    FieldSpec spec;
    spec.name = "decorative.density";
    spec.type = FieldType::Float;
    spec.min = -FLT_MAX, spec.max = FLT_MAX;
    std::mt19937 rng(1219);
    std::uniform_real_distribution<double> num(-4, 4);
    std::uniform_int_distribution<int> coin(0, 5);
    for (int n = 0; n < 4000; ++n) {
        std::vector<ChainRow> rows;
        const int k = 1 + n % 4;
        for (int i = 0; i < k; ++i) {
            ChainRow r;
            switch (coin(rng)) {
            case 0: r = set_row(num(rng)); break;
            case 1: r.op.mul = num(rng); break;
            case 2: r.op.add = num(rng); break;
            case 3: r.op.mul = num(rng), r.op.add = num(rng), r.op.min = -1.0, r.op.max = 1.0; break;
            case 4: r.op.mul = num(rng), r.op.raise_only = true; break;
            default: r.op.add = num(rng), r.op.lower_only = true; break;
            }
            rows.push_back(r);
        }
        const float base = static_cast<float>(num(rng));
        std::vector<Step> steps;
        std::string why;
        CHECK(compile(rows, &steps, &why));
        steps.back().band_end = true;
        float got = 0;
        CHECK(evaluate(steps.data(), steps.data() + steps.size(), base, &got));
        Value want;
        CHECK(kc::registry::evaluate(rows, Value::number(base), spec, &want, &why));
        CHECK(got == static_cast<float>(want.d));
    }
    // two bands: generation 0's rows, then generation 1's over the stored float (the live back-end's two layers)
    std::vector<Step> a, b;
    std::string why;
    CHECK(compile({mul_row(1.0 / 3.0)}, &a, &why) && compile({mul_row(3.0)}, &b, &why));
    SnapshotBuilder sb;
    sb.own(DecorativeDensity, a);
    sb.own(DecorativeDensity, b);
    const auto s = sb.build(7);
    float v = 0;
    CHECK(evaluate(s->steps.data() + s->fields[0].begin, s->steps.data() + s->fields[0].end, 0.3f, &v));
    CHECK(v == static_cast<float>(static_cast<float>(0.3f * (1.0 / 3.0)) * 3.0));
    // refused: not finite, past a float, and rows the render back-end cannot evaluate
    std::vector<Step> big;
    CHECK(compile({mul_row(1e300), mul_row(1e300)}, &big, &why));
    CHECK(!evaluate(big.data(), big.data() + big.size(), 1.0f, &v));
    std::vector<Step> over;
    CHECK(compile({set_row(3.0e38), mul_row(2.0)}, &over, &why));
    CHECK(!evaluate(over.data(), over.data() + over.size(), 1.0f, &v));
    std::vector<Step> edge;
    CHECK(compile({set_row(FLT_MAX)}, &edge, &why) && evaluate(edge.data(), edge.data() + 1, 0.0f, &v) && v == FLT_MAX);
    ChainRow list;
    list.list = ListOp::Append;
    std::vector<Step> none;
    CHECK(!compile({list}, &none, &why));
    ChainRow game;
    game.op.mul = 2.0, game.op.base_game = true;
    CHECK(!compile({game}, &none, &why));
    // an empty program leaves the value as it is
    CHECK(evaluate(nullptr, nullptr, 0.25f, &v) && v == 0.25f);
}

void apply_restore_and_dirty_bits() {
    FakeFog g;
    Channel ch;
    Renderer r(&ch);
    g.game_update(true);
    g.set_word(g.l.dirty, 0x80000080u);  // unrelated bits the game owns
    const std::vector<uint8_t> before = g.mem;
    r.update(g.p(), g.l, 0);  // nothing published: nothing written
    CHECK(g.mem == before);
    CHECK(r.board().read().state[DecorativeDensity] == State::Idle);
    ch.publish(snap(1, {{DecorativeDensity, {mul_row(0.5)}}, {WeatherRain, {set_row(0.002)}}, {BarrierDeadly, {mul_row(2.0)}}}));
    g.game_update(false);
    r.update(g.p(), g.l, 0);
    CHECK(g.get(offset_of(g.l, DecorativeDensity)) == 0.15f);
    CHECK(g.get(offset_of(g.l, WeatherRain)) == 0.002f);
    CHECK(g.get(offset_of(g.l, BarrierDeadly)) == 1.0f);
    CHECK(g.word(g.l.dirty) == (0x80000080u | 1u));  // material 0's bit only, the game's bits kept
    // nothing else of the object changed
    std::vector<uint8_t> masked = g.mem;
    for (uint32_t off : {offset_of(g.l, DecorativeDensity), offset_of(g.l, WeatherRain), offset_of(g.l, BarrierDeadly), g.l.dirty})
        std::memcpy(masked.data() + off, before.data() + off, 4);
    CHECK(masked == before);
    Ack a = r.board().read();
    CHECK(a.seq == 1 && a.world == 1 && a.state[DecorativeDensity] == State::Applied && a.value[DecorativeDensity] == 0.15f &&
          a.game[DecorativeDensity] == 0.3f && a.state[DangerousDensity] == State::Idle);
    // the game consumes its dirty bits; the next update writes nothing again (the value is already there)
    g.consume_dirty();
    const std::vector<uint8_t> steady = g.mem;
    g.game_update(false);
    r.update(g.p(), g.l, 0);
    CHECK(g.mem == steady);
    // reverted: a snapshot that owns nothing puts the baseline back and marks the material again
    ch.publish(snap(1, {}));
    r.update(g.p(), g.l, 0);
    CHECK(g.get(offset_of(g.l, DecorativeDensity)) == 0.3f && g.get(offset_of(g.l, WeatherRain)) == 0.00095f &&
          g.get(offset_of(g.l, BarrierDeadly)) == 0.5f);
    CHECK((g.word(g.l.dirty) & 0x1fu) == 1u);
    a = r.board().read();
    CHECK(a.state[DecorativeDensity] == State::Restored && a.state[WeatherRain] == State::Restored);
    r.update(g.p(), g.l, 0);
    CHECK(r.board().read().state[DecorativeDensity] == State::Idle);
}

void reverted_during_frame() {
    FakeFog g;
    Channel ch;
    Renderer r(&ch);
    g.game_update(true);
    const auto seq = ch.publish(snap(3, {{CloudDensity, {set_row(0.2)}}, {WeatherRain, {set_row(0.375)}},
                                         {TreesExtinction, {set_row(0.2)}}}));
    r.update(g.p(), g.l, 0, seq);
    g.set_word(g.l.dirty, 0x80000000u);
    g.put(offset_of(g.l, TreesExtinction), 0.7f);
    const auto next = ch.publish(snap(3, {{WeatherRain, {set_row(0.125)}}, {HeightDensity, {set_row(0.33)}}}));
    g.game_update(false);
    r.update(g.p(), g.l, 0, seq);  // selected before the revert, still this client
    CHECK(g.get(offset_of(g.l, CloudDensity)) == g.resource[CloudDensity]);
    CHECK(g.word(g.l.dirty) == (0x80000000u | (1u << 3)));
    CHECK(g.get(offset_of(g.l, TreesExtinction)) == 0.7f);
    CHECK(g.get(offset_of(g.l, WeatherRain)) == 0.375f && g.get(g.l.height_density) == g.src_density);
    CHECK(r.board().read().seq != next);
    g.game_update(false);
    r.update(g.p(), g.l, 0, next);
    CHECK(g.get(offset_of(g.l, WeatherRain)) == 0.125f && g.get(g.l.height_density) == 0.33f);
    const auto empty = ch.publish(snap(3, {}));
    g.game_update(false);
    r.update(g.p(), g.l, 0, next);
    CHECK(g.get(offset_of(g.l, WeatherRain)) == g.resource[WeatherRain] && g.get(g.l.height_density) == g.src_density);
    CHECK(r.board().read().seq != empty);
}

void foreign_values_are_kept() {
    FakeFog g;
    Channel ch;
    Renderer r(&ch);
    g.game_update(true);
    ch.publish(snap(3, {{CloudExtinction, {mul_row(2.0)}}, {TreesDensity, {mul_row(2.0)}}}));
    r.update(g.p(), g.l, 0);
    CHECK(g.get(offset_of(g.l, CloudExtinction)) == 1.0f);
    g.put(offset_of(g.l, CloudExtinction), 0.75f);  // another writer, after Kiln
    g.consume_dirty();
    r.update(g.p(), g.l, 0);
    CHECK(g.get(offset_of(g.l, CloudExtinction)) == 0.75f);
    CHECK(r.board().read().state[CloudExtinction] == State::Foreign);
    CHECK((g.word(g.l.dirty) & 0x1fu) == 0u);
    r.update(g.p(), g.l, 0);  // still theirs: still kept
    CHECK(g.get(offset_of(g.l, CloudExtinction)) == 0.75f && r.board().read().state[CloudExtinction] == State::Foreign);
    g.put(offset_of(g.l, CloudExtinction), 0.5f);  // even the old baseline is a foreign write
    for (int i = 0; i < 2; ++i) r.update(g.p(), g.l, 0);
    CHECK(g.get(offset_of(g.l, CloudExtinction)) == 0.5f && r.board().read().state[CloudExtinction] == State::Foreign);
    g.put(offset_of(g.l, CloudExtinction), 0.75f);
    // a revert restores only what is still Kiln's: trees goes back, the cloud keeps the other writer's value
    ch.publish(snap(3, {}));
    r.update(g.p(), g.l, 0);
    CHECK(g.get(offset_of(g.l, CloudExtinction)) == 0.75f);
    CHECK(g.get(offset_of(g.l, TreesDensity)) == 0.1f);
    CHECK(r.board().read().state[TreesDensity] == State::Restored);
}

void resource_copied_again() {
    FakeFog g;
    Channel ch;
    Renderer r(&ch);
    g.game_update(true);
    ch.publish(snap(5, {{DangerousExtinction, {mul_row(2.0)}}}));
    r.update(g.p(), g.l, 0);
    CHECK(g.get(offset_of(g.l, DangerousExtinction)) == 0.7f);
    // the game's resource changes (a reload); its update copies it again over Kiln's value: that is the new baseline
    g.resource[DangerousExtinction] = 0.4f;
    g.consume_dirty();
    g.game_update(true);
    CHECK(g.get(offset_of(g.l, DangerousExtinction)) == 0.4f);
    r.update(g.p(), g.l, 0);
    CHECK(g.get(offset_of(g.l, DangerousExtinction)) == 0.8f);
    Ack a = r.board().read();
    CHECK(a.state[DangerousExtinction] == State::Applied && a.game[DangerousExtinction] == 0.4f);
    CHECK((g.word(g.l.dirty) & 2u) == 2u);
    // restore goes to the new baseline, not the first one
    ch.publish(snap(5, {}));
    r.update(g.p(), g.l, 0);
    CHECK(g.get(offset_of(g.l, DangerousExtinction)) == 0.4f);
    // the generation rolls over its 32 bits: any change is a new copy
    g.gen = 0xffffffffu - 1;
    g.game_update(true);  // -> 0xffffffff
    g.game_update(true);  // -> 0
    ch.publish(snap(5, {{DangerousExtinction, {set_row(0.9)}}}));
    r.update(g.p(), g.l, 0);
    CHECK(g.get(offset_of(g.l, DangerousExtinction)) == 0.9f);
}

void height_takes_the_fresh_sample() {
    FakeFog g;
    Channel ch;
    Renderer r(&ch);
    g.game_update(true);
    ch.publish(snap(9, {{HeightDensity, {mul_row(2.0)}}, {HeightExtinction, {mul_row(0.5)}}}));
    for (int i = 0; i < 6; ++i) {  // the blended source moves; every update evaluates over the game's own new sample
        g.src_density = 0.001f + 0.0001f * static_cast<float>(i);
        g.src_extinction = 0.15f + 0.01f * static_cast<float>(i);
        g.game_update(false);
        r.update(g.p(), g.l, 0);
        CHECK(g.get(g.l.height_density) == static_cast<float>(static_cast<double>(g.src_density) * 2.0));
        CHECK(g.get(g.l.height_extinction) == static_cast<float>(static_cast<double>(g.src_extinction) * 0.5));
        CHECK(g.get(g.l.height_density_source) == g.src_density);  // the source is never written
    }
    Ack a = r.board().read();
    CHECK(a.state[HeightDensity] == State::Applied && a.game[HeightDensity] == g.src_density);
    // an update that did not store the pair first (the value is still Kiln's): nothing evaluated over Kiln's own output
    const float kept = g.get(g.l.height_density);
    r.update(g.p(), g.l, 0);
    CHECK(g.get(g.l.height_density) == kept && r.board().read().state[HeightDensity] == State::Stale);
    // reverted: Kiln stops writing; the game's next store is the value
    ch.publish(snap(9, {}));
    g.game_update(false);
    r.update(g.p(), g.l, 0);
    CHECK(g.get(g.l.height_density) == g.src_density && r.board().read().state[HeightDensity] == State::Idle);
    // not finite over this sample: nothing written, the game's value stands
    ch.publish(snap(9, {{HeightExtinction, {mul_row(1e300), mul_row(1e300)}}}));
    g.game_update(false);
    r.update(g.p(), g.l, 0);
    CHECK(g.get(g.l.height_extinction) == g.src_extinction && r.board().read().state[HeightExtinction] == State::NotFinite);
    // a build whose height part is not proven: never written
    Layout part = g.l;
    part.height = false;
    ch.publish(snap(9, {{HeightExtinction, {set_row(1.0)}}}));
    g.game_update(false);
    r.update(g.p(), part, 0);
    CHECK(g.get(g.l.height_extinction) == g.src_extinction && r.board().read().state[HeightExtinction] == State::Unavailable);
}

void not_finite_restores() {
    FakeFog g;
    Channel ch;
    Renderer r(&ch);
    g.game_update(true);
    ch.publish(snap(2, {{DeadlyDensity, {set_row(0.9)}}}));
    r.update(g.p(), g.l, 0);
    CHECK(g.get(offset_of(g.l, DeadlyDensity)) == 0.9f);
    g.consume_dirty();
    ch.publish(snap(2, {{DeadlyDensity, {mul_row(1e300), mul_row(1e300)}}}));
    r.update(g.p(), g.l, 0);
    CHECK(g.get(offset_of(g.l, DeadlyDensity)) == 0.4f);
    CHECK((g.word(g.l.dirty) & 4u) == 4u);
    CHECK(r.board().read().state[DeadlyDensity] == State::NotFinite);
}

// world -> menu -> world, preview-free: a world-0 snapshot (no world: the title screen, a world being left) owns nothing
void world_menu_world() {
    FakeFog g;
    Channel ch;
    Renderer r(&ch);
    g.game_update(true);
    ch.publish(snap(11, {{TreesExtinction, {set_row(0.05)}}, {HeightDensity, {set_row(0.01)}}}));
    r.update(g.p(), g.l, 0);
    CHECK(g.get(offset_of(g.l, TreesExtinction)) == 0.05f && g.get(g.l.height_density) == 0.01f);
    ch.publish(snap(0, {{TreesExtinction, {set_row(0.05)}}}));  // owned rows of no world are dropped by the builder
    g.game_update(false);
    r.update(g.p(), g.l, 0);
    CHECK(g.get(offset_of(g.l, TreesExtinction)) == 0.015f && g.get(g.l.height_density) == g.src_density);
    ch.publish(snap(12, {{TreesExtinction, {set_row(0.07)}}}));
    g.game_update(false);
    r.update(g.p(), g.l, 0);
    CHECK(g.get(offset_of(g.l, TreesExtinction)) == 0.07f);
}

// a new fog object (graphics restart, renderer re-created): the old one is never touched again, the new one starts clean
void object_replaced() {
    FakeFog a, b;
    Channel ch;
    Renderer r(&ch);
    a.game_update(true);
    ch.publish(snap(4, {{CloudDensity, {set_row(0.2)}}}));
    r.update(a.p(), a.l, 1);
    CHECK(a.get(offset_of(a.l, CloudDensity)) == 0.2f);
    const std::vector<uint8_t> old = a.mem;
    b.game_update(true);
    r.update(b.p(), b.l, 2);
    CHECK(b.get(offset_of(b.l, CloudDensity)) == 0.2f);
    CHECK(a.mem == old);  // nothing restored or written through the old pointer
    ch.publish(snap(4, {}));
    r.update(b.p(), b.l, 2);
    CHECK(b.get(offset_of(b.l, CloudDensity)) == 1.0f && a.mem == old);
    // the same address created again (lifetime moves): its fresh copy is the baseline, Kiln's old value is not restored
    ch.publish(snap(4, {{CloudDensity, {set_row(0.25)}}}));
    r.update(b.p(), b.l, 2);
    b.game_update(true);  // the new object's first copy
    b.resource[CloudDensity] = 0.6f;
    b.put(offset_of(b.l, CloudDensity), 0.6f);
    r.update(b.p(), b.l, 3);
    CHECK(b.get(offset_of(b.l, CloudDensity)) == 0.25f && r.board().read().game[CloudDensity] == 0.6f);
}

// an object seen before the game copied its resource into it (generation 0) gives no baseline: nothing is written until it does
void late_refresh() {
    FakeFog g;
    Channel ch;
    Renderer r(&ch);
    ch.publish(snap(6, {{DecorativeExtinction, {mul_row(2.0)}}}));
    g.game_update(false);  // no resource yet: the cache holds the object's initial zeros
    r.update(g.p(), g.l, 0);
    CHECK(g.get(offset_of(g.l, DecorativeExtinction)) == 0.0f && r.board().read().state[DecorativeExtinction] == State::Waiting);
    g.game_update(true);
    r.update(g.p(), g.l, 0);
    CHECK(g.get(offset_of(g.l, DecorativeExtinction)) == 0.2f && r.board().read().state[DecorativeExtinction] == State::Applied);
}

void channel_lifetime() {
    {
        Channel aliases;
        auto shared = snap(1, {{WeatherSnow, {set_row(1.0)}}});
        aliases.publish(shared);
        const auto* first = aliases.enter();
        shared->steps.front().value = 7;
        aliases.publish(shared);
        CHECK(first->seq == 1 && first->steps.front().value == 1 && aliases.current()->steps.front().value == 7);
        aliases.leave();
    }
    Channel ch;
    CHECK(ch.enter() == nullptr);
    ch.leave();
    ch.publish(snap(1, {{WeatherSnow, {set_row(1.0)}}}));
    CHECK(ch.kept() == 1 && ch.seq() == 1);
    const Snapshot* held = ch.enter();  // a reader inside
    CHECK(held && held->seq == 1);
    ch.publish(snap(1, {}));
    ch.publish(snap(1, {}));
    CHECK(ch.kept() == 3);  // nothing freed under the reader
    CHECK(held->fields[WeatherSnow].owned);
    ch.leave();
    ch.collect();
    CHECK(ch.kept() == 1 && ch.current()->seq == 3);
}

// Publishes race render updates and ack reads (ThreadSanitizer in fog_render_test.sh): no torn snapshot, no use after free,
// every ack consistent with one snapshot.
void stress() {
    FakeFog g;
    g.game_update(true);
    Channel ch;
    Renderer r(&ch);
    std::atomic<bool> stop{false};
    std::thread render([&] {
        while (!stop.load(std::memory_order_relaxed)) {
            r.update(g.p(), g.l, 0);
        }
    });
    std::thread reader([&] {
        while (!stop.load(std::memory_order_relaxed)) {
            const Ack a = r.board().read();
            if (a.state[DecorativeDensity] == State::Applied && a.value[DecorativeDensity] != 0.15f && a.value[DecorativeDensity] != 0.6f) {
                std::fprintf(stderr, "torn ack %g\n", static_cast<double>(a.value[DecorativeDensity]));
                std::abort();
            }
        }
    });
    for (int i = 0; i < 3000; ++i) {
        ch.publish(snap(1, {{DecorativeDensity, {mul_row(i % 2 ? 0.5 : 2.0)}}}));
        if (i % 7 == 0) ch.collect();
    }
    stop = true;
    render.join(), reader.join();
    ch.collect();
    CHECK(ch.kept() == 1);
}

}  // namespace

// ---- derive: fog-live.json's captures on client 27410447 (its qualification's values) and the reflection's offsets ----
Constants client_constants() {
    return {{"fog/live.generation", 0x50}, {"fog/live.dirty", 0xc8}, {"fog/res.materials", 0x30}, {"fog/live.materials", 0x78},
            {"fog/res.materials_last", 0x70}, {"fog/live.materials_last", 0xb8}, {"fog/res.rain", 0x80}, {"fog/res.snow", 0x84},
            {"fog/res.blizzard", 0x88}, {"fog/live.rain", 0xcc}, {"fog/live.snow", 0xd0}, {"fog/live.blizzard", 0xd4},
            {"fog/res.barrier_dangerous", 0xe0}, {"fog/live.barrier_dangerous", 0x128}, {"fog/res.barrier_deadly", 0xf8},
            {"fog/live.barrier_deadly", 0x140}, {"fog/live.store1.from", 0x478}, {"fog/live.store1.to", 0xd8},
            {"fog/live.store2.from", 0x47c}, {"fog/live.store2.to", 0xe0}, {"fog/res.height", 0x8c}, {"fog/live.height", 0xd8},
            {"fog/res.height_density", 0x94}, {"fog/live.height_density", 0xe0},
            {"fog/res.camera_fade_scale", 0xd0}, {"fog/res.camera_fade_end", 0xd4}, {"fog/res.camera_fade_power", 0xd8},
            {"fog/live.camera_fade_slope", 0x110}, {"fog/live.camera_fade_offset", 0x114}, {"fog/live.camera_fade_power", 0x118},
            {"fog/res.detail_noise_xy", 0x10}, {"fog/live.detail_noise_xy", 0x58}, {"fog/res.detail_noise_z", 0x18},
            {"fog/live.detail_noise_z", 0x60}, {"fog/res.detail_noise_morph", 0x1c}, {"fog/live.detail_noise_morph", 0x64},
            {"fog/res.cloud_noise_tiling", 0xc4}, {"fog/live.cloud_noise_inv_tiling", 0x104}, {"fog/res.cloud_noise_wind", 0xc8},
            {"fog/live.cloud_noise_wind_scale", 0x108}, {"fog/res.barrier_noise_scale", 0x110}, {"fog/live.barrier_noise_scale", 0x120},
            {"fog/res.barrier_noise_morph", 0x114}, {"fog/live.barrier_noise_morph", 0x124}};
}
// keen::VolumetricFog3Resource on that build: materials[i] at 0x30 + 0x10 i (extinction +0, densityScale +8, noiseBlend +12),
// weather extinctions at 0x80/84/88, barriers at 0xe0/0xf8, heightFogMaterial at 0x8c (densityScale +8), cameraFadeOut at
// 0xd0/0xd4/0xd8, detailNoise at 0x10..0x1c, cloudNoise at 0xc4/0xc8, barrierNoise at 0x110/0x114.
Places client_places() {
    Places p;
    for (size_t m = 0; m < kMaterials; ++m) {
        p.at[2 * m] = 0x38 + 0x10 * m;
        p.at[2 * m + 1] = 0x30 + 0x10 * m;
        p.at[DecorativeNoiseBlend + m] = 0x3c + 0x10 * m;
    }
    p.at[WeatherRain] = 0x80, p.at[WeatherSnow] = 0x84, p.at[WeatherBlizzard] = 0x88;
    p.at[BarrierDangerous] = 0xe0, p.at[BarrierDeadly] = 0xf8, p.at[HeightDensity] = 0x94, p.at[HeightExtinction] = 0x8c;
    p.at[CameraFadeSlope] = 0xd4, p.at[CameraFadeOffset] = 0xd0, p.at[CameraFadePower] = 0xd8;
    p.at[NoiseDetailScaleX] = 0x10, p.at[NoiseDetailScaleY] = 0x14, p.at[NoiseDetailScaleZ] = 0x18, p.at[NoiseDetailMorphSpeed] = 0x1c;
    p.at[NoiseCloudTiling] = 0xc4, p.at[NoiseCloudWindScale] = 0xc8;
    p.at[NoiseBarrierScale] = 0x110, p.at[NoiseBarrierMorphSpeed] = 0x114;
    for (bool& ok : p.ok) ok = true;
    return p;
}
bool same(const Layout& a, const Layout& b) {
    for (size_t f = 0; f < kFields; ++f)
        if (available(a, f) != available(b, f) || (available(a, f) && offset_of(a, f) != offset_of(b, f))) return false;
    return a.materials == b.materials && a.has_noise_blend == b.has_noise_blend && a.height == b.height &&
           a.fade == b.fade && a.noise == b.noise &&
           (!a.materials || a.dirty == b.dirty) &&
           (!(a.materials || a.fade || a.noise) || a.generation == b.generation) &&
           (!a.height || (a.height_density_source == b.height_density_source && a.height_extinction_source == b.height_extinction_source));
}

void derive_from_captures() {
    std::string wl, wh, wf, wn;
    const Layout l = derive(client_constants(), true, true, client_places(), &wl, &wh, true, true, &wf, &wn);
    CHECK(l.materials && l.has_noise_blend && l.height && l.fade && l.noise && wl.empty() && wh.empty() && wf.empty() && wn.empty());
    CHECK(same(l, client_layout()));
    // a part the build does not qualify stays off; the others are unaffected
    Layout x = derive(client_constants(), false, true, client_places(), &wl, &wh, true, true, &wf, &wn);
    CHECK(!x.materials && x.height && x.fade && x.noise && wl.find("render.fog_live") != std::string::npos && wh.empty() && wf.empty() && wn.empty());
    x = derive(client_constants(), true, false, client_places(), &wl, &wh, true, true, &wf, &wn);
    CHECK(x.materials && !x.height && x.fade && x.noise && wh.find("render.fog_height") != std::string::npos);
    x = derive(client_constants(), true, true, client_places(), &wl, &wh, false, true, &wf, &wn);
    CHECK(x.materials && x.height && !x.fade && x.noise && wf.find("render.fog_fade") != std::string::npos && wn.empty());
    x = derive(client_constants(), true, true, client_places(), &wl, &wh, true, false, &wf, &wn);
    CHECK(x.materials && x.height && x.fade && !x.noise && wn.find("render.fog_noise") != std::string::npos && wf.empty());
    // a missing capture
    Constants c = client_constants();
    c.erase("fog/live.snow");
    x = derive(c, true, true, client_places(), &wl, &wh, true, true, &wf, &wn);
    CHECK(!x.materials && x.height && x.fade && x.noise && wl.find("fog/res.snow") != std::string::npos);
    c = client_constants();
    c.erase("fog/live.camera_fade_slope");
    x = derive(c, true, true, client_places(), &wl, &wh, true, true, &wf, &wn);
    CHECK(x.materials && x.height && !x.fade && x.noise && wf.find("render.fog_fade") != std::string::npos);
    c = client_constants();
    c.erase("fog/live.cloud_noise_inv_tiling");
    x = derive(c, true, true, client_places(), &wl, &wh, true, true, &wf, &wn);
    CHECK(x.materials && x.height && x.fade && !x.noise && wn.find("render.fog_noise") != std::string::npos);
    // the materials' copies are not evenly spaced
    c = client_constants();
    c["fog/live.materials_last"] = 0xc0;
    x = derive(c, true, true, client_places(), &wl, &wh);
    CHECK(!x.materials && !wl.empty());
    // the reflection puts a field where no captured copy moves it (or the build's resource moved under the captures)
    Places p = client_places();
    p.at[WeatherSnow] = 0x90;
    x = derive(client_constants(), true, true, p, &wl, &wh);
    CHECK(!x.materials && wl.find("weather.snow") != std::string::npos);
    p = client_places();
    p.at[CameraFadeOffset] = 0x10;
    x = derive(client_constants(), true, true, p, &wl, &wh, true, true, &wf, &wn);
    CHECK(x.materials && !x.fade && x.noise && !wf.empty());
    p = client_places();
    p.at[NoiseCloudTiling] = 0x10;
    x = derive(client_constants(), true, true, p, &wl, &wh, true, true, &wf, &wn);
    CHECK(x.materials && x.fade && !x.noise && !wn.empty());
    p = client_places();
    p.ok[DeadlyExtinction] = false;
    x = derive(client_constants(), true, true, p, &wl, &wh);
    CHECK(!x.materials && x.height);
    // the materials' fields are not laid out alike: one material's density elsewhere in its copy
    p = client_places();
    p.at[CloudDensity] = 0x30 + 0x10 * 3 + 4;
    x = derive(client_constants(), true, true, p, &wl, &wh);
    CHECK(!x.materials && wl.find("laid out alike") != std::string::npos);
    // the height stores in the other order: the sources follow the places they store to
    c = client_constants();
    c["fog/live.store1.from"] = 0x47c, c["fog/live.store1.to"] = 0xe0, c["fog/live.store2.from"] = 0x478, c["fog/live.store2.to"] = 0xd8;
    x = derive(c, true, true, client_places(), &wl, &wh);
    CHECK(x.height && x.height_extinction_source == 0x478 && x.height_density_source == 0x47c);
    // the tail stores somewhere else: the height pair stays off
    c = client_constants();
    c["fog/live.store2.to"] = 0xe4;
    x = derive(c, true, true, client_places(), &wl, &wh);
    CHECK(x.materials && !x.height && !wh.empty());
    // the reflection's densityScale of the height material is not the copied one
    p = client_places();
    p.at[HeightDensity] = 0x98;
    x = derive(client_constants(), true, true, p, &wl, &wh);
    CHECK(x.materials && !x.height);
    // a dirty mask on a field's place fails the layout's own check: height survives
    c = client_constants();
    c["fog/live.dirty"] = 0xcc;
    x = derive(c, true, true, client_places(), &wl, &wh);
    CHECK(!x.materials && x.height && !wl.empty());
    c = client_constants();
    c["fog/live.store2.from"] = c["fog/live.store1.from"];
    x = derive(c, true, true, client_places(), &wl, &wh);
    CHECK(x.materials && !x.height && !wh.empty());
}

// ---- plan: the composed result of game:fog as the snapshot ----
ChainRow row_from(const char* source, ChainRow r, uint8_t generation = 0) {
    r.kind = WriterKind::Registry, r.source = source, r.generation = generation;
    r.live = r.source.starts_with("live:");
    return r;
}
void plan_from_result() {
    const Layout l = client_layout();
    FieldOutcome boot_only, live_res, live_height, start_height, huge, old_only;
    boot_only.chain = {row_from("pack:a/fog.json", mul_row(2.0))};
    boot_only.chain.front().source = "live:7:2:0:code";  // arbitrary GameStart metadata
    boot_only.result = Value::number(0.6);
    // a GameStart row and a later mod's live row: the snapshot carries the composed value, never the rows again
    live_res.chain = {row_from("pack:a/fog.json", mul_row(2.0)), row_from("live:7:2:0:code", mul_row(3.0))};
    live_res.result = Value::number(0.0057);
    live_height.result = Value::number(1.0);
    start_height.result = Value::number(0.1);
    live_height.chain = {row_from("live:9:1:0:code", mul_row(0.5)), row_from("live:9:1:0:code", set_row(1.0), 1)};
    start_height.chain = {row_from("pack:b/fog.json", set_row(0.2)), row_from("live:9:1:0:code", mul_row(0.5))};
    huge.chain = {row_from("live:3:2:0:code", set_row(1e39))};
    huge.result = Value::number(1e39);
    ChainRow code;
    code.kind = WriterKind::Code, code.source = "live:5:2:0:code";
    old_only.chain = {code};
    old_only.result = Value::number(1.0);
    const std::map<std::string, const FieldOutcome*> fields = {
        {"decorative.density", &boot_only}, {"weather.rain", &live_res}, {"height.density", &live_height},
        {"height.extinction", &start_height}, {"barrier.deadly", &huge}, {"trees.density", &old_only}, {"no.such", &live_res}};
    Plan p = plan(fields, l);
    CHECK(p.owned_any);
    auto s = p.snap.build(4);
    CHECK(!s->fields[DecorativeDensity].owned && p.refused[DecorativeDensity].empty());  // the boot back-end's alone
    CHECK(!s->fields[TreesDensity].owned);  // an older writer is no live point's row
    CHECK(s->fields[WeatherRain].owned && s->fields[WeatherRain].end - s->fields[WeatherRain].begin == 1);
    float out = 0;
    const Step* st = s->steps.data();
    CHECK(evaluate(st + s->fields[WeatherRain].begin, st + s->fields[WeatherRain].end, 123.0f, &out) && out == 0.0057f);
    CHECK(s->fields[HeightDensity].owned);
    CHECK(evaluate(st + s->fields[HeightDensity].begin, st + s->fields[HeightDensity].end, 4.0f, &out) && out == 1.0f);
    CHECK(evaluate(st + s->fields[HeightDensity].begin, st + s->fields[HeightDensity].begin + 1, 4.0f, &out) && out == 2.0f);
    CHECK(!s->fields[HeightExtinction].owned && !p.refused[HeightExtinction].empty());
    CHECK(!s->fields[BarrierDeadly].owned && p.refused[BarrierDeadly].find("finite") != std::string::npos);
    // a layout that does not prove a part: its owned fields are refused, never half-carried
    Layout off = l;
    off.height = false;
    p = plan(fields, off);
    CHECK(p.snap.build(4)->fields[WeatherRain].owned && !p.snap.build(4)->fields[HeightDensity].owned && !p.refused[HeightDensity].empty());
    // no live row anywhere: nothing owned
    p = plan({{"decorative.density", &boot_only}}, l);
    CHECK(!p.owned_any);
    // The renderer owns the new fields at all entry points. A startup edit never goes through the resource writer.
    p = plan({{"cameraFade.slope", &boot_only}, {"noise.detail.scaleX", &live_res}}, l);
    CHECK(p.snap.owned[CameraFadeSlope] && p.snap.programs[CameraFadeSlope].size() == 1);
    CHECK(p.snap.owned[NoiseDetailScaleX] && p.snap.programs[NoiseDetailScaleX].size() == 2);
    // world 0 owns nothing whatever the plan
    p = plan(fields, l);
    s = p.snap.build(0);
    CHECK(!s->fields[WeatherRain].owned && !s->fields[HeightDensity].owned);
}

// Exercise the real decisions, publication and callbacks. Only the service tables,
// reflection and game objects are simulated. No game or detour is installed.
namespace kc {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
const FogLiveHooks* g_fog_live;
void logf(int, const char*, ...) {}
StoreMutex& store_mutex() { static StoreMutex m; return m; }
void StoreMutex::lock() { m_.lock(); }
void StoreMutex::unlock() { m_.unlock(); }
namespace gd {
const TType* resource = nullptr;
const TType* type_named(const std::string&) { return resource; }
const TType* TField::type() const { return reinterpret_cast<const TType*>(type_rec); }
const TType* TType::inner() const { return reinterpret_cast<const TType*>(inner_rec); }
const TType* TType::resolved() const { return this; }
const TField* TType::field(const std::string& n) const {
    for (const auto& f : fields) if (f.name == n) return &f;
    return nullptr;
}
}  // namespace gd
}  // namespace kc

void real_route(bool permanent) {
    using namespace kc;
    static KilnApi api{};
    static KilnHooksApi hooks{};
    static KilnMidFn callbacks[4]{};
    static int attempts[4]{};
    static bool fail;
    fail = permanent;
    api.size = sizeof api;
    api.side = []() -> uint32_t { return KILN_SIDE_CLIENT; };
    api.feature = [](KilnStr) { return true; };
    api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        static const auto constants = client_constants();
        const std::string n(name.ptr, name.len);
        *out = n == "fog/renderer.object" ? 0x164a0 : n == "fog/live.handle" ? 0x4c : constants.at(n);
        return KILN_OK;
    };
    api.symbol = [](KilnStr name, uintptr_t* out) -> KilnResult {
        const std::string n(name.ptr, name.len);
        *out = n == "fog/client.FogRetire" ? 1 : n == "fog/client.FogFrame" ? 2 : n == "fog/client.FogUpdated" ? 3 : 0;
        return KILN_OK;
    };
    api.service = [](KilnStr, uint32_t) -> const void* { return &hooks; };
    hooks.header.size = sizeof hooks, hooks.header.version = 2;
    hooks.mid2_checked = [](KilnOwner, uintptr_t site, const KilnHookOrder*, KilnMidFn fn, void*, KilnHandle*, uint32_t* unchecked) -> KilnResult {
        if (++attempts[site] == 1 && site == 3) {
            *unchecked = 1;
            return fail ? KILN_ERR_UNAVAILABLE : KILN_HOOKS_ERR_UNCHECKED;
        }
        callbacks[site] = fn;
        return KILN_OK;
    };
    g_api = &api;
    registry::map::RegMap rm;
    gd::TType resource, number;
    number.kind = gd::K_F32, number.size = 4;
    resource.kind = gd::K_STRUCT;
    const auto places = client_places();
    for (size_t f = 0; f < kFields; ++f) {
        const auto name = "value" + std::to_string(f);
        rm.registries["fog"].rows[field_name(f)].paths = {name};
        resource.fields.push_back({name, reinterpret_cast<uintptr_t>(&number), places.at[f]});
    }
    const auto& route = *g_fog_live;
    CHECK(route.refusal("height.density", &rm).find("start and stop") != std::string::npos);
    fog_client_subscribed = true;
    CHECK(!route.refusal("height.density", &rm).empty());
    gd::resource = &resource;
    std::atomic<int> ready{0};
    std::vector<std::thread> threads;
    for (size_t i = 0; i < 8; ++i)
        threads.emplace_back([&, i] { if (route.refusal(field_name(i * 2), &rm).empty()) ++ready; });
    for (auto& t : threads) t.join();
    CHECK(ready == 8);
    FieldOutcome density, height;
    density.chain = {row_from("live:5:1", set_row(0.8))};
    density.result = Value::number(0.8);
    height.chain = {row_from("live:5:1", mul_row(2))};
    height.result = Value::number(1);
    FogFields fields = {{"cloud.density", &density}, {"height.density", &height}};
    std::map<std::string, std::string> refused;
    std::lock_guard lock(store_mutex());
    CHECK(route.publish(fields, 0, &refused) == 0 && !attempts[1]);
    route.check(fields, &refused);
    CHECK(refused.size() == 2 && attempts[3] == 1 && callbacks[1] && callbacks[2]);
    KilnRegisters regs{};
    regs.rcx = regs.rdx = 1;  // inert partial installation must not dereference anything
    callbacks[1](&regs, nullptr);
    callbacks[2](&regs, nullptr);
    refused.clear();
    route.check(fields, &refused);
    if (permanent) {
        CHECK(refused.size() == 2 && attempts[3] == 1 && !route.refusal("cloud.density", &rm).empty());
        return;
    }
    CHECK(refused.empty() && attempts[1] == 1 && attempts[2] == 1 && attempts[3] == 2);
    const auto seq = route.publish(fields, 11, &refused);
    CHECK(seq && route.publish(fields, 11, &refused) == seq);
    FakeFog primary, preview;
    primary.game_update(true), preview.game_update(true);
    const auto off = offset_of(primary.l, CloudDensity);
    std::vector<uint8_t> renderer(0x164a0 + sizeof(uintptr_t));
    auto call = [&](int hook) {
        KilnRegisters saved;
        std::memcpy(&saved, &regs, sizeof regs);
        callbacks[hook](&regs, nullptr);
        CHECK(std::memcmp(&saved, &regs, sizeof regs) == 0);
    };
    auto frame = [&] {
        auto* ptr = primary.p();
        std::memcpy(renderer.data() + 0x164a0, &ptr, sizeof ptr);
        regs.rcx = reinterpret_cast<uintptr_t>(renderer.data());
        call(2);
    };
    auto update = [&](FakeFog& obj) {
        obj.game_update(false);
        regs.r14 = reinterpret_cast<uintptr_t>(obj.p());
        call(3);
    };
    auto retire = [&](FakeFog& obj) {
        auto* ptr = obj.p();
        regs.rdx = reinterpret_cast<uintptr_t>(&ptr);
        call(1);
    };
    float value = 0;
    using Sample = FogLiveHooks::Sample;
    frame();
    const auto selected = route.updates();
    std::thread([&] { update(primary); }).join();
    CHECK(route.updates() == selected);  // a call on another thread cannot consume the frame
    update(primary);
    CHECK(route.updates() == selected + 1);
    frame();  // no matching update on this thread
    std::thread(frame).join();
    update(primary);
    CHECK(route.updates() == selected + 1);  // the same address was selected from another thread
    for (unsigned i = 0; i < 5; ++i) {
        const auto after = route.updates();
        frame();
        update(preview);
        CHECK(route.updates() == after && preview.get(off) == preview.resource[CloudDensity]);
        update(primary);
        retire(preview);
        CHECK(primary.get(off) == 0.8f && primary.get(primary.l.height_density) == 2 * primary.src_density);
        CHECK(route.sample("cloud.density", 11, after, &value) == Sample::Applied && value == 0.8f);
        CHECK(route.sample("cloud.density", 12, after, &value) == Sample::Waiting);
        update(primary);  // an extra update outside the main frame never consumes this program
        CHECK(route.updates() == after + 1);
    }
    route.publish({}, 0, &refused);
    frame(); update(preview); update(primary);
    CHECK(primary.get(off) == primary.resource[CloudDensity] && primary.get(primary.l.height_density) == primary.src_density);
    CHECK(route.publish(fields, 12, &refused) > seq);
    const auto previous = route.updates();
    frame(); update(primary);
    const auto prior_lifetime = g_renderer.board().read();
    frame(); std::thread([&] { retire(primary); }).join();
    CHECK(route.sample("cloud.density", 12, previous, &value) == Sample::Waiting);
    const auto after = route.updates();
    update(primary);
    CHECK(route.updates() == after);
    // A new object at the same address with identical handle, generation and bytes matching the old override.
    route.publish({}, 0, &refused);
    frame(); update(primary);
    CHECK(!g_renderer.tracking(prior_lifetime));
    CHECK(primary.get(off) == 0.8f);
    route.publish(fields, 13, &refused);
    primary.put(off, 0.4f);
    primary.set_word(0x4c, 3);
    frame(); update(primary);
    CHECK(primary.get(off) == 0.8f);
    route.publish({}, 0, &refused);
    frame(); update(primary);
    CHECK(primary.get(off) == 0.4f);
    frame();
    route.publish(fields, 14, &refused);
    update(primary);
    CHECK(primary.get(off) == 0.4f);  // the departing world's frame cannot take a new world's values
    frame();
    route.publish({}, 0, &refused);
    route.publish(fields, 14, &refused);
    update(primary);
    CHECK(primary.get(off) == 0.4f);  // same host world, another client session
    frame(); retire(preview); update(primary);
    CHECK(primary.get(off) == 0.8f);
    // Switching the primary renderer invalidates its old sample even before the new object's first update.
    auto* other = preview.p();
    std::memcpy(renderer.data() + 0x164a0, &other, sizeof other);
    call(2);
    CHECK(route.sample("cloud.density", 14, 0, &value) == Sample::Waiting);
    // The next stale frame may restore, but cannot carry old overrides past a client change on the same host.
    frame();
    CHECK(route.sample("cloud.density", 14, 0, &value) == Sample::Waiting);
    route.publish({}, 0, &refused);
    route.publish(fields, 14, &refused);
    update(primary);
    CHECK(primary.get(off) == 0.4f);
    CHECK(route.sample("cloud.density", 14, 0, &value) == Sample::Waiting);
    // The first frame can start after both publications and itself go stale before the update.
    frame(); update(primary);
    CHECK(primary.get(off) == 0.8f);
    route.publish({}, 0, &refused);
    route.publish(fields, 14, &refused);
    frame();
    route.publish({{"height.density", &height}}, 14, &refused);
    update(primary);
    CHECK(primary.get(off) == 0.4f);
    CHECK(route.sample("height.density", 14, 0, &value) == Sample::Waiting);
    // Release all fog edits and let restoration settle; after that, on_fog_frame and on_fog_updated must not read memory.
    route.publish({}, 0, &refused);
    frame(); update(primary);
    frame(); update(primary);
    const uint64_t idle_updates = route.updates();
    regs.rcx = 1;
    regs.r14 = 1;
    call(2);
    call(3);
    CHECK(route.updates() == idle_updates);
}

void camera_fade_and_noise() {
    FakeFog g;
    Channel ch;
    Renderer r(&ch);
    g.game_update(true);
    const uint32_t orig_slope = g.word(g.l.camera_fade_slope);
    const uint32_t orig_offset = g.word(g.l.camera_fade_offset);
    const uint32_t orig_power = g.word(g.l.camera_fade_power);
    const uint32_t orig_inv_t = g.word(g.l.cloud_noise_inv_tiling);
    const uint32_t orig_wpt = g.word(g.l.cloud_noise_wind_scale);

    // Share of game value (0.5x on cameraFade.slope and cameraFade.offset), plus power, noiseBlend (dirty bit), and noise.
    ch.publish(snap(1, {
        {CameraFadeSlope, {mul_row(0.5)}},
        {CameraFadeOffset, {mul_row(0.5)}},
        {CameraFadePower, {mul_row(2.0)}},
        {DangerousNoiseBlend, {set_row(0.75)}},
        {NoiseDetailScaleX, {mul_row(2.0)}},
        {NoiseDetailMorphSpeed, {set_row(0.25)}},
        {NoiseCloudTiling, {mul_row(0.5)}},  // 250 -> 125 (inv = 1/125, wind_scale stays 0.25 -> 0.25/125)
        {NoiseBarrierScale, {mul_row(3.0)}},
        {NoiseBarrierMorphSpeed, {mul_row(0.5)}},
    }));
    g.consume_dirty();
    g.game_update(false);
    r.update(g.p(), g.l, 0);

    CHECK(g.get(g.l.camera_fade_slope) == static_cast<float>(static_cast<double>(g.fade_slope) * 0.5));
    CHECK(g.get(g.l.camera_fade_offset) == static_cast<float>(static_cast<double>(g.fade_offset) * 0.5));
    CHECK(g.get(g.l.camera_fade_power) == 3.0f);
    CHECK(g.get(offset_of(g.l, DangerousNoiseBlend)) == 0.75f);
    CHECK((g.word(g.l.dirty) & 0x1fu) == (1u << 1));  // material 1 dirty bit set for dangerous.noiseBlend
    CHECK(g.get(g.l.detail_noise_x) == 0.05f);
    CHECK(g.get(g.l.detail_noise_y) == g.detail_y);
    CHECK(g.get(g.l.detail_noise_morph) == 0.25f);
    CHECK(std::fabs(g.get(g.l.cloud_noise_inv_tiling) - (1.0f / 125.0f)) < 1e-6f);
    CHECK(std::fabs(g.get(g.l.cloud_noise_wind_scale) - (0.25f / 125.0f)) < 1e-6f);
    CHECK(g.get(g.l.barrier_noise_scale) == static_cast<float>(static_cast<double>(g.barrier_scale) * 3.0));
    CHECK(g.get(g.l.barrier_noise_morph) == static_cast<float>(static_cast<double>(g.barrier_morph) * 0.5));

    // Game's own baseline stays readable on the AckBoard, and repeated frames never compound.
    Ack a = r.board().read();
    CHECK(a.state[CameraFadeSlope] == State::Applied && a.game[CameraFadeSlope] == g.fade_slope);
    CHECK(a.state[CameraFadeOffset] == State::Applied && a.game[CameraFadeOffset] == g.fade_offset);
    CHECK(a.state[NoiseCloudTiling] == State::Applied && std::fabs(a.game[NoiseCloudTiling] - 250.0f) < 1e-4f);
    CHECK(std::fabs(a.value[NoiseCloudTiling] - 125.0f) < 1e-4f && std::fabs(a.value[NoiseCloudWindScale] - 0.25f) < 1e-5f);
    for (int i = 0; i < 4; ++i) {
        g.game_update(false);
        r.update(g.p(), g.l, 0);
    }
    CHECK(g.get(g.l.camera_fade_slope) == static_cast<float>(static_cast<double>(g.fade_slope) * 0.5));
    CHECK(g.get(g.l.camera_fade_offset) == static_cast<float>(static_cast<double>(g.fade_offset) * 0.5));

    // Two owners composing on cameraFade.slope: 0.5x then 0.5x = 0.25x over the game baseline; also keep offset & power
    // owned here so full release below restores all three together.
    ch.publish(snap(1, {
        {CameraFadeSlope, {mul_row(0.5), mul_row(0.5)}},
        {CameraFadeOffset, {mul_row(0.5)}},
        {CameraFadePower, {mul_row(2.0)}},
        {NoiseCloudTiling, {set_row(0.0)}},
    }));
    r.update(g.p(), g.l, 0);
    CHECK(g.get(g.l.camera_fade_slope) == static_cast<float>(static_cast<double>(g.fade_slope) * 0.25));
    // tiling == 0 is non-finite (1/0): restored to exact original cloud words and marked NotFinite.
    CHECK(r.board().read().state[NoiseCloudTiling] == State::NotFinite);
    CHECK(g.word(g.l.cloud_noise_inv_tiling) == orig_inv_t && g.word(g.l.cloud_noise_wind_scale) == orig_wpt);
    // Detail & barrier noise and dangerous.noiseBlend dropped on that publish, so they already restored cleanly.
    CHECK(r.board().read().state[DangerousNoiseBlend] == State::Restored);
    CHECK(r.board().read().state[NoiseDetailScaleX] == State::Restored);
    CHECK(r.board().read().state[NoiseBarrierScale] == State::Restored);

    // Owner ends: exact bit-for-bit restoration of game values and dirty bit for noiseBlend.
    g.consume_dirty();
    ch.publish(snap(1, {}));
    r.update(g.p(), g.l, 0);
    CHECK(g.word(g.l.camera_fade_slope) == orig_slope);
    CHECK(g.word(g.l.camera_fade_offset) == orig_offset);
    CHECK(g.word(g.l.camera_fade_power) == orig_power);
    CHECK(g.get(offset_of(g.l, DangerousNoiseBlend)) == 0.0f);
    CHECK(g.word(g.l.cloud_noise_inv_tiling) == orig_inv_t && g.word(g.l.cloud_noise_wind_scale) == orig_wpt);
    CHECK(g.get(g.l.detail_noise_x) == g.detail_x && g.get(g.l.barrier_noise_scale) == g.barrier_scale);
    CHECK(r.board().read().state[CameraFadeSlope] == State::Restored);
    CHECK(r.board().read().state[CameraFadeOffset] == State::Restored);
    CHECK(r.board().read().state[CameraFadePower] == State::Restored);
}

void zero_cost_when_unused() {
    FakeFog g;
    Channel ch;
    Renderer r(&ch);
    g.game_update(true);
    // 1. Before any mod owns a fog field: after initial idle observation, subsequent frames do zero work
    //    (do not read or write fog memory and do not advance AckBoard updates).
    const auto seq0 = ch.publish(snap(1, {}));
#ifdef __linux__
    const size_t page = static_cast<size_t>(::sysconf(_SC_PAGESIZE));
    uint8_t* guarded = static_cast<uint8_t*>(::mmap(nullptr, page, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0));
    CHECK(guarded != MAP_FAILED);
    std::memcpy(guarded, g.mem.data(), g.mem.size());
    r.update(guarded, g.l, 0, seq0);
    const uint64_t u0 = r.board().updates();
    CHECK(r.is_idle(seq0));
    CHECK(::mprotect(guarded, page, PROT_NONE) == 0);
    for (int i = 0; i < 10; ++i) r.update(guarded, g.l, 0, seq0);  // SIGSEGV if any byte is read or written
    CHECK(r.board().updates() == u0);
    CHECK(::mprotect(guarded, page, PROT_READ | PROT_WRITE) == 0);

    // 2. After an owner sets and then releases a fog field: one restore frame + one idle ack frame,
    //    then zero per-frame reads/writes or AckBoard updates.
    const auto seq1 = ch.publish(snap(1, {{DecorativeDensity, {mul_row(0.5)}}, {CameraFadeSlope, {mul_row(0.5)}}}));
    CHECK(!r.is_idle(seq1));
    r.update(guarded, g.l, 0, seq1);
    float v = 0;
    std::memcpy(&v, guarded + offset_of(g.l, DecorativeDensity), 4);
    CHECK(v == 0.15f);
    const auto seq2 = ch.publish(snap(1, {}));
    r.update(guarded, g.l, 0, seq2);  // restore frame
    std::memcpy(&v, guarded + offset_of(g.l, DecorativeDensity), 4);
    CHECK(v == 0.3f && r.board().read().state[DecorativeDensity] == State::Restored);
    r.update(guarded, g.l, 0, seq2);  // idle ack frame
    CHECK(r.board().read().state[DecorativeDensity] == State::Idle && r.is_idle(seq2));
    const uint64_t u_idle = r.board().updates();
    CHECK(::mprotect(guarded, page, PROT_NONE) == 0);
    for (int i = 0; i < 10; ++i) r.update(guarded, g.l, 0, seq2);  // SIGSEGV if any byte is read or written
    CHECK(r.board().updates() == u_idle);
    ::munmap(guarded, page);
#else
    r.update(g.p(), g.l, 0, seq0);
    const uint64_t u0 = r.board().updates();
    for (int i = 0; i < 10; ++i) r.update(g.p(), g.l, 0, seq0);
    CHECK(r.board().updates() == u0);
    const auto seq1 = ch.publish(snap(1, {{DecorativeDensity, {mul_row(0.5)}}}));
    r.update(g.p(), g.l, 0, seq1);
    CHECK(g.get(offset_of(g.l, DecorativeDensity)) == 0.15f);
    const auto seq2 = ch.publish(snap(1, {}));
    r.update(g.p(), g.l, 0, seq2);
    CHECK(g.get(offset_of(g.l, DecorativeDensity)) == 0.3f && r.board().read().state[DecorativeDensity] == State::Restored);
    r.update(g.p(), g.l, 0, seq2);
    CHECK(r.board().read().state[DecorativeDensity] == State::Idle);
    const uint64_t u_idle = r.board().updates();
    for (int i = 0; i < 10; ++i) r.update(g.p(), g.l, 0, seq2);
    CHECK(r.board().updates() == u_idle);
#endif
}

int main(int argc, char** argv) {
    const bool fail_link = argc > 1 && std::strcmp(argv[1], "--fail-link") == 0;
    real_route(fail_link);
    if (fail_link) return failures ? 1 : 0;
    const bool stress_only = argc > 1 && std::strcmp(argv[1], "--stress") == 0;
    if (!stress_only) {
        zero_cost_when_unused();
        camera_fade_and_noise();
        layout_checks();
        derive_from_captures();
        plan_from_result();
        arithmetic_parity();
        apply_restore_and_dirty_bits();
        reverted_during_frame();
        foreign_values_are_kept();
        resource_copied_again();
        height_takes_the_fresh_sample();
        not_finite_restores();
        world_menu_world();
        object_replaced();
        late_refresh();
        channel_lifetime();
    }
    stress();
    if (failures) {
        std::fprintf(stderr, "fog_render_test: %d check(s) failed\n", failures);
        return 1;
    }
    std::printf("fog_render_test%s: all checks passed\n", stress_only ? " (stress)" : "");
    return 0;
}
