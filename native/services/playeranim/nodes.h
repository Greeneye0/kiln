// SPDX-License-Identifier: MIT
// kiln.playeranim, portable part: what merge.cpp (the player's states) and villager.cpp (the villager graph's combat machines) share
// of a decoded graph, as tools/animcook/anicook/playergraph.py has it: the node kinds' reference fields, Python's view of the value
// tree, the indexed graph, and the checks of the reflection. Defined in merge.cpp. No Windows, no game, no Kiln API.
#pragma once
#include <cstdint>
#include <optional>
#include <set>
#include <string>
#include <string_view>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "blob.h"
#include "merge.h"
#include "typedb.h"

namespace kpa::nodes {

using Id = uint64_t;

// PyError("MergeOff", text): the merge cannot be proven.
[[noreturn]] void off(std::string text);
// "keen::anim_graph::runtime_graph::<kind>NodeDefinition".
std::string full_type(std::string_view kind);
// playergraph.POSE_INPUTS and REFS: the inputs a pose walk follows, and the fields of each node kind that hold a node id.
const std::vector<const char*>* pose_inputs(std::string_view kind);
const std::vector<const char*>* refs_of(std::string_view kind);
// playergraph.PARENT_REFS: the two parent links (they may point forward).
bool parent_ref(std::string_view kind, std::string_view path);
extern const char* const kHeaderRefs[4];
// playergraph.USES, in its order.
using Uses = std::vector<std::pair<std::string, std::vector<const char*>>>;
const Uses& uses();
// playergraph.USES_BLEND: what a pose's blend writes besides.
const Uses& uses_blend();

// ---- Python's view of the tree ----
std::string py_str(const Value& v);                     // str(v) of a scalar
bool text_is(const Value& v, std::string_view s);       // v == "text" (a named enum, a string, a GUID)
bool type_is(const Value& node, std::string_view kind);  // node["type"] == kind
std::string type_text(const Value& node);
Id id_of(const Value& node);  // node["id"]["value"]
uint64_t int_of(const Value& v);
int64_t sint_of(const Value& v);
Value& wrapped_value(Value& w);  // n["value"] of a wrapped node
const Value& wrapped_value(const Value& w);
std::string wrapped_type(const Value& w);  // n["$type"]
Value& list_of(Value& v);
const Value& list_of(const Value& v);
Value wrap(std::string_view kind, Value v);  // {"$type": full_type(kind), "value": v}
// The {"value": id} leaves at `path` ("a.b", "a[].b", "a[]"), as _get_path finds them.
std::vector<Id> get_path(const Value& value, std::string_view path);
std::string repr_list(std::vector<std::string> v);  // repr(sorted(v))

// ---- checks ----
// playergraph.check_uses (`missing_field`: a lab switch, taken as missing from every type).
void check_uses(const TypeDb& types, const std::string& missing_field);
// playergraph.uses_missing: the first type of `uses` the reflection does not have as written there, in words, or nothing.
std::optional<std::string> uses_missing(const TypeDb& types, const Uses& uses, const std::string& missing_field);
bool py_keys(const Value& v, std::vector<std::string>* out);
// playergraph.check_shape: a value has exactly the fields of its type, all the way down.
void check_shape(const TypeDb& types, const Type* t, const Value& v, const std::string& where);

// ---- the graph, indexed ----

struct Graph {
    Value* value = nullptr;
    std::vector<Value>* wrapped = nullptr;
    std::vector<Value*> nodes;
    std::unordered_map<Id, size_t> by_id;  // also pos
    std::vector<std::string_view> kinds;  // nodes[i]'s type name ("" when the Python has a number there)
    std::vector<Value*> machines, transitions;
    std::unordered_map<std::string, const Value*> first;  // node kind -> the first node of that kind (wrapped)
    std::unordered_set<Id> ids, compared;

    explicit Graph(Value& v) : value(&v) {
        wrapped = &list_of(v.at("nodeDefinitions")).items;
        nodes.reserve(wrapped->size());
        for (Value& w : *wrapped) nodes.push_back(&wrapped_value(w));
        for (size_t i = 0; i < nodes.size(); ++i) {
            const Id nid = id_of(*nodes[i]);
            if (!by_id.emplace(nid, i).second) off("the game's graph has node id " + hex8(nid) + " twice");
        }
        kinds.reserve(nodes.size());
        for (Value* n : nodes) {  // v["type"] as the Python's tree holds it: a name, or no name (a number)
            const Value& t = n->at("type");
            kinds.push_back(t.k == VK::Enum && t.name >= 0 ? t.enum_name() : t.k == VK::Str ? std::string_view(t.s) : std::string_view());
        }
        for (Value* n : nodes)
            if (type_is(*n, "StateMachine")) machines.push_back(n);
        for (const Value& w : *wrapped) {
            const Value& t = wrapped_value(w).at("type");
            if (t.k == VK::Enum && t.name >= 0) first.emplace(std::string(t.enum_name()), &w);
            else if (t.k == VK::Str) first.emplace(t.s, &w);
        }
        for (const auto& [nid, i] : by_id) ids.insert(nid);
        for (Value* m : machines) ids.insert(m->at("globalTransitionNodeId").id());
        for (Value* n : nodes)
            if (type_is(*n, "StateMachineTransition")) transitions.push_back(n);
        for (const Value& x : list_of(v.at("usedInputIds").at("parameterIds")).items) compared.insert(x.id());
        for (Value* n : nodes) {
            const Value& t = n->at("type");
            if (text_is(t, "IdParameterEqualsConstant")) {
                compared.insert(n->at("value").id());
            } else if (text_is(t, "IdParameterEqualsConstantList") || text_is(t, "SelectPoseByParameterId")) {
                for (const Value& x : list_of(n->at("values")).items) compared.insert(x.id());
            } else if (text_is(t, "IsOverlayActive")) {
                compared.insert(n->at("overlay").id());
            } else if (text_is(t, "IsOverlayActiveList")) {
                for (const Value& x : list_of(n->at("overlays")).items) compared.insert(x.id());
            }
        }
    }

    // The ids a list node holds, as a set: built once per node (rule 6 asks it for every neighbour; the lists change only
    // after every neighbour is read).
    const std::unordered_set<Id>& list_ids(const Value& v, const char* field) const {
        auto it = list_ids_.find(&v);
        if (it == list_ids_.end()) {
            std::unordered_set<Id> have;
            for (const Value& x : list_of(v.at(field)).items) have.insert(x.id());
            it = list_ids_.emplace(&v, std::move(have)).first;
        }
        return it->second;
    }
    mutable std::unordered_map<const Value*, std::unordered_set<Id>> list_ids_;

    Value* node(Id nid) const {
        const auto it = by_id.find(nid);
        return it == by_id.end() ? nullptr : nodes[it->second];
    }
    Value* machine_of(const Value& state) const { return node(state.at("parentStateMachineId").id()); }

    std::vector<std::pair<Value*, Value*>> states_named(std::string_view name, const std::string* machine) const {
        std::vector<std::pair<Value*, Value*>> out;
        for (size_t i = 0; i < nodes.size(); ++i) {
            Value* v = nodes[i];
            if (kinds[i] != "StateMachineState" || !text_is(v->at("debugName"), name)) continue;
            Value* m = machine_of(*v);
            if (!m || !type_is(*m, "StateMachine")) continue;
            if (!machine || text_is(m->at("debugName"), *machine)) out.emplace_back(v, m);
        }
        return out;
    }

    std::vector<Value*> machine_transitions(const Value& m) const {
        std::vector<Value*> out;
        for (const Value& t : list_of(m.at("transitions")).items) {
            const Id x = t.id();
            Value* n = node(x);
            if (!n) throw PyError("KeyError", std::to_string(x));
            out.push_back(n);
        }
        return out;
    }

    // Node ids reached from `pose_id` through POSE_INPUTS, depth first in field order (no recursion: a graph made to be
    // deep cannot overflow the stack). With stop_at_clip: the first clip's id.
    std::optional<Id> walk(Id pose_id, bool stop_at_clip, std::vector<Id>* order) const {
        std::unordered_set<Id> seen;
        struct Frame {
            const Value* v;
            const std::vector<const char*>* paths;
            size_t path;
            std::vector<Id> kids;
            size_t kid;
        };
        std::vector<Frame> stack;
        auto go = [&](Id nid) -> std::optional<Id> {
            if (seen.count(nid) || !by_id.count(nid)) return std::nullopt;
            seen.insert(nid);
            if (order) order->push_back(nid);
            const Value* v = node(nid);
            if (stop_at_clip && type_is(*v, "SampleAnimationClip")) return nid;
            const Value& t = v->at("type");
            const std::vector<const char*>* paths = t.k == VK::Enum && t.name >= 0 ? pose_inputs(t.enum_name()) : t.k == VK::Str ? pose_inputs(t.s) : nullptr;
            stack.push_back({v, paths, 0, {}, 0});
            return std::nullopt;
        };
        if (auto hit = go(pose_id)) return hit;
        while (!stack.empty()) {
            Frame& f = stack.back();
            if (f.kid < f.kids.size()) {
                const Id r = f.kids[f.kid++];
                if (auto hit = go(r)) return hit;  // may push: `f` is not used after this
                continue;
            }
            if (!f.paths || f.path >= f.paths->size()) {
                stack.pop_back();
                continue;
            }
            f.kids = get_path(*f.v, (*f.paths)[f.path++]);
            f.kid = 0;
        }
        return std::nullopt;
    }
};

}  // namespace kpa::nodes
