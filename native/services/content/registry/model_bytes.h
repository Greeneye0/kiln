// SPDX-License-Identifier: MIT
// kiln.content registry stage: the game's bytes through its reflection, for the model (model.cpp) and the boot back-end.
//
// The model reaches gamedata's walker (gd::resolve, gd::node_json) through these plain functions, implemented in
// model_bytes.cpp next to the walker, so model.cpp and its host test stay free of gamedata's headers and of the game's
// types. A node is an opaque type and an address inside bytes the
// caller holds (a copy of a resource: every offset in it is self-relative).
#pragma once
#include <cstddef>
#include <cstdint>
#include <functional>
#include <string>
#include <unordered_map>
#include <vector>

#include "json_text.h"
#include "nlohmann/json.hpp"

namespace kc::rbytes {

// Codex R3-03: what a read may still make of the value it decodes (a registry view batch's guard: kiln.registry.view read_many_json).
// left: the bytes of compact JSON text the value may take, each value charged as it is made (its text as json::dump writes it; a
// float its shortest digits, never more than dump's), a list's brackets and commas before its first element; over: the read stopped
// because the value would take more (it then returns false and *why says so; nothing more of the value is made). A read given none
// is unbounded. Codex R4-04: what the game's form takes is the read's own guard, never the batch's answer (charged on its Kiln text).
using Budget = registry::text::Budget;
// Codex R4-02: a list's elements handed over one at a time as they are made (column, elements): false stops the read.
using Each = std::function<bool(nlohmann::json&& value)>;

struct Node {
    const void* type = nullptr;  // gd::TType of the node
    uintptr_t addr = 0;
    uintptr_t begin = 0;  // owning resource span (0 size: a live-memory node, guarded reads only)
    size_t size = 0;
    bool tmpl = false;  // a keen::ecs::TemplateResource root: a path may start at a component by its type
};
// The root of a resource's bytes of the root type named type. false + *why: no such struct type on this build, or the bytes
// are shorter than it.
bool root(const void* data, size_t len, const std::string& type, Node* out, std::string* why);
// Resolves a root struct type once (opaque gd::TType* and its byte size), so repeated roots of the same type skip name lookup.
bool root_type(const std::string& type, const void** type_out, size_t* size_out, std::string* why);
// Root from a type resolved by root_type().
bool root_with_type(const void* data, size_t len, const void* type, size_t type_size, bool tmpl, const std::string& type_name,
                    Node* out, std::string* why);
// The elements of the array member at path below at.
bool elements(const Node& at, const std::string& path, std::vector<Node>* out, std::string* why);
// Whether a member exists at path below at (without building any JSON).
bool has(const Node& at, const std::string& path, std::string* why);
// When path below at resolves to a readable array (as member() reads it), its element count without building element JSON.
bool list_size(const Node& at, const std::string& path, size_t* count, std::string* why);
// Elements of the variant list at list_path whose variant type matches type_sel (qualified or last segment, case-insensitive),
// decoded with "$type" as member_typed() + jwalk("[<Type>#*]") gives them, skipping non-matching elements before JSON conversion.
// Returns 1 on success, 0 on error (*why), -1 when list_path is not a variant array (caller may fall back to member_typed).
int member_variants(const Node& at, const std::string& list_path, const std::string& type_sel, nlohmann::json* out, std::string* why);
// The member at path below at ("" the node itself) as node_json gives it (several, for a "[*]" path: a list). false + *why.
// budget (Codex R3-03, every read below too): what the value may take; over it, false and budget->over (nullptr: unbounded).
bool member(const Node& at, const std::string& path, nlohmann::json* out, std::string* why, Budget* budget = nullptr);
// member, with the kind of each variant (dev.32 J1d, the registry views): a variant's value is an object with "$type", its
// qualified type (Kiln's part), and its members (a struct of one scalar too). object: a struct the path names (a variant's kind
// it selects, a list's element) is such an object too, never the one scalar it may hold. Every other value is member's.
bool member_typed(const Node& at, const std::string& path, nlohmann::json* out, std::string* why, bool object = false, Budget* budget = nullptr);
// fix-views-perf: one member of every element of the list at path list below at (a column), as member_typed gives that member inside
// the list read whole: *out an array, one value per element (null where an element has no such member). rest: a dotted member
// path below each element ("" the element itself; "$type" each variant element's qualified type, null for an empty one).
bool column(const Node& at, const std::string& list, const std::string& rest, nlohmann::json* out, std::string* why, Budget* budget = nullptr);
// Codex R4-02: the same column, each value handed to each as it is made (in the list's order) instead of a list of them: nothing
// holds the column whole. false from each stops the read: false, *why "". budget: what the values may take in all (no brackets).
bool column(const Node& at, const std::string& list, const std::string& rest, const Each& each, std::string* why, Budget* budget = nullptr);
// Codex R4-02: the member at path as member_typed gives it, a list's elements handed to each one at a time as they are made, each as
// the list read whole holds it (never the list whole): *listed true. A member that is no list here (or that member_typed makes no
// list of: more than 65,536 elements, outside the resource) is *out, as member_typed gives it: *listed false. false from each stops
// the read: false, *why "". budget: as member_typed's, the elements' values in all (no brackets).
bool elements(const Node& at, const std::string& path, const Each& each, nlohmann::json* out, bool* listed, std::string* why,
              Budget* budget = nullptr);
// Codex R4-02: the kinds of value the member at path holds, by qualified type, from each variant's tag, without making a value or a
// name per element: a list of variants each element's, as column's "$type" gives it (one whose tag names a type); one variant member
// (or struct) its own, as an object read gives its "$type" (a variant with its data). An empty variant holds none. false + *why:
// nothing there, or no variant nor a list of them.
bool kinds(const Node& at, const std::string& path, std::unordered_map<std::string, uint32_t>* held, std::string* why);
// A member name that identifies things (ids, GUIDs): read-only (gd::identity_field).
bool identity(const std::string& name);
// client-only step 3 (the offline client proof): where the one member at path below at lies in its resource's bytes, as an
// offset from the resource's start and its type's size. false + *why: no such single member, or outside the bytes.
bool span(const Node& at, const std::string& path, size_t* offset, size_t* size, std::string* why);
// For raw edits of enum members: every value name the game's reflection knows for the enum leaf at path below at.
// false: path does not resolve to one reflected enum leaf (not an enum, or no enum values table).
bool enum_names(const Node& at, const std::string& path, std::vector<std::string>* out);

}  // namespace kc::rbytes
