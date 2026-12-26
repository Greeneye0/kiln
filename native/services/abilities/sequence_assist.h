// SPDX-License-Identifier: MIT
// kiln.abilities (since 1.0): harvest-swing state assistance for villagers (Grounded for axe chop, MineOre for pickaxe
// mine), synchronous sub-sequence triggerRequirements checking, and post-step sequence drop detection.
// Portable (no Windows headers) so native/services/abilities/tests/sequence_assist_test.cpp runs it directly on host.
#pragma once
#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <deque>
#include <functional>
#include <unordered_map>
#include <vector>

#include "kiln_game_enum.hpp"
#include "sequence_layout.h"
#include "services/kiln_abilities.h"
#include "services/kiln_creatures.h"
#include "services/kiln_types.h"

namespace kab::assist {

// Harvest swings requiring temporary state assistance on non-player villagers:
// - Mine_Chop_Tree_Interaction1 (28897594-a5db-4198-920a-c361e6224a77): requires StateFlag::Grounded (bit 0)
// - Mine_Chop_Tree_Interaction2 (5251302c-9a56-4482-920e-a8e020335b43): requires StateFlag::Grounded (bit 0)
// - Mine_Terraforming_Ore_Interaction_StoneMining (4a4d7893-aa27-4be7-8972-dbf296cd59c3): needs MineOre (0x6390de69)
inline constexpr uint32_t kSeqAxeChop1 = 0x62e3ec63u;
inline constexpr uint32_t kSeqAxeChop2 = 0xc4567d9fu;
inline constexpr uint32_t kSeqPickaxeMine = 0x6bc5d8b1u;
inline constexpr uint32_t kAnimStateMineOre = 0x6390de69u;
inline constexpr uint32_t kMaxDropRing = 256;

inline constexpr uint32_t kDropTimeoutSteps = 6;

enum class HarvestKind : uint8_t {
    None = 0,
    Grounded = 1,
    MineOre = 2,
};

inline HarvestKind harvest_kind(uint32_t seq) {
    if (seq == kSeqAxeChop1 || seq == kSeqAxeChop2) return HarvestKind::Grounded;
    if (seq == kSeqPickaxeMine) return HarvestKind::MineOre;
    return HarvestKind::None;
}

struct SubReq {
    uint64_t required = 0;
    uint64_t forbidden = 0;
};

struct Layout {
    // ActorSequenceResource / ActorSubSequenceResource binary layout (resolved from kiln.types)
    int64_t subs_off = -1;
    uint32_t sub_elem = 0;
    int64_t req_off = -1;
    int64_t forb_off = -1;
    // ECS Actor / ActorInput runtime fields (resolved from kiln.types)
    int64_t actor_state = -1;
    int64_t actor_set_mask = -1;
    int64_t actor_unset_mask = -1;
    int64_t actor_play = -1;
    int64_t actor_seq = -1;
    int64_t actor_time = -1;
    int64_t pending_seq = -1;
    int64_t pending_time = -1;
    uint32_t min_actor = 0;
    uint32_t min_ai = 0;
    int dead_bit = -1;
    int grounded_bit = -1;

    bool fits(int64_t off, unsigned width) const {
        return off >= 0 && uint64_t(off) + width <= min_actor;
    }
    bool ok_reqs() const {
        return subs_off >= 0 && sub_elem >= 16 && req_off >= 0 && forb_off >= 0 &&
               uint64_t(req_off) + 8 <= sub_elem && uint64_t(forb_off) + 8 <= sub_elem && fits(actor_state, 8);
    }
    bool ok_watch() const {
        return fits(actor_seq, 4) && fits(actor_time, 8) && pending_seq >= 0 && pending_time >= 0 &&
               uint64_t(pending_seq) + 4 <= min_ai && uint64_t(pending_time) + 8 <= min_ai;
    }
    bool ok_grounded() const {
        return ok_watch() && fits(actor_play, 1) && fits(actor_state, 8) && grounded_bit >= 0 && grounded_bit < 64;
    }
    bool ok_effective_playback() const {
        return fits(actor_play, 1) && fits(actor_set_mask, 8) && fits(actor_unset_mask, 8);
    }
};

inline bool resolve(const KilnTypesApi* t, Layout* L) {
    *L = Layout{};
    if (!t || !t->type_enum) return false;
    auto id = sequence::identity(t);
    if (!id.ok()) return false;
    L->min_actor = id.minimum;
    L->actor_seq = id.seq;
    L->actor_time = id.time;
    sequence::field(t, "currentState", 8, id.minimum, &L->actor_state);
    sequence::field(t, "currentAction.playbackContext.state", 1, id.minimum, &L->actor_play);
    sequence::field(t, "currentAction.playbackContext.setStateMask", 8, id.minimum, &L->actor_set_mask);
    sequence::field(t, "currentAction.playbackContext.unsetStateMask", 8, id.minimum, &L->actor_unset_mask);
    uint32_t sz = 0;
    const KilnType* ft = nullptr;
    L->subs_off = use::field_path(t, "keen::actor::ActorSequenceResource", "subSequences", &sz, &ft);
    if (L->subs_off >= 0 && sz == 8 && ft) {
        KilnTypeInfo ti{}, ei{};
        if (use::strip(t, ft, &ti) && ti.kind == KILN_TYPE_BLOB_ARRAY && ti.inner && use::strip(t, ti.inner, &ei))
            L->sub_elem = ei.type_size;
    }
    L->req_off = use::field_path(t, "keen::actor::ActorSubSequenceResource", "triggerRequirements.requiredActorStates", &sz);
    if (sz != 8) L->req_off = -1;
    L->forb_off = use::field_path(t, "keen::actor::ActorSubSequenceResource", "triggerRequirements.forbiddenActorStates", &sz);
    if (sz != 8) L->forb_off = -1;

    L->min_ai = kiln::game_enum::type_size(t, "keen::ecs::ActorInput");
    L->pending_seq = use::field_path(t, "keen::ecs::ActorInput", "triggerContext.sequenceRuntimeId.sequenceId", &sz);
    if (sz != 4) L->pending_seq = -1;
    L->pending_time = use::field_path(t, "keen::ecs::ActorInput", "triggerContext.sequenceRuntimeId.triggerTime", &sz);
    if (sz != 8) L->pending_time = -1;
    const int64_t dead = use::enum_value(t, "keen::actor::StateFlag", "Dead");
    const int64_t grounded = use::enum_value(t, "keen::actor::StateFlag", "Grounded");
    if (dead >= 0 && dead < 64) L->dead_bit = static_cast<int>(dead);
    if (grounded >= 0 && grounded < 64) L->grounded_bit = static_cast<int>(grounded);

    return L->ok_watch();
}

inline bool parse_requirements(const uint8_t* blob, size_t len, const Layout& L, std::vector<SubReq>* out) {
    out->clear();
    if (!blob || !L.ok_reqs() || static_cast<size_t>(L.subs_off) + 8 > len) return false;
    int32_t rel = 0;
    uint32_t count = 0;
    std::memcpy(&rel, blob + L.subs_off, 4);
    std::memcpy(&count, blob + L.subs_off + 4, 4);
    if (count == 0) return true;
    if (count > 4096) return false;
    const int64_t base = L.subs_off + static_cast<int64_t>(rel);
    if (base < 0 || static_cast<uint64_t>(base) + static_cast<uint64_t>(count) * L.sub_elem > len) return false;
    out->resize(count);
    for (uint32_t i = 0; i < count; ++i) {
        const uint8_t* sub = blob + base + static_cast<size_t>(i) * L.sub_elem;
        std::memcpy(&(*out)[i].required, sub + L.req_off, 8);
        std::memcpy(&(*out)[i].forbidden, sub + L.forb_off, 8);
    }
    return true;
}

inline int popcount64(uint64_t x) {
    int c = 0;
    while (x) {
        x &= x - 1;
        ++c;
    }
    return c;
}

inline bool check_requirements(const std::vector<SubReq>& subs, uint64_t effective_state, uint64_t* out_missing,
                               uint64_t* out_forbidden) {
    if (out_missing) *out_missing = 0;
    if (out_forbidden) *out_forbidden = 0;
    if (subs.empty()) return true;
    int best_score = 1000;
    uint64_t best_miss = 0, best_forb = 0;
    for (const SubReq& s : subs) {
        const uint64_t miss = s.required & ~effective_state;
        const uint64_t forb = s.forbidden & effective_state;
        if (miss == 0 && forb == 0) return true;
        const int score = popcount64(miss) + popcount64(forb);
        if (score < best_score) {
            best_score = score;
            best_miss = miss;
            best_forb = forb;
        }
    }
    if (out_missing) *out_missing = best_miss;
    if (out_forbidden) *out_forbidden = best_forb;
    return false;
}

inline bool can_start_with_assist(uint32_t sequence, bool is_player, const std::vector<SubReq>& subs,
                                  uint64_t effective_state, const Layout& L, uint64_t* out_missing,
                                  uint64_t* out_forbidden) {
    uint64_t state = effective_state;
    if (!is_player && harvest_kind(sequence) == HarvestKind::Grounded && L.ok_grounded()) {
        state |= (1ull << L.grounded_bit);
    }
    return check_requirements(subs, state, out_missing, out_forbidden);
}

inline KilnResult check_play_request(KilnSequencePlay* r) {
    if (!r || r->size < sizeof(KilnSequencePlay)) return KILN_ERR_INVALID_ARGUMENT;
    r->status = KILN_ITEM_USE_STARTED;
    r->reserved = 0;
    r->trigger_time = 0;
    r->missing_states = 0;
    r->forbidden_states = 0;
    const uint32_t trigger = r->trigger & 0xffffu;
    const uint32_t tflags = r->trigger & ~0xffffu;
    if (!r->entity || !r->sequence ||
        (trigger != KILN_SEQUENCE_TRIGGER_EXTERNAL && trigger != KILN_SEQUENCE_TRIGGER_ABORT_OVERRIDE) ||
        (tflags & ~uint32_t{KILN_SEQUENCE_FLAG_HOLD}))
        return KILN_ERR_INVALID_ARGUMENT;
    return KILN_OK;
}

struct WorldOps {
    std::function<uint8_t*(uint32_t entity, uint64_t* size)> actor_comp;
    std::function<uint8_t*(uint32_t entity, uint64_t* size)> input_comp;
    std::function<bool(const void* src, void* dst, size_t n)> read;
    std::function<bool(void* dst, const void* src, size_t n)> write;
    std::function<bool(uint32_t entity, uint32_t state_id, uint32_t flags)> anim_state_set;
};

class Tracker {
    struct Play {
        KilnSequenceOutcome outcome{};
        HarvestKind held = HarvestKind::None;
        bool clear_ground = false;
        bool clear_mine = false;
    };
    std::unordered_map<KilnEntity, Play> playing_;
    std::unordered_map<KilnEntity, KilnSequenceOutcome> last_;
    std::deque<KilnSequenceOutcome> drops_;

    void finish(Play& p, uint32_t reason, uint64_t step) {
        auto& rec = p.outcome;
        rec.step = step;
        rec.outcome = reason ? KILN_SEQ_OUTCOME_DROPPED : KILN_SEQ_OUTCOME_STARTED;
        rec.drop_reason = reason;
        last_[rec.entity] = rec;
        if (reason) {
            if (drops_.size() >= kMaxDropRing) drops_.pop_front();
            drops_.push_back(rec);
        }
    }

    // Never keep an engine address between calls. MineOre is a layer owned by this service.
    static bool ground(const WorldOps& ops, const Layout& L, KilnEntity e, bool set) {
        uint64_t size = 0, state = 0;
        auto* a = ops.actor_comp(e, &size);
        if (!a || size < L.min_actor) return !set;
        if (!ops.read(a + L.actor_state, &state, 8)) return false;
        const uint64_t bit = 1ull << L.grounded_bit;
        if (bool(state & bit) == set) return !set; // never claim an existing bit
        state ^= bit;
        return ops.write(a + L.actor_state, &state, 8);
    }

    static bool cleanup(const WorldOps& ops, const Layout& L, Play& p) {
        const auto e = p.outcome.entity;
        if (p.clear_ground && ground(ops, L, e, false)) p.clear_ground = false;
        if (p.clear_mine && ops.anim_state_set(e, 0, 0)) p.clear_mine = false;
        return !p.clear_ground && !p.clear_mine;
    }

    static void release(Play& p) {
        if (p.held == HarvestKind::Grounded) p.clear_ground = true;
        if (p.held == HarvestKind::MineOre) p.clear_mine = true;
        p.held = HarvestKind::None;
    }

    bool advance(const WorldOps& ops, const Layout& L, Play& p, uint64_t step) {
        auto& rec = p.outcome;
        const bool pending = rec.outcome == KILN_SEQ_OUTCOME_PENDING;
        if (pending) ++rec.steps;
        uint64_t size = 0;
        auto* a = ops.actor_comp(rec.entity, &size);
        if (!a || size < L.min_actor) {
            if (pending) finish(p, KILN_SEQ_DROP_ENTITY_GONE, step);
            return false;
        }
        uint32_t seq = 0;
        int64_t time = 0;
        if (!ops.read(a + L.actor_seq, &seq, 4) || !ops.read(a + L.actor_time, &time, 8)) {
            if (pending) finish(p, KILN_SEQ_DROP_ENTITY_GONE, step);
            return false;
        }
        const bool ours = seq == rec.sequence && time == rec.trigger_time;
        if (pending) {
            // A one-step sequence can leave only its time. Two initial zeroes prove nothing.
            if (ours || (!seq && time && time == rec.trigger_time)) {
                finish(p, KILN_SEQ_DROP_NONE, step);
            } else {
                auto* ai = ops.input_comp(rec.entity, &size);
                uint32_t next = 0;
                int64_t when = 0;
                if (!ai || size < L.min_ai || !ops.read(ai + L.pending_seq, &next, 4) ||
                    !ops.read(ai + L.pending_time, &when, 8))
                    finish(p, KILN_SEQ_DROP_ENTITY_GONE, step);
                else if (!next) finish(p, KILN_SEQ_DROP_CLEARED, step);
                else if (next != rec.sequence || when != rec.trigger_time) finish(p, KILN_SEQ_DROP_REPLACED, step);
                else if (rec.steps >= kDropTimeoutSteps) finish(p, KILN_SEQ_DROP_TIMED_OUT, step);
                if (rec.outcome == KILN_SEQ_OUTCOME_DROPPED) return false;
            }
        }
        if (rec.outcome == KILN_SEQ_OUTCOME_DROPPED) return false;
        if (p.held == HarvestKind::None) return rec.outcome == KILN_SEQ_OUTCOME_PENDING;
        uint64_t state = 0;
        if (!ops.read(a + L.actor_state, &state, 8) || (L.dead_bit >= 0 && (state & (1ull << L.dead_bit)))) {
            if (rec.outcome == KILN_SEQ_OUTCOME_PENDING) finish(p, KILN_SEQ_DROP_CLEARED, step);
            return false;
        }
        uint8_t play = 0;
        if (rec.outcome == KILN_SEQ_OUTCOME_STARTED &&
            (!ours || !ops.read(a + L.actor_play, &play, 1) || !(play & 1))) return false;
        if (p.held == HarvestKind::Grounded && !(state & (1ull << L.grounded_bit)))
            ground(ops, L, rec.entity, true);
        return true;
    }

public:
    bool active() const { return !playing_.empty(); }
    bool pending() const {
        return !drops_.empty() || std::any_of(playing_.begin(), playing_.end(), [](const auto& e) {
            return e.second.outcome.outcome == KILN_SEQ_OUTCOME_PENDING;
        });
    }

    void on_triggered(const WorldOps& ops, const Layout& L, uint32_t entity, uint32_t sequence, int64_t trigger_time,
                      bool skip_harvest, uint64_t step) {
        if (!L.ok_watch()) return;
        auto [it, fresh] = playing_.try_emplace(entity);
        Play& p = it->second;
        if (!fresh) {
            if (p.outcome.outcome == KILN_SEQ_OUTCOME_PENDING) finish(p, KILN_SEQ_DROP_REPLACED, step);
            release(p);
            cleanup(ops, L, p);
        }
        p.outcome = {sizeof(KilnSequenceOutcome), entity, sequence, KILN_SEQ_OUTCOME_PENDING, 0, 0, trigger_time, step, {}};
        last_[entity] = p.outcome;
        if (skip_harvest || !L.fits(L.actor_play, 1) || !L.fits(L.actor_state, 8)) return;
        const auto kind = harvest_kind(sequence);
        if (kind == HarvestKind::Grounded && L.ok_grounded() && (p.clear_ground || ground(ops, L, entity, true))) {
            p.clear_ground = false;
            p.held = kind;
        }
        if (kind == HarvestKind::MineOre && ops.anim_state_set &&
            ops.anim_state_set(entity, kAnimStateMineOre, KILN_ANIM_STATE_RETRIGGER)) {
            p.clear_mine = false;
            p.held = kind;
        }
    }

    void pre(const WorldOps& ops, const Layout& L, uint64_t step) {
        for (auto it = playing_.begin(); it != playing_.end();) {
            auto& p = it->second;
            const bool keep = advance(ops, L, p, step);
            if (!keep) release(p);
            if (!cleanup(ops, L, p) || keep) ++it;
            else it = playing_.erase(it);
        }
    }

    KilnResult drain_drops(KilnSequenceOutcome* out, uint32_t cap, uint32_t* count) {
        if (!count || (cap && !out)) return KILN_ERR_INVALID_ARGUMENT;
        *count = static_cast<uint32_t>(std::min<size_t>(cap, drops_.size()));
        for (uint32_t i = 0; i < *count; ++i)
            if (out[i].size < sizeof(KilnSequenceOutcome)) return KILN_ERR_INVALID_ARGUMENT;
        for (uint32_t i = 0; i < *count; ++i) {
            out[i] = drops_.front();
            drops_.pop_front();
        }
        return KILN_OK;
    }

    bool last_play(KilnEntity entity, KilnSequenceOutcome* out) const {
        if (!out || out->size < sizeof(KilnSequenceOutcome)) return false;
        auto it = last_.find(entity);
        if (it == last_.end()) return false;
        *out = it->second;
        return true;
    }

    void clear() {
        playing_.clear();
        drops_.clear();
        last_.clear();
    }
};

}  // namespace kab::assist
