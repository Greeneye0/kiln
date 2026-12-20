// SPDX-License-Identifier: MIT
// gate: binder definitions (kiln.content's live fog render back-end: game:fog's WorldLoad and live registry edits written into the renderer's fog copy inside the game's own fog update, at sigdb-captured places of render.fog_live and render.fog_height)
// kiln.content registry: the fog registry's render back-end (fog_render.h).
#include "fog_render.h"

#include <algorithm>
#include <cfloat>
#include <cmath>
#include <cstring>
#include <limits>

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
    if (!std::isfinite(base)) return false;
    double v = base;
    for (const Step* s = begin; s != end; ++s) {
        double r;
        if (s->set) {
            r = s->value;
        } else {  // ir.cpp op_result's order
            r = v * s->mul;
            if (!std::isfinite(r)) return false;
            r += s->add;
            if (!std::isfinite(r)) return false;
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

std::shared_ptr<Snapshot> SnapshotBuilder::build(uint64_t world) const {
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
    // A retained mutable alias must never change a snapshot a reader may have entered.
    if (s.use_count() != 1) s = std::make_shared<Snapshot>(*s);
    s->seq = n;
    s->disarmed = !s->world ? n : keep_.empty() ? 0 : keep_.back()->disarmed;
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
    object_since_.store(updates_);
    object_ = fog, lifetime_ = lifetime;
    std::fill_n(foreign_, kResourceFields, false);
    generation_ = l.materials ? load(fog + l.generation) : 0;
    // generation 0: the game has not copied its resource into this object yet; the values there are no baseline
    refreshed_ = generation_ != 0;
    for (size_t f = 0; f < kResourceFields; ++f) baseline_[f] = l.materials ? load(fog + offset_of(l, f)) : 0;
    for (size_t f = 0; f < kFields; ++f) written_[f] = false, last_[f] = 0;
}

void Renderer::update(uint8_t* fog, const Layout& l, uint64_t lifetime, uint64_t frame_seq) {
    if (!fog) return;
    if (busy_.test_and_set(std::memory_order_acquire)) return;  // never two writers at once, never a wait
    const Snapshot* s = channel_->enter();
    // A frame already in flight when another snapshot was published can restore
    // on disarm, but must never apply a new client's values, even on the same host.
    if (s && s->world && frame_seq != UINT64_MAX && frame_seq != s->seq) {
        if (last_seq_ && last_seq_ < s->disarmed) {
            s = nullptr;  // restore only our own bytes, without acknowledging the replacement client's snapshot
        } else {
            channel_->leave();
            busy_.clear(std::memory_order_release);
            return;
        }
    }
    ++updates_;
    if (fog != object_.load() || lifetime != lifetime_) {
        reset(fog, l, lifetime);  // another object: nothing of the old one is ours to restore through this pointer
    } else if (l.materials) {
        const uint32_t gen = load(fog + l.generation);
        if (gen != generation_) {  // the game copied its resource again: those are the game's values now
            generation_ = gen;
            refreshed_ = true;
            std::fill_n(foreign_, kResourceFields, false);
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
        } else if (foreign_[f] || (written_[f] ? cur != last_[f] : cur != baseline_[f])) {
            // A writer may put the original value back. Do not reclaim it on the next frame.
            foreign_[f] = true;
            written_[f] = false;
            st = State::Foreign;
        } else if (owned) {
            float target = 0;
            const Step* steps = s->steps.data();
            if (!evaluate(steps + s->fields[f].begin, steps + s->fields[f].end, as_float(baseline_[f]), &target)) {
                // no number to write: Kiln's earlier value (if still its own) comes out, the game's stands
                if (written_[f] && cur != baseline_[f]) store(p, baseline_[f]), dirty |= mask;
                st = State::NotFinite;
                written_[f] = false;
            } else {
                const uint32_t t = bits(target);
                if (cur != t) store(p, t), dirty |= mask;
                written_[f] = true, last_[f] = t;
                st = State::Applied;
            }
        } else if (written_[f]) {
            if (cur != baseline_[f]) store(p, baseline_[f]), dirty |= mask;
            st = State::Restored;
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
    last_seq_ = a.seq;
    board_.write(a);
    channel_->leave();
    busy_.clear(std::memory_order_release);
}

// ---- the build's layout ----
namespace {
struct Copy {
    int64_t res = -1, size = 0, live = -1;  // a captured resource-to-object copy: [res, res + size) -> [live, live + size)
};
bool cst(const Constants& c, const char* name, int64_t* out) {
    const auto it = c.find(name);
    if (it == c.end() || it->second <= 0 || it->second > 0x10000) return false;
    *out = it->second;
    return true;
}
// the object place of a resource offset: the one copy that moves its 4 bytes; -1: none (or more than one)
int64_t map_place(const std::vector<Copy>& copies, uint32_t res) {
    int64_t at = -1;
    int hits = 0;
    for (const Copy& k : copies)
        if (k.res >= 0 && k.res <= res && res + 4 <= k.res + k.size) at = k.live + (res - k.res), ++hits;
    return hits == 1 ? at : -1;
}
}  // namespace

Layout derive(const Constants& c, bool live, bool height, const Places& res, std::string* why_live, std::string* why_height) {
    Layout l;
    why_live->clear(), why_height->clear();
    std::vector<Copy> copies;
    int64_t gen = 0, dirty = 0, r0 = 0, l0 = 0, rl = 0, ll = 0;
    if (!live) {
        *why_live = "this game build does not qualify render.fog_live (sigdb client.d/fog-live.json)";
    } else if (!cst(c, "fog/live.generation", &gen) || !cst(c, "fog/live.dirty", &dirty) || !cst(c, "fog/res.materials", &r0) ||
               !cst(c, "fog/live.materials", &l0) || !cst(c, "fog/res.materials_last", &rl) || !cst(c, "fog/live.materials_last", &ll)) {
        *why_live = "a capture of render.fog_live did not resolve";
    } else {
        const int64_t span = rl - r0;
        // five evenly spaced 16-byte copies, the same spacing on both sides (the static test proves bts i before copy i)
        if (span <= 0 || span % (kMaterials - 1) || span / static_cast<int64_t>(kMaterials - 1) < 16 || ll - l0 != span) {
            *why_live = "the captured material copies are not five evenly spaced copies";
        } else {
            const int64_t stride = span / static_cast<int64_t>(kMaterials - 1);
            for (size_t m = 0; m < kMaterials; ++m) copies.push_back({r0 + static_cast<int64_t>(m) * stride, 16, l0 + static_cast<int64_t>(m) * stride});
            const char* names[][3] = {{"fog/res.rain", "fog/live.rain", "4"}, {"fog/res.snow", "fog/live.snow", "4"},
                                      {"fog/res.blizzard", "fog/live.blizzard", "4"},
                                      {"fog/res.barrier_dangerous", "fog/live.barrier_dangerous", "16"},
                                      {"fog/res.barrier_deadly", "fog/live.barrier_deadly", "16"}};
            for (const auto& n : names) {
                Copy k;
                if (!cst(c, n[0], &k.res) || !cst(c, n[1], &k.live)) {
                    *why_live = std::string("the capture ") + n[0] + " did not resolve";
                    break;
                }
                k.size = n[2][0] == '4' ? 4 : 16;
                copies.push_back(k);
            }
        }
    }
    if (why_live->empty()) {
        int64_t at[kResourceFields];
        for (size_t f = 0; f < kResourceFields && why_live->empty(); ++f) {
            at[f] = res.ok[f] ? map_place(copies, res.at[f]) : -1;
            if (at[f] < 0) *why_live = std::string("the game's reflection places ") + field_name(f) + " outside every captured copy";
        }
        if (why_live->empty()) {
            const int64_t e0 = at[DecorativeExtinction], d0 = at[DecorativeDensity];
            const int64_t base = std::min(e0, d0), stride = at[DangerousExtinction] - e0;
            l.material = static_cast<uint32_t>(base), l.material_stride = static_cast<uint32_t>(stride);
            l.extinction = static_cast<uint32_t>(e0 - base), l.density = static_cast<uint32_t>(d0 - base);
            for (size_t f = 0; f < 2 * kMaterials; ++f)
                if (stride <= 0 || at[f] != base + static_cast<int64_t>(f / 2) * stride + (f % 2 ? e0 - base : d0 - base))
                    *why_live = std::string("the materials' fields are not laid out alike (") + field_name(f) + ")";
            l.rain = static_cast<uint32_t>(at[WeatherRain]), l.snow = static_cast<uint32_t>(at[WeatherSnow]);
            l.blizzard = static_cast<uint32_t>(at[WeatherBlizzard]);
            l.barrier_dangerous = static_cast<uint32_t>(at[BarrierDangerous]), l.barrier_deadly = static_cast<uint32_t>(at[BarrierDeadly]);
            l.dirty = static_cast<uint32_t>(dirty), l.generation = static_cast<uint32_t>(gen);
            l.materials = why_live->empty();
        }
    }
    int64_t hr = 0, hl = 0, dr = 0, dl = 0, s1f = 0, s1t = 0, s2f = 0, s2t = 0;
    if (!height) {
        *why_height = "this game build does not qualify render.fog_height (sigdb client.d/fog-live.json)";
    } else if (!cst(c, "fog/res.height", &hr) || !cst(c, "fog/live.height", &hl) || !cst(c, "fog/res.height_density", &dr) ||
               !cst(c, "fog/live.height_density", &dl) || !cst(c, "fog/live.store1.from", &s1f) || !cst(c, "fog/live.store1.to", &s1t) ||
               !cst(c, "fog/live.store2.from", &s2f) || !cst(c, "fog/live.store2.to", &s2t)) {
        *why_height = "a capture of render.fog_height did not resolve";
    } else {
        const std::vector<Copy> hc = {{hr, 8, hl}, {dr, 4, dl}};
        const int64_t ext = res.ok[HeightExtinction] ? map_place(hc, res.at[HeightExtinction]) : -1;
        const int64_t den = res.ok[HeightDensity] ? map_place(hc, res.at[HeightDensity]) : -1;
        auto source = [&](int64_t to) { return to == s1t ? s1f : to == s2t ? s2f : -1; };
        if (ext < 0 || den < 0) *why_height = "the game's reflection places a height field outside the captured height copy";
        else if (s1t == s2t || source(ext) < 0 || source(den) < 0) *why_height = "the height pair's places are not the ones the update stores fresh";
        else {
            l.height_extinction = static_cast<uint32_t>(ext), l.height_density = static_cast<uint32_t>(den);
            l.height_extinction_source = static_cast<uint32_t>(source(ext)), l.height_density_source = static_cast<uint32_t>(source(den));
            l.height = true;
        }
    }
    std::string why;
    Layout materials = l, heights = l;
    materials.height = heights.materials = false;
    if (l.materials && !layout_ok(materials, why_live)) l.materials = false;
    if (l.height && !layout_ok(heights, why_height)) l.height = false;
    if (l.materials && l.height && !layout_ok(l, &why)) {  // cross-group overlap
        if (l.materials) *why_live = why;
        if (l.height) *why_height = why;
        l.materials = l.height = false;
    }
    return l;
}

// ---- what the registry composes, as a snapshot ----
Plan plan(const std::map<std::string, const FieldOutcome*>& fields, const Layout& l) {
    Plan p;
    for (const auto& [name, fo] : fields) {
        const int fi = field_index(name);
        if (fi < 0 || !fo) continue;
        const size_t f = static_cast<size_t>(fi);
        if (std::none_of(fo->chain.begin(), fo->chain.end(), is_live_registry_row)) continue;  // the boot back-end's
        if (!available(l, f)) {
            p.refused[f] = "this game build's layout does not prove the field's place";
            continue;
        }
        const double v = fo->result.as_double();
        if (!fo->result.numeric() || !std::isfinite(v) || std::fabs(v) > std::numeric_limits<float>::max()) {
            p.refused[f] = "the composed value is no finite 32-bit float";
            continue;
        }
        if (!is_height(f)) {
            Step s;
            s.set = true, s.value = v;
            p.snap.own(f, {s});
            p.owned_any = true;
            continue;
        }
        std::vector<ChainRow> bands[2];
        bool other = false;
        for (const ChainRow& r : fo->chain) {
            if (r.kind != WriterKind::Registry) continue;
            if (!is_live_registry_row(r)) other = true;
            else bands[r.generation ? 1 : 0].push_back(r);
        }
        if (other) {
            p.refused[f] = "a height value is set only at a world load or live; a GameStart row cannot be evaluated over the game's sample";
            continue;
        }
        std::vector<Step> steps[2];
        std::string why;
        if (!compile(bands[0], &steps[0], &why) || !compile(bands[1], &steps[1], &why)) {
            p.refused[f] = why;
            continue;
        }
        for (const auto& band : steps)
            if (!band.empty()) p.snap.own(f, band);
        p.owned_any = true;
    }
    return p;
}

}  // namespace kc::registry::fog
