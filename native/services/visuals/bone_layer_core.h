// SPDX-License-Identifier: MIT
// gate: binder visuals (the bone layer's game-free part: the published tables the pose tap and the matrices hook read, the
// layer of one character and how it lies over a pose, what the game says of an actor, and the walk from a pose handle to its
// joints, all over offsets and pointers bone_layer.cpp hands it; tests/bone_layer_test.cpp)
//
// on_pose() and on_matrices() run on the game's workers for every animated thing, every frame. They read one published
// table and nothing else: no lock, no log, no allocation, and out after one lookup for everything that isn't in it.
#pragma once
#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <memory>
#include <thread>
#include <unordered_map>
#include <utility>
#include <vector>

#include "body_proportions_core.h"
#include "bone_clip_core.h"
#include "kiln_api.h"
#include "services/kiln_bone_layer.h"

namespace kbl {

// kiln-game-value: not a game value: how many slots a published table starts with; it doubles when it is half full
constexpr uint32_t kFirstSlots = 256;

// A map from a pointer (or an id) to a value that readers on any thread look in without a lock: two tables, the one
// writer fills the one nobody reads and flips. A key that isn't there costs the reader loads only, nothing is written.
// It grows with its rows. A table it has outgrown stays until the map goes: a reader may still be looking through it.
template <class T>
class Published {
public:
    Published() {
        for (auto& table : tables_) {
            made_.push_back(std::make_unique<Table>(kFirstSlots));
            table.store(made_.back().get());
        }
    }
    Published(const Published&) = delete;
    Published& operator=(const Published&) = delete;

    using Row = std::pair<uintptr_t, std::shared_ptr<const T>>;

    // Holds the table it was found in until it goes out of scope. Empty: the key has no value.
    class Hold {
    public:
        Hold() = default;
        Hold(std::atomic<uint32_t>* readers, const T* value) : readers_(readers), value_(value) {}
        Hold(Hold&& o) noexcept : readers_(std::exchange(o.readers_, nullptr)), value_(o.value_) {}
        Hold(const Hold&) = delete;
        Hold& operator=(const Hold&) = delete;
        Hold& operator=(Hold&&) = delete;
        ~Hold() {
            if (readers_) readers_->fetch_sub(1);
        }
        explicit operator bool() const { return readers_ != nullptr; }
        const T& operator*() const { return *value_; }
        const T* operator->() const { return value_; }

    private:
        std::atomic<uint32_t>* readers_ = nullptr;
        const T* value_ = nullptr;
    };

    Hold find(uintptr_t key) const {
        if (!key || !live_.load(std::memory_order_relaxed)) return {};
        for (;;) {
            const uint32_t flips = flips_.load();
            const uint32_t t = flips & 1;
            if (slot_of(*tables_[t].load(std::memory_order_acquire), key) < 0) {
                // the same table is the published one still: it isn't in there. Else the writer was in it: look again
                if (flips_.load() == flips) return {};
                continue;
            }
            readers_[t].fetch_add(1);
            if (flips_.load() != flips) {  // flipped meanwhile: the writer may be rewriting t now
                readers_[t].fetch_sub(1);
                continue;
            }
            const Table& table = *tables_[t].load(std::memory_order_acquire);
            const int i = slot_of(table, key);
            if (i < 0) {
                readers_[t].fetch_sub(1);
                return {};
            }
            return Hold(&readers_[t], table.value[i].get());
        }
    }

    // One writer at a time. Rows without a key or without a value are left out.
    void publish(const std::vector<Row>& rows) {
        if (rows.empty() && !live_.load()) return;  // empty already
        const uint32_t flips = flips_.load(), target = 1u - (flips & 1);
        while (readers_[target].load() != 0) std::this_thread::yield();
        Table* table = tables_[target].load();
        uint32_t slots = table->slots;
        while (slots / 2 < rows.size()) slots *= 2;
        if (slots != table->slots) {
            for (uint32_t i = 0; i < table->slots; ++i) table->value[i].reset();
            made_.push_back(std::make_unique<Table>(slots));
            table = made_.back().get();
            tables_[target].store(table);
        }
        for (uint32_t i = 0; i < slots; ++i) {
            // release: a reader that sees this 0 sees the flip before it too, and looks again
            table->key[i].store(0, std::memory_order_release);
            table->value[i].reset();
        }
        uint32_t n = 0;
        for (const Row& r : rows) {
            if (!r.first || !r.second) continue;
            uint32_t i = hash(r.first) & (slots - 1);
            while (table->key[i].load(std::memory_order_relaxed) && table->key[i].load(std::memory_order_relaxed) != r.first)
                i = (i + 1) & (slots - 1);
            if (!table->key[i].load(std::memory_order_relaxed)) ++n;
            table->value[i] = r.second;
            table->key[i].store(r.first, std::memory_order_release);
        }
        if (n > live_.load()) live_.store(n);
        flips_.store(flips + 1);
        live_.store(n);
    }

    uint32_t live() const { return live_.load(std::memory_order_relaxed); }

private:
    struct Table {
        explicit Table(uint32_t n)
            : slots(n), key(std::make_unique<std::atomic<uintptr_t>[]>(n)), value(std::make_unique<std::shared_ptr<const T>[]>(n)) {}
        const uint32_t slots;  // a power of two
        std::unique_ptr<std::atomic<uintptr_t>[]> key;
        std::unique_ptr<std::shared_ptr<const T>[]> value;
    };

    static uint32_t hash(uintptr_t key) {
        uint64_t h = static_cast<uint64_t>(key) * 0x9e3779b97f4a7c15ull;
        return static_cast<uint32_t>(h >> 32);
    }
    static int slot_of(const Table& table, uintptr_t key) {
        uint32_t i = hash(key) & (table.slots - 1);
        for (uint32_t n = 0; n < table.slots; ++n, i = (i + 1) & (table.slots - 1)) {
            const uintptr_t at = table.key[i].load(std::memory_order_acquire);
            if (at == key) return static_cast<int>(i);
            if (!at) return -1;
        }
        return -1;
    }

    std::vector<std::unique_ptr<Table>> made_;  // the writer's
    std::atomic<Table*> tables_[2];
    std::atomic<uint32_t> flips_{0};  // its last bit: the table that is read
    mutable std::atomic<uint32_t> readers_[2] = {0, 0};
    std::atomic<uint32_t> live_{0};
};

// One thing done to one bone.
struct Op {
    uint16_t joint = 0;
    bool code = false;  // a turn by code (added, or replacing); else a clip's bone (blended over)
    bool replaces = false;
    float weight = 0;
    kbc::Value value;
};

// What is laid over one character's pose this step.
struct Layer {
    std::vector<Op> ops;  // clips in their order, then turns by code in theirs
    bool kept[kJoints] = {};
    bool any_kept = false;
    bool sized = false;
    float hips_follow = 1;
    Sizes sizes;
    float height = 1;  // of the figure in a character preview; in the world the entity's transform has it
    bool empty() const { return ops.empty() && !sized; }
};

using Clips = std::unordered_map<uint32_t, std::shared_ptr<const kbc::Clip>>;

// Metres, factors and parts of a quaternion: nothing on a body is a thousand of any (own_pose_core.h and the files' readers
// draw the same line).
inline bool on_a_body(const float* v, size_t n) {
    for (size_t i = 0; i < n; ++i)
        if (!(std::fabs(v[i]) <= 1000.f)) return false;
    return true;
}
inline bool usable(const KilnBoneClipRow& r) {
    return r.clip && std::isfinite(r.weight) && std::isfinite(r.speed) && (std::isnan(r.place) || std::isfinite(r.place)) &&
           std::isfinite(r.fade_in) && std::isfinite(r.fade_out);
}
inline bool usable(const KilnBoneTurnRow& r) {
    return r.joint < kMaxJoints && !(r.flags & ~(KILN_BONE_TURN | KILN_BONE_PLACE | KILN_BONE_SIZE | KILN_BONE_REPLACES)) &&
           std::isfinite(r.weight) && on_a_body(r.turn, 4) && on_a_body(r.offset, 3) && on_a_body(r.scale, 3);
}

// What the game says of an actor: its state flags, and those its running action sequence sets and takes away.
struct ActorState {
    uint64_t state = 0, set = 0, unset = 0;
    bool plays = false;
};
// The state the game goes by (client 0x220ae0, docs/re/player-state.md): `state` alone misses whoever sits, sleeps or
// glides by an action sequence.
inline uint64_t effective(const ActorState& a) { return a.plays ? (a.state | a.set) & ~a.unset : a.state; }

// The clips a character plays and the bones turned by code, as they stand at `now_ms`, after what `out` has.
inline void build_layer(const Clips& clips, std::vector<KilnBoneClipRow> playing, std::vector<KilnBoneTurnRow> turns,
                        int64_t now_ms, Layer& out) {
    std::stable_sort(playing.begin(), playing.end(),
                     [](const KilnBoneClipRow& a, const KilnBoneClipRow& b) { return a.order < b.order; });
    std::stable_sort(turns.begin(), turns.end(),
                     [](const KilnBoneTurnRow& a, const KilnBoneTurnRow& b) { return a.order < b.order; });
    for (const KilnBoneClipRow& row : playing) {
        const auto found = clips.find(row.clip);
        if (found == clips.end()) continue;
        const kbc::Clip& clip = *found->second;
        const float weight = kbc::unit_range(row.weight) *
                             kbc::fade_of(now_ms, row.start_ms, row.end_ms, row.fade_in, row.fade_out);
        if (!(weight > 0)) continue;
        const kbc::Frame frame = kbc::frame_of(clip, now_ms, row.start_ms, row.speed, row.place);
        for (const kbc::Track& t : clip.tracks) {
            if (t.joint >= kJoints) continue;  // a bone of the clip's set, not the player's
            const float w = weight * t.weight;
            if (w > 0) out.ops.push_back({t.joint, false, false, w, clip.sample(t, frame)});
        }
        for (uint16_t j : clip.keeps) out.kept[j] = out.any_kept = true;
    }
    for (const KilnBoneTurnRow& row : turns) {
        const float weight = kbc::unit_range(row.weight);
        if (row.set || row.joint >= kJoints || !(weight > 0)) continue;
        Op op{row.joint, true, (row.flags & KILN_BONE_REPLACES) != 0, weight, {}};
        op.value.channels = static_cast<uint8_t>(row.flags & (KILN_BONE_TURN | KILN_BONE_PLACE | KILN_BONE_SIZE));
        op.value.turn = kbc::normalized({row.turn[0], row.turn[1], row.turn[2], row.turn[3]});
        op.value.place = {row.offset[0], row.offset[1], row.offset[2]};
        op.value.size = {row.scale[0], row.scale[1], row.scale[2]};
        if (op.value.channels) out.ops.push_back(op);
    }
}

// The layer over one pose of the player's skeleton.
inline void apply(const Pose& pose, const Layer& layer) {
    kbc::Quat before[kJoints];  // each bone's turn in the character's frame, as the game gave it
    if (layer.any_kept)
        for (uint32_t j = 0; j < kJoints; ++j)
            before[j] = has_parent(pose.parents, j) ? kbc::mul(before[pose.parents[j]], turn_of(pose, j)) : turn_of(pose, j);
    for (const Op& op : layer.ops) {
        const size_t at = size_t{op.joint} * kFloats;
        if (op.code)
            kbc::turn_by_code(pose.turns + at, pose.places + at, pose.sizes + at, op.value, op.replaces, op.weight);
        else
            kbc::blend(pose.turns + at, pose.places + at, pose.sizes + at, op.value, op.weight);
    }
    if (layer.any_kept) {
        kbc::Quat now[kJoints];
        for (uint32_t j = 0; j < kJoints; ++j) {
            const kbc::Quat up = has_parent(pose.parents, j) ? now[pose.parents[j]] : kbc::Quat{};
            if (!layer.kept[j]) {
                now[j] = kbc::mul(up, turn_of(pose, j));
                continue;
            }
            const kbc::Quat local = kbc::normalized(kbc::mul(conj(up), before[j]));
            float* t = pose.turns + size_t{j} * kFloats;
            t[0] = local.x, t[1] = local.y, t[2] = local.z, t[3] = local.w;
            now[j] = before[j];
        }
    }
    if (layer.sized) apply_lengths(pose, layer.sizes, layer.hips_follow);
    apply_height(pose, layer.height);
}

// ---- the game's memory, by offsets from the signatures ----
struct Layout {
    // the pose stack
    uint32_t stack_depth = 0, stack_joints = 0, stack_frame = 0, stack_buffer = 0;
    // a skeleton hierarchy
    uint32_t hierarchy_count = 0, hierarchy_parents = 0;
    // a graph instance: its graph has a second root (two evaluations a frame); evaluate even when nothing changed
    uint32_t two_pass = 0, force = 0;
};

template <class T>
T read(const uint8_t* at) {
    T v{};
    std::memcpy(&v, at, sizeof v);
    return v;
}

// What top_frame() saw when it refused a pose, for one diagnostic warning.
struct PoseReject {
    uint64_t depth = 0, stride = 0, frame = 0;
    uint32_t hierarchy_joints = 0;
    bool has_stack = false, has_hierarchy = false, has_buffer = false, has_parents = false;
};

// What on_pose() observed for a character in the published table (stack-local on the worker).
struct PoseNote {
    bool has_lengths = false;
    bool drew_lengths = false;
    bool two_pass = false;
    PoseReject reject{};
};

// The top frame of a pose stack, when it is one of the player's skeleton with something on it (at depth 0 the game reads
// its static tables). The stack stores ModelPose.alignedJointCount (104 for the 102-joint player skeleton, rounded up for
// SIMD) at stack_joints and strides turns, places and sizes by that count (initPoseStack 0x920670, anim/PoseStackTop
// 0x93e370). `parents` takes the hierarchy's kJoints parents.
inline bool top_frame(const uint8_t* stack, const Layout& at, Pose* out, uint16_t* parents, PoseReject* reject = nullptr) {
    const uint64_t depth = read<uint64_t>(stack + at.stack_depth);
    const uint64_t stride = read<uint64_t>(stack + at.stack_joints);
    const uint8_t* hierarchy = read<const uint8_t*>(stack);
    auto* buffer = read<uint8_t*>(stack + at.stack_buffer);
    const uint64_t frame = read<uint64_t>(stack + at.stack_frame);
    const uint32_t h_joints = hierarchy ? read<uint32_t>(hierarchy + at.hierarchy_count) : 0;
    const int32_t rel = hierarchy ? read<int32_t>(hierarchy + at.hierarchy_parents) : 0;
    const auto fail = [&] {
        if (reject) *reject = {depth, stride, frame, h_joints, true, hierarchy != nullptr, buffer != nullptr, rel != 0};
        return false;
    };
    if (!depth || stride < kJoints || stride > kMaxJoints) return fail();
    if (!hierarchy || !buffer || h_joints != kJoints) return fail();
    if (frame < stride * 3 * kFloats * sizeof(float)) return fail();
    // initPoseStack gives the buffer as a byte span. Check the whole frame before forming its address.
    const uint64_t room = read<uint64_t>(stack + at.stack_buffer + sizeof buffer);
    if (depth > room / frame || !rel) return fail();
    std::memcpy(parents, hierarchy + at.hierarchy_parents + rel, sizeof(uint16_t) * kJoints);
    uint8_t* top = buffer + (depth - 1) * frame;
    out->turns = reinterpret_cast<float*>(top);
    out->places = reinterpret_cast<float*>(top + size_t{stride} * kFloats * sizeof(float));
    out->sizes = reinterpret_cast<float*>(top + size_t{stride} * 2 * kFloats * sizeof(float));
    out->parents = parents;
    return true;
}

// How the game's memory is touched: runs `fn(context)`, false when it faulted. The DLL's catches the fault; a fault must
// never unwind past a held table, or its writer would wait for that reader for ever.
using Run = bool (*)(void (*fn)(void*), void* context);
inline bool run_plain(void (*fn)(void*), void* context) {
    fn(context);
    return true;
}

enum class Posed { NotOurs, NotThisPass, NotThisPose, Applied, Faulted };

// One finished pose of the graph evaluator under a layer: acts once a frame, in the last evaluation of the instance.
inline Posed lay_over(uint8_t* instance, const uint8_t* stack, uint8_t pass, const Layer& layer, const Layout& at,
                      Run run = run_plain, PoseNote* note = nullptr) {
    const bool has_lengths = layer.sized && layer.sizes.any_length();
    if (note) *note = PoseNote{has_lengths, false, false, {}};
    struct Call {
        uint8_t* instance;
        const uint8_t* stack;
        uint8_t pass;
        const Layer& layer;
        const Layout& at;
        bool has_lengths;
        PoseNote* note;
        Posed result;
    } call{instance, stack, pass, layer, at, has_lengths, note, Posed::Faulted};
    const bool ran = run(
        [](void* context) {
            Call& c = *static_cast<Call*>(context);
            const bool two = c.instance[c.at.two_pass] != 0;
            if (c.note) c.note->two_pass = two;
            if (c.pass != (two ? 1 : 0)) {
                // the evaluator cleared this as the first run started: the second has to run too, or the pose stays without
                if (two && c.pass == 0) c.instance[c.at.force] = 1;
                c.result = Posed::NotThisPass;
                return;
            }
            Pose pose;
            uint16_t parents[kJoints];
            if (!c.stack || !top_frame(c.stack, c.at, &pose, parents, c.note ? &c.note->reject : nullptr)) {
                c.result = Posed::NotThisPose;
                return;
            }
            apply(pose, c.layer);
            if (c.note) c.note->drew_lengths = c.has_lengths;
            c.result = Posed::Applied;
        },
        &call);
    return ran ? call.result : Posed::Faulted;
}

// The same for the instances in the published table.
inline Posed on_pose(uint8_t* instance, const uint8_t* stack, uint8_t pass, const Published<Layer>& table, const Layout& at,
                     Run run = run_plain, PoseNote* note = nullptr) {
    const auto layer = table.find(reinterpret_cast<uintptr_t>(instance));
    return layer ? lay_over(instance, stack, pass, *layer, at, run, note) : Posed::NotOurs;
}

// The matrix builder's arguments: the spans start with their data pointer. Keyed by where the local joints are.
inline Posed on_matrices(void* const* out_span, void* const* in_span, const uint8_t* hierarchy,
                         const Published<Thickness>& table, const Layout& at, Run run = run_plain) {
    if (!out_span || !in_span || !hierarchy || !table.live()) return Posed::NotOurs;
    struct Read {
        void* const* in_span;
        uintptr_t locals;
    } read_key{in_span, 0};
    if (!run([](void* context) {
            Read& r = *static_cast<Read*>(context);
            r.locals = reinterpret_cast<uintptr_t>(*r.in_span);
        },
             &read_key))
        return Posed::Faulted;
    if (!read_key.locals) return Posed::NotThisPose;
    const auto thickness = table.find(read_key.locals);
    if (!thickness) return Posed::NotOurs;
    struct Call {
        void* const* out_span;
        void* const* in_span;
        const uint8_t* hierarchy;
        const Thickness& thickness;
        const Layout& at;
        Posed result;
    } call{out_span, in_span, hierarchy, *thickness, at, Posed::Faulted};
    const bool ran = run(
        [](void* context) {
            Call& c = *static_cast<Call*>(context);
            // Both spans count joints. A matching hierarchy alone says nothing about the space in this call.
            // kiln-game-value: kept: a keen span is {ptr, count}, count the second 8-byte word, the same in every client build Kiln keeps
            const auto count = [](void* const* span) { return read<uint64_t>(reinterpret_cast<const uint8_t*>(span + 1)); };
            if (!*c.out_span || count(c.out_span) < c.thickness.joints || count(c.in_span) < c.thickness.joints ||
                read<uint32_t>(c.hierarchy + c.at.hierarchy_count) != c.thickness.joints) {
                c.result = Posed::NotThisPose;
                return;
            }
            thicken(static_cast<float*>(*c.out_span), c.thickness);
            c.result = Posed::Applied;
        },
        &call);
    return ran ? call.result : Posed::Faulted;
}

// ---- the render scene's pose store (anim/PoseSubmit) ----
struct StoreLayout {
    uint32_t shard_shift = 0, slot_mask = 0, shard_count = 0, shards = 0, shard_size_shift = 0, shard_slots = 0,
             shard_entries = 0, entry_stride = 0, entry_pose = 0, pose_start = 0, pose_count = 0, locals = 0, matrices = 0;
};
// kiln-game-value: record anim/PoseSubmit: a local joint is three 16-byte elements (turn, place, size), a model matrix four
constexpr size_t kLocalBytes = 48, kMatrixBytes = 64;

struct PoseRecord {
    uint8_t* locals = nullptr;
    uint8_t* matrices = nullptr;
    uint32_t joints = 0;
};

// Where a pose handle's joints are, as the engine's submit finds them. False: the handle names no pose.
inline bool find_pose(const uint8_t* store, uint32_t handle, const StoreLayout& at, PoseRecord* out) {
    if (!store || !handle) return false;
    // kiln-game-value: record anim/PoseSubmit: a handle is a 16-bit index and a 16-bit generation, a slot's top bit is a flag
    const uint32_t index = handle & 0xffffu, generation = handle >> 16;
    const uint64_t shard = uint64_t{index} >> (read<uint64_t>(store + at.shard_shift) & 63);
    const uint64_t slot = index & read<uint64_t>(store + at.slot_mask);
    if (shard >= read<uint64_t>(store + at.shard_count)) return false;
    const uint8_t* shards = read<const uint8_t*>(store + at.shards);
    if (!shards) return false;
    const uint8_t* table = shards + (shard << at.shard_size_shift);
    if (slot >= read<uint64_t>(table + at.shard_slots)) return false;
    const uint8_t* entries = read<const uint8_t*>(table + at.shard_entries);
    if (!entries) return false;
    const uint8_t* entry = entries + slot * at.entry_stride;
    // kiln-game-value: record anim/PoseSubmit: bit 31 of a slot's first word is not the generation
    if ((read<uint32_t>(entry) & 0x7fffffffu) != generation) return false;
    const uint8_t* pose = entry + at.entry_pose;
    const uint32_t start = read<uint32_t>(pose + at.pose_start), count = read<uint32_t>(pose + at.pose_count);
    auto* locals = read<uint8_t*>(store + at.locals);
    auto* matrices = read<uint8_t*>(store + at.matrices);
    if (!locals || !count || count > kMaxJoints) return false;
    out->locals = locals + size_t{start} * kLocalBytes;
    out->matrices = matrices ? matrices + size_t{start} * kMatrixBytes : nullptr;
    out->joints = count;
    return true;
}

// ---- where a bone was drawn ----
struct Placed {  // the entity's drawn transform
    double position[3] = {};
    kbc::Quat turn;
    kbc::Vec3 scale{1, 1, 1};
};

// The turn a model matrix's axis rows give, their lengths taken out.
inline kbc::Quat turn_of_axes(const float* m) {
    float r[3][3];  // r[row][column]: column = an axis
    for (int a = 0; a < 3; ++a) {
        const float* axis = m + size_t(a) * kFloats;
        float n = std::sqrt(axis[0] * axis[0] + axis[1] * axis[1] + axis[2] * axis[2]);
        if (!(n > 1e-6f)) return {};
        for (int i = 0; i < 3; ++i) r[i][a] = axis[i] / n;
    }
    kbc::Quat q;
    const float trace = r[0][0] + r[1][1] + r[2][2];
    if (trace > 0) {
        const float s = std::sqrt(trace + 1.f) * 2;
        q = {(r[2][1] - r[1][2]) / s, (r[0][2] - r[2][0]) / s, (r[1][0] - r[0][1]) / s, s / 4};
    } else if (r[0][0] > r[1][1] && r[0][0] > r[2][2]) {
        const float s = std::sqrt(1.f + r[0][0] - r[1][1] - r[2][2]) * 2;
        q = {s / 4, (r[0][1] + r[1][0]) / s, (r[0][2] + r[2][0]) / s, (r[2][1] - r[1][2]) / s};
    } else if (r[1][1] > r[2][2]) {
        const float s = std::sqrt(1.f + r[1][1] - r[0][0] - r[2][2]) * 2;
        q = {(r[0][1] + r[1][0]) / s, s / 4, (r[1][2] + r[2][1]) / s, (r[0][2] - r[2][0]) / s};
    } else {
        const float s = std::sqrt(1.f + r[2][2] - r[0][0] - r[1][1]) * 2;
        q = {(r[0][2] + r[2][0]) / s, (r[1][2] + r[2][1]) / s, s / 4, (r[1][0] - r[0][1]) / s};
    }
    return kbc::normalized(q);
}

// `matrix`: the joint's model matrix (16 floats); `local`: its local joint (12 floats: turn, place, size).
inline void drawn_of(const Placed& at, const float* matrix, const float* local, KilnBoneDrawn* out) {
    const float* p = matrix + 3 * kFloats;
    const kbc::Vec3 in = rotate(at.turn, {p[0] * at.scale.x, p[1] * at.scale.y, p[2] * at.scale.z});
    out->world[0] = at.position[0] + in.x, out->world[1] = at.position[1] + in.y, out->world[2] = at.position[2] + in.z;
    const kbc::Quat q = kbc::normalized(kbc::mul(at.turn, turn_of_axes(matrix)));
    out->rotation[0] = q.x, out->rotation[1] = q.y, out->rotation[2] = q.z, out->rotation[3] = q.w;
    std::memcpy(out->local_rotation, local, sizeof(float) * 4);
    std::memcpy(out->local_position, local + kFloats, sizeof(float) * 3);
    std::memcpy(out->local_scale, local + 2 * kFloats, sizeof(float) * 3);
}

}  // namespace kbl
