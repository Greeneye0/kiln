// SPDX-License-Identifier: MIT
// Host tests for Point 3: harvest-swing state assistance (MineOre for pickaxe, Grounded for axe)
// and synchronous + post-step sequence drop detection (sequence_assist.h).
#include <cassert>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <map>
#include <utility>
#include <vector>

#include "kiln_api.h"
#include "services/kiln_abilities.h"
#include "services/kiln_creatures.h"
#include "services/kiln_types.h"
#include "sequence_assist.h"

static int g_fail = 0;
#define CHECK(c) do { if (!(c)) { ++g_fail; std::printf("FAIL line %d: %s\n", __LINE__, #c); } } while (0)

namespace {

// Build a synthetic ActorSequenceResource blob with given sub-sequence (required, forbidden) pairs.
std::vector<uint8_t> make_seq_blob(const std::vector<std::pair<uint64_t, uint64_t>>& reqs) {
    const size_t header = 0x18;
    const size_t sub_size = 72;
    std::vector<uint8_t> b(header + reqs.size() * sub_size, 0);
    const int32_t rel = static_cast<int32_t>(header - 0x10);
    const uint32_t count = static_cast<uint32_t>(reqs.size());
    std::memcpy(b.data() + 0x10, &rel, 4);
    std::memcpy(b.data() + 0x14, &count, 4);
    for (size_t i = 0; i < reqs.size(); ++i) {
        uint8_t* sub = b.data() + header + i * sub_size;
        std::memcpy(sub + 0x20, &reqs[i].first, 8);
        std::memcpy(sub + 0x28, &reqs[i].second, 8);
    }
    return b;
}

kab::assist::Layout make_layout() {
    kab::assist::Layout L;
    L.subs_off = 0x10;
    L.sub_elem = 72;
    L.req_off = 0x20;
    L.forb_off = 0x28;
    L.actor_state = 0xBF8;
    L.actor_set_mask = 0xBD0;
    L.actor_unset_mask = 0xBD8;
    L.actor_play = 0x1B1;
    L.actor_seq = 0xC08;
    L.actor_time = 0xC10;
    L.pending_seq = 0x08;
    L.pending_time = 0x10;
    L.min_actor = 0xC20;
    L.min_ai = 0x180;
    L.dead_bit = 7;
    L.grounded_bit = 0;
    return L;
}

struct FakeWorld {
    std::map<uint32_t, std::vector<uint8_t>> actors;
    std::map<uint32_t, std::vector<uint8_t>> inputs;
    std::vector<std::tuple<uint32_t, uint32_t, uint32_t>> anim_calls;  // (entity, state_id, flags)
    int actor_reads = 0;

    void add_entity(uint32_t e, uint64_t state = 0) {
        std::vector<uint8_t> a(0xC20, 0);
        std::memcpy(a.data() + 0xBF8, &state, 8);
        actors[e] = std::move(a);
        inputs[e] = std::vector<uint8_t>(0x1C8, 0);
    }

    uint64_t state(uint32_t e) {
        uint64_t s = 0;
        std::memcpy(&s, actors[e].data() + 0xBF8, 8);
        return s;
    }

    void set_running(uint32_t e, uint32_t seq, int64_t t, uint8_t play = 1) {
        std::memcpy(actors[e].data() + 0xC08, &seq, 4);
        std::memcpy(actors[e].data() + 0xC10, &t, 8);
        actors[e][0x1B1] = play;
    }

    void set_pending(uint32_t e, uint32_t seq, int64_t t) {
        std::memcpy(inputs[e].data() + 0x08, &seq, 4);
        std::memcpy(inputs[e].data() + 0x10, &t, 8);
    }

    kab::assist::WorldOps ops() {
        kab::assist::WorldOps w;
        w.actor_comp = [this](uint32_t e, uint64_t* sz) -> uint8_t* {
            ++actor_reads;
            auto it = actors.find(e);
            if (it == actors.end()) return nullptr;
            if (sz) *sz = it->second.size();
            return it->second.data();
        };
        w.input_comp = [this](uint32_t e, uint64_t* sz) -> uint8_t* {
            auto it = inputs.find(e);
            if (it == inputs.end()) return nullptr;
            if (sz) *sz = it->second.size();
            return it->second.data();
        };
        w.read = [](const void* p, void* out, size_t n) { std::memcpy(out, p, n); return true; };
        w.write = [](void* p, const void* in, size_t n) { std::memcpy(p, in, n); return true; };
        w.anim_state_set = [this](uint32_t e, uint32_t state_id, uint32_t flags) {
            anim_calls.emplace_back(e, state_id, flags);
            return true;
        };
        return w;
    }
};

void test_idle_zero_overhead() {
    auto L = make_layout();
    FakeWorld fw;
    fw.add_entity(10, 0);
    kab::assist::Tracker tr;
    tr.pre(fw.ops(), L, 100);
    tr.pre(fw.ops(), L, 101);
    CHECK(fw.actor_reads == 0);
    CHECK(fw.anim_calls.empty());
}

void test_requirements_sync() {
    auto L = make_layout();
    // Sub 0 requires Grounded (bit 0), forbids Dead (bit 7)
    auto blob = make_seq_blob({{1ull << 0, 1ull << 7}});
    std::vector<kab::assist::SubReq> subs;
    CHECK(kab::assist::parse_requirements(blob.data(), blob.size(), L, &subs));
    CHECK(subs.size() == 1 && subs[0].required == 1ull && subs[0].forbidden == (1ull << 7));

    uint64_t miss = 0, forb = 0;
    CHECK(!kab::assist::check_requirements(subs, 0, &miss, &forb));
    CHECK(miss == 1ull && forb == 0);

    CHECK(kab::assist::check_requirements(subs, 1ull, &miss, &forb));
    CHECK(miss == 0 && forb == 0);

    CHECK(!kab::assist::check_requirements(subs, 1ull | (1ull << 7), &miss, &forb));
    CHECK(miss == 0 && forb == (1ull << 7));

    // Multi-sub: passes if ANY sub matches
    auto multi = make_seq_blob({{1ull << 0, 0}, {1ull << 1, 0}});
    CHECK(kab::assist::parse_requirements(multi.data(), multi.size(), L, &subs));
    CHECK(kab::assist::check_requirements(subs, 1ull << 1, &miss, &forb));
    CHECK(!kab::assist::check_requirements(subs, 0, &miss, &forb));
}

void test_axe_grounded_assist() {
    auto L = make_layout();
    FakeWorld fw;
    constexpr uint32_t kVillager = 42, kPlayer = 7;
    fw.add_entity(kVillager, 0);        // villager: Grounded bit 0 is NOT set
    fw.add_entity(kPlayer, 0);          // player: Grounded bit 0 is NOT set

    kab::assist::Tracker tr;
    auto axe_reqs = std::vector<kab::assist::SubReq>{{1ull << 0, 0}};

    // Player lacking Grounded does NOT get fake Grounded
    uint64_t miss = 0, forb = 0;
    CHECK(!kab::assist::can_start_with_assist(kab::assist::kSeqAxeChop1, true, axe_reqs, 0, L, &miss, &forb));
    CHECK(miss == 1ull);

    // Non-player villager lacking Grounded DOES pass requirement check for Mine_Chop_Tree_Interaction1
    CHECK(kab::assist::can_start_with_assist(kab::assist::kSeqAxeChop1, false, axe_reqs, 0, L, &miss, &forb));
    // ...but NOT if also Dead / forbidden
    auto axe_dead = std::vector<kab::assist::SubReq>{{1ull << 0, 1ull << 7}};
    CHECK(!kab::assist::can_start_with_assist(kab::assist::kSeqAxeChop1, false, axe_dead, 1ull << 7, L, &miss, &forb));

    // Non-axe sequence requiring Grounded fails on villager!
    CHECK(!kab::assist::can_start_with_assist(0x11223344u, false, axe_reqs, 0, L, &miss, &forb));

    // Trigger axe swing on villager: Grounded bit OR'd in
    const int64_t t0 = 1000;
    tr.on_triggered(fw.ops(), L, kVillager, kab::assist::kSeqAxeChop1, t0, /*is_player=*/false, 10);
    fw.set_pending(kVillager, kab::assist::kSeqAxeChop1, t0);
    CHECK((fw.state(kVillager) & 1ull) == 1ull);

    // Step 1: actor_simulation_start starts the sequence and clears pending
    fw.set_pending(kVillager, 0, 0);
    fw.set_running(kVillager, kab::assist::kSeqAxeChop1, t0, 1);
    // Simulate game clearing Grounded during tick
    uint64_t cleared = 0;
    std::memcpy(fw.actors[kVillager].data() + 0xBF8, &cleared, 8);
    tr.pre(fw.ops(), L, 11);
    // Still running -> Grounded re-asserted; last play = Started
    CHECK((fw.state(kVillager) & 1ull) == 1ull);
    KilnSequenceOutcome last{};
    last.size = sizeof last;
    CHECK(tr.last_play(kVillager, &last) && last.outcome == KILN_SEQ_OUTCOME_STARTED);

    // Step 2: sequence finishes -> Grounded bit cleared because Kiln added it
    fw.set_running(kVillager, 0, t0, 0);
    tr.pre(fw.ops(), L, 12);
    CHECK((fw.state(kVillager) & 1ull) == 0ull);

    // If villager ALREADY had Grounded set, Kiln must NOT clear it afterward
    fw.add_entity(kVillager, 1ull);
    const int64_t t1 = 2000;
    tr.on_triggered(fw.ops(), L, kVillager, kab::assist::kSeqAxeChop1, t1, false, 20);
    fw.set_pending(kVillager, 0, 0);
    fw.set_running(kVillager, kab::assist::kSeqAxeChop1, t1, 1);
    tr.pre(fw.ops(), L, 21);
    fw.set_running(kVillager, 0, t1, 0);
    tr.pre(fw.ops(), L, 22);
    CHECK((fw.state(kVillager) & 1ull) == 1ull);
}

void test_pickaxe_mineore_assist() {
    auto L = make_layout();
    FakeWorld fw;
    constexpr uint32_t kVillager = 43, kPlayer = 8;
    fw.add_entity(kVillager, 0);
    fw.add_entity(kPlayer, 0);

    kab::assist::Tracker tr;
    // Player does NOT get MineOre hold
    tr.on_triggered(fw.ops(), L, kPlayer, kab::assist::kSeqPickaxeMine, 1000, /*is_player=*/true, 10);
    CHECK(fw.anim_calls.empty());

    // Villager gets MineOre with RETRIGGER
    tr.on_triggered(fw.ops(), L, kVillager, kab::assist::kSeqPickaxeMine, 1000, /*is_player=*/false, 10);
    CHECK(fw.anim_calls.size() == 1);
    CHECK(std::get<0>(fw.anim_calls[0]) == kVillager);
    CHECK(std::get<1>(fw.anim_calls[0]) == kab::assist::kAnimStateMineOre);
    CHECK(std::get<2>(fw.anim_calls[0]) == KILN_ANIM_STATE_RETRIGGER);

    // Step 1: running -> still held
    fw.set_pending(kVillager, 0, 0);
    fw.set_running(kVillager, kab::assist::kSeqPickaxeMine, 1000, 1);
    tr.pre(fw.ops(), L, 11);
    CHECK(fw.anim_calls.size() == 1);

    // Step 2: sequence ends -> MineOre released (state_id 0)
    fw.set_running(kVillager, 0, 1000, 0);
    tr.pre(fw.ops(), L, 12);
    CHECK(fw.anim_calls.size() == 2);
    CHECK(std::get<0>(fw.anim_calls[1]) == kVillager);
    CHECK(std::get<1>(fw.anim_calls[1]) == 0u);

    // Mine_Chop_Tree_Interaction3 gets neither Grounded nor MineOre
    fw.anim_calls.clear();
    tr.on_triggered(fw.ops(), L, kVillager, 0x3790059cu, 3000, false, 30);
    CHECK(fw.anim_calls.empty());
    CHECK((fw.state(kVillager) & 1ull) == 0ull);
}

void test_post_step_drop_detection() {
    auto L = make_layout();
    FakeWorld fw;
    constexpr uint32_t kV = 50;
    fw.add_entity(kV, 0);
    kab::assist::Tracker tr;

    // 1. Dropped on step 1 (trigger cleared, Actor.sequenceRuntimeId did not change)
    tr.on_triggered(fw.ops(), L, kV, kab::assist::kSeqPickaxeMine, 5000, false, 50);
    fw.set_pending(kV, 0, 0);        // game cleared triggerContext
    fw.set_running(kV, 0, 1234, 0);  // old triggerTime, never started ours
    tr.pre(fw.ops(), L, 51);
    KilnSequenceOutcome last{};
    last.size = sizeof last;
    CHECK(tr.last_play(kV, &last));
    CHECK(last.outcome == KILN_SEQ_OUTCOME_DROPPED && last.drop_reason == KILN_SEQ_DROP_CLEARED && last.steps == 1);
    // MineOre assist must have been released on drop!
    CHECK(fw.anim_calls.size() == 2 && std::get<1>(fw.anim_calls[1]) == 0u);
    KilnSequenceOutcome drained[8]{};
    for (auto& d : drained) d.size = sizeof d;
    uint32_t n = 0;
    CHECK(tr.drain_drops(drained, 8, &n) == KILN_OK && n == 1);
    CHECK(drained[0].entity == kV && drained[0].drop_reason == KILN_SEQ_DROP_CLEARED);
    // Drain again -> empty
    CHECK(tr.drain_drops(drained, 8, &n) == KILN_OK && n == 0);

    // 2. Replaced before starting
    tr.on_triggered(fw.ops(), L, kV, 0xaaaa0001u, 6000, false, 60);
    fw.set_pending(kV, 0xbbbb0002u, 6001);
    tr.pre(fw.ops(), L, 61);
    CHECK(tr.last_play(kV, &last) && last.outcome == KILN_SEQ_OUTCOME_DROPPED && last.drop_reason == KILN_SEQ_DROP_REPLACED);

    // 3. Timed out after 6 steps with pending untouched
    tr.on_triggered(fw.ops(), L, kV, 0xaaaa0003u, 7000, false, 70);
    fw.set_pending(kV, 0xaaaa0003u, 7000);
    for (int s = 1; s <= 5; ++s) {
        tr.pre(fw.ops(), L, 70 + s);
        CHECK(tr.last_play(kV, &last) && last.outcome == KILN_SEQ_OUTCOME_PENDING);
    }
    tr.pre(fw.ops(), L, 76);
    CHECK(tr.last_play(kV, &last) && last.outcome == KILN_SEQ_OUTCOME_DROPPED && last.drop_reason == KILN_SEQ_DROP_TIMED_OUT && last.steps == 6);

    // 4. 1-step sequence that started and ended in the same step (actor_seq == 0, actor_time == trigger_time) -> STARTED, NOT dropped!
    tr.on_triggered(fw.ops(), L, kV, 0xaaaa0004u, 8000, false, 80);
    fw.set_pending(kV, 0, 0);
    fw.set_running(kV, 0, 8000, 0);
    tr.pre(fw.ops(), L, 81);
    CHECK(tr.last_play(kV, &last) && last.outcome == KILN_SEQ_OUTCOME_STARTED);

    // 5. Entity disappears -> ENTITY_GONE
    tr.on_triggered(fw.ops(), L, kV, 0xaaaa0005u, 9000, false, 90);
    fw.actors.erase(kV);
    tr.pre(fw.ops(), L, 91);
    CHECK(tr.last_play(kV, &last) && last.outcome == KILN_SEQ_OUTCOME_DROPPED && last.drop_reason == KILN_SEQ_DROP_ENTITY_GONE);
}

void test_tracking_limits_and_faults() {
    using namespace kab::assist;
    auto L = make_layout();
    FakeWorld fw;
    Tracker tr;
    KilnSequenceOutcome last{};
    last.size = sizeof last;
    for (uint32_t i = 1; i <= 513; ++i) {
        fw.add_entity(i);
        tr.on_triggered(fw.ops(), L, i, kSeqAxeChop1, 1000, false, 10);
    }
    tr.pre(fw.ops(), L, 11);
    CHECK(fw.state(513) == 0);
    CHECK(tr.last_play(513, &last) && last.outcome == KILN_SEQ_OUTCOME_DROPPED);
    tr.clear();
    tr.on_triggered(fw.ops(), L, 1, kSeqPickaxeMine, 0, false, 12);
    tr.pre(fw.ops(), L, 13);
    CHECK(tr.last_play(1, &last) && last.outcome == KILN_SEQ_OUTCOME_DROPPED);
    CHECK(!tr.active());
    tr.on_triggered(fw.ops(), L, 2, kSeqAxeChop1, 1010, false, 14);
    auto fault = fw.ops();
    fault.read = [](const void*, void*, size_t) { return false; };
    tr.pre(fault, L, 15);
    tr.pre(fw.ops(), L, 16);
    CHECK(tr.last_play(2, &last) && last.outcome == KILN_SEQ_OUTCOME_DROPPED);
    CHECK(fw.state(2) == 0);
    CHECK(!tr.active());
    auto partial = L;
    partial.pending_time = -1;
    tr.on_triggered(fw.ops(), partial, 3, kSeqAxeChop1, 1030, false, 16);
    CHECK(!tr.active() && fw.state(3) == 0);
    partial = L;
    partial.min_actor = 8;
    CHECK(!partial.ok_grounded() && !partial.ok_watch() && !partial.ok_reqs());
    tr.clear();
    fw.add_entity(4);
    tr.on_triggered(fw.ops(), L, 4, kSeqAxeChop1, 2000, false, 20);
    fw.set_running(4, kSeqAxeChop1, 2000);
    tr.pre(fw.ops(), L, 21);
    uint64_t dead = 0x81;
    std::memcpy(fw.actors[4].data() + L.actor_state, &dead, 8);
    tr.pre(fw.ops(), L, 22);
    CHECK(!tr.active() && fw.state(4) == 0x80);
    tr.on_triggered(fw.ops(), L, 5, kSeqPickaxeMine, 2010, false, 23);
    // A new order replaces the swing on the actor before the next Pre.
    fw.set_running(5, kSeqPickaxeMine, 2010);
    tr.pre(fw.ops(), L, 24);
    fw.set_running(5, 777, 2020);
    tr.pre(fw.ops(), L, 25);
    CHECK(!tr.active() && std::get<1>(fw.anim_calls.back()) == 0);

    // A villager recalled in the same step may be given another sequence. A temporary
    // fault undoing Grounded must not let the next sequence inherit it permanently.
    tr.on_triggered(fw.ops(), L, 6, kSeqAxeChop2, 2020, false, 24);
    auto failed = fw.ops();
    failed.write = [](void*, const void*, size_t) { return false; };
    tr.on_triggered(failed, L, 6, 42, 2020, false, 24);
    fw.set_running(6, 42, 2020);
    tr.pre(fw.ops(), L, 25);
    CHECK(!tr.active() && fw.state(6) == 0);
    const int reads = fw.actor_reads;
    tr.pre(fw.ops(), L, 26);
    CHECK(fw.actor_reads == reads);
    tr.clear();
    CHECK(!tr.last_play(5, &last));
}

}  // namespace

int main() {
    static_assert(sizeof(KilnSequencePlay) == 48);
    static_assert(sizeof(KilnSequenceOutcome) == 56);
    static_assert(offsetof(KilnAbilitiesApi, sequence_play_ex) == 400);
    static_assert(offsetof(KilnAbilitiesApi, sequence_outcomes) == 408);
    static_assert(offsetof(KilnAbilitiesApi, sequence_last_play) == 416);
    static_assert(sizeof(KilnAbilitiesApi) == 424);
    test_idle_zero_overhead();
    test_requirements_sync();
    test_axe_grounded_assist();
    test_pickaxe_mineore_assist();
    test_post_step_drop_detection();
    test_tracking_limits_and_faults();
    if (g_fail) {
        std::printf("sequence_assist_test: %d FAIL\n", g_fail);
        return 1;
    }
    std::printf("sequence_assist_test: PASS\n");
    return 0;
}
