// SPDX-License-Identifier: MIT
// kiln.content registry: the fog registry's render back-end (fog_render.h).
#include "fog_render.h"

#include <algorithm>
#include <cfloat>
#include <cmath>
#include <cstring>

namespace kc::registry::fog {

namespace {

constexpr const char* kNames[kFields] = {
    "decorative.density", "decorative.extinction", "dangerous.density", "dangerous.extinction", "deadly.density", "deadly.extinction",
    "cloud.density",      "cloud.extinction",      "trees.density",     "trees.extinction",     "weather.rain",   "weather.snow",
    "weather.blizzard",   "barrier.dangerous",     "barrier.deadly",    "height.density",       "height.extinction",
};

// Game memory is read and written as 32-bit words, never through a typed float pointer (no aliasing, no signalling NaN loads).
uint32_t load(const uint8_t* p) {
    uint32_t v;
    std::memcpy(&v, p, 4);
    return v;
}
void store(uint8_t* p, uint32_t v) { std::memcpy(p, &v, 4); }
float as_float(uint32_t v) {
    float f;
    std::memcpy(&f, &v, 4);
    return f;
}
uint32_t bits(float f) {
    uint32_t v;
    std::memcpy(&v, &f, 4);
    return v;
}

}  // namespace

const char* field_name(size_t f) { return f < kFields ? kNames[f] : "?"; }

int field_index(const std::string& name) {
    for (size_t i = 0; i < kFields; ++i)
        if (name == kNames[i]) return static_cast<int>(i);
    return -1;
}

uint32_t offset_of(const Layout& l, size_t f) {
    if (f < 2 * kMaterials) return l.material + static_cast<uint32_t>(f / 2) * l.material_stride + (f % 2 ? l.extinction : l.density);
    switch (f) {
    case WeatherRain: return l.rain;
    case WeatherSnow: return l.snow;
    case WeatherBlizzard: return l.blizzard;
    case BarrierDangerous: return l.barrier_dangerous;
    case BarrierDeadly: return l.barrier_deadly;
    case HeightDensity: return l.height_density;
    case HeightExtinction: return l.height_extinction;
    default: return 0;
    }
}

bool available(const Layout& l, size_t f) { return f < kFields && (is_height(f) ? l.height : l.materials); }

bool layout_ok(const Layout& l, std::string* why) {
    // a sane object: the renderer's fog object is a few kilobytes; a capture far past that is no layout of it
    constexpr uint32_t kMaxObject = 0x10000;
    struct Place {
        uint32_t at;
        const char* what;
    };
    std::vector<Place> places;
    if (l.materials) {
        if (!l.material_stride || l.material_stride % 4 || l.extinction == l.density || l.extinction + 4 > l.material_stride ||
            l.density + 4 > l.material_stride)
            return *why = "the fog materials' layout is not one of 4-byte values inside a material", false;
        for (size_t f = 0; f < kResourceFields; ++f) places.push_back({offset_of(l, f), kNames[f]});
        places.push_back({l.dirty, "the dirty mask"});
        places.push_back({l.generation, "the resource generation"});
    }
    if (l.height) {
        places.push_back({l.height_density, "height.density"});
        places.push_back({l.height_extinction, "height.extinction"});
        places.push_back({l.height_density_source, "the height density's source"});
        places.push_back({l.height_extinction_source, "the height extinction's source"});
    }
    for (size_t i = 0; i < places.size(); ++i) {
        if (places[i].at % 4 || places[i].at == 0 || places[i].at + 4 > kMaxObject)
            return *why = std::string("the place of ") + places[i].what + " is not a 4-byte value of the fog object", false;
        for (size_t j = 0; j < i; ++j)
            if (places[i].at == places[j].at)
                return *why = std::string(places[i].what) + " and " + places[j].what + " share one place", false;
    }
    if (l.materials && l.material + kMaterials * l.material_stride > kMaxObject) return *why = "the fog materials run past the object", false;
    return true;
}

bool compile(const std::vector<ChainRow>& rows, std::vector<Step>* out, std::string* why) {
    std::vector<Step> steps;
    for (const ChainRow& r : rows) {
        if (r.element.on || r.list != ListOp::None) return *why = "a fog value is one number: no list or element edit", false;
        if (r.op.base_game) return *why = "\"base\": \"game\" is for whole-number fields", false;
        Step s;
        if (r.op.set) {
            if (!r.op.value.numeric() || !std::isfinite(r.op.value.as_double())) return *why = "the value is not a finite number", false;
            s.set = true, s.value = r.op.value.as_double();
        } else {
            s.mul = r.op.mul.value_or(1.0), s.add = r.op.add.value_or(0.0);
            if (r.op.min) s.has_min = true, s.min = *r.op.min;
            if (r.op.max) s.has_max = true, s.max = *r.op.max;
            s.raise_only = r.op.raise_only, s.lower_only = r.op.lower_only;
            if (!std::isfinite(s.mul) || !std::isfinite(s.add) || (s.has_min && !std::isfinite(s.min)) || (s.has_max && !std::isfinite(s.max)))
                return *why = "an operation's number is not finite", false;
        }
        steps.push_back(s);
    }
    out->insert(out->end(), steps.begin(), steps.end());
    return true;
}

bool evaluate(const Step* begin, const Step* end, float base, float* out) {
    double v = base;
    for (const Step* s = begin; s != end; ++s) {
        double r;
        if (s->set) {
            r = s->value;
        } else {  // ir.cpp op_result's order
            r = v * s->mul + s->add;
            if (s->has_min && r < s->min) r = s->min;
            if (s->has_max && r > s->max) r = s->max;
            if (s->raise_only) r = std::max(r, v);
            if (s->lower_only) r = std::min(r, v);
        }
        if (!std::isfinite(r)) return false;
        v = r;
        if (s->band_end) {  // a store band's value is the game's 32-bit float
            if (!(std::fabs(v) <= static_cast<double>(FLT_MAX))) return false;
            v = static_cast<float>(v);
        }
    }
    if (!(std::fabs(v) <= static_cast<double>(FLT_MAX))) return false;
    const float f = static_cast<float>(v);
    if (!std::isfinite(f)) return false;
    *out = f;
    return true;
}

void SnapshotBuilder::own(size_t f, const std::vector<Step>& band) {
    if (f >= kFields) return;
    owned[f] = true;
    if (band.empty()) return;
    programs[f].insert(programs[f].end(), band.begin(), band.end());
    programs[f].back().band_end = true;
}

std::shared_ptr<const Snapshot> SnapshotBuilder::build(uint64_t world) const {
    auto s = std::make_shared<Snapshot>();
    s->world = world;
    for (size_t f = 0; f < kFields; ++f) {
        if (!owned[f] || !world) continue;
        s->fields[f].owned = true;
        s->fields[f].begin = static_cast<uint32_t>(s->steps.size());
        s->steps.insert(s->steps.end(), programs[f].begin(), programs[f].end());
        s->fields[f].end = static_cast<uint32_t>(s->steps.size());
    }
    return s;
}

// ---- Channel ----
// A reader counts itself in before it loads the pointer; the publisher swaps the pointer before it looks at the count. Both
// are sequentially consistent, so a reader the publisher does not count loads the new pointer, and a reader it counts keeps
// every older snapshot alive until a later publish or collect finds the count at zero.
uint64_t Channel::publish(std::shared_ptr<Snapshot> s) {
    std::lock_guard lock(m_);
    const uint64_t n = seq_.load(std::memory_order_relaxed) + 1;
    s->seq = n;
    std::shared_ptr<const Snapshot> c = std::move(s);
    keep_.push_back(c);
    cur_.store(c.get(), std::memory_order_seq_cst);
    seq_.store(n, std::memory_order_release);
    if (readers_.load(std::memory_order_seq_cst) == 0) keep_.erase(keep_.begin(), keep_.end() - 1);
    return n;
}

void Channel::collect() {
    std::lock_guard lock(m_);
    if (keep_.size() > 1 && readers_.load(std::memory_order_seq_cst) == 0) keep_.erase(keep_.begin(), keep_.end() - 1);
}

std::shared_ptr<const Snapshot> Channel::current() const {
    std::lock_guard lock(m_);
    return keep_.empty() ? nullptr : keep_.back();
}

size_t Channel::kept() const {
    std::lock_guard lock(m_);
    return keep_.size();
}

const Snapshot* Channel::enter() const {
    readers_.fetch_add(1, std::memory_order_seq_cst);
    return cur_.load(std::memory_order_seq_cst);
}

void Channel::leave() const { readers_.fetch_sub(1, std::memory_order_release); }

// ---- AckBoard: a seqlock of atomics (odd version: a write in progress) ----
void AckBoard::write(const Ack& a) {
    const uint64_t v = version_.load(std::memory_order_relaxed);
    version_.store(v + 1, std::memory_order_relaxed);
    std::atomic_thread_fence(std::memory_order_release);
    seq_.store(a.seq, std::memory_order_relaxed);
    world_.store(a.world, std::memory_order_relaxed);
    updates_.store(a.updates, std::memory_order_relaxed);
    object_.store(a.object, std::memory_order_relaxed);
    for (size_t f = 0; f < kFields; ++f) {
        state_[f].store(static_cast<uint8_t>(a.state[f]), std::memory_order_relaxed);
        value_[f].store(bits(a.value[f]), std::memory_order_relaxed);
        game_[f].store(bits(a.game[f]), std::memory_order_relaxed);
    }
    version_.store(v + 2, std::memory_order_release);
}

Ack AckBoard::read() const {
    Ack a;
    for (;;) {
        const uint64_t v1 = version_.load(std::memory_order_acquire);
        if (v1 & 1) continue;
        a.seq = seq_.load(std::memory_order_relaxed);
        a.world = world_.load(std::memory_order_relaxed);
        a.updates = updates_.load(std::memory_order_relaxed);
        a.object = object_.load(std::memory_order_relaxed);
        for (size_t f = 0; f < kFields; ++f) {
            a.state[f] = static_cast<State>(state_[f].load(std::memory_order_relaxed));
            a.value[f] = as_float(value_[f].load(std::memory_order_relaxed));
            a.game[f] = as_float(game_[f].load(std::memory_order_relaxed));
        }
        std::atomic_thread_fence(std::memory_order_acquire);
        if (version_.load(std::memory_order_relaxed) == v1) return a;
    }
}

const char* state_name(State s) {
    switch (s) {
    case State::Idle: return "idle";
    case State::Applied: return "applied";
    case State::Restored: return "restored";
    case State::Foreign: return "foreign";
    case State::NotFinite: return "notFinite";
    case State::Stale: return "stale";
    case State::Unavailable: return "unavailable";
    case State::Waiting: return "waiting";
    }
    return "?";
}

// ---- Renderer ----
void Renderer::reset(uint8_t* fog, const Layout& l, uint64_t lifetime) {
    object_ = fog, lifetime_ = lifetime, tracked_ = true;
    generation_ = l.materials ? load(fog + l.generation) : 0;
    // generation 0: the game has not copied its resource into this object yet; the values there are no baseline
    refreshed_ = generation_ != 0;
    for (size_t f = 0; f < kResourceFields; ++f) baseline_[f] = l.materials ? load(fog + offset_of(l, f)) : 0;
    for (size_t f = 0; f < kFields; ++f) written_[f] = false, last_[f] = 0;
}

void Renderer::update(uint8_t* fog, const Layout& l, uint64_t lifetime) {
    if (!fog) return;
    if (busy_.test_and_set(std::memory_order_acquire)) return;  // never two writers at once, never a wait
    const Snapshot* s = channel_->enter();
    ++updates_;
    if (!tracked_ || fog != object_ || lifetime != lifetime_) {
        reset(fog, l, lifetime);  // another object: nothing of the old one is ours to restore through this pointer
    } else if (l.materials) {
        const uint32_t gen = load(fog + l.generation);
        if (gen != generation_) {  // the game copied its resource again: those are the game's values now
            generation_ = gen;
            refreshed_ = true;
            for (size_t f = 0; f < kResourceFields; ++f) baseline_[f] = load(fog + offset_of(l, f)), written_[f] = false;
        }
    }
    const bool live = s && s->world != 0;
    Ack a;
    a.seq = s ? s->seq : 0;
    a.world = s ? s->world : 0;
    a.updates = updates_;
    a.object = reinterpret_cast<uintptr_t>(fog);
    uint32_t dirty = 0;
    for (size_t f = 0; f < kResourceFields; ++f) {
        if (!available(l, f)) {
            a.state[f] = State::Unavailable;
            continue;
        }
        uint8_t* p = fog + offset_of(l, f);
        const uint32_t cur = load(p);
        const uint32_t mask = material_of(f) >= 0 ? 1u << material_of(f) : 0u;
        const bool owned = live && s->fields[f].owned;
        State st = State::Idle;
        if (!refreshed_) {
            st = owned ? State::Waiting : State::Idle;
        } else if (owned) {
            float target = 0;
            const Step* steps = s->steps.data();
            if (!evaluate(steps + s->fields[f].begin, steps + s->fields[f].end, as_float(baseline_[f]), &target)) {
                // no number to write: Kiln's earlier value (if still its own) comes out, the game's stands
                if (written_[f] && cur == last_[f] && cur != baseline_[f]) store(p, baseline_[f]), dirty |= mask;
                st = written_[f] && cur != last_[f] ? State::Foreign : State::NotFinite;
                written_[f] = false;
            } else if (written_[f] ? cur != last_[f] : cur != baseline_[f]) {
                st = State::Foreign;  // another writer's value since Kiln's (or since the game's copy): kept
                written_[f] = false;
            } else {
                const uint32_t t = bits(target);
                if (cur != t) store(p, t), dirty |= mask;
                written_[f] = true, last_[f] = t;
                st = State::Applied;
            }
        } else if (written_[f]) {
            if (cur == last_[f]) {
                if (cur != baseline_[f]) store(p, baseline_[f]), dirty |= mask;
                st = State::Restored;
            } else {
                st = State::Foreign;
            }
            written_[f] = false;
        }
        a.state[f] = st;
        a.game[f] = as_float(baseline_[f]);
        a.value[f] = as_float(load(p));
    }
    if (dirty) store(fog + l.dirty, load(fog + l.dirty) | dirty);  // only Kiln's materials' bits; every other bit as it was
    // The height pair: the game stored it from its blended source just before this point in this update (the site's static
    // proof), so the value here is the game's fresh sample, never Kiln's own output of the update before.
    for (size_t f : {static_cast<size_t>(HeightDensity), static_cast<size_t>(HeightExtinction)}) {
        if (!available(l, f)) {
            a.state[f] = State::Unavailable;
            continue;
        }
        uint8_t* p = fog + offset_of(l, f);
        const uint32_t fresh = load(fog + (f == HeightDensity ? l.height_density_source : l.height_extinction_source));
        const uint32_t cur = load(p);
        const bool owned = live && s->fields[f].owned;
        State st = State::Idle;
        if (cur != fresh) {
            st = State::Stale;  // the game did not store its sample in this update: nothing to evaluate over
        } else if (owned) {
            float target = 0;
            const Step* steps = s->steps.data();
            if (evaluate(steps + s->fields[f].begin, steps + s->fields[f].end, as_float(fresh), &target)) {
                if (bits(target) != cur) store(p, bits(target));
                st = State::Applied;
            } else {
                st = State::NotFinite;
            }
        } else if (written_[f]) {
            st = State::Restored;  // the game's own store of this update already put its value back
        }
        written_[f] = st == State::Applied;
        a.state[f] = st;
        a.game[f] = as_float(fresh);
        a.value[f] = as_float(load(p));
    }
    board_.write(a);
    channel_->leave();
    busy_.clear(std::memory_order_release);
}

}  // namespace kc::registry::fog
