// SPDX-License-Identifier: MIT
// kiln.content: differential proof of incremental front-end adoption (registry_entries_adopt / compose_adopt) against full
// registry::compose(), field by field including refusals and their order, across targeted edge cases, fallback cases, and 200
// seeded generated worlds. Built with ASan/UBSan by registry_entries_adopt_test.sh; no game process.
#include <algorithm>
#include <cmath>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <memory>
#include <mutex>
#include <random>
#include <set>
#include <sstream>
#include <string>
#include <vector>

#include "../registry/schema_ir.h"
#include "../registry_entries.h"
#include "services/kiln_gamedata.h"

namespace kc {
const KilnApi* g_api = nullptr;
static StoreMutex g_mu;
StoreMutex& store_mutex() { return g_mu; }
void logf(int, const char*, ...) {}

uint32_t fnv1a(const void* data, size_t n) {
    uint32_t h = 2166136261u;
    const auto* p = static_cast<const uint8_t*>(data);
    for (size_t i = 0; i < n; ++i) h = (h ^ p[i]) * 16777619u;
    return h;
}
bool guid_parse(const std::string& s, uint8_t out[16]) {
    if (s.size() != 36) return false;
    auto hex = [](char c) -> int {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'a' && c <= 'f') return c - 'a' + 10;
        if (c >= 'A' && c <= 'F') return c - 'A' + 10;
        return -1;
    };
    size_t bi = 0;
    for (size_t i = 0; i < 36;) {
        if (i == 8 || i == 13 || i == 18 || i == 23) {
            if (s[i++] != '-') return false;
            continue;
        }
        const int hi = hex(s[i]), lo = hex(s[i + 1]);
        if (hi < 0 || lo < 0) return false;
        out[bi++] = static_cast<uint8_t>((hi << 4) | lo);
        i += 2;
    }
    return bi == 16;
}
std::vector<FrontEndEntry> clones_front_end_entries() { return {}; }
std::vector<FrontEndEntry> nc_front_end_entries() { return {}; }
void clones_registry_mark(const uint8_t*) {}
bool clones_registry_known(const uint8_t*) { return false; }
bool clones_section_available(uint32_t, std::string*) { return true; }
std::string clones_state(const uint8_t*, std::string*) { return {}; }
bool nc_registered_guid(uint32_t, const std::string&, std::string*) { return true; }
bool nc_registry_registered(uint32_t, const std::string&, std::string*) { return true; }
void nc_registry_record(uint32_t, const std::string&, const std::string&) {}
KilnResult nc_define(KilnOwner, uint32_t, const std::string&, bool, const std::string&, std::string*) { return KILN_OK; }
uint32_t nc_forget_unbound(KilnOwner) { return 0; }
namespace gd {
KilnResult clones_define(KilnOwner, uint32_t, const std::string&, bool, const std::string&, std::string*) { return KILN_OK; }
uint32_t clones_forget_unbound(KilnOwner) { return 0; }
}  // namespace gd
namespace registry::declared {
bool is_declared_name(const std::string&) { return false; }
}  // namespace registry::declared
}  // namespace kc

using namespace kc;
using namespace kc::registry;

namespace {

int g_checks = 0, g_failures = 0;
void check(bool ok, const std::string& msg) {
    ++g_checks;
    if (!ok) {
        ++g_failures;
        std::printf("FAIL: %s\n", msg.c_str());
    }
}

// ---- Exact field-by-field Result comparator ----
bool exact_value(const Value& a, const Value& b) {
    if (a.kind != b.kind) return false;
    switch (a.kind) {
        case Value::None: return true;
        case Value::Int: return a.i == b.i;
        case Value::Num: return (std::isnan(a.d) && std::isnan(b.d)) || a.d == b.d;
        case Value::Bool: return a.b == b.b;
        case Value::Text: return a.t == b.t;
        case Value::List:
            if (a.list.size() != b.list.size()) return false;
            for (size_t i = 0; i < a.list.size(); ++i)
                if (!exact_value(a.list[i], b.list[i])) return false;
            return true;
        case Value::Struct:
            if (a.keys != b.keys || a.list.size() != b.list.size()) return false;
            for (size_t i = 0; i < a.list.size(); ++i)
                if (!exact_value(a.list[i], b.list[i])) return false;
            return true;
    }
    return false;
}

bool same_field(const FieldSpec& a, const FieldSpec& b) {
    return a.name == b.name && a.type == b.type && a.element == b.element && a.min == b.min && a.max == b.max &&
           a.max_items == b.max_items && a.min_items == b.min_items && a.enum_values == b.enum_values &&
           a.read_only == b.read_only && a.applies == b.applies && a.ref == b.ref && a.ops == b.ops &&
           a.fixed_length == b.fixed_length && a.length_field == b.length_field && a.length_offset == b.length_offset &&
           a.optional == b.optional && a.keys == b.keys && a.raw_tier == b.raw_tier && a.adds_keys == b.adds_keys &&
           a.side == b.side && a.joined_client == b.joined_client &&
           std::equal(a.element_fields.begin(), a.element_fields.end(), b.element_fields.begin(), b.element_fields.end(), same_field);
}

bool exact_spec(const std::shared_ptr<const FieldSpec>& a, const std::shared_ptr<const FieldSpec>& b) {
    return bool(a) == bool(b) && (!a || same_field(*a, *b));
}

bool exact_op(const Op& a, const Op& b) {
    return a.set == b.set && exact_value(a.value, b.value) && a.mul == b.mul && a.add == b.add && a.min == b.min &&
           a.max == b.max && a.raise_only == b.raise_only && a.lower_only == b.lower_only && a.base_game == b.base_game;
}

bool exact_elem(const ElementRef& a, const ElementRef& b) {
    return a.on == b.on && a.list == b.list && a.all == b.all && a.index == b.index && a.leaf == b.leaf;
}

bool exact_chain_row(const ChainRow& a, const ChainRow& b, std::string* why) {
    auto diff = [&](const char* f) { *why = std::string("ChainRow.") + f; return false; };
    if (a.kind != b.kind) return diff("kind");
    if (a.raw != b.raw) return diff("raw");
    if (a.raw_map != b.raw_map) return diff("raw_map");
    if (!exact_elem(a.element, b.element)) return diff("element");
    if (!exact_spec(a.element_spec, b.element_spec)) return diff("element_spec");
    if (a.mod != b.mod) return diff("mod");
    if (a.who != b.who) return diff("who");
    if (a.archive_field != b.archive_field) return diff("archive_field");
    if (a.stand_in != b.stand_in) return diff("stand_in");
    if (a.stage != b.stage) return diff("stage");
    if (a.source != b.source) return diff("source");
    if (a.n != b.n) return diff("n");
    if (!exact_op(a.op, b.op)) return diff("op");
    if (a.list != b.list) return diff("list");
    if (a.list_values.size() != b.list_values.size()) return diff("list_values.size");
    for (size_t i = 0; i < a.list_values.size(); ++i)
        if (!exact_value(a.list_values[i], b.list_values[i])) return diff("list_values[i]");
    if (a.exclusive != b.exclusive) return diff("exclusive");
    if (a.front != b.front) return diff("front");
    if (a.generation != b.generation) return diff("generation");
    if (a.live != b.live) return diff("live");
    if (!exact_value(a.game_base, b.game_base)) return diff("game_base");
    if (!exact_value(a.after, b.after)) return diff("after");
    if (a.reward_order != b.reward_order) return diff("reward_order");
    return true;
}

std::string diff_results(const Result& got, const Result& want) {
    if (got.added != want.added) {
        std::ostringstream o;
        o << "added differs (got " << got.added.size() << ", want " << want.added.size() << ")";
        for (size_t i = 0; i < std::min(got.added.size(), want.added.size()); ++i)
            if (!(got.added[i] == want.added[i])) {
                o << " first at [" << i << "]: " << got.added[i].registry << "|" << got.added[i].id
                  << " vs " << want.added[i].registry << "|" << want.added[i].id;
                break;
            }
        return o.str();
    }
    if (got.removed != want.removed) return "removed differs";
    if (got.removals.size() != want.removals.size()) return "removals.size differs";
    for (const auto& [k, a] : got.removals) {
        const auto it = want.removals.find(k);
        if (it == want.removals.end()) return "extra removal " + k.registry + "|" + k.id;
        const auto& b = it->second;
        if (a.mod != b.mod || a.source != b.source || a.stage != b.stage || a.n != b.n || a.reason != b.reason)
            return "removal differs for " + k.registry + "|" + k.id;
    }
    if (got.definitions.size() != want.definitions.size()) {
        return "definitions.size differs (got " + std::to_string(got.definitions.size()) + ", want " + std::to_string(want.definitions.size()) + ")";
    }
    for (const auto& [k, a] : got.definitions) {
        const auto it = want.definitions.find(k);
        if (it == want.definitions.end()) return "extra definition " + k.registry + "|" + k.id;
        const auto& b = it->second;
        if (a.like != b.like || a.base != b.base || a.mod != b.mod || a.source != b.source || a.n != b.n)
            return "definition meta differs for " + k.registry + "|" + k.id;
        if (a.traits != b.traits) return "definition traits differ for " + k.registry + "|" + k.id;
        if (a.texts != b.texts || a.texts_by != b.texts_by) return "definition texts differ for " + k.registry + "|" + k.id;
        auto diff_vmap = [&](const char* which, const std::map<std::string, Value>& ma, const std::map<std::string, Value>& mb) -> std::string {
            if (ma.size() != mb.size())
                return std::string("definition ") + which + ".size differs for " + k.registry + "|" + k.id + " (" + std::to_string(ma.size()) + " vs " + std::to_string(mb.size()) + ")";
            for (const auto& [fk, fv] : ma) {
                const auto fit = mb.find(fk);
                if (fit == mb.end()) return std::string("definition ") + which + " extra key " + fk + " on " + k.registry + "|" + k.id;
                if (!exact_value(fv, fit->second))
                    return std::string("definition ") + which + "[" + fk + "] differs on " + k.registry + "|" + k.id + ": " + fv.text_of() + " vs " + fit->second.text_of();
            }
            return {};
        };
        if (std::string e = diff_vmap("constructor_values", a.constructor_values, b.constructor_values); !e.empty()) return e;
        if (std::string e = diff_vmap("values", a.values, b.values); !e.empty()) return e;
    }
    if (got.fields.size() != want.fields.size()) {
        std::string extra;
        for (const auto& [k, _] : got.fields)
            if (!want.fields.count(k)) { extra = " extra=" + k.text(); break; }
        for (const auto& [k, _] : want.fields)
            if (!got.fields.count(k)) { extra += " missing=" + k.text(); break; }
        return "fields.size differs (got " + std::to_string(got.fields.size()) + ", want " + std::to_string(want.fields.size()) + ")" + extra;
    }
    for (const auto& [k, a] : got.fields) {
        const auto it = want.fields.find(k);
        if (it == want.fields.end()) return "extra field " + k.text();
        const auto& b = it->second;
        if (!exact_value(a.base, b.base)) return "field base differs for " + k.text() + ": " + a.base.text_of() + " vs " + b.base.text_of();
        if (!exact_value(a.result, b.result)) return "field result differs for " + k.text() + ": " + a.result.text_of() + " vs " + b.result.text_of();
        if (a.winner != b.winner) return "field winner differs for " + k.text() + ": " + a.winner + " vs " + b.winner;
        if (a.raw != b.raw) return "field raw differs for " + k.text();
        if (!exact_spec(a.raw_spec, b.raw_spec)) return "field raw_spec differs for " + k.text();
        if (a.summary.last != b.summary.last || a.summary.prev_other != b.summary.prev_other ||
            a.summary.last_excl != b.summary.last_excl || a.summary.prev_excl_other != b.summary.prev_excl_other)
            return "field summary differs for " + k.text();
        if (a.formula_inputs != b.formula_inputs) return "field formula_inputs differ for " + k.text();
        if (a.chain.size() != b.chain.size())
            return "field chain.size differs for " + k.text() + " (" + std::to_string(a.chain.size()) + " vs " + std::to_string(b.chain.size()) + ")";
        for (size_t i = 0; i < a.chain.size(); ++i) {
            std::string why;
            if (!exact_chain_row(a.chain[i], b.chain[i], &why))
                return "field chain[" + std::to_string(i) + "] " + why + " differs for " + k.text();
        }
    }
    if (got.lines.size() != want.lines.size())
        return "lines.size differs (got " + std::to_string(got.lines.size()) + ", want " + std::to_string(want.lines.size()) + ")";
    for (size_t i = 0; i < got.lines.size(); ++i) {
        const auto& a = got.lines[i];
        const auto& b = want.lines[i];
        if (a.kind != b.kind || !(a.field == b.field) || a.winner != b.winner || a.loser != b.loser ||
            a.text != b.text || a.certainty != b.certainty || a.raw_map != b.raw_map)
            return "lines[" + std::to_string(i) + "] differs: (" + a.field.text() + " " + a.text + ") vs (" + b.field.text() + " " + b.text + ")";
    }
    if (got.refused.size() != want.refused.size()) {
        std::ostringstream o;
        o << "refused.size differs (got " << got.refused.size() << ", want " << want.refused.size() << ")\n";
        for (size_t i = 0; i < got.refused.size(); ++i)
            o << "  got[" << i << "]=" << got.refused[i].mod << "|" << stage_name(got.refused[i].stage) << "#" << got.refused[i].n << " " << got.refused[i].reason << "\n";
        for (size_t i = 0; i < want.refused.size(); ++i)
            o << "  want[" << i << "]=" << want.refused[i].mod << "|" << stage_name(want.refused[i].stage) << "#" << want.refused[i].n << " " << want.refused[i].reason << "\n";
        return o.str();
    }
    for (size_t i = 0; i < got.refused.size(); ++i) {
        const auto& a = got.refused[i];
        const auto& b = want.refused[i];
        if (a.mod != b.mod || a.source != b.source || a.stage != b.stage || a.n != b.n || a.reason != b.reason ||
            a.entry != b.entry || a.registry != b.registry || a.id != b.id || a.field != b.field || a.raw != b.raw) {
            return "refused[" + std::to_string(i) + "] differs:\n  got:  " + a.mod + "|" + a.source + "|" + stage_name(a.stage) + "#" +
                   std::to_string(a.n) + " " + a.registry + "|" + a.id + "." + a.field + " :: " + a.reason +
                   "\n  want: " + b.mod + "|" + b.source + "|" + stage_name(b.stage) + "#" +
                   std::to_string(b.n) + " " + b.registry + "|" + b.id + "." + b.field + " :: " + b.reason;
        }
    }
    if (got.stand_ins_out != want.stand_ins_out || got.stand_ins_partial != want.stand_ins_partial) return "stand-ins differ";
    if (got.fog_samples.size() != want.fog_samples.size()) return "fog samples differ";
    for (const auto& [name, sample] : got.fog_samples) {
        const auto it = want.fog_samples.find(name);
        if (it == want.fog_samples.end() || it->second.value != sample.value || it->second.winner != sample.winner)
            return "fog sample differs for " + name;
    }
    if (got.game_texts != want.game_texts) return "game_texts differs";
    return {};
}

// Reference oracle: the exact full compose + boot_fields + pre_refused + adopted restart-field refusal pass.
Result full_compose_oracle(const RegistryLive& in) {
    Result r = compose(*in.schema, in.base, in.old, in.mods);
    for (const auto& [ref, field] : in.boot_fields) r.fields[ref] = field;
    r.refused.insert(r.refused.begin(), in.pre_refused.begin(), in.pre_refused.end());
    for (auto it = r.fields.begin(); it != r.fields.end();) {
        const auto def = r.definitions.find({it->first.registry, it->first.id});
        const auto* rs = in.schema->registry(it->first.registry);
        const auto* f = rs ? rs->field(it->first.field) : nullptr;
        if (def == r.definitions.end() || !front_end_definition(def->second) || !f || f->applies != Applies::Restart) {
            ++it;
            continue;
        }
        for (const auto& row : it->second.chain) {
            if (row.mod.empty()) continue;
            Refusal ref;
            ref.mod = row.mod, ref.source = row.source, ref.stage = Stage::Alter, ref.registry = it->first.registry, ref.id = it->first.id;
            ref.field = it->first.field;
            ref.reason = "RestartRequired: " + it->first.text() + " is a restart field of an entry " +
                         def->second.source.substr(sizeof(kFrontEndSource) - 1) +
                         " defines after the start wrote its restart fields; this edit was not applied";
            r.refused.push_back(std::move(ref));
        }
        it = r.fields.erase(it);
    }
    return r;
}

std::string mk_guid(uint32_t kind, uint32_t idx) {
    char b[40];
    std::snprintf(b, sizeof b, "%08x-0000-4000-8000-%012x", kind, static_cast<unsigned>(idx));
    return b;
}
std::string mk_hex(uint32_t v) {
    char b[16];
    std::snprintf(b, sizeof b, "0x%08x", v);
    return b;
}
Value mk_struct(std::vector<std::pair<std::string, Value>> kv) {
    Value v;
    v.kind = Value::Struct;
    std::sort(kv.begin(), kv.end(), [](const auto& a, const auto& b) { return a.first < b.first; });
    for (auto& [k, val] : kv) v.keys.push_back(std::move(k)), v.list.push_back(std::move(val));
    return v;
}
Value mk_configs(std::vector<std::pair<std::string, double>> kv) {
    std::vector<std::pair<std::string, Value>> cells;
    for (const auto& [k, d] : kv)
        cells.emplace_back(k, mk_struct({{"kind", Value::text("float")}, {"value", Value::number(d)}}));
    return mk_struct(std::move(cells));
}

FieldSpec mk_field(const char* name, FieldType type, Applies applies = Applies::Now, const char* ref = "") {
    FieldSpec f;
    f.name = name, f.type = type, f.applies = applies, f.ref = ref;
    f.ops = type == FieldType::List ? FieldOps::List : (type == FieldType::Id || type == FieldType::Enum || type == FieldType::Bool) ? FieldOps::Set : FieldOps::Number;
    if (type == FieldType::Int) f.min = 0, f.max = 1000;
    if (type == FieldType::Float) f.min = -100.0, f.max = 1000.0;
    return f;
}

std::shared_ptr<const registry::Schema> test_schema() {
    registry::Schema s;
    auto reg = [&](const char* name, bool add = true, bool rem = false, bool raw = true) -> RegistrySpec& {
        auto& r = s.registries[name];
        r.name = name, r.add = add, r.remove = rem, r.raw = raw;
        return r;
    };
    {
        auto& items = reg("items", true, true, true);
        items.texts = {"name", "description"};
        items.fields["maxStack"] = mk_field("maxStack", FieldType::Int);
        items.fields["maxStack"].min = 1;
        items.fields["damage"] = mk_field("damage", FieldType::Float);
        items.fields["drawTime"] = mk_field("drawTime", FieldType::Float);
        items.fields["chargeTime"] = mk_field("chargeTime", FieldType::Float);
        items.fields["bootOnly"] = mk_field("bootOnly", FieldType::Int, Applies::Restart);
        FieldSpec perks = mk_field("perks", FieldType::List, Applies::Now, "perks");
        perks.element = FieldType::Id;
        items.fields["perks"] = perks;
        FieldSpec cfg = mk_field("configs", FieldType::Map);
        cfg.keys = "configId", cfg.raw_tier = true, cfg.adds_keys = true;
        items.fields["configs"] = cfg;
    }
    {
        auto& recipes = reg("recipes", true, true, true);
        FieldSpec stack = mk_field("inputs", FieldType::List);
        stack.element = FieldType::Struct;
        FieldSpec item = mk_field("item", FieldType::Id, Applies::Now, "items");
        FieldSpec count = mk_field("count", FieldType::Int);
        count.min = 1;
        stack.element_fields = {item, count};
        recipes.fields["inputs"] = stack;
        recipes.fields["duration"] = mk_field("duration", FieldType::Float);
        recipes.fields["bootDur"] = mk_field("bootDur", FieldType::Int, Applies::Restart);
    }
    {
        auto& cr = reg("creatures", true, false, true);
        cr.fields["level"] = mk_field("level", FieldType::Int);
        cr.fields["scale"] = mk_field("scale", FieldType::Float);
        cr.fields["size"] = mk_field("size", FieldType::Int, Applies::Restart);
    }
    {
        auto& imp = reg("impacts", true, false, true);
        imp.fields["lifetime"] = mk_field("lifetime", FieldType::Float);
    }
    {
        auto& st = reg("storage", false, false, false);
        st.fields["craftingStock"] = mk_field("craftingStock", FieldType::Bool);
        st.fields["areaDeposit"] = mk_field("areaDeposit", FieldType::Bool);
        st.fields["bootFlag"] = mk_field("bootFlag", FieldType::Bool, Applies::Restart);
    }
    {
        auto& bf = reg("buffs", true, false, false);
        bf.texts = {"name", "description"};
        bf.fields["magnitude"] = mk_field("magnitude", FieldType::Float);
        bf.fields["bootMag"] = mk_field("bootMag", FieldType::Float, Applies::Restart);
        FieldSpec cfg = mk_field("configs", FieldType::Map);
        cfg.keys = "configId", cfg.raw_tier = true;
        bf.fields["configs"] = cfg;
    }
    {
        auto& pk = reg("perks", true, false, false);
        pk.texts = {"name", "description"};
        pk.fields["value"] = mk_field("value", FieldType::Float);
    }
    {
        auto& ab = reg("abilities", true, false, false);
        ab.fields["length"] = mk_field("length", FieldType::Float);
        ab.fields["impact"] = mk_field("impact", FieldType::Id, Applies::Now, "impacts");
    }
    return std::make_shared<const registry::Schema>(std::move(s));
}

RegistryLive make_base_live(const std::shared_ptr<const registry::Schema>& schema, bool partial = false) {
    RegistryLive in;
    in.schema = schema;
    in.partial_base = partial;
    auto add = [&](const char* reg, const char* id, std::map<std::string, Value> fields, std::set<std::string> traits,
                   uint32_t kind, uint32_t idx, bool in_base_model = true, bool with_guid = true, bool with_num = true) {
        if (in_base_model) {
            BaseModel::Entry e;
            e.id = id, e.fields = std::move(fields), e.traits = std::move(traits);
            in.base.registries[reg].push_back(std::move(e));
        }
        if (with_guid) in.ids[std::string(reg) + "|" + id] = mk_guid(kind, idx);
        if (with_num) in.nums[std::string(reg) + "|" + id] = (kind << 16) ^ idx ^ 0x12345678u;
    };
    add("perks", "game:perk_a", {{"value", Value::number(0.1)}}, {}, 0x08, 1, !partial, true, false);
    add("perks", "game:perk_b", {{"value", Value::number(0.2)}}, {}, 0x08, 2, !partial, true, false);
    add("items", "game:wood", {{"maxStack", Value::integer(10)}, {"damage", Value::number(5.0)}, {"drawTime", Value::number(1.0)},
                               {"bootOnly", Value::integer(2)}, {"perks", Value::of_list({Value::text("game:perk_a")})},
                               {"configs", mk_configs({{"0x765574f2", 1.5}})}}, {"material"}, 0x01, 1, true);
    add("items", "game:sword", {{"maxStack", Value::integer(1)}, {"damage", Value::number(20.0)}, {"drawTime", Value::number(0.8)},
                                {"bootOnly", Value::integer(3)}, {"perks", Value::of_list({})},
                                {"configs", mk_configs({{"0x765574f2", 2.0}})}}, {"weapon"}, 0x01, 2, true);
    add("recipes", "game:plank", {{"inputs", Value::of_list({mk_struct({{"count", Value::integer(2)}, {"item", Value::text("game:wood")}})})},
                                  {"duration", Value::number(1.5)}, {"bootDur", Value::integer(1)}}, {}, 0x02, 1, !partial);
    add("creatures", "game:wolf", {{"level", Value::integer(5)}, {"scale", Value::number(1.0)}, {"size", Value::integer(2)}}, {"wildlife"}, 0x07, 1, true, true, false);
    add("creatures", "game:boar", {{"level", Value::integer(3)}, {"scale", Value::number(1.2)}, {"size", Value::integer(1)}}, {"wildlife", "boss"}, 0x07, 2, true, true, false);
    add("impacts", "game:bolt", {{"lifetime", Value::number(2.0)}}, {}, 0x12, 1, !partial, true, false);
    add("storage", "game:chest", {{"craftingStock", Value::boolean(false)}, {"areaDeposit", Value::boolean(false)}, {"bootFlag", Value::boolean(false)}},
        {"container"}, 0x13, 1, true, true, false);
    add("buffs", "game:chill", {{"magnitude", Value::number(0.25)}, {"bootMag", Value::number(1.0)},
                                {"configs", mk_configs({{"0x765574f2", 0.5}})}}, {}, 0x0c, 1, true, false, true);
    add("abilities", "game:cast", {{"length", Value::number(1.0)}, {"impact", Value::text("game:bolt")}}, {}, 0x0b, 1, !partial, true, false);

    in.base.same_as["items"]["chargeTime"] = "drawTime";
    in.base.raw_cover["items"]["maxstacksize"] = {"maxStack", false};
    in.base.raw = [](const std::string& reg, const std::string& id, const std::string& key, std::string* why) -> std::optional<RawMember> {
        if (reg == "items" && key == "customfloat" && id == "game:sword") {
            RawMember rm;
            rm.spec = mk_field("customFloat", FieldType::Float);
            rm.value = Value::number(3.5);
            return rm;
        }
        if (reg == "items" && key == "mode" && id == "game:sword") {  // an enum whose names nobody knows here: any name is taken
            RawMember rm;
            rm.spec = mk_field("mode", FieldType::Enum);
            rm.spec.open_enum = true;
            rm.value = Value::text("Easy");
            return rm;
        }
        *why = "no raw member " + key + " on " + id;
        return std::nullopt;
    };
    return in;
}

Batch mk_batch(const registry::Schema& s, const std::string& mod, const char* stage, const json& edits, const std::string& src = "content/m.json") {
    Batch b;
    std::vector<Refusal> ref;
    std::string why;
    const bool ok = parse_batch(json{{"ir", 1}, {"mod", mod}, {"stage", stage}, {"source", src}, {"edits", edits}}, s, &b, &ref, &why);
    check(ok && ref.empty(), "fixture batch parse (" + mod + "/" + stage + "): " + why + (ref.empty() ? "" : " / " + ref.front().reason));
    return b;
}

void init_stage_result(RegistryLive& in, bool prepend_pre = true) {
    in.result = compose(*in.schema, in.base, in.old, in.mods);
    for (const auto& [ref, field] : in.boot_fields) in.result.fields[ref] = field;
    if (prepend_pre) in.result.refused.insert(in.result.refused.begin(), in.pre_refused.begin(), in.pre_refused.end());
}

void verify_adopt(const std::string& label, RegistryLive& in, const std::vector<FrontEndEntry>& defs,
                  int expect_mode /* 1=incremental, -1=fallback, 0=either */, size_t* inc_cnt = nullptr, size_t* fb_cnt = nullptr) {
    std::vector<std::string> notes;
    AdoptStats stats;
    const size_t n = registry_entries_adopt(&in, defs, &notes, &stats);
    if (expect_mode) check(n > 0, label + ": expected an adoption");
    if (n > 0) {
        if (stats.incremental && inc_cnt) ++(*inc_cnt);
        if (stats.full_fallback && fb_cnt) ++(*fb_cnt);
        if (expect_mode == 1)
            check(stats.incremental && !stats.full_fallback,
                  label + ": expected incremental fast path, got fallback (" + stats.fallback_reason + ")");
        if (expect_mode == -1)
            check(stats.full_fallback && !stats.incremental && !stats.fallback_reason.empty(),
                  label + ": expected full-compose fallback, got incremental");
        const Result want = full_compose_oracle(in);
        const std::string diff = diff_results(in.result, want);
        check(diff.empty(), label + ": result parity vs full compose: " + diff);
    }
}

// ---- Targeted tests T1..T10 ----
void test_targeted(const std::shared_ptr<const registry::Schema>& schema) {
    // T1: Exact-id edits across Alter & Final, gen 0 & gen 1, mixed refusals & ordering, restart fields, texts refusal
    {
        RegistryLive in = make_base_live(schema);
        ModInput m0; m0.id = "m0"; m0.generation = 0;
        m0.batches = {
            mk_batch(*schema, "m0", "alter", {
                {{"registry", "items"}, {"select", "game:missing0"}, {"field", "maxStack"}, {"op", 5}},
                {{"registry", "items"}, {"select", "fe:blade"}, {"field", "maxStack"}, {"op", 40}},
                {{"registry", "items"}, {"select", "fe:blade"}, {"field", "bootOnly"}, {"op", 7}},
                {{"registry", "items"}, {"select", "fe:blade"}, {"field", "maxStack"}, {"op", {{"mul", 500}}}},  // out of range at compose time on adopted!
                {{"registry", "items"}, {"select", "game:missing1"}, {"field", "maxStack"}, {"op", 5}},
            }, "content/m0.json"),
            mk_batch(*schema, "m0", "final", {
                {{"registry", "items"}, {"select", "game:missing_f0"}, {"field", "maxStack"}, {"op", 5}},
                {{"registry", "items"}, {"select", "fe:blade"}, {"name", "Nope"}},  // refused in Final held (adopted texts)
            }, "content/m0f.json"),
        };
        ModInput m1; m1.id = "m1"; m1.generation = 1;
        m1.batches = {
            mk_batch(*schema, "m1", "alter", {
                {{"registry", "creatures"}, {"select", "fe:wolf"}, {"field", "level"}, {"op", {{"mul", 3}}}},
                {{"registry", "creatures"}, {"select", "fe:wolf"}, {"field", "size"}, {"op", 9}},
                {{"registry", "creatures"}, {"select", "game:missing_g1"}, {"field", "level"}, {"op", 2}},
            }, "content/m1.json"),
        };
        in.mods = {m0, m1};
        in.pre_refused = {Refusal{"pre", "pre.json", Stage::Alter, 0, "pre-stage error", "", "items", "game:wood", "maxStack", false}};
        init_stage_result(in, true);
        std::vector<FrontEndEntry> defs = {
            {false, KILN_CONTENT_ITEMS, mk_guid(0xa1, 1), "fe.Blade", mk_guid(0x01, 2), "fe", "NewContent.Register"},
            {true, KILN_GD_TEMPLATES, mk_guid(0xa2, 1), "fe.Wolf", mk_guid(0x07, 1), "fe", "kiln.gamedata define"},
        };
        verify_adopt("T1 exact+refusals+gen0/1+restart", in, defs, 1);
    }

    // T2: Tags (has/hasNot), namespaced globs, catch-all globs, where conditions
    {
        RegistryLive in = make_base_live(schema);
        ModInput m; m.id = "pack";
        m.batches = {mk_batch(*schema, "pack", "alter", {
            {{"registry", "storage"}, {"select", {{"id", "fe:*box*"}, {"has", json::array({"container"})}}}, {"field", "craftingStock"}, {"op", true}},
            {{"registry", "storage"}, {"select", "*"}, {"field", "areaDeposit"}, {"op", true}},
            {{"registry", "creatures"}, {"select", {{"id", "fe:*"}, {"has", json::array({"wildlife"})}, {"hasNot", json::array({"boss"})}}}, {"field", "scale"}, {"op", {{"mul", 2.0}}}},
            {{"registry", "creatures"}, {"select", {{"id", "fe:*"}, {"where", {{"level", ">=5"}}}}}, {"field", "level"}, {"op", {{"add", 10}}}},
            {{"registry", "creatures"}, {"select", {{"id", "fe:boar"}, {"where", {{"level", ">=99"}}}}}, {"field", "level"}, {"op", 50}},  // exact id, where false!
        })};
        in.mods = {m};
        init_stage_result(in, true);
        std::vector<FrontEndEntry> defs = {
            {true, KILN_GD_TEMPLATES, mk_guid(0xb1, 1), "fe.icebox", mk_guid(0x13, 1), "fe", "a block"},
            {true, KILN_GD_TEMPLATES, mk_guid(0xb1, 2), "fe.crate", mk_guid(0x13, 1), "fe", "a block"},
            {true, KILN_GD_TEMPLATES, mk_guid(0xb2, 1), "fe.wolf", mk_guid(0x07, 1), "fe", "kiln.gamedata define"},
            {true, KILN_GD_TEMPLATES, mk_guid(0xb2, 2), "fe.boar", mk_guid(0x07, 2), "fe", "kiln.gamedata define"},
        };
        verify_adopt("T2 tags+globs+where", in, defs, 1);
    }

    // T3: Stage::Final scratch overlay (first Final edit changes level, second Final edit in same mod reads it via where; another mod's Final doesn't see it)
    {
        RegistryLive in = make_base_live(schema);
        ModInput a; a.id = "fa";
        a.batches = {mk_batch(*schema, "fa", "final", {
            {{"registry", "creatures"}, {"select", "fe:wolf"}, {"field", "level"}, {"op", 50}},
            {{"registry", "creatures"}, {"select", {{"id", "fe:*"}, {"where", {{"level", ">=40"}}}}}, {"field", "scale"}, {"op", 4.0}},
        }, "content/fa.json")};
        ModInput b; b.id = "fb";
        b.batches = {mk_batch(*schema, "fb", "final", {
            {{"registry", "creatures"}, {"select", {{"id", "fe:*"}, {"where", {{"level", ">=40"}}}}}, {"field", "scale"}, {"op", 9.0}},
        }, "content/fb.json")};
        in.mods = {a, b};
        init_stage_result(in, true);
        std::vector<FrontEndEntry> defs = {
            {true, KILN_GD_TEMPLATES, mk_guid(0xc1, 1), "fe.wolf", mk_guid(0x07, 1), "fe", "kiln.gamedata define"},
        };
        verify_adopt("T3 Final scratch overlay", in, defs, 1);
    }

    // T4 & T5: like chains (adopted on adopted, by GUID and by hex num), code vs pack ID collision, batch inserted FIRST in existing mod with Stage::Add
    {
        RegistryLive in = make_base_live(schema);
        ModInput fe; fe.id = "fe";
        fe.batches = {mk_batch(*schema, "fe", "add", {
            {{"registry", "items"}, {"entry", "add"}, {"id", "fe:reg_item"}, {"like", "game:wood"}},
        }, "content/fe_add.json")};
        ModInput ed; ed.id = "ed";
        ed.batches = {mk_batch(*schema, "ed", "alter", {
            {{"registry", "items"}, {"select", "fe:blade"}, {"field", "maxStack"}, {"op", 33}},
            {{"registry", "items"}, {"select", "fe:child"}, {"field", "maxStack"}, {"op", 44}},
            {{"registry", "items"}, {"select", "fe:bynum"}, {"field", "maxStack"}, {"op", 55}},
        }, "content/ed.json")};
        in.mods = {fe, ed};
        init_stage_result(in, true);
        const std::string parent = mk_guid(0xd1, 3);
        uint8_t pg[16]{};
        guid_parse(parent, pg);
        std::vector<FrontEndEntry> defs = {
            {false, KILN_CONTENT_ITEMS, mk_guid(0xd1, 1), "Blade", "wood", "fe", "a data pack's definition"},
            {false, KILN_CONTENT_ITEMS, mk_guid(0xd1, 2), "fe.Child", parent, "fe", "NewContent.Register"},
            {false, KILN_CONTENT_ITEMS, parent, "fe.Blade", "wood", "fe", "NewContent.Register"},
            {false, KILN_CONTENT_ITEMS, mk_guid(0xd1, 4), "fe.ByNum", mk_hex(fnv1a(pg, 16)), "fe", "a data pack's definition"},
        };
        verify_adopt("T4+T5 like chains + id collision + batch order", in, defs, 1);
    }

    // T6: OldWrites on the `like` game entry (adopted entry inherits post-OldWrite value, NOT post-Alter!)
    {
        RegistryLive in = make_base_live(schema);
        OldWrite ow;
        ow.kind = WriterKind::OldPatch;
        ow.mod = "legacy";
        ow.who = "legacy/patch";
        ow.field = {"items", "game:wood", "maxStack"};
        ow.op.set = true;
        ow.op.value = Value::integer(77);
        in.old.push_back(ow);
        ModInput m; m.id = "m";
        m.batches = {mk_batch(*schema, "m", "alter", {
            {{"registry", "items"}, {"select", "game:wood"}, {"field", "maxStack"}, {"op", 500}},
            {{"registry", "items"}, {"select", "fe:plank_item"}, {"field", "maxStack"}, {"op", {{"mul", 2}}}},  // 77*2=154, NOT 10*2 or 500*2!
        })};
        in.mods = {m};
        init_stage_result(in, true);
        std::vector<FrontEndEntry> defs = {
            {false, KILN_CONTENT_ITEMS, mk_guid(0xd6, 1), "fe.plank_item", mk_guid(0x01, 1), "fe", "NewContent.Register"},
        };
        verify_adopt("T6 OldWrites on like entry", in, defs, 1);
        check(in.result.fields.at({"items", "fe:plank_item", "maxStack"}).result.i == 154,
              "T6 inherited OldWrite 77 * 2 == 154");
    }

    // T7: boot_fields + pre_refused (un-prepended AND pre-prepended) + 2 sequential adoptions with reverse-sorted restart-field refusals
    {
        RegistryLive in = make_base_live(schema);
        ModInput m; m.id = "m";
        m.batches = {mk_batch(*schema, "m", "alter", {
            {{"registry", "creatures"}, {"select", "zz:wolf"}, {"field", "size"}, {"op", 8}},
            {{"registry", "creatures"}, {"select", "aa:wolf"}, {"field", "size"}, {"op", 9}},
        })};
        in.mods = {m};
        FieldOutcome bf;
        bf.base = Value::integer(2);
        bf.result = Value::integer(12);
        bf.winner = "bootmod";
        in.boot_fields[{"items", "game:wood", "bootOnly"}] = bf;
        in.pre_refused = {Refusal{"pre", "s", Stage::Alter, 0, "outside refusal", "", "items", "game:wood", "bootOnly", false}};
        init_stage_result(in, false);  // pre_refused NOT prepended yet!
        verify_adopt("T7 step 1 (zz:wolf + unprepended pre_refused + boot_fields)", in,
                     {{true, KILN_GD_TEMPLATES, mk_guid(0xd7, 1), "zz.wolf", mk_guid(0x07, 1), "zz", "kiln.gamedata define"}}, 1);
        // Step 2 adopts aa:wolf which sorts BEFORE zz:wolf in FieldRef order!
        verify_adopt("T7 step 2 (aa:wolf sorts before zz:wolf restart refusal)", in,
                     {{true, KILN_GD_TEMPLATES, mk_guid(0xd7, 1), "zz.wolf", mk_guid(0x07, 1), "zz", "kiln.gamedata define"},
                      {true, KILN_GD_TEMPLATES, mk_guid(0xd7, 2), "aa.wolf", mk_guid(0x07, 1), "aa", "kiln.gamedata define"}}, 1);
    }

    // T8: partial_base
    {
        RegistryLive in = make_base_live(schema, /*partial=*/true);
        ModInput m; m.id = "m";
        m.batches = {mk_batch(*schema, "m", "alter", {
            {{"registry", "storage"}, {"select", "fe:*"}, {"field", "craftingStock"}, {"op", true}},
        })};
        in.mods = {m};
        init_stage_result(in, true);
        std::vector<FrontEndEntry> defs = {
            {true, KILN_GD_TEMPLATES, mk_guid(0xd8, 1), "fe.box", mk_guid(0x13, 1), "fe", "a block"},
            {true, KILN_GD_PERKS, mk_guid(0xd8, 2), "fe.perk", mk_guid(0x08, 1), "fe", "kiln.gamedata define"},
            {true, KILN_GD_SEQUENCES, mk_guid(0xd8, 3), "fe.abil", "unknown_base", "fe", "kiln.gamedata define"},
        };
        verify_adopt("T8 partial_base", in, defs, 1);
        check(in.adopt_unresolved == 1, "T8 adopt_unresolved counted");
    }

    // T9: raw member edits, raw map keys (adds_keys), same_as (chargeTime -> drawTime)
    {
        RegistryLive in = make_base_live(schema);
        ModInput m; m.id = "m";
        m.batches = {mk_batch(*schema, "m", "alter", {
            {{"registry", "items"}, {"select", "fe:sword"}, {"raw", {{"customFloat", {{"mul", 2.0}}}, {"maxStackSize", 5}}}},
            {{"registry", "items"}, {"select", "fe:sword"}, {"field", "chargeTime"}, {"op", 0.4}},
            {{"registry", "items"}, {"select", "fe:sword"}, {"field", "configs.0x765574f2"}, {"op", 9.5}},
            {{"registry", "items"}, {"select", "fe:sword"}, {"field", "configs.0x11223344"}, {"op", 4.0}},
        })};
        in.mods = {m};
        init_stage_result(in, true);
        std::vector<FrontEndEntry> defs = {
            {false, KILN_CONTENT_ITEMS, mk_guid(0xd9, 1), "fe.sword", mk_guid(0x01, 2), "fe", "NewContent.Register"},
        };
        verify_adopt("T9 raw + map_key + same_as", in, defs, 1);
    }

    // A repeated game id uses the same last row as State::add_entry, including for inherited fields.
    {
        RegistryLive in = make_base_live(schema);
        auto& rows = in.base.registries["items"];
        auto last = rows.front();
        last.fields["maxStack"] = Value::integer(88);
        rows.push_back(last);
        init_stage_result(in);
        verify_adopt("repeated like id", in,
                     {{false, KILN_CONTENT_ITEMS, mk_guid(0xf1, 1), "fe.copy", "wood", "fe", "NewContent.Register"}}, 1);
    }

    // A game item's missing config can acquire a numeric baseline after the programs become readable.
    {
        RegistryLive in = make_base_live(schema);
        ModInput m; m.id = "gear";
        m.batches = {mk_batch(*schema, m.id, "alter", {
            {{"registry", "items"}, {"select", "game:wood"}, {"field", "configs.0x11223344"}, {"op", {{"add", 4.0}}}},
        })};
        in.mods = {m};
        const auto saved = g_map_key_facts;
        g_map_key_facts = [](const std::string&, const std::string&, const std::string&, MapKeyFacts* f) { f->game = 2; return true; };
        init_stage_result(in);
        check(!in.result.refused.empty(), "unknown config refused before program discovery");
        g_map_key_facts = [](const std::string&, const std::string&, const std::string&, MapKeyFacts* f) { f->game = 0; return true; };
        verify_adopt("program discovery", in,
                     {{true, KILN_GD_TEMPLATES, mk_guid(0xf2, 1), "fe.box", mk_guid(0x13, 1), "fe", "a block"}}, -1);
        check(in.result.fields.contains({"items", "game:wood", "configs.0x11223344"}), "relative edit now has a base");
        g_map_key_facts = saved;
    }

    // An item's appearance can re-enable its existing implicit loot row.
    {
        RegistryLive in = make_base_live(schema);
        auto with_loot = std::make_shared<registry::Schema>(*schema);
        with_loot->registries["loot"].name = "loot";
        in.schema = with_loot;
        BaseModel::Entry loot;
        loot.id = "fe:copy";
        in.base.registries["loot"].push_back(loot);
        init_stage_result(in);
        check(!in.result.removed.empty(), "loot row disabled for absent item");
        verify_adopt("implicit item dependency", in,
                     {{false, KILN_CONTENT_ITEMS, mk_guid(0xf3, 1), "fe.copy", "wood", "fe", "NewContent.Register"}}, -1);
    }

    // The boot writer drops a failed edit and records it outside compose. With no prior refusal the
    // failure looks just like a prepended refusal, but the prior fields have changed.
    {
        RegistryLive in = make_base_live(schema);
        ModInput m; m.id = "failed";
        m.batches = {mk_batch(*schema, m.id, "alter", {
            {{"registry", "items"}, {"select", "game:wood"}, {"field", "bootOnly"}, {"op", 12}},
        })};
        in.mods = {m};
        init_stage_result(in);
        check(in.result.fields.erase({"items", "game:wood", "bootOnly"}) == 1, "boot edit present before failed write");
        in.pre_refused.push_back({m.id, m.batches.front().source, Stage::Alter, 0, "boot write failed", "", "items", "game:wood", "bootOnly"});
        in.result.refused = in.pre_refused;
        verify_adopt("prior boot failure", in,
                     {{false, KILN_CONTENT_ITEMS, mk_guid(0xf5, 1), "fe.copy", "wood", "fe", "NewContent.Register"}}, -1);
    }

    // T10: Verified fallback cases (must take fallback AND still equal full compose!)
    {
        // T10a: existing edit references adopted entry (check_references un-refuses it!)
        RegistryLive in = make_base_live(schema);
        ModInput m; m.id = "m";
        m.batches = {mk_batch(*schema, "m", "alter", {
            {{"registry", "items"}, {"select", "game:wood"}, {"field", "perks"}, {"list", {{"append", json::array({"fe:custom_perk"})}}}},
        })};
        in.mods = {m};
        init_stage_result(in, true);
        verify_adopt("T10a fallback: edit references adopted entry", in,
                     {{true, KILN_GD_PERKS, mk_guid(0xe1, 1), "fe.custom_perk", mk_guid(0x08, 1), "fe", "kiln.gamedata define"}}, -1);
    }
    {
        // T10b: existing Stage::Add likes adopted entry
        RegistryLive in = make_base_live(schema);
        ModInput m; m.id = "m";
        m.batches = {mk_batch(*schema, "m", "add", {
            {{"registry", "items"}, {"entry", "add"}, {"id", "m:child"}, {"like", "fe:blade"}},
        })};
        in.mods = {m};
        init_stage_result(in, true);
        verify_adopt("T10b fallback: existing add likes adopted", in,
                     {{false, KILN_CONTENT_ITEMS, mk_guid(0xe2, 1), "fe.blade", mk_guid(0x01, 1), "fe", "NewContent.Register"}}, -1);
    }
    {
        // T10c: glob matches BOTH pre-existing registry-added entry AND newly adopted entry
        RegistryLive in = make_base_live(schema);
        ModInput a; a.id = "fe";
        a.batches = {mk_batch(*schema, "fe", "add", {
            {{"registry", "items"}, {"entry", "add"}, {"id", "fe:reg_one"}, {"like", "game:wood"}},
        })};
        ModInput b; b.id = "b";
        b.batches = {mk_batch(*schema, "b", "alter", {
            {{"registry", "items"}, {"select", "fe:*"}, {"field", "maxStack"}, {"op", 25}},
        })};
        in.mods = {a, b};
        init_stage_result(in, true);
        verify_adopt("T10c fallback: glob matches existing+adopted", in,
                     {{false, KILN_CONTENT_ITEMS, mk_guid(0xe3, 1), "fe.adopted_one", mk_guid(0x01, 1), "fe", "NewContent.Register"}}, -1);
    }
    {
        // T10d: adopted entry's `like` was removed
        RegistryLive in = make_base_live(schema);
        ModInput m; m.id = "m";
        m.batches = {mk_batch(*schema, "m", "alter", {
            {{"registry", "items"}, {"entry", "remove"}, {"select", "game:sword"}},
        })};
        in.mods = {m};
        init_stage_result(in, true);
        verify_adopt("T10d fallback: like entry removed", in,
                     {{false, KILN_CONTENT_ITEMS, mk_guid(0xe4, 1), "fe.sword", mk_guid(0x01, 2), "fe", "NewContent.Register"}}, -1);
    }
    {
        // T10e: adopted id is in base.retired
        RegistryLive in = make_base_live(schema);
        in.base.retired.insert("items|fe:old_item");
        init_stage_result(in, true);
        verify_adopt("T10e fallback: retired id collision", in,
                     {{false, KILN_CONTENT_ITEMS, mk_guid(0xe5, 1), "fe.old_item", mk_guid(0x01, 1), "fe", "NewContent.Register"}}, -1);
    }
    {
        // T10f: mod with code callback
        RegistryLive in = make_base_live(schema);
        ModInput m; m.id = "cb";
        m.code = [](Stage, const View&, Batch*) {};
        in.mods = {m};
        init_stage_result(in, true);
        verify_adopt("T10f fallback: code callback", in,
                     {{false, KILN_CONTENT_ITEMS, mk_guid(0xe6, 1), "fe.blade", mk_guid(0x01, 1), "fe", "NewContent.Register"}}, -1);
    }
    {
        // T10g: EntryOp::Remove targeting adopted entry
        RegistryLive in = make_base_live(schema);
        ModInput m; m.id = "m";
        m.batches = {mk_batch(*schema, "m", "alter", {
            {{"registry", "items"}, {"entry", "remove"}, {"select", "fe:blade"}},
        })};
        in.mods = {m};
        init_stage_result(in, true);
        verify_adopt("T10g fallback: remove targets adopted", in,
                     {{false, KILN_CONTENT_ITEMS, mk_guid(0xe7, 1), "fe.blade", mk_guid(0x01, 1), "fe", "NewContent.Register"}}, -1);
    }
    {
        // T10h: conflict lines on BOTH game entry and adopted entry
        RegistryLive in = make_base_live(schema);
        ModInput m1; m1.id = "m1";
        m1.batches = {mk_batch(*schema, "m1", "alter", {
            {{"registry", "items"}, {"select", "game:wood"}, {"field", "maxStack"}, {"op", 20}},
            {{"registry", "items"}, {"select", "fe:blade"}, {"field", "maxStack"}, {"op", 20}},
        })};
        ModInput m2; m2.id = "m2";
        m2.batches = {mk_batch(*schema, "m2", "alter", {
            {{"registry", "items"}, {"select", "game:wood"}, {"field", "maxStack"}, {"op", 30}},
            {{"registry", "items"}, {"select", "fe:blade"}, {"field", "maxStack"}, {"op", 30}},
        })};
        in.mods = {m1, m2};
        init_stage_result(in, true);
        verify_adopt("T10h fallback: conflict lines interleave", in,
                     {{false, KILN_CONTENT_ITEMS, mk_guid(0xe8, 1), "fe.blade", mk_guid(0x01, 1), "fe", "NewContent.Register"}}, -1);
    }
}

// ---- Comparator self-check (must go RED on 3 deliberate corruptions) ----
void test_comparator_catches_breaks(const std::shared_ptr<const registry::Schema>& schema) {
    {
        Result changed;
        changed.stand_ins_out["test"] = "disabled";
        check(!diff_results(changed, {}).empty(), "compare removed stand-ins");
        changed = {};
        changed.stand_ins_partial["test"] = "partial";
        check(!diff_results(changed, {}).empty(), "compare partial stand-ins");
        changed = {};
        changed.fog_samples["fog"] = {1.0f, "author"};
        check(!diff_results(changed, {}).empty(), "compare reported fog");
        auto spec = std::make_shared<FieldSpec>();
        auto other = std::make_shared<FieldSpec>();
        spec->element_fields.push_back(*other);
        check(!exact_spec(spec, other), "compare nested field specs");
    }
    RegistryLive in = make_base_live(schema);
    ModInput m; m.id = "m";
    m.batches = {mk_batch(*schema, "m", "alter", {
        {{"registry", "items"}, {"select", "game:missing_a"}, {"field", "maxStack"}, {"op", 5}},
        {{"registry", "items"}, {"select", "game:missing_b"}, {"field", "maxStack"}, {"op", 6}},
        {{"registry", "creatures"}, {"select", "fe:wolf"}, {"field", "level"}, {"op", 20}},
        {{"registry", "creatures"}, {"select", "fe:wolf"}, {"field", "size"}, {"op", 5}},
    })};
    in.mods = {m};
    init_stage_result(in, true);
    verify_adopt("self-check baseline", in,
                 {{true, KILN_GD_TEMPLATES, mk_guid(0xf0, 1), "fe.wolf", mk_guid(0x07, 1), "fe", "kiln.gamedata define"}}, 1);
    const Result want = full_compose_oracle(in);
    check(diff_results(in.result, want).empty(), "self-check baseline equal");

    // Break A: swap two refusals' order
    {
        Result bad = in.result;
        std::swap(bad.refused[0], bad.refused[1]);
        check(!diff_results(bad, want).empty(), "comparator catches swapped refusal order");
    }
    // Break B: mutate constructor_values
    {
        Result bad = in.result;
        bad.definitions.at({"creatures", "fe:wolf"}).constructor_values["level"] = Value::integer(999);
        check(!diff_results(bad, want).empty(), "comparator catches constructor_values mismatch");
    }
    // Break C: mutate ChainRow.generation
    {
        Result bad = in.result;
        bad.fields.at({"creatures", "fe:wolf", "level"}).chain[0].generation = 1;
        check(!diff_results(bad, want).empty(), "comparator catches ChainRow.generation mismatch");
    }
}

// ---- 2,000 seeded generated differential cases (from 1,501 on with 1.0's own rules: "*" texts, list elements, open enums) ----
void test_generated_cases(const std::shared_ptr<const registry::Schema>& schema) {
    size_t inc_cnt = 0, fb_cnt = 0, texts_seen = 0, element_game = 0, element_adopted = 0, enum_game = 0, enum_adopted = 0;
    const char* fe_mods[] = {"alpha", "beta", "gamma"};
    const char* ed_mods[] = {"mod1", "mod2", "mod3", "mod4"};

    for (uint32_t seed = 1; seed <= 2000; ++seed) {
        std::mt19937 rng(seed * 2654435761u + 17u);
        auto pick = [&](int n) -> int { return static_cast<int>(rng() % static_cast<unsigned>(n)); };

        const bool partial = (seed % 7 == 0);
        RegistryLive in = make_base_live(schema, partial);

        // Optional OldWrite on game:wood or game:sword
        if (pick(3) == 0) {
            OldWrite ow;
            ow.kind = pick(2) ? WriterKind::OldPatch : WriterKind::OldPack;
            ow.mod = "oldm";
            ow.who = "oldm/w";
            ow.field = {"items", pick(2) ? "game:wood" : "game:sword", "maxStack"};
            if (pick(2)) ow.op.set = true, ow.op.value = Value::integer(15 + pick(20));
            else ow.op.mul = 2.0;
            in.old.push_back(ow);
        }

        // Optional pre_refused and boot_fields
        if (pick(3) == 0) {
            in.pre_refused.push_back(Refusal{"premod", "pre.json", Stage::Alter, 0, "pre refusal " + std::to_string(seed), "", "items", "game:wood", "maxStack", false});
        }
        if (pick(3) == 0) {
            FieldOutcome bf;
            bf.base = Value::integer(2);
            bf.result = Value::integer(8 + pick(5));
            bf.winner = "bootm";
            in.boot_fields[{"items", "game:wood", "bootOnly"}] = bf;
        }

        // Generate 3..12 front-end definitions (including like chains, collisions, code vs pack, unknown bases)
        const int ndefs = 3 + pick(10);
        std::vector<FrontEndEntry> defs;
        std::vector<std::pair<std::string, std::string>> planned_ids;  // (reg, mod:name)
        std::string first_item_guid;
        for (int i = 0; i < ndefs; ++i) {
            const std::string fmod = fe_mods[pick(3)];
            const char* what = pick(3) == 0 ? "a data pack's definition" : (pick(2) ? "NewContent.Register" : "kiln.gamedata define");
            const std::string guid = mk_guid(0x8000u + seed, static_cast<uint32_t>(i + 1));
            const int kind = pick(6);
            if (kind == 0 || kind == 1) {
                const bool collide = i > 0 && pick(4) == 0;
                const std::string nm = collide ? "item_0" : ("item_" + std::to_string(i));
                std::string base = pick(2) ? mk_guid(0x01, 1) : mk_guid(0x01, 2);
                if (!first_item_guid.empty() && pick(4) == 0) base = first_item_guid;  // adopted-on-adopted like chain!
                if (first_item_guid.empty()) first_item_guid = guid;
                defs.push_back({false, KILN_CONTENT_ITEMS, guid, fmod + "." + nm, base, fmod, what});
                planned_ids.emplace_back("items", fmod + ":" + nm);
            } else if (kind == 2) {
                const std::string nm = "wolf_" + std::to_string(i);
                defs.push_back({true, KILN_GD_TEMPLATES, guid, fmod + "." + nm, pick(2) ? mk_guid(0x07, 1) : mk_guid(0x07, 2), fmod, what});
                planned_ids.emplace_back("creatures", fmod + ":" + nm);
            } else if (kind == 3) {
                const std::string nm = "box_" + std::to_string(i);
                defs.push_back({true, KILN_GD_TEMPLATES, guid, fmod + "." + nm, mk_guid(0x13, 1), fmod, "a block"});
                planned_ids.emplace_back("storage", fmod + ":" + nm);
            } else if (kind == 4) {
                const std::string nm = "buff_" + std::to_string(i);
                defs.push_back({true, KILN_GD_BUFFS, guid, fmod + "." + nm, mk_hex(in.nums.at("buffs|game:chill")), fmod, what});
                planned_ids.emplace_back("buffs", fmod + ":" + nm);
            } else {
                const std::string nm = "perk_" + std::to_string(i);
                defs.push_back({true, KILN_GD_PERKS, guid, fmod + "." + nm, mk_guid(0x08, 1), fmod, what});
                planned_ids.emplace_back("perks", fmod + ":" + nm);
            }
        }

        // Generate 2..4 mods with Add, Alter, Final edits across gen 0 & gen 1
        const int nmods = 2 + pick(3);
        for (int mi = 0; mi < nmods; ++mi) {
            ModInput m;
            m.id = seed > 200 && seed % 4 == 0 && mi == 0 ? fe_mods[pick(3)] : ed_mods[mi];
            m.generation = (seed % 3 == 0 && mi == nmods - 1) ? 1 : 0;

            if (mi == 0 && pick(4) == 0) {
                m.batches.push_back(mk_batch(*schema, m.id, "add", {
                    {{"registry", "items"}, {"entry", "add"}, {"id", m.id + ":own_item"}, {"like", "game:wood"}},
                }, "content/add.json"));
            }

            json alter_edits = json::array();
            json final_edits = json::array();
            const int nedits = 2 + pick(5);
            for (int ei = 0; ei < nedits; ++ei) {
                json& dst = (pick(4) == 0) ? final_edits : alter_edits;
                const int shape = pick(seed <= 200 ? 8 : seed <= 1500 ? 12 : 16);
                if (shape == 0 && !planned_ids.empty()) {
                    // exact-id edit targeting a planned adopted entry (sometimes valid, sometimes restart, sometimes out-of-range)
                    const auto& [reg, id] = planned_ids[static_cast<size_t>(pick(static_cast<int>(planned_ids.size())))];
                    if (reg == "items") {
                        const int sub = pick(4);
                        if (sub == 0) dst.push_back({{"registry", "items"}, {"select", id}, {"field", "maxStack"}, {"op", 10 + pick(50)}});
                        else if (sub == 1) dst.push_back({{"registry", "items"}, {"select", id}, {"field", "maxStack"}, {"op", {{"mul", 2000}}}});  // compose-time out of range!
                        else if (sub == 2) dst.push_back({{"registry", "items"}, {"select", id}, {"field", "bootOnly"}, {"op", 5}});      // restart!
                        else dst.push_back({{"registry", "items"}, {"select", id}, {"field", "chargeTime"}, {"op", 0.5}});                // same_as!
                    } else if (reg == "creatures") {
                        dst.push_back({{"registry", "creatures"}, {"select", id}, {"field", pick(2) ? "level" : "size"}, {"op", 7 + pick(10)}});
                    } else if (reg == "storage") {
                        dst.push_back({{"registry", "storage"}, {"select", id}, {"field", pick(2) ? "craftingStock" : "bootFlag"}, {"op", true}});
                    } else if (reg == "buffs") {
                        dst.push_back({{"registry", "buffs"}, {"select", id}, {"field", pick(2) ? "magnitude" : "bootMag"}, {"op", {{"mul", 2.0}}}});
                    } else if (reg == "perks") {
                        dst.push_back({{"registry", "perks"}, {"select", id}, {"field", "value"}, {"op", 0.5}});
                    }
                } else if (shape == 1) {
                    // namespaced glob + optional tag/where
                    const std::string fmod = fe_mods[pick(3)];
                    if (pick(2)) {
                        dst.push_back({{"registry", "storage"}, {"select", {{"id", fmod + ":*box*"}, {"has", json::array({"container"})}}},
                                       {"field", "craftingStock"}, {"op", true}});
                    } else {
                        dst.push_back({{"registry", "creatures"}, {"select", {{"id", fmod + ":*"}, {"has", json::array({"wildlife"})}}},
                                       {"field", "scale"}, {"op", {{"mul", 1.5}}}});
                    }
                } else if (shape == 2) {
                    // catch-all glob (must NOT hit adopted entries)
                    dst.push_back({{"registry", "items"}, {"select", "*"}, {"field", "maxStack"}, {"op", {{"mul", 2}}}});
                } else if (shape == 3) {
                    // refused edit targeting nonexistent entry
                    dst.push_back({{"registry", "items"}, {"select", "ghost:nope_" + std::to_string(ei)}, {"field", "maxStack"}, {"op", 5}});
                } else if (shape == 4) {
                    // game entry edit
                    dst.push_back({{"registry", "items"}, {"select", "game:wood"}, {"field", "damage"}, {"op", {{"add", 1.0 + ei}}}});
                } else if (shape == 5 && !planned_ids.empty()) {
                    // exclusive or yield on adopted item
                    const auto& [reg, id] = planned_ids[static_cast<size_t>(pick(static_cast<int>(planned_ids.size())))];
                    if (reg == "items") {
                        dst.push_back({{"registry", "items"}, {"select", id}, {"field", "damage"}, {"op", 25.0 + mi},
                                       {"exclusive", pick(2) == 0}, {"yield", pick(2) == 0}});
                    }
                } else if (shape == 6 && !planned_ids.empty()) {
                    // texts edit on adopted entry (refused!)
                    const auto& [reg, id] = planned_ids[static_cast<size_t>(pick(static_cast<int>(planned_ids.size())))];
                    if (reg == "items" || reg == "buffs" || reg == "perks")
                        dst.push_back({{"registry", reg}, {"select", id}, {"name", "Custom"}});
                } else if (shape == 8) {
                    const std::string pat = pick(2) ? "ALPHA:WOLF_?" : "beta:*";
                    dst.push_back({{"registry", "creatures"}, {"select", {{"id", pat}, {"hasNot", json::array({"boss"})},
                                   {"where", {{"level", pick(2) ? ">=5" : "<3"}}}}}, {"field", "level"}, {"op", {{"add", 4}}}});
                } else if (shape == 9) {
                    const std::string pat = std::string(fe_mods[pick(3)]) + ":item_*";
                    dst.push_back({{"registry", "items"}, {"select", pat}, {"field", "maxStack"},
                                   {"op", {{"mul", pick(2) ? 2 : 3000}}}, {"exclusive", pick(2) == 0}});
                } else if (shape == 10) {
                    dst.push_back({{"registry", "items"}, {"select", pick(2) ? "*:*" : "gamma:i*"},
                                   {"field", "bootOnly"}, {"op", 6 + ei}});
                } else if (shape == 11) {
                    const std::string pat = std::string(fe_mods[pick(3)]) + ":*";
                    dst.push_back({{"registry", "items"}, {"select", pat}, {"raw", {{"customFloat", {{"mul", 2.0}}}}}});
                } else if (shape == 12) {
                    // texts of a game entry and of an entry a mod adds itself, by language and for every language ("*"): a later "*"
                    // takes the place of all the slot's languages
                    static const char* const reg_of[] = {"items", "perks", "buffs", "items"};
                    const int t = pick(4);
                    const std::string id = t == 0 ? "game:wood" : t == 1 ? "game:perk_a" : t == 2 ? "game:chill" : std::string(ed_mods[0]) + ":own_item";
                    json texts = json::object();
                    if (pick(2)) texts["*"] = m.id + " all";
                    if (pick(2)) texts["de"] = m.id + " de";
                    if (texts.empty() || pick(2)) texts["fr"] = m.id + " fr";
                    json edit = {{"registry", reg_of[t]}, {"select", id}, {pick(2) ? "name" : "description", texts}};
                    if (t < 3 && pick(8)) edit["gameTexts"] = true;  // a game entry's texts ask for it; without it the edit is refused
                    dst.push_back(edit);
                } else if (shape == 13) {
                    // one element of a list, on game entries and on adopted ones; a condition on one is refused
                    const int e = pick(5);
                    if (e < 2)
                        dst.push_back({{"registry", "recipes"}, {"select", "game:*"}, {"field", pick(2) ? "inputs[0].count" : "inputs[*].count"},
                                       {"op", {{"add", 1 + ei}}}});
                    else if (e < 4)
                        dst.push_back({{"registry", "items"}, {"select", std::string(fe_mods[pick(3)]) + ":*"}, {"field", "perks[0]"},
                                       {"op", pick(2) ? "game:perk_a" : "game:perk_b"}});
                    else
                        dst.push_back({{"registry", "items"}, {"select", {{"id", "*:*"}, {"where", {{"perks[0]", "game:perk_a"}}}}},
                                       {"field", "damage"}, {"op", {{"add", 2.0}}}});
                } else if (shape == 14) {
                    const std::string pat = pick(2) ? std::string("game:sword") : std::string(fe_mods[pick(3)]) + ":*";
                    dst.push_back({{"registry", "items"}, {"select", pat}, {"raw", {{"mode", pick(2) ? "Hard" : "Nightmare"}}}});
                } else if (shape == 15) {
                    // the list whose element another mod changes grows first
                    dst.push_back({{"registry", "items"}, {"select", pick(2) ? "game:wood" : "game:sword"}, {"field", "perks"},
                                   {"list", {{"append", json::array({pick(2) ? "game:perk_a" : "game:perk_b"})}}}});
                } else if (shape == 7) {
                    // raw map key on adopted buff or item
                    const std::string fmod = fe_mods[pick(3)];
                    dst.push_back({{"registry", "buffs"}, {"select", fmod + ":*"}, {"field", "configs.0x765574f2"}, {"op", 1.25}});
                }
            }
            if (!alter_edits.empty()) m.batches.push_back(mk_batch(*schema, m.id, "alter", alter_edits, "content/" + m.id + "_a.json"));
            if (!final_edits.empty()) m.batches.push_back(mk_batch(*schema, m.id, "final", final_edits, "content/" + m.id + "_f.json"));
            if (!m.batches.empty()) in.mods.push_back(std::move(m));
        }

        const bool prepend_pre = (seed % 2 == 0);
        init_stage_result(in, prepend_pre);

        // Sometimes split into 2 sequential adoption calls (like code then pack, or late blocks)
        if (seed % 5 == 0 && defs.size() >= 4) {
            std::vector<FrontEndEntry> part1(defs.begin(), defs.begin() + static_cast<std::ptrdiff_t>(defs.size() / 2));
            verify_adopt("gen seed=" + std::to_string(seed) + " part1", in, part1, 0, &inc_cnt, &fb_cnt);
            verify_adopt("gen seed=" + std::to_string(seed) + " part2", in, defs, 0, &inc_cnt, &fb_cnt);
        } else {
            verify_adopt("gen seed=" + std::to_string(seed), in, defs, 0, &inc_cnt, &fb_cnt);
        }
        if (seed > 1500) {  // that the rules of these seeds did something, on game entries and on adopted ones
            texts_seen += !in.result.game_texts.empty();
            for (const auto& [ref, f] : in.result.fields) {
                const bool game = ref.id.rfind("game:", 0) == 0;
                if (ref.registry == "recipes" && ref.field == "inputs" && !f.chain.empty()) ++element_game;
                if (ref.registry == "items" && ref.field == "perks" && !game && !f.chain.empty()) ++element_adopted;
                if (!f.raw.empty() && f.result.kind == Value::Text && (f.result.t == "Hard" || f.result.t == "Nightmare")) ++(game ? enum_game : enum_adopted);
            }
        }
    }
    std::printf("rules of 1.0: %zu seeds with game texts, list elements %zu/%zu, open enums %zu/%zu (game/adopted)\n", texts_seen, element_game,
                element_adopted, enum_game, enum_adopted);
    check(texts_seen > 50 && element_game > 20 && element_adopted > 20 && enum_game > 20, "the seeds from 1501 on use 1.0's own rules");
    std::printf("generated 2000 seeds: %zu incremental, %zu fallback\n", inc_cnt, fb_cnt);
    check(inc_cnt >= 1100 && inc_cnt > fb_cnt, "majority of generated cases took incremental fast path (" + std::to_string(inc_cnt) + " incremental, " + std::to_string(fb_cnt) + " fallback)");
}

}  // namespace

int main() {
    auto schema = test_schema();
    test_targeted(schema);
    test_comparator_catches_breaks(schema);
    test_generated_cases(schema);
    std::printf("registry-entries-adopt-test: %d checks, %d failed\n", g_checks, g_failures);
    return g_failures ? 1 : 0;
}
