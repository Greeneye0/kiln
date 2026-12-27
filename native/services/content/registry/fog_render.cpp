// SPDX-License-Identifier: MIT
// gate: binder definitions (kiln.content's live fog render back-end: game:fog's WorldLoad and live registry edits written into the renderer's fog copy inside the game's own fog update, at sigdb-captured places of render.fog_live, render.fog_height, render.fog_fade and render.fog_noise)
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
    "decorative.density",   "decorative.extinction",   "dangerous.density",      "dangerous.extinction",
    "deadly.density",       "deadly.extinction",       "cloud.density",          "cloud.extinction",
    "trees.density",        "trees.extinction",        "weather.rain",           "weather.snow",
    "weather.blizzard",     "barrier.dangerous",       "barrier.deadly",         "height.density",
    "height.extinction",    "decorative.noiseBlend",   "dangerous.noiseBlend",   "deadly.noiseBlend",
    "cloud.noiseBlend",     "trees.noiseBlend",        "cameraFade.slope",       "cameraFade.offset",
    "cameraFade.power",     "noise.detail.scaleX",     "noise.detail.scaleY",    "noise.detail.scaleZ",
    "noise.detail.morphSpeed", "noise.cloud.tiling",   "noise.cloud.windScale",  "noise.barrier.scale",
    "noise.barrier.morphSpeed",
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

bool has_generation_part(const Layout& l) { return l.materials || l.fade || l.noise; }

}  // namespace

const char* field_name(size_t f) { return f < kFields ? kNames[f] : "?"; }

int field_index(const std::string& name) {
    for (size_t i = 0; i < kFields; ++i)
        if (name == kNames[i]) return static_cast<int>(i);
    return -1;
}

uint32_t offset_of(const Layout& l, size_t f) {
    if (f < 2 * kMaterials) return l.material + static_cast<uint32_t>(f / 2) * l.material_stride + (f % 2 ? l.extinction : l.density);
    if (is_noise_blend(f)) return l.material + static_cast<uint32_t>(f - DecorativeNoiseBlend) * l.material_stride + l.noise_blend;
    switch (f) {
    case WeatherRain: return l.rain;
    case WeatherSnow: return l.snow;
    case WeatherBlizzard: return l.blizzard;
    case BarrierDangerous: return l.barrier_dangerous;
    case BarrierDeadly: return l.barrier_deadly;
    case HeightDensity: return l.height_density;
    case HeightExtinction: return l.height_extinction;
    case CameraFadeSlope: return l.camera_fade_slope;
    case CameraFadeOffset: return l.camera_fade_offset;
    case CameraFadePower: return l.camera_fade_power;
    case NoiseDetailScaleX: return l.detail_noise_x;
    case NoiseDetailScaleY: return l.detail_noise_y;
    case NoiseDetailScaleZ: return l.detail_noise_z;
    case NoiseDetailMorphSpeed: return l.detail_noise_morph;
    case NoiseCloudTiling: return l.cloud_noise_inv_tiling;
    case NoiseCloudWindScale: return l.cloud_noise_wind_scale;
    case NoiseBarrierScale: return l.barrier_noise_scale;
    case NoiseBarrierMorphSpeed: return l.barrier_noise_morph;
    default: return 0;
    }
}

bool available(const Layout& l, size_t f) {
    if (f >= kFields) return false;
    if (is_height(f)) return l.height;
    if (is_noise_blend(f)) return l.materials && l.has_noise_blend;
    if (is_fade(f)) return l.fade;
    if (is_noise(f)) return l.noise;
    return l.materials;
}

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
        if (l.has_noise_blend && (l.noise_blend % 4 || l.noise_blend + 4 > l.material_stride || l.noise_blend == l.extinction ||
                                  l.noise_blend == l.density))
            return *why = "the fog materials' noiseBlend offset is not a distinct 4-byte value inside a material", false;
        for (size_t f = 0; f < kResourceFields; ++f) places.push_back({offset_of(l, f), kNames[f]});
        if (l.has_noise_blend)
            for (size_t f = DecorativeNoiseBlend; f <= TreesNoiseBlend; ++f) places.push_back({offset_of(l, f), kNames[f]});
        places.push_back({l.dirty, "the dirty mask"});
    }
    if (has_generation_part(l)) places.push_back({l.generation, "the resource generation"});
    if (l.height) {
        places.push_back({l.height_density, "height.density"});
        places.push_back({l.height_extinction, "height.extinction"});
        places.push_back({l.height_density_source, "the height density's source"});
        places.push_back({l.height_extinction_source, "the height extinction's source"});
    }
    if (l.fade) {
        for (size_t f = CameraFadeSlope; f <= CameraFadePower; ++f) places.push_back({offset_of(l, f), kNames[f]});
    }
    if (l.noise) {
        for (size_t f = NoiseDetailScaleX; f <= NoiseBarrierMorphSpeed; ++f) places.push_back({offset_of(l, f), kNames[f]});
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
        s->owns_any = true;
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
    std::fill_n(foreign_, kFields, false);
    const bool gen_part = has_generation_part(l);
    generation_ = gen_part ? load(fog + l.generation) : 0;
    // generation 0: the game has not copied its resource into this object yet; the values there are no baseline
    refreshed_ = generation_ != 0;
    for (size_t f = 0; f < kFields; ++f) {
        baseline_[f] = !is_height(f) && available(l, f) ? load(fog + offset_of(l, f)) : 0;
        written_[f] = false, last_[f] = 0;
    }
    any_written_ = false;
    idle_ack_needed_ = false;
}

void Renderer::update(uint8_t* fog, const Layout& l, uint64_t lifetime, uint64_t frame_seq) {
    if (!fog) return;
    if (busy_.test_and_set(std::memory_order_acquire)) return;  // never two writers at once, never a wait
    const Snapshot* s = channel_->enter();
    // An in-flight frame may release still-owned bytes, even on a same-client revert.
    // Across a disarm release all of them. Never apply or acknowledge a newer snapshot.
    const bool stale = s && s->world && frame_seq != UINT64_MAX && frame_seq != s->seq;
    if (stale && last_seq_ < s->disarmed) s = nullptr;
    const bool live = s && s->world != 0;
    const bool owned_any = live && s->owns_any;
    const uint64_t cur_seq = s ? s->seq : 0;
    const bool same_obj = fog == object_.load(std::memory_order_relaxed) && lifetime == lifetime_;
    // Zero-cost fast path: when no mod owns a fog field, nothing awaits restoration or a final Idle ack, the object is
    // unchanged, and no new snapshot has arrived, exit without reading or writing a single byte of fog memory.
    if (!owned_any && !any_written_ && !idle_ack_needed_ && same_obj && last_seq_ == cur_seq && !stale) {
        idle_seq_.store(cur_seq, std::memory_order_relaxed);
        idle_.store(true, std::memory_order_release);
        channel_->leave();
        busy_.clear(std::memory_order_release);
        return;
    }
    idle_.store(false, std::memory_order_relaxed);
    ++updates_;
    const bool gen_part = has_generation_part(l);
    if (!same_obj) {
        reset(fog, l, lifetime);  // another object: nothing of the old one is ours to restore through this pointer
    } else if (gen_part && (owned_any || any_written_)) {
        const uint32_t gen = load(fog + l.generation);
        if (gen != generation_) {  // the game copied its resource again: those are the game's values now
            generation_ = gen;
            refreshed_ = true;
            std::fill_n(foreign_, kFields, false);
            for (size_t f = 0; f < kFields; ++f) {
                if (!is_height(f) && available(l, f)) baseline_[f] = load(fog + offset_of(l, f));
                written_[f] = false;
            }
            any_written_ = false;
        }
    }
    Ack a;
    a.seq = cur_seq;
    a.world = s ? s->world : 0;
    a.updates = updates_;
    a.object = reinterpret_cast<uintptr_t>(fog);
    uint32_t dirty = 0;
    bool next_any_written = false;
    bool any_restored = false;

    // If nothing is owned and nothing was written (e.g. initial idle observation or the idle ack frame after restoration),
    // publish the Idle ack from cached baselines without reading or writing fog memory.
    if (!owned_any && !any_written_) {
        for (size_t f = 0; f < kFields; ++f) {
            if (!available(l, f)) {
                a.state[f] = State::Unavailable;
            } else {
                a.state[f] = State::Idle;
                if (!is_height(f)) {
                    if (is_cloud_noise(f)) {
                        const float inv_t = as_float(baseline_[NoiseCloudTiling]);
                        const float wpt = as_float(baseline_[NoiseCloudWindScale]);
                        const float t = (std::isfinite(inv_t) && inv_t != 0.0f) ? (1.0f / inv_t) : 0.0f;
                        const float v = (f == NoiseCloudTiling) ? t : (std::isfinite(wpt) ? wpt * t : 0.0f);
                        a.game[f] = a.value[f] = v;
                    } else {
                        a.game[f] = a.value[f] = as_float(baseline_[f]);
                    }
                }
            }
        }
        idle_ack_needed_ = false;
        if (!stale) {
            last_seq_ = a.seq;
            board_.write(a);
            idle_seq_.store(a.seq, std::memory_order_relaxed);
            idle_.store(true, std::memory_order_release);
        }
        channel_->leave();
        busy_.clear(std::memory_order_release);
        return;
    }

    // 1. Direct generation-tracked fields (15 boot resource fields, 5 material noiseBlend, 3 cameraFade, 6 detail/barrier noise).
    for (size_t f = 0; f < kFields; ++f) {
        if (is_height(f) || is_cloud_noise(f)) continue;
        if (!available(l, f)) {
            a.state[f] = State::Unavailable;
            continue;
        }
        uint8_t* p = fog + offset_of(l, f);
        const uint32_t cur = load(p);
        const int mat = material_of(f);
        const uint32_t mask = mat >= 0 ? (1u << mat) : 0u;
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
            if (stale) {
                next_any_written |= written_[f];
                continue;
            }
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
            any_restored = true;
            written_[f] = false;
        }
        next_any_written |= written_[f];
        a.state[f] = st;
        a.game[f] = as_float(baseline_[f]);
        a.value[f] = as_float(load(p));
    }

    // 2. Coupled cloud detail noise pair: fog object stores inv_tiling = 1 / tiling and wind_per_tile = windScale / tiling.
    if (!l.noise) {
        a.state[NoiseCloudTiling] = a.state[NoiseCloudWindScale] = State::Unavailable;
    } else {
        uint8_t* pt = fog + l.cloud_noise_inv_tiling;
        uint8_t* pw = fog + l.cloud_noise_wind_scale;
        const uint32_t cur_t = load(pt), cur_w = load(pw);
        const bool own_t = live && s->fields[NoiseCloudTiling].owned;
        const bool own_w = live && s->fields[NoiseCloudWindScale].owned;
        const bool own_either = own_t || own_w;
        const bool was_written = written_[NoiseCloudTiling] || written_[NoiseCloudWindScale];
        const float inv_t0 = as_float(baseline_[NoiseCloudTiling]);
        const float wpt0 = as_float(baseline_[NoiseCloudWindScale]);
        const float base_t = (std::isfinite(inv_t0) && inv_t0 != 0.0f) ? (1.0f / inv_t0) : std::numeric_limits<float>::quiet_NaN();
        const float base_w = (std::isfinite(base_t) && std::isfinite(wpt0)) ? (wpt0 * base_t) : std::numeric_limits<float>::quiet_NaN();
        const bool foreign_now = foreign_[NoiseCloudTiling] || foreign_[NoiseCloudWindScale] ||
                                 (was_written ? (cur_t != last_[NoiseCloudTiling] || cur_w != last_[NoiseCloudWindScale])
                                              : (cur_t != baseline_[NoiseCloudTiling] || cur_w != baseline_[NoiseCloudWindScale]));
        State st_t = State::Idle, st_w = State::Idle;
        if (!refreshed_) {
            st_t = own_t ? State::Waiting : State::Idle;
            st_w = own_w ? State::Waiting : State::Idle;
        } else if (foreign_now) {
            foreign_[NoiseCloudTiling] = foreign_[NoiseCloudWindScale] = true;
            written_[NoiseCloudTiling] = written_[NoiseCloudWindScale] = false;
            st_t = st_w = State::Foreign;
        } else if (own_either) {
            if (stale) {
                next_any_written |= was_written;
            } else {
                const Step* steps = s->steps.data();
                float target_t = base_t, target_w = base_w;
                bool ok_t = !own_t || evaluate(steps + s->fields[NoiseCloudTiling].begin, steps + s->fields[NoiseCloudTiling].end, base_t, &target_t);
                bool ok_w = !own_w || evaluate(steps + s->fields[NoiseCloudWindScale].begin, steps + s->fields[NoiseCloudWindScale].end, base_w, &target_w);
                const float new_inv_t = (ok_t && std::isfinite(target_t) && target_t != 0.0f) ? (1.0f / target_t) : std::numeric_limits<float>::quiet_NaN();
                const float new_wpt = (ok_t && ok_w && std::isfinite(new_inv_t) && std::isfinite(target_w)) ? (target_w * new_inv_t)
                                                                                                             : std::numeric_limits<float>::quiet_NaN();
                if (!std::isfinite(new_inv_t) || !std::isfinite(new_wpt)) {
                    if (was_written) {
                        if (cur_t != baseline_[NoiseCloudTiling]) store(pt, baseline_[NoiseCloudTiling]);
                        if (cur_w != baseline_[NoiseCloudWindScale]) store(pw, baseline_[NoiseCloudWindScale]);
                    }
                    written_[NoiseCloudTiling] = written_[NoiseCloudWindScale] = false;
                    st_t = own_t ? State::NotFinite : State::Idle;
                    st_w = own_w ? State::NotFinite : State::Idle;
                } else {
                    const uint32_t bt = bits(new_inv_t), bw = bits(new_wpt);
                    if (cur_t != bt) store(pt, bt);
                    if (cur_w != bw) store(pw, bw);
                    written_[NoiseCloudTiling] = own_t;
                    written_[NoiseCloudWindScale] = own_w;
                    last_[NoiseCloudTiling] = bt;
                    last_[NoiseCloudWindScale] = bw;
                    st_t = own_t ? State::Applied : State::Idle;
                    st_w = own_w ? State::Applied : State::Idle;
                }
            }
        } else if (was_written) {
            if (cur_t != baseline_[NoiseCloudTiling]) store(pt, baseline_[NoiseCloudTiling]);
            if (cur_w != baseline_[NoiseCloudWindScale]) store(pw, baseline_[NoiseCloudWindScale]);
            st_t = written_[NoiseCloudTiling] ? State::Restored : State::Idle;
            st_w = written_[NoiseCloudWindScale] ? State::Restored : State::Idle;
            any_restored = true;
            written_[NoiseCloudTiling] = written_[NoiseCloudWindScale] = false;
        }
        next_any_written |= written_[NoiseCloudTiling] || written_[NoiseCloudWindScale];
        if (!stale || !own_either) {
            const float live_inv_t = as_float(load(pt));
            const float live_wpt = as_float(load(pw));
            const float live_t = (std::isfinite(live_inv_t) && live_inv_t != 0.0f) ? (1.0f / live_inv_t) : 0.0f;
            const float live_w = (std::isfinite(live_t) && std::isfinite(live_wpt)) ? (live_wpt * live_t) : 0.0f;
            a.state[NoiseCloudTiling] = st_t;
            a.state[NoiseCloudWindScale] = st_w;
            a.game[NoiseCloudTiling] = std::isfinite(base_t) ? base_t : 0.0f;
            a.game[NoiseCloudWindScale] = std::isfinite(base_w) ? base_w : 0.0f;
            a.value[NoiseCloudTiling] = live_t;
            a.value[NoiseCloudWindScale] = live_w;
        }
    }

    if (dirty && l.materials) store(fog + l.dirty, load(fog + l.dirty) | dirty);  // only Kiln's materials' bits; every other bit as it was

    // 3. The height pair: the game stored it from its blended source just before this point in this update (the site's static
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
        } else if (owned && !stale) {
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
            any_restored = true;
        }
        written_[f] = st == State::Applied;
        next_any_written |= written_[f];
        a.state[f] = st;
        a.game[f] = as_float(fresh);
        a.value[f] = as_float(load(p));
    }

    any_written_ = next_any_written;
    idle_ack_needed_ = !owned_any && !any_written_ && any_restored;
    if (!stale) {
        last_seq_ = a.seq;
        board_.write(a);
        if (!owned_any && !any_written_ && !idle_ack_needed_) {
            idle_seq_.store(a.seq, std::memory_order_relaxed);
            idle_.store(true, std::memory_order_release);
        }
    }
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

Layout derive(const Constants& c, bool live, bool height, const Places& res, std::string* why_live, std::string* why_height,
              bool fade, bool noise, std::string* why_fade, std::string* why_noise) {
    Layout l;
    std::string local_why_fade, local_why_noise;
    std::string* wf = why_fade ? why_fade : &local_why_fade;
    std::string* wn = why_noise ? why_noise : &local_why_noise;
    why_live->clear(), why_height->clear(), wf->clear(), wn->clear();
    std::vector<Copy> copies;
    int64_t gen = 0, dirty = 0, r0 = 0, l0 = 0, rl = 0, ll = 0;
    const bool has_gen = cst(c, "fog/live.generation", &gen);
    if (has_gen) l.generation = static_cast<uint32_t>(gen);

    if (!live) {
        *why_live = "this game build does not qualify render.fog_live (sigdb client.d/fog-live.json)";
    } else if (!has_gen || !cst(c, "fog/live.dirty", &dirty) || !cst(c, "fog/res.materials", &r0) ||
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
            // Optional per-material noiseBlend inside the same 16-byte material copies (stays off cleanly if absent in older fakes).
            if (l.materials) {
                bool nb_ok = true;
                int64_t nb0 = -1;
                for (size_t m = 0; m < kMaterials; ++m) {
                    const size_t f = DecorativeNoiseBlend + m;
                    const int64_t p = res.ok[f] ? map_place(copies, res.at[f]) : -1;
                    if (p < 0) { nb_ok = false; break; }
                    const int64_t rel = p - (base + static_cast<int64_t>(m) * stride);
                    if (rel < 0 || rel + 4 > stride || rel == static_cast<int64_t>(l.extinction) || rel == static_cast<int64_t>(l.density)) {
                        nb_ok = false; break;
                    }
                    if (m == 0) nb0 = rel;
                    else if (rel != nb0) { nb_ok = false; break; }
                }
                if (nb_ok && nb0 >= 0) l.noise_blend = static_cast<uint32_t>(nb0), l.has_noise_blend = true;
            }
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

    int64_t r_fs = 0, r_fe = 0, r_fp = 0, l_fsl = 0, l_fof = 0, l_fp = 0;
    if (!fade) {
        *wf = "this game build does not qualify render.fog_fade (sigdb client.d/fog-live.json)";
    } else if (!has_gen || !cst(c, "fog/res.camera_fade_scale", &r_fs) || !cst(c, "fog/res.camera_fade_end", &r_fe) ||
               !cst(c, "fog/res.camera_fade_power", &r_fp) || !cst(c, "fog/live.camera_fade_slope", &l_fsl) ||
               !cst(c, "fog/live.camera_fade_offset", &l_fof) || !cst(c, "fog/live.camera_fade_power", &l_fp)) {
        *wf = "a capture of render.fog_fade did not resolve";
    } else if (!res.ok[CameraFadeSlope] || res.at[CameraFadeSlope] != static_cast<uint32_t>(r_fe) ||
               !res.ok[CameraFadeOffset] || res.at[CameraFadeOffset] != static_cast<uint32_t>(r_fs) ||
               !res.ok[CameraFadePower] || res.at[CameraFadePower] != static_cast<uint32_t>(r_fp)) {
        *wf = "the game's reflection does not match the captured camera fade-out resource offsets";
    } else {
        l.camera_fade_slope = static_cast<uint32_t>(l_fsl);
        l.camera_fade_offset = static_cast<uint32_t>(l_fof);
        l.camera_fade_power = static_cast<uint32_t>(l_fp);
        l.fade = true;
    }

    int64_t r_dxy = 0, l_dxy = 0, r_dz = 0, l_dz = 0, r_dm = 0, l_dm = 0;
    int64_t r_ct = 0, l_ct = 0, r_cw = 0, l_cw = 0, r_bs = 0, l_bs = 0, r_bm = 0, l_bm = 0;
    if (!noise) {
        *wn = "this game build does not qualify render.fog_noise (sigdb client.d/fog-live.json)";
    } else if (!has_gen || !cst(c, "fog/res.detail_noise_xy", &r_dxy) || !cst(c, "fog/live.detail_noise_xy", &l_dxy) ||
               !cst(c, "fog/res.detail_noise_z", &r_dz) || !cst(c, "fog/live.detail_noise_z", &l_dz) ||
               !cst(c, "fog/res.detail_noise_morph", &r_dm) || !cst(c, "fog/live.detail_noise_morph", &l_dm) ||
               !cst(c, "fog/res.cloud_noise_tiling", &r_ct) || !cst(c, "fog/live.cloud_noise_inv_tiling", &l_ct) ||
               !cst(c, "fog/res.cloud_noise_wind", &r_cw) || !cst(c, "fog/live.cloud_noise_wind_scale", &l_cw) ||
               !cst(c, "fog/res.barrier_noise_scale", &r_bs) || !cst(c, "fog/live.barrier_noise_scale", &l_bs) ||
               !cst(c, "fog/res.barrier_noise_morph", &r_bm) || !cst(c, "fog/live.barrier_noise_morph", &l_bm)) {
        *wn = "a capture of render.fog_noise did not resolve";
    } else {
        const std::vector<Copy> nc = {{r_dxy, 8, l_dxy}, {r_dz, 4, l_dz}, {r_dm, 4, l_dm}, {r_bs, 4, l_bs}, {r_bm, 4, l_bm}};
        const int64_t dx = res.ok[NoiseDetailScaleX] ? map_place(nc, res.at[NoiseDetailScaleX]) : -1;
        const int64_t dy = res.ok[NoiseDetailScaleY] ? map_place(nc, res.at[NoiseDetailScaleY]) : -1;
        const int64_t dz = res.ok[NoiseDetailScaleZ] ? map_place(nc, res.at[NoiseDetailScaleZ]) : -1;
        const int64_t dm = res.ok[NoiseDetailMorphSpeed] ? map_place(nc, res.at[NoiseDetailMorphSpeed]) : -1;
        const int64_t bs = res.ok[NoiseBarrierScale] ? map_place(nc, res.at[NoiseBarrierScale]) : -1;
        const int64_t bm = res.ok[NoiseBarrierMorphSpeed] ? map_place(nc, res.at[NoiseBarrierMorphSpeed]) : -1;
        if (dx < 0 || dy < 0 || dz < 0 || dm < 0 || bs < 0 || bm < 0 ||
            !res.ok[NoiseCloudTiling] || res.at[NoiseCloudTiling] != static_cast<uint32_t>(r_ct) ||
            !res.ok[NoiseCloudWindScale] || res.at[NoiseCloudWindScale] != static_cast<uint32_t>(r_cw)) {
            *wn = "the game's reflection places a noise field outside the captured noise copies";
        } else {
            l.detail_noise_x = static_cast<uint32_t>(dx);
            l.detail_noise_y = static_cast<uint32_t>(dy);
            l.detail_noise_z = static_cast<uint32_t>(dz);
            l.detail_noise_morph = static_cast<uint32_t>(dm);
            l.cloud_noise_inv_tiling = static_cast<uint32_t>(l_ct);
            l.cloud_noise_wind_scale = static_cast<uint32_t>(l_cw);
            l.barrier_noise_scale = static_cast<uint32_t>(bs);
            l.barrier_noise_morph = static_cast<uint32_t>(bm);
            l.noise = true;
        }
    }

    // Per-part validation, then cross-group overlap check.
    auto check_part = [&](bool& on, std::string* why_out, auto make_only) {
        if (!on) return;
        Layout sub = make_only(l);
        if (!layout_ok(sub, why_out)) on = false;
    };
    check_part(l.materials, why_live, [](Layout x) { x.height = x.fade = x.noise = false; return x; });
    if (!l.materials) l.has_noise_blend = false;
    check_part(l.height, why_height, [](Layout x) { x.materials = x.has_noise_blend = x.fade = x.noise = false; return x; });
    check_part(l.fade, wf, [](Layout x) { x.materials = x.has_noise_blend = x.height = x.noise = false; return x; });
    check_part(l.noise, wn, [](Layout x) { x.materials = x.has_noise_blend = x.height = x.fade = false; return x; });
    std::string why;
    if (!layout_ok(l, &why)) {  // cross-group overlap
        if (l.materials) *why_live = why;
        if (l.height) *why_height = why;
        if (l.fade) *wf = why;
        if (l.noise) *wn = why;
        l.materials = l.has_noise_blend = l.height = l.fade = l.noise = false;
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
        const bool rendered = f >= DecorativeNoiseBlend;
        if (std::none_of(fo->chain.begin(), fo->chain.end(), [rendered](const ChainRow& r) {
                return rendered ? r.kind == WriterKind::Registry : is_live_registry_row(r);
            })) continue;
        if (!available(l, f)) {
            p.refused[f] = "this game build's layout does not prove the field's place";
            continue;
        }
        if (!is_live_only(f)) {
            const double v = fo->result.as_double();
            if (!fo->result.numeric() || !std::isfinite(v) || std::fabs(v) > std::numeric_limits<float>::max()) {
                p.refused[f] = "the composed value is no finite 32-bit float";
                continue;
            }
            Step s;
            s.set = true, s.value = v;
            p.snap.own(f, {s});
            p.owned_any = true;
            continue;
        }
        // Live-only fields (height, noiseBlend, cameraFade, noise): evaluate live steps directly over the renderer's
        // baseline (or fresh height sample) so shares of the game's value work accurately and never compound.
        std::vector<ChainRow> bands[2];
        bool other = false;
        for (const ChainRow& r : fo->chain) {
            if (r.kind != WriterKind::Registry) continue;
            if (!rendered && !is_live_registry_row(r)) other = true;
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
