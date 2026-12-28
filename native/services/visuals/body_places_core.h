// SPDX-License-Identifier: MIT
// Wing mount geometry adapted from Air Time, wing.h, Copyright (c) 2026 Greeneye0 (licenses/AirTime-LICENSE.txt).
// Parts in mods' places (kiln.visuals, body_places.cpp): which models a character gets, when one is drawn and what changes
// from one step to the next. No game access here (tests/body_places_test.cpp runs it): the stage hands in what it read of
// the character and a `Game` that makes the calls.
//
// A place holds one part. A part is a set of variants of models (by the fits a character has), bound to the player's pose
// or to the pose of a mod's bone set. Kiln keeps one render instance per (character, place) and only calls the game for
// what changed since the last step, the transform excepted. An instance goes when its place is emptied, when the character
// was not met in a step, when its pose is replaced (a new one is made), and (without a call) with its world.
//
// Threads: set_defs, set_entity, retire and states from tick threads; step() only from the render stage, on the client
// world's thread and under the stage's lock. The lock of the table is never held across a call into the game.
#pragma once
#include <algorithm>
#include <array>
#include <atomic>
#include <bit>
#include <cstdint>
#include <cstring>
#include <map>
#include <memory>
#include <mutex>
#include <utility>
#include <vector>

#include "kiln_api.h"
#include "bone_layer_core.h"

namespace kpl {

// kiln-game-value: not a game value: the bit of Fit.Female in the game's blend mask (kiln.types keen::BlendShapeFlags)
constexpr uint32_t kFemale = 1u;
// PlacedPartDef flags (kiln_visuals.h KILN_VISUALS_PLACED_*).
constexpr uint32_t kNotFirstPerson = 1u, kHairGradient = 2u, kBeardGradient = 4u, kDefFlags = 7u;
constexpr uint32_t kAllHidden = 0xffffffffu;  // RenderEquipment's hide mask: the whole character
// kiln-game-value: kiln.types keen::ecs::RenderEquipment.modelHandles: 24 slots, checked on the running build
// (body_places.cpp resolve_layout); the hide masks hold one bit for each
constexpr uint32_t kSlots = 24;
// kiln-game-value: not a game value: Kiln's own table bounds (owners together)
constexpr size_t kMaxEntities = 1024, kMaxParts = 255, kMaxRegions = 255, kMaxDefs = 1 << 20, kMaxModels = 256;
// kiln-game-value: not a game value: after how many program steps a model that is still loading is said to be missing (it is
// waited for all the same: a far teleport can keep the game's loader busy for longer), how soon a full scene or a model that
// did not load is tried again, and the longest wait between two tries of a model (doubled each time). In steps in which the
// stage ran
constexpr uint64_t kLoadSteps = 600, kRetrySteps = 60, kMaxRetrySteps = 3840;
// kiln-game-value: not a game value: spread simultaneous failed loads across drawn steps, as for instance creation.
constexpr uint32_t kRetriesPerStep = 4;

// The numbers of kiln_visuals.h (KilnVisualsPlacedPartState.state): Kiln.PlacedPartState.
enum State : uint32_t { kDrawn = 0, kHidden = 1, kNotLoaded = 2, kNoPose = 3, kSceneFull = 4, kUnavailable = 5 };

struct Guid {
    uint64_t lo = 0, hi = 0;
    bool zero() const { return !lo && !hi; }
    friend bool operator==(const Guid& a, const Guid& b) { return a.lo == b.lo && a.hi == b.hi; }
    friend bool operator!=(const Guid& a, const Guid& b) { return !(a == b); }
    static Guid of(const uint8_t bytes[16]) {
        Guid g;
        std::memcpy(&g.lo, bytes, 8);
        std::memcpy(&g.hi, bytes + 8, 8);
        return g;
    }
    void put(uint8_t bytes[16]) const {
        std::memcpy(bytes, &lo, 8);
        std::memcpy(bytes + 8, &hi, 8);
    }
};

struct Variant {
    uint32_t fits = 0;
    Guid model;             // zero: the item's own table
    uint32_t bone_set = 0;  // 0: the player's bones
};

struct Def {
    uint32_t item = 0, place = 0, hidden_with = 0, hidden_by = 0, hidden_for = 0, flags = 0, hides = 0, adds_fits = 0;
    std::vector<Variant> models;
    std::vector<Guid> regions;
};

// WorldTransform as submitted to CreateInstance and InstanceSetTransforms. Position is 32.32.
struct Transform {
    int64_t xyz[3]{};
    kbc::Quat turn;
    kbc::Vec3 scale{1, 1, 1};
    uint32_t padding = 0;
};
// kiln-game-value: kiln.types keen::ecs::RenderTransform.transform, checked in resolve_layout for the running build
static_assert(sizeof(Transform) == 56 && offsetof(Transform, turn) == 24 && offsetof(Transform, scale) == 40);

struct Rigid {
    Guid model;
    uint32_t joint = 0;
    kbc::Vec3 offset;
    kbc::Quat turn;
    float scale = 1;
};

inline bool unit(const kbc::Quat& q) {
    return std::abs(q.x*q.x + q.y*q.y + q.z*q.z + q.w*q.w - 1.f) < 0.001f;
}

inline bool translate(Transform& at, kbc::Vec3 delta) {
    // kiln-game-value: record keen::WorldPosition: metres in 32.32 fixed point
    const double steps[] = {delta.x * 4294967296., delta.y * 4294967296., delta.z * 4294967296.};
    for (int i = 0; i < 3; ++i) {
        if (!(steps[i] >= -0x1p63 && steps[i] < 0x1p63)) return false;
        const auto n = static_cast<int64_t>(steps[i]);
        if ((n > 0 && at.xyz[i] > INT64_MAX - n) || (n < 0 && at.xyz[i] < INT64_MIN - n)) return false;
        at.xyz[i] += n;
    }
    return true;
}

// The model faces back along the rig. Keep the hands at the same pivot as a body turn, even on a banked glide.
inline bool turn_wing(const Transform& original, kbc::Quat turn, Transform& result) {
    if (!unit(original.turn) || !unit(turn)) return false;
    constexpr float height = 1.10f;  // kiln-game-value: not a game value: Air Time's chosen pivot in metres
    const auto q = original.turn;
    const auto up = kbl::rotate(q, {0, height, 0});
    const kbc::Vec3 arm{-up.x, height - up.y, -up.z};
    result = original;
    result.turn = kbc::normalized(kbc::mul(q, kbl::conj(turn)));
    const auto moved = kbl::rotate(result.turn, kbl::rotate(kbl::conj(q), arm));
    return translate(result, {moved.x - arm.x, moved.y - arm.y, moved.z - arm.z});
}

inline bool attach(Transform& at, const Rigid& r, const float* m) {
    if (!unit(at.turn) || !unit(r.turn)) return false;
    for (int axis = 0; axis < 3; ++axis) {
        const auto* a = m + axis * 4;
        const auto length = a[0]*a[0] + a[1]*a[1] + a[2]*a[2];
        if (!std::isfinite(length) || length <= 0) return false;
    }
    const auto axis = [&](int i) {
        return m[12+i] + r.offset.x*m[i] + r.offset.y*m[4+i] + r.offset.z*m[8+i];
    };
    const auto s = at.scale;
    if (!translate(at, kbl::rotate(at.turn, {s.x*axis(0), s.y*axis(1), s.z*axis(2)}))) return false;
    at.turn = kbc::normalized(kbc::mul(kbc::mul(at.turn, kbl::turn_of_axes(m)), r.turn));
    at.scale = {s.x*r.scale, s.y*r.scale, s.z*r.scale};
    return std::isfinite(at.scale.x) && std::isfinite(at.scale.y) && std::isfinite(at.scale.z);
}

// One part of one character, as the caller gave it (KilnVisualsPlacedPart).
struct Part {
    uint32_t place = 0, item = 0, flags = 0, color0 = 0, color1 = 0, color2 = 0;
    Rigid rigid{};
};

// The variant for a character: of those whose fits the character has all, the one with the most, then the one with Female,
// then the lowest number. Null when none fits.
inline const Variant* choose(const std::vector<Variant>& models, uint32_t blend) {
    const Variant* best = nullptr;
    for (const Variant& v : models) {
        if (v.fits & ~blend) continue;
        if (best) {
            const int mine = std::popcount(v.fits), theirs = std::popcount(best->fits);
            if (mine < theirs) continue;
            if (mine == theirs) {
                const bool f = (v.fits & kFemale) != 0, g = (best->fits & kFemale) != 0;
                if (f == g ? v.fits >= best->fits : g) continue;
            }
        }
        best = &v;
    }
    return best;
}

// What the stage read of one character in this step.
struct Character {
    uint32_t entity = 0;
    const void* transform = nullptr;  // RenderTransform
    bool teleport = false;
    bool own_first_person = false;
    uint32_t pose = 0;      // RenderEquipment's pose handle
    uint32_t hide = 0;      // the slots hidden for drawing (kAllHidden: all of the character)
    uint32_t raw_hide = 0;  // the slots the equipment hides; in both without what only the parts themselves hide
    uint32_t blend = 0;     // the fits the character has
    uint32_t handles[kSlots]{};
    uint32_t colors[3]{};  // the character's own skin, eyebrow and eye colour, as the game keeps them
    uint32_t hair_gradient = 0, beard_gradient = 0;
};

// Whether something the character wears covers a part (hiddenWith, hiddenBy and hiddenFor of BodyPartBlock). `others`: the
// slots its other parts hide; its own don't count, or a head that hides the game's could never go under a hood.
inline bool covered(const Def& d, const Character& c, uint32_t others = 0) {
    if ((c.raw_hide | others) & d.hidden_with) return true;
    for (uint32_t s = 0; s < kSlots; ++s) {
        if ((d.hidden_by >> s & 1u) && c.handles[s] && !(c.hide >> s & 1u)) return true;
    }
    return (c.blend & d.hidden_for) != 0;
}

// Whether a part is not drawn now (the rules of BodyPartBlock).
inline bool hidden(const Def& d, const Character& c, uint32_t others = 0) {
    return c.hide == kAllHidden || covered(d, c, others) || ((d.flags & kNotFirstPerson) && c.own_first_person);
}

// ---- the table: defs and the characters' lists, as the tick threads set them ----

struct PlanPart {
    Part part;
    std::shared_ptr<const Def> def;  // null: no def for the item (not loaded)
};
struct PlanEntity {
    uint32_t entity = 0;
    std::vector<PlanPart> parts;
    std::vector<Guid> regions;
    uint32_t hides = 0, fits = 0;  // the parts' `hides` and `adds_fits` together
    uint32_t hides_twice = 0;      // the slots more than one of them hides
    uint64_t sequence = 0;         // of the winning list, unchanged by a definition or another character
};
struct Plan {
    std::vector<PlanEntity> list;  // by entity
    const PlanEntity* find(uint32_t entity) const {
        const auto i = std::lower_bound(list.begin(), list.end(), entity,
                                        [](const PlanEntity& e, uint32_t v) { return e.entity < v; });
        return i != list.end() && i->entity == entity ? &*i : nullptr;
    }
};

class Table {
public:
    // Replaces the owner's defs (by item). Count 0 takes them all away.
    KilnResult set_defs(KilnOwner owner, std::vector<Def> defs) {
        if (!owner || defs.size() > kMaxDefs) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lock(mu_);
        size_t others = 0;
        for (const auto& [o, m] : defs_)
            if (o != owner) others += m.defs.size();
        if (others + defs.size() > kMaxDefs) return KILN_ERR_BUFFER_TOO_SMALL;
        if (defs.empty()) {
            defs_.erase(owner);
        } else {
            Owned& o = defs_[owner];
            o.seq = ++sequence_;
            o.defs.clear();
            for (Def& d : defs) o.defs[d.item] = std::make_shared<const Def>(std::move(d));
        }
        publish_locked();
        return KILN_OK;
    }

    // The whole list of one character for one owner. Nothing at all takes the owner's row away.
    KilnResult set_entity(KilnOwner owner, uint32_t entity, std::vector<Part> parts, std::vector<Guid> regions) {
        if (!owner || !entity || parts.size() > kMaxParts || regions.size() > kMaxRegions) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lock(mu_);
        if (parts.empty() && regions.empty()) {
            const auto e = rows_.find(entity);
            if (e == rows_.end() || !e->second.erase(owner)) return KILN_OK;
            if (e->second.empty()) rows_.erase(e);
        } else {
            if (rows_.size() >= kMaxEntities && !rows_.count(entity)) return KILN_ERR_BUFFER_TOO_SMALL;
            Listed& l = rows_[entity][owner];
            l.seq = ++sequence_;
            l.parts = std::move(parts);
            l.regions = std::move(regions);
        }
        publish_locked();
        return KILN_OK;
    }

    void retire(KilnOwner owner) {
        std::lock_guard lock(mu_);
        bool changed = defs_.erase(owner) != 0;
        for (auto e = rows_.begin(); e != rows_.end();) {
            changed |= e->second.erase(owner) != 0;
            e = e->second.empty() ? rows_.erase(e) : std::next(e);
        }
        if (changed) publish_locked();
    }

    void clear() {
        std::lock_guard lock(mu_);
        defs_.clear();
        rows_.clear();
        publish_locked();
    }

    bool wanted() const { return wanted_.load(std::memory_order_acquire); }
    // A part that hides body parts or raises fits: the equipment hook is needed.
    bool masks_wanted() const { return masks_.load(std::memory_order_acquire); }
    uint64_t version() const { return version_.load(std::memory_order_acquire); }

    std::shared_ptr<const Plan> plan() const {
        std::lock_guard lock(mu_);
        return plan_;
    }

    // The `hides` and `fits` of the parts of one character (the equipment hook, any thread). False when it has none.
    bool masks(uint32_t entity, uint32_t* hides, uint32_t* fits) const {
        if (!masks_wanted()) return false;
        const std::shared_ptr<const Plan> p = plan();
        const PlanEntity* e = p ? p->find(entity) : nullptr;
        if (!e || !(e->hides | e->fits)) return false;
        *hides = e->hides;
        *fits = e->fits;
        return true;
    }

private:
    struct Owned {
        uint64_t seq = 0;
        std::map<uint32_t, std::shared_ptr<const Def>> defs;
    };
    struct Listed {
        uint64_t seq = 0;
        std::vector<Part> parts;
        std::vector<Guid> regions;
    };

    // The newest set of all owners with a def for the item.
    std::shared_ptr<const Def> def_locked(uint32_t item) const {
        std::shared_ptr<const Def> found;
        uint64_t newest = 0;
        for (const auto& [owner, o] : defs_) {
            const auto d = o.defs.find(item);
            if (d != o.defs.end() && o.seq >= newest) {
                newest = o.seq;
                found = d->second;
            }
        }
        return found;
    }

    void publish_locked() {
        auto next = std::make_shared<Plan>();
        next->list.reserve(rows_.size());
        bool masks = false;
        for (const auto& [entity, owners] : rows_) {
            const Listed* l = nullptr;
            for (const auto& [owner, list] : owners)
                if (!l || list.seq > l->seq) l = &list;
            PlanEntity e;
            e.entity = entity;
            e.sequence = l->seq;
            e.regions = l->regions;
            e.parts.reserve(l->parts.size());
            for (const Part& p : l->parts) {
                auto d = p.rigid.model.zero() ? def_locked(p.item) : nullptr;
                if (d) {
                    e.hides_twice |= e.hides & d->hides;
                    e.hides |= d->hides;
                    e.fits |= d->adds_fits;
                }
                e.parts.push_back({p, std::move(d)});
            }
            masks |= (e.hides | e.fits) != 0;
            next->list.push_back(std::move(e));
        }
        wanted_.store(!next->list.empty(), std::memory_order_release);
        masks_.store(masks, std::memory_order_release);
        plan_ = next->list.empty() ? nullptr : std::move(next);
        version_.fetch_add(1, std::memory_order_release);
    }

    mutable std::mutex mu_;
    std::map<KilnOwner, Owned> defs_;
    std::map<uint32_t, std::map<KilnOwner, Listed>> rows_;
    std::shared_ptr<const Plan> plan_;
    std::atomic<bool> wanted_{false}, masks_{false};
    std::atomic<uint64_t> version_{0};
    uint64_t sequence_ = 0;
};

// ---- the instances: what the stage keeps between steps ----

// One part's row in the state published for placed_part_state.
struct Seen {
    uint32_t place = 0, item = 0, state = kNotLoaded, bone_set = 0;
    Guid model;
    bool there = false;   // it has an instance and nothing worn covers it: the slots it hides are hidden
    bool failed = false;  // its model is not in this game, did not load, or is taking long
};

class Runner {
public:
    // Game, all from the render stage:
    //   const void* acquire(const Guid&) / void release(const void*) / bool ready(const void*, bool* failed): a reference on
    //     a model, which starts its load, and whether it is loaded;
    //   uint32_t create(const Guid&, const void* transform) (0: the scene is full); void remove(uint32_t handle);
    //   void bind(handle, pose); void place(handle, transform, teleport); void color(handle, index, value);
    //   void gradient(handle, texture); void visible(handle, bool); bool may_make() (false: no more new instances in
    //   this step);
    //   uint32_t pose_for(entity, set) (0: there is none yet); bool item_model(item, blend, Guid*).
    struct Drawn {
        uint32_t place = 0;
        uint32_t handle = 0;  // 0: no instance
        Guid model;           // of the instance
        uint32_t bone_set = 0, pose = 0;
        uint32_t color[3]{};
        uint32_t rigid_colors = 0;
        uint32_t gradient = 0;
        int visible = -1;     // unknown
        bool set = false;     // colours and visibility have been sent once
        // The model being loaded for the next instance.
        Guid wanted;
        const void* held = nullptr;
        uint64_t waiting = 0;  // the step the load began
        uint64_t again = 0;    // not before this step (the scene was full, or the model did not load)
        uint64_t retry = 0;    // steps between the last two tries of a model that did not load
        bool full = false;     // why `again`
        bool failed = false;   // the model did not load or is taking long: Kiln keeps trying
    };

    // A step of the program has begun (`step`: its number). Removes what a character not met in the step before still has,
    // and what the plan no longer asks for. `step` counts only steps in which the stage ran.
    template <class Game>
    void begin(uint64_t step, const Plan* plan, Game& game) {
        if (begun(step)) return;
        step_ = step;
        ++count_;
        retries_ = 0;
        for (auto e = entities_.begin(); e != entities_.end();) {
            const PlanEntity* planned = plan ? plan->find(e->first) : nullptr;
            const bool gone = !planned || e->second.seen + 1 < count_;
            if (gone) forget(e->first);
            for (auto d = e->second.drawn.begin(); d != e->second.drawn.end();) {
                const bool kept = !gone && std::any_of(planned->parts.begin(), planned->parts.end(), [&](const PlanPart& p) {
                    return p.part.place == d->place;
                });
                if (kept) {
                    ++d;
                    continue;
                }
                drop(*d, game);
                d = e->second.drawn.erase(d);
            }
            if (e->second.drawn.empty() && !planned) {
                e = entities_.erase(e);
            } else {
                ++e;
            }
        }
    }

    // One character the plan names. Answers a row for each of its parts, in the plan's order.
    template <class Game>
    const std::vector<Seen>& step(const PlanEntity& planned, const Character& c, Game& game) {
        Met& s = entities_[planned.entity];
        s.seen = count_;
        s.rows.clear();
        s.rows.reserve(planned.parts.size());
        uint32_t hides = 0;
        for (const PlanPart& p : planned.parts) {
            auto at = std::find_if(s.drawn.begin(), s.drawn.end(), [&](const Drawn& d) { return d.place == p.part.place; });
            if (at == s.drawn.end()) {
                s.drawn.push_back({});
                at = std::prev(s.drawn.end());
                at->place = p.part.place;
            }
            Seen row{p.part.place, p.part.item, kNotLoaded, 0, {}, false, false};
            const uint32_t others = p.def ? (planned.hides & ~p.def->hides) | planned.hides_twice : 0;
            row.state = one(*at, p, c, others, game, row);
            row.failed = at->failed;
            if (row.there && p.def) hides |= p.def->hides;
            s.rows.push_back(row);
        }
        publish(planned.entity, s.rows, hides);
        return s.rows;
    }

    // The defs changed (a mod loaded again): a model that did not load is tried at once.
    void try_again() {
        for (auto& [entity, s] : entities_)
            for (Drawn& d : s.drawn) loads_anew(d);
    }

    // The world is gone: forget everything, call nothing. The references on models are still to be given back (they are
    // the model manager's, which lives with the game).
    template <class Keep>
    void world_gone(Keep keep) {
        for (auto& [entity, s] : entities_)
            for (Drawn& d : s.drawn)
                if (d.held) keep(d.held);
        entities_.clear();
        step_ = 0;
        count_ = 0;
        std::lock_guard lock(seen_mu_);
        seen_.clear();
        hides_.clear();
    }

    // Takes everything off (the last list went away, or the service is unloading while the world runs).
    template <class Game>
    void drop_all(Game& game) {
        for (auto& [entity, s] : entities_)
            for (Drawn& d : s.drawn) drop(d, game);
        entities_.clear();
        std::lock_guard lock(seen_mu_);
        seen_.clear();
        hides_.clear();
    }

    // Whether begin() already ran for this step.
    bool begun(uint64_t step) const { return count_ > 0 && step == step_; }

    size_t instances() const {
        size_t n = 0;
        for (const auto& [entity, s] : entities_)
            for (const Drawn& d : s.drawn) n += (d.handle != 0) + (d.held != nullptr);
        return n;
    }

    // What the last step found, for one character. Any thread.
    std::vector<Seen> seen(uint32_t entity) const {
        std::lock_guard lock(seen_mu_);
        const auto i = seen_.find(entity);
        return i == seen_.end() ? std::vector<Seen>{} : i->second;
    }
    // The slots the character's parts hide now: those of parts that are there. A part whose model is missing hides nothing,
    // or the character would have a hole in its place. Any thread.
    uint32_t hides(uint32_t entity) const {
        std::lock_guard lock(seen_mu_);
        const auto i = hides_.find(entity);
        return i == hides_.end() ? 0 : i->second;
    }

private:
    struct Met {
        uint64_t seen = 0;
        std::vector<Drawn> drawn;
        std::vector<Seen> rows;
    };

    void publish(uint32_t entity, const std::vector<Seen>& rows, uint32_t hides) {
        std::lock_guard lock(seen_mu_);
        seen_[entity] = rows;
        hides_[entity] = hides;
    }
    void forget(uint32_t entity) {
        std::lock_guard lock(seen_mu_);
        seen_.erase(entity);
        hides_.erase(entity);
    }

    template <class Game>
    static void remove_instance(Drawn& d, Game& game) {
        if (d.handle) game.remove(d.handle);
        d.handle = 0;
        d.model = {};
        d.pose = 0;
        d.gradient = 0;
        d.visible = -1;
        d.set = false;
    }
    template <class Game>
    static void release(Drawn& d, Game& game) {
        if (d.held) game.release(d.held);
        d.held = nullptr;
        d.waiting = 0;
    }
    static void loads_anew(Drawn& d) {
        d.again = d.retry = 0;
        d.failed = false;
    }
    // The model did not load now. That can pass (the game's loader is busy after a far teleport), and whoever asked for the
    // part asked once: it is tried again, less and less often.
    void try_later(Drawn& d) {
        d.retry = d.retry ? std::min(d.retry * 2, kMaxRetrySteps) : kRetrySteps;
        d.again = count_ + d.retry;
        d.full = false;
        d.failed = true;
    }
    template <class Game>
    static void drop(Drawn& d, Game& game) {
        remove_instance(d, game);
        release(d, game);
    }

    static uint32_t color_of(const Part& p, const Character& c, uint32_t i) {
        const uint32_t own[3] = {p.color0, p.color1, p.color2};
        return (p.flags >> i & 1u) ? own[i] : c.colors[i];
    }

    // Never bind an item's mesh to a player skin. Resolve the final position before creating it, even for
    // its first frame. On a swap discard the old weapon immediately while the replacement loads.
    template <class Game>
    uint32_t rigid_item(Drawn& d, const Part& p, const Character& c, Game& game, Seen& row) {
        alignas(16) Transform at;
        alignas(16) float m[16]{};
        const auto& r = p.rigid;
        row.model = r.model;
        if (c.transform) std::memcpy(&at, c.transform, sizeof at);
        if (!c.transform || !c.pose || !game.joint(c.pose, r.joint, m) || !attach(at, r, m)) {
            drop(d, game);
            return kNoPose;
        }
        if (d.pose || d.wanted != r.model || (d.rigid_colors & ~p.flags)) {
            drop(d, game);
            d.wanted = r.model;
            loads_anew(d);
        }
        if (!d.handle) {
            Character placed = c;
            placed.transform = &at;
            auto state = make(d, r.model, placed, game);
            if (state != kDrawn) return state;
            game.visible(d.handle, false);
            d.visible = 0;
        }
        game.place(d.handle, &at, !d.set || c.teleport);
        d.rigid_colors = p.flags & 7u;
        for (uint32_t i = 0; i < 3; ++i) {
            if (!(p.flags >> i & 1u)) continue;
            const auto color = color_of(p, c, i);
            if (!d.set || d.color[i] != color) game.color(d.handle, i, color);
            d.color[i] = color;
        }
        const bool show = c.hide != kAllHidden && !c.own_first_person;
        if (d.visible != int(show)) game.visible(d.handle, show);
        d.visible = show;
        d.set = true;
        return show ? kDrawn : kHidden;
    }

    // One part of one character; returns its state.
    template <class Game>
    uint32_t one(Drawn& d, const PlanPart& p, const Character& c, uint32_t others, Game& game, Seen& row) {
        if (!p.part.rigid.model.zero()) return rigid_item(d, p.part, c, game, row);
        const Def* def = p.def.get();
        if (!def) {
            drop(d, game);
            return kNotLoaded;
        }
        const Variant* v = choose(def->models, c.blend);
        if (!v) {
            drop(d, game);
            return kUnavailable;
        }
        row.bone_set = v->bone_set;
        Guid model = v->model;
        if (model.zero() && !game.item_model(def->item, c.blend, &model)) {
            drop(d, game);
            return kUnavailable;
        }
        row.model = model;
        const uint32_t pose = v->bone_set ? game.pose_for(c.entity, v->bone_set) : c.pose;
        if (!pose) {  // nothing to be skinned to: not drawn
            drop(d, game);
            return kNoPose;
        }

        if (d.wanted != model) {  // another model is asked for: what was loading is not needed any more
            release(d, game);
            d.wanted = model;
            loads_anew(d);
        }
        if (d.handle && d.pose != pose) {
            // An instance is never bound to a second pose. A pose the game tears down leaves its instances linked to each
            // other, and bind takes those links along: two parts bound again can become each other's next, and the game's
            // render code then walks the pose's list for ever. The game makes a new instance too; the model is held meanwhile.
            if (d.model == model && !d.held) {
                d.held = game.acquire(model);
                d.waiting = count_;
            }
            remove_instance(d, game);
        }
        uint32_t state = kDrawn;
        if (d.handle && d.model == model) {
            release(d, game);
        } else {
            // A body of another bone set would be bound to a pose it was not weighted to.
            if (d.handle && d.bone_set != v->bone_set) remove_instance(d, game);
            state = make(d, model, c, game);
            if (d.failed) remove_instance(d, game);  // what is there is another part's
            if (!d.handle) return state;             // nothing to show yet
        }
        // While the next model loads, the one that is there stays, and follows the character.
        if (state == kDrawn) d.bone_set = v->bone_set;

        if (d.pose != pose) {
            game.bind(d.handle, pose);
            d.pose = pose;
            d.set = false;
        }
        game.place(d.handle, c.transform, c.teleport);
        for (uint32_t i = 0; i < 3; ++i) {
            const uint32_t color = color_of(p.part, c, i);
            if (d.set && d.color[i] == color) continue;
            game.color(d.handle, i, color);
            d.color[i] = color;
        }
        const uint32_t gradient = (def->flags & kHairGradient)  ? c.hair_gradient
                                : (def->flags & kBeardGradient) ? c.beard_gradient
                                                                : 0u;
        if (gradient != d.gradient) {
            game.gradient(d.handle, gradient);
            d.gradient = gradient;
        }
        row.there = !covered(*def, c, others);
        const bool shown = !hidden(*def, c, others);
        if (!d.set || d.visible != (shown ? 1 : 0)) {
            game.visible(d.handle, shown);
            d.visible = shown ? 1 : 0;
        }
        d.set = true;
        if (state != kDrawn) return state;
        return shown ? kDrawn : kHidden;
    }

    // Loads the model and makes its instance, swapping it for the old one. kDrawn: d.handle is the new one.
    template <class Game>
    uint32_t make(Drawn& d, const Guid& model, const Character& c, Game& game) {
        if (d.again && count_ < d.again) return d.full ? kSceneFull : kNotLoaded;
        if (!d.held) {
            if (d.retry) {
                if (retries_ >= kRetriesPerStep) return kNotLoaded;
                ++retries_;
            }
            d.held = game.acquire(model);
            d.waiting = count_;
            if (!d.held) {  // a model this game does not have
                try_later(d);
                return kNotLoaded;
            }
        }
        bool failed = false;
        if (!game.ready(d.held, &failed)) {
            if (failed) {
                release(d, game);
                try_later(d);
            } else if (count_ - d.waiting > kLoadSteps) {
                d.failed = true;
            }
            return kNotLoaded;
        }
        loads_anew(d);
        if (!game.may_make()) return kNotLoaded;  // next step
        const uint32_t handle = game.create(model, c.transform);
        if (!handle) {
            d.again = count_ + kRetrySteps;
            d.full = true;
            return kSceneFull;
        }
        remove_instance(d, game);
        release(d, game);  // the new instance holds its own reference
        d.handle = handle;
        d.model = model;
        d.full = false;
        return kDrawn;
    }

    std::map<uint32_t, Met> entities_;
    uint64_t step_ = 0, count_ = 0;
    uint32_t retries_ = 0;
    mutable std::mutex seen_mu_;
    std::map<uint32_t, std::vector<Seen>> seen_;
    std::map<uint32_t, uint32_t> hides_;  // seen_mu_
};

}  // namespace kpl
