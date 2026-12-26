// SPDX-License-Identifier: MIT
// kiln.content registry: the fog registry's render back-end (live fog).
//
// game:fog's GameStart edits stay the boot back-end's: they are written into the game's fog resource before the renderer
// first copies it (regmap/common/fog.json, unchanged). This file is the second, stage-specific route: a WorldLoad edit or a
// live change (kiln.registry.live) of a fog field reaches the renderer's own copy of the values, where the game's fog
// update has just refreshed it, once per update and on the thread that runs it.
//
//   tick side    the live back-end composes each live change in registry order, compiles the fields into number
//                steps (compile) and publishes one immutable Snapshot (Channel::publish).
//   render side  Renderer::update runs inside the game's fog update, after its last store of the height pair and before
//                anything consumes the cache's dirty bits. When no mod owns a fog field and nothing awaits restoration or
//                an idle ack, the update exits without reading or writing fog memory (zero per-frame work when unused).
//                Otherwise it reads the newest snapshot without a lock, an allocation, a managed call or a log line, and
//                writes only the fields the snapshot owns:
//                - the 15 boot-mapped resource fields (five materials' density/extinction, three kinds of weather, two
//                  barriers) take their composed values. The game copy supplies the baseline for ownership checks and
//                  restoration, refreshed on each resource copy. A changed or restored material gets its dirty bit ORed in
//                  so the game rebuilds its instances. Other bits are preserved.
//                - the five material noiseBlend fields share the same 16-byte material copies and dirty bits, evaluated
//                  over the game's baseline so live relative edits never compound.
//                - the camera fade-out pair (slope, offset) and power (render.fog_fade) and the detail/cloud/barrier
//                  noise fields (render.fog_noise) are evaluated over the game's baseline captured from the fog object on
//                  resource copy (with cloud tiling/wind converted to and from the renderer's 1/tiling and wind/tiling
//                  slots) and restored bit-for-bit when ownership ends.
//                - the two height fields are evaluated over the game's fresh pair every update (the game stores it from
//                  its blended source just before), never over Kiln's own last output, so nothing compounds. Restoring
//                  them is to stop writing: the game's next store puts its own value back;
//                - a value another writer changed after Kiln's write is left as that writer made it (Foreign), never
//                  overwritten nor restored; a value Kiln restores is put back only while the bytes are still Kiln's last.
//                What it did is published on the AckBoard (a seqlock), which the tick side reads for reports and reads.
//   lifetime     the renderer's fog object is tracked by address, its retirement, its resource handle and the resource
//                generation the game keeps in it. Another object (or a new creation at the same address) drops every
//                ownership without touching memory of the old one: the old object's values were never restored through
//                a stale pointer, because every write happens inside the game's own update of the object it is given.
//
// Every offset comes from the running build (sigdb/symbols/client.d/fog-live.json); Layout carries them, none is Kiln's.
// Plain data in, plain data out: no game call, no service table (the content service installs the hook and the layout).
#pragma once
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <map>
#include <memory>
#include <mutex>
#include <string>
#include <vector>

#include "compose.h"

namespace kc::registry::fog {

inline constexpr size_t kFields = 33;
inline constexpr size_t kMaterials = 5;
inline constexpr size_t kResourceFields = 15;  // the 15 boot-mapped resource fields (decorative..barrier)

// The schema's fields of game:fog (schema/registry/fog.json), in this order everywhere below.
enum Field : uint8_t {
    DecorativeDensity, DecorativeExtinction, DangerousDensity, DangerousExtinction, DeadlyDensity, DeadlyExtinction,
    CloudDensity, CloudExtinction, TreesDensity, TreesExtinction, WeatherRain, WeatherSnow, WeatherBlizzard,
    BarrierDangerous, BarrierDeadly, HeightDensity, HeightExtinction,
    // 1.0: material noiseBlend (same 16-byte material copies & dirty bits), camera fade pair + power, and noise fields.
    DecorativeNoiseBlend, DangerousNoiseBlend, DeadlyNoiseBlend, CloudNoiseBlend, TreesNoiseBlend,
    CameraFadeSlope, CameraFadeOffset, CameraFadePower,
    NoiseDetailScaleX, NoiseDetailScaleY, NoiseDetailScaleZ, NoiseDetailMorphSpeed,
    NoiseCloudTiling, NoiseCloudWindScale, NoiseBarrierScale, NoiseBarrierMorphSpeed,
};
const char* field_name(size_t f);          // "decorative.density"
int field_index(const std::string& name);  // -1: not one of game:fog's fields
inline bool is_height(size_t f) { return f == HeightDensity || f == HeightExtinction; }
inline bool is_noise_blend(size_t f) { return f >= DecorativeNoiseBlend && f <= TreesNoiseBlend; }
inline bool is_fade(size_t f) { return f >= CameraFadeSlope && f <= CameraFadePower; }
inline bool is_noise(size_t f) { return f >= NoiseDetailScaleX && f <= NoiseBarrierMorphSpeed; }
inline bool is_cloud_noise(size_t f) { return f == NoiseCloudTiling || f == NoiseCloudWindScale; }
inline bool is_live_only(size_t f) { return f >= HeightDensity; }  // The renderer handles these fields.
inline int material_of(size_t f) {
    if (f < 2 * kMaterials) return static_cast<int>(f / 2);
    if (is_noise_blend(f)) return static_cast<int>(f - DecorativeNoiseBlend);
    return -1;
}  // its dirty bit; -1: none

// Where the renderer's fog object keeps each value on this build: sigdb constants, captured from the instructions that use
// them (fog-live.json). `materials`: the 15 resource fields' places are proven (render.fog_live; `has_noise_blend` when
// reflection also places materials[i].noiseBlend inside the 16-byte copy); `height`: the height pair and its blended source
// (render.fog_height); `fade`: camera fade slope/offset/power (render.fog_fade); `noise`: detail/cloud/barrier noise
// (render.fog_noise). A field whose part is not proven is Unavailable, never written.
struct Layout {
    uint32_t material = 0, material_stride = 0, extinction = 0, density = 0, noise_blend = 0;
    uint32_t rain = 0, snow = 0, blizzard = 0, barrier_dangerous = 0, barrier_deadly = 0;
    uint32_t height_extinction = 0, height_density = 0, height_extinction_source = 0, height_density_source = 0;
    uint32_t camera_fade_slope = 0, camera_fade_offset = 0, camera_fade_power = 0;
    uint32_t detail_noise_x = 0, detail_noise_y = 0, detail_noise_z = 0, detail_noise_morph = 0;
    uint32_t cloud_noise_inv_tiling = 0, cloud_noise_wind_scale = 0;
    uint32_t barrier_noise_scale = 0, barrier_noise_morph = 0;
    uint32_t dirty = 0, generation = 0;
    bool materials = false, has_noise_blend = false, height = false, fade = false, noise = false;
};
// The layout's own consistency (each place 4-byte aligned, inside a sane object, all enabled places and the dirty/generation
// fields apart from each other). false + *why: that part stays off on this build.
bool layout_ok(const Layout& l, std::string* why);
uint32_t offset_of(const Layout& l, size_t f);
bool available(const Layout& l, size_t f);

// One number operation of a float field (ir.h Op), as op_result computes it: set, or v * mul + add, then min, max,
// raiseOnly, lowerOnly. `band_end`: the value is a 32-bit float again after this step (a store band's end: generation 0's rows,
// then generation 1's, as the live back-end's two layers store them).
struct Step {
    bool set = false;
    double value = 0, mul = 1, add = 0, min = 0, max = 0;
    bool has_min = false, has_max = false, raise_only = false, lower_only = false;
    bool band_end = false;
};
// The rows of one band as steps (a float field's plain and relative ops). false + *why: a row the render back-end cannot
// evaluate (a list, an element, "base": "game", a non-number value): the field is refused, never half-written.
bool compile(const std::vector<ChainRow>& rows, std::vector<Step>* out, std::string* why);
// The steps over `base`. false: a step's result is not finite, or the value is no finite 32-bit float (*out unchanged).
bool evaluate(const Step* begin, const Step* end, float base, float* out);

// What the tick side hands the render side: immutable once published.
struct Snapshot {
    uint64_t seq = 0;       // the publication's number (Channel::publish sets it; 1, 2, ...)
    uint64_t world = 0;     // the live world it is for (0: no world: Kiln owns nothing, everything owned goes back)
    uint64_t disarmed = 0;  // last world-0 publication, even if a new client published before the next update
    bool owns_any = false;  // true iff world != 0 and at least one field is owned
    struct Slot {
        bool owned = false;
        uint32_t begin = 0, end = 0;  // its steps in `steps`
    };
    Slot fields[kFields] = {};
    std::vector<Step> steps;
};
// Builds a snapshot field by field (the tick side, under the store's lock).
struct SnapshotBuilder {
    std::vector<std::vector<Step>> programs = std::vector<std::vector<Step>>(kFields);
    bool owned[kFields] = {};
    void own(size_t f, const std::vector<Step>& band);  // appends one band (its last step marked band_end)
    std::shared_ptr<Snapshot> build(uint64_t world) const;  // handed to Channel::publish
};

// The newest snapshot, for one or more readers that never wait and never free.
class Channel {
public:
    // Tick side. The snapshot replaces the current one; older ones are freed once no reader is inside.
    uint64_t publish(std::shared_ptr<Snapshot> s);
    void collect();  // frees what no reader can hold any more (publish calls it; the world tick may)
    uint64_t seq() const { return seq_.load(std::memory_order_acquire); }
    std::shared_ptr<const Snapshot> current() const;  // tick side: the last published (null: none)
    size_t kept() const;                              // tests: snapshots kept alive
    // Render side: wait-free, allocation-free.
    const Snapshot* enter() const;
    void leave() const;

private:
    mutable std::atomic<uint32_t> readers_{0};
    std::atomic<const Snapshot*> cur_{nullptr};
    std::atomic<uint64_t> seq_{0};
    mutable std::mutex m_;  // tick side only
    std::vector<std::shared_ptr<const Snapshot>> keep_;
};

// What the render side did with each field at its last update.
enum class State : uint8_t {
    Idle,         // not owned: the game's value stands
    Applied,      // Kiln's value is in the renderer's copy
    Restored,     // Kiln's earlier value came out: the game's value is back
    Foreign,      // another writer changed the value after Kiln's: theirs is kept, Kiln's is not written (Skipped)
    NotFinite,    // the result is no finite 32-bit float: the game's value stands
    Stale,        // a height value the game did not store fresh in this update: nothing written
    Unavailable,  // this build's layout does not prove the field's place
    Waiting,      // owned, but the game has not copied its fog resource into this object yet: nothing written
};
const char* state_name(State s);
struct Ack {
    uint64_t seq = 0;        // the snapshot the last update read (0: none yet)
    uint64_t world = 0;      // its world
    uint64_t updates = 0;    // updates the render side ran (every call that reached the object)
    uint64_t object = 0;     // the fog object's address (0: none seen)
    State state[kFields] = {};
    float value[kFields] = {};  // what the renderer's copy holds after the update
    float game[kFields] = {};   // the game's own value: the baseline the game copied, or the fresh height sample
};
// Written by the render side alone, read by anyone (a seqlock of atomics: no lock, no torn read).
class AckBoard {
public:
    void write(const Ack& a);
    Ack read() const;  // a consistent copy
    uint64_t updates() const { return updates_.load(); }  // a watermark only, including an update in flight
private:
    std::atomic<uint64_t> version_{0};
    std::atomic<uint64_t> seq_{0}, world_{0}, updates_{0}, object_{0};
    std::atomic<uint8_t> state_[kFields] = {};
    std::atomic<uint32_t> value_[kFields] = {}, game_[kFields] = {};
};

// The render side. One per process; update runs inside the game's fog update.
class Renderer {
public:
    explicit Renderer(const Channel* channel) : channel_(channel) {}
    // Only the primary frame calls update. A retire notification invalidates even a reused
    // address with the same resource handle and generation. Neither callback waits.
    void retire(uint8_t* fog) {
        if (object_.compare_exchange_strong(fog, nullptr)) idle_.store(false, std::memory_order_release);
    }
    bool tracking(const Ack& a) const {
        return a.object && reinterpret_cast<uintptr_t>(object_.load()) == a.object && a.updates >= object_since_.load();
    }
    // Wait-free check for callers (fog_live.cpp): true when no field is owned, nothing awaits restore or an idle ack, and
    // the snapshot sequence has not changed since going idle.
    bool is_idle(uint64_t seq) const {
        return idle_.load(std::memory_order_acquire) && idle_seq_.load(std::memory_order_relaxed) == seq;
    }
    void update(uint8_t* fog, const Layout& l, uint64_t lifetime, uint64_t frame_seq = UINT64_MAX);
    const AckBoard& board() const { return board_; }

private:
    void reset(uint8_t* fog, const Layout& l, uint64_t lifetime);
    const Channel* channel_;
    std::atomic_flag busy_ = ATOMIC_FLAG_INIT;
    AckBoard board_;
    std::atomic<uint8_t*> object_{nullptr};
    std::atomic<uint64_t> object_since_{0};  // invalidate the old ack even during reset at a reused address
    std::atomic<bool> idle_{false};
    std::atomic<uint64_t> idle_seq_{0};
    // render-side state, touched only inside update
    uint64_t lifetime_ = 0, updates_ = 0, last_seq_ = 0;
    uint32_t generation_ = 0;
    bool refreshed_ = false;
    bool any_written_ = false;
    bool idle_ack_needed_ = false;
    uint32_t baseline_[kFields] = {};
    bool foreign_[kFields] = {};
    bool written_[kFields] = {};
    uint32_t last_[kFields] = {};
};

// ---- this build's layout: fog-live.json's captures paired with the game's reflection ----
// The resolved sigdb constants of fog-live.json by name (a name that did not resolve is absent).
using Constants = std::map<std::string, int64_t>;
// Each field's offset in keen::VolumetricFog3Resource, from the game's reflection by the field's regmap path
// (regmap/common/fog.json): ok[f] false when the path names nothing 4 bytes long on this build.
struct Places {
    bool ok[kFields] = {};
    uint32_t at[kFields] = {};
};
// The renderer's places of the 33 fields: each resource offset mapped through the captured copy that moves it into the object
// (the five materials, the weather extinctions, the barriers' first 16 bytes, the height material, the camera fade pair + power,
// and the detail/cloud/barrier noise), plus the height pair's sources from the tail's stores. live / height / fade / noise:
// whether the build qualifies each feature. A part whose captures, reflection or consistency fail stays off with its reason;
// the other parts are unaffected.
Layout derive(const Constants& c, bool live, bool height, const Places& res, std::string* why_live, std::string* why_height,
              bool fade = false, bool noise = false, std::string* why_fade = nullptr, std::string* why_noise = nullptr);

// ---- what the registry composes for game:fog, as the render side's snapshot ----
// A field is owned while its chain contains a row appended by a live point (WorldLoad or a live change).
//  - a boot-mapped resource field (0..14) takes the field's composed value (every registry row in registry order over the
//    value below the registry, GameStart rows included): the boot back-end already wrote the GameStart rows into the
//    resource the renderer copies, so evaluating them again over that copy would apply them twice;
//  - a renderer field (height, noiseBlend, cameraFade, noise) evaluates its rows over the game's own live baseline (or
//    fresh height sample), generation 0's rows as one band, generation 1's as the next, so relative edits never compound.
// Startup rows for fade and noise are renderer edits too. Height accepts only live rows.
struct Plan {
    SnapshotBuilder snap;
    bool owned_any = false;
    std::string refused[kFields];  // an owned field the snapshot cannot carry (left unowned): why
};
// fields: game:fog's outcomes by field name (registry::Result::fields of registry "fog"); l: this build's layout
Plan plan(const std::map<std::string, const FieldOutcome*>& fields, const Layout& l);

}  // namespace kc::registry::fog
