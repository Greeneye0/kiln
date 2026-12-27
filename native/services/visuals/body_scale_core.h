// SPDX-License-Identifier: MIT
// gate: binder visuals (body shapes' game-free part: the owners' row table, and UiOffsets bytes scaled through the pointer body_scale.cpp's client program hands it)
// kiln.visuals body shapes (char-1b-body): the pure part, host-tested (tests/body_scale_test.cpp).
//  - Table: the published entity -> factors map the client draw stages read on any thread, lock-free. Two fixed
//    open-addressing tables; the writer fills the one nobody reads and flips. A reader announces itself on a table
//    before reading it and checks the table is still the live one, so the writer never rewrites a table under a reader.
//  - Owners: each owner's rows (KilnVisualsBodyShape), the newest row of any owner wins per entity. Writers serialise on
//    a mutex; every change republishes the whole table (at most kMaxRows entities, calls are rare).
//  - drawn_scale: the RenderTransform scale the stage writes: the one scale the game draws the entity at, times the
//    height, on all three axes (the game draws a model at one scale: a separate width is the bone layer's to draw).
//  - Labels: one entity's UiOffsets copy scaled by the labels factor from the game's own values, remembered per entity so
//    the game's values come back when the factor returns to 1, and taken again when the game sets the entity anew.
#pragma once
#include "../owner_retire.h"
#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <map>
#include <mutex>
#include <thread>
#include <unordered_map>
#include <vector>

#include "body_factor.h"
#include "kiln_api.h"
#include "services/kiln_visuals.h"

namespace kbody {

struct Factors {
    float height = 1.f, width = 1.f, labels = 1.f;
};

inline bool valid(float f) { return std::isfinite(f) && f > 0.f; }
inline bool unit(const Factors& f) { return f.height == 1.f && f.width == 1.f && f.labels == 1.f; }
// Drawn at the game's size: the drawn scale takes only the height (drawn_scale below).
inline bool unit_drawn(const Factors& f) { return f.height == 1.f; }

// kiln-game-value: not a game value: Kiln's own table sizes (entities with a body shape on one client; a power of two
// twice that for open addressing)
constexpr uint32_t kMaxRows = 1024;
constexpr uint32_t kCap = 2048;
// kiln-game-value: not a game value: player character ids (kiln.build, kiln.players and creature attachments use 1..1023)
constexpr uint32_t kMaxPlayerEntity = 1023;

inline uint32_t hash(uint32_t e) {
    e ^= e >> 16;
    e *= 0x7feb352du;
    e ^= e >> 15;
    return e;
}

// The published map. Readers: any thread, lock-free (find, live, version). Writer: publish, one at a time (Owners holds
// its mutex around it).
class Table {
public:
    struct Entry {
        uint32_t entity;
        Factors f;
    };

    // An entry with entity 0, or more than kMaxRows entries, is the caller's bug: publish refuses them (false, nothing
    // changes).
    bool publish(const std::vector<Entry>& rows) {
        if (rows.size() > kMaxRows) return false;
        for (const Entry& r : rows)
            if (!r.entity) return false;
        const uint32_t target = 1u - active_.load();
        // Wait out readers that announced themselves on the table about to be rewritten (each reads one probe chain).
        while (readers_[target].load() != 0) std::this_thread::yield();
        Slots& s = tables_[target];
        std::memset(s.key, 0, sizeof s.key);
        uint32_t nonplayer = 0;
        for (const Entry& r : rows) {
            uint32_t i = hash(r.entity) & (kCap - 1);
            while (s.key[i] && s.key[i] != r.entity) i = (i + 1) & (kCap - 1);
            s.key[i] = r.entity;
            s.f[i] = r.f;
            if (r.entity > kMaxPlayerEntity) ++nonplayer;
        }
        s.count = static_cast<uint32_t>(rows.size());
        // The quick checks (live, may_hold) never hide a row of the table being published: a count goes up before the
        // flip and down after it (one writer at a time, so the read and the store are one step).
        if (s.count > live_.load()) live_.store(s.count);
        if (nonplayer > nonplayer_.load()) nonplayer_.store(nonplayer);
        active_.store(target);
        live_.store(s.count);
        nonplayer_.store(nonplayer);
        version_.fetch_add(1);
        return true;
    }

    // The draw stage's skip, before find (it runs for every entity the render transform programs draw): false when
    // `entity` cannot have a row (0, no rows at all, or a non-player id while every row is a player's), so the common
    // case costs two loads and no shared-counter write. True only means "look it up".
    bool may_hold(uint32_t entity) const {
        return entity && live_.load() && (entity <= kMaxPlayerEntity || nonplayer_.load());
    }

    // The factors of `entity`, or false (the game's own size).
    bool find(uint32_t entity, Factors* out) const {
        if (!entity) return false;
        for (;;) {
            const uint32_t t = active_.load();
            readers_[t].fetch_add(1);
            if (active_.load() != t) {  // flipped meanwhile: the writer may be rewriting t now
                readers_[t].fetch_sub(1);
                continue;
            }
            const Slots& s = tables_[t];
            bool hit = false;
            if (s.count) {
                uint32_t i = hash(entity) & (kCap - 1);
                for (uint32_t n = 0; n < kCap && s.key[i]; ++n, i = (i + 1) & (kCap - 1)) {
                    if (s.key[i] == entity) {
                        *out = s.f[i];
                        hit = true;
                        break;
                    }
                }
            }
            readers_[t].fetch_sub(1);
            return hit;
        }
    }

    uint32_t live() const { return live_.load(std::memory_order_relaxed); }
    uint32_t nonplayer() const { return nonplayer_.load(std::memory_order_relaxed); }
    uint64_t version() const { return version_.load(); }

private:
    struct Slots {
        uint32_t key[kCap] = {};
        Factors f[kCap];
        uint32_t count = 0;
    };
    Slots tables_[2];
    std::atomic<uint32_t> active_{0};
    mutable std::atomic<uint32_t> readers_[2] = {0, 0};
    std::atomic<uint32_t> live_{0}, nonplayer_{0};
    std::atomic<uint64_t> version_{0};
};

// Each owner's rows; the newest row of any owner wins per entity.
class Owners {
public:
    explicit Owners(Table& table) : table_(table) {}

    // body_shapes: all or nothing. KILN_VISUALS_BODY_REPLACE drops the owner's rows first.
    KilnResult apply(KilnOwner owner, const KilnVisualsBodyShape* rows, uint32_t count, uint32_t row_size, uint32_t flags) {
        if (!owner || (count && !rows) || (count && row_size < sizeof(KilnVisualsBodyShape)) ||
            (flags & ~KILN_VISUALS_BODY_REPLACE) || count > kMaxRows)
            return KILN_ERR_INVALID_ARGUMENT;
        std::vector<KilnVisualsBodyShape> in(count);
        for (uint32_t i = 0; i < count; ++i) {
            std::memcpy(&in[i], reinterpret_cast<const uint8_t*>(rows) + static_cast<size_t>(i) * row_size, sizeof in[i]);
            const KilnVisualsBodyShape& r = in[i];
            if (!r.entity_id || !valid(r.height) || !valid(r.width) || !valid(r.labels)) return KILN_ERR_INVALID_ARGUMENT;
        }
        std::lock_guard lock(mu_);
        if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
        auto mine = owners_[owner];  // a copy: refused calls leave the owner as it was
        if (flags & KILN_VISUALS_BODY_REPLACE) mine.clear();
        for (const KilnVisualsBodyShape& r : in) {
            const Factors f{spatial_factor(r.height), r.width, spatial_factor(r.labels)};
            if (unit(f)) mine.erase(r.entity_id);
            else mine[r.entity_id] = Row{f, ++seq_};
        }
        auto saved = std::move(owners_[owner]);
        owners_[owner] = std::move(mine);
        if (owners_[owner].empty()) owners_.erase(owner);
        if (!publish_locked()) {  // more entities than the table holds: undo
            if (saved.empty()) owners_.erase(owner);
            else owners_[owner] = std::move(saved);
            return KILN_ERR_INVALID_ARGUMENT;
        }
        return KILN_OK;
    }

    void clear_owner(KilnOwner owner) {
        std::lock_guard lock(mu_);
        if (owners_.erase(owner)) publish_locked();
    }

    void clear_all() {
        std::lock_guard lock(mu_);
        owners_.clear();
        publish_locked();
    }

    size_t rows(KilnOwner owner) const {
        std::lock_guard lock(mu_);
        const auto it = owners_.find(owner);
        return it == owners_.end() ? 0 : it->second.size();
    }

private:
    struct Row {
        Factors f;
        uint64_t seq;
    };

    bool publish_locked() {
        std::unordered_map<uint32_t, Row> best;
        for (const auto& [owner, mine] : owners_) {
            (void)owner;
            for (const auto& [entity, row] : mine) {
                auto [it, fresh] = best.try_emplace(entity, row);
                if (!fresh && row.seq > it->second.seq) it->second = row;
            }
        }
        std::vector<Table::Entry> out;
        out.reserve(best.size());
        for (const auto& [entity, row] : best) out.push_back({entity, row.f});
        return table_.publish(out);
    }

    Table& table_;
    mutable std::mutex mu_;
    std::map<KilnOwner, std::unordered_map<uint32_t, Row>> owners_;
    uint64_t seq_ = 0;
};

// The game draws a model at ONE scale (bug-body-scale-3319; docs/re/character-editor-body.md 3.1, read on C 27410447):
// the render scene copies the entity's whole RenderTransform into the instance (0x118b60), but the GPU upload
// (0x117856..0x11790c) packs keen::RenderInstanceData with the position, then a single float scale (+0xc), then the
// orientation (+0x10): the largest axis when the three agree within 0.1 % (the uniform test 0xf9d960), else the largest
// magnitude. The slot matrices that held items, shields, torches and back items hang on (update_animation_graph_slots_2
// through body/RenderTransformMatrix 0xfa29b0) take all three axes. An uneven RenderTransform scale therefore draws the
// body at its largest axis while the hands' slots sit at the per-axis size: a Width other than the Height left the body
// as it was and moved only the held sword (requiredfield, 0.2.0-dev.33.19).
inline bool game_uniform(const float s[3]) {
    const float hi = std::max(s[0], std::max(s[1], s[2])), lo = std::min(s[0], std::min(s[1], s[2]));
    return std::max(std::max(std::fabs(hi), std::fabs(lo)) * 0.001f, 0.001f) >= std::fabs(lo - hi);
}
// The one scale the game draws a model with this RenderTransform scale at.
inline float game_drawn_scale(const float s[3]) {
    if (game_uniform(s)) return std::max(s[0], std::max(s[1], s[2]));
    return std::max(std::fabs(s[0]), std::max(std::fabs(s[1]), std::fabs(s[2])));
}

// The RenderTransform scale for a drawn shape: the scale the game would draw the entity at, times the height, on all
// three axes, so the drawn body and every slot attachment agree. The width is not part of it (the game has no per-axis
// model scale): body proportions draw it as the thickness of the bones, in the pose (bone_layer.cpp). Set, not
// multiplied, so a step whose RenderTransform the game did not rewrite never compounds.
inline void drawn_scale(const float current[3], const Factors& f, float out[3]) {
    const float s = game_drawn_scale(current) * f.height;
    if (!spatial_length(s)) {
        std::copy_n(current, 3, out);
        return;
    }
    out[0] = out[1] = out[2] = s;
}

// A row whose width is not its height: only body proportions draw that (where they are off, said once in kiln.log).
inline bool width_differs(const Factors& f) { return f.width != f.height; }

// ---- labels: keen::ecs::UiOffsets (healthBarOffset, interactionPromptOffset; each keen::ecs::Offset has localOffset and
// worldOffset, float3 each) ----
// kiln-game-value: not a game value: the largest UiOffsets Kiln keeps a copy of (the reflection gives 80 on 27410447)
constexpr uint32_t kLabelMax = 128;

struct LabelLayout {
    uint32_t size = 0;    // UiOffsets' reflected size
    uint32_t vec[4] = {};  // the four float3 offsets inside it
    bool ok = false;
};

inline bool label_layout(uint32_t size, const uint32_t vec[4], LabelLayout* out) {
    LabelLayout l;
    if (!size || size > kLabelMax) return false;
    for (int i = 0; i < 4; ++i) {
        if (vec[i] + 12 > size) return false;
        l.vec[i] = vec[i];
    }
    l.size = size;
    l.ok = true;
    *out = l;
    return true;
}

inline void scale_labels(const uint8_t* orig, uint8_t* out, const LabelLayout& l, float factor) {
    std::memcpy(out, orig, l.size);
    for (uint32_t v : l.vec) {
        float x[3];
        std::memcpy(x, orig + v, sizeof x);
        for (float& c : x) {
            if (c == 0.f) continue;
            c *= factor;
            if (!spatial_length(c)) {
                std::memcpy(out, orig, l.size);
                return;
            }
        }
        std::memcpy(out + v, x, sizeof x);
    }
}

enum class LabelDone { None, Wrote, Restored, Retaken };

// The entities whose UiOffsets Kiln changed: the game's values and what Kiln wrote. Not thread-safe: the caller locks
// (the label program's slices may run on several workers).
class LabelMemos {
public:
    // One entity during a pass: `cur` is its UiOffsets (l.size bytes, writable), `factor` its labels factor (1: none).
    LabelDone visit(uint32_t entity, uint8_t* cur, const LabelLayout& l, float factor, uint64_t pass) {
        auto it = memos_.find(entity);
        if (it == memos_.end()) {
            if (factor == 1.f || memos_.size() >= kMaxRows) return LabelDone::None;
            Memo m;
            std::memcpy(m.orig.data(), cur, l.size);
            scale_labels(m.orig.data(), cur, l, factor);
            std::memcpy(m.written.data(), cur, l.size);
            m.seen = pass;
            memos_.emplace(entity, m);
            return LabelDone::Wrote;
        }
        Memo& m = it->second;
        m.seen = pass;
        const bool ours = std::memcmp(cur, m.written.data(), l.size) == 0;
        if (!ours) std::memcpy(m.orig.data(), cur, l.size);  // the game set it anew (the entity came again)
        if (factor == 1.f) {
            if (ours) std::memcpy(cur, m.orig.data(), l.size);
            memos_.erase(it);
            return ours ? LabelDone::Restored : LabelDone::None;
        }
        uint8_t want[kLabelMax];
        scale_labels(m.orig.data(), want, l, factor);
        if (std::memcmp(want, cur, l.size) != 0) std::memcpy(cur, want, l.size);
        std::memcpy(m.written.data(), cur, l.size);
        return ours ? LabelDone::Wrote : LabelDone::Retaken;
    }

    // After a whole pass: entities it did not see are gone (their memos go with them).
    size_t prune(uint64_t pass) {
        size_t n = 0;
        for (auto it = memos_.begin(); it != memos_.end();) {
            if (it->second.seen != pass) {
                it = memos_.erase(it);
                ++n;
            } else {
                ++it;
            }
        }
        return n;
    }

    void clear() { memos_.clear(); }
    size_t size() const { return memos_.size(); }

private:
    struct Memo {
        std::array<uint8_t, kLabelMax> orig{}, written{};
        uint64_t seen = 0;
    };
    std::unordered_map<uint32_t, Memo> memos_;
};

// The client Pre's choice of label passes: a pass when the table changed since the last pass that ran, and every
// `every` steps while anything is scaled (entities that came into view get their labels then).
class PassPlan {
public:
    // Pre, main thread. ran: the previous pass's update ran in its step. Returns the pass id for this step (0: none).
    uint64_t next(uint64_t step, uint64_t version, bool anything, bool ran, uint64_t every) {
        if (pending_ && ran) clean_ = pending_version_;
        pending_ = 0;
        const bool changed = version != clean_;
        if (!changed && !(anything && every && step % every == 0)) return 0;
        pending_ = ++id_;
        pending_version_ = version;
        return pending_;
    }
    uint64_t pending() const { return pending_; }
    void reset() {
        pending_ = 0;
        clean_ = 0;
        pending_version_ = 0;
    }

private:
    uint64_t id_ = 0, pending_ = 0, clean_ = 0, pending_version_ = 0;
};

}  // namespace kbody
