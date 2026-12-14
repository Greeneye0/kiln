// SPDX-License-Identifier: MIT
// kiln.content registry stage: the plan cache (plan_cache.h).
#include "plan_cache.h"

#include <algorithm>
#include <optional>
#include <string_view>

#include "../../../core/src/services/boot_gamedata.h"

namespace kc::registry::plan_cache {

namespace {

std::string sha_hex(const std::string& s) { return kiln::boot_gd::hex_of(kiln::boot_gd::sha256(s)); }

struct Bad {
    std::string why;
};
[[noreturn]] void bad(const std::string& why) { throw Bad{why}; }

const json& at(const json& j, const char* k) {
    if (!j.is_object() || !j.contains(k)) bad(std::string("no ") + k);
    return j[k];
}
const json& arr(const json& j, const char* k) {
    const json& v = at(j, k);
    if (!v.is_array()) bad(std::string(k) + " is not a list");
    return v;
}

// ---- values, with their kinds kept (an int stays an int) ----
json value_json(const Value& v) {
    switch (v.kind) {
        case Value::Int: return {{"i", v.i}};
        case Value::Num: return {{"d", v.d}};
        case Value::Bool: return {{"b", v.b}};
        case Value::Text: return {{"t", v.t}};
        case Value::List: {
            json a = json::array();
            for (const Value& x : v.list) a.push_back(value_json(x));
            return {{"l", a}};
        }
        case Value::Struct: {
            json a = json::array();
            for (const Value& x : v.list) a.push_back(value_json(x));
            return {{"k", v.keys}, {"s", a}};
        }
        default: return nullptr;
    }
}
Value value_from(const json& j, int depth = 0) {
    if (depth > 32) bad("a value nests too deep");
    if (j.is_null()) return Value{};
    if (!j.is_object() || j.size() < 1 || j.size() > 2) bad("not a value");
    if (j.contains("i") && j["i"].is_number_integer()) return Value::integer(j["i"].get<int64_t>());
    if (j.contains("d") && j["d"].is_number()) return Value::number(j["d"].get<double>());
    if (j.contains("b") && j["b"].is_boolean()) return Value::boolean(j["b"].get<bool>());
    if (j.contains("t") && j["t"].is_string()) return Value::text(j["t"].get<std::string>());
    if (j.contains("l") && j["l"].is_array()) {
        std::vector<Value> out;
        for (const json& x : j["l"]) out.push_back(value_from(x, depth + 1));
        return Value::of_list(std::move(out));
    }
    if (j.contains("k") && j.contains("s") && j["k"].is_array() && j["s"].is_array() && j["k"].size() == j["s"].size()) {
        Value v;
        v.kind = Value::Struct;
        for (size_t i = 0; i < j["k"].size(); ++i) {
            if (!j["k"][i].is_string()) bad("a struct key is not text");
            v.keys.push_back(j["k"][i].get<std::string>());
            v.list.push_back(value_from(j["s"][i], depth + 1));
        }
        return v;
    }
    bad("not a value");
}
json values_json(const std::vector<Value>& vs) {
    json a = json::array();
    for (const Value& v : vs) a.push_back(value_json(v));
    return a;
}
std::vector<Value> values_from(const json& a) {
    if (!a.is_array()) bad("values are not a list");
    std::vector<Value> out;
    for (const json& x : a) out.push_back(value_from(x));
    return out;
}
json value_map_json(const std::map<std::string, Value>& m) {
    json o = json::object();
    for (const auto& [k, v] : m) o[k] = value_json(v);
    return o;
}
std::map<std::string, Value> value_map_from(const json& o) {
    if (!o.is_object()) bad("values are not an object");
    std::map<std::string, Value> out;
    for (auto it = o.begin(); it != o.end(); ++it) out[it.key()] = value_from(it.value());
    return out;
}
json opt_json(const std::optional<double>& d) { return d ? json(*d) : json(nullptr); }

// ---- the parts of a result ----
// A member equal to its default is left out (a plan of thousands of fields is read at every start that takes it); a member that
// is there must have its type. The entry's digest (read_entry) guards the text against damage.
const json* opt(const json& j, const char* k) {
    if (!j.is_object()) bad("not an object");
    const auto it = j.find(k);
    return it == j.end() ? nullptr : &*it;
}
std::string ostr(const json& j, const char* k) {
    const json* v = opt(j, k);
    if (!v) return {};
    if (!v->is_string()) bad(std::string(k) + " is not text");
    return v->get<std::string>();
}
bool oflag(const json& j, const char* k) {
    const json* v = opt(j, k);
    if (!v) return false;
    if (!v->is_boolean()) bad(std::string(k) + " is not true or false");
    return v->get<bool>();
}
uint64_t onum(const json& j, const char* k, uint64_t def = 0) {
    const json* v = opt(j, k);
    if (!v) return def;
    if (!v->is_number_integer() || (!v->is_number_unsigned() && v->get<int64_t>() < 0)) bad(std::string(k) + " is not a whole number");
    return v->get<uint64_t>();
}
uint32_t ou32(const json& j, const char* k) {
    const uint64_t v = onum(j, k);
    if (v > UINT32_MAX) bad(std::string(k) + " is out of range");
    return static_cast<uint32_t>(v);
}
template <class E>
E oenum(const json& j, const char* k, E def, int last) {
    const uint64_t v = onum(j, k, static_cast<uint64_t>(def));
    if (v > static_cast<uint64_t>(last)) bad(std::string(k) + " is out of range");
    return static_cast<E>(v);
}
Value oval(const json& j, const char* k) {
    const json* v = opt(j, k);
    return v ? value_from(*v) : Value{};
}
std::optional<double> odbl(const json& j, const char* k) {
    const json* v = opt(j, k);
    if (!v) return std::nullopt;
    if (!v->is_number()) bad(std::string(k) + " is not a number");
    return v->get<double>();
}
void put(json& j, const char* k, const std::string& v) {
    if (!v.empty()) j[k] = v;
}
void put(json& j, const char* k, bool v) {
    if (v) j[k] = true;
}
void put_num(json& j, const char* k, uint64_t v, uint64_t def = 0) {
    if (v != def) j[k] = v;
}
void put_val(json& j, const char* k, const Value& v) {
    if (v.kind != Value::None) j[k] = value_json(v);
}

json op_json(const Op& op) {
    json j = json::object();
    put(j, "s", op.set);
    put_val(j, "v", op.value);
    if (op.mul) j["mul"] = *op.mul;
    if (op.add) j["add"] = *op.add;
    if (op.min) j["min"] = *op.min;
    if (op.max) j["max"] = *op.max;
    put(j, "r", op.raise_only);
    put(j, "l", op.lower_only);
    put(j, "bg", op.base_game);  // review of G2: "base": "game" (the Gate), else a cached start computed on the value beneath
    return j;
}
Op op_from(const json& j) {
    Op op;
    op.set = oflag(j, "s");
    op.value = oval(j, "v");
    op.mul = odbl(j, "mul"), op.add = odbl(j, "add"), op.min = odbl(j, "min"), op.max = odbl(j, "max");
    op.raise_only = oflag(j, "r"), op.lower_only = oflag(j, "l");
    op.base_game = oflag(j, "bg");
    return op;
}
json field_ref_json(const FieldRef& f) { return json::array({f.registry, f.id, f.field}); }
FieldRef field_ref_from(const json& j) {
    if (!j.is_array() || j.size() != 3 || !j[0].is_string() || !j[1].is_string() || !j[2].is_string()) bad("not a field");
    return {j[0].get<std::string>(), j[1].get<std::string>(), j[2].get<std::string>()};
}
json entry_ref_json(const EntryRef& e) { return json::array({e.registry, e.id}); }
EntryRef entry_ref_from(const json& j) {
    if (!j.is_array() || j.size() != 2 || !j[0].is_string() || !j[1].is_string()) bad("not an entry");
    return {j[0].get<std::string>(), j[1].get<std::string>()};
}
// an element: [list, all, index, leaf]; none: left out
json element_json(const ElementRef& e) { return json::array({e.list, e.all, e.index, e.leaf}); }
ElementRef element_from(const json& j) {
    if (!j.is_array() || j.size() != 4 || !j[0].is_string() || !j[1].is_boolean() || !j[2].is_number_unsigned() || !j[3].is_string())
        bad("not an element");
    ElementRef e;
    e.on = true, e.list = j[0].get<std::string>(), e.all = j[1].get<bool>(), e.leaf = j[3].get<std::string>();
    const uint64_t i = j[2].get<uint64_t>();
    if (i > UINT32_MAX) bad("an element index is out of range");
    e.index = static_cast<uint32_t>(i);
    return e;
}
json refusal_json(const Refusal& x) {
    json j = json::object();
    put(j, "mod", x.mod), put(j, "source", x.source), put_num(j, "stage", static_cast<uint64_t>(x.stage), 1), put_num(j, "n", x.n);
    put(j, "reason", x.reason), put(j, "entry", x.entry), put(j, "registry", x.registry), put(j, "id", x.id), put(j, "field", x.field);
    put(j, "raw", x.raw);
    return j;
}
Refusal refusal_from(const json& j) {
    Refusal x;
    x.mod = ostr(j, "mod"), x.source = ostr(j, "source"), x.stage = oenum<Stage>(j, "stage", Stage::Alter, 2), x.n = ou32(j, "n");
    x.reason = ostr(j, "reason"), x.entry = ostr(j, "entry"), x.registry = ostr(j, "registry"), x.id = ostr(j, "id"), x.field = ostr(j, "field");
    x.raw = oflag(j, "raw");
    return x;
}
json refusals_json(const std::vector<Refusal>& rs) {
    json a = json::array();
    for (const Refusal& x : rs) a.push_back(refusal_json(x));
    return a;
}
std::vector<Refusal> refusals_from(const json& a) {
    if (!a.is_array()) bad("refusals are not a list");
    std::vector<Refusal> out;
    for (const json& x : a) out.push_back(refusal_from(x));
    return out;
}

// An element row's spec, as compose made it (compose.cpp field_targets, the old paths' element rows, the removal's check rows):
// the list's leaf (an element of a list of structs) or its plain element, named by the element path. Derived from the schema:
// the schema is part of the key.
std::shared_ptr<const FieldSpec> element_spec_of(const Schema& schema, const std::string& registry, const ElementRef& e, const std::string& name) {
    const RegistrySpec* rs = schema.registry(registry);
    const FieldSpec* list = rs ? rs->field(e.list) : nullptr;
    if (!list) bad("an element row names no list of the schema: " + registry + "." + e.list);
    FieldSpec spec;
    if (!e.leaf.empty()) {
        const FieldSpec* leaf = list->element_field(e.leaf);
        if (!leaf) bad("an element row names no leaf of the schema: " + registry + "." + e.list + "[]." + e.leaf);
        spec = *leaf;
    } else {
        spec = *list;
        spec.type = list->element;
        spec.element_fields.clear();
    }
    spec.name = name;
    return std::make_shared<const FieldSpec>(std::move(spec));
}

// a chain row: k kind (always), raw, el element, mod, who, af archiveField, si standIn, st stage (Alter left out), src source,
// n, op, lo list op, lv list values, x exclusive, f front, a after, es the element spec's name; review of G2 (the Gate): g its
// generation (0 left out: the live back-end binds a row in the store's band of it) and gb a "base": "game" row's game value
json chain_row_json(const ChainRow& c) {
    json j = {{"k", static_cast<int>(c.kind)}};
    put(j, "raw", c.raw);
    if (c.element.on) j["el"] = element_json(c.element);
    put(j, "mod", c.mod), put(j, "who", c.who), put(j, "af", c.archive_field), put(j, "si", c.stand_in);
    put_num(j, "st", static_cast<uint64_t>(c.stage), 1);
    put(j, "src", c.source), put_num(j, "n", c.n);
    if (json op = op_json(c.op); !op.empty()) j["op"] = std::move(op);
    put_num(j, "lo", static_cast<uint64_t>(c.list));
    if (!c.list_values.empty()) j["lv"] = values_json(c.list_values);
    put(j, "x", c.exclusive), put(j, "f", c.front);
    put_val(j, "a", c.after);
    if (c.element_spec) j["es"] = c.element_spec->name;
    put_num(j, "g", c.generation);
    put_num(j, "rewardOrder", c.reward_order);
    put_val(j, "gb", c.game_base);
    put(j, "rm", c.raw_map);  // dev.32 R2d: this named field written as a raw map key ("configs.0x765574f2")
    return j;
}
ChainRow chain_row_from(const json& j, const Schema& schema, const std::string& registry) {
    ChainRow c;
    if (!opt(j, "k")) bad("a chain row without its kind");
    c.kind = oenum<WriterKind>(j, "k", WriterKind::Registry, static_cast<int>(WriterKind::Runtime));
    c.raw = ostr(j, "raw");
    if (const json* el = opt(j, "el")) c.element = element_from(*el);
    c.mod = ostr(j, "mod"), c.who = ostr(j, "who"), c.archive_field = oflag(j, "af"), c.stand_in = oflag(j, "si");
    c.stage = oenum<Stage>(j, "st", Stage::Alter, 2);
    c.source = ostr(j, "src"), c.n = ou32(j, "n");
    if (const json* op = opt(j, "op")) c.op = op_from(*op);
    c.list = oenum<ListOp>(j, "lo", ListOp::None, static_cast<int>(ListOp::Replace));
    if (const json* lv = opt(j, "lv")) c.list_values = values_from(*lv);
    c.exclusive = oflag(j, "x"), c.front = oflag(j, "f"), c.after = oval(j, "a");
    c.generation = static_cast<uint8_t>(onum(j, "g"));
    if (c.generation > 1) bad("g is not a generation");
    c.game_base = oval(j, "gb");
    c.reward_order = onum(j, "rewardOrder");
    c.raw_map = ostr(j, "rm");
    const std::string es = ostr(j, "es");
    if (!es.empty()) {
        if (!c.element.on) bad("an element spec on a row of no element");
        c.element_spec = element_spec_of(schema, registry, c.element, es);
    }
    return c;
}

// a raw map key's spec (dev.32 R2d; FieldOutcome::raw_spec, map_key_spec: the key's kind on the entry, which the back-ends type
// the chain with and registry.json's "applies" reads), or a raw member's (review-base3: model.cpp Model::raw, the member's own
// type, read-only and applies on this build): n name, t type, o ops, ro read-only, mn/mx its range, ev enum values, ap applies
json key_spec_json(const FieldSpec& f) {
    json j = {{"n", f.name}, {"t", static_cast<int>(f.type)}, {"o", static_cast<int>(f.ops)}, {"ap", static_cast<int>(f.applies)}};
    put(j, "ro", f.read_only);
    if (f.min) j["mn"] = *f.min;
    if (f.max) j["mx"] = *f.max;
    if (!f.enum_values.empty()) j["ev"] = f.enum_values;
    return j;
}
std::shared_ptr<const FieldSpec> key_spec_from(const json& j) {
    FieldSpec f;
    f.name = ostr(j, "n");
    f.type = oenum<FieldType>(j, "t", FieldType::Int, static_cast<int>(FieldType::Map));
    f.ops = oenum<FieldOps>(j, "o", FieldOps::Any, static_cast<int>(FieldOps::Indexed));
    f.applies = oenum<Applies>(j, "ap", Applies::Restart, static_cast<int>(Applies::Restart));
    if (f.applies < Applies::Now) bad("ap is out of range");
    f.read_only = oflag(j, "ro");
    f.min = odbl(j, "mn"), f.max = odbl(j, "mx");
    if (const json* ev = opt(j, "ev")) {
        if (!ev->is_array()) bad("ev is not a list");
        for (const json& v : *ev) {
            if (!v.is_string()) bad("an enum value is not text");
            f.enum_values.push_back(v.get<std::string>());
        }
    }
    return std::make_shared<const FieldSpec>(std::move(f));
}

// an outcome: b base, c chain, r result, w winner, s summary (left out when no row is named), fi formula inputs, ks a raw map key's
// or a raw member's spec, rw a raw member's path as first written (FieldOutcome::raw: registry.json's "field")
json outcome_json(const FieldOutcome& fo) {
    json chain = json::array();
    for (const ChainRow& c : fo.chain) chain.push_back(chain_row_json(c));
    json j = {{"c", std::move(chain)}};
    put_val(j, "b", fo.base);
    put_val(j, "r", fo.result);
    put(j, "w", fo.winner);
    const auto& m = fo.summary;
    if (m.last != -1 || m.prev_other != -1 || m.last_excl != -1 || m.prev_excl_other != -1)
        j["s"] = json::array({m.last, m.prev_other, m.last_excl, m.prev_excl_other});
    if (!fo.formula_inputs.empty()) j["fi"] = fo.formula_inputs;
    // dev.32 R2d: a raw map key's own chain; review-base3: a raw member's too ("raw:<path>", an old path's write of a member no Kiln
    // field covers): without them a kept plan's start named the member a restart field
    if (fo.raw_spec) j["ks"] = key_spec_json(*fo.raw_spec);
    put(j, "rw", fo.raw);
    return j;
}
FieldOutcome outcome_from(const json& j, const Schema& schema, const std::string& registry) {
    FieldOutcome fo;
    const json* chain = opt(j, "c");
    if (!chain || !chain->is_array()) bad("an outcome without its chain");
    for (const json& c : *chain) fo.chain.push_back(chain_row_from(c, schema, registry));
    fo.base = oval(j, "b");
    fo.result = oval(j, "r");
    fo.winner = ostr(j, "w");
    if (const json* s = opt(j, "s")) {
        if (!s->is_array() || s->size() != 4) bad("a summary is not four numbers");
        for (const json& x : *s)
            if (!x.is_number_integer()) bad("a summary is not four numbers");
        fo.summary = {(*s)[0].get<int>(), (*s)[1].get<int>(), (*s)[2].get<int>(), (*s)[3].get<int>()};
    }
    const int last = static_cast<int>(fo.chain.size());
    for (const int i : {fo.summary.last, fo.summary.prev_other, fo.summary.last_excl, fo.summary.prev_excl_other})
        if (i < -1 || i >= last) bad("a summary names no row of its chain");
    if (const json* ks = opt(j, "ks")) fo.raw_spec = key_spec_from(*ks);
    fo.raw = ostr(j, "rw");
    if (const json* fi = opt(j, "fi")) {
        if (!fi->is_array()) bad("formula inputs are not a list");
        for (const json& d : *fi) {
            if (!d.is_number()) bad("a formula input is not a number");
            fo.formula_inputs.push_back(d.get<double>());
        }
    }
    return fo;
}

json result_json(const Result& r) {
    json fields = json::array();
    for (const auto& [ref, fo] : r.fields) fields.push_back(json::array({field_ref_json(ref), outcome_json(fo)}));
    json lines = json::array();
    for (const Line& l : r.lines) {
        json line = {{"k", static_cast<int>(l.kind)}, {"field", field_ref_json(l.field)}};
        put(line, "winner", l.winner), put(line, "loser", l.loser), put(line, "text", l.text);
        put_num(line, "c", static_cast<uint64_t>(l.certainty));
        put(line, "rm", l.raw_map);  // dev.32 R2d
        lines.push_back(std::move(line));
    }
    json added = json::array(), removed = json::array();
    for (const EntryRef& e : r.added) added.push_back(entry_ref_json(e));
    for (const EntryRef& e : r.removed) removed.push_back(entry_ref_json(e));
    json defs = json::array();
    for (const auto& [ref, d] : r.definitions) {
        json def = {{"ref", entry_ref_json(ref)}, {"constructorValues", value_map_json(d.constructor_values)}, {"values", value_map_json(d.values)},
                    {"traits", d.traits}};
        put(def, "like", d.like), put(def, "base", d.base), put(def, "mod", d.mod), put(def, "source", d.source), put_num(def, "n", d.n);
        if (!d.texts.empty()) def["texts"] = d.texts, def["textsBy"] = d.texts_by;  // 32.37 lane G
        defs.push_back(std::move(def));
    }
    json rems = json::array();
    for (const auto& [ref, x] : r.removals) {
        json rem = {{"ref", entry_ref_json(ref)}};
        put(rem, "mod", x.mod), put(rem, "source", x.source), put_num(rem, "stage", static_cast<uint64_t>(x.stage), 1), put_num(rem, "n", x.n);
        put(rem, "reason", x.reason);
        rems.push_back(std::move(rem));
    }
    json out = {{"fields", fields}, {"lines", lines}, {"refused", refusals_json(r.refused)}, {"added", added}, {"removed", removed},
                {"definitions", defs}, {"removals", rems}};
    if (!r.game_texts.empty()) {  // 0.2.0-dev.33.3 F: game entries' own texts; left out when none (a plan without them is as before)
        json gt = json::array();
        for (const auto& [ref, t] : r.game_texts) gt.push_back({{"ref", entry_ref_json(ref)}, {"texts", t.texts}, {"by", t.by}, {"mods", t.mods}});
        out["gameTexts"] = std::move(gt);
    }
    return out;
}
Result result_from(const json& j, const Schema& schema) {
    Result r;
    for (const json& f : arr(j, "fields")) {
        if (!f.is_array() || f.size() != 2) bad("a field is not [field, outcome]");
        const FieldRef ref = field_ref_from(f[0]);
        if (!r.fields.emplace(ref, outcome_from(f[1], schema, ref.registry)).second) bad("a field twice: " + ref.text());
    }
    for (const json& l : arr(j, "lines")) {
        Line line;
        if (!opt(l, "k")) bad("a line without its kind");
        line.kind = oenum<LineKind>(l, "k", LineKind::Overridden, static_cast<int>(LineKind::Yielded));
        line.field = field_ref_from(at(l, "field"));
        line.winner = ostr(l, "winner"), line.loser = ostr(l, "loser"), line.text = ostr(l, "text");
        line.certainty = oenum<Certainty>(l, "c", Certainty::Certain, static_cast<int>(Certainty::BestEffort));
        line.raw_map = ostr(l, "rm");
        r.lines.push_back(std::move(line));
    }
    r.refused = refusals_from(at(j, "refused"));
    for (const json& e : arr(j, "added")) r.added.push_back(entry_ref_from(e));
    for (const json& e : arr(j, "removed")) r.removed.push_back(entry_ref_from(e));
    for (const json& d : arr(j, "definitions")) {
        EntryDefinition def;
        def.like = ostr(d, "like"), def.base = ostr(d, "base"), def.mod = ostr(d, "mod"), def.source = ostr(d, "source"), def.n = ou32(d, "n");
        def.constructor_values = value_map_from(at(d, "constructorValues"));
        def.values = value_map_from(at(d, "values"));
        for (const json& t : arr(d, "traits")) {
            if (!t.is_string()) bad("a trait is not text");
            def.traits.insert(t.get<std::string>());
        }
        if (d.contains("texts")) {  // 32.37 lane G: slot -> language -> text; slot -> the mods that wrote it
            const json& t = d["texts"];
            const json& by = d.contains("textsBy") ? d["textsBy"] : json::object();
            if (!t.is_object() || !by.is_object()) bad("an entry's texts are not objects");
            for (const auto& [slot, langs] : t.items()) {
                if (!langs.is_object()) bad("an entry's texts are not objects");
                for (const auto& [lang, text] : langs.items()) {
                    if (!text.is_string()) bad("an entry's text is not text");
                    def.texts[slot][lang] = text.get<std::string>();
                }
            }
            for (const auto& [slot, mods] : by.items()) {
                if (!mods.is_array()) bad("an entry's text writers are not a list");
                for (const json& m : mods) {
                    if (!m.is_string()) bad("an entry's text writer is not text");
                    def.texts_by[slot].push_back(m.get<std::string>());
                }
            }
        }
        if (!r.definitions.emplace(entry_ref_from(at(d, "ref")), std::move(def)).second) bad("an entry defined twice");
    }
    if (j.contains("gameTexts")) {  // 0.2.0-dev.33.3 F
        for (const json& g : arr(j, "gameTexts")) {
            GameTexts t;
            const json& texts = at(g, "texts");
            const json& by = at(g, "by");
            if (!texts.is_object() || !by.is_object()) bad("a game entry's texts are not objects");
            for (const auto& [slot, langs] : texts.items()) {
                if (!langs.is_object()) bad("a game entry's texts are not objects");
                for (const auto& [lang, text] : langs.items()) {
                    if (!text.is_string()) bad("a game entry's text is not text");
                    t.texts[slot][lang] = text.get<std::string>();
                }
            }
            for (const auto& [slot, langs] : by.items()) {
                if (!langs.is_object()) bad("a game entry's text writers are not objects");
                for (const auto& [lang, mod] : langs.items()) {
                    if (!mod.is_string()) bad("a game entry's text writer is not text");
                    t.by[slot][lang] = mod.get<std::string>();
                }
            }
            for (const json& m : arr(g, "mods")) {
                if (!m.is_string()) bad("a game entry's text mod is not text");
                t.mods.push_back(m.get<std::string>());
            }
            if (t.texts.empty()) bad("a game entry without texts");
            if (!r.game_texts.emplace(entry_ref_from(at(g, "ref")), std::move(t)).second) bad("a game entry's texts twice");
        }
    }
    for (const json& x : arr(j, "removals")) {
        EntryRemoval rem;
        rem.mod = ostr(x, "mod"), rem.source = ostr(x, "source"), rem.stage = oenum<Stage>(x, "stage", Stage::Alter, 2), rem.n = ou32(x, "n");
        rem.reason = ostr(x, "reason");
        if (!r.removals.emplace(entry_ref_from(at(x, "ref")), std::move(rem)).second) bad("an entry removed twice");
    }
    return r;
}

json old_json(const OldWrite& w) {
    json j = {{"k", static_cast<int>(w.kind)}, {"field", field_ref_json(w.field)}};
    put(j, "mod", w.mod), put(j, "who", w.who);
    if (json op = op_json(w.op); !op.empty()) j["op"] = std::move(op);
    put_num(j, "lo", static_cast<uint64_t>(w.list));
    if (!w.list_values.empty()) j["lv"] = values_json(w.list_values);
    put(j, "f", w.front), put(j, "frontWhy", w.front_why);
    put(j, "edits", w.edits);  // G4: a mod built for the Gate's document's entry mark (left out when false: the text as before)
    put(j, "p", w.personal);    // EMBER #11: a personal document's row (left out when false)
    return j;
}
OldWrite old_from(const json& j) {
    OldWrite w;
    if (!opt(j, "k")) bad("an old write without its kind");
    w.kind = oenum<WriterKind>(j, "k", WriterKind::OldPatch, static_cast<int>(WriterKind::Runtime));
    w.mod = ostr(j, "mod"), w.who = ostr(j, "who"), w.field = field_ref_from(at(j, "field"));
    if (const json* op = opt(j, "op")) w.op = op_from(*op);
    w.list = oenum<ListOp>(j, "lo", ListOp::None, static_cast<int>(ListOp::Replace));
    if (const json* lv = opt(j, "lv")) w.list_values = values_from(*lv);
    w.front = oflag(j, "f"), w.front_why = ostr(j, "frontWhy");
    w.edits = oflag(j, "edits");
    w.personal = oflag(j, "p");
    return w;
}

void spec_digest(std::string* out, const FieldSpec& f) {
    json j = {f.name, static_cast<int>(f.type), static_cast<int>(f.element), opt_json(f.min), opt_json(f.max), f.max_items, f.enum_values,
              f.read_only, static_cast<int>(f.applies), f.ref, static_cast<int>(f.ops), f.fixed_length, f.length_field, f.length_offset, f.optional, f.side, f.joined_client};
    *out += j.dump() + "\n";
    for (const FieldSpec& leaf : f.element_fields) spec_digest(out, leaf);
}

}  // namespace

std::string schema_digest(const Schema& schema) {
    std::string s = "format " + std::to_string(schema.format) + "\n";
    for (const auto& [name, reg] : schema.registries) {
        s += json({name, reg.version, reg.add, reg.remove, reg.raw, reg.edits_per_call}).dump() + "\n";
        for (const auto& [fname, f] : reg.fields) spec_digest(&s, f);
        for (const Migration& m : reg.migrations) s += json({m.from, m.to, m.ids, m.fields}).dump() + "\n";
        if (!reg.aliases.empty()) s += "aliases " + json(reg.aliases).dump() + "\n";  // EMBER Q2: what an edit's names mean
        if (!reg.texts.empty()) s += "texts " + json(reg.texts).dump() + "\n";  // 32.37 lane G: the shown texts its adds and edits take
    }
    return sha_hex(s);
}

json plan_json(const Plan& p) {
    json old = json::array();
    for (const OldWrite& w : p.old) old.push_back(old_json(w));
    json places = json::object();
    for (const auto& [k, v] : p.places) places[k] = json::array({v.first, v.second});
    json turns = json::array();
    for (const auto& [mod, b] : p.turns) turns.push_back({{"mod", mod}, {"batch", batch_json(b)}, {"migrated", b.migrated}});
    json out = {{"old", old}, {"result", result_json(p.result)}, {"saveRefused", refusals_json(p.save_refused)}, {"places", places}, {"turns", turns}};
    if (!p.elements.empty()) out["elements"] = p.elements;  // G4: left out when there are none (a plan without array entries reads as before)
    if (!p.docs.empty()) {  // G4 (review): the Gate documents' edits, left out when there are none
        json docs = json::array();
        for (const auto& [mod, b] : p.docs) docs.push_back({{"mod", mod}, {"batch", batch_json(b)}});
        out["docs"] = std::move(docs);
    }
    return out;
}

bool plan_in(const json& j, const Schema& schema, Plan* out, std::string* why) {
    try {
        Plan p;
        for (const json& w : arr(j, "old")) p.old.push_back(old_from(w));
        p.result = result_from(at(j, "result"), schema);
        p.save_refused = refusals_from(at(j, "saveRefused"));
        const json& places = at(j, "places");
        if (!places.is_object()) bad("places is not an object");
        for (auto it = places.begin(); it != places.end(); ++it) {
            const json& v = it.value();
            if (!v.is_array() || v.size() != 2 || !v[0].is_string() || !v[1].is_string()) bad("a place is not [key, type]");
            p.places[it.key()] = {v[0].get<std::string>(), v[1].get<std::string>()};
        }
        if (j.contains("elements")) {  // G4: array entries' elements
            const json& els = at(j, "elements");
            if (!els.is_object()) bad("elements is not an object");
            for (auto it = els.begin(); it != els.end(); ++it) {
                if (!it.value().is_number_integer() || it.value().get<int64_t>() < 0 || it.value().get<int64_t>() > INT32_MAX) bad("an element is not a place in a list");
                p.elements[it.key()] = static_cast<int32_t>(it.value().get<int64_t>());
            }
        }
        // G2: the stage callbacks' turns (an entry without them is one no keyed callback reached)
        if (j.contains("turns")) {
            const json& turns = at(j, "turns");
            if (!turns.is_array()) bad("turns is not a list");
            for (const json& t : turns) {
                if (!t.is_object() || !t.contains("mod") || !t["mod"].is_string() || !t.contains("batch")) bad("a turn is not {mod, batch}");
                Batch b;
                std::vector<Refusal> refused;
                std::string err;
                if (!parse_batch(t["batch"], schema, &b, &refused, &err)) bad("a stage callback's turn cannot be read: " + err);
                if (!refused.empty()) bad("a stage callback's turn has an edit this Kiln refuses: " + refused.front().reason);
                if (t.contains("migrated")) {
                    if (!t["migrated"].is_array()) bad("a turn's migrated is not a list");
                    for (const json& m : t["migrated"]) {
                        if (!m.is_string()) bad("a turn's migrated note is not a text");
                        b.migrated.push_back(m.get<std::string>());
                    }
                }
                p.turns.emplace_back(t["mod"].get<std::string>(), std::move(b));
            }
        }
        // G4 (review): the Gate documents' edits (an entry without them had none)
        if (j.contains("docs")) {
            const json& docs = at(j, "docs");
            if (!docs.is_array()) bad("docs is not a list");
            for (const json& t : docs) {
                if (!t.is_object() || !t.contains("mod") || !t["mod"].is_string() || !t.contains("batch")) bad("a document's edits are not {mod, batch}");
                Batch b;
                std::vector<Refusal> refused;
                std::string err;
                if (!parse_batch(t["batch"], schema, &b, &refused, &err)) bad("a boot document's edits cannot be read: " + err);
                if (!refused.empty()) bad("a boot document's edits have one this Kiln refuses: " + refused.front().reason);
                p.docs.emplace_back(t["mod"].get<std::string>(), std::move(b));
            }
        }
        *out = std::move(p);
        return true;
    } catch (const Bad& b) {
        return *why = b.why, false;
    } catch (const std::exception& e) {
        return *why = e.what(), false;
    }
}

std::string file_of(const std::string& key) { return std::string(kDir) + "/" + key.substr(0, 32) + ".json"; }

// An entry: one header line, {"format", "key", "parts", "check", "bytes"} ("check": the SHA-256 of the plan's text, "bytes" its
// length), then the plan's text. The digest is taken over the text as read: nothing is written out again to check it.
std::string entry_text(const std::string& key, const json& parts, const Plan& p) {
    const std::string body = plan_json(p).dump();
    const json header = {{"format", kFormat}, {"key", key}, {"parts", parts}, {"check", sha_hex(body)}, {"bytes", body.size()}};
    return header.dump() + "\n" + body;
}

// A text member of j, or empty when it is missing or of another type (json::value throws on another type: a hand-edited
// header or index must read as damaged, never throw out of the stage; review-p3x).
static std::string text_of(const json& j, const char* k) {
    const auto it = j.find(k);
    return it != j.end() && it->is_string() ? it->get<std::string>() : std::string();
}

bool read_entry(const std::string& text, const std::string& key, const Schema& schema, Plan* out, std::string* why) {
    const size_t nl = text.find('\n');
    if (nl == std::string::npos) return *why = "it is not a plan entry (cut short or damaged)", false;
    const json h = json::parse(std::string_view(text).substr(0, nl), nullptr, false);
    if (!h.is_object()) return *why = "its header is not JSON (damaged)", false;
    if (text_of(h, "format") != kFormat) return *why = "another format", false;
    if (text_of(h, "key") != key) return *why = "it is another start's plan", false;
    const std::string_view body = std::string_view(text).substr(nl + 1);
    if (!h.contains("bytes") || !h["bytes"].is_number_unsigned() || h["bytes"].get<size_t>() != body.size())
        return *why = "its plan is not as long as its header says (cut short)", false;
    if (!h.contains("check") || !h["check"].is_string() || sha_hex(std::string(body)) != h["check"].get<std::string>())
        return *why = "its plan does not match its digest (changed after Kiln wrote it)", false;
    const json plan = json::parse(body, nullptr, false);
    if (plan.is_discarded()) return *why = "its plan is not JSON", false;
    return plan_in(plan, schema, out, why);
}

std::vector<Kept> read_index(const std::string& text) {
    std::vector<Kept> out;
    const json j = json::parse(text, nullptr, false);
    if (!j.is_object() || text_of(j, "format") != kFormat || !j.contains("kept") || !j["kept"].is_array()) return out;
    for (const json& k : j["kept"]) {
        if (!k.is_object() || !k.contains("key") || !k["key"].is_string() || k["key"].get<std::string>().size() != 64 || !k.contains("bytes") ||
            !k["bytes"].is_number_unsigned())
            continue;
        out.push_back({k["key"].get<std::string>(), k.value("parts", json::object()), k["bytes"].get<size_t>()});
    }
    return out;
}

std::string index_text(const std::vector<Kept>& kept) {
    json a = json::array();
    for (const Kept& k : kept) a.push_back({{"key", k.key}, {"parts", k.parts}, {"bytes", k.bytes}});
    return json{{"format", kFormat}, {"kept", a}}.dump(1);
}

void keep(std::vector<Kept> kept, const Kept& fresh, std::vector<Kept>* out, std::vector<std::string>* gone) {
    out->clear();
    gone->clear();
    size_t bytes = 0;
    auto take = [&](const Kept& k) {
        if (out->size() < kKeep && k.bytes <= kMaxBytes / 2 && bytes + k.bytes <= kMaxBytes) {
            out->push_back(k);
            bytes += k.bytes;
        } else {
            gone->push_back(k.key);
        }
    };
    take(fresh);
    for (const Kept& k : kept)
        if (k.key != fresh.key) take(k);
}

std::string what_differs(const json& now, const std::vector<Kept>& kept) {
    if (kept.empty() || !kept.front().parts.is_object() || !now.is_object()) return "";
    static const std::pair<const char*, const char*> kWords[] = {
        {"inputs", "the mods' registry edits (data sections, batches before the stage) or their order"},
        {"generations", "the mods' generations (a mod built for the Gate, or no longer)"},
        {"code", "the code and inputs of the mods' stage callbacks (Kiln.Host's fingerprints)"},
        {"order", "the mods Kiln.Host loads and their versions (a keyed stage callback may depend on them)"},
        {"old", "the older paths' boot documents"},
        {"base", "the game data the stage read"},
        {"hooks", "the values Kiln's hooks read from the game's code (limits)"},
        {"archive", "the archive writer's packages named on the game data"},
        {"regmap", "the regmap"},
        {"exe", "the game build"},
        {"build", "Kiln's build"},
        {"kiln", "Kiln's version"},
        {"schema", "the registries' schema"},
        {"fronts", "the front-end candidates"},
    };
    const json& was = kept.front().parts;
    std::string out;
    for (const auto& [k, words] : kWords)
        if (now.value(k, json()) != was.value(k, json())) out += (out.empty() ? "" : ", ") + std::string(words);
    for (auto it = now.begin(); it != now.end(); ++it) {  // any other part (a later format's)
        bool named = false;
        for (const auto& [k, words] : kWords) named = named || it.key() == k;
        if (!named && it.value() != was.value(it.key(), json())) out += (out.empty() ? "" : ", ") + it.key();
    }
    return out.empty() ? "the same parts as the newest kept plan, which is no longer there" : out;
}

}  // namespace kc::registry::plan_cache
