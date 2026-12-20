// SPDX-License-Identifier: MIT
// kiln.content registry: the fog registry's render back-end (Kiln 1.0, live fog).
//
// game:fog's GameStart edits stay the boot back-end's: they are written into the game's fog resource before the renderer
// first copies it (regmap/common/fog.json, unchanged). This file is the second, stage-specific route: a WorldLoad edit or a
// live change (kiln.registry.live) of a fog field reaches the renderer's own copy of the values, where the game's fog
// update has just refreshed it, once per update and on the thread that runs it.
//
//   tick side    the live back-end composes the fields' rows from its live points ("live:<handle>:" sources) in registry
//                order, compiles them into number steps (compile) and publishes one immutable Snapshot (Channel::publish).
//   render side  Renderer::update runs inside the game's fog update, after its last store of the height pair and before
//                anything consumes the cache's dirty bits. It reads the newest snapshot without a lock, an allocation, a
//                managed call or a log line, and writes only the fields the snapshot owns:
//                - the 15 resource fields (five materials, three kinds of weather, two barriers) are evaluated over the
//                  values the game itself copied from its resource (the baseline, taken again whenever the game copies
//                  the resource again); a material it changes or restores gets its dirty bit ORed in, so the game rebuilds
//                  that material's instances; no other bit is touched;
//                - the two height fields are evaluated over the game's fresh pair every update (the game stores it from
//                  its blended source just before), never over Kiln's own last output, so nothing compounds. Restoring
//                  them is to stop writing: the game's next store puts its own value back;
//                - a value another writer changed after Kiln's write is left as that writer made it (Foreign), never
//                  overwritten nor restored; a value Kiln restores is put back only while the bytes are still Kiln's last.
//                What it did is published on the AckBoard (a seqlock), which the tick side reads for reports and reads.
//   lifetime     the renderer's fog object is tracked by address, the creation count the caller gives and the resource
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
#include <memory>
#include <mutex>
#include <string>
#include <vector>

#include "compose.h"

namespace kc::registry::fog {

inline constexpr size_t kFields = 17;
inline constexpr size_t kMaterials = 5;
inline constexpr size_t kResourceFields = 15;  // the fields before the height pair: the boot back-end's on every build

// The schema's fields of game:fog (schema/registry/fog.json), in this order everywhere below.
enum Field : uint8_t {
    DecorativeDensity, DecorativeExtinction, DangerousDensity, DangerousExtinction, DeadlyDensity, DeadlyExtinction,
    CloudDensity, CloudExtinction, TreesDensity, TreesExtinction, WeatherRain, WeatherSnow, WeatherBlizzard,
    BarrierDangerous, BarrierDeadly, HeightDensity, HeightExtinction,
};
const char* field_name(size_t f);         // "decorative.density"
int field_index(const std::string& name);  // -1: not one of game:fog's fields
inline bool is_height(size_t f) { return f == HeightDensity || f == HeightExtinction; }
inline int material_of(size_t f) { return f < 2 * kMaterials ? static_cast<int>(f / 2) : -1; }  // its dirty bit; -1: none

// Where the renderer's fog object keeps each value on this build: sigdb constants, captured from the instructions that use
// them (fog-live.json). `materials`: the 15 resource fields' places are proven (render.fog.live); `height`: the height pair and
// its blended source are (render.fog.height). A field whose part is not proven is Unavailable, never written.
struct Layout {
    uint32_t material = 0, material_stride = 0, extinction = 0, density = 0;  // material i: material + i * stride + (extinction|density)
    uint32_t rain = 0, snow = 0, blizzard = 0, barrier_dangerous = 0, barrier_deadly = 0;
    uint32_t height_extinction = 0, height_density = 0, height_extinction_source = 0, height_density_source = 0;
    uint32_t dirty = 0, generation = 0;
    bool materials = false, height = false;
};
// The layout's own consistency (each place 4-byte aligned, inside a sane object, the 15 places and the dirty mask apart from
// each other and from the height pair). false + *why: the render back-end stays off on this build.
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
    uint64_t seq = 0;    // the publication's number (Channel::publish sets it; 1, 2, ...)
    uint64_t world = 0;  // the live world it is for (0: no world: Kiln owns nothing, everything owned goes back)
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
    std::shared_ptr<const Snapshot> build(uint64_t world) const;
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
    // fog: the object the game updates (its own pointer at the site); lifetime: how many times the game created one (0 when the
    // build gives no creation hook: the address and the generation then tell objects apart). A second thread arriving while
    // one is inside writes nothing and never waits.
    void update(uint8_t* fog, const Layout& l, uint64_t lifetime);
    const AckBoard& board() const { return board_; }

private:
    void reset(uint8_t* fog, const Layout& l, uint64_t lifetime);
    const Channel* channel_;
    std::atomic_flag busy_ = ATOMIC_FLAG_INIT;
    AckBoard board_;
    // render-side state, touched only inside update
    uint8_t* object_ = nullptr;
    uint64_t lifetime_ = 0, updates_ = 0;
    uint32_t generation_ = 0;
    bool tracked_ = false, refreshed_ = false;
    uint32_t baseline_[kResourceFields] = {};
    bool written_[kFields] = {};
    uint32_t last_[kFields] = {};
};

}  // namespace kc::registry::fog
