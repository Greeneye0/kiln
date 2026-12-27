// SPDX-License-Identifier: MIT
// Host test for kiln.world.relevance (relevance_range_core.h): runs under ASan/UBSan and ThreadSanitizer.
// Covers: scalar & AVX2 path parity, adaptive send_state.factor, player second streaming point (hot point),
// +-2 m hysteresis, several players at different distances simultaneously, alwaysRelevant preservation,
// farCulling custom expansion & narrowing & 0/unset game rule, large ranges with warning & no cap (up to FLT_MAX
// and extreme int32 coordinates), entity ID reuse, hot reload & mod unload, registry vs block layer precedence,
// hosted world server-only isolation, lazy hook activation, live readback, fail-closed fault isolation, and TSan
// multi-threaded workers racing with server observer refreshes, and the walk over the entity map: how much of it a step
// reads, how soon a new entity is found, gone and reused ids, a map that grows and a second world.
#include <algorithm>
#include <array>
#include <atomic>
#include <cassert>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <limits>
#include <map>
#include <memory>
#include <random>
#include <thread>
#include <vector>

#include "../relevance_range_core.h"

namespace {

using namespace kw_rel;

Layout make_layout() {
    Layout l{};
    l.track_flags = 0x0d;
    l.relmasks_pred_inv = 0x04;
    l.observers_count = 0x204;
    l.observers_entries = 0x04;
    l.observer_slot = 0x14;
    l.observer_pos_z = 0x08;
    l.observer_hot_x = 0x0c;
    l.observer_hot_z = 0x10;
    l.observer_stride = 0x20;
    l.observer_normal_radius = 0x18;

    l.storage_entities = 0x148;
    l.map_bits = 0x08;
    l.map_cap = 0x10;
    l.map_keys = 0x28;
    l.map_values = 0x40;
    l.map_count = 0x54;
    l.reg_template_map = 0x745810;
    l.reg_template_map_cap = 0x745820;
    l.reg_template_map_values = 0x745850;
    l.entity_id = 0x10;
    l.record_template = 0x28;

    l.tinfo_always_relevant = 0xa4;
    l.tinfo_far_culling = 0xa5;
    return l;
}

struct FakeObservers {
    alignas(16) uint8_t bytes[0x220]{};

    void clear() { std::memset(bytes, 0, sizeof bytes); }
    void set_count(uint8_t c, const Layout& l) { bytes[l.observers_count] = c; }
    void set_entry(uint8_t idx, uint8_t slot, int32_t px, int32_t pz, int32_t hx, int32_t hz, float factor,
                   const Layout& l) {
        uint8_t* e = bytes + l.observers_entries + static_cast<size_t>(idx) * static_cast<size_t>(l.observer_stride);
        std::memcpy(e + 0, &px, 4);
        std::memcpy(e + l.observer_pos_z, &pz, 4);
        std::memcpy(e + l.observer_hot_x, &hx, 4);
        std::memcpy(e + l.observer_hot_z, &hz, 4);
        e[l.observer_slot] = slot;
        const float normal_r = 100.0f * factor;
        const float far_r = 200.0f * factor;
        std::memcpy(e + l.observer_normal_radius, &normal_r, 4);
        std::memcpy(e + l.observer_normal_radius + 4, &far_r, 4);
    }
};

struct FakeTrack {
    uint8_t bytes[0x20]{};
    void set(uint32_t eid, uint8_t flags, const Layout& l) {
        std::memset(bytes, 0, sizeof bytes);
        std::memcpy(bytes, &eid, 4);
        bytes[l.track_flags] = flags;
    }
};

struct FakeMasks {
    uint8_t bytes[0x10]{};
    void set(uint16_t cur_inv, uint16_t pred_inv, const Layout& l) {
        std::memset(bytes, 0, sizeof bytes);
        std::memcpy(bytes + 0, &cur_inv, 2);
        std::memcpy(bytes + l.relmasks_pred_inv, &pred_inv, 2);
    }
    uint16_t cur_inv() const {
        uint16_t v = 0;
        std::memcpy(&v, bytes, 2);
        return v;
    }
    uint16_t pred_inv(const Layout& l) const {
        uint16_t v = 0;
        std::memcpy(&v, bytes + l.relmasks_pred_inv, 2);
        return v;
    }
};

// Simulates the game's original RelevanceScalar and RelevanceAvx2 functions (100 m normal, 200 m far, alwaysRelevant).
void vanilla_relevance(const FakeTrack& trk, FakeMasks& masks, const int32_t pos[3], const FakeObservers& obs,
                       const Layout& l) {
    const uint8_t flags = trk.bytes[l.track_flags];
    if (flags & 1u) {
        const uint16_t zero = 0;
        std::memcpy(masks.bytes, &zero, 2);
        return;
    }
    const float base_r = (flags & 4u) ? 200.0f : 100.0f;
    const uint16_t prev = masks.cur_inv();
    apply_custom_range(prev, masks.bytes, 0, pos, obs.bytes, l, base_r);
}

// Simulates both hooked paths (scalar & AVX2) using identical Before+After logic as relevance_range.cpp.
struct SimulatedPipeline {
    explicit SimulatedPipeline(Layout lay) : l(lay) {}
    Layout l;
    RuleTable rules;
    EntitySnapshot snap;
    bool hooked = false;
    bool faulted = false;
    bool hook_install_fails = false;
    std::atomic<uint64_t> scalar_hits{0};
    std::atomic<uint64_t> avx2_hits{0};

    bool ensure_hooked() {
        if (hooked) return !faulted;
        if (faulted) return false;
        if (hook_install_fails) {
            faulted = true;
            return false;
        }
        hooked = true;
        return true;
    }
    KilnResult set_template(KilnOwner owner, const uint8_t guid[16], float range_m, bool* warn = nullptr) {
        if (range_m > 0.0f && (faulted || !ensure_hooked())) return KILN_ERR_UNAVAILABLE;
        bool need_hook = false;
        const KilnResult rc = rules.set_template(owner, guid, range_m, warn, &need_hook);
        if (rc == KILN_OK && !need_hook) {
            snap.clear();
            hooked = false;
        }
        return rc;
    }
    KilnResult set_registry(const uint8_t guid[16], float range_m, KilnOwner owner, bool* warn = nullptr) {
        if (range_m > 0.0f && (faulted || !ensure_hooked())) return KILN_ERR_UNAVAILABLE;
        bool need_hook = false;
        const KilnResult rc = rules.set_registry(guid, range_m, owner, warn, &need_hook);
        if (rc == KILN_OK && !need_hook) {
            snap.clear();
            hooked = false;
        }
        return rc;
    }
    void run_path(bool avx2, const FakeTrack& trk, FakeMasks& masks, const int32_t pos[3], const FakeObservers& obs) {
        uint16_t prev_cur = 0xffffu;
        float range = 0.0f;
        bool matched = false;
        if (hooked && !faulted && !snap.empty()) {
            uint32_t eid = 0;
            std::memcpy(&eid, trk.bytes, 4);
            if (snap.lookup(reinterpret_cast<uintptr_t>(obs.bytes), eid, &range)) {
                prev_cur = masks.cur_inv();  // Before hook reads RelMasks only on snapshot hit
                matched = true;
            }
        }
        vanilla_relevance(trk, masks, pos, obs, l);  // Original engine function
        if (!matched || faulted) return;             // 1 TLS bool check for non-custom entities
        if (apply_custom_range(prev_cur, masks.bytes, trk.bytes[l.track_flags], pos, obs.bytes, l, range)) {
            if (avx2)
                avx2_hits.fetch_add(1, std::memory_order_relaxed);
            else
                scalar_hits.fetch_add(1, std::memory_order_relaxed);
        }
    }
};

Guid make_guid(uint8_t tag) {
    Guid g{};
    for (int i = 0; i < 16; ++i) g[i] = static_cast<uint8_t>(tag * 17 + i + 1);
    return g;
}

// Fake ECS world storage + template registry matching real engine layout:
// - `registry + 0x30` (`world/registry.templates`) holds a component-type HashMap<u32, u16> with non-pointer values
//   so any regression that reads +0x30 instead of `spawn/registry.template_map` (+0x745810) fails immediately.
// - `registry + l.reg_template_map` holds HashMap<Guid[16], TemplateInfo*> with 16-byte keys at `map_keys`.
struct FakeWorld {
    Layout l;
    alignas(16) uint8_t storage[0x300]{};
    std::vector<uint8_t> registry;

    static constexpr uint64_t kCap = 64;
    uint64_t bogus_bits[1]{1ull};
    uint32_t bogus_keys[kCap]{0x12345678u};
    uint16_t bogus_vals[kCap]{1u, 2u, 3u, 4u};  // u16 type indices, NOT pointers!
    uint32_t bogus_count = 1;

    uint64_t tmpl_bits[1]{};
    uint8_t tmpl_keys[kCap * 16]{};
    uintptr_t tmpl_vals[kCap]{};
    uint32_t tmpl_count = 0;

    uint64_t ent_bits[1]{};
    uint32_t ent_keys[kCap]{};
    uintptr_t ent_vals[kCap]{};
    uint32_t ent_count = 0;

    struct FakeTemplateInfo {
        alignas(16) uint8_t bytes[0xb0]{};
    };
    struct FakeEntityRecord {
        alignas(16) uint8_t bytes[0x40]{};
    };

    FakeTemplateInfo tmpls[16]{};
    FakeEntityRecord recs[64]{};
    EntityWalk walk;

    explicit FakeWorld(const Layout& layout)
        : l(layout), registry(static_cast<size_t>(layout.reg_template_map) + 0x100u, 0) {
        const uintptr_t reg_ptr = reinterpret_cast<uintptr_t>(registry.data());
        std::memcpy(storage + 0, &reg_ptr, sizeof reg_ptr);

        auto init_map = [&](uint8_t* map, const void* bits, const void* keys, const void* vals, uint32_t* cnt) {
            const uintptr_t b = reinterpret_cast<uintptr_t>(bits);
            const uintptr_t k = reinterpret_cast<uintptr_t>(keys);
            const uintptr_t v = reinterpret_cast<uintptr_t>(vals);
            std::memcpy(map + l.map_bits, &b, 8);
            std::memcpy(map + l.map_cap, &kCap, 8);
            std::memcpy(map + l.map_keys, &k, 8);
            std::memcpy(map + l.map_values, &v, 8);
            std::memcpy(map + l.map_count, cnt, 4);
        };
        init_map(registry.data() + 0x30, bogus_bits, bogus_keys, bogus_vals, &bogus_count);
        init_map(registry.data() + l.reg_template_map, tmpl_bits, tmpl_keys, tmpl_vals, &tmpl_count);
        init_map(storage + l.storage_entities, ent_bits, ent_keys, ent_vals, &ent_count);
    }

    uintptr_t add_template(size_t idx, const Guid& g, bool always_rel, bool far_cull) {
        auto& t = tmpls[idx];
        std::memset(t.bytes, 0, sizeof t.bytes);
        std::memcpy(t.bytes, g.data(), 16);
        t.bytes[l.tinfo_always_relevant] = always_rel ? 1 : 0;
        t.bytes[l.tinfo_far_culling] = far_cull ? 1 : 0;
        const uintptr_t ptr = reinterpret_cast<uintptr_t>(t.bytes);
        tmpl_bits[0] |= (uint64_t{1} << idx);
        std::memcpy(tmpl_keys + idx * 16u, g.data(), 16);
        tmpl_vals[idx] = ptr;
        ++tmpl_count;
        std::memcpy(registry.data() + l.reg_template_map + l.map_count, &tmpl_count, 4);
        return ptr;
    }

    void add_poison_unmatched_template(size_t idx, const Guid& g, uintptr_t bad_ptr) {
        tmpl_bits[0] |= (uint64_t{1} << idx);
        std::memcpy(tmpl_keys + idx * 16u, g.data(), 16);
        tmpl_vals[idx] = bad_ptr;
        ++tmpl_count;
        std::memcpy(registry.data() + l.reg_template_map + l.map_count, &tmpl_count, 4);
    }

    void put_entity(size_t slot, uint32_t eid, uintptr_t ti) {
        auto& r = recs[slot];
        std::memset(r.bytes, 0, sizeof r.bytes);
        std::memcpy(r.bytes + l.entity_id, &eid, 4);
        std::memcpy(r.bytes + l.record_template, &ti, 8);
        const bool was = ((ent_bits[0] >> slot) & 1u) != 0;
        ent_bits[0] |= (uint64_t{1} << slot);
        ent_keys[slot] = eid;
        ent_vals[slot] = reinterpret_cast<uintptr_t>(r.bytes);
        if (!was) {
            ++ent_count;
            std::memcpy(storage + l.storage_entities + l.map_count, &ent_count, 4);
        }
    }

    void remove_entity(size_t slot) {
        if (((ent_bits[0] >> slot) & 1u) == 0) return;
        ent_bits[0] &= ~(uint64_t{1} << slot);
        ent_keys[slot] = 0;
        ent_vals[slot] = 0;
        --ent_count;
        std::memcpy(storage + l.storage_entities + l.map_count, &ent_count, 4);
    }

    void sync_snapshot(SimulatedPipeline& p, const FakeObservers& obs) {
        std::vector<ActiveRule> active;
        uint64_t rev = 0;
        p.rules.active_rules(active, &rev);
        if (active.empty()) {
            p.snap.publish(reinterpret_cast<uintptr_t>(obs.bytes), nullptr, 0);
            return;
        }
        std::vector<ResolvedTemplate> resolved;
        assert(resolve_templates_in_registry(reinterpret_cast<uintptr_t>(registry.data()), l, active.data(), active.size(),
                                             resolved));
        std::vector<EntityRange> matched;
        assert(walk.step(reinterpret_cast<uintptr_t>(storage), l, resolved.data(), resolved.size(), true, matched));
        assert(p.snap.publish(reinterpret_cast<uintptr_t>(obs.bytes), matched.data(), matched.size()));
    }
};

void test_layout_and_scalar_avx2_parity_with_hysteresis() {
    std::printf("-- test_layout_and_scalar_avx2_parity_with_hysteresis\n");
    const Layout l = make_layout();
    assert(relevance_layout_ok(l));
    Layout bad = l;
    bad.observer_stride = 0x10;
    assert(!relevance_layout_ok(bad));

    SimulatedPipeline p{l};
    const Guid g_dragon = make_guid(1);
    FakeWorld world(l);
    const uintptr_t ti_dragon = world.add_template(0, g_dragon, false, false);
    world.put_entity(0, 1001, ti_dragon);

    // Lazy hook check: nothing hooked until first non-zero range!
    assert(!p.hooked);
    assert(p.set_template(10, g_dragon.data(), 0.0f) == KILN_OK);
    assert(!p.hooked);

    bool warn = false;
    assert(p.set_template(10, g_dragon.data(), 350.0f, &warn) == KILN_OK);
    assert(p.hooked);
    assert(!warn);  // 350 m <= 400 m: no warning

    FakeObservers obs;
    obs.clear();
    obs.set_count(1, l);
    obs.set_entry(0, 0, 0, 0, 0, 0, 1.0f, l);
    world.sync_snapshot(p, obs);

    FakeTrack trk;
    trk.set(1001, 0, l);

    // Verify BOTH Scalar and AVX2 paths produce identical results across enter/deadband/leave.
    for (bool avx2 : {false, true}) {
        FakeMasks m;
        m.set(0xffffu, 0xaaaaU, l);  // start NOT relevant; pred_inv = 0xaaaa must NEVER change!

        // At 400 m -> outside leave (352 m) -> NOT relevant (bit 0 = 1)
        int32_t pos[3] = {400, 200, 0};
        p.run_path(avx2, trk, m, pos, obs);
        assert((m.cur_inv() & 1u) == 1u);
        assert(m.pred_inv(l) == 0xaaaaU);

        // Move to 350 m (in deadband 349..351): stays NOT relevant
        pos[0] = 350;
        p.run_path(avx2, trk, m, pos, obs);
        assert((m.cur_inv() & 1u) == 1u);

        // Move to 348 m (== enter): ENTERS -> relevant (bit 0 = 0), Y = 500 ignored!
        pos[0] = 348;
        pos[1] = 500;
        p.run_path(avx2, trk, m, pos, obs);
        assert((m.cur_inv() & 1u) == 0u);
        assert(m.pred_inv(l) == 0xaaaaU);

        // Move out to 350 m (in deadband): STAYS relevant!
        pos[0] = 350;
        p.run_path(avx2, trk, m, pos, obs);
        assert((m.cur_inv() & 1u) == 0u);

        // Move out to 351 m (still in deadband): STAYS relevant!
        pos[0] = 351;
        p.run_path(avx2, trk, m, pos, obs);
        assert((m.cur_inv() & 1u) == 0u);

        // Move out to 352 m (== leave): LEAVES -> NOT relevant (bit 0 = 1)!
        pos[0] = 352;
        p.run_path(avx2, trk, m, pos, obs);
        assert((m.cur_inv() & 1u) == 1u);
        assert(m.pred_inv(l) == 0xaaaaU);
    }
    assert(p.scalar_hits.load() == 6 && p.avx2_hits.load() == 6);
}

void test_adaptive_factor_hot_point_and_multi_player() {
    std::printf("-- test_adaptive_factor_hot_point_and_multi_player\n");
    const Layout l = make_layout();
    SimulatedPipeline p{l};
    const Guid g_flyer = make_guid(2);
    FakeWorld world(l);
    const uintptr_t ti = world.add_template(0, g_flyer, false, true);  // farCulling=true too!
    world.put_entity(0, 2002, ti);
    assert(p.set_template(1, g_flyer.data(), 300.0f) == KILN_OK);

    // 4 players simultaneously at different distances, adaptive factors, and hot points:
    //   Slot 0: pos (0, 0), hot (0, 0), factor 1.0 -> scaled 300 (enter 298, leave 302) -> dist 250 -> RELEVANT (bit 0 = 0)
    //   Slot 2: pos (0, 0), hot (0, 0), factor 0.5 -> scaled 150 (enter 148, leave 152) -> dist 250 -> NOT RELEVANT (bit 2 = 1)
    //   Slot 5: pos (1000, 0), hot (200, 0), factor 1.0 -> main dist 750, hot dist 50 <= 298 -> RELEVANT via hot point! (bit 5 = 0)
    //   Slot 11: pos (0, 0), hot (0, 0), factor 0.1 -> scaled 30 (enter 28, leave 32) -> dist 250 -> NOT RELEVANT (bit 11 = 1)
    //   Unused slot 7: must keep its original bit from masks (0x0080 stays set)
    FakeObservers obs;
    obs.clear();
    obs.set_count(4, l);
    obs.set_entry(0, 0, 0, 0, 0, 0, 1.0f, l);
    obs.set_entry(1, 2, 0, 0, 0, 0, 0.5f, l);
    obs.set_entry(2, 5, 1000, 0, 200, 0, 1.0f, l);
    obs.set_entry(3, 11, 0, 0, 0, 0, 0.1f, l);
    world.sync_snapshot(p, obs);

    FakeTrack trk;
    trk.set(2002, 4 /* farCulling bit 2 */, l);
    FakeMasks m;
    m.set(0xffffu, 0x5555u, l);
    int32_t pos[3] = {250, 100, 0};
    p.run_path(true, trk, m, pos, obs);

    const uint16_t cur = m.cur_inv();
    assert((cur & (1u << 0)) == 0);   // slot 0 relevant
    assert((cur & (1u << 2)) != 0);   // slot 2 not relevant (factor 0.5 shrunk 300->150)
    assert((cur & (1u << 5)) == 0);   // slot 5 relevant via hot point!
    assert((cur & (1u << 11)) != 0);  // slot 11 not relevant (factor 0.1 shrunk 300->30)
    assert((cur & (1u << 7)) != 0);   // unused slot 7 untouched
    assert(m.pred_inv(l) == 0x5555u); // Channel 5 prediction untouched

    // Now test narrowing a farCulling template below 200 m (e.g. 50 m):
    assert(p.set_template(1, g_flyer.data(), 50.0f) == KILN_OK);
    world.sync_snapshot(p, obs);
    m.set(0x0000u, 0x1234u, l);
    int32_t pos_120[3] = {120, 0, 0};
    p.run_path(false, trk, m, pos_120, obs);
    assert((m.cur_inv() & (1u << 0)) != 0);  // 120 m >= 52 m -> NOT relevant despite farCulling=true!

    // Now test alwaysRelevant (flags & 1) is NEVER restricted even with 50 m custom range!
    FakeTrack trk_always;
    trk_always.set(2002, 1 /* alwaysRelevant */, l);
    m.set(0xffffu, 0x1234u, l);
    int32_t pos_far[3] = {5000, 0, 0};
    p.run_path(true, trk_always, m, pos_far, obs);
    assert(m.cur_inv() == 0);  // alwaysRelevant stays relevant everywhere!
}

void test_entity_id_reuse_and_hosted_isolation() {
    std::printf("-- test_entity_id_reuse_and_hosted_isolation\n");
    const Layout l = make_layout();
    SimulatedPipeline p{l};
    const Guid g_a = make_guid(3), g_b = make_guid(4), g_c = make_guid(5);
    FakeWorld world(l);
    const uintptr_t ti_a = world.add_template(0, g_a, false, false);
    const uintptr_t ti_b = world.add_template(1, g_b, false, false);
    const uintptr_t ti_c = world.add_template(2, g_c, false, false);

    assert(p.set_template(1, g_a.data(), 350.0f) == KILN_OK);
    assert(p.set_template(1, g_c.data(), 250.0f) == KILN_OK);

    FakeObservers server_obs, client_obs;
    server_obs.clear();
    server_obs.set_count(1, l);
    server_obs.set_entry(0, 0, 0, 0, 0, 0, 1.0f, l);
    client_obs = server_obs;

    // 1. Entity 42 is template A (350 m): relevant at 300 m on server_obs, untouched on client_obs!
    world.put_entity(0, 42, ti_a);
    world.sync_snapshot(p, server_obs);
    FakeTrack trk;
    trk.set(42, 0, l);
    int32_t pos300[3] = {300, 0, 0};

    FakeMasks m_srv, m_cli;
    m_srv.set(0xffffu, 0, l);
    m_cli.set(0xffffu, 0, l);
    p.run_path(false, trk, m_srv, pos300, server_obs);
    p.run_path(false, trk, m_cli, pos300, client_obs);
    assert((m_srv.cur_inv() & 1u) == 0);  // server: 300 m <= 348 m -> relevant!
    assert((m_cli.cur_inv() & 1u) == 1);  // hosted client: obs != server_obs -> vanilla 100 m -> NOT relevant!

    // 2. Entity 42 destroyed and ID 42 reused for template B (no custom range): must revert to vanilla 100 m!
    world.remove_entity(0);
    world.put_entity(1, 42, ti_b);
    world.sync_snapshot(p, server_obs);
    m_srv.set(0xffffu, 0, l);
    p.run_path(true, trk, m_srv, pos300, server_obs);
    assert((m_srv.cur_inv() & 1u) == 1);  // reused ID 42 on vanilla template B -> NOT relevant at 300 m!

    // 3. Entity 42 destroyed and ID 42 reused for template C (250 m): relevant at 240 m, NOT relevant at 260 m!
    world.remove_entity(1);
    world.put_entity(2, 42, ti_c);
    world.sync_snapshot(p, server_obs);
    int32_t pos240[3] = {240, 0, 0}, pos260[3] = {260, 0, 0};
    m_srv.set(0xffffu, 0, l);
    p.run_path(false, trk, m_srv, pos240, server_obs);
    assert((m_srv.cur_inv() & 1u) == 0);  // 240 m <= 248 m -> relevant
    p.run_path(false, trk, m_srv, pos260, server_obs);
    assert((m_srv.cur_inv() & 1u) == 1);  // 260 m >= 252 m -> NOT relevant
}

void test_layers_unload_hotreload_registry_large_and_readback() {
    std::printf("-- test_layers_unload_hotreload_registry_large_and_readback\n");
    const Layout l = make_layout();
    SimulatedPipeline p{l};
    const Guid g = make_guid(6);
    FakeWorld world(l);
    const uintptr_t ti = world.add_template(0, g, false, true);  // farCulling = true
    world.put_entity(0, 77, ti);

    // Invalid inputs refused
    assert(p.set_template(1, g.data(), -1.0f) == KILN_ERR_INVALID_ARGUMENT);
    assert(p.set_template(1, g.data(), std::numeric_limits<float>::quiet_NaN()) == KILN_ERR_INVALID_ARGUMENT);
    assert(p.set_template(1, g.data(), std::numeric_limits<float>::infinity()) == KILN_ERR_INVALID_ARGUMENT);
    assert(p.set_registry(g.data(), std::numeric_limits<float>::quiet_NaN(), 1) == KILN_ERR_INVALID_ARGUMENT);
    assert(p.set_registry(g.data(), std::numeric_limits<float>::infinity(), 1) == KILN_ERR_INVALID_ARGUMENT);

    // Large value (> 400 m): warns ONCE per owner, NO cap (even FLT_MAX works without UB/overflow!)
    bool warn1 = false, warn2 = false;
    assert(p.set_template(100, g.data(), 1500.0f, &warn1) == KILN_OK);
    assert(warn1);
    assert(p.set_template(100, g.data(), std::numeric_limits<float>::max(), &warn2) == KILN_OK);
    assert(!warn2);  // warned only once per owner

    // Extreme int32 coordinates with FLT_MAX range: no UB/overflow, relevant everywhere!
    FakeObservers obs;
    obs.clear();
    obs.set_count(1, l);
    obs.set_entry(0, 0, -2000000000, -2000000000, -2000000000, -2000000000, 1.0f, l);
    world.sync_snapshot(p, obs);
    FakeTrack trk;
    trk.set(77, 4 /* farCulling bit 2 */, l);
    FakeMasks m;
    m.set(0xffffu, 0, l);
    int32_t extreme_pos[3] = {2000000000, 0, 2000000000};
    p.run_path(false, trk, m, extreme_pos, obs);
    assert((m.cur_inv() & 1u) == 0);

    // Layer stacking + hot reload / unload:
    // Owner 100 -> 300 m, Owner 200 -> 450 m (newest wins), Registry -> 0 (explicitly restores game's 200 m rule!)
    assert(p.set_template(100, g.data(), 300.0f) == KILN_OK);
    bool warn200 = false;
    assert(p.set_template(200, g.data(), 450.0f, &warn200) == KILN_OK);
    assert(warn200);

    KilnWorldRelevanceTemplateInfo tinfo{};
    tinfo.size = sizeof(KilnWorldRelevanceTemplateInfo);
    p.rules.get_template(g.data(), &tinfo);
    assert(tinfo.has_registry == 0 && tinfo.range_meters == 450.0f && tinfo.owner_layers == 2);

    // Registry override to 0 restores game's rule (overrides block/direct layers!)
    assert(p.set_registry(g.data(), 0.0f, 300) == KILN_OK);
    p.rules.get_template(g.data(), &tinfo);
    assert(tinfo.has_registry == 1 && tinfo.range_meters == 0.0f && tinfo.registry_meters == 0.0f);

    // Registry clears (-1) -> falls back to Owner 200's 450 m
    assert(p.set_registry(g.data(), -1.0f, 0) == KILN_OK);
    p.rules.get_template(g.data(), &tinfo);
    assert(tinfo.has_registry == 0 && tinfo.range_meters == 450.0f);

    // Owner 200 unloads -> falls back to Owner 100's 300 m
    assert(p.rules.clear_owner(200) == 1);
    p.rules.get_template(g.data(), &tinfo);
    assert(tinfo.range_meters == 300.0f && tinfo.owner_layers == 1);

    // Live entity readback: Custom 300 m
    bool found = false;
    uintptr_t live_ti = 0;
    assert(find_entity_template(reinterpret_cast<uintptr_t>(world.storage), l, 77, &found, &live_ti) && found && live_ti == ti);
    KilnWorldRelevanceEntityInfo einfo{};
    einfo.size = sizeof(KilnWorldRelevanceEntityInfo);
    fill_entity_info(true, g.data(), false, true, p.rules.effective_for(g.data()), true, p.hooked, &einfo);
    assert(einfo.source == KILN_RELEVANCE_SOURCE_CUSTOM && einfo.effective_meters == 300.0f && einfo.custom_meters == 300.0f);

    // Owner 100 unloads -> falls back to game's farCulling = 200 m
    assert(p.rules.clear_owner(100) == 1);
    fill_entity_info(true, g.data(), false, true, p.rules.effective_for(g.data()), true, p.hooked, &einfo);
    assert(einfo.source == KILN_RELEVANCE_SOURCE_FAR_CULLING && einfo.effective_meters == 200.0f && einfo.custom_meters == 0.0f);

    // Normal template -> 100 m; alwaysRelevant -> +Inf
    fill_entity_info(true, g.data(), false, false, 0.0f, true, p.hooked, &einfo);
    assert(einfo.source == KILN_RELEVANCE_SOURCE_NORMAL && einfo.effective_meters == 100.0f);
    fill_entity_info(true, g.data(), true, false, 350.0f, true, p.hooked, &einfo);
    assert(einfo.source == KILN_RELEVANCE_SOURCE_ALWAYS_RELEVANT && std::isinf(einfo.effective_meters) && einfo.custom_meters == 350.0f);

    // Fail-closed isolation: when faulted, custom range turns off and live readback reports game rule
    p.faulted = true;
    assert(p.set_template(100, g.data(), 350.0f) == KILN_ERR_UNAVAILABLE);
    fill_entity_info(true, g.data(), false, true, 350.0f, false /* available */, false, &einfo);
    assert(einfo.source == KILN_RELEVANCE_SOURCE_FAR_CULLING && einfo.effective_meters == 200.0f);
}

void test_concurrent_workers_tsan() {
    std::printf("-- test_concurrent_workers_tsan\n");
    const Layout l = make_layout();
    SimulatedPipeline p{l};
    const Guid g = make_guid(9);
    FakeWorld world(l);
    const uintptr_t ti = world.add_template(0, g, false, false);
    for (uint32_t i = 0; i < 8; ++i) world.put_entity(i, 500 + i, ti);
    assert(p.set_template(1, g.data(), 350.0f) == KILN_OK);

    FakeObservers obs;
    obs.clear();
    obs.set_count(2, l);
    obs.set_entry(0, 0, 0, 0, 0, 0, 1.0f, l);
    obs.set_entry(1, 1, 500, 0, 500, 0, 1.0f, l);
    world.sync_snapshot(p, obs);

    std::atomic<bool> stop{false};
    std::vector<std::thread> workers;
    for (int t = 0; t < 4; ++t) {
        workers.emplace_back([&, t] {
            FakeTrack trk;
            FakeMasks m;
            int32_t pos[3] = {250, 0, 0};
            uint32_t iter = 0;
            while (!stop.load(std::memory_order_acquire)) {
                const uint32_t eid = 500 + ((iter + static_cast<uint32_t>(t)) % 12u);
                trk.set(eid, 0, l);
                m.set(0xffffu, 0x7777u, l);
                p.run_path((t & 1) != 0, trk, m, pos, obs);
                assert(m.pred_inv(l) == 0x7777u);
                ++iter;
            }
        });
    }

    for (int step = 0; step < 300; ++step) {
        const float r = (step % 2 == 0) ? 350.0f : 260.0f;
        assert(p.set_template(1, g.data(), r) == KILN_OK);
        world.sync_snapshot(p, obs);
    }
    // On a busy machine all 300 changes can be over before each kind of worker had its first turn.
    const auto until = std::chrono::steady_clock::now() + std::chrono::seconds(60);
    while ((p.scalar_hits.load() == 0 || p.avx2_hits.load() == 0) && std::chrono::steady_clock::now() < until)
        std::this_thread::yield();
    stop.store(true, std::memory_order_release);
    for (auto& w : workers) w.join();
    assert(p.scalar_hits.load() > 0 && p.avx2_hits.load() > 0);
}

void test_concurrent_writers_and_readers_tsan() {
    std::printf("-- test_concurrent_writers_and_readers_tsan\n");
    EntitySnapshot snap;
    const uintptr_t obs = 0x12340000ull;
    std::vector<EntityRange> items;
    for (uint32_t i = 1; i <= 16; ++i) items.push_back(EntityRange{1000u + i, 350.0f});
    assert(snap.publish(obs, items.data(), items.size()));

    std::atomic<bool> stop{false};
    // Concurrent writer (simulates on_owner_retiring / trip_fault calling clear() while ObserverList publishes).
    std::thread cleaner([&] {
        while (!stop.load(std::memory_order_acquire)) snap.clear();
    });
    std::vector<std::thread> readers;
    for (int t = 0; t < 4; ++t) {
        readers.emplace_back([&, t] {
            uint32_t i = 0;
            while (!stop.load(std::memory_order_acquire)) {
                float r = 0.0f;
                const uint32_t eid = (i & 3u) == 0 ? (1001u + ((i + static_cast<uint32_t>(t)) & 15u)) : (50000u + i);
                if (snap.lookup(obs, eid, &r)) assert(r == 350.0f);
                ++i;
            }
        });
    }
    for (int step = 0; step < 400; ++step) {
        snap.publish(obs, items.data(), items.size());
    }
    stop.store(true, std::memory_order_release);
    cleaner.join();
    for (auto& r : readers) r.join();
}

void test_player_join_leave_over16_destroyed_and_partial_hook_fail() {
    std::printf("-- test_player_join_leave_over16_destroyed_and_partial_hook_fail\n");
    const Layout l = make_layout();
    SimulatedPipeline p{l};
    const Guid g = make_guid(12);
    FakeWorld world(l);
    const uintptr_t ti = world.add_template(0, g, false, false);
    world.put_entity(0, 9001, ti);
    assert(p.set_template(5, g.data(), 300.0f) == KILN_OK);

    // 1. Player join in the middle (inside enter, in deadband, outside leave) and player leave: scalar == AVX2!
    FakeTrack trk;
    trk.set(9001, 0, l);
    int32_t pos[3] = {299, 0, 0};  // in deadband (298..302) for a player at (0, 0)
    for (bool avx2 : {false, true}) {
        FakeObservers obs;
        obs.clear();
        obs.set_count(1, l);
        obs.set_entry(0, 0, 0, 0, 0, 0, 1.0f, l);
        world.sync_snapshot(p, obs);

        // Slot 0 already saw entity (bit 0 = 0); slot 3 has NOT joined yet (bit 3 = 1).
        FakeMasks m;
        m.set(static_cast<uint16_t>(0xffffu & ~(1u << 0)), 0x3333u, l);
        p.run_path(avx2, trk, m, pos, obs);
        assert((m.cur_inv() & (1u << 0)) == 0 && "slot 0 stays relevant in deadband");
        assert((m.cur_inv() & (1u << 3)) != 0 && "absent slot 3 stays not relevant");

        // Slot 3 joins in deadband (d=299): must stay NOT relevant (prior bit 3 was 1).
        obs.set_count(2, l);
        obs.set_entry(1, 3, 0, 0, 0, 0, 1.0f, l);
        p.run_path(avx2, trk, m, pos, obs);
        assert((m.cur_inv() & (1u << 0)) == 0 && "slot 0 stays relevant");
        assert((m.cur_inv() & (1u << 3)) != 0 && "newly joined slot 3 in deadband stays not relevant");

        // Slot 3 moves to (10, 0) -> d=289 <= 298 -> enters!
        obs.set_entry(1, 3, 10, 0, 10, 0, 1.0f, l);
        p.run_path(avx2, trk, m, pos, obs);
        assert((m.cur_inv() & (1u << 3)) == 0 && "slot 3 enters at 289 m");

        // Slot 0 leaves (engine sets bit 0 = 1 and drops slot 0 from Observers).
        obs.set_count(1, l);
        obs.set_entry(0, 3, 10, 0, 10, 0, 1.0f, l);
        m.set(static_cast<uint16_t>(m.cur_inv() | (1u << 0)), 0x3333u, l);
        p.run_path(avx2, trk, m, pos, obs);
        assert((m.cur_inv() & (1u << 0)) != 0 && "departed slot 0 remains not relevant");
        assert((m.cur_inv() & (1u << 3)) == 0 && "remaining slot 3 stays relevant");
        assert(m.pred_inv(l) == 0x3333u);
    }

    // 2. More than 16 observers (raw_count = 20 and 255, plus out-of-range slot = 16, 255): clamped safely, no OOB!
    {
        FakeObservers obs_big;
        obs_big.clear();
        obs_big.set_count(255, l);  // > kMaxObservers (16)
        for (uint8_t i = 0; i < 16; ++i) {
            const uint8_t slot = (i == 15) ? 20 : i;  // slot 20 >= 16 must be ignored safely
            obs_big.set_entry(i, slot, i * 25, 0, i * 25, 0, 1.0f, l);
        }
        world.sync_snapshot(p, obs_big);
        FakeMasks m_sc, m_av;
        m_sc.set(0xffffu, 0x1111u, l);
        m_av.set(0xffffu, 0x1111u, l);
        int32_t pos_mid[3] = {500, 0, 0};
        p.run_path(false, trk, m_sc, pos_mid, obs_big);
        p.run_path(true, trk, m_av, pos_mid, obs_big);
        assert(m_sc.cur_inv() == m_av.cur_inv() && "scalar and AVX2 must match with >16 observers");
        assert((m_sc.cur_inv() & (1u << 0)) != 0);   // slot 0 at x=0 -> d=500 -> not relevant
        assert((m_sc.cur_inv() & (1u << 14)) == 0);  // slot 14 at x=350 -> d=150 <= 298 -> relevant
        assert((m_sc.cur_inv() & (1u << 15)) != 0);  // slot 15 absent (entry 15 had invalid slot 20)
    }

    // 3. Entity destroyed while its row is read (null val / mismatched rec_id / removed from map).
    {
        world.put_entity(1, 9002, ti);
        // Corrupt rec_id on slot 1 (simulates stale/recycled record while walking)
        const uint32_t wrong_id = 7777;
        std::memcpy(world.recs[1].bytes + l.entity_id, &wrong_id, 4);
        std::vector<ResolvedTemplate> targets{{ti, 300.0f}};
        std::vector<EntityRange> matched;
        assert(world.walk.step(reinterpret_cast<uintptr_t>(world.storage), l, targets.data(), targets.size(), true, matched));
        assert(matched.size() == 1 && matched[0].entity_id == 9001);
        // find_entity_template on stale rec_id returns false cleanly.
        bool found = false;
        uintptr_t out_ti = 0;
        assert(!find_entity_template(reinterpret_cast<uintptr_t>(world.storage), l, 9002, &found, &out_ti));
        // Remove entity 9001 -> snapshot empties cleanly.
        world.remove_entity(0);
        world.remove_entity(1);
        FakeObservers obs;
        obs.clear();
        obs.set_count(1, l);
        world.sync_snapshot(p, obs);
        assert(p.snap.active_entities() == 0);
    }

    // 4. Going quiet when last range is removed (unhooks and can re-hook), and partial hook install failure preserving prior state.
    {
        assert(p.hooked);
        assert(p.set_template(5, g.data(), 0.0f) == KILN_OK);
        assert(p.rules.active_count() == 0 && p.snap.empty() && p.snap.active_entities() == 0 && !p.hooked);
        // Re-adding a rule re-hooks cleanly.
        assert(p.set_template(5, g.data(), 280.0f) == KILN_OK);
        assert(p.hooked && p.rules.active_count() == 1);
        assert(p.set_template(5, g.data(), 0.0f) == KILN_OK);
        assert(!p.hooked && p.rules.active_count() == 0);

        SimulatedPipeline fail_p{l};
        fail_p.hook_install_fails = true;
        // Pre-existing registry 0 override (does not need hooks).
        assert(fail_p.set_registry(g.data(), 0.0f, 1) == KILN_OK);
        bool warned = false;
        assert(fail_p.set_registry(g.data(), 600.0f, 2, &warned) == KILN_ERR_UNAVAILABLE);
        assert(!fail_p.hooked && fail_p.faulted);
        assert(!warned && "failed hook install must not emit a large-range warning");
        KilnWorldRelevanceTemplateInfo info{};
        info.size = sizeof info;
        fail_p.rules.get_template(g.data(), &info);
        assert(info.has_registry == 1 && info.registry_meters == 0.0f &&
               "failed hook install must preserve existing registry layer");
        // Clearing (0.0f) still works even after fault.
        assert(fail_p.set_template(5, g.data(), 0.0f) == KILN_OK);
    }
}

void test_snapshot_edge_cases_reclamation_and_no_false_miss_tsan() {
    std::printf("-- test_snapshot_edge_cases_reclamation_and_no_false_miss_tsan\n");
    const uintptr_t obs = 0x55550000ull;

    // 1. Entity id 0 and invalid ranges must be skipped without inflating active_entities().
    {
        EntitySnapshot snap;
        const EntityRange bad_only[] = {
            EntityRange{0u, 350.0f},
            EntityRange{10u, 0.0f},
            EntityRange{11u, -5.0f},
            EntityRange{12u, std::numeric_limits<float>::quiet_NaN()},
            EntityRange{13u, std::numeric_limits<float>::infinity()},
        };
        assert(snap.publish(obs, bad_only, sizeof(bad_only) / sizeof(bad_only[0])));
        assert(snap.empty());
        assert(snap.active_entities() == 0);
        float r = 0.0f;
        assert(!snap.lookup(obs, 0u, &r));

        const EntityRange mixed[] = {
            EntityRange{0u, 350.0f},
            EntityRange{42u, 350.0f},
            EntityRange{42u, 350.0f},  // duplicate id must count once
            EntityRange{99u, 0.0f},
        };
        assert(snap.publish(obs, mixed, sizeof(mixed) / sizeof(mixed[0])));
        assert(!snap.empty());
        assert(snap.active_entities() == 1);
        assert(snap.lookup(obs, 42u, &r) && r == 350.0f);
        assert(!snap.lookup(obs, 0u, &r));
    }

    // 2. Partly filled AVX2 lane groups (1..15 observers, crossing the 8-lane boundary, sparse slot IDs).
    {
        const Layout l = make_layout();
        FakeTrack trk;
        trk.set(7001, 0, l);
        int32_t pos[3] = {250, 0, 0};
        for (uint8_t n : {uint8_t{1}, uint8_t{3}, uint8_t{7}, uint8_t{8}, uint8_t{9}, uint8_t{13}, uint8_t{15}}) {
            FakeObservers fo;
            fo.clear();
            fo.set_count(n, l);
            uint16_t expected_clear = 0;
            for (uint8_t i = 0; i < n; ++i) {
                const uint8_t slot = static_cast<uint8_t>(15u - i);
                const int32_t px = (i % 2 == 0) ? 0 : 1000;  // even entries within 250 m of 300 m range
                fo.set_entry(i, slot, px, 0, px, 0, 1.0f, l);
                if (i % 2 == 0) expected_clear |= static_cast<uint16_t>(1u << slot);
            }
            FakeMasks m;
            m.set(0xffffu, 0x2468u, l);
            assert(apply_custom_range(m.cur_inv(), m.bytes, 0, pos, fo.bytes, l, 300.0f));
            assert(m.cur_inv() == static_cast<uint16_t>(0xffffu & ~expected_clear));
            assert(m.pred_inv(l) == 0x2468u);
        }
    }

    // 3. Entity id 0 in SimulatedPipeline is never matched even with active rules.
    {
        const Layout l = make_layout();
        SimulatedPipeline p{l};
        const Guid g = make_guid(21);
        FakeWorld world(l);
        const uintptr_t ti = world.add_template(0, g, false, false);
        world.put_entity(0, 777, ti);
        assert(p.set_template(1, g.data(), 350.0f) == KILN_OK);
        FakeObservers fo;
        fo.clear();
        fo.set_count(1, l);
        fo.set_entry(0, 0, 0, 0, 0, 0, 1.0f, l);
        world.sync_snapshot(p, fo);
        FakeTrack trk_zero;
        trk_zero.set(0u, 0, l);
        FakeMasks m;
        m.set(0xffffu, 0x1357u, l);
        int32_t pos[3] = {250, 0, 0};
        p.run_path(true, trk_zero, m, pos, fo);
        assert((m.cur_inv() & 1u) == 1u);
        assert(p.avx2_hits.load() == 0);
    }

    // 4. Bandwidth/animation warning thresholds (no refusal/cap, fires at >=50 creatures or >=400 pairs).
    {
        assert(!should_warn_many_creatures(0, 16));
        assert(!should_warn_many_creatures(2, 16));
        assert(!should_warn_many_creatures(24, 16));
        assert(!should_warn_many_creatures(49, 1));
        assert(should_warn_many_creatures(50, 0));
        assert(should_warn_many_creatures(50, 1));
        assert(should_warn_many_creatures(25, 16));
        assert(should_warn_many_creatures(50, 16));
    }

    // 5. Table memory reclamation: after a spike of 2,000 entities and clear(), idle slot tables shrink back.
    {
        EntitySnapshot snap;
        std::vector<EntityRange> big;
        big.reserve(2000);
        for (uint32_t i = 1; i <= 2000; ++i) big.push_back(EntityRange{i, 350.0f});
        assert(snap.publish(obs, big.data(), big.size()));
        assert(snap.active_entities() == 2000);
        assert(snap.max_table_capacity() >= 4096);
        snap.clear();
        assert(snap.empty() && snap.active_entities() == 0);
        assert(snap.max_table_capacity() <= kKeepTableCap);
    }

#ifdef KILN_RELEVANCE_TEST_HOOKS
    // 6. Pinned-slot safety and guaranteed clear(): even when every slot is pinned, clear() succeeds immediately
    //    and hides the stale snapshot; while non-current slots are pinned, publish() still uses free slots.
    {
        EntitySnapshot snap;
        const EntityRange e1{101u, 300.0f};
        const EntityRange e2{202u, 400.0f};
        assert(snap.publish(obs, &e1, 1));
        const uint32_t pinned_a = snap.test_current_slot();
        snap.test_pin_slot(pinned_a);

        // Two publishes while pinned_a is held must never overwrite pinned_a.
        assert(snap.publish(obs, &e2, 1));
        const uint32_t slot_b = snap.test_current_slot();
        assert(slot_b != pinned_a);
        assert(snap.publish(obs, &e1, 1));
        const uint32_t slot_c = snap.test_current_slot();
        assert(slot_c != pinned_a && slot_c != slot_b);

        // Pin all remaining slots too: publish() fails cleanly, but clear() STILL succeeds immediately.
        for (uint32_t i = 0; i < kSnapshotSlots; ++i) {
            if (i != pinned_a) snap.test_pin_slot(i);
        }
        assert(!snap.publish(obs, &e2, 1));
        snap.clear();
        assert(snap.empty());
        assert(snap.active_entities() == 0);
        float r = 0.0f;
        assert(!snap.lookup(obs, 101u, &r));
        assert(!snap.lookup(obs, 202u, &r));

        for (uint32_t i = 0; i < kSnapshotSlots; ++i) snap.test_unpin_slot(i);
        assert(snap.publish(obs, &e2, 1));
        assert(snap.lookup(obs, 202u, &r) && r == 400.0f);
    }
#endif

    // 7. Zero false misses under continuous writer churn (TSan): entity 1001 is present in EVERY published snapshot
    //    while the writer rotates through all 8 slots hundreds of times; readers must NEVER see a false miss!
    {
        EntitySnapshot snap;
        const EntityRange init[2] = {{1001u, 350.0f}, {2000u, 300.0f}};
        assert(snap.publish(obs, init, 2));

        std::atomic<bool> stop{false};
        std::atomic<uint64_t> lookups{0};
        std::atomic<int> had_a_turn{0};
        std::vector<std::thread> readers;
        for (int t = 0; t < 4; ++t) {
            readers.emplace_back([&] {
                uint64_t n = 0;
                while (!stop.load(std::memory_order_acquire)) {
                    float r = 0.0f;
                    const bool hit = snap.lookup(obs, 1001u, &r);
                    assert(hit && r == 350.0f && "persistent entity must never suffer a false Bloom or table miss");
                    if (++n == 1) had_a_turn.fetch_add(1);
                }
                lookups.fetch_add(n, std::memory_order_relaxed);
            });
        }
        // On a busy machine 2,000 snapshots can be over before a reader had its first turn: go on until each had one.
        const auto until = std::chrono::steady_clock::now() + std::chrono::seconds(60);
        for (uint32_t step = 1; step <= 2000 || (had_a_turn.load() < 4 && std::chrono::steady_clock::now() < until); ++step) {
            const EntityRange batch[3] = {
                {1001u, 350.0f},
                {2000u + step, 275.0f},
                {5000u + (step & 31u), 320.0f},
            };
            assert(snap.publish(obs, batch, 3));
        }
        stop.store(true, std::memory_order_release);
        for (auto& th : readers) th.join();
        assert(had_a_turn.load() == 4 && lookups.load() >= 4);
    }
}

void bench_one_creature_16_players() {
    const Layout l = make_layout();
    EntitySnapshot snap;
    FakeObservers obs;
    obs.clear();
    obs.set_count(16, l);
    for (uint8_t i = 0; i < 16; ++i) obs.set_entry(i, i, i * 40, 0, i * 40, 0, 1.0f, l);
    const EntityRange one{4242u, 350.0f};
    assert(snap.publish(reinterpret_cast<uintptr_t>(obs.bytes), &one, 1));

    constexpr int kNonCustom = 10000;
    constexpr int kPasses = 50;
    uint64_t misses = 0;
    const auto t0 = std::chrono::steady_clock::now();
    for (int pass = 0; pass < kPasses; ++pass) {
        for (int i = 1; i <= kNonCustom; ++i) {
            float r = 0.0f;
            if (!snap.lookup(reinterpret_cast<uintptr_t>(obs.bytes), 100000u + static_cast<uint32_t>(i), &r)) ++misses;
        }
    }
    const auto t1 = std::chrono::steady_clock::now();
    assert(misses == static_cast<uint64_t>(kNonCustom) * kPasses);

    FakeMasks m;
    m.set(0xffffu, 0, l);
    int32_t pos[3] = {200, 50, 0};
    constexpr int kHits = 10000;
    uint64_t applied = 0;
    const auto t2 = std::chrono::steady_clock::now();
    for (int i = 0; i < kHits; ++i) {
        float r = 0.0f;
        if (snap.lookup(reinterpret_cast<uintptr_t>(obs.bytes), 4242u, &r) &&
            apply_custom_range(m.cur_inv(), m.bytes, 0, pos, obs.bytes, l, r))
            ++applied;
    }
    const auto t3 = std::chrono::steady_clock::now();
    assert(applied == kHits);

    const double miss_ns = std::chrono::duration<double, std::nano>(t1 - t0).count() / static_cast<double>(misses);
    const double hit_ns = std::chrono::duration<double, std::nano>(t3 - t2).count() / static_cast<double>(applied);
    std::printf("-- bench (1 creature, 16 players): miss=%.2f ns/entity (10k entities=%.2f us/tick), hit=%.2f ns/creature\n",
                miss_ns, miss_ns * 10.0, hit_ns);
}

}  // namespace

void test_template_map_layout_guards_and_step_trace() {
    std::printf("-- test_template_map_layout_guards_and_step_trace\n");
    const Layout l = make_layout();
    assert(relevance_layout_ok(l));

    // Regression: substituting world/registry.templates (0x30) for spawn/registry.template_map (0x745810) fails layout check!
    Layout wrong_tmap = l;
    wrong_tmap.reg_template_map = 0x30;
    assert(!relevance_layout_ok(wrong_tmap));
    Layout wrong_vals = l;
    wrong_vals.reg_template_map_values = l.reg_template_map + 0x38;
    assert(!relevance_layout_ok(wrong_vals));

    // Key-first matching: non-matching slots must NEVER dereference vals[slot]!
    FakeWorld world(l);
    const Guid g_poison = make_guid(40);
    const Guid g_real = make_guid(41);
    world.add_poison_unmatched_template(0, g_poison, static_cast<uintptr_t>(0xdeadbeef0000ull));
    const uintptr_t ti_real = world.add_template(3, g_real, false, false);

    const ActiveRule rule{g_real, 350.0f};
    std::vector<ResolvedTemplate> resolved;
    uintptr_t vals_ptr = 0;
    StepTrace trace{};
    assert(resolve_templates_in_registry(reinterpret_cast<uintptr_t>(world.registry.data()), l, &rule, 1, resolved,
                                         &vals_ptr, &trace));
    assert(resolved.size() == 1 && resolved[0].template_info == ti_real && resolved[0].range_meters == 350.0f);
    assert(vals_ptr == reinterpret_cast<uintptr_t>(world.tmpl_vals));
    assert(std::strcmp(trace.step, "tmap.tinfo_guid") == 0 && trace.addr == ti_real);

    // Mismatched GUID inside TemplateInfo (e.g. wrong map/offset) must fail closed and report tmap.tinfo_guid.
    world.tmpls[3].bytes[0] ^= 0xffu;
    assert(!resolve_templates_in_registry(reinterpret_cast<uintptr_t>(world.registry.data()), l, &rule, 1, resolved,
                                          nullptr, &trace));
    assert(std::strcmp(trace.step, "tmap.tinfo_guid") == 0 && trace.addr == ti_real);

    // Null TemplateInfo* on matched key must also fail closed at tmap.val.
    world.tmpl_vals[3] = 0;
    assert(!resolve_templates_in_registry(reinterpret_cast<uintptr_t>(world.registry.data()), l, &rule, 1, resolved,
                                          nullptr, &trace));
    assert(std::strcmp(trace.step, "tmap.val") == 0 &&
           trace.addr == reinterpret_cast<uintptr_t>(world.tmpl_vals + 3));
}

void bench_fifty_creatures_16_players() {
    const Layout l = make_layout();
    // Realistic live-server entity map: 16,384 slots, 4,000 occupied entities, 50 custom creatures across 2 templates.
    constexpr uint64_t kCap = 16384;
    constexpr uint32_t kTotalEntities = 4000;
    constexpr uint32_t kCustom = 50;
    alignas(16) uint8_t storage[0x300]{};
    std::vector<uint64_t> bits(kCap / 64, 0);
    std::vector<uint32_t> keys(kCap, 0);
    std::vector<uintptr_t> vals(kCap, 0);
    struct Rec {
        alignas(16) uint8_t bytes[0x40]{};
    };
    std::vector<Rec> recs(kTotalEntities);
    const uintptr_t ti_other = 0x10001000ull;
    const uintptr_t ti_a = 0x20002000ull;
    const uintptr_t ti_b = 0x30003000ull;

    for (uint32_t i = 0; i < kTotalEntities; ++i) {
        const uint32_t slot = (i * 3u + 7u) & (static_cast<uint32_t>(kCap) - 1u);
        const uint32_t eid = 10000u + i;
        const uintptr_t ti = (i < kCustom) ? ((i & 1u) ? ti_b : ti_a) : ti_other;
        std::memcpy(recs[i].bytes + l.entity_id, &eid, 4);
        std::memcpy(recs[i].bytes + l.record_template, &ti, 8);
        bits[slot >> 6] |= (uint64_t{1} << (slot & 63u));
        keys[slot] = eid;
        vals[slot] = reinterpret_cast<uintptr_t>(recs[i].bytes);
    }
    const uintptr_t b = reinterpret_cast<uintptr_t>(bits.data());
    const uintptr_t k = reinterpret_cast<uintptr_t>(keys.data());
    const uintptr_t v = reinterpret_cast<uintptr_t>(vals.data());
    uint8_t* map = storage + l.storage_entities;
    std::memcpy(map + l.map_bits, &b, 8);
    std::memcpy(map + l.map_cap, &kCap, 8);
    std::memcpy(map + l.map_keys, &k, 8);
    std::memcpy(map + l.map_values, &v, 8);
    std::memcpy(map + l.map_count, &kTotalEntities, 4);

    const ResolvedTemplate targets[2] = {{ti_a, 360.0f}, {ti_b, 420.0f}};
    EntitySnapshot snap;
    FakeObservers obs;
    obs.clear();
    obs.set_count(16, l);
    for (uint8_t i = 0; i < 16; ++i) obs.set_entry(i, i, i * 40, 0, i * 40, 0, 1.0f, l);

    std::vector<EntityRange> scratch;
    scratch.reserve(64);
    constexpr int kSteps = 200;
    EntityWalk walk;
    const auto t0 = std::chrono::steady_clock::now();
    for (int step = 0; step < kSteps; ++step) {
        assert(walk.step(reinterpret_cast<uintptr_t>(storage), l, targets, 2, false, scratch));
        assert(scratch.size() == kCustom);
        assert(snap.publish(reinterpret_cast<uintptr_t>(obs.bytes), scratch.data(), scratch.size()));
    }
    const auto t1 = std::chrono::steady_clock::now();

    FakeMasks m;
    m.set(0xffffu, 0, l);
    int32_t pos[3] = {200, 50, 0};
    uint64_t applied = 0;
    const auto t2 = std::chrono::steady_clock::now();
    for (int step = 0; step < kSteps; ++step) {
        for (uint32_t i = 0; i < kCustom; ++i) {
            float r = 0.0f;
            if (snap.lookup(reinterpret_cast<uintptr_t>(obs.bytes), 10000u + i, &r) &&
                apply_custom_range(m.cur_inv(), m.bytes, 0, pos, obs.bytes, l, r))
                ++applied;
        }
    }
    const auto t3 = std::chrono::steady_clock::now();
    assert(applied == static_cast<uint64_t>(kSteps) * kCustom);

    const double refresh_us = std::chrono::duration<double, std::micro>(t1 - t0).count() / static_cast<double>(kSteps);
    const double apply50_us = std::chrono::duration<double, std::micro>(t3 - t2).count() / static_cast<double>(kSteps);
    std::printf("-- bench (50 creatures, 4000/16384 entity map, 16 players): refresh=%.2f us/step, apply50=%.2f us/step\n",
                refresh_us, apply50_us);
}

// The server's entity map as the game keeps it: found from the id's hash on, and when an entity goes, the ones behind it
// move back. Arrays and records live on the heap, so reading old ones after grow() is an ASan report.
struct HashedMap {
    Layout l;
    alignas(16) uint8_t storage[0x300]{};
    uint64_t cap;
    std::vector<uint64_t> bits;
    std::vector<uint32_t> keys;
    std::vector<uintptr_t> vals;
    std::map<uint32_t, std::unique_ptr<std::array<uint8_t, 0x40>>> records;

    HashedMap(const Layout& layout, uint64_t capacity) : l(layout), cap(capacity), bits(cap / 64), keys(cap), vals(cap) { header(); }

    uintptr_t at() const { return reinterpret_cast<uintptr_t>(storage); }
    uint64_t home(uint32_t id) const { return kw::ecs::engine::id_hash(id) & (cap - 1); }
    bool used(uint64_t s) const { return ((bits[s >> 6] >> (s & 63)) & 1) != 0; }
    void mark(uint64_t s, bool on) {
        if (on) bits[s >> 6] |= uint64_t{1} << (s & 63);
        else bits[s >> 6] &= ~(uint64_t{1} << (s & 63));
    }
    template <typename T>
    void put(int64_t offset, T v) { std::memcpy(storage + l.storage_entities + offset, &v, sizeof v); }
    void header() {
        put(l.map_bits, reinterpret_cast<uintptr_t>(bits.data()));
        put(l.map_keys, reinterpret_cast<uintptr_t>(keys.data()));
        put(l.map_values, reinterpret_cast<uintptr_t>(vals.data()));
        put(l.map_cap, cap);
        put(l.map_count, static_cast<uint32_t>(records.size()));
    }
    uint64_t slot_of(uint32_t id) const {
        uint64_t s = home(id);
        while (used(s) && keys[s] != id) s = (s + 1) & (cap - 1);
        return s;
    }
    void insert(uint32_t id) {
        const uint64_t s = slot_of(id);
        mark(s, true);
        keys[s] = id;
        vals[s] = reinterpret_cast<uintptr_t>(records.at(id)->data());
    }
    void add(uint32_t id, uintptr_t ti) {
        auto& rec = records[id];
        rec = std::make_unique<std::array<uint8_t, 0x40>>();
        std::memcpy(rec->data() + l.entity_id, &id, 4);
        std::memcpy(rec->data() + l.record_template, &ti, 8);
        insert(id);
        header();
    }
    void remove(uint32_t id) {
        uint64_t hole = slot_of(id);
        assert(used(hole));
        for (uint64_t s = (hole + 1) & (cap - 1); used(s); s = (s + 1) & (cap - 1)) {
            if (((s - home(keys[s])) & (cap - 1)) < ((s - hole) & (cap - 1))) continue;  // its search begins after the hole
            keys[hole] = keys[s];
            vals[hole] = vals[s];
            hole = s;
        }
        mark(hole, false);
        keys[hole] = 0;
        vals[hole] = 0;
        records.erase(id);
        header();
    }
    void grow() {
        cap *= 2;
        std::vector<uint64_t>(cap / 64).swap(bits);
        std::vector<uint32_t>(cap).swap(keys);
        std::vector<uintptr_t>(cap).swap(vals);
        for (const auto& [id, _] : records) insert(id);
        header();
    }
};

using Ranges = std::map<uint32_t, float>;
constexpr uintptr_t kNoRange = 0x10001000, kNear = 0x20002000, kFar = 0x30003000;

Ranges walk_once(EntityWalk& walk, const HashedMap& m, const std::vector<ResolvedTemplate>& targets, bool whole = false,
                 WalkCost* cost = nullptr) {
    std::vector<EntityRange> out;
    assert(walk.step(m.at(), m.l, targets.data(), targets.size(), whole, out, nullptr, nullptr, nullptr, cost));
    Ranges got;
    for (const EntityRange& e : out) assert(got.emplace(e.entity_id, e.range_meters).second && "an entity is listed once");
    return got;
}

void test_walk_reads_a_part_each_step() {
    std::printf("-- test_walk_reads_a_part_each_step\n");
    HashedMap m(make_layout(), 1u << 20);  // a dedicated server's
    for (uint32_t id = 1; id <= 20000; ++id) m.add(id, id % 2000 == 0 ? kFar : kNoRange);
    const std::vector<ResolvedTemplate> targets{{kFar, 300.0f}};
    EntityWalk walk;
    WalkCost first;
    assert(walk_once(walk, m, targets, false, &first).size() == 10);
    assert(first.whole_map && first.words == 16384 && first.records == 20000);
    uint64_t records = 0;
    for (int step = 0; step < 32; ++step) {
        WalkCost cost;
        assert(walk_once(walk, m, targets, false, &cost).size() == 10);
        assert(!cost.whole_map && cost.words <= 16384 / 16 + 1 && "a step reads a sixteenth of the map");
        records += cost.records;
    }
    assert(records >= 2 * 20000 && records < 2 * 20000 + 32 * 60 && "two rounds read every record twice");
}

void test_walk_finds_new_ones_and_drops_gone_ones() {
    std::printf("-- test_walk_finds_new_ones_and_drops_gone_ones\n");
    HashedMap m(make_layout(), 1u << 14);
    for (uint32_t id = 1; id <= 3000; ++id) m.add(id, kNoRange);
    const std::vector<ResolvedTemplate> targets{{kNear, 150.0f}, {kFar, 300.0f}};
    EntityWalk walk;
    assert(walk_once(walk, m, targets).empty());

    // a new one is there within 16 steps, wherever the map puts it
    int longest = 0;
    for (uint32_t id = 5000; id < 5200; ++id) {
        m.add(id, kFar);
        int steps = 1;
        while (!walk_once(walk, m, targets).contains(id)) ++steps;
        longest = std::max(longest, steps);
    }
    assert(longest > 1 && longest <= 16);

    // gone: not in the list of the very next step
    m.remove(5000);
    Ranges got = walk_once(walk, m, targets);
    assert(!got.contains(5000) && got.size() == 199);

    // the id is another entity's now: that one's range at once, or none
    m.remove(5001);
    m.add(5001, kNear);
    m.remove(5002);
    m.add(5002, kNoRange);
    got = walk_once(walk, m, targets);
    assert(got.at(5001) == 150.0f && !got.contains(5002) && got.at(5003) == 300.0f && got.size() == 198);

    // other ranges, a template more, one less: all of the map at once
    m.add(6000, kNear);
    got = walk_once(walk, m, {{kNear, 175.0f}, {kFar, 250.0f}}, true);
    assert(got.at(6000) == 175.0f && got.at(5001) == 175.0f && got.at(5003) == 250.0f && got.size() == 199);
    got = walk_once(walk, m, {{kNear, 175.0f}}, true);
    assert(got.size() == 2 && got.contains(6000) && got.contains(5001));

    // no range left: nothing is read and nothing is kept
    WalkCost cost;
    assert(walk_once(walk, m, {}, false, &cost).empty() && cost.words == 0 && cost.records == 0);
    assert(walk_once(walk, m, targets, false, &cost).size() == 199 && cost.whole_map);
}

void test_walk_starts_over_with_another_map() {
    std::printf("-- test_walk_starts_over_with_another_map\n");
    HashedMap m(make_layout(), 1u << 12);
    const std::vector<ResolvedTemplate> targets{{kFar, 300.0f}};
    for (uint32_t id = 1; id <= 1000; ++id) m.add(id, id % 10 == 0 ? kFar : kNoRange);
    EntityWalk walk;
    for (int round = 0; round < 5; ++round) assert(walk_once(walk, m, targets).size() == 100);
    m.add(2000, kFar);
    m.grow();  // in the middle of a round
    WalkCost cost;
    assert(walk_once(walk, m, targets, false, &cost).size() == 101 && cost.whole_map);
    cost = {};
    assert(walk_once(walk, m, targets, false, &cost).size() == 101 && !cost.whole_map);

    HashedMap other(make_layout(), 1u << 13);  // a second world, with the same ids
    other.add(10, kFar);
    other.add(20, kNoRange);
    cost = {};
    const Ranges got = walk_once(walk, other, targets, false, &cost);
    assert(cost.whole_map && got.size() == 1 && got.contains(10));

    // an empty map, then the first entity in it: found at once
    other.remove(10);
    other.remove(20);
    assert(walk_once(walk, other, targets).empty());
    other.add(30, kFar);
    assert(walk_once(walk, other, targets).contains(30));

    // a map that is not one
    std::vector<EntityRange> out;
    other.put(other.l.map_cap, uint64_t{1000});
    assert(!walk.step(other.at(), other.l, targets.data(), targets.size(), false, out));
}

// An entity stands first in one part of the map. When the one before it goes, it moves into the part before, which has
// just been read: it must not wait for another round. Between the first two parts, and between the last and the first.
void test_walk_finds_one_that_moved_back() {
    std::printf("-- test_walk_finds_one_that_moved_back\n");
    const std::vector<ResolvedTemplate> targets{{kFar, 300.0f}};
    constexpr uint64_t kPart = 4 * 64;  // slots of a part in a map of 4096
    for (const uint64_t border : {kPart, uint64_t{0}}) {
        HashedMap m(make_layout(), 1u << 12);
        const uint64_t last_before = (border - 1) & (m.cap - 1);
        std::vector<uint32_t> ids;  // two whose search begins at the last slot before the border
        for (uint32_t id = 1; ids.size() < 2; ++id)
            if (m.home(id) == last_before) ids.push_back(id);
        m.add(ids[0], kNoRange);
        EntityWalk walk;
        assert(walk_once(walk, m, targets).empty());  // all of the map
        for (uint64_t part = 0; part <= border / kPart; ++part) assert(walk_once(walk, m, targets).empty());
        m.add(ids[1], kFar);  // its part has just been read
        assert(m.slot_of(ids[1]) == border);
        for (int step = 1; step < 16; ++step) assert(walk_once(walk, m, targets).empty());
        m.remove(ids[0]);
        assert(m.slot_of(ids[1]) == last_before);
        assert(walk_once(walk, m, targets).contains(ids[1]) && "found by its 16th step");
    }
}

// Entities come and go in a crowded map, where many move when one goes. Every step the list is compared with the truth.
void test_walk_against_the_whole_map() {
    std::printf("-- test_walk_against_the_whole_map\n");
    HashedMap m(make_layout(), 1u << 12);
    const std::vector<ResolvedTemplate> targets{{kNear, 150.0f}, {kFar, 300.0f}};
    std::map<uint32_t, std::pair<uintptr_t, int>> alive;  // id -> template, the step it came
    std::mt19937 rng(3);
    EntityWalk walk;
    int moved = 0;
    for (int step = 0; step < 6000; ++step) {
        for (int k = 0; k < 6; ++k) {
            const uint32_t id = 1 + rng() % 5000;  // so ids are used again
            if (const auto it = alive.find(id); it != alive.end()) {
                const uint64_t behind = (m.slot_of(id) + 1) & (m.cap - 1);
                const uint32_t next = m.used(behind) ? m.keys[behind] : 0;
                m.remove(id);
                alive.erase(it);
                if (next && m.slot_of(next) != behind) ++moved;
            } else if (alive.size() < 2400) {
                const uintptr_t ti = rng() % 3 == 0 ? kFar : rng() % 2 ? kNear : kNoRange;
                m.add(id, ti);
                alive[id] = {ti, step};
            }
        }
        const Ranges got = walk_once(walk, m, targets);
        for (const auto& [id, range] : got) {
            const auto it = alive.find(id);
            assert(it != alive.end() && it->second.first != kNoRange && "only living ones of a template with a range");
            assert(range == (it->second.first == kFar ? 300.0f : 150.0f));
        }
        for (const auto& [id, what] : alive)
            assert((what.first == kNoRange || step - what.second < 15 || got.contains(id)) && "found by its 16th step, and kept");
    }
    assert(moved > 500);
}

int main() {
    test_template_map_layout_guards_and_step_trace();
    test_layout_and_scalar_avx2_parity_with_hysteresis();
    test_adaptive_factor_hot_point_and_multi_player();
    test_entity_id_reuse_and_hosted_isolation();
    test_layers_unload_hotreload_registry_large_and_readback();
    test_concurrent_workers_tsan();
    test_concurrent_writers_and_readers_tsan();
    test_player_join_leave_over16_destroyed_and_partial_hook_fail();
    test_snapshot_edge_cases_reclamation_and_no_false_miss_tsan();
    test_walk_reads_a_part_each_step();
    test_walk_finds_new_ones_and_drops_gone_ones();
    test_walk_starts_over_with_another_map();
    test_walk_finds_one_that_moved_back();
    test_walk_against_the_whole_map();
    bench_one_creature_16_players();
    bench_fifty_creatures_16_players();
    std::printf("relevance_range_test: PASS\n");
    return 0;
}
