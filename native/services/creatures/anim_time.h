// SPDX-License-Identifier: MIT
// gate: binder creatureState (the walk's guarded reads of an animation instance, through anim_time.cpp's and hit_shapes.cpp's reader; nothing is written)
// Where in its clip a creature is (creatures.animation_time): the walk from an animation graph's root to the clip or
// number blend that counts, over one AnimationGraphInstance. It is Kiln's copy of the game's own function behind the graph
// nodes RelevantAnimTimeRatio and RelevantAnimTimeRemainingRatio (sigdb anim/TimeWalk; docs/re/animation-graph-time.md),
// so which node is the state's is the game's own choice.
//
// Read only, no game call, and nothing but the standard library: every byte comes through `read(address, out, bytes)`, so
// the native tests and the lab's comparison with the game's function run this code on Linux, over plain memory.
#pragma once
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <initializer_list>

#include "services/kiln_creatures.h"

namespace kcr::anim_time {

// What the walk does at a node, by the node's type on this build.
enum class Step : uint8_t {
    Stop,           // no clip and no number blend down here: an empty pose, a transition, anything else
    Child,          // on to the node id in the definition's field `child` (a layer's base, never the layer)
    Machine,        // on to the state the machine is in (the target from the first step of a transition)
    ChoiceByBool,   // on to the node id the state holds; 0: nothing
    ChoiceByIndex,  // on to the input the state's index names, in the definition's list
    Root,           // PostProcessInput: the graph's root
    Clip,           // ends: the clip's time over its length
    Blend,          // ends: the number blend's share
};

struct Kind {
    Step step = Step::Stop;
    uint16_t child = 0;
};

// Offsets on the running build: the instance, the map and the states from sigdb (server.d/anim-time.json), the definitions
// from the game's reflection (bind below).
struct Layout {
    // AnimationGraphSystem's handle pool (hit-shapes.json)
    uint32_t sys_generations = 0, sys_instances = 0, stride = 0;
    // the instance
    uint32_t states = 0, nodes = 0, updates = 0, force_loop = 0;
    // the instance's node map (at `nodes`), and its 16-byte values
    uint32_t map_bits = 0, map_cap = 0, map_keys = 0, map_values = 0, map_count = 0;
    uint32_t value_def = 0, value_state = 0;
    // node states; `stamp`, in every one: the update counter when the node was last evaluated
    uint32_t stamp = 0;
    uint32_t clip_time = 0, blend_share = 0, blend_weight = 0, blend_lower = 0, blend_upper = 0;
    uint32_t machine_current = 0, select_value = 0;
    uint32_t transitions = 0, transition_count = 0, transition_stride = 0, transition_order = 0;
    // the graph resource and its node definitions
    uint32_t root = 0, node_defs = 0, type = 0;  // node_defs: {s32 offset from the field, u32 count}
    uint32_t select_inputs = 0;                  // {s32 offset, u32 count} of node ids
    uint32_t clip_loop = 0, clip_duration = 0, clip_loop_mode = 0, clip_pin = 0;
    uint32_t items = 0, blend_loop_mode = 0, blend_loop = 0;
    uint32_t item_size = 0, item_mode = 0, item_duration = 0, item_input = 0;
    Kind kinds[256]{};
    uint8_t type_state = 0;  // StateMachineState: what a machine must lead to
};

struct Answer {
    uint32_t status = KILN_CLIP_TIME_UNKNOWN;
    float share = 0, length = 0;
    uint32_t node = 0, flags = 0;
    const char* check = nullptr;  // Unreadable: the check that failed (process-lifetime text)
};

inline Answer answer(uint32_t status) { Answer a; a.status = status; return a; }
inline Answer unreadable(const char* check) {
    Answer a = answer(KILN_CLIP_TIME_UNREADABLE);
    a.check = check;
    return a;
}

// ---- the pool --------------------------------------------------------------------------------------------------------

// The instance a graph handle names (24 bits of index, 8 bits of generation + 1, generations compared modulo 255), or 0:
// the handle is another instance's by now, or the pool does not read.
template <class Read>
uintptr_t instance_of(const Read& read, uintptr_t sys, uint32_t handle, uint32_t sys_generations, uint32_t sys_instances,
                      uint32_t stride) {
    if (!sys || !handle) return 0;
    const uint32_t index = handle & 0xffffffu, generation = (handle >> 24) - 1u;
    uintptr_t generations = 0, instances = 0;
    uint8_t raw = 0;
    if (!read(sys + sys_generations, &generations, sizeof generations) || !generations) return 0;
    if (!read(generations + index, &raw, 1) || static_cast<uint32_t>(raw % 255u) != generation) return 0;
    if (!read(sys + sys_instances, &instances, sizeof instances) || !instances) return 0;
    return instances + static_cast<uintptr_t>(index) * stride;
}

// ---- the walk --------------------------------------------------------------------------------------------------------

constexpr uint32_t kMaxSteps = 256;       // the longest way in the player's graph, the game's biggest, is 41 nodes
constexpr uint32_t kMaxSlots = 1u << 16;  // the node map's capacity (the player's graph has 2,944 nodes)
constexpr uint32_t kMaxNodes = 1u << 20;
constexpr float kMaxSeconds = 3600.0f;
constexpr float kShareSlack = 0.001f;     // float rounding at a clip's end
constexpr float kPinnedEnd = 1 - 4e-6f;   // a clip's part that ends with the clip is held a millionth before it (kiln.playeranim's clip_part.h)

template <class Read>
struct Walk {
    const Layout& L;
    const Read& read;
    uintptr_t instance = 0, graph = 0;
    size_t size = 0;

    template <class T>
    bool at(uintptr_t a, T* out) const {
        return read(a, out, sizeof *out);
    }
    // Something of the graph's own bytes.
    bool inside(uintptr_t p, size_t n) const { return p >= graph && n <= size && p - graph <= size - n; }
    template <class T>
    bool def_at(uintptr_t a, T* out) const {
        return inside(a, sizeof *out) && at(a, out);
    }
    // A self-relative {s32 offset from the field, u32 count} list: where it starts and how many it holds.
    bool list(uintptr_t field, uintptr_t* first, uint32_t* count) const {
        int32_t rel = 0;
        if (!def_at(field, &rel) || !def_at(field + 4, count)) return false;
        *first = rel ? field + static_cast<intptr_t>(rel) : 0;
        return true;
    }

    struct Node {
        uintptr_t def = 0, state = 0;
        uint8_t type = 0;
    };

    // The game's own lookup: the instance's map from node id to {definition index, state offset}, linear probing from
    // id & (capacity - 1). The definition's id must be the id asked for: offsets that are wrong for this build, or a graph
    // that is not this instance's, do not pass that.
    bool node(uint32_t id, Node* out) const {
        const uintptr_t map = instance + L.nodes;
        uint64_t cap = 0;
        uint32_t used = 0;
        uintptr_t bits = 0, keys = 0, values = 0;
        if (!at(map + L.map_cap, &cap) || !cap || cap > kMaxSlots || (cap & (cap - 1))) return false;
        if (!at(map + L.map_count, &used) || !used || used > cap) return false;
        if (!at(map + L.map_bits, &bits) || !bits || !at(map + L.map_keys, &keys) || !keys || !at(map + L.map_values, &values) ||
            !values)
            return false;
        uint64_t i = id & (cap - 1);
        for (uint64_t probe = 0; probe < cap; ++probe, i = i + 1 < cap ? i + 1 : 0) {
            uint64_t word = 0;
            uint32_t key = 0;
            if (!at(bits + (i >> 6) * 8, &word) || !((word >> (i & 63)) & 1)) return false;
            if (!at(keys + i * 4, &key)) return false;
            if (key != id) continue;
            const uintptr_t value = values + i * 16;
            uint16_t index = 0;
            uint32_t offset = 0, count = 0, own = 0;
            uintptr_t entries = 0, states = 0;
            if (!at(value + L.value_def, &index) || !at(value + L.value_state, &offset)) return false;
            if (!list(graph + L.node_defs, &entries, &count) || !entries || count > kMaxNodes || index >= count) return false;
            // 12-byte entries, each with the node's offset from the field at +4 (part of sigdb's pattern of the lookup)
            const uintptr_t field = entries + static_cast<uintptr_t>(index) * 12 + 4;
            int32_t rel = 0;
            if (!def_at(field, &rel) || !rel) return false;
            out->def = field + static_cast<intptr_t>(rel);
            if (!def_at(out->def, &own) || own != id || !def_at(out->def + L.type, &out->type)) return false;
            if (!at(instance + L.states, &states) || !states) return false;
            out->state = states + offset;
            return true;
        }
        return false;
    }

    struct End {
        uint32_t status = KILN_CLIP_TIME_UNKNOWN;  // KNOWN: `id` is a clip or a number blend
        const char* check = nullptr;
        uint32_t id = 0;
        Node found{};
        Step step = Step::Stop;
        bool fading = false;
        uintptr_t top = 0;  // the state of the node it began at
    };

    // From `id` down to the clip or number blend that counts.
    End down(uint32_t id) const {
        End end;
        const auto fail = [&end](const char* check) {
            end.status = KILN_CLIP_TIME_UNREADABLE;
            end.check = check;
            return end;
        };
        const auto nothing = [&end] {
            end.status = KILN_CLIP_TIME_NO_CLIP;
            return end;
        };
        bool wants_state = false;
        for (uint32_t i = 0; i < kMaxSteps; ++i) {
            if (!id) return nothing();
            Node n;
            if (!node(id, &n)) return fail("node");
            if (!i) end.top = n.state;
            if (wants_state && n.type != L.type_state) return fail("machine");
            wants_state = false;
            const Kind kind = L.kinds[n.type];
            switch (kind.step) {
                case Step::Child:
                    if (!def_at(n.def + kind.child, &id)) return fail("child");
                    break;
                case Step::Machine:
                    for (uint32_t t = 0; t < L.transition_count; ++t) {
                        const uintptr_t slot = n.state + L.transitions + static_cast<uintptr_t>(t) * L.transition_stride;
                        uint32_t from = 0;
                        uint8_t order = 0;
                        if (!at(slot, &from) || !at(slot + L.transition_order, &order)) return fail("transition");
                        end.fading |= from != 0 && order != 0;
                    }
                    if (!at(n.state + L.machine_current, &id)) return fail("machine");
                    wants_state = true;
                    break;
                case Step::ChoiceByBool:
                    if (!at(n.state + L.select_value, &id)) return fail("choice");
                    break;
                case Step::ChoiceByIndex: {
                    uint64_t index = 0;
                    uintptr_t first = 0;
                    uint32_t count = 0;
                    if (!at(n.state + L.select_value, &index) || !list(n.def + L.select_inputs, &first, &count) || !first ||
                        index >= count || !def_at(first + static_cast<uintptr_t>(index) * 4, &id))
                        return fail("choice");
                    break;
                }
                case Step::Root:
                    if (!def_at(graph + L.root, &id)) return fail("root");
                    break;
                case Step::Clip:
                case Step::Blend:
                    end.status = KILN_CLIP_TIME_KNOWN;
                    end.id = id;
                    end.found = n;
                    end.step = kind.step;
                    return end;
                case Step::Stop:
                    return nothing();
            }
        }
        return fail("depth");
    }

    // The length of one item of a blend, in seconds: its own, or for an "Advanced" item the length of the clip the way
    // from its input ends in. False: not to be told (the way ends in another blend, or nowhere).
    bool item_length(uintptr_t item, float* out) const {
        uint8_t mode = 0;
        if (!def_at(item + L.item_mode, &mode)) return false;
        if (mode == 0) return def_at(item + L.item_duration, out);
        uint32_t input = 0;
        if (!def_at(item + L.item_input, &input)) return false;
        const End end = down(input);
        return end.status == KILN_CLIP_TIME_KNOWN && end.step == Step::Clip && def_at(end.found.def + L.clip_duration, out);
    }

    Answer clip(const End& end) const {
        float time = 0, duration = 0;
        uint8_t mode = 0, loop = 0, forced = 0;
        uint32_t pin = 0;
        if (!at(end.found.state + L.clip_time, &time) || !def_at(end.found.def + L.clip_duration, &duration) ||
            !def_at(end.found.def + L.clip_loop_mode, &mode) || !def_at(end.found.def + L.clip_loop, &loop) ||
            !def_at(end.found.def + L.clip_pin, &pin) || !at(instance + L.force_loop, &forced))
            return unreadable("clip");
        if (!std::isfinite(duration) || duration >= kMaxSeconds || !std::isfinite(time)) return unreadable("clip length");
        if (duration <= 0) return answer(KILN_CLIP_TIME_NO_CLIP);  // one still picture: nothing to be far into
        float share = time / duration;
        // The game wraps a clip or holds it at its end, one placed by a number too (it stores the number first and wraps it
        // then, so between the two a pinned clip can stand anywhere). Below 0 (a speed that runs it back) its own reader says 0.
        if (share > 1.0f + kShareSlack && !pin) return unreadable("clip time");
        Answer a = answer(KILN_CLIP_TIME_KNOWN);
        a.share = share < 0 ? 0.0f : share > (pin ? kPinnedEnd : 1.0f) ? 1.0f : share;
        a.length = duration;
        a.node = end.id;
        a.flags = KILN_CLIP_TIME_F_LENGTH;
        if (forced || mode == 1 || (mode == 0 && loop)) a.flags |= KILN_CLIP_TIME_F_LOOPS;
        return a;
    }

    Answer blend(const End& end) const {
        float share = 0, weight = 0;
        int32_t lower = -1, upper = -1;
        uint8_t mode = 0, loop = 0;
        uintptr_t first = 0;
        uint32_t count = 0;
        if (!at(end.found.state + L.blend_share, &share) || !at(end.found.state + L.blend_weight, &weight) ||
            !at(end.found.state + L.blend_lower, &lower) || !at(end.found.state + L.blend_upper, &upper) ||
            !def_at(end.found.def + L.blend_loop_mode, &mode) || !def_at(end.found.def + L.blend_loop, &loop) ||
            !list(end.found.def + L.items, &first, &count))
            return unreadable("blend");
        // the game keeps a blend's share in 0 to 1 itself: anything else is not a blend's state
        if (!std::isfinite(share) || share < -kShareSlack || share > 1.0f + kShareSlack) return unreadable("blend share");
        if (lower < -1 || upper < -1 || (lower >= 0 && static_cast<uint32_t>(lower) >= count) ||
            (upper >= 0 && static_cast<uint32_t>(upper) >= count) || ((lower >= 0 || upper >= 0) && !first))
            return unreadable("blend item");
        if (lower < 0 && upper < 0) return answer(KILN_CLIP_TIME_NO_CLIP);
        Answer a = answer(KILN_CLIP_TIME_KNOWN);
        a.share = share < 0 ? 0.0f : share > 1 ? 1.0f : share;
        a.node = end.id;
        if (mode == 1 || (mode == 0 && loop)) a.flags |= KILN_CLIP_TIME_F_LOOPS;  // the force loop is a clip's alone
        float below = 0, above = 0;
        const bool have_below = lower >= 0 && item_length(first + static_cast<uintptr_t>(lower) * L.item_size, &below);
        const bool have_above = upper >= 0 && item_length(first + static_cast<uintptr_t>(upper) * L.item_size, &above);
        if ((lower >= 0 && !have_below) || (upper >= 0 && !have_above)) return a;  // the share stands, the length does not
        float length = lower < 0 ? above : upper < 0 ? below : below * (1.0f - weight) + above * weight;
        if (!std::isfinite(length) || length >= kMaxSeconds) return unreadable("blend length");
        if (length <= 0) return answer(KILN_CLIP_TIME_NO_CLIP);
        a.length = length;
        a.flags |= KILN_CLIP_TIME_F_LENGTH;
        return a;
    }

    // `*top`: the state of the graph's root, 0 when that was not found.
    Answer run(uintptr_t* top) const {
        uint32_t root = 0;
        *top = 0;
        if (!def_at(graph + L.root, &root)) return unreadable("root");
        const End end = down(root);
        *top = end.top;
        if (end.status == KILN_CLIP_TIME_UNREADABLE) return unreadable(end.check);
        if (end.status != KILN_CLIP_TIME_KNOWN) return answer(end.status);
        Answer a = end.step == Step::Clip ? clip(end) : blend(end);
        if (a.status == KILN_CLIP_TIME_KNOWN && end.fading) a.flags |= KILN_CLIP_TIME_F_FADING;
        return a;
    }
};

// Where the instance `handle` names is in its clip, by `graph` (its `size` bytes).
//
// The numbers belong together when no evaluation ran while they were read. The game counts an evaluation when it is over,
// and before it changes anything it stamps the root's state with the counter as it stands: a root stamped with the counter
// of now is in the middle of one (or its last one broke off), and a counter that moved means one ended meanwhile. The root's
// stamp is read after the numbers, so an evaluation that began before the last of them shows. Either way, and for a handle
// that is another instance's by now, there is one more try, then INSIDE_STEP.
template <class Read>
Answer time_of(const Layout& L, const Read& read, uintptr_t sys, uint32_t handle, uintptr_t graph, size_t size) {
    for (int attempt = 0; attempt < 2; ++attempt) {
        const uintptr_t instance = instance_of(read, sys, handle, L.sys_generations, L.sys_instances, L.stride);
        if (!instance) return unreadable("generation");
        uint32_t before = 0, begun = 0, after = 0;
        uintptr_t top = 0;
        if (!read(instance + L.updates, &before, sizeof before)) return unreadable("instance");
        if (!before) return answer(KILN_CLIP_TIME_NOT_RUN_YET);
        const Answer a = Walk<Read>{L, read, instance, graph, size}.run(&top);
        const bool stamped = top && read(top + L.stamp, &begun, sizeof begun);
        if ((!stamped || begun != before) && read(instance + L.updates, &after, sizeof after) && after == before &&
            instance_of(read, sys, handle, L.sys_generations, L.sys_instances, L.stride) == instance)
            return stamped || a.status != KILN_CLIP_TIME_KNOWN ? a : unreadable("root state");
    }
    return answer(KILN_CLIP_TIME_INSIDE_STEP);
}

// ---- the definitions, by name ----------------------------------------------------------------------------------------

// The node types the walk passes through, and the field of the definition that holds the next node.
struct Passing {
    const char *type, *definition, *field;
};
inline constexpr Passing kPassing[] = {
    {"PoseResult", "PoseResultNodeDefinition", "input"},
    {"LayerBlend", "LayerBlendNodeDefinition", "base"},
    {"LayerBlendCharacterSpace", "LayerBlendCharacterSpaceNodeDefinition", "baseCS"},
    {"Container", "ContainerNodeDefinition", "poseResult"},
    {"ContainerInput", "ContainerInputNodeDefinition", "inputPose"},
    {"StateMachineState", "StateMachineStateNodeDefinition", "poseResult"},
    {"IKSolver", "IKSolverNodeDefinition", "inputPose"},
    {"BipedFeetIKSolver", "BipedFeetIKSolverNodeDefinition", "inputPose"},
    {"GenericFeetIKSolver", "GenericFeetIKSolverNodeDefinition", "inputPose"},
    {"RetargetSolver", "RetargetSolverNodeDefinition", "inputPose"},
    {"SaveCachedPose", "SaveCachedPoseNodeDefinition", "inputPose"},
    {"UseCachedPose", "UseCachedPoseNodeDefinition", "cachedPose"},
    {"RotateBone", "RotateBoneNodeDefinition", "inputPose"},
    {"OffsetBone", "OffsetBoneNodeDefinition", "inputPose"},
    {"ConstraintOrientation", "ConstraintOrientationNodeDefinition", "inputPose"},
    {"CharacterToLocalPose", "CharacterToLocalPoseNodeDefinition", "inputPoseCS"},
    {"LocalToCharacterPose", "LocalToCharacterPoseNodeDefinition", "inputPoseLS"},
};
// The types with their own rule. A type this build does not have cannot be in a graph, so it is left out; the walk needs
// these five to say anything at all.
inline constexpr const char* kNeeded[] = {"PoseResult", "StateMachine", "StateMachineState", "SampleAnimationClip",
                                          "BlendSpace_1D"};

// The graph types of the game's reflection, by their names without the namespace.
// `type_number(name, &n)`: the value of AnimationNodeType; false when the enum has no such name.
// `field(definition, name, &offset)`: a field's offset in the type, its base's fields included.
// `size(type, &bytes)`: the type's size.
// Fills L's definition offsets and node kinds, and holds them against what sigdb read out of the code (already in L):
// false, with `why`, when a type or field is missing or the two disagree.
template <class TypeNumber, class Field, class Size>
bool bind(Layout& L, const TypeNumber& type_number, const Field& field, const Size& size, const char** why) {
    const auto missing = [why](const char* what) {
        *why = what;
        return false;
    };
    const auto offset_of = [&field](const char* definition, const char* name, uint32_t* out) {
        uint32_t offset = 0;
        if (!field(definition, name, &offset)) return false;
        *out = offset;
        return true;
    };
    const auto same = [&offset_of](const char* definition, const char* name, uint32_t code) {
        uint32_t offset = 0;
        return offset_of(definition, name, &offset) && offset == code;
    };
    for (const char* name : kNeeded) {
        int64_t n = 0;
        if (!type_number(name, &n)) return missing(name);
    }
    for (Kind& k : L.kinds) k = {};
    const auto kind = [&L, &type_number](const char* name, Step step, uint32_t child, bool* present) {
        int64_t n = 0;
        *present = type_number(name, &n);
        if (!*present) return true;
        if (n <= 0 || n > 255 || child > 0xffffu) return false;
        L.kinds[n] = Kind{step, static_cast<uint16_t>(child)};
        return true;
    };
    bool present = false;
    for (const Passing& p : kPassing) {
        int64_t n = 0;
        if (!type_number(p.type, &n)) continue;
        uint32_t child = 0;
        if (!offset_of(p.definition, p.field, &child)) return missing(p.definition);
        if (!kind(p.type, Step::Child, child, &present)) return missing(p.type);
    }
    int64_t state = 0;
    if (!type_number("StateMachineState", &state) || state <= 0 || state > 255) return missing("StateMachineState");
    L.type_state = static_cast<uint8_t>(state);
    if (!kind("StateMachine", Step::Machine, 0, &present) || !kind("SelectPoseByBool", Step::ChoiceByBool, 0, &present) ||
        !kind("SelectPoseByUint", Step::ChoiceByIndex, 0, &present) ||
        !kind("SelectPoseByParameterId", Step::ChoiceByIndex, 0, &present) ||
        !kind("PostProcessInput", Step::Root, 0, &present) || !kind("SampleAnimationClip", Step::Clip, 0, &present) ||
        !kind("BlendSpace_1D", Step::Blend, 0, &present))
        return missing("AnimationNodeType");
    for (const Passing& p : {Passing{"SelectPoseByUint", "SelectPoseByUintNodeDefinition", "inputPoses"},
                             Passing{"SelectPoseByParameterId", "SelectPoseByParameterIdNodeDefinition", "inputPoses"}}) {
        int64_t n = 0;
        if (type_number(p.type, &n) && !same(p.definition, p.field, L.select_inputs))
            return missing("inputPoses of a choice by number");
    }
    // what the code also reads: the two must agree
    if (!same("AnimationGraphResource2_0", "rootNode", L.root)) return missing("the graph's rootNode");
    if (!same("AnimationGraphResource2_0", "nodeDefinitions", L.node_defs)) return missing("the graph's nodeDefinitions");
    if (!same("AnimationNodeDefinition", "type", L.type)) return missing("a node's type");
    if (!same("AnimationNodeDefinition", "id", 0)) return missing("a node's id");
    if (!same("SampleAnimationClipNodeDefinition", "animationDuration", L.clip_duration)) return missing("a clip's length");
    if (!same("SampleAnimationClipNodeDefinition", "loop", L.clip_loop)) return missing("a clip's loop");
    if (!same("SampleAnimationClipNodeDefinition", "loopMode", L.clip_loop_mode)) return missing("a clip's loop mode");
    // what only the reflection says
    if (!offset_of("SampleAnimationClipNodeDefinition", "progressionPin", &L.clip_pin)) return missing("a clip's progressionPin");
    if (!offset_of("BlendSpace_1DNodeDefinition", "items", &L.items) ||
        !offset_of("BlendSpace_1DNodeDefinition", "loopMode", &L.blend_loop_mode) ||
        !offset_of("BlendSpace_1DNodeDefinition", "loop", &L.blend_loop))
        return missing("BlendSpace_1DNodeDefinition");
    if (!offset_of("BlendSpace_1DItemRuntime", "mode", &L.item_mode) ||
        !offset_of("BlendSpace_1DItemRuntime", "animationDuration", &L.item_duration) ||
        !offset_of("BlendSpace_1DItemRuntime", "inputId", &L.item_input) || !size("BlendSpace_1DItemRuntime", &L.item_size) ||
        L.item_size < 8 || L.item_size > 4096)
        return missing("BlendSpace_1DItemRuntime");
    *why = nullptr;
    return true;
}

}  // namespace kcr::anim_time
