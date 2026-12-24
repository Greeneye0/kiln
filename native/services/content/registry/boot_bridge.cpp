// SPDX-License-Identifier: MIT
// gate: binder definitions (the registry's boot back-end: front-ends widened to every old boot document, array entries, a mod built for the Gate's documents as its registry edits)
// kiln.content registry stage: the boot back-end's bridge (boot_hooks.h) between gamedata_bootpatch.cpp's resources-ready
// apply and the stage: the old documents as the stage's old-path rows, and the registry's writes on a copy.
#include "boot_hooks.h"

#include <algorithm>
#include <cstdio>
#include <cstring>
#include <limits>
#include <map>
#include <set>
#include <tuple>

#include "../gamedata.h"
#include "../../../core/src/services/boot_gamedata.h"
#include "model.h"

namespace kc::registry::boothook {

namespace {
std::string folded(std::string s) {
    for (char& c : s)
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    return s;
}

size_t align16(size_t n) { return (n + 15) & ~size_t(15); }

// A type whose bytes can move as they are: no member of it holds an offset to data of its own (a list, a text, an optional,
// a variant); references and GUIDs are plain bytes.
bool movable(const gd::TType* t, int depth = 0) {
    const gd::TType* r = t ? t->resolved() : nullptr;
    if (!r || depth > 32) return false;
    switch (r->kind) {
        case gd::K_BLOBARRAY: case gd::K_BLOBSTRING: case gd::K_BLOBOPT: case gd::K_BLOBVAR: return false;
        case gd::K_STRUCT:
            for (const gd::TField& f : r->fields)
                if (!movable(f.type(), depth + 1)) return false;
            return true;
        case gd::K_ARRAY: return movable(r->inner(), depth + 1);
        default: return true;
    }
}

// A list whose length changes (its row says "resize"): the new list is placed behind the copy's bytes, 16-aligned, as a
// resource patch's clear, append and replace place theirs (gamedata_bootstruct.cpp), and the list's header points at it
// (an empty list: no data). An element of the new value that equals one of the list below (the first such not taken yet)
// keeps that element's bytes, so the members Kiln has no field for stay the game's; any other element starts as zeros and
// gets its mapped leaves. Elements that hold data of their own cannot be moved like that: refused, never written blind.
// Everything is computed before the copy changes: the list is written whole or not at all. *written: the elements placed.
bool resize_list(const std::string& type_name, gd::Root root_kind, const map::RegistryMap& reg, const map::Row& row, const FieldSpec& f,
                 const Value& below, const Value& v, std::vector<uint8_t>* copy, size_t* written, std::string* why, const std::string& at = {}, const std::string& side = {}) {
    *written = 0;
    const gd::TType* type = gd::type_named(type_name);
    if (!type || !type->resolved()) return *why = "this game build has no type " + type_name, false;
    if (v.kind != Value::List || below.kind != Value::List) return *why = "not a list", false;
    const uintptr_t lo = reinterpret_cast<uintptr_t>(copy->data()), hi = lo + copy->size();
    std::vector<gd::Resolved> found;
    std::string err;
    if (!gd::resolve(root_kind, gd::Node{type->resolved(), lo}, at + row.paths.at(0), &found, &err) || found.size() != 1 || !found[0].node.t)
        return *why = "\"" + row.paths[0] + "\": " + (err.empty() ? "no such member" : err), false;
    const gd::TType* list = found[0].node.t->resolved();
    if (!list || list->kind != gd::K_BLOBARRAY) return *why = "\"" + row.paths[0] + "\" is not a scalar member of the resource", false;
    if (found[0].node.addr < lo || found[0].node.addr + 8 > hi) return *why = "\"" + row.paths[0] + "\" lies outside the resource's own bytes", false;
    const gd::TType* el = list->inner() ? list->inner()->resolved() : nullptr;
    if (!el || !el->size) return *why = f.name + ": the size of its elements is not known on this game build", false;
    if (!movable(el)) return *why = f.name + "'s elements hold data of their own: the boot back-end writes them in place only, its length cannot change", false;
    const size_t where = found[0].node.addr - lo, es = el->size;
    int32_t rel = 0;
    uint32_t count = 0;
    std::memcpy(&rel, copy->data() + where, 4);
    std::memcpy(&count, copy->data() + where + 4, 4);
    const int64_t old_at = static_cast<int64_t>(where) + rel;
    if (count && (!rel || old_at < 0 || static_cast<uint64_t>(old_at) + uint64_t{count} * es > copy->size()))
        return *why = f.name + ": the list in the resource is not readable", false;
    if (count != below.list.size()) return *why = f.name + ": the resource holds " + std::to_string(count) + " element(s), the value read holds " +
                                                  std::to_string(below.list.size()), false;
    if (v.list.size() > 1000000) return *why = f.name + ": the list would be too long", false;
    // the field's maxItems is the game's own limit (difficultyUi: the menu copies each list into 32 places that cannot grow); the
    // stage refuses a longer list first (ir.cpp, compose.cpp), and nothing reaches the game's bytes past it whatever the path
    if (f.max_items && v.list.size() > f.max_items)
        return *why = f.name + ": at most " + std::to_string(f.max_items) + " values, not " + std::to_string(v.list.size()), false;
    if (v.list.size() < f.min_items)  // minItems: difficultyUi's slider needs a step (an empty one draws nothing, its keys read past it)
        return *why = f.name + ": at least " + std::to_string(f.min_items) + (f.min_items == 1 ? " value" : " values") + ", not " + std::to_string(v.list.size()), false;
    std::vector<uint8_t> out(v.list.size() * es, 0);
    std::vector<char> taken(count, 0);
    const Field none{};
    for (size_t i = 0; i < v.list.size(); ++i) {
        uint8_t* at = out.data() + i * es;
        size_t j = 0;
        while (j < count && (taken[j] || !(below.list[j] == v.list[i]))) ++j;
        if (j < count) {
            taken[j] = 1;
            std::memcpy(at, copy->data() + old_at + j * es, es);
            continue;
        }
        // a new element: its mapped leaves on zeros
        auto put = [&](const gd::Node& n, const FieldSpec& spec, const map::Row& r, const Value& x) {
            Field leaf = none;
            if (!n.t || !gd::leaf_of(n.t, &leaf) || leaf.ref || leaf.vt == KILN_CV_GUID || n.addr < reinterpret_cast<uintptr_t>(at) ||
                n.addr + leaf.bytes > reinterpret_cast<uintptr_t>(at) + es)
                return *why = f.name + ": an element's member is not a scalar member of the resource", false;
            json j;
            if (!model::encode_leaf(spec, r, x, &j, why)) return false;
            uint8_t b[16] = {};
            bool reset = false;
            if (!gd::parse_leaf(leaf, gjson::parse(j.dump()), reinterpret_cast<const uint8_t*>(n.addr), b, &reset, &err))
                return *why = f.name + "[" + std::to_string(i) + "]: " + err, false;
            std::memcpy(reinterpret_cast<void*>(n.addr), b, leaf.bytes);
            return true;
        };
        if (f.element != FieldType::Struct) {
            map::Row er = row;
            er.conv = f.element == FieldType::Float ? "float" : f.element == FieldType::Bool ? "bool" : "int";
            FieldSpec espec = f;
            espec.type = f.element;
            if (!put(gd::Node{el, reinterpret_cast<uintptr_t>(at)}, espec, er, v.list[i])) return false;
            continue;
        }
        const Value& now = v.list[i];
        for (size_t k = 0; k < now.keys.size(); ++k) {
            if (now.list[k].kind == Value::None) continue;  // not given: the game's zero
            const auto lr = reg.rows.find(f.name + "[]." + now.keys[k]);
            const FieldSpec* leaf = f.element_field(now.keys[k]);
            if (leaf && !side_available(leaf->side, side)) continue;
            if (lr == reg.rows.end() || !leaf || lr->second.paths.empty()) return *why = f.name + "[]." + now.keys[k] + " has no row", false;
            std::vector<gd::Resolved> rs;
            if (!gd::resolve(gd::Root::Plain, gd::Node{el, reinterpret_cast<uintptr_t>(at)}, lr->second.paths[0], &rs, &err) || rs.size() != 1)
                return *why = "\"" + lr->second.paths[0] + "\": " + (err.empty() ? "no such member" : err), false;
            if (!put(rs[0].node, *leaf, lr->second, now.list[k])) return false;
        }
    }
    // the copy changes only now (it may move: offsets, never pointers, from here on)
    const size_t list_at = align16(copy->size());
    if (!out.empty()) {
        copy->resize(align16(list_at + out.size()), 0);
        std::memcpy(copy->data() + list_at, out.data(), out.size());
    }
    const int32_t new_rel = out.empty() ? 0 : static_cast<int32_t>(static_cast<int64_t>(list_at) - static_cast<int64_t>(where));
    const uint32_t new_count = static_cast<uint32_t>(v.list.size());
    std::memcpy(copy->data() + where, &new_rel, 4);
    std::memcpy(copy->data() + where + 4, &new_count, 4);
    *written = v.list.size() + 1;  // the elements and the list's header
    return true;
}

// What a field whose template must hold some components first says when it does not (in Kiln words: never the components).
std::string needs_words(const FieldRef& field) {
    if (field.registry == "storage" && field.field == "craftingStock") return "only a container (an entry with an inventory) can be crafting stock";
    return "this entry does not hold what " + field.registry + "." + field.field + " needs on this game build";
}

// A hasComponent row (storage.craftingStock): true adds the row's component to the template's copy, zeroed (the resource
// patches' addComponents), false removes it (their removeComponents); the template keeps its component list sorted. A
// template given it must hold every component the row "needs" (an inventory), else the entry is refused, nothing written.
// *written: 1 when the list changed.
bool has_component(const gd::TType* type, gd::Root root_kind, const map::Row& row, const FieldRef& field, const Value& below, const Value& v,
                   std::vector<uint8_t>* copy, size_t* written, std::string* why) {
    *written = 0;
    if (below.kind != Value::Bool || v.kind != Value::Bool) return *why = "not a bool", false;
    if (v.b == below.b) return true;  // the template is already so: nothing to write
    if (root_kind != gd::Root::Template || row.paths.size() != 1) return *why = "only a template's components can change", false;
    const std::string& comp = row.paths[0];
    std::string err;
    if (v.b)
        for (const std::string& need : row.needs) {
            json j;
            std::string w;
            if (!model::bytes_member(copy->data(), copy->size(), "keen::ecs::TemplateResource", need, &j, &w)) return *why = needs_words(field), false;
        }
    const bool ok = v.b ? gd::boot_add_components(type->resolved(), {comp}, copy, written, &err)
                        : gd::boot_remove_components(type->resolved(), {comp}, copy, written, &err);
    if (!ok) {
        // the resource patches' own words name game types: kept for kiln.log, the outcome names the field
        *why = field.registry + "." + field.field + ": the template's components cannot change on this game build (" + err + ")";
        return false;
    }
    return true;
}

// The entry of registry rmap a document's path is in (its resource's entry, or the element "<array>[N]" of an array registry's
// resource), and the path below the entry, lower case. false: no entry of this build holds it.
bool locate_entry(const OldDoc& d, const map::RegistryMap& rmap, const std::vector<model::Entry>& es, const std::string& path, size_t* idx,
                  std::string* rest) {
    std::string p = folded(path);
    if (rmap.entries.kind != map::EntryKind::Array) {
        for (size_t i = 0; i < es.size(); ++i)
            if (std::memcmp(&es[i].place.key, &d.res, sizeof d.res) == 0) return *idx = i, *rest = p, true;
        return false;
    }
    const std::string head = folded(rmap.entries.array) + "[";
    if (p.rfind(head, 0) != 0) return false;
    const size_t close = p.find(']');
    if (close == std::string::npos || close + 1 >= p.size() || p[close + 1] != '.') return false;
    const std::string n = p.substr(head.size(), close - head.size());
    if (n.empty() || n.size() > 9 || !std::all_of(n.begin(), n.end(), [](char c) { return c >= '0' && c <= '9'; })) return false;
    const size_t el = std::stoul(n);
    for (size_t i = 0; i < es.size(); ++i)
        if (es[i].place.element == static_cast<int32_t>(el) && std::memcmp(&es[i].place.key, &d.res, sizeof d.res) == 0)
            return *idx = i, *rest = p.substr(close + 2), true;
    return false;
}

// A document's value or op as the IR op of a Kiln field of row: the game's enum names as Kiln's, numbers and ops as they are
// (the IR checks the rest). false + *why: a value the IR has no form for.
bool ir_value(const map::Row& row, const nlohmann::json& v, json* out, std::string* why) {
    if (row.conv == "enum" && v.is_string()) {
        for (const auto& [k, g] : row.values)
            if (folded(g) == folded(v.get<std::string>())) return *out = k, true;
        return *why = "\"" + v.get<std::string>() + "\" is no value the registry names", false;
    }
    if (v.is_number() || v.is_boolean() || v.is_string()) return *out = json::parse(v.dump()), true;
    return *why = "not a value: " + v.dump(), false;
}
bool ir_op(const map::Row& row, const nlohmann::json& v, json* out, std::string* why) {
    if (!v.is_object()) return ir_value(row, v, out, why);
    if (v.contains("set")) {
        json x;
        if (!ir_value(row, v["set"], &x, why)) return false;
        return *out = json{{"set", x}}, true;
    }
    json o = json::object();
    for (const auto& [k, x] : v.items()) {
        if (k == "mul" || k == "add" || k == "min" || k == "max") {
            if (!x.is_number()) return *why = "\"" + k + "\" is not a number", false;
            o[k] = json::parse(x.dump());
        } else if (k == "raiseOnly" || k == "lowerOnly") {
            if (!x.is_boolean()) return *why = "\"" + k + "\" is not true or false", false;
            if (x.get<bool>()) o[k] = true;
        } else {
            return *why = "\"" + k + "\" is not an op the registry has", false;
        }
    }
    return *out = std::move(o), true;
}

// G4 (DESIGN 3.2): a boot document of a mod built for the Gate as that mod's registry edits: one IR batch (stage alter, source
// boot:<key>, boot_hooks.h edits_source), each value it sets an edit of the Kiln field the regmap maps it to (a scalar, an element
// or a leaf of a list's elements), else of its raw path (the Advanced tier, where the registry takes them), each list it changes
// a list edit of its field; every op on the value beneath, in the mod's place in the load order (the stack band). Out: the batch
// row, and the entry marks (OldWrite::edits) that tell the resource patch writer to leave the document out. false + *why: the
// document has a value or list no registry edit says (a template's components, a resource no registry holds, a raw path where
// the registry takes none, an IR the registry refuses): it stays a resource patch, as for a mod built before the Gate.
bool gate_edits(const OldDoc& d, model::Model& m, std::vector<OldWrite>* out, std::string* why) {
    if (!d.components.empty()) return *why = "it changes a template's components, which no registry edit says", false;
    const map::RegMap& rm = m.regmap();
    const Schema& schema = m.schema();
    struct Reg {
        std::string name;
        const map::RegistryMap* map = nullptr;
        const RegistrySpec* spec = nullptr;
        const std::vector<model::Entry>* entries = nullptr;
    };
    std::vector<Reg> regs;
    for (const auto& [name, rmap] : rm.registries) {
        if (rmap.entries.kind == map::EntryKind::Arrays || rmap.entries.resource_type != d.type) continue;
        std::string w;
        const std::vector<model::Entry>* es = m.entries(name, &w);
        const RegistrySpec* rs = schema.registry(name);
        if (es && rs) regs.push_back({name, &rmap, rs, es});
    }
    if (regs.empty()) return *why = "no registry holds the resource it patches on this game build", false;
    json edits = json::array();
    std::set<std::pair<std::string, std::string>> entries;  // (registry, id) the document writes
    auto edit = [&](const Reg& r, const std::string& id, json e) {
        e["registry"] = r.name;
        e["select"] = {{"id", id}};
        edits.push_back(std::move(e));
        entries.insert({r.name, id});
    };
    for (const auto& [spath, svalue] : d.sets) {
        bool done = false;
        const Reg* raw_reg = nullptr;
        std::string raw_id, raw_rest;
        for (const Reg& r : regs) {
            size_t i = 0;
            std::string rest;
            if (!locate_entry(d, *r.map, *r.entries, spath, &i, &rest)) continue;
            const std::string& id = (*r.entries)[i].id;
            if (!raw_reg && r.spec->raw) raw_reg = &r, raw_id = id, raw_rest = rest;
            for (const auto& [fname, row] : r.map->rows) {
                if (row.paths.empty() || fname.find("[]") != std::string::npos) continue;
                const FieldSpec* f = r.spec->field(fname);
                if (!f) continue;
                const std::string p0 = folded(row.paths[0]);
                std::string field;
                const map::Row* vrow = &row;
                if ((row.conv == "int" || row.conv == "float" || row.conv == "bool" || row.conv == "time" || row.conv == "enum") && p0 == rest) {
                    field = fname;
                } else if (row.conv == "list" && rest.rfind(p0 + "[", 0) == 0) {
                    const size_t close = rest.find(']', p0.size());
                    if (close == std::string::npos) continue;
                    const std::string ix = rest.substr(p0.size() + 1, close - p0.size() - 1);
                    if (ix.empty() || (ix != "*" && !std::all_of(ix.begin(), ix.end(), [](char c) { return c >= '0' && c <= '9'; }))) continue;
                    if (f->element != FieldType::Struct && close + 1 == rest.size()) {
                        field = fname + "[" + ix + "]";
                    } else if (f->element == FieldType::Struct && close + 2 < rest.size() && rest[close + 1] == '.') {
                        const std::string leaf_path = rest.substr(close + 2);
                        for (const auto& [lname, lr] : r.map->rows)
                            if (lname.rfind(fname + "[].", 0) == 0 && !lr.paths.empty() && folded(lr.paths[0]) == leaf_path)
                                field = fname + "[" + ix + "]." + lname.substr(fname.size() + 3), vrow = &lr;
                    }
                }
                if (field.empty()) continue;
                json op;
                if (!ir_op(*vrow, svalue, &op, why)) return *why = spath + ": " + *why, false;
                edit(r, id, {{"field", field}, {"op", op}});
                done = true;
                break;
            }
            if (done) break;
        }
        if (done) continue;
        if (!raw_reg) return *why = spath + " is no registry field on this game build, and no registry of its resource takes raw paths", false;
        if (!svalue.is_object() && !svalue.is_number() && !svalue.is_boolean() && !svalue.is_string())
            return *why = spath + ": not a value or an op", false;
        edit(*raw_reg, raw_id, {{"raw", {{raw_rest, json::parse(svalue.dump())}}}});
    }
    for (const OldDoc::List& o : d.lists) {
        // EMBER #22: a remove by condition names the elements by game members, which no registry edit says
        if (o.op == 'd') return *why = "it removes elements of a list by their game members, which no registry edit says", false;
        bool done = false;
        for (const Reg& r : regs) {
            size_t i = 0;
            std::string rest;
            if (!locate_entry(d, *r.map, *r.entries, o.path, &i, &rest)) continue;
            for (const auto& [fname, row] : r.map->rows) {
                const FieldSpec* f = r.spec->field(fname);
                if (!f || row.conv != "list" || row.paths.empty() || folded(row.paths[0]) != rest) continue;
                json vals = json::array();
                for (const auto& v : o.values) {
                    FieldSpec el = *f;
                    el.type = f->element;
                    Value x;
                    std::string err;
                    json jv;
                    if (!ir_value(row, v, &jv, &err) || !value_of(jv, el, true, &x, &err)) return *why = o.path + ": " + err, false;
                    vals.push_back(x.to_json());
                }
                json list = o.op == 'x' ? json{{"clear", true}} : o.op == 'r' ? json{{"replace", vals}} : json{{"append", vals}};
                edit(r, (*r.entries)[i].id, {{"field", fname}, {"list", list}});
                done = true;
                break;
            }
            if (done) break;
        }
        if (!done) return *why = "the list " + o.path + " is no registry field on this game build", false;
    }
    if (edits.empty()) return *why = "it sets nothing", false;
    auto b = std::make_shared<Batch>();
    std::vector<Refusal> refused;
    std::string err;
    const json ir = {{"ir", 1}, {"mod", d.mod}, {"stage", "alter"}, {"source", edits_source(d.key)}, {"edits", edits}};
    if (!parse_batch(ir, schema, b.get(), &refused, &err)) return *why = "the registry does not read it (" + err + ")", false;
    if (!refused.empty()) return *why = "the registry refuses " + refused.front().reason, false;
    OldWrite w;
    w.kind = WriterKind::Registry;
    w.mod = d.mod;
    w.who = d.mod + "/" + d.key;
    w.field = {entries.begin()->first, entries.begin()->second, ""};  // edits is not empty: neither is entries
    w.batch = std::move(b);
    out->push_back(std::move(w));
    for (const auto& [reg, id] : entries) {
        OldWrite mark;
        mark.kind = WriterKind::OldPatch;
        mark.mod = d.mod;
        mark.who = d.mod + "/" + d.key;
        mark.field = {reg, id, ""};
        mark.edits = true;
        out->push_back(std::move(mark));
    }
    return true;
}

}  // namespace

// The old documents' writes on places the registries map, as the stage's old-path rows (they lie below every registry
// edit). Only what a Kiln field's row covers: a scalar member (int, float, bool, time, enum), an element of a list of
// scalars ([i] or [*]), and a list's clear, replace or append.
// fronts: the documents ("<mod>/<key>") the registry's boot back-end may write itself (front-ends, compose.h OldWrite::front).
// Such a document's rows are front rows when every value it sets is one field this build maps and has proven, as a boot field,
// by an op that means the same both ways (since G4 also an element or a leaf of a list's elements, and a list's clear, replace
// or append: More Flame Altars, EMBER, the base rules); else none of them is, and its entry mark says why (front_why).
std::vector<OldWrite> old_writes(const std::vector<OldDoc>& docs, model::Model& m, const std::set<std::string>* fronts) {
    std::vector<OldWrite> out;
    const map::RegMap& rm = m.regmap();
    const Schema& schema = m.schema();
    std::map<FieldRef, Value> lists;  // a list's value as the old documents leave it so far
    // EMBER #11: the same without the personal documents' element writes (what a dedicated server, which skips them, composes), and
    // the last personal document that wrote each list (its mod, "<mod>/<key>")
    std::map<FieldRef, Value> shared_lists;
    std::map<FieldRef, std::pair<std::string, std::string>> personal_writer;
    for (const OldDoc& d : docs) {
        const std::string doc_id = d.mod + "/" + d.key;
        // EMBER #11: every row a personal document gives (its old-path rows and entry marks, or the batch and marks of a mod built for
        // the Gate) is a personal contribution (OldWrite::personal), whichever way below takes it
        struct PersonalRows {
            std::vector<OldWrite>& out;
            size_t from;
            bool on;
            ~PersonalRows() {
                if (on)
                    for (size_t k = from; k < out.size(); ++k) out[k].personal = true;
            }
        } personal_rows{out, out.size(), d.personal};
        // G4: a mod built for the Gate: its registry edits, or (no registry form) a resource patch below every registry edit, as
        // for an older mod; registry.json's frontEnds names it with the reason (its entry mark's front_why)
        std::string gate_why;
        if (d.generation && gate_edits(d, m, &out, &gate_why)) continue;
        const bool candidate = fronts && fronts->count(doc_id) && d.generation == 0;
        const size_t first = out.size();
        std::string front_why;  // the first reason this candidate is not a front-end
        auto not_front = [&](const std::string& why) {
            if (front_why.empty()) front_why = why;
        };
        bool matched_registry = false;
        for (const auto& [regname, rmap] : rm.registries) {
            // a kind arrays registry (randomLoot) has no restart field: the old documents are below its live rows, nothing to read back
            if (rmap.entries.kind == map::EntryKind::Arrays || rmap.entries.resource_type != d.type) continue;
            std::string why;
            const std::vector<model::Entry>* es = m.entries(regname, &why);
            if (!es) continue;
            const RegistrySpec* rs = schema.registry(regname);
            if (!rs) continue;
            matched_registry = true;
            const bool array = rmap.entries.kind == map::EntryKind::Array;
            // G4: what makes a field one the registry's boot back-end writes for a front-end, whatever its kind (a scalar, a list's
            // element or leaf, a list): proven on this build, a boot field read at the start, writable; an op means the same both
            // ways only with its min at most its max
            auto front_field = [&](const std::string& fname, const FieldSpec& f, const map::Row& row, const Op* op) {
                if (!candidate) return;
                std::string reason;
                if (rm.mapping(regname, fname, &reason) != map::Mapping::Mapped)
                    not_front(regname + "." + fname + " is not proven on this game build" + (reason.empty() ? "" : " (" + reason + ")"));
                else if (row.backend != map::Backend::Boot || f.applies != Applies::Restart || f.read_only)
                    not_front(regname + "." + fname + " is not a field the registry writes at the game's start");
                else if (op && op->min && op->max && *op->min > *op->max)
                    // a resource patch clamps as std::clamp does, the registry min then max: they differ only here
                    not_front(regname + "." + fname + ": an operation whose min is above its max");
            };
            {
                // (path as written) -> (entry index, the path below the entry)
                auto locate = [&](const std::string& path, size_t* idx, std::string* rest) {
                    std::string p = folded(path);
                    if (!array) {
                        for (size_t i = 0; i < es->size(); ++i)
                            if (std::memcmp(&(*es)[i].place.key, &d.res, sizeof d.res) == 0) return *idx = i, *rest = p, true;
                        return false;
                    }
                    const std::string head = folded(rmap.entries.array) + "[";
                    if (p.rfind(head, 0) != 0) return false;
                    const size_t close = p.find(']');
                    if (close == std::string::npos || close + 1 >= p.size() || p[close + 1] != '.') return false;
                    const std::string n = p.substr(head.size(), close - head.size());
                    if (n.empty() || n.size() > 9 || !std::all_of(n.begin(), n.end(), [](char c) { return c >= '0' && c <= '9'; })) return false;
                    const size_t el = std::stoul(n);
                    // the element of this document's resource: another resource of the type has an element N too
                    for (size_t i = 0; i < es->size(); ++i)
                        if ((*es)[i].place.element == static_cast<int32_t>(el) && std::memcmp(&(*es)[i].place.key, &d.res, sizeof d.res) == 0)
                            return *idx = i, *rest = p.substr(close + 2), true;
                    return false;
                };
                auto value_for = [&](const map::Row& row, const FieldSpec& spec, FieldType type, const nlohmann::json& v, Value* x) {
                    if (row.conv == "enum") {
                        if (!v.is_string()) return false;
                        for (const auto& [k, g] : row.values)
                            if (folded(g) == folded(v.get<std::string>())) return *x = Value::text(k), true;
                        return false;
                    }
                    FieldSpec f = spec;
                    f.type = type;
                    std::string err;
                    return value_of(json::parse(v.dump()), f, false, x, &err);
                };
                auto op_for = [&](const map::Row& row, const FieldSpec& spec, FieldType type, const nlohmann::json& v, Op* op) {
                    if (!v.is_object()) return op->set = true, value_for(row, spec, type, v, &op->value);
                    if (v.contains("set")) return op->set = true, value_for(row, spec, type, v["set"], &op->value);
                    if (v.contains("mul")) op->mul = v["mul"].get<double>();
                    if (v.contains("add")) op->add = v["add"].get<double>();
                    if (v.contains("min")) op->min = v["min"].get<double>();
                    if (v.contains("max")) op->max = v["max"].get<double>();
                    op->raise_only = v.value("raiseOnly", false);
                    op->lower_only = v.value("lowerOnly", false);
                    return true;
                };
                auto push = [&](const FieldRef& ref, Op op, ListOp lop, std::vector<Value> vals) {
                    OldWrite w;
                    w.kind = WriterKind::OldPatch;
                    w.mod = d.mod;
                    w.who = d.mod + "/" + d.key;
                    w.field = ref;
                    w.op = std::move(op);
                    w.list = lop;
                    w.list_values = std::move(vals);
                    out.push_back(std::move(w));
                };
                // An element or leaf write of a list as its whole value after it (below). EMBER #11: over a list a personal document
                // changed before, a shared document's row is the list without that change (what a server composes; the join reads it),
                // and the personal document's row follows with the value here, so this game's list is the same as before.
                auto list_rows = [&](const FieldRef& ref, Value& cur, const std::function<Value(Value)>& step) {
                    const Value next = step(cur);
                    cur = next;
                    Value& shared = shared_lists.at(ref);
                    Op whole;
                    whole.set = true;
                    if (d.personal) {
                        personal_writer[ref] = {d.mod, doc_id};
                        whole.value = next;
                        return push(ref, std::move(whole), ListOp::None, {});
                    }
                    shared = step(shared);
                    whole.value = shared;
                    push(ref, std::move(whole), ListOp::None, {});
                    if (shared == next) return;
                    if (candidate) not_front("a personal document changes " + ref.registry + "." + ref.field + " before it");
                    OldWrite again;
                    again.kind = WriterKind::OldPatch;
                    std::tie(again.mod, again.who) = personal_writer.at(ref);
                    again.field = ref;
                    again.op.set = true;
                    again.op.value = next;
                    again.personal = true;
                    out.push_back(std::move(again));
                };
                // the entries this document writes, whatever their paths map to (an entry mark, kind OldPatch with no field):
                // the live back-end's drift probe (drift.h) takes a change there for Kiln's own patch, never for another
                // loader's, since many paths (formula inputs, lists of structs, "[*]" over a registry's elements) have no
                // row of their own. An element "<array>[N]..." marks that element; any other path marks every entry of the
                // resource.
                std::set<size_t> marked;
                auto mark = [&](const std::string& path) {
                    size_t el = 0;
                    std::string below;
                    if (array && locate(path, &el, &below)) return (void)marked.insert(el);
                    for (size_t k = 0; k < es->size(); ++k)
                        if (std::memcmp(&(*es)[k].place.key, &d.res, sizeof d.res) == 0) marked.insert(k);
                };
                for (const auto& [spath, svalue] : d.sets) mark(spath);
                for (const OldDoc::List& o : d.lists) mark(o.path);
                for (const auto& [op, comp] : d.components) mark(comp);
                for (const size_t k : marked) {
                    OldWrite w;
                    w.kind = WriterKind::OldPatch;
                    w.mod = d.mod;
                    w.who = d.mod + "/" + d.key;
                    w.field = {regname, (*es)[k].id, ""};
                    out.push_back(std::move(w));
                }
                for (const auto& [spath, svalue] : d.sets) {
                    size_t i = 0;
                    std::string rest;
                    if (!locate(spath, &i, &rest)) {
                        if (candidate) not_front("a value it sets has no registry field on this game build");
                        continue;
                    }
                    size_t scalars = 0;  // the scalar fields this value is (a front-end's must be exactly one)
                    for (const auto& [fname, row] : rmap.rows) {
                        if (row.paths.empty() || fname.find("[]") != std::string::npos) continue;
                        const FieldSpec* f = rs->field(fname);
                        if (!f) continue;
                        const std::string p0 = folded(row.paths[0]);
                        const FieldRef ref{regname, (*es)[i].id, fname};
                        if ((row.conv == "int" || row.conv == "float" || row.conv == "bool" || row.conv == "time" || row.conv == "enum") && p0 == rest) {
                            Op op;
                            if (!op_for(row, *f, f->type, svalue, &op)) {
                                if (candidate) not_front(regname + "." + fname + ": its value is not one the registry reads the same way");
                                continue;
                            }
                            ++scalars;
                            front_field(fname, *f, row, &op);
                            push(ref, std::move(op), ListOp::None, {});
                        } else if (row.conv == "list" && f->element != FieldType::Struct && rest.rfind(p0 + "[", 0) == 0 && rest.back() == ']') {
                            // G4: an element of a list of plain values (More Flame Altars' altarsPerFlameLevel[*]) is a front-end's
                            // value too: the list's whole value after it, written by the boot back-end
                            const std::string ix = rest.substr(p0.size() + 1, rest.size() - p0.size() - 2);
                            auto cur = lists.find(ref);
                            if (cur == lists.end()) {
                                auto base = m.value(regname, i, fname, &why);
                                if (!base || base->kind != Value::List) continue;
                                cur = lists.emplace(ref, *base).first;
                                shared_lists[ref] = *base;
                            }
                            Op op;
                            FieldSpec el = *f;
                            el.type = f->element;
                            el.name = regname + "." + fname;
                            if (!op_for(row, *f, f->element, svalue, &op)) {
                                if (candidate) not_front(regname + "." + fname + ": its value is not one the registry reads the same way");
                                continue;
                            }
                            ++scalars;
                            front_field(fname, *f, row, &op);
                            list_rows(ref, cur->second, [&](Value next) {
                                for (size_t k = 0; k < next.list.size(); ++k) {
                                    if (ix != "*" && ix != std::to_string(k)) continue;
                                    next.list[k] = apply_op(op, next.list[k], el);
                                }
                                return next;
                            });
                        } else if (row.conv == "list" && f->element == FieldType::Struct && rest.rfind(p0 + "[", 0) == 0) {
                            // G4: a leaf of a list's elements ("buildzoneSizesPerAltarLevel[*].x", More Flame Altars' build area):
                            // the list's whole value after it, as for a plain list's element
                            const size_t close = rest.find(']', p0.size());
                            if (close == std::string::npos || close + 1 >= rest.size() || rest[close + 1] != '.') continue;
                            const std::string ix = rest.substr(p0.size() + 1, close - p0.size() - 1);
                            const std::string leaf_path = rest.substr(close + 2);
                            if (ix.empty() || (ix != "*" && !std::all_of(ix.begin(), ix.end(), [](char c) { return c >= '0' && c <= '9'; }))) continue;
                            const map::Row* leaf_row = nullptr;
                            std::string leaf;
                            for (const auto& [lname, lr] : rmap.rows)
                                if (lname.rfind(fname + "[].", 0) == 0 && !lr.paths.empty() && folded(lr.paths[0]) == leaf_path)
                                    leaf_row = &lr, leaf = lname.substr(fname.size() + 3);
                            const FieldSpec* lf = leaf_row ? f->element_field(leaf) : nullptr;
                            if (!lf) continue;
                            auto cur = lists.find(ref);
                            if (cur == lists.end()) {
                                auto base = m.value(regname, i, fname, &why);
                                if (!base || base->kind != Value::List) continue;
                                cur = lists.emplace(ref, *base).first;
                                shared_lists[ref] = *base;
                            }
                            Op op;
                            if (!op_for(*leaf_row, *lf, lf->type, svalue, &op)) {
                                if (candidate) not_front(regname + "." + fname + "[]." + leaf + ": its value is not one the registry reads the same way");
                                continue;
                            }
                            ++scalars;
                            front_field(fname, *f, row, &op);
                            front_field(fname + "[]." + leaf, *lf, *leaf_row, nullptr);
                            FieldSpec named = *lf;
                            named.name = regname + "." + fname + "[]." + leaf;
                            list_rows(ref, cur->second, [&](Value next) {
                                for (size_t k = 0; k < next.list.size(); ++k) {
                                    if (ix != "*" && ix != std::to_string(k)) continue;
                                    Value& e = next.list[k];
                                    for (size_t q = 0; q < e.keys.size(); ++q)
                                        if (e.keys[q] == leaf) e.list[q] = apply_op(op, e.list[q], named);
                                }
                                return next;
                            });
                        }
                    }
                    if (candidate && scalars != 1) not_front(scalars ? "a value it sets is more than one registry field" : "a value it sets has no registry field on this game build");
                }
                // dev.32 R3c: a component the document adds, copies or removes is an old-path set of the hasComponent field that
                // names it (storage.craftingStock: true for an add or copy, false for a remove), below every registry edit
                for (const auto& [op, comp] : d.components) {
                    size_t i = 0;
                    std::string rest;
                    if (!locate(comp, &i, &rest)) continue;
                    for (const auto& [fname, row] : rmap.rows) {
                        if (row.conv != "hasComponent" || row.paths.empty() || folded(row.paths[0]) != rest || !rs->field(fname)) continue;
                        if (candidate) not_front("it changes a template's components, which the registry's front-end does not write");
                        Op set;
                        set.set = true;
                        set.value = Value::boolean(op != '-');
                        push({regname, (*es)[i].id, fname}, std::move(set), ListOp::None, {});
                    }
                }
                for (const OldDoc::List& o : d.lists) {
                    // EMBER #22: a remove by condition (game members) has no value the registry reads: the entry is marked
                    // above (the drift probe), no field's row is made, and such a document is no front-end
                    if (o.op == 'd') {
                        if (candidate) not_front("it removes elements of a list by their game members, which the registry's front-end does not write");
                        continue;
                    }
                    size_t i = 0;
                    std::string rest;
                    bool listed = false;  // a registry field takes this list op
                    if (!locate(o.path, &i, &rest)) {
                        if (candidate) not_front("a list it changes has no registry field on this game build");
                        continue;
                    }
                    auto unlisted = [&] {
                        if (candidate && !listed) not_front("a list it changes has no registry field on this game build");
                    };
                    for (const auto& [fname, row] : rmap.rows) {
                        const FieldSpec* f = rs->field(fname);
                        // a list of structs takes only an old document's clear (a resource patch replaces and appends lists of plain
                        // values only); EMBER's "build anywhere" clears the world scene's lists that way
                        if (!f || row.conv != "list" || row.paths.empty() || folded(row.paths[0]) != rest || (f->element == FieldType::Struct && o.op != 'x'))
                            continue;
                        std::vector<Value> vals;
                        for (const auto& v : o.values) {
                            Value x;
                            if (value_for(row, *f, f->element, v, &x)) vals.push_back(std::move(x));
                        }
                        // G4: a list's clear, replace or append is a front-end's value too (EMBER clears the world scene's lists)
                        if (vals.size() != o.values.size()) not_front(regname + "." + fname + ": a value of its list is not one the registry reads the same way");
                        front_field(fname, *f, row, nullptr);
                        listed = true;
                        lists.erase(FieldRef{regname, (*es)[i].id, fname});
                        shared_lists.erase(FieldRef{regname, (*es)[i].id, fname});
                        push({regname, (*es)[i].id, fname}, Op{}, o.op == 'x' ? ListOp::Clear : o.op == 'r' ? ListOp::Replace : ListOp::Append, std::move(vals));
                    }
                    unlisted();
                }
            }
        }
        if (d.generation) {
            bool any_mark = false;
            for (size_t k = first; k < out.size(); ++k) any_mark = any_mark || out[k].field.field.empty();
            if (!any_mark) {
                OldWrite w;
                w.kind = WriterKind::OldPatch;
                w.mod = d.mod;
                w.who = doc_id;
                out.push_back(std::move(w));
            }
            for (size_t k = first; k < out.size(); ++k)
                if (out[k].field.field.empty()) out[k].front_why = "a document of a mod built for the Gate that no registry edit says: " + gate_why;
            continue;
        }
        if (!candidate) continue;
        if (!matched_registry) not_front("no registry maps the resource it patches on this game build");
        bool any_field = false, any_mark = false;
        for (size_t k = first; k < out.size(); ++k) (out[k].field.field.empty() ? any_mark : any_field) = true;
        if (!any_field) not_front("it sets no value a registry field holds");
        if (front_why.empty()) {
            for (size_t k = first; k < out.size(); ++k)
                if (!out[k].field.field.empty() && out[k].who == doc_id) out[k].front = true;
            continue;
        }
        // the verdict rides on the document's entry mark (the stage reads it for the report); a document no registry entry
        // holds gets a mark of its own, with no entry
        if (!any_mark) {
            OldWrite w;
            w.kind = WriterKind::OldPatch;
            w.mod = d.mod;
            w.who = doc_id;
            out.push_back(std::move(w));
        }
        for (size_t k = first; k < out.size(); ++k)
            if (out[k].field.field.empty()) out[k].front_why = front_why;
    }
    return out;
}

std::string reward_copy_refusal(const std::string& type, const void* before, size_t len, const std::vector<uint8_t>& copy, bool wide) {
    if (wide || type != "keen::GameKnowledgeResource") return {};
    constexpr auto max = std::numeric_limits<uint8_t>::max();
    constexpr const char* rewards = "skillPoints";
    json after;
    std::string why;
    if (!model::bytes_member(copy.data(), copy.size(), type, rewards, &after, &why) || !after.is_array())
        return "32-bit knowledge-point hook is not installed and the candidate reward table cannot be checked";
    size_t sum = 0;
    for (const auto& row : after) {
        const auto amount = row.find("amount");
        if (amount == row.end() || !amount->is_number_integer() || amount->get<uint64_t>() > max)
            return "32-bit knowledge-point hook is not installed and a candidate reward amount cannot be checked";
        sum += amount->get<uint8_t>();
    }
    if (sum <= max) return {};
    json original;
    if (model::bytes_member(before, len, type, rewards, &original, &why) && original == after) return {};
    return "32-bit knowledge-point hook is not installed; the candidate knowledge rewards total " + std::to_string(sum) +
           " and would overflow the game's " + std::to_string(max) + "-point sum. The original resource is still served";
}

namespace {

size_t write_fields(const KilnAssetKey& key, const std::string& type_name, std::vector<uint8_t>* copy, const stage::BootResource& rb,
                    std::vector<stage::BootOutcome>* outcomes, std::vector<std::string>* notes) {
    std::vector<const stage::BootField*> fields;
    for (const stage::BootField& f : rb.fields) {
        if (!side_available(f.spec.side, rb.side) || (f.reg && !side_available(f.reg->entries.side, rb.side))) {
            const std::string reason = CLIENT_ONLY_SKIP_REASON;
            outcomes->push_back({f.field, false, {}, reason});
            notes->push_back("registry: skipped " + f.field.text() + ": " + reason);
        } else fields.push_back(&f);
    }
    if (fields.empty()) return 0;
    const gd::TType* type = gd::type_named(type_name);
    if (!type || !type->resolved()) {
        for (const auto* f : fields) outcomes->push_back({f->field, false, {}, "this game build has no type " + type_name});
        return 0;
    }
    size_t written = 0;
    const gd::Root root_kind = type_name == "keen::ecs::TemplateResource" ? gd::Root::Template : gd::Root::Plain;
    // a template's components change first (storage.craftingStock), so a field on the component it gains is found after it
    std::vector<const stage::BootField*> order;
    for (const stage::BootField* f : fields)
        if (f->row && f->row->conv == "hasComponent") order.push_back(f);
    for (const stage::BootField* f : fields)
        if (!f->row || f->row->conv != "hasComponent") order.push_back(f);
    for (const stage::BootField* fp : order) {
        const stage::BootField& f = *fp;
        stage::BootOutcome o;
        o.field = f.target.registry.empty() ? f.field : f.target;
        // An entry that is one element of its resource's list (entries kind array: the materials' configs, recipes): its rows'
        // paths are the element's, found under "<array>[<element>]." in the copy; a single or resource entry's are the
        // resource's own, as before.
        std::string at;
        if (f.reg && f.reg->entries.kind == map::EntryKind::Array) {
            if (f.element < 0 || f.reg->entries.array.empty()) {
                o.why = "the entry's place in its resource's list is not known here";
                outcomes->push_back(std::move(o));
                continue;
            }
            at = f.reg->entries.array + "[" + std::to_string(f.element) + "].";
        }
        model::MemberFn get = [&](const std::string& path, json* out, std::string* why) {
            return model::bytes_member(copy->data(), copy->size(), type_name, at + path, out, why);
        };
        std::string why;
        if (f.reward_id) {
            json id;
            if (!get(f.reg->entries.id, &id, &why) || !id.is_number_integer() || id.get<uint64_t>() != *f.reward_id) {
                o.why = "the served slot no longer holds the planned knowledge flag";
                outcomes->push_back(std::move(o));
                continue;
            }
        }
        const auto below = model::decode(*f.reg, *f.row, f.spec, get, nullptr, {}, &why, rb.side);
        if (!below) {
            o.why = "the value in the resource cannot be read (" + why + ")";
            outcomes->push_back(std::move(o));
            continue;
        }
        Value v;
        bool evaluated = true;
        if (f.reg->registry == "knowledge" && f.row->field == "skillPoints") {
            v = *below;
            for (const auto& r : f.rows) {
                Value next;
                if (!evaluate({r}, v, f.spec, &next, &o.why) || !next.numeric() ||
                    (f.spec.min && next.as_double() < *f.spec.min) || (f.spec.max && next.as_double() > *f.spec.max)) {
                    if (o.why.empty()) o.why = "the result " + next.text_of() + " is outside the reward amount range";
                    evaluated = false;
                    break;
                }
                v = std::move(next);
            }
        } else if (is_raw_field(f.field.field)) {
            v = *below;
            for (const auto& r : f.rows) {
                Value next;
                if (!evaluate({r}, v, f.spec, &next, &o.why)) {
                    evaluated = false;
                    break;
                }
                v = std::move(next);
                o.writer_values.push_back(v);
            }
        } else evaluated = evaluate(f.rows, *below, f.spec, &v, &o.why);
        if (!evaluated) {
            o.writer_values.clear();
            outcomes->push_back(std::move(o));
            continue;
        }
        if (f.row->conv == "hasComponent") {  // dev.32 R3c (storage.craftingStock): the template gains or loses one component
            size_t n = 0;
            if (!has_component(type, root_kind, *f.row, f.field, *below, v, copy, &n, &o.why)) {
                outcomes->push_back(std::move(o));
                continue;
            }
            written += n;
            o.ok = true;
            o.written = v;
            if (n)
                notes->push_back("registry: " + type_name + " " + guid_text(key.guid) + ": " + f.field.text() + " = " + v.text_of() +
                                 " (the template " + (v.b ? "gained" : "lost") + " a component, after the resource patches)");
            outcomes->push_back(std::move(o));
            continue;
        }
        if (f.row->conv == "list" && f.row->resize && v.kind == Value::List && below->kind == Value::List && v.list.size() != below->list.size()) {
            size_t n = 0;
            if (!resize_list(type_name, root_kind, *f.reg, *f.row, f.spec, *below, v, copy, &n, &why, at, rb.side)) {
                o.why = why;
                outcomes->push_back(std::move(o));
                continue;
            }
            written += n;
            o.ok = true;
            o.written = v;
            notes->push_back("registry: " + type_name + " " + guid_text(key.guid) + ": " + f.field.text() + " = " + v.text_of() + " (" +
                             std::to_string(v.list.size()) + " element(s) in a list of another length, after the resource patches)");
            outcomes->push_back(std::move(o));
            continue;
        }
        std::vector<std::pair<std::string, json>> writes;
        if (!model::encode(*f.reg, *f.row, f.spec, v, *below, &writes, &why, rb.side)) {
            o.why = why;
            outcomes->push_back(std::move(o));
            continue;
        }
        // every write is computed before any is made: a field is written whole or not at all
        const uintptr_t lo = reinterpret_cast<uintptr_t>(copy->data()), hi = lo + copy->size();
        // Even when a raw edit matches the current bytes, verify the target is a writable scalar (not e.g. a BlobString).
        if (writes.empty() && is_raw_field(f.field.field) && f.row && !f.row->paths.empty()) {
            std::vector<gd::Resolved> found;
            std::string err;
            Field leaf;
            if (!gd::resolve(root_kind, gd::Node{type->resolved(), lo}, at + f.row->paths[0], &found, &err) || found.size() != 1) {
                o.why = "\"" + f.row->paths[0] + "\": " + (err.empty() ? "no such member" : err);
                outcomes->push_back(std::move(o));
                continue;
            }
            const gd::Resolved& r = found[0];
            if (!r.node.t || !gd::leaf_of(r.node.t, &leaf) || leaf.ref || leaf.vt == KILN_CV_GUID || r.node.addr < lo || r.node.addr + leaf.bytes > hi) {
                o.why = "\"" + f.row->paths[0] + "\" is not a scalar member of the resource";
                outcomes->push_back(std::move(o));
                continue;
            }
            if (f.row->conv == "enum" && (leaf.enum_kind != KILN_CONTENT_ENUM || !leaf.en || leaf.en->values.empty())) {
                o.why = "\"" + f.row->paths[0] + "\" is not an enum member of the resource";
                outcomes->push_back(std::move(o));
                continue;
            }
        }
        std::vector<std::pair<uintptr_t, std::vector<uint8_t>>> bytes;
        for (const auto& [path, value] : writes) {
            std::vector<gd::Resolved> found;
            std::string err;
            if (!gd::resolve(root_kind, gd::Node{type->resolved(), lo}, at + path, &found, &err) || found.size() != 1) {
                why = "\"" + path + "\": " + (err.empty() ? "no such member" : err);
                break;
            }
            Field leaf;
            const gd::Resolved& r = found[0];
            if (!r.node.t || !gd::leaf_of(r.node.t, &leaf) || leaf.ref || leaf.vt == KILN_CV_GUID || r.node.addr < lo || r.node.addr + leaf.bytes > hi) {
                why = "\"" + path + "\" is not a scalar member of the resource";
                break;
            }
            json canonical;
            const json* write_val = &value;
            if (is_raw_field(f.field.field) && f.row->conv == "enum") {
                if (leaf.enum_kind != KILN_CONTENT_ENUM || !leaf.en || leaf.en->values.empty()) {
                    why = "\"" + path + "\" is not an enum member of the resource";
                    break;
                }
                if (!value.is_string()) {
                    why = "\"" + path + "\": one of the enum names is expected";
                    break;
                }
                const std::string want = value.get<std::string>();
                const std::string want_lc = folded(want);
                const std::string* matched = nullptr;
                for (const auto& [ename, _] : leaf.en->values)
                    if (folded(ename) == want_lc) {
                        matched = &ename;
                        break;
                    }
                if (!matched) {
                    std::string names;
                    for (const auto& [ename, _] : leaf.en->values) names += (names.empty() ? "" : ", ") + ename;
                    why = "\"" + path + "\": \"" + want + "\" is not one of " + names;
                    break;
                }
                canonical = *matched;
                write_val = &canonical;
                if (v.kind == Value::Text) v = Value::text(*matched);
            }
            uint8_t b[16] = {};
            bool reset = false;
            if (!gd::parse_leaf(leaf, gjson::parse(write_val->dump()), reinterpret_cast<const uint8_t*>(r.node.addr), b, &reset, &err)) {
                why = "\"" + path + "\": " + err;
                break;
            }
            bytes.emplace_back(r.node.addr, std::vector<uint8_t>(b, b + leaf.bytes));
        }
        if (bytes.size() != writes.size()) {
            o.why = why;
            outcomes->push_back(std::move(o));
            continue;
        }
        for (const auto& [addr, b] : bytes) std::memcpy(reinterpret_cast<void*>(addr), b.data(), b.size());
        written += bytes.size();
        o.ok = true;
        o.written = v;
        if (!bytes.empty())
            notes->push_back("registry: " + type_name + " " + guid_text(key.guid) + ": " + f.field.text() + " = " + v.text_of() + " (" +
                             std::to_string(bytes.size()) + " value(s), after the resource patches)");
        outcomes->push_back(std::move(o));
    }
    return written;
}

}  // namespace

// The registry's boot writes on one copy, after the old documents: each field's registry rows evaluated over the value the
// copy holds now, written where it differs. *outcomes: what each field became (or why it was not written).
size_t write(const KilnAssetKey& key, const std::string& type_name, std::vector<uint8_t>* copy, const stage::BootResource& rb,
             std::vector<stage::BootOutcome>* outcomes, std::vector<std::string>* notes) {
    if (std::any_of(rb.fields.begin(), rb.fields.end(), [](const auto& f) { return f.family; })) {
        // Family controls are a lower band than every per-entry override, irrespective of mod order. Each family is
        // all-or-nothing: relative operations on unequal starting rewards must not leave a half-written family.
        size_t written = 0;
        std::set<FieldRef> done;
        bool same_roster = true;
        if (!rb.reward_roster.empty()) {
            const auto family = std::find_if(rb.fields.begin(), rb.fields.end(), [](const auto& f) { return f.family; });
            const auto& entries = family->reg->entries;
            json ids;
            std::string why;
            same_roster = model::bytes_member(copy->data(), copy->size(), type_name, entries.array + "[*]." + entries.id, &ids, &why);
            if (same_roster && !ids.is_array()) ids = json::array({ids});
            same_roster = same_roster && ids == rb.reward_roster;
        }
        for (const auto& field : rb.fields) {
            if (!field.family || !done.insert(field.field).second) continue;
            if (!same_roster) {
                outcomes->push_back({field.field, false, {}, "the served knowledge reward table no longer matches its planned flag ids"});
                continue;
            }
            stage::BootResource group = rb;
            group.fields.clear();
            std::vector<const stage::BootField*> members;
            for (const auto& f : rb.fields) if (f.family && f.field == field.field) {
                members.push_back(&f);
                auto target = f;
                target.family = false;
                target.rows.clear();
                group.fields.push_back(std::move(target));
            }
            std::vector<stage::BootOutcome> last;
            std::vector<Value> steps;
            bool changed = false;
            for (size_t i = 0; i < field.rows.size(); ++i) {
                for (size_t j = 0; j < members.size(); ++j) group.fields[j].rows = {members[j]->rows[i]};
                auto candidate = *copy;
                std::vector<stage::BootOutcome> out;
                std::vector<std::string> scratch_notes;
                const size_t n = write(key, type_name, &candidate, group, &out, &scratch_notes);
                const auto failed = std::find_if(out.begin(), out.end(), [](const auto& o) { return !o.ok; });
                if (failed != out.end() || out.size() != group.fields.size()) {
                    stage::BootOutcome refusal{field.field, false, {}, failed == out.end() ? "the reward family missed an entry" : failed->why};
                    refusal.rejected_writer = field.rows[i];
                    outcomes->push_back(std::move(refusal));
                    continue;
                }
                *copy = std::move(candidate);
                last = std::move(out);
                steps.push_back(last.front().written);
                changed = changed || n != 0;
            }
            if (last.empty()) continue;
            auto control = last.front(); control.field = field.field;
            control.writer_values = std::move(steps);
            outcomes->push_back(std::move(control));
            for (auto& reward : last) if (!(reward.field == field.field)) {
                reward.family = field.field;
                outcomes->push_back(std::move(reward));
            }
            if (changed) {
                written += group.fields.size();
                notes->push_back("registry: " + field.field.text() + " applied to " + std::to_string(group.fields.size()) + " knowledge rewards");
            }
        }
        stage::BootResource per_entry = rb;
        std::erase_if(per_entry.fields, [](const auto& f) { return f.family; });
        written += write(key, type_name, copy, per_entry, outcomes, notes);
        return written;
    }
    // Validate each explicit edit against the family bytes plus earlier accepted edits. A selector that
    // expands to several entries remains one edit: one invalid member must not change any of them.
    if (std::any_of(rb.fields.begin(), rb.fields.end(), [](const auto& f) {
            return f.field.registry == "knowledge" && f.field.field == "skillPoints" &&
                   std::any_of(f.rows.begin(), f.rows.end(), [](const auto& r) { return r.reward_order != 0; });
        })) {
        struct Target { const stage::BootField* field; const ChainRow* row; };
        std::map<uint64_t, std::vector<Target>> edits;
        stage::BootResource lower = rb;
        for (auto& f : lower.fields) std::erase_if(f.rows, [](const auto& r) { return r.reward_order != 0; });
        std::erase_if(lower.fields, [](const auto& f) { return f.rows.empty(); });
        for (const auto& f : rb.fields)
            for (const auto& row : f.rows)
                if (row.reward_order) edits[row.reward_order].push_back({&f, &row});
        size_t written = write(key, type_name, copy, lower, outcomes, notes);
        std::map<FieldRef, stage::BootOutcome> effective;
        for (const auto& [_, targets] : edits) {
            stage::BootResource group = rb;
            group.fields.clear();
            for (const auto& [field, writer] : targets) {
                auto f = *field;
                f.rows = {*writer};
                f.rows.front().reward_order = 0;  // evaluate one row at each target, without re-entering this pass
                group.fields.push_back(std::move(f));
            }
            std::vector<stage::BootOutcome> out;
            std::vector<std::string> scratch_notes;
            auto candidate = *copy;
            const size_t n = write(key, type_name, &candidate, group, &out, &scratch_notes);
            const auto failed = std::find_if(out.begin(), out.end(), [](const auto& o) { return !o.ok; });
            if (failed != out.end() || out.size() != targets.size()) {
                for (const auto& [field, writer] : targets) {
                    stage::BootOutcome refusal{field->field, false, {}, failed == out.end() ? "the edit missed a reward entry" : failed->why};
                    refusal.rejected_writer = *writer;
                    outcomes->push_back(std::move(refusal));
                }
                continue;
            }
            *copy = std::move(candidate);
            written += n;
            notes->insert(notes->end(), scratch_notes.begin(), scratch_notes.end());
            for (auto& o : out) {
                auto& final = effective[o.field];
                o.writer_values = std::move(final.writer_values);
                o.writer_values.push_back(o.written);
                final = std::move(o);
            }
        }
        for (auto& [_, o] : effective) outcomes->push_back(std::move(o));
        return written;
    }
    // Raw paths of one edit (multiple paths on one entry, or one selector over several entries of this resource)
    // stay all-or-nothing: a failing path must not leave sibling paths of the same edit written into the copy.
    if (std::any_of(rb.fields.begin(), rb.fields.end(), [](const auto& f) { return is_raw_field(f.field.field); })) {
        stage::BootResource plain = rb;
        std::erase_if(plain.fields, [](const auto& f) { return is_raw_field(f.field.field); });
        size_t written = plain.fields.empty() ? 0 : write_fields(key, type_name, copy, plain, outcomes, notes);
        stage::BootResource raw = rb;
        std::erase_if(raw.fields, [](const auto& f) { return !is_raw_field(f.field.field); });
        auto same_edit = [](const ChainRow& a, const ChainRow& b) {
            return a.kind == b.kind && a.mod == b.mod && a.source == b.source && a.stage == b.stage && a.n == b.n && a.generation == b.generation;
        };
        while (!raw.fields.empty()) {
            auto candidate = *copy;
            std::vector<stage::BootOutcome> out;
            std::vector<std::string> raw_notes;
            const size_t n = write_fields(key, type_name, &candidate, raw, &out, &raw_notes);
            const auto failed = std::find_if(out.begin(), out.end(), [](const auto& o) { return !o.ok && o.why != CLIENT_ONLY_SKIP_REASON; });
            if (failed == out.end()) {
                *copy = std::move(candidate);
                outcomes->insert(outcomes->end(), std::make_move_iterator(out.begin()), std::make_move_iterator(out.end()));
                notes->insert(notes->end(), std::make_move_iterator(raw_notes.begin()), std::make_move_iterator(raw_notes.end()));
                return written + n;
            }
            const auto bf = std::find_if(raw.fields.begin(), raw.fields.end(), [&](const auto& f) {
                return (f.target.registry.empty() ? f.field : f.target) == failed->field;
            });
            if (bf == raw.fields.end() || bf->rows.empty()) {
                outcomes->insert(outcomes->end(), std::make_move_iterator(out.begin()), std::make_move_iterator(out.end()));
                return written;
            }
            // Pinpoint the earliest writer row on the failing field that fails against the current copy.
            ChainRow culprit = bf->rows.back();
            std::string why = failed->why;
            if (bf->rows.size() > 1) {
                stage::BootResource probe = raw;
                probe.fields = {*bf};
                probe.fields[0].rows.clear();
                for (const ChainRow& r : bf->rows) {
                    probe.fields[0].rows.push_back(r);
                    auto scratch = *copy;
                    std::vector<stage::BootOutcome> pout;
                    std::vector<std::string> pnotes;
                    write_fields(key, type_name, &scratch, probe, &pout, &pnotes);
                    if (!pout.empty() && !pout[0].ok) {
                        culprit = r;
                        why = pout[0].why;
                        break;
                    }
                }
            }
            stage::BootOutcome refusal{failed->field, false, {}, why};
            refusal.rejected_writer = culprit;
            outcomes->push_back(std::move(refusal));
            for (auto& rf : raw.fields) {
                const FieldRef rf_id = rf.target.registry.empty() ? rf.field : rf.target;
                for (const ChainRow& r : rf.rows)
                    if (same_edit(r, culprit) && !(rf_id == failed->field)) {
                        stage::BootOutcome withdraw{rf_id, false, {}, ""};
                        withdraw.rejected_writer = r;
                        outcomes->push_back(std::move(withdraw));
                    }
                std::erase_if(rf.rows, [&](const ChainRow& r) { return same_edit(r, culprit); });
            }
            std::erase_if(raw.fields, [](const auto& f) { return f.rows.empty(); });
        }
        return written;
    }
    return write_fields(key, type_name, copy, rb, outcomes, notes);
}

std::string docs_key(const std::vector<OldDoc>& docs, const std::set<std::string>& fronts) {
    try {
        json a = json::array();
        for (const OldDoc& d : docs) {
            char key[64];
            std::string guid;
            for (const uint8_t b : d.res.guid) {
                std::snprintf(key, sizeof key, "%02x", b);
                guid += key;
            }
            std::snprintf(key, sizeof key, "/%08x/%u", static_cast<unsigned>(d.res.type), static_cast<unsigned>(d.res.part));
            json sets = json::array(), lists = json::array();
            for (const auto& [path, value] : d.sets) sets.push_back({path, value});
            for (const OldDoc::List& l : d.lists) lists.push_back({std::string(1, l.op), l.path, l.values});
            json one = {d.mod, d.key, guid + key, d.type, sets, lists};
            if (d.generation) one.push_back({{"gate", d.generation}});  // G4: a mod built for the Gate's document composes otherwise
            if (d.personal) one.push_back({{"personal", true}});  // EMBER #11: so is a personal one (left out when false: keys as before)
            a.push_back(std::move(one));
        }
        return kiln::boot_gd::hex_of(kiln::boot_gd::sha256("kiln-old-docs 1\n" + a.dump() + "\n" + json(fronts).dump()));
    } catch (const std::exception&) {
        return {};  // a text that is not UTF-8: no identity (the start composes)
    }
}

}  // namespace kc::registry::boothook
