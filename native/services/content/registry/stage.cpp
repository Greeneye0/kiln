// SPDX-License-Identifier: MIT
// kiln.content registry stage: the stage runner (stage.h).
#include "stage.h"
#include "base_early.h"
#include "base_parts.h"
#include "boot_hooks.h"
#include "saves.h"
#include "archive_journal.h"
#include "replay.h"
#include "unmapped.h"
#include "plan_cache.h"

#include <algorithm>
#include <cctype>
#include <charconv>
#include <chrono>
#include <condition_variable>
#include <cstring>
#include <cstdio>
#include <functional>
#include <iterator>
#include <string_view>
#include <thread>
#include <unordered_map>

#include "services/kiln_caps.h"
#include "../../../core/src/services/boot_gamedata.h"
#include "schema_ir.h"
#include "declared.h"

namespace kc {  // content.h's GUID and hash helpers, declared here
std::string guid_text(const uint8_t g[16]);
bool guid_parse(const std::string& s, uint8_t out[16]);
uint32_t fnv1a(const void* data, size_t n);
}  // namespace kc

namespace kc::registry::stage {

namespace {

std::string lc(std::string s) {
    for (char& c : s)
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    return s;
}

std::string sha_hex(const std::string& s) { return kiln::boot_gd::hex_of(kiln::boot_gd::sha256(s)); }

const char* applies_word(Applies a) { return a == Applies::Now ? "now" : a == Applies::WorldLoad ? "worldLoad" : "restart"; }

static_assert(std::size(gen::kRegistries) + std::size(gen::kFields) < KILN_CAP_OWNER_MAX);

// In increasing order of registry coverage. A registry is available if any of its fields is verified here.
// NotRead (0.2.0-dev.33.3 J1): an unproven field the running exe provably never reads (regmap/notread.json); it stands
// outside the order: a registry rolls up to it only when every field on this side is one.
enum class CapCoverage { WrongSide, Unmapped, Unverified, Verified, NotRead };

const char* only_side(gen::Side side) {
    if (side == gen::Side::Client) return "client";
    if (side == gen::Side::Server) return "server";
    return nullptr;
}

std::string field_cap_name(const std::string& prefix, const char* path) {
    std::string name = prefix + "." + path;
    for (size_t pos = name.find("[]"); pos != std::string::npos; pos = name.find("[]", pos)) name.erase(pos, 2);
    return name;
}

// ---- the decoded base in the cache: values with their kinds kept ----
json value_out(const Value& v) {
    switch (v.kind) {
        case Value::Int: return {{"i", v.i}};
        case Value::Num: return {{"d", v.d}};
        case Value::Bool: return {{"b", v.b}};
        case Value::Text: return {{"t", v.t}};
        case Value::List: {
            json a = json::array();
            for (const Value& x : v.list) a.push_back(value_out(x));
            return {{"l", a}};
        }
        case Value::Struct: {
            json a = json::array();
            for (const Value& x : v.list) a.push_back(value_out(x));
            return {{"k", v.keys}, {"s", a}};
        }
        default: return nullptr;
    }
}
bool value_in(const json& j, Value* v) {
    *v = Value{};
    if (j.is_null()) return true;
    if (!j.is_object()) return false;
    if (j.contains("i") && j["i"].is_number_integer()) return *v = Value::integer(j["i"].get<int64_t>()), true;
    if (j.contains("d") && j["d"].is_number()) return *v = Value::number(j["d"].get<double>()), true;
    if (j.contains("b") && j["b"].is_boolean()) return *v = Value::boolean(j["b"].get<bool>()), true;
    if (j.contains("t") && j["t"].is_string()) return *v = Value::text(j["t"].get<std::string>()), true;
    if (j.contains("l") && j["l"].is_array()) {
        std::vector<Value> out;
        for (const auto& x : j["l"]) {
            Value e;
            if (!value_in(x, &e)) return false;
            out.push_back(std::move(e));
        }
        return *v = Value::of_list(std::move(out)), true;
    }
    if (j.contains("k") && j.contains("s") && j["k"].is_array() && j["s"].is_array() && j["k"].size() == j["s"].size()) {
        v->kind = Value::Struct;
        for (size_t i = 0; i < j["k"].size(); ++i) {
            Value e;
            if (!j["k"][i].is_string() || !value_in(j["s"][i], &e)) return false;
            v->keys.push_back(j["k"][i].get<std::string>());
            v->list.push_back(std::move(e));
        }
        return true;
    }
    return false;
}

json base_out(const BaseModel& b) {
    json regs = json::object();
    for (const auto& [reg, es] : b.registries) {
        json a = json::array();
        for (const BaseModel::Entry& e : es) {
            json f = json::object();
            for (const auto& [k, v] : e.fields) f[k] = value_out(v);
            json row = {{"id", e.id}, {"fields", f}};
            if (!e.traits.empty()) row["traits"] = e.traits;
            if (!e.removed_in.empty()) row["removedIn"] = e.removed_in;
            if (!e.drop_groups.empty()) row["dropGroups"] = e.drop_groups;
            if (!e.covers.empty()) row["covers"] = e.covers;  // dev.32 R2d: raw map keys that are a named field's place
            a.push_back(std::move(row));
        }
        regs[reg] = std::move(a);
    }
    json cover = json::object();
    for (const auto& [reg, m] : b.raw_cover)
        for (const auto& [k, c] : m) cover[reg][k] = {{"field", c.field}, {"converted", c.converted}};
    json out = {{"entryMetadata", 1}, {"registries", regs}, {"rawCover", cover}, {"retired", b.retired}};
    if (!b.same_as.empty()) out["sameAs"] = b.same_as;  // attr-gear: fields that are one value with another (regmap "sameAs")
    return out;
}
bool base_in(const json& j, BaseModel* b) {
    if (!j.is_object() || j.value("entryMetadata", 0) != 1 || !j.contains("registries") || !j["registries"].is_object()) return false;
    for (auto it = j["registries"].begin(); it != j["registries"].end(); ++it) {
        auto& dst = b->registries[it.key()];
        for (const auto& row : it.value()) {
            BaseModel::Entry e;
            if (!row.contains("id") || !row["id"].is_string()) return false;
            e.id = row["id"].get<std::string>();
            for (auto f = row["fields"].begin(); f != row["fields"].end(); ++f) {
                Value v;
                if (!value_in(f.value(), &v)) return false;
                e.fields[f.key()] = std::move(v);
            }
            if (row.contains("traits")) e.traits = row["traits"].get<std::set<std::string>>();
            if (row.contains("removedIn")) e.removed_in = row["removedIn"].get<std::string>();
            if (row.contains("dropGroups")) e.drop_groups = row["dropGroups"].get<std::vector<std::pair<size_t, size_t>>>();
            if (row.contains("covers")) {
                if (!row["covers"].is_object()) return false;
                for (auto c = row["covers"].begin(); c != row["covers"].end(); ++c) {
                    if (!c.value().is_string()) return false;
                    e.covers[c.key()] = c.value().get<std::string>();
                }
            }
            dst.push_back(std::move(e));
        }
    }
    if (j.contains("rawCover"))
        for (auto r = j["rawCover"].begin(); r != j["rawCover"].end(); ++r)
            for (auto k = r.value().begin(); k != r.value().end(); ++k)
                b->raw_cover[r.key()][k.key()] = {k.value().value("field", std::string()), k.value().value("converted", false)};
    if (j.contains("retired")) b->retired = j["retired"].get<std::set<std::string>>();
    if (j.contains("sameAs")) {
        if (!j["sameAs"].is_object()) return false;
        for (auto r = j["sameAs"].begin(); r != j["sameAs"].end(); ++r)
            for (auto f = r.value().begin(); f != r.value().end(); ++f) {
                if (!f.value().is_string()) return false;
                b->same_as[r.key()][f.key()] = f.value().get<std::string>();
            }
    }
    return true;
}

json need_json(const model::Need& n) {
    json j = {{"all", n.all}, {"fields", n.fields}, {"whole", n.whole}, {"raw", n.raw}, {"traits", n.traits}, {"registries", n.registries}};
    // EMBER #10: the template components selectors name (their traits are in the base only for these); absent when none, so
    // the cache key of a start without them stays what it was
    if (!n.components.empty()) j["components"] = n.components;
    return j;
}

std::string key_text(const KilnAssetKey& k) {
    char b[32];
    std::snprintf(b, sizeof b, "/%08x/%u", static_cast<unsigned>(k.type), static_cast<unsigned>(k.part));
    return guid_text(k.guid) + b;
}
bool key_parse(const std::string& s, KilnAssetKey* k) {
    if (s.size() < 38 || s[36] != '/') return false;
    if (!guid_parse(s.substr(0, 36), k->guid)) return false;
    const size_t slash = s.find('/', 37);
    if (slash == std::string::npos) return false;
    k->type = static_cast<uint32_t>(std::stoul(s.substr(37, slash - 37), nullptr, 16));
    k->part = static_cast<uint32_t>(std::stoul(s.substr(slash + 1)));
    return true;
}

// ---- plans (registry-rollback) ----
bool is_hash(const std::string& s) {
    return s.size() == 64 && std::all_of(s.begin(), s.end(), [](char c) { return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'); });
}
// A plan's name: the SHA-256 of its document without "previous" (the link to the last good plan, which a later start may
// rewrite; the content it names never changes).
std::string plan_hash_of(json plan) {
    plan.erase("previous");
    return sha_hex(plan.dump());
}
bool has_registry_row(const FieldOutcome& fo) {
    return std::any_of(fo.chain.begin(), fo.chain.end(), [](const ChainRow& c) { return c.kind == WriterKind::Registry; });
}
// A chain's spec: a raw path's is its member's own (FieldOutcome::raw_spec), any other place's the schema's field.
const FieldSpec* place_spec(const Schema& schema, const FieldRef& ref, const FieldOutcome& fo) {
    if (is_raw_field(ref.field)) return fo.raw_spec.get();
    const RegistrySpec* rs = schema.registry(ref.registry);
    return rs ? rs->field(ref.field) : nullptr;
}
// A raw path the start-time writer writes: its member's registry is read at the start (model.cpp Model::raw), where neither
// the live back-end nor a row of the registry would write it.
bool raw_at_start(const FieldRef& ref, const FieldOutcome& fo) {
    return is_raw_field(ref.field) && fo.raw_spec && fo.raw_spec->applies == Applies::Restart;
}
// The row the boot back-end writes a raw path with: the member itself, converted as its own type reflects it.
std::shared_ptr<const map::Row> raw_row(const FieldRef& ref, const FieldSpec& spec) {
    auto row = std::make_shared<map::Row>();
    row->field = ref.field;
    row->paths = {ref.field.substr(4)};
    row->backend = map::Backend::Boot;
    row->conv = spec.type == FieldType::Bool ? "bool" : spec.type == FieldType::Int ? "int" : spec.type == FieldType::Float ? "float" : "enum";
    for (const std::string& name : spec.enum_values) row->values[name] = name;
    return row;
}
// Resource-relative normalized member paths a boot field touches inside its BootResource (e.g. "presets[3].settings.playerhealthfactor"
// for difficultyPresets[game:hard].playerHealthFactor, matching a raw edit under difficulty). When every registry row on a list field
// targets a single index (e.g. mapZoom levels[0].scale), narrows to those indices so unrelated indices do not false-conflict.
std::vector<std::string> boot_resource_paths(const BootField& bf, const FieldOutcome& fo) {
    std::vector<std::string> out;
    if (!bf.reg || !bf.row || bf.row->paths.empty()) return out;
    auto norm = [](const std::string& p) {
        std::string k, err;
        return raw_key(p, &k, &err) ? k : lc(p);
    };
    auto add = [&](std::string p) {
        if (!p.empty() && std::find(out.begin(), out.end(), p) == out.end()) out.push_back(std::move(p));
    };
    std::string prefix;
    if (bf.reg->entries.kind == map::EntryKind::Array && bf.element >= 0 && !bf.reg->entries.array.empty())
        prefix = bf.reg->entries.array + "[" + std::to_string(bf.element) + "].";
    bool any_reg = false, all_indexed = true;
    for (const ChainRow& c : fo.chain) {
        if (c.kind != WriterKind::Registry) continue;
        any_reg = true;
        if (!c.element.on || c.element.all) {
            all_indexed = false;
            break;
        }
    }
    if (any_reg && all_indexed) {
        const std::string base = prefix + bf.row->paths[0];
        for (const ChainRow& c : fo.chain) {
            if (c.kind != WriterKind::Registry) continue;
            const std::string elem = base + "[" + std::to_string(c.element.index) + "]";
            if (!c.element.leaf.empty()) {
                const auto leaf = bf.reg->rows.find(c.element.list + "[]." + c.element.leaf);
                if (leaf != bf.reg->rows.end() && !leaf->second.paths.empty()) {
                    for (const std::string& lp : leaf->second.paths) add(norm(elem + "." + lp));
                    continue;
                }
            }
            add(norm(elem));
        }
        return out;
    }
    for (const std::string& p : bf.row->paths) add(norm(prefix + p));
    return out;
}

// Shared-resource conflicts across registries (e.g. a raw edit under difficulty vs a typed edit under difficultyPresets, or
// across difficultyUi / intro / mapZoom on keen::FbUiBundle): boot_bridge writes plain (typed) fields first and raw fields
// second onto the same resource copy, so overlapping edits from different mods in different registries must report a conflict
// naming both mods.
void cross_registry_boot_conflicts(const std::vector<BootResource>& boot, const std::set<FieldRef>& written, Result* res) {
    struct Entry {
        FieldRef field;
        const FieldOutcome* fo = nullptr;
        bool raw = false;
        bool relative = false;
        std::string winner;
        std::string raw_display;
        std::vector<std::string> paths;
    };
    for (const BootResource& rb : boot) {
        // Fast skip: almost every BootResource has a single registry or no raw edits; avoid all path normalization/allocation.
        bool any_raw = false;
        bool multi_reg = false;
        std::string_view first_reg;
        for (const BootField& bf : rb.fields) {
            if (bf.family || !bf.reg || !bf.row) continue;
            if (is_raw_field(bf.field.field)) any_raw = true;
            if (first_reg.empty()) first_reg = bf.field.registry;
            else if (first_reg != bf.field.registry) multi_reg = true;
            if (any_raw && multi_reg) break;
        }
        if (!any_raw || !multi_reg) continue;

        std::vector<Entry> active;
        for (const BootField& bf : rb.fields) {
            if (bf.family || !bf.reg || !bf.row) continue;
            const FieldRef outcome_ref = bf.target.registry.empty() ? bf.field : bf.target;
            if (!written.count(outcome_ref)) continue;
            const auto fo_it = res->fields.find(bf.field);
            if (fo_it == res->fields.end() || !has_registry_row(fo_it->second)) continue;
            const FieldOutcome& fo = fo_it->second;
            Entry e;
            e.field = bf.field;
            e.fo = &fo;
            e.raw = is_raw_field(bf.field.field);
            e.winner = fo.winner;
            bool any_reg_row = false, all_relative = true;
            for (const ChainRow& c : fo.chain) {
                if (c.kind != WriterKind::Registry) continue;
                any_reg_row = true;
                if (c.list != ListOp::None || c.op.set || c.op.base_game) {
                    all_relative = false;
                    break;
                }
            }
            e.relative = any_reg_row && all_relative;
            if (e.winner.empty())
                for (auto it = fo.chain.rbegin(); it != fo.chain.rend(); ++it)
                    if (it->kind == WriterKind::Registry && !it->mod.empty()) {
                        e.winner = it->mod;
                        break;
                    }
            if (e.raw) e.raw_display = !fo.raw.empty() ? fo.raw : bf.field.field.substr(4);
            e.paths = boot_resource_paths(bf, fo);
            if (!e.winner.empty() && !e.paths.empty()) active.push_back(std::move(e));
        }
        if (active.size() < 2) continue;

        // Index normalized paths to find exact and '.'/'[' prefix overlaps in O(N * depth) instead of O(N^2).
        std::unordered_map<std::string_view, std::vector<size_t>> by_path;
        by_path.reserve(active.size() * 2);
        for (size_t idx = 0; idx < active.size(); ++idx)
            for (const std::string& p : active[idx].paths) by_path[p].push_back(idx);

        std::vector<std::pair<size_t, size_t>> pairs;
        auto consider = [&](size_t idx, const std::vector<size_t>& bucket) {
            const Entry& a = active[idx];
            for (size_t other : bucket) {
                if (other == idx) continue;
                const Entry& b = active[other];
                if (a.field.registry == b.field.registry) continue;
                if (!a.raw && !b.raw) continue;
                if (a.winner == b.winner) continue;
                pairs.emplace_back(idx < other ? idx : other, idx < other ? other : idx);
            }
        };
        for (size_t idx = 0; idx < active.size(); ++idx) {
            for (const std::string& p : active[idx].paths) {
                if (const auto it = by_path.find(std::string_view(p)); it != by_path.end()) consider(idx, it->second);
                for (size_t pos = 1; pos < p.size(); ++pos)
                    if (p[pos] == '.' || p[pos] == '[')
                        if (const auto it = by_path.find(std::string_view(p.data(), pos)); it != by_path.end()) consider(idx, it->second);
            }
        }
        std::sort(pairs.begin(), pairs.end());
        pairs.erase(std::unique(pairs.begin(), pairs.end()), pairs.end());

        for (const auto& [i, j] : pairs) {
            const Entry& a = active[i];
            const Entry& b = active[j];
            Line l;
            l.certainty = Certainty::Certain;
            if (a.raw != b.raw) {
                const Entry& r = a.raw ? a : b;
                const Entry& p = a.raw ? b : a;
                l.kind = r.relative ? LineKind::ComposedOn : LineKind::Overridden;
                l.field = p.field;
                l.winner = r.winner;
                l.loser = p.winner;
                const std::string p_place = p.field.text();
                const std::string r_entry = r.field.registry + "[" + r.field.id + "]";
                const std::string p_val = report_value_text(p.fo->result);
                const std::string r_val = report_value_text(r.fo->result);
                l.text = l.kind == LineKind::ComposedOn
                             ? p_place + ": " + r.winner + "'s change (raw path \"" + r.raw_display + "\" on " + r_entry +
                                   ") composed on " + p.winner + "'s " + p_val + " -> " + r_val +
                                   " (same resource; raw edits run after typed edits)"
                             : p_place + ": " + r.winner + " sets " + r_val + " (raw path \"" + r.raw_display + "\" on " + r_entry +
                                   ") over " + p.winner + "'s " + p_val + " (same resource; raw edits run after typed edits)";
            } else {
                l.kind = b.relative ? LineKind::ComposedOn : LineKind::Overridden;
                l.field = b.field;
                l.winner = b.winner;
                l.loser = a.winner;
                const std::string a_entry = a.field.registry + "[" + a.field.id + "]";
                const std::string b_entry = b.field.registry + "[" + b.field.id + "]";
                const std::string a_val = report_value_text(a.fo->result);
                const std::string b_val = report_value_text(b.fo->result);
                l.text = l.kind == LineKind::ComposedOn
                             ? b_entry + ": " + b.winner + "'s change (raw path \"" + b.raw_display + "\") composed on " + a.winner +
                                   "'s " + a_val + " (raw path \"" + a.raw_display + "\" on " + a_entry + ") -> " + b_val +
                                   " (same resource; the later edit wins)"
                             : b_entry + ": " + b.winner + " sets " + b_val + " (raw path \"" + b.raw_display + "\") over " + a.winner +
                                   "'s " + a_val + " (raw path \"" + a.raw_display + "\" on " + a_entry +
                                   ") (same resource; the later edit wins)";
            }
            res->lines.push_back(std::move(l));
        }
    }
}

// A raw path the start-time writer could not write, naming the registry, the entry and the path as the mod wrote it.
std::string raw_refusal(const FieldRef& ref, const ChainRow& c, const std::string& why) {
    const std::string path = c.raw.empty() ? ref.field.substr(4) : c.raw;
    return ref.registry + "[" + ref.id + "]: raw path \"" + path + "\": " + why + "; this edit was not applied. Use one of " + ref.registry +
           "'s Kiln fields, or a resource patch for a member no field covers";
}
// "items[game:plank].maxStack" (FieldRef::text) back into its parts. false: not that shape.
bool field_ref_of(const std::string& text, FieldRef* out) {
    const size_t open = text.find('['), close = text.find("].");
    if (open == std::string::npos || close == std::string::npos || close < open) return false;
    *out = {text.substr(0, open), text.substr(open + 1, close - open - 1), text.substr(close + 2)};
    return !out->registry.empty() && !out->id.empty() && !out->field.empty();
}
std::string short_hash(const std::string& h) { return h.substr(0, 12); }
std::string ms_text(double ms) {
    char b[32];
    std::snprintf(b, sizeof b, "%.1f ms", ms < 0 ? 0.0 : ms);
    return b;
}
// registry.json's text (the start's report, a live one, report_json's): a byte that is not UTF-8 (a label a plugin gave a code
// writer) is written as U+FFFD; nlohmann's default throws, which would leave the file stale on the report writer's thread and
// throw across the kiln.registry C ABI from report_json (review of Q1).
std::string report_dump(const json& doc, int indent = -1) { return doc.dump(indent, ' ', false, json::error_handler_t::replace); }

void apply_standin_replay(ReportMeta* meta, const Result& r) {
    // J3c: a replayed package the live back-end took out of this world whole (a field's saves check refused it, or a
    // field it could not write here): registry.json "replay" says so for this world
    if ((!r.stand_ins_out.empty() || !r.stand_ins_partial.empty()) && meta->replay.is_array()) {
        for (json& row : meta->replay) {
            if (row.value("state", std::string()) != "replayed") continue;
            // review-j3c: a package that stays though a drop table loaded later refused it: its row says so
            if (const auto part = r.stand_ins_partial.find(row.value("mod", std::string())); part != r.stand_ins_partial.end())
                row["text"] = row.value("text", std::string()) + "; in this world: " + part->second;
            const auto out = r.stand_ins_out.find(row.value("mod", std::string()));
            if (out == r.stand_ins_out.end()) continue;
            row["state"] = "refused";
            row["text"] = "refused in this world: " + out->second;  // the live back-end's words: why, and what stays of it (review-j3c)
        }
    }
}

}  // namespace

// ---- the base cache's key (review finding 5) ----
std::string keys_digest(const std::vector<KilnAssetKey>& keys) {
    std::string s;
    for (const KilnAssetKey& k : keys) s += key_text(k) + "\n";
    return sha_hex(s);
}
// Every type the model lists, with a digest of its keys: a resource another archive writer adds (or removes) misses the cache.
class Inventory final : public model::Source {
   public:
    explicit Inventory(model::Source& in) : in_(in) {}
    const char* name() const override { return in_.name(); }
    bool list(const std::string& type, std::vector<KilnAssetKey>* out, std::string* why) override {
        const bool ok = in_.list(type, out, why);
        if (ok) lists_[type] = keys_digest(*out);
        return ok;
    }
    bool count(const model::Place& p, size_t* n, std::string* why) override { return in_.count(p, n, why); }
    bool member(const model::Place& p, const std::string& path, json* out, std::string* why) override { return in_.member(p, path, out, why); }
    bool has_member(const model::Place& p, const std::string& path, std::string* why) override { return in_.has_member(p, path, why); }
    bool list_size(const model::Place& p, const std::string& path, size_t* n, std::string* why) override { return in_.list_size(p, path, n, why); }
    EnumLookup enum_names(const model::Place& p, const std::string& path, std::vector<std::string>* out) override { return in_.enum_names(p, path, out); }
    std::string digest() override { return in_.digest(); }
    std::vector<std::pair<KilnAssetKey, std::string>> keys_read() const override { return in_.keys_read(); }
    bool touch(const KilnAssetKey& key, const std::string& type, std::string* why) override { return in_.touch(key, type, why); }
    void release() override { in_.release(); }
    const std::map<std::string, std::string>& lists() const { return lists_; }

   private:
    model::Source& in_;
    std::map<std::string, std::string> lists_;
};
// The loaded regmap's content (common rows and the build's record): a regenerated record under the same version string misses.
std::string regmap_digest(const map::RegMap& rm) {
    json j = json::object();
    for (const auto& [n, r] : rm.registries) {
        const map::EntrySource& e = r.entries;
        json rows = json::object();
        for (const auto& [f, row] : r.rows) {
            rows[f] = {row.paths, row.conv, row.values, row.formula, row.config, static_cast<int>(row.read), static_cast<int>(row.backend),
                       static_cast<int>(row.state), row.client_needs};
            if (!row.needs.empty()) rows[f].push_back(row.needs);  // dev.32 R3c (a hasComponent row): other rows' digests stay as they were
            // TM2 (P3x x R2c): a row's programs decide which config the base reads per buff program, a list row's resize what the
            // boot back-end writes; each only where set, so other rows' digests stay as they were
            if (!row.programs.empty()) rows[f].push_back({{"programs", row.programs}});
            if (row.resize) rows[f].push_back({{"resize", true}});
            if (!row.same_as.empty()) rows[f].push_back({{"sameAs", row.same_as}});  // attr-gear: composition's one chain of two names
        }
        json sources = json::array();
        for (const map::EntrySource& s : e.sources) {
            json one = {s.resource_type, s.array, s.id, s.unnamed, s.side};
            if (!s.used_by_array.empty()) one.push_back({s.used_by_array, s.used_by_index, s.used_by_id});  // what names the elements
            sources.push_back(one);
        }
        j["registries"][n] = {{"entries", {static_cast<int>(e.kind), e.resource_type, e.array, e.resource_guid, e.name, e.guid, e.id, e.unnamed, e.name_from, e.key, e.side}},
                              {"rows", rows}};
        // kind resources: what else says which resources are entries and what names them, and each row's source type
        if (e.kind == map::EntryKind::Resources) {
            json more = json::array();
            for (const map::EntrySource& s : e.sources) more.push_back({s.name, s.named_by, s.name_prefix, s.with_component});
            json types = json::object();
            for (const auto& [f, row] : r.rows)
                if (!row.resource_type.empty() || !row.sort_by.empty()) types[f] = {row.resource_type, row.sort_by};
            j["registries"][n]["resources"] = {more, types};
        }
        if (!sources.empty()) j["registries"][n]["sources"] = sources;  // kind arrays and resources: other registries' digests stay as they were
        // review-p3x: the other members the model lists entries by (creatures: the template components that make one; stations:
        // the member naming its item), each only where it is set, as sources
        if (!e.with_component.empty()) j["registries"][n]["withComponent"] = e.with_component;
        if (!e.key_member.empty()) j["registries"][n]["keyMember"] = e.key_member;
        if (!e.trait_components.empty()) j["registries"][n]["traits"] = e.trait_components;  // dev.32 R3c: storage only
    }
    // review-p3x: regmap/common's own digest also without a record of this build (with one it is the record's commonDigest below)
    if (!rm.has_build && !rm.common_digest.empty()) j["common"] = rm.common_digest;
    if (rm.has_build) {
        json rows = json::object();
        for (const auto& [k, v] : rm.build.rows) rows[k] = static_cast<int>(v);
        j["build"] = {{"side", rm.build.side}, {"exe", rm.build.exe_sha256}, {"gameBuild", rm.build.game_build}, {"verified", rm.build.verified},
                      {"regmapDigest", rm.build.regmap_digest}, {"commonDigest", rm.common_digest},
                      {"rows", rows}, {"layouts", rm.build.layouts}, {"pinned", rm.build.aliases.pinned}, {"removed", rm.build.aliases.removed}};
    }
    return sha_hex(j.dump());
}

// Stable full models share a family across mod sets; raw requests are never serialized into this cache.
// Keyed by the build-time decoder fingerprint (decoder sources, schema, ids.lock.json, regmap/common) instead of
// env.kiln_version, so a Kiln update with an unchanged decoder keeps the base cache while any decoder/schema/ids/regmap
// change (including 33.x <-> 1.0 switches in either direction) is a guaranteed miss.
std::string cache_family(const Env& env, const map::RegMap& rm, const model::Need& need) {
    // a base read whole (every field and trait) holds the component traits of the selectors it was read for only (EMBER #10)
    const json request = need.all && need.raw.empty() && need.components.empty() ? json{{"all", true}} : need_json(need);
    return sha_hex(std::string(model::kDecoderVersion) + "\nentry-metadata-1\n" + base_parts::kFormatTag + "\n" +
        base_parts::active_fingerprint() + "\n" + env.side + "\n" + env.exe_sha256 + "\n" +
        (rm.has_build ? (rm.build.verified ? "verified" : "unverified") : "none") + "\n" + regmap_digest(rm) + "\n" +
        plan_cache::schema_digest(env.schema ? *env.schema : generated_schema()) + "\n" + request.dump());
}
std::string cache_path(const std::string& family) { return "cache/" + family.substr(0, 32) + ".kbc"; }
// start speed (dev.32 round 3): a data-only start's base cache is keyed by what its edits read, so another mod set keeps another
// one: the newest kPartialCaches of them stay (the one just written among them), the whole base's cache of this build always.
constexpr size_t kPartialCaches = 8;
void prune_partial_caches(const Env& env, const map::RegMap& rm, const std::string& written) {
    if (!env.list_data || !env.remove_data) return;
    // the whole base's family of this build (what every start with a registry user, and a first use, reads and keeps)
    model::Need all;
    all.all = true;
    const std::string whole = cache_path(cache_family(env, rm, all)).substr(6), mine = cache_path(written).substr(6);
    std::vector<Env::DataEntry> files = env.list_data("cache");
    std::sort(files.begin(), files.end(), [](const Env::DataEntry& a, const Env::DataEntry& b) { return a.time > b.time; });
    size_t kept = 0;
    for (const Env::DataEntry& f : files) {
        if (f.name == whole) continue;
        if (f.name == mine || kept < kPartialCaches - 1) { kept += f.name != mine; continue; }
        env.remove_data("cache/" + f.name);
    }
}
double env_ms(const Env& env) {
    if (env.clock) return env.clock();
    return std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now().time_since_epoch()).count();
}
// P3x: what the plan cache keys a base by (plan_cache.h): the base cache's family, the digest of every resource the base was
// decoded from and the keys of every type the model listed (a resource another writer adds or removes changes it).
std::string base_identity(const std::string& family, const std::string& digest, const json& lists) {
    return sha_hex("kiln-base-identity 1\n" + family + "\n" + digest + "\n" + lists.dump());
}
std::atomic<bool> g_pruned_old_caches{false};
void maybe_prune_old_caches(const Env& env, const std::string& written_family) {
    if (!env.list_data || !env.remove_data) return;
    if (g_pruned_old_caches.exchange(true, std::memory_order_acq_rel)) return;
    const std::string keep = cache_path(written_family).substr(6);
    std::vector<std::pair<std::string, int64_t>> entries;
    for (const Env::DataEntry& f : env.list_data("cache")) entries.emplace_back(f.name, f.time);
    base_parts::prune_old_caches_via(
        entries,
        [&](const std::string& name) { return env.remove_data("cache/" + name); },
        keep, base_parts::file_time_cutoff_ticks(std::chrono::hours(14 * 24)), 4);
}
bool read_base_cache(const Env& env, const std::string& family, const map::RegMap& rm, const Schema& schema,
                     const model::Need& need, model::Source& source, Inventory& inventory, LiveData* out,
                     std::string* identity = nullptr, std::string* base_how = nullptr,
                     std::string* miss_reason = nullptr) {
    (void)inventory;
    if (!env.read_data) {
        if (miss_reason) *miss_reason = "cache storage unavailable";
        return false;
    }
    const double t0 = env_ms(env);
    base_parts::CacheData parsed;
    size_t cache_bytes = 0;
    bool from_early = false;
    double early_read_parse_ms = 0.0;
    double early_wait_ms = 0.0;
    double t_read = t0;
    double t_parsed = t0;
    auto early = base_early::global_early_reader().take(family, base_parts::active_fingerprint());
    if (early.result == base_early::TakeResult::Hit && early.data) {
        parsed = std::move(*early.data);
        cache_bytes = early.file_bytes;
        early_read_parse_ms = early.read_parse_ms;
        early_wait_ms = early.wait_ms;
        from_early = true;
        t_read = t_parsed = env_ms(env);
    } else {
        const auto text = env.read_data(cache_path(family));
        if (!text) {
            if (miss_reason) *miss_reason = early.fingerprint_mismatch ? "Kiln's decoder changed" : "no cache file yet";
            return false;
        }
        t_read = env_ms(env);
        cache_bytes = text->size();
        std::string why;
        if (!base_parts::deserialize(*text, &parsed, &why)) {
            if (miss_reason) *miss_reason = why.empty() ? "cache file unreadable" : ("cache file unreadable: " + why);
            return false;
        }
        t_parsed = env_ms(env);
    }

    // Use a local Inventory so a cache Miss never pollutes the caller's Inventory before cold Model::fill().
    Inventory tmp_inv(source);
    model::Model inc_model(tmp_inv, rm, schema);
    auto list_fn = [&tmp_inv](const std::string& type, std::vector<KilnAssetKey>* keys, std::string* w) {
        return tmp_inv.list(type, keys, w);
    };
    base_parts::LoadOutput loaded =
        base_parts::try_load_or_update(parsed, family, base_parts::active_fingerprint(), rm, schema, need, source, list_fn, inc_model);
    if (loaded.status == base_parts::LoadStatus::Miss) {
        if (miss_reason) *miss_reason = "cache did not match current game resources";
        return false;
    }

    LiveData data;
    data.base = std::move(loaded.base);
    data.ids = std::move(loaded.ids);
    data.nums = std::move(loaded.nums);
    data.decoded = std::move(loaded.decoded);
    *out = std::move(data);

    json lists_json = json::object();
    for (const auto& [type, keys] : loaded.lists) lists_json[type] = keys_digest(keys);
    if (identity) *identity = base_identity(family, loaded.digest, lists_json);

    if (loaded.status == base_parts::LoadStatus::Hit) {
        const double t_done = env_ms(env);
        if (base_how) *base_how = "base cache";
        if (env.log) {
            if (from_early)
                env.log(0, "registry: the cache holds the base of this start (0 of " + std::to_string(loaded.resources_total) +
                    " resources decoded again, " + std::to_string(cache_bytes / 1024) + " KiB read ahead in " +
                    ms_text(early_read_parse_ms) + ", waited " + ms_text(early_wait_ms) + ", checked in " +
                    ms_text(t_done - t_parsed) + "; " + ms_text(t_done - t0) + " on stage)");
            else
                env.log(0, "registry: the cache holds the base of this start (0 of " + std::to_string(loaded.resources_total) +
                    " resources decoded again, " + std::to_string(cache_bytes / 1024) + " KiB from disk in " +
                    ms_text(t_read - t0) + ", parsed in " + ms_text(t_parsed - t_read) + ", checked in " +
                    ms_text(t_done - t_parsed) + "; " + ms_text(t_done - t0) + " total)");
        }
        return true;
    }

    // Incremental B2 update: persist updated per-resource cache and include write time in the logged total.
    const double t_write0 = env_ms(env);
    bool wrote = false;
    if (loaded.updated_cache && env.write_data) {
        std::string bin;
        if (base_parts::serialize(*loaded.updated_cache, &bin) && env.write_data(cache_path(family), bin)) {
            wrote = true;
            base_early::global_early_reader().note_written(family);
            maybe_prune_old_caches(env, family);
        }
    }
    const double t_done = env_ms(env);
    if (base_how)
        *base_how = "base cache, " + std::to_string(loaded.resources_decoded) + " of " + std::to_string(loaded.resources_total) + " decoded";
    if (env.log)
        env.log(0, "registry: the cache holds the base of this start (" + std::to_string(loaded.resources_decoded) +
            " of " + std::to_string(loaded.resources_total) + " resources decoded again, " +
            (from_early ? "read ahead" : "from disk") + ", " + ms_text(t_done - t0) +
            (wrote ? ("; cache updated in " + ms_text(t_done - t_write0)) : "; cache not updated") + ")");
    return true;
}
void write_base_cache(const Env& env, const std::string& family, model::Source& source, const Inventory& inventory,
                      const model::Model& model, const map::RegMap& rm, const model::Need& need,
                      const BaseModel& base, const std::map<std::string, std::string>& ids,
                      const std::map<std::string, uint32_t>& nums, const std::set<std::string>& decoded) {
    if (!env.write_data || !need.raw.empty()) return;
    std::map<std::string, std::vector<KilnAssetKey>> raw_lists;
    for (const auto& [type, _] : inventory.lists()) {
        std::vector<KilnAssetKey> keys;
        std::string why;
        if (!source.list(type, &keys, &why)) return;
        raw_lists.emplace(type, std::move(keys));
    }
    base_parts::CacheData data;
    if (!base_parts::capture_from_model(family, base_parts::active_fingerprint(), source, raw_lists, model, rm, need,
                                        base, ids, nums, decoded, &data))
        return;
    std::string bin;
    if (base_parts::serialize(data, &bin) && env.write_data(cache_path(family), bin)) {
        base_early::global_early_reader().note_written(family);
        maybe_prune_old_caches(env, family);
    }
}

// ---- inputs ----

// G4 (DESIGN 3.2): the boot documents of mods built for the Gate are those mods' registry edits. boot_bridge.cpp old_writes gives
// each such document as one batch row (OldWrite::batch); here each batch joins its mod's input, before the mod's own batches (a
// document is staged at boot, before its data files and code edit), the mod placed by the load order when it had no input yet,
// and the rows go (the documents' entry marks stay, OldWrite::edits). The base gets what the new edits read that the inputs'
// needs did not hold (merged in, entry by entry, never replacing what is there). *batches: each (mod, batch), for the kept plan
// (a start that takes it composes nothing: they are the live back-end's batches then, as a callback's turns are). A start
// whose documents have no such row is as before. Returns how many documents were taken.
// Merges what need reads of the model into base, entry by entry, never replacing what is there (a part the stage did not read:
// G4's Gate documents' edits, review of G4: the old documents' rows of a data-only start).
void top_up(model::Model& m, const model::Need& need, BaseModel* base) {
    BaseModel more;
    m.fill(need, &more);
    for (auto& [reg, entries] : more.registries) {
        auto& dst = base->registries[reg];
        for (BaseModel::Entry& e : entries) {
            auto at = std::find_if(dst.begin(), dst.end(), [&](const BaseModel::Entry& x) { return x.id == e.id; });
            if (at == dst.end()) {
                dst.push_back(std::move(e));
                continue;
            }
            for (auto& [f, v] : e.fields) at->fields.try_emplace(f, std::move(v));
            at->traits.insert(e.traits.begin(), e.traits.end());
        }
    }
    for (auto& [reg, covers] : more.raw_cover) base->raw_cover[reg].insert(covers.begin(), covers.end());
    for (auto& [reg, fields] : more.same_as) base->same_as[reg].insert(fields.begin(), fields.end());  // attr-gear
    // stage-raw-uaf: a base from the base cache has no raw resolver; the model's (it shares what every read of it resolved, this
    // one's raw members too) resolves the raw edits this read names (a Gate document's), as on a start that decoded its base
    if (!base->raw) base->raw = std::move(more.raw);
}

// One document's batch in its mod's input: after the mod's earlier documents (*placed counts them per mod), before its data files
// and code edits; the mod placed by the load order when it has no input yet. The composing start and a start on its kept plan
// (plan_cache.h Plan::docs) both place them here, so both give the live back-end the same inputs.
void place_document_batch(std::vector<ModInput>* inputs, const std::vector<std::pair<std::string, std::string>>& order, const std::string& mod,
                          const Batch& batch, std::map<std::string, size_t>* placed) {
    auto it = std::find_if(inputs->begin(), inputs->end(), [&](const ModInput& in) { return in.id == mod; });
    if (it == inputs->end()) {
        auto rank = [&](const std::string& id) {
            for (size_t i = 0; i < order.size(); ++i)
                if (order[i].first == id) return i;
            return order.size();
        };
        const size_t r = rank(mod);
        it = std::find_if(inputs->begin(), inputs->end(), [&](const ModInput& in) { return rank(in.id) > r; });
        ModInput in;
        in.id = mod;
        in.generation = 1;
        it = inputs->insert(it, std::move(in));
    }
    it->generation = 1;
    size_t& at = (*placed)[mod];
    it->batches.insert(it->batches.begin() + static_cast<std::ptrdiff_t>(std::min(at, it->batches.size())), batch);
    ++at;
}

size_t take_document_edits(std::vector<OldWrite>* old, std::vector<ModInput>* inputs, const std::vector<std::pair<std::string, std::string>>& order,
                           const Schema& schema, model::Model* m, BaseModel* base, std::vector<std::pair<std::string, Batch>>* batches) {
    std::vector<ModInput> taken;
    std::map<std::string, size_t> placed;
    size_t n = 0;
    for (const OldWrite& w : *old) {
        if (!w.batch) continue;
        ++n;
        place_document_batch(inputs, order, w.mod, *w.batch, &placed);
        if (batches) batches->emplace_back(w.mod, *w.batch);
        ModInput one;
        one.id = w.mod, one.batches = {*w.batch};
        taken.push_back(std::move(one));
    }
    std::erase_if(*old, [](const OldWrite& w) { return bool(w.batch); });
    if (!n || !m || !base) return n;
    top_up(*m, model::needs_of(schema, taken), base);
    return n;
}

// What the old documents' rows name, as a base read (review of G4): a data-only start beside old boot documents reads only part of
// the base, and compose gives an old row whose entry or field that part does not hold no place (registry.json would leave it out).
model::Need needs_of_old(const std::vector<OldWrite>& old) {
    model::Need need;
    for (const OldWrite& w : old) {
        if (w.batch || w.field.registry.empty() || w.field.field.empty() || is_raw_field(w.field.field)) continue;
        need.fields[w.field.registry].insert(w.field.field);
        need.registries.insert(w.field.registry);
    }
    return need;
}
void refuse_unmapped(const map::RegMap& rm, const Schema& schema, Batch* b, std::vector<Refusal>* refused,
                     const std::function<bool(const std::string&, bool, std::string*)>& support = {}) {
    refuse_unmapped_edits(rm, schema, b, refused, bool(support));
    if (!support) return;
    std::erase_if(b->edits, [&](const Edit& edit) {
        if (edit.entry == EntryOp::None) return false;
        if (declared::is_declared_name(edit.registry)) return false;  // G13: Kiln holds a declared registry's entries (unmapped.h checked them)
        std::string reason;
        if (support(edit.registry, edit.entry == EntryOp::Add, &reason)) return false;
        Refusal row{b->mod, b->source, b->stage, edit.n, reason, "", edit.registry, edit.add_id, ""};
        if (edit.entry == EntryOp::Add) row.entry = edit.registry + "|" + edit.add_id;
        else if (edit.select.exact()) row.id = edit.select.id;
        refused->push_back(std::move(row)); return true;
    });
}

std::vector<Env::DataFile> read_sections(const std::string& mod, const std::string& version,
                                         const std::vector<std::pair<std::string, std::string>>& files, const Schema& schema) {
    std::vector<Env::DataFile> out;
    std::vector<std::pair<std::string, std::string>> sorted = files;
    std::sort(sorted.begin(), sorted.end());
    for (const auto& [rel, text] : sorted) {
        if (text.find("\"registry\"") == std::string::npos) continue;
        const json j = json::parse(text, nullptr, false, true);
        if (!j.is_object() || !j.contains("registry")) continue;  // not JSON: the packs' reader says so at world load
        Env::DataFile f;
        f.mod = mod, f.version = version, f.rel = rel;
        if (!lower_section(j["registry"], mod, version, rel, schema, &f.batches, &f.refused, &f.error) && f.error.empty())
            f.error = "the registry section cannot be read";
        out.push_back(std::move(f));
    }
    return out;
}

// ---- the runner ----
struct Runner::Impl {
    Env env;
    mutable std::mutex mu;
    Schema schema = generated_schema();
    // G13 (DESIGN 6.2): the declared registries (declared.h). Their specs join the schema before any edit is read (a pack, a
    // submit), their entries the base before composing; Kiln holds their values, the boot and live back-ends skip them.
    declared::Host& decl() const { return env.declared ? *env.declared : declared::host(); }
    void merge_declared() { decl().merge_into(&schema); }
    // The declared registries' part of a result (their fields, entries added and removed) and of this start's inputs (batches
    // and the callbacks' recorded turns): what the Host keeps (it recomposes them alone when a binder's entries change).
    Result declared_part(const Result& r) const {
        Result out;
        for (const auto& [ref, fo] : r.fields)
            if (declared::is_declared_name(ref.registry)) out.fields.emplace(ref, fo);
        // Built-in entry ids travel too: a declared registry may refer to an item a mod added.
        out.added = r.added;
        out.removed = r.removed;
        for (const auto& [e, def] : r.definitions)
            if (declared::is_declared_name(e.registry)) out.definitions.emplace(e, def);
        for (const Line& l : r.lines)  // review-gate-g13 R8: what registry.json shows of them (declared.h overlay)
            if (declared::is_declared_name(l.field.registry)) out.lines.push_back(l);
        for (const Refusal& x : r.refused)
            if (declared::is_declared_name(x.registry)) out.refused.push_back(x);
        return out;
    }
    // review-gate-g13 R8: a recompose of the declared registries after the stage writes registry.json again; the gate
    // synchronizes on_recomposed callbacks against Runner::~Runner() so a concurrent shutdown never use-after-frees Impl.
    struct RepublishGate {
        std::mutex mu;
        Runner* runner = nullptr;
        uint32_t active = 0;
        std::condition_variable cv;
    };
    std::shared_ptr<RepublishGate> republish_gate = std::make_shared<RepublishGate>();
    std::vector<ModInput> declared_inputs() const {
        std::vector<ModInput> out;
        // Keep the effective stage order (also on rollback). Insert mods without stage inputs before
        // their next loaded neighbour; mods outside the load order still follow its last member.
        std::map<std::string, size_t> positions;
        for (size_t i = 0; i < inputs.size(); ++i) positions.emplace(inputs[i].id, i);
        size_t next = 0;
        for (const auto& [id, version] : order)
            if (const auto it = positions.find(id); it != positions.end()) next = std::max(next, it->second + 1);
        std::vector<std::vector<std::string>> before(inputs.size() + 1);
        for (auto mod = order.rbegin(); mod != order.rend(); ++mod) {
            if (const auto it = positions.find(mod->first); it != positions.end()) next = it->second;
            else before[next].push_back(mod->first);
        }
        std::set<std::string> seen;
        for (size_t i = 0; i <= inputs.size(); ++i) {
            for (auto mod = before[i].rbegin(); mod != before[i].rend(); ++mod) {
                out.push_back(ModInput{*mod, generation_of(*mod)});
                seen.insert(*mod);
            }
            if (i < inputs.size()) {
                const ModInput& in = inputs[i];  // run() joined the callbacks' recorded turns to its batches
                out.push_back(ModInput{in.id, in.generation, in.batches});
                seen.insert(in.id);
            }
        }
        for (const auto& [mod, g] : generations)
            if (g && !seen.count(mod)) out.push_back(ModInput{mod, g});
        return out;
    }
    map::RegMap rm;
    std::vector<std::string> rm_errs;
    bool rm_loaded = false;
    std::atomic<bool> rm_loaded_atomic{false};
    std::map<std::string, uint32_t> text_layouts;  // reflected type name -> running layout signature at resources-ready
    std::vector<std::pair<std::string, std::string>> order;  // the active load order (Kiln.Host, or the folders at run)
    // mod -> kiln.mod.json side ("server", "client"; absent or "both": both), from set_order or the mod's data files. The join
    // fingerprint (bootSync) leaves out fields a one-side mod writes: the other side never runs it (kiln.boot skips such mods too).
    std::map<std::string, std::string> sides;
    bool registry_users = false;  // set_order named a mod whose code uses the registry API (review4 NS1)
    bool view_readers = false;    // ... a mod whose code reads registry views (dev.32 J1b): finish() warms a deferred base
    bool view_catalog = false;    // ... or advanced views only (review of J1d): finish() asks for the view catalog (Env::warm_views)
    bool order_set = false;
    // The Gate (DESIGN 3.3): mod -> 1 for a mod built for the Gate (set_order's "gate": 1, else the folders' manifests); a mod
    // not here is generation 0. A composition input (P3x's plan cache keys it).
    std::map<std::string, uint8_t> generations;
    // Start speed (G2): mod -> Kiln.Host's fingerprint of its code and inputs (set_order's "inputs", 64 hex digits). A GameStart
    // stage callback of a mod built for the Gate with one is keyed by it (plan_bypass, plan_parts) instead of always composing.
    std::map<std::string, std::string> code_inputs;
    uint8_t generation_of(const std::string& mod) const {
        if (const auto it = generations.find(mod); it != generations.end()) return it->second;
        return env.generation_of ? (env.generation_of(mod) ? 1 : 0) : 0;
    }
    // Why a data file's mod does not run in this process; empty: it does (the stage's rule, run()).
    std::string not_here(const Env::DataFile& f, const std::set<std::string>& loaded, bool host_order) const {
        if (host_order) return loaded.count(f.mod) ? "" : "Kiln.Host did not load the mod on this side (not in its load order)";
        if (f.side.empty() || f.side == "both" || f.side == env.side) return {};
        return "the mod is for the " + f.side + " side, this is the " + env.side;
    }
    void assign_generations(std::vector<ModInput>* inputs) const {
        for (ModInput& in : *inputs) in.generation = generation_of(in.id);
    }
    struct Sub {
        uint64_t owner = 0;
        std::string mod;
        StageFn fn;
    };
    std::map<uint64_t, Sub> stage_subs;
    struct Ready {
        uint64_t owner = 0;
        ReadyFn fn;
    };
    std::map<uint64_t, Ready> ready_subs;
    uint64_t next_handle = 1;
    struct Queued {
        uint64_t owner = 0;
        Batch batch;
        std::vector<Refusal> refused;
    };
    std::map<std::string, std::vector<Batch>> recorded; // successful callback turns kept for live recomposition
    std::map<std::string, std::vector<Queued>> queued;  // mod -> its submits, retaining each caller's owner
    std::set<uint64_t> gone;  // owner ids are never reused
    bool alive(uint64_t owner) const { return !gone.count(owner) && (!env.owner_alive || env.owner_alive(owner)); }
    std::thread::id stage_thread;
    bool stage_thread_set = false;
    std::atomic<bool> stage_thread_set_atomic{false};
    struct Turn {
        std::string mod;
        Stage stage = Stage::Alter;
        const View* view = nullptr;
        Batch* out = nullptr;
    };
    std::optional<Turn> turn;
    // the stage's result: stage_result is mutated only under mu before Phase::Start and reset before Phase::Start is
    // published; from Phase::Start onward *base, *result, *live_result and *live_maps are immutable shared snapshots.
    struct LiveMaps {
        std::vector<OldWrite> old;
        std::map<std::string, std::string> ids;
        std::map<std::string, uint32_t> nums;
        std::set<std::string> decoded;
    };
    std::shared_ptr<const BaseModel> base = std::make_shared<const BaseModel>();
    std::shared_ptr<Result> stage_result = std::make_shared<Result>();
    std::shared_ptr<const Result> result = stage_result;
    std::shared_ptr<const Result> live_result = std::make_shared<const Result>();
    std::shared_ptr<const Result> empty_result = std::make_shared<const Result>();
    std::shared_ptr<const LiveMaps> live_maps;
    // Pins the raw LiveHandoff::result, LiveHandoff::base, and ids/nums/old/decoded pointers valid and immutable for Runner's lifetime.
    std::shared_ptr<const Result> handoff_result;
    std::shared_ptr<const BaseModel> handoff_base;
    std::shared_ptr<const LiveMaps> handoff_maps;
    bool full_live = false, installing_live = false;
    std::atomic<bool> full_live_atomic{false};
    std::atomic<bool> preparing_ready{false};
    bool data_only = false;  // the base holds what the start's data edits change; its first use composes them over the whole one
    // One deferred-base preparation at a time, held without mu while it decodes (dev.32 J1b); lock order prep_mu, then mu.
    std::mutex prep_mu;
    // Serializes concurrent publish()/republish() preparation outside mu so heavy copies, saves_json and destruction never
    // hold mu. Lock order: publish_mu -> declared::Host::mu_ and publish_mu -> mu; never held across write_mu or callbacks.
    std::mutex publish_mu;
    bool warm_posted = false;  // warm() posted this start's preparation to env.post_work
    bool warm_failed = false;  // the last attempt failed; a later world read may post a retry, never decode itself
    std::chrono::steady_clock::time_point warm_retry{};
    std::unique_ptr<model::Source> lazy_source;
    OldWritesFn lazy_old;
    std::string lazy_error;
    std::vector<OldWrite> old;
    std::vector<ModInput> inputs;
    std::vector<Refusal> pre_refused;
    std::vector<Refusal> outside;                    // every refusal made outside compose (the live back-end keeps them on a reload)
    std::map<FieldRef, FieldOutcome> boot_fields;    // restart fields as the boot back-end wrote them
    std::map<FieldRef, Value> reward_values;         // implicit family targets and their later explicit writes, for resolved reads
    std::map<std::string, std::string> ids;
    std::map<std::string, uint32_t> nums;
    std::set<std::string> decoded;
    uint64_t generation = 0;
    Counts counts;
    // Lock-free world-thread status snapshot (fence-free seq_cst atomic-field seqlock for Counts so GCC/Clang TSan
    // verifies it cleanly with zero -Wtsan warnings; single seq_cst loads for generation and report_seq compile to
    // plain movs on x86-64). Written only under mu via sync_snapshot().
    struct AtomicSnapshot {
        std::atomic<uint64_t> seq{0};  // even = stable, odd = writer in progress
        std::atomic<uint64_t> generation{0};
        std::atomic<uint64_t> report_seq{0};
        std::atomic<uint64_t> pack_a{0};  // (edits << 32) | refused
        std::atomic<uint64_t> pack_b{0};  // (conflicts << 1) | failed

        void store(uint64_t gen, uint64_t rep, const Counts& c) {
            const uint64_t s = seq.load(std::memory_order_relaxed);
            seq.store(s + 1, std::memory_order_seq_cst);
            pack_a.store((static_cast<uint64_t>(c.edits) << 32) | static_cast<uint64_t>(c.refused), std::memory_order_seq_cst);
            pack_b.store((static_cast<uint64_t>(c.conflicts) << 1) | (c.failed ? 1ull : 0ull), std::memory_order_seq_cst);
            generation.store(gen, std::memory_order_seq_cst);
            report_seq.store(rep, std::memory_order_seq_cst);
            seq.store(s + 2, std::memory_order_seq_cst);
        }

        Counts load_counts() const {
            for (;;) {
                const uint64_t s1 = seq.load(std::memory_order_seq_cst);
                if (s1 & 1u) {
                    std::this_thread::yield();
                    continue;
                }
                const uint64_t a = pack_a.load(std::memory_order_seq_cst);
                const uint64_t b = pack_b.load(std::memory_order_seq_cst);
                const uint64_t s2 = seq.load(std::memory_order_seq_cst);
                if (s1 == s2) {
                    Counts c;
                    c.edits = static_cast<uint32_t>(a >> 32);
                    c.refused = static_cast<uint32_t>(a & 0xffffffffu);
                    c.conflicts = static_cast<uint32_t>(b >> 1);
                    c.failed = (b & 1ull) != 0;
                    return c;
                }
            }
        }
    };
    AtomicSnapshot snap;
    void sync_snapshot() { snap.store(generation, report_seq, counts); }
    void sync_preparing_ready() {
        const bool ready = env.prepare_live && env.post_work && !full_live && (!warm_failed || warm_posted) &&
                           lazy_error.empty() && (inputs.empty() || data_only);
        preparing_ready.store(ready, std::memory_order_release);
    }
    struct GameTextsSnap {
        std::map<EntryRef, GameTexts> game_texts;
        std::vector<Refusal> refused;  // only rows with field == "game_texts"
    };
    static std::shared_ptr<const GameTextsSnap> make_game_texts_snap(const Result& r) {
        auto out = std::make_shared<GameTextsSnap>();
        out->game_texts = r.game_texts;
        for (const auto& x : r.refused)
            if (x.field == "game_texts") out->refused.push_back(x);
        return out;
    }
    // keep_live_lore: a lore note's texts change while the game runs (sync_live_lore_texts), so a later report keeps next's.
    static void apply_game_texts(Result& next, const GameTextsSnap& s, bool keep_live_lore = false) {
        if (keep_live_lore) {
            std::erase_if(next.game_texts, [](const auto& row) { return row.first.registry != "lore"; });
            for (const auto& [ref, gt] : s.game_texts)
                if (ref.registry != "lore") next.game_texts[ref] = gt;
        } else {
            next.game_texts = s.game_texts;
        }
        std::erase_if(next.refused, [](const Refusal& r) { return r.field == "game_texts"; });
        next.refused.insert(next.refused.end(), s.refused.begin(), s.refused.end());
    }
    std::shared_ptr<const GameTextsSnap> game_texts_snap;
    std::set<std::string> not_read_logged;  // "<registry>.<field>" already logged once for "read": "never"
    std::shared_ptr<const std::string> report = std::make_shared<const std::string>();
    ReportMeta meta;
    std::shared_ptr<const ReportMeta> start_meta;  // immutable start-time fields of meta (base/saves/hook_lines live separately)
    std::shared_ptr<const ReportMeta::Base> base_meta;  // updated only at finish() and deferred prepare_live()
    std::shared_ptr<const std::vector<Line>> hook_lines_snap = std::make_shared<const std::vector<Line>>();  // updated at finish() and set_hook_lines()
    std::shared_ptr<const json> latest_saves;  // latest registry.json "saves" snapshot, shared by publish() and set_hook_lines()
    // Live reports are made off the world tick (owner 11-26, registry-followups review Q1): a publish keeps immutable
    // snapshot pointers as one job (O(1) swaps under mu); env.post_report's thread makes its JSON and state/registry.json
    // (a newer job replaces one not yet written), and report_json() makes the text itself when asked before that thread got to it.
    struct ReportJob {
        uint64_t seq = 0;
        std::shared_ptr<const Result> result;
        std::shared_ptr<const ReportMeta> start_meta;
        std::shared_ptr<const ReportMeta::Base> base_meta;
        std::shared_ptr<const json> saves;
        std::shared_ptr<const std::vector<Line>> hook_lines;
        uint64_t generation = 0;
        bool world_load = false;
        std::string written;
    };
    std::shared_ptr<const ReportJob> report_job;  // the newest live report; null: the start's report is the newest
    uint64_t report_seq = 0;                      // the newest report (the start's or a live one)
    uint64_t report_built = 0;                    // the report whose text `report` holds
    std::mutex write_mu;                          // one writer of state/registry.json at a time (taken before mu, never after)
    uint64_t report_written = 0;                  // under write_mu: the newest report in the file
    // The JSON of a live report: outside mu (the schema does not change after the start; every job snapshot is immutable).
    json report_doc(const ReportJob& job) const {
        ReportMeta m = job.start_meta ? *job.start_meta : ReportMeta{};
        if (job.base_meta) m.base = *job.base_meta;
        if (job.saves) m.saves = *job.saves;
        if (job.hook_lines) m.hook_lines = *job.hook_lines;
        m.generation = job.generation;
        m.world_load = job.world_load;
        m.written = job.written;
        const Result& res = job.result ? *job.result : *empty_result;
        apply_standin_replay(&m, res);
        return ::kc::registry::report_json(schema, res, m);
    }
    // Writes the newest live report to state/registry.json (env.post_report's thread, or the publishing one without it).
    void write_live_report() {
        std::lock_guard w(write_mu);
        std::shared_ptr<const ReportJob> job;
        bool built = false;
        {
            std::lock_guard l(mu);
            job = report_job;
            built = job && job->seq <= report_built;  // report_json made its text already
        }
        if (!job || job->seq <= report_written) return;  // an earlier run wrote it, or the start wrote a newer one
        json doc = report_doc(*job);
        // The text outside mu (review of Q1): the tick takes mu each step (status, reads, the next publish), and a large
        // report's dump takes tens of milliseconds (51 ms at 10,000 fields on the host bench).
        if (!built) {
            auto text = std::make_shared<const std::string>(report_dump(doc));
            std::shared_ptr<const std::string> old_report;
            {
                std::lock_guard l(mu);
                if (job->seq > report_built) old_report = std::exchange(report, std::move(text)), report_built = job->seq;
            }
        }
        if (env.names) add_names(doc, env.names);  // the file's names only (dev.32); report_json's text has none
        if (env.write_report && !env.write_report(report_dump(doc, 1))) log(1, "registry: state/registry.json could not be written");
        report_written = job->seq;
    }
    // The start's report again with its entries' names (dev.32), after the start wrote it without (finish: the names are asked
    // outside the runner's lock, off the stage thread when there is a report writer), unless a newer report is in the file.
    void write_start_names(json& doc, uint64_t seq) {
        std::lock_guard w(write_mu);
        if (report_written != seq || !env.names) return;
        add_names(doc, env.names);
        if (env.write_report && !env.write_report(report_dump(doc, 1))) log(1, "registry: state/registry.json could not be written");
    }
    std::vector<BootResource> boot;
    // P3x: the stage's steps, timed: kiln.log "registry: stage times: ..." at the end of finish (the lab measures a start with it)
    struct Times {
        double start = 0, inputs = 0, base = 0, old = 0, compose = 0, boot = 0;
        std::string base_how = "not read";  // "decoded", "base cache", "not read"
        std::string plan_how = "composed";  // "composed", "plan cache"
    } times;
    double ms() const {
        if (env.clock) return env.clock();
        return std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now().time_since_epoch()).count();
    }
    // "registry: stage times: inputs 2.0 ms, base 840.3 ms (base cache), ...; 900.1 ms in all" (the resource writes between run
    // and finish are the resource patches' own and not counted)
    std::string times_line(double report, double handoff) const {
        const Times& t = times;
        const double all = t.inputs + t.base + t.old + t.compose + t.boot + report + handoff;
        return "registry: stage times: inputs " + ms_text(t.inputs) + ", base " + ms_text(t.base) + " (" + t.base_how + "), old paths " +
               ms_text(t.old) + ", compose " + ms_text(t.compose) + " (" + t.plan_how + "), boot list " + ms_text(t.boot) + ", report and plan " + ms_text(report) +
               ", live handoff " + ms_text(handoff) + "; " + ms_text(all) + " in all";
    }
    // front-ends (compose.h OldWrite::front): this start's candidates ("<mod>/<key>", the resource's type) and what became of each
    std::vector<std::pair<std::string, std::string>> front_candidates;
    std::vector<FrontEnd> fronts;
    // EMBER #11: this start's personal resource patch documents as their contributions are named: an old path's rows by
    // "<mod>/<key>" (ChainRow::who), a mod built for the Gate's registry edits by their mod and source boot:<key> (ChainRow, Refusal).
    // Taken from the old rows (OldWrite::personal), so a start on a kept plan has the same.
    std::set<std::string> personal_docs;
    std::set<std::pair<std::string, std::string>> personal_edits;
    std::map<std::string, uint64_t> edits_by_mod;
    // plans (registry-rollback): plans/index.json as this start read it (the last good plan, the plan the last world ran on),
    // and the plan this start runs on when a rollback applied (its hash and its own "previous")
    json index = json::object();
    bool index_unreadable = false;  // plans/index.json could not be read at this start: which plans to keep is not known
    std::string rollback, rollback_previous;
    std::vector<std::string> left_out;  // a rolled-back start's mods the plan does not hold (registry.json rollback.leftOut)
    // registry.json "saves" (saves.h): this start's notes from the stage itself (the max stack against the plan the last world
    // ran on), and the lines already in kiln.log (each once per start; after finish() owned by publish_mu)
    std::vector<saves::SaveNote> stage_notes;
    std::set<std::string> notes_logged;
    json compute_saves_json(const Result& r, std::vector<std::pair<int, std::string>>* out_logs = nullptr) {
        auto emit = [&](int lvl, const std::string& line) {
            if (out_logs) out_logs->emplace_back(lvl, line);
            else log(lvl, line);
        };
        std::vector<saves::SaveNote> all = stage_notes;
        for (saves::SaveNote& n : saves::notes(r)) all.push_back(std::move(n));
        for (const saves::SaveNote& n : all) {
            if (n.cls == "rawStart") continue;  // logged once per (mod, registry) below
            const std::string line = "registry: saves: " + n.field.text() + " " + n.text + " [" + n.decision + "]";
            if (notes_logged.insert(line).second) emit(n.decision == "report" ? 0 : 1, line);
        }
        auto clip_path = [](const std::string& s) {
            if (s.size() <= 64) return s;
            size_t cut = 64;
            while (cut > 0 && (static_cast<unsigned char>(s[cut]) & 0xC0) == 0x80) --cut;
            return s.substr(0, cut) + "...";
        };
        std::map<std::pair<std::string, std::string>, std::vector<std::string>> raw_by_mod_reg;
        for (const auto& [ref, fo] : r.fields) {
            if (!is_raw_field(ref.field) || !saves::raw_save_registry(ref.registry)) continue;
            if (fo.raw_spec && fo.raw_spec->applies != Applies::Restart) continue;
            if (fo.result == saves::before_registry(fo)) continue;
            const std::string fallback = !fo.raw.empty() ? fo.raw : ref.field.substr(4);
            for (const ChainRow& c : fo.chain) {
                if (c.kind != WriterKind::Registry || c.mod.empty()) continue;
                const std::string path = clip_path(!c.raw.empty() ? c.raw : fallback);
                auto& list = raw_by_mod_reg[{c.mod, ref.registry}];
                if (std::find(list.begin(), list.end(), path) == list.end()) list.push_back(path);
            }
        }
        for (const auto& [mr, paths] : raw_by_mod_reg) {
            if (!notes_logged.insert("rawStart|" + mr.first + "|" + mr.second).second) continue;
            std::string list;
            const size_t shown = std::min<size_t>(paths.size(), 4);
            for (size_t i = 0; i < shown; ++i) list += (i ? ", " : "") + ("\"" + paths[i] + "\"");
            if (paths.size() > shown) list += " and " + std::to_string(paths.size() - shown) + " more";
            emit(1, "registry: saves: mod " + mr.first + " wrote raw path" + (paths.size() == 1 ? " " : "s ") + "in " +
                        mr.second + " (" + list +
                        "): worlds or characters saved with it can keep what it allowed after the mod is removed; back up saves first [warn]");
        }
        return all.empty() ? json(nullptr) : saves::notes_json(all);
    }
    // #272: on client 27234833 a reported 72 creature-heavy additions left 317
    // of 340,000 span slots free. 85 failed. When gamedata.template_span_overflow
    // is active, Kiln spills overflow spans into Kiln-owned slabs so the 72-template
    // warning is no longer needed; keep it whenever overflow is unavailable or held.
    bool template_pressure(const ArchiveJournal& j) const {
        if (env.template_span_overflow && env.template_span_overflow()) return false;
        return env.side == "client" && rm.verified() && rm.build.template_advisory_at && j.state == "read" &&
               j.template_creators.size() >= rm.build.template_advisory_at;
    }
    void warn_templates(const ArchiveJournal& j, json* advisory_out = nullptr) {
        std::map<std::string, size_t> counts;
        for (const auto& [guid, id] : j.template_creators)
            if (!id.empty()) ++counts[id];
        std::vector<std::string> ids;
        for (const auto& [id, count] : counts) ids.push_back(id);
        std::stable_sort(ids.begin(), ids.end(), [&](const auto& a, const auto& b) { return counts.at(a) > counts.at(b); });
        const size_t n = j.template_creators.size();
        json adv = {{"count", n}, {"packages", ids}};
        if (advisory_out) *advisory_out = std::move(adv);
        else meta.base.template_advisory = std::move(adv);
        std::string line = "registry: world load may fail with many creature templates. Startup packs added at least " +
                           std::to_string(n) + " templates. Reduce creature packs before loading, then restart.";
        for (const auto& id : ids) {
            if (line.size() > 700) {
                log(1, line);
                line = "registry: additional template creators";
            }
            line += " " + id + " (" + std::to_string(counts.at(id)) + ")";
        }
        log(1, line);
    }
    // the archive writer's change journal, read once per start (archive_journal.h)
    std::optional<ArchiveJournal> journal;
    const ArchiveJournal& load_journal(json* advisory_out = nullptr) {
        if (!journal) {
            journal.emplace();
            std::string generation, why;
            const std::optional<std::string> text = env.archive_journal ? env.archive_journal(&generation, &why) : std::nullopt;
            if (text) *journal = parse_archive_journal(*text, generation, env.archive_journal_writer);
            else journal->text = why.empty() ? "this start's archive writer keeps no change journal: what it changed is part of the base and not named" : why;
            if (journal->state == "stale" || journal->state == "unreadable") log(1, "registry: " + journal->text);
            if (template_pressure(*journal)) warn_templates(*journal, advisory_out);
        }
        return *journal;
    }
    // Effect replay (D6, replay.h): the packages this start records (they ran and the index lacks their record: who -> their
    // journal row), what became of each package (registry.json "replay"), and the records' index (replay/index.json).
    std::map<std::string, ArchiveJournal::Package> replay_record;
    std::vector<replay::Outcome> replay_rows;
    std::map<std::string, std::vector<std::string>> replay_unmatched;
    replay::Index replay_index;
    // the stand-in mods (replay.sf.<id>, replay.eml.<id>) this start composes: a plan marks their inputs "standIn", so a
    // rollback to it brings them back as stand-ins with the plan (no Kiln mod holds them)
    std::set<std::string> replay_ids;
    replay::Outcome* replay_row(const std::string& who) {
        for (replay::Outcome& row : replay_rows)
            if (row.who == who) return &row;
        return nullptr;
    }
    // Before the base is read (replay.h). Every package the journal says ran is recorded once per journal generation, game
    // build and side (the index says which are): a start where nothing changed reads the journal and the index, and no base.
    // An opted-in package it lists as not applied (its Lua failed, or it needs one that did) is replayed from its record when
    // that was taken on another game build with the same identity and writer and every part of it maps to a field this build
    // has proven: its batch goes in front of every mod (a stand-in writer). Nothing at all without a journal.
    void plan_replay(std::vector<ModInput>* inputs, bool rolled) {
        if (!env.read_data) return;
        replay::OptIn opt;
        if (const auto file = env.read_data(replay::kOptInFile)) {
            opt = replay::parse_opt_in(*file);
            if (!opt.error.empty()) {
                log(1, "registry: replay: " + opt.error);
                replay_rows.push_back({"", "refused", opt.error, 0, "", false});
            }
        }
        // Peek without hashing the archive. Verify its generation before recording,
        // replaying or naming contributors in a template warning.
        ArchiveJournal peeked;
        const ArchiveJournal* seen = nullptr;
        if (env.archive_journal_text) {
            std::string why;
            if (const auto text = env.archive_journal_text(&why)) peeked = peek_archive_journal(*text, env.archive_journal_writer);
            else peeked.text = why.empty() ? "this start's archive writer keeps no change journal" : why;
            seen = &peeked;
        } else {
            seen = &load_journal();
        }
        auto none_for_opted = [&](const std::string& text) {
            for (const auto& [who, on] : opt.packages)
                if (on) replay_rows.push_back({who, "none", text, 0, "", true});
        };
        if (seen->state != "read") return none_for_opted("this start's change journal names no package (" + seen->text + "): nothing is recorded or replayed");
        if (const auto text = env.read_data(replay::kIndexFile); !text || !replay::parse_index(*text, &replay_index)) replay_index = {};
        const std::string writer = env.archive_journal_writer;
        std::vector<std::string> unrecorded;
        for (const ArchiveJournal::Package& p : seen->packages) {
            const std::string who = archive_writer_who(p.kind, p.id, writer);
            if (!replay::recorded(replay_index, who, p, writer, seen->generation, env.exe_sha256, env.side)) unrecorded.push_back(who);
        }
        const bool replay_asked = std::any_of(seen->not_applied.begin(), seen->not_applied.end(),
                                              [&](const ArchiveJournal::NotApplied& n) { return opt.on(archive_writer_who(n.kind, n.id, writer)); });
        const ArchiveJournal* j = seen;
        // Even on a cached start, never display a name from a peek alone.
        if ((!unrecorded.empty() || replay_asked || template_pressure(*seen)) && seen == &peeked) {
            j = &load_journal();
            if (j->state != "read") return none_for_opted("this start's change journal is not this start's (" + j->text + "): nothing is recorded or replayed");
        }
        // the packages that ran: recorded now (below, once the base is read) or already
        for (const ArchiveJournal::Package& p : j->packages) {
            const std::string who = archive_writer_who(p.kind, p.id, writer);
            replay::Outcome row{who, "recorded", "", 0, "", opt.on(who)};
            if (!replay::recorded(replay_index, who, p, writer, j->generation, env.exe_sha256, env.side)) {
                row.text = "its Lua ran this start: its effect is recorded from what it changed";
                replay_record.emplace(who, p);
            } else {
                const replay::Index::Entry& e = replay_index.packages.at(who);  // recorded(): it is there
                row.fields = e.fields, row.recorded_on = replay_index.exe;
                row.text = "its Lua ran this start: its effect recorded from this archive is current (" + std::to_string(e.fields) + " field(s))" +
                           (e.residue ? "; " + std::to_string(e.residue) + " part(s) of it have no proven Kiln field, so it would not be replayed" : std::string());
            }
            replay_rows.push_back(std::move(row));
        }
        // the packages not applied, in the journal's (the plan's) order: an opted-in one is replayed or refused, with why
        std::vector<ModInput> front;
        for (const ArchiveJournal::NotApplied& n : j->not_applied) {
            const std::string who = archive_writer_who(n.kind, n.id, writer);
            replay_failed.insert(who);
            replay::Outcome row{who, "none", "", 0, "", opt.on(who)};
            replay::Description d;
            std::string why;
            const auto text = env.read_data(replay::file_of(who));
            // a record is this package's only (review-j3: never another package's effect under its name)
            const bool have = text && replay::parse_description(*text, &d, &why) &&
                              (d.who == who || (why = "the recorded effect in " + replay::file_of(who) + " is another package's (" + d.who + ")", false));
            if (have) row.recorded_on = d.exe;
            if (!row.opt_in) {
                row.text = "its Lua was not applied this start (" + n.reason + "); it is not opted in to effect replay" +
                           (have ? std::string(" (its effect is recorded: opt it in to replay it after a game update)") : std::string());
            } else if (rolled) {
                row.state = "refused";
                row.text = "this start runs on a rollback plan: its recorded effect is not replayed (the plan holds it only if the plan's own start replayed it)";
            } else if (!have) {
                row.state = "refused";
                row.text = "its Lua was not applied this start (" + n.reason + "), and " +
                           (text ? why : std::string("no effect of it was recorded (it never ran with this Kiln)")) + ": nothing of it is replayed";
            } else if (d.exe == env.exe_sha256) {
                row.state = "refused";
                row.text = "its Lua was not applied (" + n.reason + ") on the game build its effect was recorded on: only after a game update is it replayed";
            } else if (d.side != env.side) {
                row.state = "refused";
                row.text = "its effect was recorded on the " + d.side + " side, this is the " + env.side + ": nothing is replayed";
            } else if (d.writer != writer) {
                row.state = "refused";
                row.text = "its effect was recorded from " + (d.writer.empty() ? std::string("an unknown") : d.writer) + "'s change journal, this start's is " + writer +
                           "'s (their package identities are not compared): nothing is replayed";
            } else if (d.version != n.version || d.content != n.content) {
                row.state = "refused";
                row.text = "the package changed since its effect was recorded (" + (d.version.empty() ? std::string("no version") : d.version) + " -> " +
                           (n.version.empty() ? std::string("no version") : n.version) + (d.version == n.version ? ", its files differ" : "") + "): nothing is replayed";
            } else if (!d.residue.empty()) {
                row.state = "refused";
                row.text = "part of its effect has no proven Kiln field (" + d.residue.front() +
                           (d.residue.size() > 1 ? "; and " + std::to_string(d.residue.size() - 1) + " more" : std::string()) +
                           "): a package is replayed whole or not at all";
            } else if (d.fields.empty()) {
                row.state = "refused";
                row.text = "its recorded effect holds no field: nothing to replay";
            } else if (std::any_of(inputs->begin(), inputs->end(), [&](const ModInput& m) { return m.id == replay::mod_id_of(who); })) {
                row.state = "refused";
                row.text = "a Kiln mod has the id its replay would use (" + replay::mod_id_of(who) + "): nothing is replayed";
            } else {
                ModInput in;
                in.id = replay::mod_id_of(who);
                Batch b;
                if (!replay::replay_batch(d, schema, &b, &why)) {
                    row.state = "refused";
                    row.text = "its recorded effect does not fit this build (" + why + "): nothing is replayed";
                } else {
                    std::vector<Refusal> unmapped;
                    refuse_unmapped(rm, schema, &b, &unmapped, env.entry_support);
                    if (!unmapped.empty()) {
                        row.state = "refused";
                        row.text = "this game build's mapping has not proven all of it (" + unmapped.front().reason + "): nothing is replayed";
                    } else {
                        row.state = "replayed";
                        replay_records[who] = replay::record_digest(d);
                        row.fields = d.fields.size();
                        row.text = "its Lua was not applied on this game build (" + n.reason + "); its effect recorded on build " + d.exe.substr(0, 8) +
                                   " is replayed through the registry: " + std::to_string(d.fields.size()) + " field(s)";
                        in.batches.push_back(std::move(b));
                        replay_ids.insert(in.id);
                        front.push_back(std::move(in));
                    }
                }
            }
            if (row.opt_in) log(row.state == "replayed" || row.state == "refused" ? 1 : 0, "registry: replay: " + archive_writer_label(who) + ": " + row.text);
            replay_rows.push_back(std::move(row));
        }
        // an opted-in package this start's journal does not list
        for (const auto& [who, on] : opt.packages)
            if (on && !replay_row(who))
                replay_rows.push_back({who, "none", "this start's change journal does not list it (not installed, switched off, or not in this start's pass): nothing is replayed", 0, "", true});
        inputs->insert(inputs->begin(), std::make_move_iterator(front.begin()), std::make_move_iterator(front.end()));
    }
    // After compose (review-j3): a replayed package's edit yields where an old boot document of a Kiln mod writes the field
    // (replay::replay_batch), as the package's archive value lay below it (D1). Where none of those writes sets the field
    // (each composes on what lies below), they composed on the package's own value, which a replay cannot put under them: a
    // refusal of the package, for unreplay. The others are counted (the row says the older path keeps them).
    std::vector<Refusal> replay_over_old(const Result& r) {
        std::vector<Refusal> out;
        replay_kept_old.clear();
        for (const Line& line : r.lines) {
            if (line.kind != LineKind::Yielded || !replay_ids.count(line.loser)) continue;
            const auto fo = r.fields.find(line.field);
            if (fo == r.fields.end()) continue;
            const ChainRow* relative = nullptr;
            bool set = false;
            for (const ChainRow& c : fo->second.chain) {
                if (c.kind != WriterKind::OldPatch && c.kind != WriterKind::OldPack && c.kind != WriterKind::Code) continue;
                const bool absolute = !c.element.on && (c.list == ListOp::None ? c.op.set : (c.list == ListOp::Clear || c.list == ListOp::Replace));
                set = set || absolute;
                if (!absolute && !relative) relative = &c;
            }
            if (set) {
                ++replay_kept_old[line.loser];
                continue;
            }
            Refusal x;
            x.mod = line.loser, x.registry = line.field.registry, x.id = line.field.id, x.field = line.field.field;
            x.reason = line.field.text() + ": Kiln's older path " + (relative ? relative->who : std::string("(an old boot document)")) +
                       " changes it relative to the package's own value, which a replay cannot put below it";
            out.push_back(std::move(x));
        }
        return out;
    }
    std::map<std::string, size_t> replay_kept_old;  // stand-in mod -> its fields an older path's value keeps (replay_over_old)
    // J3c: the join's view (replay::join_json, the start snapshot's "replaySync"): the packages the journal lists as not applied,
    // and the digest of each replayed package's record
    std::set<std::string> replay_failed;
    std::map<std::string, std::string> replay_records;
    json replay_join = nullptr;
    // After compose: a replayed package any of whose edits the stage refused (a conflict, a saves check, an entry this base
    // lacks) is refused whole: its input goes and the caller composes again. true: one went.
    // J3c's open point (G6): a replayed drop list lands by position (the live back-end's drops binder keeps a table's stacks and
    // writes their counts, chances and weights in walk order), so a recorded list is replayed only onto a table that holds the
    // same items in the same order. A game update that reordered or changed its stacks refuses the package (all or nothing),
    // never puts counts on other items.
    std::vector<Refusal> replay_drop_lists(const Result& r) {
        std::vector<Refusal> out;
        for (const auto& [ref, fo] : r.fields) {
            if (ref.registry != "drops" || ref.field != "entries") continue;
            for (const ChainRow& c : fo.chain) {
                if (!c.stand_in || !replay_ids.count(c.mod) || c.element.on) continue;
                const Value recorded = c.op.set ? c.op.value : c.list == ListOp::Replace ? Value::of_list(c.list_values) : Value();
                if (recorded.kind == Value::None) continue;
                std::string why;
                if (recorded.kind != Value::List || fo.base.kind != Value::List) {
                    why = "this build's stacks of the table were not read";
                } else if (recorded.list.size() != fo.base.list.size()) {
                    why = "it held " + std::to_string(recorded.list.size()) + " stacks when the effect was recorded, " + std::to_string(fo.base.list.size()) + " now";
                } else {
                    for (size_t i = 0; i < recorded.list.size() && why.empty(); ++i) {
                        const Value* was = recorded.list[i].leaf("item");
                        const Value* is = fo.base.list[i].leaf("item");
                        if (!was || !is || was->t != is->t)
                            why = "stack " + std::to_string(i) + " was " + (was ? was->t : std::string("unnamed")) + " when the effect was recorded and is " +
                                  (is ? is->t : std::string("unnamed")) + " now";
                    }
                }
                if (why.empty()) continue;
                Refusal x;
                x.mod = c.mod, x.registry = ref.registry, x.id = ref.id, x.field = ref.field;
                x.reason = ref.text() + ": the drop table holds other stacks than when its effect was recorded (" + why + "): its counts would land on other items";
                out.push_back(std::move(x));
            }
        }
        return out;
    }
    // J3c's open point (G6): a start whose base could not be read puts no stand-ins (each is composed and bound over the archive
    // value it stands for): every package this start would replay says so and why, and is not replayed.
    void replay_without_base(std::vector<ModInput>* inputs, const std::string& why) {
        for (replay::Outcome& row : replay_rows) {
            if (row.state != "replayed") continue;
            const std::string id = replay::mod_id_of(row.who);
            row.state = "refused";
            row.text = "the registry's base could not be read at this start (" + (why.empty() ? std::string("no base source") : why) +
                       "): its recorded effect is not replayed, as a stand-in stands where the archive value it replaces lies";
            row.fields = 0;
            log(1, "registry: replay: " + archive_writer_label(row.who) + ": " + row.text);
            replay_ids.erase(id);
            replay_records.erase(row.who);
            inputs->erase(std::remove_if(inputs->begin(), inputs->end(), [&](const ModInput& in) { return in.id == id; }), inputs->end());
        }
    }
    bool unreplay(std::vector<ModInput>* inputs, const std::vector<Refusal>& refused) {
        bool gone = false;
        for (replay::Outcome& row : replay_rows) {
            if (row.state != "replayed") continue;
            const std::string id = replay::mod_id_of(row.who);
            const auto r = std::find_if(refused.begin(), refused.end(), [&](const Refusal& x) { return x.mod == id && !client_only_skip(x); });
            if (r == refused.end()) continue;
            row.state = "refused";
            row.text = "the stage refused part of its recorded effect (" + r->reason + "): nothing of it is replayed";
            row.fields = 0;
            log(1, "registry: replay: " + archive_writer_label(row.who) + ": " + row.text);
            replay_ids.erase(id);
            inputs->erase(std::remove_if(inputs->begin(), inputs->end(), [&](const ModInput& in) { return in.id == id; }), inputs->end());
            gone = true;
        }
        return gone;
    }
    // After the base is decoded and named: the description of every package this start records (replay.h describe), kept in
    // the data folder for a later game build, and the index that says what they were taken from.
    void record_replay(const BaseModel& base) {
        if (replay_record.empty()) return;
        const ArchiveJournal& j = load_journal();
        size_t written_n = 0, fields = 0, partial = 0;
        bool failed = false;
        for (const auto& [who, p] : replay_record) {
            replay::Description d = replay::describe(p, who, base, replay_unmatched[who], p.truncated);
            d.side = env.side, d.exe = env.exe_sha256, d.kiln = env.kiln_version, d.recorded = env.now ? env.now() : std::string();
            d.writer = env.archive_journal_writer, d.generation = j.generation;
            const bool written = env.write_data && env.write_data(replay::file_of(who), replay::description_json(d).dump(1));
            if (written) {
                replay_index.packages[who] = {d.version, d.content, j.generation, d.fields.size(), d.residue.size()};
                ++written_n, fields += d.fields.size(), partial += d.residue.empty() ? 0 : 1;
            }
            failed = failed || !written;
            if (replay::Outcome* row = replay_row(who)) {
                row->fields = d.fields.size();
                row->recorded_on = env.exe_sha256;
                row->text = !written ? "its effect could not be kept (the data folder is not writable): nothing can be replayed later"
                            : d.residue.empty() ? "its Lua ran this start: its effect is recorded (" + std::to_string(d.fields.size()) + " field(s)), replayable after a game update"
                                                : "its Lua ran this start: its effect is recorded, but " + std::to_string(d.residue.size()) +
                                                      " part(s) of it have no proven Kiln field (" + d.residue.front() + "), so it would not be replayed";
                // an opted-in package's record that cannot be kept, or could not be replayed, is a warning of its own
                if (row->opt_in && (!written || !d.residue.empty())) log(1, "registry: replay: " + archive_writer_label(who) + ": " + row->text);
            }
        }
        replay_index.writer = env.archive_journal_writer, replay_index.generation = j.generation, replay_index.exe = env.exe_sha256, replay_index.side = env.side;
        const bool kept = written_n && env.write_data(replay::kIndexFile, replay::index_json(replay_index).dump(1));
        log(failed || (written_n && !kept) ? 1 : 0,
            "registry: replay: recorded the effect of " + std::to_string(written_n) + " ShroudForge/EML package(s) for effect replay after a game update (" +
                std::to_string(fields) + " field(s); " + std::to_string(partial) + " with parts no proven Kiln field holds)" +
                (failed || (written_n && !kept) ? "; the data folder did not keep all of it, so the next start records again" : ""));
        replay_record.clear();
    }
    // The stage read no base this start (none could be read): a package that ran is not recorded, and says so.
    void record_none() {
        for (const auto& [who, p] : replay_record)
            if (replay::Outcome* row = replay_row(who)) {
                row->state = "none";
                row->text = "its Lua ran this start, but the registry read no base: its effect is not recorded (the next start tries again)";
                if (row->opt_in) log(1, "registry: replay: " + archive_writer_label(who) + ": " + row->text);
            }
        replay_record.clear();
    }
    // Names the journal's packages on base's entries (ids: the model's id table; m: the model, for an array registry's
    // elements when format 2's paths name them) and records it for registry.json's base (or writes *journal_out / *advisory_out
    // when called outside mu by prepare_live()).
    void name_archive(BaseModel* base, const std::map<std::string, std::string>& ids, model::Model* m,
                      ReportMeta::Base::Journal* journal_out = nullptr, json* advisory_out = nullptr) {
        load_journal(advisory_out);
        // only a registry whose entries are each a whole resource can be named from the journal's resource keys; an array
        // registry's entries (elements of one shared resource) only from format 2's paths, which say which element
        std::set<std::string> whole;
        std::string shared;
        ArchiveFields fields;
        std::set<std::string> element_types;  // resource types some registry's entries are elements of
        for (const auto& [name, rmap] : rm.registries) {
            if (rmap.entries.kind == map::EntryKind::Array) element_types.insert(rmap.entries.resource_type);
            if (rmap.entries.kind != map::EntryKind::LoreNotes && rmap.entries.kind != map::EntryKind::Resources)
                for (const map::EntrySource& src : rmap.entries.sources) element_types.insert(src.resource_type);
        }
        for (const auto& [name, rmap] : rm.registries) {
            if (rmap.entries.kind == map::EntryKind::LoreNotes) continue;  // no fields: nothing an edit could write
            // a singleton that is the head of such a resource (lootRules in the loot registry's resource): only from paths
            if (rmap.entries.kind == map::EntryKind::Single && element_types.count(rmap.entries.resource_type)) {
                fields.partial.insert(name);
                shared += (shared.empty() ? "" : ", ") + name;
            }
            if (rmap.entries.kind != map::EntryKind::Array && rmap.entries.kind != map::EntryKind::Arrays) whole.insert(name);
            else
                shared += (shared.empty() ? "" : ", ") + name,
                    fields.array[name] = rmap.entries.kind == map::EntryKind::Arrays && !rmap.entries.sources.empty() ? rmap.entries.sources[0].array
                                                                                                                    : rmap.entries.array;
            for (const auto& [field, row] : rmap.rows)  // a template's: any write in its component list (archive_paths_of)
                if (field.find("[]") == std::string::npos)
                    fields.rows[name][field] = archive_paths_of(rmap.entries.kind == map::EntryKind::Resources ? row.resource_type : rmap.entries.resource_type, row.paths);
        }
        // an array registry's entries by their resource and element, listed only when a journal path names an element
        std::map<std::string, std::map<std::string, std::map<int32_t, std::string>>> elements;
        std::set<std::string> listed;
        fields.elements = [&](const std::string& reg, const std::string& guid) -> const std::map<int32_t, std::string>* {
            if (!m) return nullptr;
            if (listed.insert(reg).second) {
                std::string why;
                if (const std::vector<model::Entry>* es = m->entries(reg, &why))
                    for (const model::Entry& e : *es) {
                        if (e.place.element < 0) continue;
                        std::string g = guid_text(e.place.key.guid);
                        for (char& c : g) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
                        elements[reg][g][e.place.element] = e.id;
                    }
            }
            const auto r = elements.find(reg);
            if (r == elements.end()) return nullptr;
            const auto g = r->second.find(guid);
            return g == r->second.end() ? nullptr : &g->second;
        };
        const size_t named = name_archive_writers(*journal, ids, whole, base, &fields, replay_record.empty() ? nullptr : &replay_unmatched);
        std::string text = journal->text;
        if (journal->state == "read" && !shared.empty() && journal->format == 1)
            text += "; " + shared + " entries are not named (each is an element or a part of a resource other entries share, and this journal does not say which part a package wrote)";
        else if (journal->state == "read" && journal->format == 2)
            text += journal->dialect == "eml" ? "; each mod is named on the fields its member paths name (on recipe and loot entries by their element)"
                                              : "; each package is named on the fields its changed members name (on recipe and loot entries by their element)";
        ReportMeta::Base::Journal jm{journal->state, text, journal->packages.size(), named, journal->truncated,
                                     env.archive_journal ? env.archive_journal_writer : std::string()};
        if (journal_out) *journal_out = std::move(jm);
        else meta.base.journal = std::move(jm);
        if (journal->state == "read")
            log(0, "registry: " + journal->text + "; " + std::to_string(named) + (named == 1 ? " entry" : " entries") +
                       " of the registries name their archive-writer packages");
    }

    void log(int level, const std::string& line) {
        if (env.log) env.log(level, line);
    }
    // a model's notes at info; the entries behind its per-field notes at debug (kiln.log with "log_level": "debug"), one line
    // each: a start with registry content has tens of thousands (31.18 wrote them all at info)
    void log_notes(model::Model& m) {
        for (const std::string& n : m.take_notes()) log(0, "registry: " + n);
        for (const std::string& n : m.take_details()) log(-1, "registry: " + n);
    }
    void revoked_queue(const std::string& mod, uint64_t owner, size_t batches, size_t edits, Stage stage) {
        if (!batches) return;
        const std::string why = "owner " + std::to_string(owner) + " was revoked; dropped " + std::to_string(batches) +
            " queued batch(es), " + std::to_string(edits) + " edit(s) before the stage";
        log(1, "registry: mod " + mod + " " + why);
        pre_refused.push_back({mod, "owner:" + std::to_string(owner), stage, 0, why, ""});
    }
    bool load_regmap() {
        if (rm_loaded) return true;
        rm_loaded = true;
        if (!env.regmap || !env.regmap(&rm, &rm_errs)) {
            rm_loaded_atomic.store(true, std::memory_order_release);
            log(1, "registry: the regmap could not be read: every field is unproven on this build, edits of fields are refused");
            return false;
        }
        rm_loaded_atomic.store(true, std::memory_order_release);
        for (const std::string& e : rm_errs) log(1, "registry: regmap: " + e);
        return true;
    }

    // kiln/data/content/registry/rollback.json asks this start to run on an earlier plan's edits. true: *out holds the plan's
    // inputs, read and mapping-checked on this build, every mod of it loaded at the plan's version. false: *why says why the
    // plan cannot start (nothing of it is used). *rb: registry.json's "rollback" so far; *from: the values of the plan rolled
    // away from (the "changedBack" rows compare against them).
    bool rollback_inputs(const std::string& request, const std::set<std::string>& loaded, const std::map<std::string, std::string>& versions,
                         std::vector<ModInput>* out, json* rb, json* from, std::string* why) {
        const json q = json::parse(request, nullptr, false);
        if (!q.is_object() || q.value("format", 0) != 1 || !q.contains("plan") || !q["plan"].is_string() || !is_hash(q["plan"].get<std::string>())) {
            *rb = {{"plan", nullptr}};
            return *why = "the rollback request (kiln/data/content/registry/rollback.json) cannot be read: it is {\"format\": 1, \"plan\": \"<plan hash>\"}", false;
        }
        const std::string plan = q["plan"].get<std::string>();
        const std::string from_hash = q.contains("from") && q["from"].is_string() && is_hash(q["from"].get<std::string>()) ? q["from"].get<std::string>() : "";
        *rb = {{"plan", plan}, {"from", from_hash.empty() ? json(nullptr) : json(from_hash)}, {"requested", q.value("requested", "")}};
        const std::string name = "plan " + short_hash(plan);
        const auto text = env.read_data("plans/" + plan + ".json");
        if (!text) return *why = name + " is not in kiln/data/content/registry/plans (it was removed or never written)", false;
        const json p = json::parse(*text, nullptr, false);
        if (!p.is_object()) return *why = name + " cannot be read (not JSON)", false;
        if (p.value("format", 0) != 2 || !p.contains("inputs") || !p["inputs"].is_array())
            return *why = name + " was written by an older Kiln and holds no edits to start on", false;
        if (plan_hash_of(p) != plan) return *why = name + "'s file does not match its name (it was changed after Kiln wrote it)", false;
        const json key = p.value("key", json::object());
        if (key.value("side", env.side) != env.side) return *why = name + " is the " + key.value("side", std::string()) + "'s; this is the " + env.side, false;
        if (key.value("exeSha256", env.exe_sha256) != env.exe_sha256) (*rb)["madeOnExe"] = key.value("exeSha256", std::string());
        std::vector<std::string> differ;
        // a replayed package's recorded effect (effect replay, replay.h): it comes back with the plan as the stand-in it was
        auto stand_in = [](const json& m) { return m.contains("standIn") && m["standIn"] == true && m.value("mod", std::string()).rfind("replay.", 0) == 0; };
        for (const json& m : p["inputs"]) {
            const std::string mod = m.value("mod", std::string()), version = m.value("version", std::string());
            if (stand_in(m)) continue;
            if (!loaded.count(mod)) { differ.push_back(mod + " is gone (not loaded in this start)"); continue; }
            const auto v = versions.find(mod);
            const std::string now = v == versions.end() ? std::string() : v->second;
            if (now != version) differ.push_back(mod + " changed (" + version + ", now " + now + ")");
        }
        if (!differ.empty()) {
            std::string all;
            for (const std::string& x : differ) all += (all.empty() ? "" : "; ") + x;
            return *why = name + "'s mods are not this start's: " + all, false;
        }
        for (const json& m : p["inputs"]) {
            ModInput in;
            in.id = m.value("mod", std::string());
            for (const json& doc : m.value("batches", json::array())) {
                Batch b;
                std::vector<Refusal> refused;
                std::string err;
                if (!parse_batch(doc, schema, &b, &refused, &err)) return *why = name + ": an edit document of " + in.id + " cannot be read on this Kiln: " + err, false;
                if (lc(b.mod) != lc(in.id)) return *why = name + ": a batch of " + in.id + " names mod " + b.mod, false;
                refuse_unmapped(rm, schema, &b, &refused, env.entry_support);
                const auto error = std::find_if(refused.begin(), refused.end(), [](const Refusal& x) { return !client_only_skip(x); });
                if (error != refused.end()) {
                    const Refusal& x = *error;
                    return *why = name + ": " + x.mod + " " + x.source + " #" + std::to_string(x.n) + " is refused on this build: " + x.reason, false;
                }
                in.refused.insert(in.refused.end(), refused.begin(), refused.end());
                if (stand_in(m))
                    for (Edit& e : b.edits) e.stand_in = true;
                in.batches.push_back(std::move(b));
            }
            if (stand_in(m)) replay_ids.insert(in.id);
            out->push_back(std::move(in));
        }
        (*rb)["previous"] = p.contains("previous") && p["previous"].is_string() ? p["previous"] : json(nullptr);
        *from = json::object();
        if (!from_hash.empty())
            if (const auto ft = env.read_data("plans/" + from_hash + ".json")) {
                const json f = json::parse(*ft, nullptr, false);
                if (f.is_object() && f.contains("values") && f["values"].is_object()) *from = f["values"];
            }
        return true;
    }

    // ---- the plan cache (P3x; plan_cache.h) ----
    // Why this start cannot be keyed soundly (it composes as before); empty: it can.
    std::string plan_bypass(const std::vector<ModInput>& in, const model::Need& need, bool rollback, bool replay, bool has_old,
                            const std::string& old_key) const {
        if (!env.read_data || !env.write_data) return "no data folder to keep plans in";
        if (env.data_exists ? env.data_exists(plan_cache::kOff) : bool(env.read_data(plan_cache::kOff)))
            return "kiln/data/content/registry/" + std::string(plan_cache::kOff) + " is there";
        if (rollback) return "a rollback request is there (kiln/data/content/registry/rollback.json)";
        if (replay || !replay_ids.empty()) return "effect replay records or replays an archive-writer package this start";
        if (!need.raw.empty()) return "an edit names raw member paths (the Advanced tier), read per entry from the game data";
        if (!need.all) return "the stage read only part of the game data";
        // G2 (start speed): a callback is keyed by its code and inputs when the mod is built for the Gate (its build documents that
        // a kept plan serves OnRegistry at GameStart) and Kiln.Host fingerprinted them; an older build's callback may read anything
        // (the clock, a random roll, another folder), so it runs at every start as before the Gate
        for (const ModInput& m : in) {
            if (!m.code) continue;
            if (m.generation == 0)
                return "the stage callback of mod " + m.id + " (OnRegistry at GameStart) runs at every start: its build is older than the Gate";
            if (!code_inputs.count(m.id))
                return "the stage callback of mod " + m.id + " (OnRegistry at GameStart) runs: Kiln.Host gave no fingerprint of its code and inputs";
        }
        if (has_old && old_key.empty()) return "the older paths' boot documents have no identity";
        return "";
    }
    // The key's parts (plan_cache.h): everything the composition reads. The key is the SHA-256 of their JSON.
    json plan_parts(const std::string& base_id, const BaseModel& base, const std::vector<ModInput>& in,
                    const std::map<std::string, std::string>& versions, const std::string& old_key) const {
        std::string named;  // the archive-writer packages name_archive put on the base's entries (compose gives them rows)
        for (const auto& [reg, es] : base.registries)
            for (const BaseModel::Entry& e : es)
                if (!e.archive.empty() || !e.archive_fields.empty()) named += json({reg, e.id, e.archive, e.archive_fields}).dump() + "\n";
        // review-p3x: a hooks registry's base (limits.h: the game's own values Kiln reads from its code) is no resource the base's
        // digest covers (another sigdb, the exe's code read another way): its values themselves
        std::string hooks;
        for (const auto& [name, rmap] : rm.registries) {
            if (rmap.entries.kind != map::EntryKind::Hooks) continue;
            const auto reg = base.registries.find(name);
            if (reg == base.registries.end()) continue;
            for (const BaseModel::Entry& e : reg->second) {
                json fields = json::object();
                for (const auto& [f, v] : e.fields) fields[f] = v.to_json();
                hooks += json({name, e.id, fields}).dump() + "\n";
            }
        }
        json mods = json::array(), gens = json::array(), code = json::array();
        for (const ModInput& m : in) {
            gens.push_back({m.id, m.generation});  // G2: each mod's generation (DESIGN 3.3)
            if (m.code) {  // G2: a keyed callback's code and inputs (plan_bypass let only fingerprinted ones through)
                const auto fp = code_inputs.find(m.id);
                code.push_back({m.id, fp == code_inputs.end() ? std::string() : fp->second});
            }
            json batches = json::array(), refused = json::array();
            for (const Batch& b : m.batches) batches.push_back(batch_json(b));
            for (const Refusal& x : m.refused)
                refused.push_back({x.mod, x.source, static_cast<int>(x.stage), x.n, x.reason, x.entry, x.registry, x.id, x.field, x.raw});
            const auto v = versions.find(m.id);
            mods.push_back({m.id, v == versions.end() ? std::string() : v->second, batches, refused});
        }
        // review of G2: a keyed stage callback may depend on which mods Kiln.Host loads (a compat callback adds recipes when another mod
        // is installed), and a mod without registry content is no input above: with a keyed callback the whole load order is a part
        json loaded = json::array();
        if (!code.empty())
            for (const auto& [mod, version] : order) loaded.push_back({mod, version});
        return {{"format", plan_cache::kFormat}, {"compose", plan_cache::kComposeVersion}, {"decoder", model::kDecoderVersion},
                {"kiln", env.kiln_version}, {"build", env.build}, {"side", env.side}, {"exe", env.exe_sha256}, {"regmap", regmap_digest(rm)},
                {"verified", rm.verified()}, {"schema", plan_cache::schema_digest(schema)}, {"base", base_id}, {"hooks", sha_hex(hooks)}, {"archive", sha_hex(named)},
                {"inputs", sha_hex(mods.dump())}, {"generations", sha_hex(gens.dump())}, {"code", sha_hex(code.dump())},
                {"order", sha_hex(loaded.dump())}, {"old", old_key}, {"fronts", front_candidates},
                {"declared", decl().digest()}};  // G13: the declarations and their binders' entries (a declared registry's base)
    }
    size_t plan_bytes = 0;  // a hit: its entry's length (plan_touch lists it again in an index that lost it)
    // The kept plan of this key, or none (a miss; a damaged entry is ignored, said, and kept again after this start composes).
    std::optional<plan_cache::Plan> plan_lookup(const std::string& key, const json& parts) {
        const std::string rel = plan_cache::file_of(key);
        const double t0 = ms();
        const auto text = env.read_data(rel);
        if (!text) {
            std::vector<plan_cache::Kept> kept;
            if (const auto idx = env.read_data(plan_cache::kIndex)) kept = plan_cache::read_index(*idx);
            const std::string what = plan_cache::what_differs(parts, kept);
            log(0, "registry: plan cache: no kept plan for this start's inputs" +
                       (what.empty() ? std::string() : " (they differ from the newest kept plan's in " + what + ")") +
                       ": the edits are composed, and the plan is kept for the next start");
            return std::nullopt;
        }
        plan_cache::Plan p;
        std::string why;
        if (!plan_cache::read_entry(*text, key, schema, &p, &why)) {
            log(1, "registry: plan cache: kiln/data/content/registry/" + rel + " is ignored (" + why + "): the edits are composed and the plan kept again");
            return std::nullopt;
        }
        for (const auto& [ref, fo] : p.result.fields)
            if (is_raw_field(ref.field)) {  // never kept (plan_keep): not this Kiln's
                log(1, "registry: plan cache: kiln/data/content/registry/" + rel + " is ignored (it holds a raw member's chain): the edits are composed");
                return std::nullopt;
            }
        log(0, "registry: plan cache: this start's inputs have a kept plan (" + short_hash(key) + ", " + std::to_string(p.result.fields.size()) +
                   " field(s), " + std::to_string((text->size() + 1023) / 1024) + " KiB read and checked in " + ms_text(ms() - t0) +
                   "): the edits are not composed again");
        plan_bytes = text->size();
        return p;
    }
    // Runs fn on the report writer's thread (a plan of thousands of fields is megabytes of JSON), or here without one.
    void off_stage(std::function<void()> fn) {
        if (env.post_plan) env.post_plan(std::move(fn));
        else if (env.post_report) env.post_report(std::move(fn));
        else fn();
    }
    // After a miss: keep this start's plan, then the folder's newest kKeep plans within kMaxBytes (index.json; other files go).
    void plan_keep(const std::string& key, const json& parts, plan_cache::Plan plan) {
        for (const auto& [ref, fo] : plan.result.fields)
            if (is_raw_field(ref.field)) return log(0, "registry: plan cache: this start's plan is not kept (a raw member's chain: " + ref.text() + ")");
        auto p = std::make_shared<plan_cache::Plan>(std::move(plan));
        off_stage([key, parts, p, read = env.read_data, write = env.write_data, list = env.list_data, remove = env.remove_data, lg = env.log] {
            auto say = [&](int level, const std::string& line) {
                if (lg) lg(level, line);
            };
            std::string text;
            try {
                text = plan_cache::entry_text(key, parts, *p);
            } catch (const std::exception& e) {
                return say(0, std::string("registry: plan cache: this start's plan is not kept (") + e.what() + ")");
            }
            if (text.size() > plan_cache::kMaxBytes / 2)
                return say(0, "registry: plan cache: this start's plan is not kept (" + std::to_string(text.size() >> 20) + " MiB, over the cache's limit for one plan)");
            if (!write(plan_cache::file_of(key), text)) return say(1, "registry: plan cache: this start's plan could not be written");
            std::vector<plan_cache::Kept> kept, now;
            std::vector<std::string> gone;
            if (const auto idx = read(plan_cache::kIndex)) kept = plan_cache::read_index(*idx);
            plan_cache::keep(kept, {key, parts, text.size()}, &now, &gone);
            if (!write(plan_cache::kIndex, plan_cache::index_text(now))) say(1, "registry: plan cache: kiln/data/content/registry/plan-cache/index.json could not be written");
            std::set<std::string> names{"index.json"};
            for (const plan_cache::Kept& k : now) names.insert(plan_cache::file_of(k.key).substr(std::strlen(plan_cache::kDir) + 1));
            size_t removed = 0;
            if (remove) {
                for (const std::string& g : gone) removed += remove(plan_cache::file_of(g));
                if (list)  // what no index names (a damaged index, another Kiln's plans)
                    for (const Env::DataEntry& f : list(plan_cache::kDir))
                        if (!names.count(f.name)) removed += remove(std::string(plan_cache::kDir) + "/" + f.name);
            }
            say(0, "registry: plan cache: kept this start's plan " + short_hash(key) + " (" + std::to_string((text.size() + 1023) / 1024) + " KiB; " +
                       std::to_string(now.size()) + " plan(s) kept" + (removed ? ", " + std::to_string(removed) + " removed" : std::string()) + ")");
        });
    }
    // After a hit: the plan is the newest again (it is kept longest). An index that lost it (damaged, removed, another tool's)
    // lists it again, so the next start that keeps a plan does not take its file for a stray one (review-p3x).
    void plan_touch(const std::string& key, const json& parts, size_t bytes) {
        off_stage([key, parts, bytes, read = env.read_data, write = env.write_data] {
            const auto idx = read(plan_cache::kIndex);
            std::vector<plan_cache::Kept> kept = idx ? plan_cache::read_index(*idx) : std::vector<plan_cache::Kept>{}, now;
            std::vector<std::string> gone;
            const auto it = std::find_if(kept.begin(), kept.end(), [&](const plan_cache::Kept& k) { return k.key == key; });
            if (it != kept.end() && it == kept.begin()) return;
            plan_cache::keep(kept, it != kept.end() ? *it : plan_cache::Kept{key, parts, bytes}, &now, &gone);
            write(plan_cache::kIndex, plan_cache::index_text(now));
        });
    }

    uint32_t game_text_reason(const std::string& name, std::string* why, bool for_plan = false) const {
        if (!env.game_text_support)
            return *why = "no record text backend", KILN_CAP_REASON_SERVICE_MISSING;
        const bool supported = is_game_text_registry(name);
        const auto reason = env.game_text_support(name, why);
        // A dedicated server has no presentation hook. Its contribution to the join comparison
        // still needs the same entry mapping proof. A read-only layout carry never grants writes.
        if (reason != KILN_CAP_REASON_NONE && !(for_plan && reason == KILN_CAP_REASON_WRONG_SIDE && env.side == "server" && supported))
            return reason;
        if (!supported)
            return *why = "no record text backend for " + name, KILN_CAP_REASON_SERVICE_OLDER;
        // A lore note's texts answer its own loca tags through the text lookup: no game memory is written, so there is no
        // record layout to have verified (the notes themselves are read by name through the game's reflection).
        if (name == "lore") return reason;
        if (!rm.verified() || rm.exe_sha256 != env.exe_sha256 || rm.build.exe_sha256 != rm.exe_sha256 ||
            rm.build.side != env.side || rm.side != env.side || rm.common_digest.empty() ||
            map::record_rank(rm.build, rm.common_digest, true) < 2)
            return *why = "unverified regmap record for this game build", KILN_CAP_REASON_POLICY;
        auto check_layout = [&](const std::string& type_name, const char* what) -> bool {
            const auto live = text_layouts.find(type_name);
            const auto layout = rm.build.layouts.find(type_name);
            if (live == text_layouts.end() || !live->second || layout == rm.build.layouts.end() || layout->second != live->second) {
                *why = std::string("this build's ") + what + " layout is missing or differs from the verified mapping";
                return false;
            }
            return true;
        };
        const auto it = rm.registries.find(name);
        if (it == rm.registries.end()) return *why = "missing " + name + " identity map", KILN_CAP_REASON_SYMBOL_MISSING;
        const auto& src = it->second.entries;
        if (src.side != "both" && src.side != env.side)
            return *why = "unverified " + name + " identity mapping", KILN_CAP_REASON_SYMBOL_MISSING;
        if (name == "items") {
            if (!check_layout("keen::ItemInfo", "item")) return KILN_CAP_REASON_POLICY;
            if (src.kind != map::EntryKind::Resource || src.resource_type != "keen::ItemInfo" || src.id != "itemId" ||
                src.guid != "objectId" || src.name != "debugName")
                return *why = "unverified item identity mapping", KILN_CAP_REASON_SYMBOL_MISSING;
        } else if (name == "perks") {
            if (!check_layout("keen::Perk", "perk")) return KILN_CAP_REASON_POLICY;
            if (src.kind != map::EntryKind::Resource || src.resource_type != "keen::Perk" || !src.id.empty() ||
                !src.guid.empty() || src.name != "debugName")
                return *why = "unverified perk identity mapping", KILN_CAP_REASON_SYMBOL_MISSING;
        } else if (name == "buffs") {
            if (!check_layout("keen::BuffType", "buff")) return KILN_CAP_REASON_POLICY;
            if (!check_layout("keen::BuffTypeCollectionResource", "buff collection")) return KILN_CAP_REASON_POLICY;
            if (src.kind != map::EntryKind::Array || src.resource_type != "keen::BuffTypeCollectionResource" ||
                src.array != "buffs" || src.id != "buffTypeId" || !src.guid.empty())
                return *why = "unverified buff identity mapping", KILN_CAP_REASON_SYMBOL_MISSING;
        }
        return reason;
    }

    void report_caps() {
        if (!env.report_cap) return;
        const bool verified_build = rm.verified();  // a record of another regmap/common enables nothing (review3 S4)
        // refused: a field an edit is refused for, "<registry>.<field>", and its own reason when one is recorded, which stands in
        // for the general words (both would say the same thing twice)
        auto publish = [&](const std::string& name, CapCoverage coverage, const std::string& detail, const std::string& refused = {},
                           const std::string& why = {}) {
            const char* status = "unmapped on this game build";
            uint32_t reason = KILN_CAP_REASON_SYMBOL_MISSING;
            switch (coverage) {
                case CapCoverage::WrongSide:
                    status = "wrong side";
                    reason = KILN_CAP_REASON_WRONG_SIDE;
                    break;
                case CapCoverage::Unmapped:
                    break;
                case CapCoverage::Unverified:
                    status = verified_build ? "unverified mapping on this game build" : "unverified regmap record for this game build";
                    if (!verified_build) reason = KILN_CAP_REASON_POLICY;
                    break;
                case CapCoverage::Verified:
                    status = "mapped and verified";
                    reason = KILN_CAP_REASON_NONE;
                    break;
                case CapCoverage::NotRead:
                    status = "no game code reads it on this game build, so an edit would change nothing";
                    reason = KILN_CAP_REASON_NOT_APPLICABLE;
                    break;
            }
            const uint32_t state = reason == KILN_CAP_REASON_NONE ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE;
            // kiln.caps cuts a long text at its end: the field and the reason come first
            const std::string text = refused.empty() ? std::string(status) : refused + ": " + (why.empty() ? std::string(status) : why) + "; edits stay refused";
            const KilnResult rc = env.report_cap(name, state, reason, text + "; " + detail);
            if (rc != KILN_OK) log(1, "registry: capability " + name + " could not be reported (rc " + std::to_string(rc) + ")");
        };
        for (const auto& reg : gen::kRegistries) {
            const std::string prefix = std::string("registry.") + reg.name;
            if (!reg.count) {  // texts alone (lore): no field to prove on a build, so the registry is there on either side
                const KilnResult rc = env.report_cap(prefix, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE,
                                                     "no fields: its entries have a name and a description alone (" + prefix + ".game_texts)");
                if (rc != KILN_OK) log(1, "registry: capability " + prefix + " could not be reported (rc " + std::to_string(rc) + ")");
                continue;
            }
            CapCoverage best = CapCoverage::WrongSide;
            size_t verified_fields = 0, here_fields = 0, not_read_fields = 0;
            for (size_t i = reg.first; i < reg.first + reg.count; ++i) {
                const auto& f = gen::kFields[i];
                std::string detail = std::string("applies: ") + applies_word(schema_detail::applies_of(f.applies));
                // a raw map (dev.32 R2d, the raw tier): its mapping is proven like any field's, never what a key means (review)
                if (f.raw) detail += "; raw: what a key means is not proven";
                CapCoverage coverage = CapCoverage::WrongSide;
                std::string refused, why;
                const char* side = only_side(f.side);
                if (side && env.side != side) {
                    detail += std::string("; ") + side + " only";
                } else {
                    std::string edit_reason;
                    const auto mapping = rm.mapping(reg.name, f.path, &edit_reason);
                    coverage = mapping == map::Mapping::Mapped ? CapCoverage::Verified :
                               mapping == map::Mapping::Unproven ? CapCoverage::Unverified : CapCoverage::Unmapped;
                    // The evidence includes private layout details. Only report the conclusion.
                    if (mapping == map::Mapping::Unproven && rm.side == env.side && rm.exe_sha256 == env.exe_sha256 &&
                        rm.not_read_here(reg.name, f.path, nullptr))
                        coverage = CapCoverage::NotRead;
                    if (mapping != map::Mapping::Mapped) refused = std::string(reg.name) + "." + f.path, why = rm.row_reason(reg.name, f.path);
                    else if (rm.field_never_read(reg.name, f.path)) {
                        if (std::string(reg.name) == "fog" &&
                            (std::string(f.path) == "height.density" || std::string(f.path) == "height.extinction"))
                            detail += "; resource value overwritten each frame by weather (live fog applies WorldLoad and live edits)";
                        else
                            detail += "; not read by this game build (edits are taken and logged once)";
                    }
                    ++here_fields;
                }
                if (coverage == CapCoverage::Verified) ++verified_fields;
                if (coverage == CapCoverage::NotRead) ++not_read_fields;
                else best = std::max(best, coverage);
                publish(field_cap_name(prefix, f.path), coverage, detail, refused, why);
            }
            // a mixed registry keeps its other fields' reason: not-applicable only when no field here could be read at all
            if (verified_fields == 0 && not_read_fields > 0 && not_read_fields == here_fields) best = CapCoverage::NotRead;
            publish(prefix, best, std::to_string(verified_fields) + " of " + std::to_string(reg.count) + " fields verified on this side" +
                                      (not_read_fields ? "; " + std::to_string(not_read_fields) + " never read on this build" : std::string()));
        }
        if (env.entry_support) for (const auto& [name, spec] : schema.registries) {
            if (declared::is_declared_name(name)) continue;  // G13: a declared registry's entries are Kiln-held (no game entry backend)
            for (const bool add : {true, false}) {
                if (add ? !spec.add : !spec.remove) continue;
                std::string reason;
                bool available = env.entry_support(name, add, &reason);
                if (available && !add && name == "items") {
                    for (const char* field : {"entries[].chance", "entries[].weight"})
                        if (rm.mapping("drops", field, &reason) != map::Mapping::Mapped) { available = false; reason = "drop tables not proven on this build"; break; }
                    if (available) for (const char* field : {"inputs", "outputs", "inputs[].item", "outputs[].item"})
                        if (rm.mapping("recipes", field, &reason) != map::Mapping::Mapped) { available = false; reason = "recipe dependencies not proven on this build"; break; }
                }
                const std::string capability = "registry." + name + (add ? ".add" : ".remove");
                env.report_cap(capability, available ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                    available ? KILN_CAP_REASON_NONE : KILN_CAP_REASON_POLICY,
                    "GameStart only; " + (available ? std::string("entry backend ready") : reason));
            }
        }
        // 0.2.0-dev.33.3 F / 33.30 lore: one game entry's own name and description ("gameTexts" by exact id)
        if (env.game_text_support) for (const auto& [name, spec] : schema.registries) {
            if (spec.texts.empty() || declared::is_declared_name(name)) continue;
            std::string why;
            const uint32_t reason = game_text_reason(name, &why);
            const bool available = reason == KILN_CAP_REASON_NONE;
            const bool is_lore = name == "lore";
            const std::string prefix = is_lore ? "GameStart or live; " : "GameStart only; ";
            const std::string ok_detail = is_lore
                ? std::string("a lore note's title and body answer the game's own text lookup for that note")
                : std::string("one game entry's own texts: its record gets a text tag of its own on this client, the entries sharing the game's tag keep theirs");
            env.report_cap("registry." + name + ".game_texts", available ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE, reason,
                           prefix + (available ? ok_detail : why));
        }
    }
};

Runner::Runner(Env env) : d_(std::make_unique<Impl>()) {
    d_->env = std::move(env);
    if (d_->env.schema) d_->schema = *d_->env.schema;
    d_->republish_gate->runner = this;
}
Runner::~Runner() {
    if (d_ && d_->republish_gate) {
        std::unique_lock lk(d_->republish_gate->mu);
        d_->republish_gate->runner = nullptr;
        d_->republish_gate->cv.wait(lk, [&] { return d_->republish_gate->active == 0; });
    }
}

uint8_t Runner::generation_of(const std::string& mod) {
    {
        std::lock_guard lk(d_->mu);
        if (!d_->order_set && d_->env.folder_generations && d_->generations.empty()) d_->generations = d_->env.folder_generations();
        if (const auto it = d_->generations.find(mod); it != d_->generations.end()) return it->second;
    }
    return d_->env.generation_of ? (d_->env.generation_of(mod) ? 1 : 0) : 0;
}

KilnResult Runner::set_order(const std::string& order_json) {
    const json j = json::parse(order_json, nullptr, false);
    if (!j.is_array()) return KILN_ERR_INVALID_ARGUMENT;
    std::vector<std::pair<std::string, std::string>> order;
    std::map<std::string, std::string> sides;
    std::map<std::string, uint8_t> generations;
    std::map<std::string, std::string> code_inputs;
    std::set<std::string> seen;
    bool users = false, readers = false;
    std::vector<std::string> advanced;  // "views": "advanced": the mod reads only advanced views (TM2, owner): nothing to prepare
    for (const auto& row : j) {
        if (!row.is_object() || !row.contains("mod") || !row["mod"].is_string()) return KILN_ERR_INVALID_ARGUMENT;
        const std::string mod = row["mod"].get<std::string>();
        if (!seen.insert(mod).second) return KILN_ERR_INVALID_ARGUMENT;
        order.emplace_back(mod, row.contains("version") && row["version"].is_string() ? row["version"].get<std::string>() : std::string());
        if (row.contains("side") && row["side"].is_string()) sides[mod] = row["side"].get<std::string>();
        users |= row.contains("registry") && row["registry"].is_boolean() && row["registry"].get<bool>();
        // the Gate (DESIGN 3.3): Kiln.Host's generation of the mod; 0, absent or anything else: generation 0
        if (const auto g = row.find("gate"); g != row.end() && g->is_number_integer() && g->get<int64_t>() == 1) generations[mod] = 1;
        // start speed (G2): Kiln.Host's fingerprint of the mod's code and inputs (a SHA-256 in hex); anything else: none
        if (const auto f = row.find("inputs"); f != row.end() && f->is_string() && f->get<std::string>().size() == 64 &&
                                                f->get<std::string>().find_first_not_of("0123456789abcdef") == std::string::npos)
            code_inputs[mod] = f->get<std::string>();
        readers |= row.contains("views") && row["views"].is_boolean() && row["views"].get<bool>();
        if (row.contains("views") && row["views"] == "advanced") advanced.push_back(mod);
    }
    std::lock_guard lk(d_->mu);
    if (phase_.load() != Phase::None) return KILN_ERR_UNAVAILABLE;
    d_->order = std::move(order);
    d_->sides = std::move(sides);
    d_->generations = std::move(generations);
    d_->code_inputs = std::move(code_inputs);
    d_->order_set = true;
    d_->registry_users = users;
    d_->view_readers = readers;
    d_->view_catalog = readers || !advanced.empty();
    if (!advanced.empty()) {
        std::string names;
        for (const std::string& m : advanced) names += (names.empty() ? "" : ", ") + m;
        d_->log(0, "registry: " + names + " read" + (advanced.size() == 1 ? "s" : "") +
                       " advanced registry views only (kiln.mod.json \"views\": \"advanced\"): the start prepares no registry values for " +
                       (advanced.size() == 1 ? "it" : "them"));
    }
    return KILN_OK;
}

void Runner::warm() {
    Impl& d = *d_;
    if (!d.env.post_work || !d.env.prepare_live) return;
    if (phase_.load(std::memory_order_acquire) < Phase::Start || d.full_live_atomic.load(std::memory_order_acquire)) return;
    {
        std::lock_guard lk(d.mu);
        // review of J1b: a warm asked for during the live handoff is posted too, its job waiting for the handoff to end; the view
        // service asks once, right after phase start, which is where the handoff runs
        // base3 (J1b x G2): a data-only start's inputs wait for the whole base too (prepare_live composes them over it)
        if (phase_.load(std::memory_order_acquire) < Phase::Start || d.full_live || d.warm_posted || (!d.inputs.empty() && !d.data_only) || !d.lazy_error.empty()) return;
        if (std::chrono::steady_clock::now() < d.warm_retry) return;
        d.warm_posted = true;
        d.sync_preparing_ready();
    }
    // the runner outlives the job: kiln-content.dll's runner is never destroyed (a test joins its worker first)
    d.env.post_work([this] {
        for (;;) {  // the installer copies the runner's maps outside its lock (finish): a preparation then is refused, so wait
            {
                std::lock_guard lk(d_->mu);
                if (!d_->installing_live) break;
            }
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
        }
        const auto t0 = std::chrono::steady_clock::now();
        std::string why;
        const bool ok = prepare_live(nullptr, &why);
        const auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - t0).count();
        if (ok) d_->log(0, "registry: the base was prepared on Kiln's worker for the first registry read (" + std::to_string(ms) + " ms)");
        else {
            bool first_failure = false;
            {
                std::lock_guard lk(d_->mu);
                first_failure = !d_->warm_failed;
                d_->warm_failed = true;
                d_->warm_posted = false;
                d_->warm_retry = std::chrono::steady_clock::now() + std::chrono::seconds(1);
                d_->sync_preparing_ready();
            }
            if (first_failure)
                d_->log(1, "registry: the base could not be prepared ahead of the first registry read (" + why +
                               "); a later world read retries on Kiln's worker; reads off those threads may prepare it");
        }
    });
}

bool Runner::preparing() const {
    if (phase_.load(std::memory_order_acquire) < Phase::Start) return false;
    return d_->preparing_ready.load(std::memory_order_acquire);
}

bool Runner::live_for_read(std::string* why) {
    Impl& d = *d_;
    if (d.full_live_atomic.load(std::memory_order_acquire)) return true;
    if (d.env.post_work && d.env.on_world_thread && d.env.on_world_thread()) {
        warm();  // posts the preparation once; the world's thread never waits for it (nor for prep_mu)
        *why = "the registry's values are being prepared on Kiln's worker";
        return false;
    }
    return prepare_live(nullptr, why);
}

bool Runner::ensure_live_for_read(std::string* why) {
    if (!d_->env.prepare_live) return true;
    return live_for_read(why);
}

KilnResult Runner::set_mode(uint32_t mode) {
    if (mode > 1) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(d_->mu);
    if (phase_.load() != Phase::None) return KILN_ERR_UNAVAILABLE;
    mode_.store(static_cast<Mode>(mode));
    return KILN_OK;
}

KilnResult Runner::subscribe_stage(uint64_t owner, const std::string& mod, StageFn fn, uint64_t* handle) {
    std::string err;
    if (!owner || !fn || !handle || !mod_id_ok(mod, &err)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(d_->mu);
    if (!d_->alive(owner)) return KILN_ERR_REVOKED;
    if (phase_.load() != Phase::None) return KILN_ERR_UNAVAILABLE;
    for (const auto& [h, s] : d_->stage_subs)
        if (s.mod == mod) return KILN_ERR_INVALID_ARGUMENT;
    *handle = d_->next_handle++;
    d_->stage_subs[*handle] = {owner, mod, std::move(fn)};
    return KILN_OK;
}

KilnResult Runner::subscribe_ready(uint64_t owner, ReadyFn fn, uint64_t* handle) {
    if (!owner || !fn || !handle) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(d_->mu);
    if (!d_->alive(owner)) return KILN_ERR_REVOKED;
    *handle = d_->next_handle++;
    d_->ready_subs[*handle] = {owner, std::move(fn)};
    return KILN_OK;
}

KilnResult Runner::unsubscribe(uint64_t handle) {
    std::lock_guard lk(d_->mu);
    if (d_->stage_subs.erase(handle) || d_->ready_subs.erase(handle)) return KILN_OK;
    return KILN_ERR_NOT_FOUND;
}

void Runner::owner_gone(uint64_t owner) {
    if (!owner) return;
    {
        std::lock_guard lk(d_->mu);
        d_->gone.insert(owner);
        for (auto it = d_->stage_subs.begin(); it != d_->stage_subs.end();)
            it = it->second.owner == owner ? d_->stage_subs.erase(it) : std::next(it);
        for (auto it = d_->ready_subs.begin(); it != d_->ready_subs.end();)
            it = it->second.owner == owner ? d_->ready_subs.erase(it) : std::next(it);
        for (auto it = d_->queued.begin(); it != d_->queued.end();) {
            size_t batches = 0, edits = 0;
            Stage stage = Stage::Alter;
            std::erase_if(it->second, [&](const Impl::Queued& q) {
                if (q.owner != owner) return false;
                if (!batches) stage = q.batch.stage;
                ++batches; edits += q.batch.edits.size() + q.refused.size();
                return true;
            });
            d_->revoked_queue(it->first, owner, batches, edits, stage);
            it = it->second.empty() ? d_->queued.erase(it) : std::next(it);
        }
    }
    if (d_->env.owner_gone) d_->env.owner_gone(owner); // never call out while holding the runner lock
}

bool Runner::early_number(const FieldRef& field, int64_t game, std::vector<Env::DataFile> files,
                          const std::function<bool(const std::string& mod)>& excluded, int64_t* out, std::vector<std::string>* mods,
                          const EarlyFolders* folders, std::string* blocked) {
    Impl& d = *d_;
    std::vector<std::pair<std::string, std::string>> order;
    bool host_order = false;
    std::map<std::string, std::vector<Batch>> submitted;
    std::map<std::string, std::string> sides;
    std::map<std::string, uint8_t> generations;
    {
        std::lock_guard lk(d.mu);
        if (phase_.load() != Phase::None) return false;
        order = d.order, host_order = d.order_set;
        sides = d.sides;
        generations = d.generations;
        for (const auto& [mod, qs] : d.queued)
            for (const Impl::Queued& q : qs)
                if (d.alive(q.owner)) submitted[mod].push_back(q.batch);
    }
    if (files.empty() && submitted.empty()) return false;
    if (!host_order && folders) {
        order = folders->order;
        generations = folders->generations;
    } else if (!host_order && d.env.folders) order = d.env.folders();
    std::set<std::string> loaded;
    for (const auto& [m, v] : order) loaded.insert(m);
    const auto here = [&](const std::string& side) { return side.empty() || side == "both" || side == d.env.side; };
    std::map<std::string, ModInput> by_mod;  // each mod's files, then what its code submitted, as run() takes them
    for (Env::DataFile& f : files)
        if (here(f.side) && d.not_here(f, loaded, host_order).empty())
            for (Batch& b : f.batches) by_mod[f.mod].batches.push_back(std::move(b));
    for (auto& [mod, batches] : submitted)
        for (Batch& b : batches) by_mod[mod].batches.push_back(std::move(b));
    std::vector<std::string> named;
    for (const auto& [m, v] : order)
        if (by_mod.count(m)) named.push_back(m);
    for (const auto& [m, in] : by_mod)
        if (!loaded.count(m)) named.push_back(m);
    std::vector<ModInput> inputs;
    for (const std::string& m : named) {
        ModInput& in = by_mod[m];
        for (Batch& b : in.batches)
            std::erase_if(b.edits, [&](const Edit& e) { return e.registry != field.registry || e.field != field.field || e.entry != EntryOp::None; });
        std::erase_if(in.batches, [](const Batch& b) { return b.edits.empty(); });
        if (in.batches.empty() || !here(sides[m]) || (host_order && !loaded.count(m)) || (excluded && excluded(m))) continue;
        in.id = m;
        if (const auto it = generations.find(m); it != generations.end()) in.generation = it->second;
        else if (!folders) in.generation = generation_of(m);
        inputs.push_back(std::move(in));
    }
    if (inputs.empty()) return false;
    BaseModel base;
    base.registries[field.registry].push_back({field.id, {{field.field, Value::integer(game)}}});
    const Result r = compose(d.schema, base, {}, inputs);
    const auto it = r.fields.find(field);
    if (it == r.fields.end() || !it->second.result.numeric()) return false;
    // This path runs before run() checks the build record. A signature match alone cannot enable an unproven row.
    if (it->second.result.as_double() != game) {
        std::lock_guard lk(d.mu);
        std::string why;
        if (!d.load_regmap() || d.rm.mapping(field.registry, field.field, &why) != map::Mapping::Mapped) {
            if (why.empty()) why = "the registry map for this build could not be read";
            if (blocked) *blocked = why;
            else d.log(1, "registry: limits.sceneViews: " + why);
            return false;
        }
    }
    *out = static_cast<int64_t>(it->second.result.as_double());
    for (const ChainRow& row : it->second.chain)
        if (!row.mod.empty() && std::find(mods->begin(), mods->end(), row.mod) == mods->end()) mods->push_back(row.mod);
    return true;
}

void Runner::notify_ready(const std::vector<uint64_t>& handles, Phase phase, uint64_t generation) {
    for (const uint64_t h : handles) {
        ReadyFn fn;
        {
            std::lock_guard lk(d_->mu);
            const auto it = d_->ready_subs.find(h);
            if (it == d_->ready_subs.end()) continue;  // removed by an earlier callback in this same snapshot
            if (!d_->alive(it->second.owner)) {
                d_->ready_subs.erase(it);
                continue;
            }
            fn = it->second.fn;  // dispatch starts here; revoke/unsubscribe do not wait for an in-flight callback
        }
        if (fn(phase, generation)) continue;
        {
            std::lock_guard lk(d_->mu);
            d_->ready_subs.erase(h);
        }
        d_->log(2, "registry: a ready callback faulted and was removed");
    }
}

bool Runner::on_stage_thread() const {
    return d_->stage_thread_set_atomic.load(std::memory_order_acquire) && d_->stage_thread == std::this_thread::get_id();
}

KilnResult Runner::submit(uint64_t owner, const std::string& owner_mod, const std::string& ir, uint32_t* accepted, uint32_t* refused_n, std::string* report) {
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    Batch b;
    std::vector<Refusal> refused;
    std::string err;
    auto say = [&](KilnResult rc) {
        if (accepted) *accepted = static_cast<uint32_t>(b.edits.size());
        if (refused_n) *refused_n = static_cast<uint32_t>(refusal_count(refused));
        if (report) {
            json r = {{"accepted", b.edits.size()}, {"refused", json::array()}};
            for (const Refusal& x : refused) {
                const char* key = client_only_skip(x) ? "skipped" : "refused";
                if (!r.contains(key)) r[key] = json::array();
                r[key].push_back({{"n", x.n}, {"reason", x.reason}});
            }
            if (!err.empty()) r["error"] = err;
            *report = r.dump();
        }
        return rc;
    };
    {
        std::lock_guard lk(d_->mu);
        if (!d_->alive(owner)) {
            err = "the caller's owner is revoked: the batch is refused";
            return say(KILN_ERR_REVOKED);
        }
        if (phase_.load(std::memory_order_acquire) < Phase::Start) d_->merge_declared();  // G13: a batch may name a declared registry
        if (!parse_batch(ir, d_->schema, &b, &refused, &err)) return say(KILN_ERR_INVALID_ARGUMENT);
    }
    if (owner_mod.empty()) {  // review finding 8: Kiln binds every batch to its owner's mod; an owner it cannot bind has none
        err = "the caller's owner has no mod Kiln can bind it to (revoked, or not a mod's owner): the batch is refused";
        b.edits.clear();
        return say(KILN_ERR_INVALID_ARGUMENT);
    }
    if (lc(b.mod) != lc(owner_mod)) {
        err = "the batch names mod " + b.mod + ", not the caller's own mod " + owner_mod;
        b.edits.clear();
        return say(KILN_ERR_INVALID_ARGUMENT);
    }
    // one call's edits per registry against its cap (schema editsPerCall): over it, the batch is refused whole with a row per
    // registry it names (owner 2026-11-26: refused loudly, never cut)
    if (auto over = refuse_over_cap(b, refused, d_->schema); !over.empty()) {
        d_->log(1, "registry: " + b.mod + ": " + over.front().reason);
        b.edits.clear();
        refused = std::move(over);
    }
    std::lock_guard lk(d_->mu);
    if (!d_->alive(owner)) {
        err = "the caller's owner is revoked: the batch is refused";
        b.edits.clear();
        return say(KILN_ERR_REVOKED);
    }
    for (auto& edit : b.edits) if (edit.game_texts) edit.text_owner = owner;
    const Phase ph = phase_.load();
    if (ph == Phase::None) {
        if (b.source.empty()) b.source = "code:" + b.mod;
        d_->queued[b.mod].push_back({owner, b, refused});
        return say(KILN_OK);
    }
    if (ph == Phase::Start || ph == Phase::WorldLoad) {
        err = "the stage is over: a change now is a live change";
        b.edits.clear();
        return say(KILN_ERR_UNAVAILABLE);
    }
    if (!(d_->stage_thread_set && d_->stage_thread == std::this_thread::get_id())) {
        err = "during the stage a batch is taken only on the stage thread";
        b.edits.clear();
        return say(KILN_ERR_WRONG_THREAD);
    }
    if (!d_->turn || d_->turn->mod != b.mod) {
        err = "during the stage a batch is taken only inside the stage callback of its mod";
        b.edits.clear();
        return say(d_->turn ? KILN_ERR_INVALID_ARGUMENT : KILN_ERR_UNAVAILABLE);
    }
    if (b.stage != d_->turn->stage) {
        err = std::string("the running stage is ") + stage_name(d_->turn->stage) + ", the batch's " + stage_name(b.stage);
        b.edits.clear();
        return say(KILN_ERR_INVALID_ARGUMENT);
    }
    refuse_unmapped(d_->rm, d_->schema, &b, &refused, d_->env.entry_support);
    Batch* out = d_->turn->out;
    if (out->source.empty()) out->source = "code:" + b.mod;
    std::map<uint32_t, uint32_t> renumbered;  // the batch's edit numbers -> the turn's
    for (Edit& e : b.edits) {
        renumbered[e.n] = static_cast<uint32_t>(out->edits.size());
        e.n = static_cast<uint32_t>(out->edits.size());
        out->edits.push_back(e);
    }
    // review: the schemas' id migrations of this batch ("#<n>: ...") go with its edits into the turn (registry.json "migrated")
    for (const std::string& note : b.migrated) {
        const size_t colon = note.find(": ");
        uint32_t n = 0;
        const bool numbered = note.size() > 1 && note[0] == '#' && colon != std::string::npos &&
                              std::from_chars(note.data() + 1, note.data() + colon, n).ec == std::errc{};
        const auto it = numbered ? renumbered.find(n) : renumbered.end();
        if (it != renumbered.end()) out->migrated.push_back("#" + std::to_string(it->second) + note.substr(colon));  // a refused edit's: not in the turn
    }
    d_->pre_refused.insert(d_->pre_refused.end(), refused.begin(), refused.end());
    return say(KILN_OK);
}

std::vector<BootResource> Runner::run(const OldWritesFn& old_fn) { return run(old_fn, {}, {}); }

std::vector<BootResource> Runner::run(const OldWritesFn& old_fn, const std::vector<std::pair<KilnAssetKey, std::string>>& freeze) {
    return run(old_fn, freeze, {});
}

std::vector<BootResource> Runner::run(const OldWritesFn& old_fn, const std::vector<std::pair<KilnAssetKey, std::string>>& freeze,
                                      const std::vector<std::pair<std::string, std::string>>& fronts, const std::string& old_key) {
    Impl& d = *d_;
    using GuardKind = saves::GuardKind;
    auto enable_guard = [&](GuardKind kind, std::string* why) {
        const auto& guard = kind == GuardKind::Level ? d.env.level_guard : d.env.stack_guard;
        return guard && guard(why);
    };
    std::vector<ModInput> inputs;
    const double t_start = d.ms();
    double t_mark = t_start;
    auto lap = [&](double* into) {
        const double now = d.ms();
        *into = now - t_mark;
        t_mark = now;
    };
    {
        std::lock_guard lk(d.mu);
        if (phase_.load() != Phase::None) return {};
        d.times = {};
        d.times.start = t_start;
        d.front_candidates = old_fn ? fronts : std::vector<std::pair<std::string, std::string>>{};
        d.stage_thread = std::this_thread::get_id();
        d.stage_thread_set = true;
        d.stage_thread_set_atomic.store(true, std::memory_order_release);
        phase_.store(Phase::Add, std::memory_order_release);
        d.merge_declared();  // G13: declared registries are the stage's registries too
        d.load_regmap();
    }
    // Read the running layouts once, outside the stage lock. The recorded layouts are only a claim.
    d.text_layouts.clear();
    if (d.env.game_text_layout) {
        for (const char* t : {"keen::ItemInfo", "keen::Perk", "keen::BuffType", "keen::BuffTypeCollectionResource"})
            d.text_layouts[t] = d.env.game_text_layout(t);
    }
    // Reports can invoke capability subscribers synchronously, so keep the stage mutex out of the call.
    d.report_caps();
    if (mode_.load() == Mode::OnBoot)
        d.log(1, "registry: stage mode onBoot was asked (option A); this build runs the stage at resources-ready: a kiln-backend start's committed "
                 "view lists no resources and the boot snapshot is older than the start, so the base cannot be read before the entry point yet");
    // the order: Kiln.Host's runtime load order, else the mod folders'
    std::vector<std::pair<std::string, std::string>> order;
    {
        std::lock_guard lk(d.mu);
        order = d.order;
        d.meta.order_source = d.order_set ? "kiln.host" : "folders";
    }
    if (!d.meta.order_source.compare("folders") && d.env.folders) order = d.env.folders();
    if (!d.meta.order_source.compare("folders") && d.env.folder_generations) {
        std::lock_guard lk(d.mu);
        d.generations = d.env.folder_generations();
    }
    std::vector<Env::DataFile> files = d.env.data ? d.env.data(d.schema) : std::vector<Env::DataFile>();
    std::map<std::string, ModInput> by_mod;
    std::map<std::string, std::string> versions;
    std::set<std::string> loaded;
    for (const auto& [m, v] : order) versions[m] = v, loaded.insert(m);
    std::vector<Refusal> skipped;
    {
        std::lock_guard lk(d.mu);
        for (const Env::DataFile& f : files)
            if (!f.side.empty()) d.sides.emplace(f.mod, f.side);  // Kiln.Host's set_order side wins
    }
    for (Env::DataFile& f : files) {
        // review finding 3 (ruling 2026-11-21): only mods Kiln.Host loaded on this side, in its order; the others are skipped
        // and named. With Kiln.Host's order, membership decides alone: on a client it holds side "server" mods when hosted
        // server mods are on, since a hosted world's server runs in this process (recheck N1). Without .NET (the folders'
        // order), a mod for the other side is skipped.
        const std::string why = d.not_here(f, loaded, d.meta.order_source == "kiln.host");
        if (!why.empty()) {
            skipped.push_back({f.mod, f.rel, Stage::Alter, 0, f.rel + ": " + why + "; its registry section was not applied", ""});  // kiln.log: report_log
            continue;
        }
        ModInput& in = by_mod[f.mod];
        in.id = f.mod;
        if (versions[f.mod].empty()) versions[f.mod] = f.version;
        if (!f.error.empty()) {
            in.refused.push_back({f.mod, f.rel, Stage::Alter, 0, f.rel + ": " + f.error + "; nothing of this file's registry section was applied", ""});  // kiln.log: report_log
        }
        for (Batch& b : f.batches) in.batches.push_back(std::move(b));
        in.refused.insert(in.refused.end(), f.refused.begin(), f.refused.end());
    }
    {
        std::lock_guard lk(d.mu);
        // The stage takes the surviving queue here. Already-taken stage edits stay until the next start on revoke.
        for (auto& [mod, qs] : d.queued) {
            for (Impl::Queued& q : qs) {
                if (!d.alive(q.owner)) {
                    d.revoked_queue(mod, q.owner, 1, q.batch.edits.size() + q.refused.size(), q.batch.stage);
                    continue;
                }
                ModInput& in = by_mod[mod];
                in.id = mod;
                in.batches.push_back(std::move(q.batch));
                in.refused.insert(in.refused.end(), q.refused.begin(), q.refused.end());
            }
        }
        d.queued.clear();
        d.pre_refused.insert(d.pre_refused.end(), skipped.begin(), skipped.end());
        for (const auto& [h, s] : d.stage_subs) {
            ModInput& in = by_mod[s.mod];
            in.id = s.mod;
            const std::string mod = s.mod;
            const uint64_t handle = h;
            in.code = [this, mod, handle](Stage st, const View& v, Batch* out) {
                StageFn fn;
                uint64_t owner = 0;
                {
                    std::lock_guard l2(d_->mu);
                    const auto it = d_->stage_subs.find(handle);
                    if (it == d_->stage_subs.end()) return;
                    if (!d_->alive(it->second.owner)) {
                        d_->stage_subs.erase(it);
                        return;
                    }
                    owner = it->second.owner;
                    fn = it->second.fn;
                    d_->turn = Impl::Turn{mod, st, &v, out};
                    out->mod = mod;
                    out->stage = st;
                    phase_.store(st == Stage::Add ? Phase::Add : st == Stage::Alter ? Phase::Alter : Phase::Final);
                }
                const size_t before = out->edits.size();
                const bool clean = fn(st, v);
                std::lock_guard l2(d_->mu);
                d_->turn.reset();
                if (!d_->alive(owner)) {
                    const size_t dropped = out->edits.size() - before;
                    out->edits.resize(before);
                    // As on fault, keep refusal diagnostics: another live owner may have submitted them.
                    d_->stage_subs.erase(handle);
                    d_->pre_refused.push_back({mod, "code:" + mod, st, 0,
                        "the stage callback's owner was revoked; its " + std::to_string(dropped) + " edit(s) of this turn were dropped", ""});
                } else if (!clean) {
                    const size_t dropped = out->edits.size() - before;
                    out->edits.resize(before);
                    d_->stage_subs.erase(handle);
                    d_->pre_refused.push_back({mod, "code:" + mod, st, 0,
                                               "the stage callback faulted; its " + std::to_string(dropped) + " edit(s) of this stage were dropped and it is not called again", ""});
                    d_->log(2, "registry: mod " + mod + "'s stage callback faulted in " + stage_name(st) + ": its edits of that turn are dropped, the callback is removed");
                } else if (!out->edits.empty()) d_->recorded[mod].push_back(*out);
            };
        }
    }
    // the mapping check, then the inputs in the order (mods the order does not name after it, by id)
    std::vector<std::string> named;
    for (const auto& [m, v] : order)
        if (by_mod.count(m)) named.push_back(m);
    std::vector<std::string> rest;
    for (const auto& [m, in] : by_mod)
        if (std::find(named.begin(), named.end(), m) == named.end()) rest.push_back(m);
    if (!rest.empty() && d.meta.order_source == "kiln.host")
        for (const std::string& m : rest) d.log(0, "registry: mod " + m + " is not in Kiln.Host's load order: its edits run after every mod it names");
    named.insert(named.end(), rest.begin(), rest.end());
    for (const std::string& m : named) {
        ModInput in = std::move(by_mod[m]);
        for (Batch& b : in.batches) refuse_unmapped(d.rm, d.schema, &b, &in.refused, d.env.entry_support);
        inputs.push_back(std::move(in));
    }
    // registry-rollback: the plans' index (the last good plan, the plan the last world ran on), and a rollback request that
    // starts this boot on an earlier plan's edits instead of the mods' current ones (kept until it is cleared)
    json rb;                          // registry.json "rollback"; null: none asked
    json from_values = json::object();
    std::vector<ModInput> fallback;   // the mods' current inputs while the plan's are tried
    bool rolled = false;
    if (d.env.read_data) {
        if (const auto t = d.env.read_data("plans/index.json")) {
            const json idx = json::parse(*t, nullptr, false);
            if (idx.is_object()) {
                d.index = idx;
            } else {
                // review: a write cut short or a bad hand edit. Kept for a person to read; the next world's start writes a new
                // index. The highest max stacks worlds started with are unknown now: the stack guard keeps every saved stack whole.
                d.index_unreadable = true;
                if (d.env.write_data) d.env.write_data("plans/index.unreadable.json", *t);
                std::string w;
                const bool guarded = d.env.stack_guard && d.env.stack_guard(&w);
                d.log(1, "registry: kiln/data/content/registry/plans/index.json cannot be read (kept as plans/index.unreadable.json): the last good plan and "
                         "the highest max stack a world started with are not known, so this start has no previous plan; " +
                         std::string(guarded ? "Kiln's stack guard is on, so saved stacks stay whole"
                                             : "Kiln's stack guard is not available here" + (w.empty() ? std::string() : " (" + w + ")") +
                                                   ": a saved stack above an item's max stack loses the rest at its next move"));
                std::string level_why;
                const bool level_guarded = enable_guard(GuardKind::Level, &level_why);
                d.log(1, "registry: the highest item level a world started with is not known: " + std::string(level_guarded ?
                    "Kiln's level guard is on, so saved items keep their level" : "Kiln's level guard is not available here" +
                    (level_why.empty() ? std::string() : " (" + level_why + ")") + ": saved items above the maximum may lose their level"));
            }
        }
        // review: only plan hashes name plans (a hand-edited index is never passed on as registry.json plan.previous)
        for (const char* k : {"good", "world"}) {
            if (!d.index.contains(k)) continue;
            json& row = d.index[k];
            if (!row.is_object() || !row.contains("plan") || !row["plan"].is_string() || !is_hash(row["plan"].get<std::string>())) {
                d.index.erase(k);
                continue;
            }
            if (row.contains("previous") && !(row["previous"].is_string() && is_hash(row["previous"].get<std::string>()))) row["previous"] = nullptr;
        }
        if (const auto req = d.env.read_data("rollback.json")) {
            std::vector<ModInput> plan_inputs;
            std::string why;
            bool usable = false;
            try {
                usable = d.rollback_inputs(*req, loaded, versions, &plan_inputs, &rb, &from_values, &why);
            } catch (const std::exception& e) {
                // review: a member of the request or the plan of another type than Kiln writes (a hand edit) threw from json::value;
                // refused like any unreadable request, never thrown into the boot
                if (!rb.is_object()) rb = {{"plan", nullptr}};
                plan_inputs.clear();
                from_values = json::object();
                why = std::string("the rollback request or its plan cannot be read (") + e.what() + ")";
            }
            if (usable) {
                for (const ModInput& in : plan_inputs)
                    for (const Batch& b : in.batches)
                        if (versions[in.id].empty()) versions[in.id] = b.mod_version;
                json left = json::array();
                for (const ModInput& in : inputs)
                    if (std::none_of(plan_inputs.begin(), plan_inputs.end(), [&](const ModInput& x) { return x.id == in.id; })) left.push_back(in.id);
                rb["leftOut"] = std::move(left);
                fallback = std::move(inputs);
                inputs = std::move(plan_inputs);
                rolled = true;
            } else {
                rb["state"] = "refused";
                rb["reason"] = why + "; this start runs on the mods' current registry edits";
            }
        }
    }
    // the base
    lap(&d.times.inputs);
    std::string why;
    // no mod has registry content: nothing is read (an empty registry.json says so), except once per game build, when the
    // running exe has no id table yet (work-bb 2026-11-21: kilnctl update needs one for every build)
    const std::string ids_rel = "ids-" + d.env.side + "-" + d.env.exe_sha256 + ".json";
    // one lookup, nothing read (proof-2 N7: the table is about 1.9 MB); an env without data_exists reads it as before
    const bool ids_missing = d.env.read_data && d.env.write_data && !d.env.exe_sha256.empty() &&
                             (d.env.data_exists ? !d.env.data_exists(ids_rel) : !d.env.read_data(ids_rel));
    // An index from before level history still names the last world's plan. Keep its known maxima before a removed
    // raising mod leaves no current level edit (and no reason to read the base or enable protection otherwise).
    if (!d.index.contains("levels") && d.index.contains("world") && d.env.read_data) {
        const auto text = d.env.read_data("plans/" + d.index["world"]["plan"].get<std::string>() + ".json");
        const json previous = text ? json::parse(*text, nullptr, false) : json();
        if (previous.is_object() && previous.contains("values") && previous["values"].is_object()) {
            json levels = json::object();
            for (auto it = previous["values"].begin(); it != previous["values"].end(); ++it) {
                FieldRef ref;
                if (it.value().is_number() && field_ref_of(it.key(), &ref) && ref.registry == "items" && ref.field == "levels.max")
                    levels[it.key()] = it.value();
            }
            d.index["levels"] = std::move(levels);
        }
    }
    // the highest max stack a world ever started with, per item (plans/index.json "stacks", never lowered: a save that world
    // wrote can hold such stacks), against this start's value, else the base's: lower, and a save can hold bigger stacks than
    // this start allows (saves.h stackCut)
    json then = d.index.contains("stacks") && d.index["stacks"].is_object() ? d.index["stacks"] : json::object();
    if (d.index.contains("levels") && d.index["levels"].is_object()) then.update(d.index["levels"]);
    bool then_stacks = false, then_levels = false;
    for (auto it = then.begin(); it != then.end(); ++it) {
        FieldRef ref;
        if (!field_ref_of(it.key(), &ref) || ref.registry != "items") continue;
        then_stacks = then_stacks || ref.field == "maxStack";
        then_levels = then_levels || ref.field == "levels.max";
    }
    // effect replay (D6): opted-in packages this start replays go in front of every mod; those that ran are recorded below
    d.plan_replay(&inputs, rolled);
    d.assign_generations(&inputs);    // the Gate: each input composes in its mod's generation (a replayed package: 0)
    d.assign_generations(&fallback);
    const bool replay_record = !d.replay_record.empty();
    // a front-end candidate needs its fields' values and the composition of its rows (OldWrite::front), registry content or not
    const bool want_base = !inputs.empty() || !fallback.empty() || then_stacks || then_levels || !d.front_candidates.empty() || replay_record;
    // A mod whose code uses the registry API or reads registry views (Kiln.Host's set_order flags): decode the stable base here,
    // at resources-ready, before kiln.content writes packs into resident resource pages, rather than at first use (review4 NS1),
    // so no first read decodes on its caller's thread (dev.32 J1b: 7.2 s on the tick in the lab; a worker started at the end of
    // the start decoded during the game's load and the read at content ready still waited 12.2 s for it).
    bool users = false;
    {
        std::lock_guard lk(d.mu);
        users = d.registry_users || d.view_readers;
    }
    const bool eager = want_base || (users && d.env.prepare_live);
    // review-j2: a start whose only registry work is a front-end (no registry content, no stack record, no registry user) reads
    // what its candidates need (below), never the whole base the live back-end's first use needs (need.all): that waits for a
    // first use, as at a start with no registry work, over a source frozen before the boot writers write (first_use below)
    // (merge of J2 and J3: a start that records a package's effect is registry work too, so it is never a front-end-only start)
    const bool fronts_only = !d.front_candidates.empty() && inputs.empty() && fallback.empty() && !then_stacks && !users && !replay_record;
    // start speed (dev.32 round 3, owner 11-27): a start whose registry work is data only (data sections, batches submitted before
    // the stage; no mod whose code uses the registry API, no stage callback, no replayed package's record, not a rollback, no raw
    // member edit, not a build's first start) reads what its edits change: the fields they name and the entries of the
    // registries they select in (model::needs_of). The whole base waits for a first use (a live read or change, a pack reload
    // that names more), over a source that holds the resources the boot writers and the registry's own boot back-end write as
    // they were before any of them wrote (first_use below), as a front-end-only start's does.
    bool callbacks = false;
    {
        std::lock_guard lk(d.mu);
        callbacks = !d.stage_subs.empty();
    }
    // Review of G4 (its lab C: 13.8 s, a whole base decode of 12.8 s, for a pack section beside More Flame Altars' and XHL's boot
    // documents): old boot documents beside the data are no reason for the whole base. Their rows resolve over the model as at any
    // start, the part read holds what they name (needs_of_old, below) and what the front-end candidates need, and the first use
    // composes over the whole base from the resources frozen before any boot writer wrote (first_use below), as a front-end-only
    // start's does.
    const bool data_only_candidate = d.env.prepare_live && eager && !fronts_only && !users && !callbacks && !replay_record && !rolled &&
                                     !ids_missing && (!inputs.empty() || !fallback.empty());
    const bool freeze_old = !eager && d.env.prepare_live && !freeze.empty();
    std::unique_ptr<model::Source> src = !eager && !ids_missing && !freeze_old ? nullptr : d.env.source ? d.env.source(&why) : nullptr;
    if ((!eager || (!want_base && !src)) && d.env.prepare_live) d.lazy_old = old_fn; // production supplies owned document copies
    // Only the once-per-build id ledger: no stable field decode on unused starts (entries only, with the reference tables).
    auto write_id_ledger = [&](model::Source& source) {
        model::Model ids_model(source, d.rm, d.schema);
        ids_model.list_all();
        ids_model.id_table(&d.ids, &d.nums);
        d.env.write_data(ids_rel, ids_model.id_table_json().dump());
        d.log(0, "registry: the id table of this game build (" + d.env.side + " " + d.env.exe_sha256.substr(0, 8) + ") is written to the data folder (" +
                     std::to_string(d.ids.size()) + " entries); no mod has registry content");
        d.log_notes(ids_model);
    };
    bool ledger_written = false;
    if (freeze_old && ids_missing && src) {
        // review4 nit: the ledger reads every resource, and the source kept for the first-use decode would hold them all
        // until then. Write it, let that source go, and freeze the old writers' resources in a fresh one: still before any
        // boot writer of this start writes, so the frozen bytes are the same.
        write_id_ledger(*src);
        ledger_written = true;
        src->release();
        src.reset();
        src = d.env.source ? d.env.source(&why) : nullptr;
    }
    if (freeze_old) {
        for (const auto& [key, type] : freeze) {
            std::string error;
            if (!src || !src->touch(key, type, &error)) {
                d.lazy_error = "the registry's pre-patch base could not be frozen: " + (error.empty() ? why : error);
                d.log(1, "registry: " + d.lazy_error);
                break;
            }
        }
    }
    d.meta.pid = d.env.pid;
    d.meta.kiln = d.env.kiln_version;
    d.meta.regmap = {d.env.side, d.env.exe_sha256, d.rm.has_build ? "regmap/" + d.env.side + "/" + d.env.exe_sha256 + ".json" : "", d.rm.verified()};
    d.meta.base.writer = d.env.writer;
    d.meta.base.archive = d.env.archive;
    BaseModel base;
    std::vector<OldWrite> old;
    // P3x: the plan cache (plan_cache.h). plan_key empty: this start is not keyed (plan_off says why, when it has registry work)
    std::optional<plan_cache::Plan> cached;
    std::string plan_key, plan_off;
    json plan_parts;
    std::vector<OldWrite> plan_old;  // a miss: the old paths' rows as resolved, kept with the plan
    std::vector<std::pair<std::string, Batch>> doc_batches;  // G4: the boot documents of mods built for the Gate, as their edits
    std::unique_ptr<Inventory> inventory;  // before m: the model reads through it
    std::unique_ptr<model::Model> m;
    std::vector<ModInput> named_inputs = inputs;  // the plan's and the mods' current inputs: either may be composed below
    named_inputs.insert(named_inputs.end(), fallback.begin(), fallback.end());
    model::Need need = model::needs_of(d.schema, named_inputs);
    named_inputs.clear();
    if (then_stacks) need.fields["items"].insert("maxStack"), need.registries.insert("items");
    if (then_levels) need.fields["items"].insert("levels.max"), need.registries.insert("items");
    // A level edit is checked against both resulting bounds, including a fixed range's untouched bound.
    if (const auto it = need.fields.find("items"); it != need.fields.end() &&
        (it->second.count("levels.max") || it->second.count("levels.min"))) {
        it->second.insert("levels.min");
        it->second.insert("levels.max");
    }
    // a front-end candidate's resource: every scalar boot field of the registries it is an entry of (its rows' base values), and
    // since G4 every list boot field (a front-end's element, leaf and list writes: More Flame Altars, the base rules, EMBER)
    for (const auto& [id, type] : d.front_candidates)
        for (const auto& [name, rmap] : d.rm.registries) {
            if (!map::holds_type(rmap.entries, type)) continue;
            const RegistrySpec* rs = d.schema.registry(name);
            for (const auto& [fname, row] : rmap.rows)
                if (rs && rs->field(fname) && row.backend == map::Backend::Boot && fname.find("[]") == std::string::npos &&
                    (row.conv == "int" || row.conv == "float" || row.conv == "bool" || row.conv == "time" || row.conv == "enum" || row.conv == "list"))
                    need.fields[name].insert(fname), need.registries.insert(name);
        }
    if (replay_record) need.all = true;  // an opted-in package's effect is read from every field it changed
    const bool data_only = data_only_candidate && need.raw.empty() && !need.all;
    if (d.env.prepare_live && eager && !fronts_only && !data_only) need.all = true;
    if (data_only) d.log(0, "registry: a data-only start: the base read is what its edits change (" + std::to_string(need.registries.size()) +
                            " registr" + (need.registries.size() == 1 ? "y" : "ies") + "); the whole base waits for a first use");
    bool hit = false;
    if (!src && !want_base) {
        if (eager && d.env.prepare_live && !freeze.empty() && d.lazy_error.empty()) {
            // review4 nit (NS1 edge): without a base at the stage the old boot writers' resources were not frozen either; a
            // first-use decode would read their patched bytes as the game's and compose their edits over them again
            d.lazy_error = "the registry's base could not be read at the stage (" + why + "), so the old boot writers' resources "
                           "could not be frozen before they wrote; restart the game to use the registry API";
            d.log(1, "registry: " + d.lazy_error);
        } else if (eager) {
            d.log(1, "registry: the base could not be read at the stage (" + why + "); it is prepared at first use instead");
        }
        d.replay_without_base(&inputs, why);
        d.meta.base.origin = "none";
    } else if (!eager) {
        if (ids_missing && !ledger_written) write_id_ledger(*src);
        if (freeze_old) d.lazy_source = std::move(src);
        else { src->release(); src.reset(); }
        d.meta.base.origin = "none";
    } else if (!src) {
        d.log(2, "registry: the stage has no base to read (" + why + "): nothing of the registry is applied in this start");
        d.replay_without_base(&inputs, why);
        d.record_none();
        std::lock_guard lk(d.mu);
        d.counts.failed = true;
        d.sync_snapshot();
    } else {
        inventory = std::make_unique<Inventory>(*src);
        m = std::make_unique<model::Model>(*inventory, d.rm, d.schema);
        d.meta.base.origin = src->name();
        const std::string family = cache_family(d.env, d.rm, need);
        // review-j2: a front-end-only start's read is a few balance fields: no base cache (a first start of a build lists every
        // registry for the id table, and a cache of that read would have every later start touch all of it to check it)
        std::string identity;  // the plan cache's key part for this base
        std::string base_how = "decoded";
        std::string miss_reason;
        const double t_base_start = d.ms();
        {
            auto decode_guard = d.env.observe_decode ? d.env.observe_decode() : std::shared_ptr<void>{};
            if (need.raw.empty() && !ids_missing && !fronts_only) {
                LiveData cached_base;
                hit = read_base_cache(d.env, family, d.rm, d.schema, need, *src, *inventory, &cached_base, &identity, &base_how, &miss_reason);
                if (hit) {
                    base = std::move(cached_base.base); d.ids = std::move(cached_base.ids);
                    d.nums = std::move(cached_base.nums); d.decoded = std::move(cached_base.decoded);
                }
            } else {
                // Discard any prefetched cache so it does not linger in memory or get consumed later when skipped (e.g. need.raw).
                base_early::global_early_reader().discard();
                miss_reason = !need.raw.empty() ? "raw member edits active"
                              : ids_missing     ? "first start on this game build"
                                                : "front-end only start";
            }
            d.times.base_how = base_how;
            if (!hit) {
                m->fill(need, &base);
                // the id table of this build for kilnctl update: every R1 registry the first time this build starts with Kiln
                const bool want_all = ids_missing;
                if (want_all) m->list_all();
                m->id_table(&d.ids, &d.nums);
                d.decoded = m->decoded();
                // review finding 4 (ruling 2026-11-21 19:11): written once per build, when missing, always with every registry
                if (d.env.write_data && want_all) d.env.write_data(ids_rel, m->id_table_json().dump());
                if (need.raw.empty() && !fronts_only) write_base_cache(d.env, family, *src, *inventory, *m, d.rm, need, base, d.ids, d.nums, d.decoded);
                identity = base_identity(family, src->digest(), inventory->lists());
                if (data_only) prune_partial_caches(d.env, d.rm, family);
                d.log(0, "registry: the base of this start was decoded in full (" + std::to_string(src->keys_read().size()) +
                             " resources, " + ms_text(d.ms() - t_base_start) +
                             (miss_reason.empty() ? ")" : ("; " + miss_reason + ")")));
            }
        }
        d.name_archive(&base, d.ids, m.get());
        d.record_replay(base);
        lap(&d.times.base);
        // the plan cache: a start whose every input matches a kept plan takes its old-path rows and its composition from it
        plan_off = d.plan_bypass(inputs, need, rb.is_object(), replay_record, bool(old_fn), old_key);
        if (plan_off.empty()) {
            plan_parts = d.plan_parts(identity, base, inputs, versions, old_key);
            plan_key = sha_hex(plan_parts.dump());
            cached = d.plan_lookup(plan_key, plan_parts);
        } else if (!inputs.empty()) {
            d.log(0, "registry: plan cache: this start composes its edits (" + plan_off + ")");
        }
        if (cached) {
            old = cached->old;
            // G4 (review): the Gate documents' edits the kept plan's start took into their mods' inputs, placed the same way
            std::map<std::string, size_t> placed;
            for (const auto& [mod, b] : cached->docs) place_document_batch(&inputs, order, mod, b, &placed);
            doc_batches = cached->docs;
        } else if (old_fn) {
            old = old_fn(*m);
            if (const size_t docs = take_document_edits(&old, &inputs, order, d.schema, m.get(), &base, &doc_batches))
                d.log(0, "registry: " + std::to_string(docs) + " boot document(s) of mods built for the Gate are their mods' registry edits");
            if (data_only) top_up(*m, needs_of_old(old), &base);  // review of G4: what the old documents' rows name
        }
        if (!plan_key.empty() && !cached) plan_old = old;
        lap(&d.times.old);
        d.log_notes(*m);
    }
    if (!m) lap(&d.times.base);
    d.personal_docs.clear();
    d.personal_edits.clear();
    for (const OldWrite& w : old)
        if (w.personal && !w.who.empty()) {
            d.personal_docs.insert(w.who);
            if (w.who.size() > w.mod.size() && w.who.compare(0, w.mod.size() + 1, w.mod + "/") == 0)
                d.personal_edits.insert({w.mod, boothook::edits_source(w.who.substr(w.mod.size() + 1))});
        }
    d.decl().base_into(&base);  // G13: the declared registries' entries (the declarations', their binders')
    // compose, then the saves check of restart fields (saves.h; the live back-end checks every live write over the value under
    // it): an edit the saves refuse is taken out before the boot back-end writes anything. A plan a rollback starts on is
    // checked on every field, so it is refused whole rather than per entry at the world's load.
    std::vector<Refusal> save_refused;
    std::map<GuardKind, std::vector<std::string>> plan_guards;  // a plan's live fields, by the protection they need
    auto compose_checked = [&](const std::vector<ModInput>& in, bool plan) {
        save_refused.clear();
        plan_guards.clear();
        Result x = compose(d.schema, base, old, in);
        auto level_value = [&](const FieldRef& ref, const std::string& field) {
            if (const auto it = x.fields.find({"items", ref.id, field}); it != x.fields.end()) return it->second.result;
            if (const auto reg = base.registries.find("items"); reg != base.registries.end())
                for (const auto& entry : reg->second)
                    if (entry.id == ref.id && entry.fields.count(field)) return entry.fields.at(field);
            return Value{};
        };
        std::vector<FieldRef> drop;
        for (const auto& [ref, fo] : x.fields) {
            if (is_raw_field(ref.field) || !has_registry_row(fo)) continue;
            const RegistrySpec* rs = d.schema.registry(ref.registry);
            const FieldSpec* f = rs ? rs->field(ref.field) : nullptr;
            if (ref.registry == "items" && (ref.field == "levels.max" || ref.field == "levels.min")) {
                if (const auto invalid = saves::level_range(level_value(ref, "levels.min"), level_value(ref, "levels.max"))) {
                    for (const auto& row : fo.chain)
                        if (row.kind == WriterKind::Registry)
                            save_refused.push_back({row.mod, row.source, row.stage, row.n, "saves: " + ref.text() + " " + invalid->text, "", ref.registry, ref.id, ref.field});
                    drop.push_back(ref);
                    continue;
                }
            }
            if (!plan && !(f && f->applies == Applies::Restart)) {
                // J3c: a replayed package's own value on a live field is judged here too, against the value under it (the base
                // and Kiln's older paths at the stage): a refusal takes the package out whole (unreplay), as on a restart field,
                // never that field alone at the world's load (which checks the package again, whole: registry_live.cpp). The
                // other mods' edits of the field are judged at the world's load as before.
                std::vector<ChainRow> st;
                for (const ChainRow& c : fo.chain)
                    if (c.kind == WriterKind::Registry && c.stand_in) st.push_back(c);
                if (st.empty() || !f) continue;
                const Value under = saves::before_registry(fo);
                Value written;
                std::string why;
                const ChainRow* refused = nullptr;
                if (!evaluate(st, under, *f, &written, &why, &refused)) {
                    if (refused) save_refused.push_back({refused->mod, refused->source, refused->stage, refused->n,
                                                       ref.text() + ": " + why, "", ref.registry, ref.id, ref.field});
                    continue;
                }
                const auto v = saves::judge(ref.registry, ref.field, under, written);
                if (v && v->decision == saves::Decision::Refuse)
                    for (const ChainRow& c : st)
                        save_refused.push_back({c.mod, c.source, c.stage, c.n, "saves: " + ref.text() + " " + v->text, "", ref.registry, ref.id, ref.field});
                continue;
            }
            const auto v = saves::judge(ref.registry, ref.field, saves::before_registry(fo), fo.result);
            // review: the live back-end asks the guard per entry at the world's load; a plan asks it here, so a missing guard
            // refuses the plan whole rather than some of its entries
            if (v && v->decision == saves::Decision::Guard && plan) plan_guards[v->guard].push_back(ref.text() + " " + v->text.substr(0, v->text.find(':')));
            if (!v || v->decision != saves::Decision::Refuse) continue;
            for (const ChainRow& c : fo.chain)
                if (c.kind == WriterKind::Registry)
                    save_refused.push_back({c.mod, c.source, c.stage, c.n, "saves: " + ref.text() + " " + v->text, "", ref.registry, ref.id, ref.field});
            drop.push_back(ref);
        }
        for (const FieldRef& ref : drop) x.fields.erase(ref);
        return x;
    };
    auto maxima_lowered = [&](const Result& x, GuardKind kind) {
        const std::string field = kind == GuardKind::Level ? "levels.max" : "maxStack";
        std::vector<std::pair<FieldRef, std::pair<Value, Value>>> out;
        for (auto it = then.begin(); it != then.end(); ++it) {
            FieldRef ref;
            if (!field_ref_of(it.key(), &ref) || ref.registry != "items" || ref.field != field || !it.value().is_number()) continue;
            Value now;
            if (const auto f = x.fields.find(ref); f != x.fields.end()) now = f->second.result;
            else if (const auto reg = base.registries.find("items"); reg != base.registries.end())
                for (const BaseModel::Entry& e : reg->second)
                    if (e.id == ref.id && e.fields.count(field)) now = e.fields.at(field);
            const Value top = it.value().is_number_integer() ? Value::integer(it.value().get<int64_t>()) : Value::number(it.value().get<double>());
            if (now.numeric() && now.as_double() < top.as_double()) out.push_back({ref, {top, now}});
        }
        return out;
    };
    // A field's value on this start without the registry's rows (after the older paths' writes; the base's when nothing writes
    // it). None: the entry or field is not in this start's base.
    auto bare = [&](const Result& x, const FieldRef& ref) -> Value {
        if (const auto it = x.fields.find(ref); it != x.fields.end()) return saves::before_registry(it->second);
        if (const auto reg = base.registries.find(ref.registry); reg != base.registries.end())
            for (const BaseModel::Entry& e : reg->second)
                if (e.id == ref.id) {
                    const auto f = e.fields.find(ref.field);
                    return f == e.fields.end() ? Value{} : f->second;
                }
        return Value{};
    };
    Result r;
    // review: every value this start's registry edits give (and every value of another plan's) against that plan's values: one
    // saves::judge verdict per field that changes what saves hold (the plan's value -> this start's)
    auto judge_against = [&](const json& against, const std::function<void(const FieldRef&, const std::string&, const saves::Verdict&)>& each) {
        std::set<std::string> keys;
        for (auto it = against.begin(); it != against.end(); ++it) keys.insert(it.key());
        for (const auto& [ref, fo] : r.fields)
            if (has_registry_row(fo)) keys.insert(ref.text());
        for (const std::string& k : keys) {
            FieldRef ref;
            if (!field_ref_of(k, &ref) || is_raw_field(ref.field)) continue;
            const auto it = r.fields.find(ref);
            const Value was = against.contains(k) ? saves::of_json(against[k]) : bare(r, ref);
            const Value now = it != r.fields.end() && has_registry_row(it->second) ? it->second.result : bare(r, ref);
            if (was.kind == Value::None || now.kind == Value::None) continue;  // not on one of the two (an entry this build lacks)
            if (const auto v = saves::judge(ref.registry, ref.field, was, now)) each(ref, k, *v);
        }
    };
    // the values of a kept plan (plans/<hash>.json "values"); empty: not there
    auto plan_values = [&](const std::string& hash) -> json {
        if (hash.empty() || !d.env.read_data) return json::object();
        const auto t = d.env.read_data("plans/" + hash + ".json");
        const json f = t ? json::parse(*t, nullptr, false) : json();
        return f.is_object() && f.contains("values") && f["values"].is_object() ? f["values"] : json::object();
    };
    // a verdict's text against another plan: "<what changes> against plan <hash12>, <which>: <what it does to saves>" (a refusal's
    // "this edit was not applied" left out: the caller says what happens)
    auto against_text = [](std::string text, const std::string& plan, const std::string& which) {
        if (const size_t cut = text.rfind("; this edit was not applied"); cut != std::string::npos) text.resize(cut);
        const std::string where = " against plan " + short_hash(plan) + ", " + which;
        const size_t colon = text.find(": ");
        return plan.empty() ? text : colon == std::string::npos ? text + where : text.substr(0, colon) + where + text.substr(colon);
    };
    const std::string world_plan = d.index.contains("world") && d.index["world"].is_object() && d.index["world"].contains("plan") &&
                                           d.index["world"]["plan"].is_string() ? d.index["world"]["plan"].get<std::string>() : "";
    if (src && cached) {
        // the kept plan's composition (no replay or rollback reaches here: plan_bypass)
        r = std::move(cached->result);
        save_refused = std::move(cached->save_refused);
        d.times.plan_how = "plan cache";
        // G2: the keyed stage callbacks are not called; the turns they made at the kept plan's start are their edits again (the
        // live back-end's batches, the start's plan, registry.json's order), as if they had made them now
        std::set<std::string> served;
        {
            std::lock_guard lk(d.mu);
            for (auto& [mod, b] : cached->turns) {
                served.insert(mod);
                // A saved plan contains no process handles. Bind a cached turn to this start's callback.
                for (const auto& [handle, sub] : d.stage_subs)
                    if (sub.mod == mod)
                        for (auto& edit : b.edits) if (edit.game_texts) edit.text_owner = sub.owner;
                d.recorded[mod].push_back(std::move(b));
            }
        }
        for (const ModInput& in : inputs)
            if (in.code) served.insert(in.id);
        if (!served.empty()) {
            std::string names;
            for (const std::string& mod : served) names += (names.empty() ? "" : ", ") + mod;
            d.log(0, "registry: plan cache: the stage callbacks of " + names + " (OnRegistry at GameStart) were not called: their code and inputs "
                     "are the kept plan's start's, so the edits they made then are taken");
        }
    } else {
        if (src) r = compose_checked(inputs, rolled);
        // a replayed package is all or nothing: one of its edits refused takes it out, and the stage composes again; so does one
        // below an old boot document's relative change of its field (review-j3)
        if (src && d.unreplay(&inputs, d.replay_drop_lists(r))) r = compose_checked(inputs, rolled);
        if (src && d.unreplay(&inputs, d.replay_over_old(r))) r = compose_checked(inputs, rolled);
        if (src && d.unreplay(&inputs, r.refused)) r = compose_checked(inputs, rolled);
        if (src && d.unreplay(&inputs, save_refused)) r = compose_checked(inputs, rolled);
    }
    std::string guard_why, plan_why;  // plan_why: the whole plan is refused by a check of all of it (not one edit)
    std::vector<saves::SaveNote> rollback_notes;  // registry.json "saves": what the rollback does to saves against that plan
    if (rolled && src && refusal_count(r.refused) == 0 && save_refused.empty()) {
        // review: the plan against the values of the plan it rolls away from (else the last world's): a world ran on those, so
        // its saves can hold them. A Refuse verdict refuses the plan whole; a Guard verdict needs its matching guard here.
        json against = from_values;
        std::string against_plan = rb["from"].is_string() ? rb["from"].get<std::string>() : "";
        if (against.empty()) {
            against_plan = world_plan == rb.value("plan", std::string()) ? std::string() : world_plan;
            against = plan_values(against_plan);
        }
        auto needs_guard = plan_guards;
        std::vector<saves::SaveNote> guard_notes;  // a lower stack or item-level maximum against that plan
        judge_against(against, [&](const FieldRef& ref, const std::string& k, const saves::Verdict& v) {
            const std::string text = against_text(v.text, against_plan, "which it rolls away from");
            if (v.decision == saves::Decision::Guard) {
                needs_guard[v.guard].push_back(k + " " + text.substr(0, text.find(": ")));
                guard_notes.push_back({ref, v.cls, "guard", text});
            }
            if (v.decision == saves::Decision::Refuse && plan_why.empty()) plan_why = "saves: " + k + " " + text;
            if (v.decision == saves::Decision::Warn || v.decision == saves::Decision::Report)
                rollback_notes.push_back({ref, v.cls, saves::decision_name(v.decision), text});
        });
        for (GuardKind kind : {GuardKind::Stack, GuardKind::Level}) {
            const auto lowered = maxima_lowered(r, kind);
            const auto& needs = needs_guard[kind];
            guard_why.clear();
            if (plan_why.empty() && (!lowered.empty() || !needs.empty()) && !enable_guard(kind, &guard_why)) {
                const bool level = kind == GuardKind::Level;
                const std::string what = !lowered.empty() ? "it lowers the " + std::string(level ? "highest item level" : "largest stack") + " of " +
                    std::to_string(lowered.size()) + " item(s) (" + lowered.front().first.text() + " " + lowered.front().second.first.text_of() +
                    " -> " + lowered.front().second.second.text_of() + ") below what a world already started with" : needs.front();
                plan_why = "saves: " + what + ", and Kiln's " + (level ? "level" : "stack") + " guard is not available here" +
                    (guard_why.empty() ? "" : " (" + guard_why + ")") + (level ? ": saved items above it would lose their level" : ": the game would delete the part of a saved stack above it");
            }
            for (const saves::SaveNote& n : guard_notes)
                if ((n.cls == "levelRange") == (kind == GuardKind::Level) &&
                    std::none_of(lowered.begin(), lowered.end(), [&](const auto& l) { return l.first == n.field; })) rollback_notes.push_back(n);
        }
        if (!plan_why.empty()) save_refused.push_back({"", "", Stage::Alter, 0, plan_why, ""});
    }
    if (rolled && (!src || refusal_count(r.refused) != 0 || !save_refused.empty())) {
        // never half-applied: one refused edit of the plan on this start refuses the whole plan
        std::string why = "the stage has no base to read";
        if (src && !plan_why.empty()) {
            why = plan_why;
        } else if (src) {
            std::vector<Refusal> all;
            for (const Refusal& x : r.refused) if (!client_only_skip(x)) all.push_back(x);
            all.insert(all.end(), save_refused.begin(), save_refused.end());
            const Refusal& x = all.front();
            why = "the plan's edit " + x.mod + " " + (x.source.empty() ? std::string("(no source)") : x.source) + " #" + std::to_string(x.n) +
                  " is refused on this start: " + x.reason;
            if (all.size() > 1) why += " (and " + std::to_string(all.size() - 1) + " more)";
        }
        rb["state"] = "refused";
        rb["reason"] = "plan " + short_hash(rb.value("plan", std::string())) + ": " + why + "; nothing of the plan was applied, this start runs on the mods' current registry edits";
        rb.erase("leftOut");
        inputs = std::move(fallback);
        fallback.clear();
        rolled = false;
        if (src) r = compose_checked(inputs, false);
    }
    // a start (or rollback) that gives items a lower max stack than a world already started with: the stack guard keeps the
    // bigger stacks a save holds whole; without it the save loses them at their next move (warned: nothing here can be refused)
    if (src) {
        for (GuardKind kind : {GuardKind::Stack, GuardKind::Level}) {
            const auto lowered = maxima_lowered(r, kind);
            std::string w;
            const bool guarded = !lowered.empty() && enable_guard(kind, &w);
            for (const auto& [ref, vals] : lowered) {
                const std::string a = vals.first.text_of(), b = vals.second.text_of();
                if (kind == GuardKind::Level) {
                    d.stage_notes.push_back({ref, "levelRange", guarded ? "guard" : "warn", guarded ?
                        "a world already started with the highest item level " + a + ", this start gives " + b + ": Kiln's level guard keeps saved items above the new maximum at their level" :
                        "a world already started with the highest item level " + a + ", this start gives " + b + ", and Kiln's level guard is not available here" +
                            (w.empty() ? "" : " (" + w + ")") + ": saved items above it would lose their level"});
                } else {
                    d.stage_notes.push_back({ref, "stackCut", guarded ? "guard" : "warn", guarded ?
                        "a world already started with the largest stack " + a + ", this start gives " + b + ": Kiln's stack guard keeps the bigger stacks a save holds whole" :
                        "a world already started with the largest stack " + a + ", this start gives " + b + ", and Kiln's stack guard is not available here" +
                            (w.empty() ? "" : " (" + w + ")") + ": the game deletes the part of a saved stack above " + b + " at its next move"});
                }
            }
        }
    }
    if (rolled) d.stage_notes.insert(d.stage_notes.end(), rollback_notes.begin(), rollback_notes.end());
    // review: a start (not a rollback) against the plan the last world ran on. A narrower level range or a shorter build-zone
    // list than that world's changes what its saves hold, and nothing can be refused for it (without the edit the value is
    // the game's, narrower still): a warning. The other classes are judged against the value without the registry, as above,
    // and (review-registry-r3a) a warning class against that plan too where this start's own value gets no warning: a skill
    // node's cost lowered for that world and taken back up now puts characters who spent their points at it over them (the
    // game's join check resets their tree), though against the game's value the start may still lower it.
    if (src && !rolled && !world_plan.empty())
        judge_against(plan_values(world_plan), [&](const FieldRef& ref, const std::string&, const saves::Verdict& v) {
            if (v.decision == saves::Decision::Refuse) {
                d.stage_notes.push_back({ref, v.cls, "warn", against_text(v.text, world_plan, "which the last world ran on") +
                                                             " (nothing to refuse: without this start's value the game's applies, narrower still)"});
                return;
            }
            if (v.decision != saves::Decision::Warn) return;
            if (const auto it = r.fields.find(ref); it != r.fields.end() && has_registry_row(it->second))
                if (saves::judge(ref.registry, ref.field, saves::before_registry(it->second), it->second.result)) return;  // its own note
            d.stage_notes.push_back({ref, v.cls, "warn", against_text(v.text, world_plan, "which the last world ran on")});
        });
    if (rolled) {
        // exactly what changed back: every value of the plan rolled away from, and of this start, that differs
        std::map<std::string, json> now;
        for (const auto& [ref, fo] : r.fields)
            if (has_registry_row(fo)) now[ref.text()] = fo.result.to_json();
        // review: a field only the plan edits had its value without the registry in the plan rolled away from (not the plan's)
        auto without_registry = [&](const std::string& key) -> json {
            FieldRef ref;
            return field_ref_of(key, &ref) ? bare(r, ref).to_json() : json(nullptr);
        };
        std::set<std::string> keys;
        for (auto it = from_values.begin(); it != from_values.end(); ++it) keys.insert(it.key());
        for (const auto& [k, v] : now) keys.insert(k);
        json changed = json::array();
        size_t total = 0;
        for (const std::string& k : keys) {
            const json a = from_values.contains(k) ? from_values[k] : without_registry(k);
            const auto n = now.find(k);
            const json b = n != now.end() ? n->second : without_registry(k);
            if (a == b) continue;
            if (++total <= 2000) changed.push_back({{"field", k}, {"from", a}, {"to", b}});
        }
        rb["state"] = "applied";
        rb["changedBack"] = std::move(changed);
        rb["changedBackTotal"] = total;
        if (from_values.empty() && rb["from"].is_string()) rb["fromValues"] = "the plan rolled away from is not in the plans folder: changedBack lists this start's values only";
        const std::string plan = rb.value("plan", std::string());
        d.log(1, "registry: rolled back to plan " + short_hash(plan) + " (kiln/data/content/registry/rollback.json): " + std::to_string(total) +
                     " value(s) changed back; saves are not touched; kilnctl registry rollback --clear returns to the mods' current edits");
        size_t shown = 0;
        for (const json& row : rb["changedBack"]) {
            if (++shown > 20) break;
            d.log(0, "registry: rollback: " + row["field"].get<std::string>() + " " + (row["from"].is_null() ? std::string("(none)") : row["from"].dump()) + " -> " +
                         (row["to"].is_null() ? std::string("(none)") : row["to"].dump()));
        }
        for (const json& m : rb["leftOut"]) d.log(1, "registry: rollback: mod " + m.get<std::string>() + "'s registry edits are left out (the plan does not hold them)");
    } else if (rb.is_object()) {
        d.log(1, "registry: the rollback " + (rb["plan"].is_string() ? "to plan " + short_hash(rb["plan"].get<std::string>()) + " " : std::string()) +
                     "is refused: " + rb.value("reason", std::string()));
    }
    for (const ModInput& in : inputs) {
        json edits = json::array();
        for (const Batch& b : in.batches) {
            json eb = {{"stage", stage_name(b.stage)}, {"source", b.source}, {"n", b.edits.size()}};
            edits.push_back(eb);
        }
        d.meta.order.push_back({in.id, versions[in.id], sha_hex(edits.dump()).substr(0, 16)});
    }
    // the schemas' id migrations: what they renamed in the edits this start runs (ir.cpp parse_batch did the renaming)
    json migrated = json::array();
    size_t migrated_logged = 0;
    // review: with the GameStart callbacks' turns (recorded during compose, added to the inputs below)
    std::vector<std::pair<std::string, Batch>> turns;
    {
        std::lock_guard lk(d.mu);
        for (const ModInput& in : inputs)
            if (const auto it = d.recorded.find(in.id); it != d.recorded.end())
                for (const Batch& t : it->second)
                    if (!t.migrated.empty()) turns.push_back({in.id, Batch{t.mod, t.mod_version, t.source, t.stage, {}, t.migrated}});
    }
    auto note_batch = [&](const std::string& mod, const Batch& b) {
        for (const std::string& note : b.migrated) {
            if (migrated.size() < 2000) migrated.push_back({{"mod", mod}, {"source", b.source}, {"stage", stage_name(b.stage)}, {"note", note}});
            if (++migrated_logged <= 50) d.log(0, "registry: migrated " + mod + " " + (b.source.empty() ? std::string("(no source)") : b.source) + " " + note);
        }
    };
    for (const ModInput& in : inputs) {
        for (const Batch& b : in.batches) note_batch(in.id, b);
        for (const auto& [mod, t] : turns)
            if (mod == in.id) note_batch(mod, t);
    }
    if (migrated_logged > 50) d.log(0, "registry: " + std::to_string(migrated_logged - 50) + " more migrated name(s): state/registry.json \"migrated\" lists them");
    // the edits refused before the stage are the report's too (and the saves check's: kept across a reload like them)
    std::vector<Refusal> pre;
    for (const ModInput& in : inputs) pre.insert(pre.end(), in.refused.begin(), in.refused.end());
    pre.insert(pre.end(), save_refused.begin(), save_refused.end());
    {
        std::lock_guard lk(d.mu);
        pre.insert(pre.end(), d.pre_refused.begin(), d.pre_refused.end());
    }
    std::optional<plan_cache::Plan> to_keep;  // a miss: the plan this start keeps for the next
    if (!plan_key.empty() && !cached) {
        to_keep = plan_cache::Plan{std::move(plan_old), r, save_refused, {}, {}};
        std::lock_guard lk(d.mu);  // G2: the keyed callbacks' turns, in the inputs' order (a hit gives them back)
        for (const ModInput& in : inputs)
            if (const auto it = d.recorded.find(in.id); it != d.recorded.end())
                for (const Batch& b : it->second) to_keep->turns.emplace_back(in.id, b);
        // G4: the Gate documents' edits, which a start that takes this plan places in their mods' inputs again (Plan::docs)
        to_keep->docs = doc_batches;
    }
    r.refused.insert(r.refused.begin(), pre.begin(), pre.end());
    {
        std::lock_guard lk(d.mu);
        d.outside = pre;
    }
    lap(&d.times.compose);
    // the boot back-end's resources: restart fields whose chains hold registry rows, or a front-end document's rows
    // (OldWrite::front: the registry writes that old document's value itself, in its place in the chain)
    std::vector<FrontEnd> verdicts;
    std::map<std::string, std::string> front_kept;  // a candidate the registry does not write -> why
    std::map<std::string, std::set<FieldRef>> front_fields;  // a candidate the registry may write -> its rows' fields
    for (const auto& [id, type] : d.front_candidates) {
        if (!m) {
            front_kept[id] = "the registry stage could not read the game's base at this start";
            continue;
        }
        bool mark = false, rows = false;
        for (const OldWrite& w : old) {
            if (w.who != id) continue;
            if (w.field.field.empty()) {
                mark = true;
                if (!w.front_why.empty() && !front_kept.count(id)) front_kept[id] = w.front_why;
            } else if (w.front) {
                rows = true;
                front_fields[id].insert(w.field);
            }
        }
        if (!front_kept.count(id) && !rows) front_kept[id] = mark ? "it sets no value a registry field holds" : "no registry maps the resource it patches on this game build";
    }
    std::vector<BootResource> boot;
    std::set<FieldRef> boot_refs;
    // where a boot field's entry lives: the model's entry, or the kept plan's place (a hit lists no entries)
    std::map<std::string, std::pair<KilnAssetKey, std::string>> places;
    std::map<std::string, int32_t> elements;  // G4: an array entry's element in its resource's list (boot_element)
    auto place_of = [&](const FieldRef& ref) -> const std::pair<KilnAssetKey, std::string>* {
        const std::string k = ref.registry + "|" + ref.id;
        if (const auto it = places.find(k); it != places.end()) return &it->second;
        if (cached) {
            const auto p = cached->places.find(k);
            KilnAssetKey key{};
            if (p == cached->places.end() || !key_parse(p->second.first, &key)) return nullptr;
            if (const auto el = cached->elements.find(k); el != cached->elements.end()) elements[k] = el->second;
            return &(places[k] = {key, p->second.second});
        }
        const model::Entry* e = m ? m->find(ref.registry, ref.id) : nullptr;
        if (!e) return nullptr;
        if (to_keep) to_keep->places[k] = {key_text(e->place.key), e->place.type};
        if (e->place.element >= 0) {
            elements[k] = e->place.element;
            if (to_keep) to_keep->elements[k] = e->place.element;
        }
        return &(places[k] = {e->place.key, e->place.type});
    };
    auto element_of = [&](const FieldRef& ref) {
        const auto it = elements.find(ref.registry + "|" + ref.id);
        return it == elements.end() ? -1 : it->second;
    };
    std::vector<FieldRef> unplaced;  // raw paths no boot write can reach: refused below, never dropped
    std::vector<std::pair<FieldRef, std::string>> unmapped_boot;  // raw paths mapped onto unproven boot fields: refused below
    for (const auto& [ref, fo] : r.fields) {
        const auto reg = d.rm.registries.find(ref.registry);
        if (reg == d.rm.registries.end()) continue;
        if (is_raw_field(ref.field)) {  // the Advanced tier: written here as the registry's own fields are
            if (!raw_at_start(ref, fo) || !has_registry_row(fo) || !side_available(reg->second.entries.side, d.env.side)) continue;
            if (place_of(ref)) boot_refs.insert(ref);
            else unplaced.push_back(ref);
            continue;
        }
        const auto row = reg->second.rows.find(ref.field);
        // a hooks registry's restart fields go the same way: one "resource" of type kHooksType, which kiln.content hands to its
        // hooks (limits.h) instead of a resource copy
        if (row == reg->second.rows.end() || (row->second.backend != map::Backend::Boot && row->second.backend != map::Backend::Hook)) continue;
        const RegistrySpec* rs = d.schema.registry(ref.registry);
        const FieldSpec* f = rs ? rs->field(ref.field) : nullptr;
        if (!f || !side_available(f->side, d.env.side) || !side_available(reg->second.entries.side, d.env.side)) continue;
        if (has_registry_row(fo)) {
            std::string map_why;
            if (d.rm.mapping(ref.registry, ref.field, &map_why) != map::Mapping::Mapped) {
                unmapped_boot.emplace_back(ref, std::move(map_why));
                continue;
            }
        }
        const auto* e = place_of(ref);
        if (e) boot_refs.insert(ref);
    }
    // a candidate is written by the registry only when every value it sets reaches a boot field here (whole or not at all)
    for (const auto& [id, refs] : front_fields)
        for (const FieldRef& ref : refs)
            if (!boot_refs.count(ref) && !front_kept.count(id)) front_kept[id] = ref.text() + " is not a field the registry's boot back-end writes here";
    auto carried = [&](const ChainRow& c) { return c.front && c.kind == WriterKind::OldPatch && !front_kept.count(c.who) && front_fields.count(c.who); };
    for (auto& [ref, fo] : r.fields)  // a kept candidate's rows are the old path's again, everywhere
        for (ChainRow& c : fo.chain)
            if (c.front && !carried(c)) c.front = false;
    for (OldWrite& w : old)
        if (w.front && (front_kept.count(w.who) || !front_fields.count(w.who))) w.front = false;
    std::vector<FieldRef> refused_families;
    std::vector<Refusal> family_refusals;
    for (const FieldRef& ref : unplaced) {
        const FieldOutcome& fo = r.fields.at(ref);
        refused_families.push_back(ref);
        for (const ChainRow& c : fo.chain)
            if (c.kind == WriterKind::Registry)
                family_refusals.push_back({c.mod, c.source, c.stage, c.n,
                                           raw_refusal(ref, c, "its entry has no game data the start-time writer can reach"), "",
                                           ref.registry, ref.id, c.raw, true});
    }
    for (const auto& [ref, map_why] : unmapped_boot) {
        const FieldOutcome& fo = r.fields.at(ref);
        refused_families.push_back(ref);
        for (const ChainRow& c : fo.chain)
            if (c.kind == WriterKind::Registry)
                family_refusals.push_back({c.mod, c.source, c.stage, c.n, map_why, "", ref.registry, ref.id, ref.field});
    }
    for (const auto& [ref, fo] : r.fields) {
        if (!boot_refs.count(ref)) continue;
        const auto reg = d.rm.registries.find(ref.registry);
        const auto row = reg->second.rows.find(ref.field);
        std::vector<ChainRow> rows;
        std::set<std::string> carries;
        for (const ChainRow& c : fo.chain)
            if (c.kind == WriterKind::Registry || carried(c)) {
                rows.push_back(c);
                if (c.front) carries.insert(c.who);
            }
        if (rows.empty()) continue;
        auto resource_of = [&](const std::pair<KilnAssetKey, std::string>& at) {
            auto it = std::find_if(boot.begin(), boot.end(), [&](const BootResource& b) { return std::memcmp(&b.key, &at.first, sizeof b.key) == 0; });
            if (it == boot.end()) {
                boot.push_back({at.first, at.second, {}, {}});
                it = boot.end() - 1;
                it->side = d.env.side;
            }
            return it;
        };
        if (is_raw_field(ref.field)) {
            const auto it = resource_of(*place_of(ref));
            BootField entry{ref, &reg->second, nullptr, *fo.raw_spec, std::move(rows), element_of(ref)};
            entry.own_row = raw_row(ref, *fo.raw_spec);
            entry.row = entry.own_row.get();
            it->fields.push_back(std::move(entry));
            continue;
        }
        const RegistrySpec* rs = d.schema.registry(ref.registry);
        const FieldSpec* f = rs->field(ref.field);
        if (row->second.conv == "knowledgeRewards") {
            const auto knowledge = d.rm.registries.find("knowledge");
            const auto entries = base.registries.find("knowledge");
            std::vector<BootField> family_fields;
            std::vector<uint32_t> roster;
            const std::pair<KilnAssetKey, std::string>* table = nullptr;
            std::string why;
            if (knowledge == d.rm.registries.end() || entries == base.registries.end() || !knowledge->second.rows.count("skillPoints")) {
                why = "the knowledge reward table is not mapped here";
            } else if (std::string reason; d.rm.mapping("knowledge", "skillPoints", &reason) != map::Mapping::Mapped ||
                       d.rm.mapping("knowledge", "kind", &reason) != map::Mapping::Mapped) {
                constexpr std::string_view suffix = "; this edit was not applied";
                if (reason.ends_with(suffix)) reason.resize(reason.size() - suffix.size());
                why = "the knowledge reward table is not proven here: " + reason;
            } else {
                const auto& amount = knowledge->second.rows.at("skillPoints");
                for (const auto& reward : entries->second) {
                    if (!reward.removed_in.empty()) continue;
                    const FieldRef target{"knowledge", reward.id, "skillPoints"};
                    const auto kind = reward.fields.find("kind");
                    const auto* location = place_of(target);
                    const auto id = d.nums.find(target.registry + "|" + target.id);
                    const int32_t element = element_of(target);
                    if (kind == reward.fields.end() || kind->second.kind != Value::Text || !location || id == d.nums.end() ||
                        element < 0 || static_cast<size_t>(element) != roster.size() || (table && table != location &&
                        std::memcmp(&table->first, &location->first, sizeof(KilnAssetKey)) != 0)) {
                        why = "cannot establish the reward family at " + target.id;
                        break;
                    }
                    table = location;
                    roster.push_back(id->second);
                    if (kind->second.t != row->second.config) continue;
                    const auto original = reward.fields.find("skillPoints");
                    if (original == reward.fields.end()) {
                        why = "cannot read the original point amount of " + target.id;
                        break;
                    }
                    auto family_rows = rows;
                    for (auto& writer : family_rows) writer.game_base = original->second;
                    family_fields.push_back({ref, &knowledge->second, &amount, *f, std::move(family_rows), element, true, target, id->second});
                }
            }
            if (why.empty() && family_fields.empty()) why = "no " + row->second.config + " rewards could be classified from the game data";
            if (!why.empty()) {
                refused_families.push_back(ref);
                for (const ChainRow& c : rows)
                    if (c.kind == WriterKind::Registry)
                        family_refusals.push_back({c.mod, c.source, c.stage, c.n, ref.text() + ": " + why + "; this edit was not applied", "",
                                                  ref.registry, ref.id, ref.field});
                continue;
            }
            const auto& [key, type] = *table;
            auto resource = std::find_if(boot.begin(), boot.end(), [&](const BootResource& b) { return std::memcmp(&b.key, &key, sizeof key) == 0; });
            if (resource == boot.end()) { boot.push_back({key, type, {}, {}}); resource = boot.end() - 1; resource->side = d.env.side; }
            resource->reward_roster = std::move(roster);
            resource->fields.insert(resource->fields.end(), std::make_move_iterator(family_fields.begin()), std::make_move_iterator(family_fields.end()));
            continue;
        }
        const auto it = resource_of(*place_of(ref));
        BootField entry{ref, &reg->second, &row->second, *f, std::move(rows), element_of(ref)};
        if (row->second.conv == "list" && f->element == FieldType::Struct &&
            std::any_of(f->element_fields.begin(), f->element_fields.end(), [](const FieldSpec& leaf) { return leaf.ref == "items"; })) {
            auto nums = std::make_shared<std::map<std::string, uint32_t>>();
            for (auto at = d.nums.lower_bound("items|"); at != d.nums.end() && at->first.starts_with("items|"); ++at)
                nums->emplace(at->first.substr(6), at->second);
            entry.item_nums = std::move(nums);
        }
        if (ref.registry == "knowledge" && ref.field == "skillPoints")
            if (const auto id = d.nums.find(ref.registry + "|" + ref.id); id != d.nums.end()) entry.reward_id = id->second;
        it->fields.push_back(std::move(entry));
        for (const std::string& who : carries)
            if (std::find(it->front.begin(), it->front.end(), who) == it->front.end()) it->front.push_back(who);
    }
    // G4: the documents of mods built for the Gate on each resource (their entry marks, OldWrite::edits): the resource patch writer
    // leaves them out, their values are their mods' registry edits; they are never front-ends (no frontEnds row)
    std::set<std::string> edit_docs;
    for (const OldWrite& w : old) {
        if (!w.edits || !w.field.field.empty()) continue;
        edit_docs.insert(w.who);
        const auto* e = place_of(w.field);
        if (!e) continue;
        const auto& [ekey, etype] = *e;
        auto it = std::find_if(boot.begin(), boot.end(), [&](const BootResource& b) { return std::memcmp(&b.key, &ekey, sizeof b.key) == 0; });
        if (it == boot.end()) {
            boot.push_back({ekey, etype, {}, {}});
            it = boot.end() - 1;
            it->side = d.env.side;
        }
        if (std::find(it->edits.begin(), it->edits.end(), w.who) == it->edits.end()) it->edits.push_back(w.who);
    }
    for (const auto& [id, type] : d.front_candidates) {
        if (edit_docs.count(id)) continue;
        FrontEnd x;
        if (const size_t slash = id.find('/'); slash != std::string::npos) x.mod = id.substr(0, slash), x.key = id.substr(slash + 1);
        else x.key = id;
        if (const auto k = front_kept.find(id); k != front_kept.end()) x.state = "resourcePatch", x.why = k->second;
        else x.state = "pending", x.fields = front_fields[id].size();
        verdicts.push_back(std::move(x));
    }
    // A cache hit has not populated the model's entry locations yet. Locate boot targets before releasing its source.
    if (m) m->release();
    const bool full_live = eager && need.all && bool(src);
    // review-j2: a front-end-only start's first use (fronts_only): a fresh source that holds the old writers' resources as they
    // are now, before any boot writer of this start writes (as an unused start's, freeze_old above); the first use composes the
    // stage's old writes (d.old, with their front marks) over it. This start's own read is over: let it go first (a new source
    // is a new read generation of the view).
    std::unique_ptr<model::Source> first_use;
    std::string first_use_error;
    if ((fronts_only || (data_only && src)) && d.env.prepare_live) {
        m.reset();
        inventory.reset();
        src.reset();
        std::string error;
        first_use = d.env.source ? d.env.source(&error) : nullptr;
        // the old boot writers' resources, and (a data-only start) the resources the registry's own boot back-end writes next
        std::vector<std::pair<KilnAssetKey, std::string>> hold = freeze;
        if (data_only)
            for (const BootResource& b : boot) hold.emplace_back(b.key, b.type);
        for (const auto& [key, type] : hold)
            if (!first_use || !first_use->touch(key, type, &error)) {
                first_use.reset();
                first_use_error = "the registry's pre-patch base could not be frozen: " + (error.empty() ? why : error);
                d.log(1, "registry: " + first_use_error);
                break;
            }
    }
    if (to_keep) d.plan_keep(plan_key, plan_parts, std::move(*to_keep));
    else if (cached) d.plan_touch(plan_key, plan_parts, d.plan_bytes);
    lap(&d.times.boot);
    std::lock_guard lk(d.mu);
    if (first_use) d.lazy_source = std::move(first_use);
    if (!first_use_error.empty() && d.lazy_error.empty()) d.lazy_error = first_use_error;
    // its first use composes its inputs again over the whole base; review of G4: so does a front-end-only start's whose candidates
    // include a mod built for the Gate's documents (take_document_edits made their edits its inputs over the part it read)
    d.data_only = data_only || (fronts_only && !doc_batches.empty());
    d.meta.migrated = std::move(migrated);
    for (replay::Outcome& row : d.replay_rows)  // the fields an old boot document's value keeps, as it kept the package's own
        if (const auto k = d.replay_kept_old.find(replay::mod_id_of(row.who)); row.state == "replayed" && k != d.replay_kept_old.end() && k->second)
            row.text += " (" + std::to_string(k->second) + " of them kept at the value an old boot document of a Kiln mod sets there, as over the package's own)";
    d.meta.replay = d.replay_rows.empty() ? json(nullptr) : replay::outcomes_json(d.replay_rows);
    d.replay_join = replay::join_json(d.replay_rows, d.replay_failed, d.replay_records);  // J3c: the join's view (schema_json)
    d.meta.rollback = rb;
    if (rolled) {
        d.rollback = rb.value("plan", std::string());
        for (const json& m : rb.value("leftOut", json::array()))
            if (m.is_string()) d.left_out.push_back(m.get<std::string>());
        d.rollback_previous = rb.contains("previous") && rb["previous"].is_string() ? rb["previous"].get<std::string>() : std::string();
        rb.erase("previous");
        d.meta.rollback = rb;
    } else if (rb.is_object()) {
        d.meta.rollback.erase("previous");
    }
    d.full_live = full_live;
    d.full_live_atomic.store(full_live, std::memory_order_release);
    d.base = std::make_shared<const BaseModel>(std::move(base));
    d.old = std::move(old);
    for (ModInput& in : inputs) {
        in.code = nullptr;
        if (auto it = d.recorded.find(in.id); it != d.recorded.end())
            in.batches.insert(in.batches.end(), it->second.begin(), it->second.end());
    }
    d.recorded.clear();
    d.inputs = std::move(inputs);
    d.order = std::move(order);
    for (const auto& ref : refused_families) r.fields.erase(ref);
    r.refused.insert(r.refused.end(), family_refusals.begin(), family_refusals.end());
    d.outside.insert(d.outside.end(), family_refusals.begin(), family_refusals.end());
    // Validate cached and newly composed rows alike before handing anything to the client writer.
    // The dedicated server retains the entry plan for peer comparison without publishing any tag.
    for (auto it = r.game_texts.begin(); it != r.game_texts.end();) {
        const auto& ref = it->first;
        std::string why;
        auto reason = d.game_text_reason(ref.registry, &why, true);
        if (reason == KILN_CAP_REASON_NONE && d.env.game_text_slot)
            for (const auto& [slot, texts] : it->second.texts)
                if (!d.env.game_text_slot(ref.registry, slot, texts, &why)) {
                    reason = KILN_CAP_REASON_SYMBOL_MISSING;
                    break;
                }
        if (reason == KILN_CAP_REASON_NONE ||
            (reason == KILN_CAP_REASON_WRONG_SIDE && d.env.side == "server" && is_game_text_registry(ref.registry))) {
            // The boot digest is computed before the live handoff. Never compare an edit the
            // writer would have to discard for lacking its resolved identity.
            const auto key = ref.registry + "|" + ref.id;
            const auto num = d.nums.find(key);
            const auto guid = d.ids.find(key);
            uint8_t bytes[16]{};
            if (num == d.nums.end() || !num->second) why = "no stable numeric identity on this build";
            else if (ref.registry != "buffs" && ref.registry != "lore" &&  // a buff type and a journal page have no GUID
                     (guid == d.ids.end() || !guid_parse(guid->second, bytes) ||
                      std::all_of(std::begin(bytes), std::end(bytes), [](uint8_t b) { return !b; })))
                why = "no stable object identity on this build";
            else if (ref.registry == "perks" && kc::fnv1a(bytes, sizeof bytes) != num->second)
                why = "mismatched perk resource identity on this build";
            else {
                ++it;
                continue;
            }
        }
        for (const auto& mod : it->second.mods) {
            Refusal failure;
            failure.mod = mod;
            failure.registry = ref.registry;
            failure.id = ref.id;
            failure.field = "game_texts";
            failure.reason = ref.registry + " " + ref.id + ": " + why;
            r.refused.push_back(failure);
            d.outside.push_back(std::move(failure));
        }
        it = r.game_texts.erase(it);
    }
    d.stage_result = std::make_shared<Result>(std::move(r));
    d.result = d.stage_result;
    d.boot = boot;
    d.fronts = std::move(verdicts);
    d.counts.refused = static_cast<uint32_t>(refusal_count(d.stage_result->refused));
    d.counts.conflicts = static_cast<uint32_t>(d.stage_result->lines.size() + d.meta.hook_lines.size());
    uint32_t edits = 0;
    for (const auto& [ref, fo] : d.stage_result->fields)
        for (const ChainRow& c : fo.chain) edits += c.kind == WriterKind::Registry;
    d.counts.edits = edits + static_cast<uint32_t>(d.stage_result->added.size() + d.stage_result->removed.size() + d.stage_result->game_texts.size());
    d.sync_snapshot();
    d.sync_preparing_ready();
    return boot;
}

bool Runner::prepare_live(LiveData* out, std::string* why) {
    auto& d = *d_;
    // One preparation at a time (prep_mu), decoded outside the runner's lock (dev.32 J1b): a first preparation reads the whole
    // base for seconds, and every other member (registry.json, a field's mapping, the counts, the hooks tick, a live report)
    // answers meanwhile; a second first user waits here, then takes the first one's base. Lock order: prep_mu, then mu.
    std::lock_guard prep(d.prep_mu);
    std::unique_ptr<model::Source> source;
    OldWritesFn lazy_old;
    std::shared_ptr<const Impl::LiveMaps> start_maps;
    std::shared_ptr<const ReportMeta::Base> base_meta_snap;
    std::vector<Refusal> outside;
    std::vector<ModInput> inputs;  // a data-only start's (G2): its edits, composed again over the whole base
    std::shared_ptr<const BaseModel> already_base;
    std::shared_ptr<const Result> already_result;
    std::shared_ptr<const Impl::LiveMaps> already_maps;
    {
        std::lock_guard lock(d.mu);
        if (phase_.load(std::memory_order_acquire) < Phase::Start || !d.env.prepare_live) { *why = "the registry stage is not ready"; return false; }
        if (d.full_live) {
            already_base = d.base;
            already_result = d.live_result;
            already_maps = d.live_maps;
        } else {
            if (d.installing_live) { *why = "the registry live handoff is still in progress"; return false; }
            if (!d.inputs.empty() && !d.data_only) { *why = "the initial registry base failed; a restart is required"; return false; }
            if (!d.lazy_error.empty()) { *why = d.lazy_error; return false; }
            // what the preparation reads is taken here: nothing else touches the kept source, and the rest is fixed after the start
            source = std::move(d.lazy_source);
            lazy_old = d.lazy_old, start_maps = d.live_maps, base_meta_snap = d.base_meta, outside = d.outside;
            if (d.data_only) inputs = d.inputs;
        }
    }
    if (already_base) {
        static const Impl::LiveMaps kEmptyMaps;
        const Impl::LiveMaps& maps = already_maps ? *already_maps : kEmptyMaps;
        if (out) *out = {*already_base, maps.old, already_result ? *already_result : Result{}, maps.ids, maps.nums, maps.decoded};
        return true;
    }
    // a failed preparation leaves the kept source for the next first use, as before
    auto keep = [&] {
        if (!source) return;
        std::lock_guard lock(d.mu);
        if (!d.lazy_source) d.lazy_source = std::move(source);
    };
    try {
        if (!source && d.env.source) source = d.env.source(why);
        if (!source) return false;
        const std::string origin = source->name();
        LiveData data;
        {
            Inventory inventory(*source);
            model::Model model(inventory, d.rm, d.schema);  // rm and schema do not change after the stage
            const model::Need named = model::needs_of(d.schema, inputs);
            model::Need need; need.all = true;
            const auto family = cache_family(d.env, d.rm, need);
            std::string miss_reason;
            const double t_base_start = d.ms();
            bool hit = false;
            if (named.raw.empty()) {
                hit = read_base_cache(d.env, family, d.rm, d.schema, need, *source, inventory, &data, nullptr, nullptr, &miss_reason);
            } else {
                base_early::global_early_reader().discard();
                miss_reason = "raw member edits active";
            }
            if (!hit) {
                model.fill(need, &data.base);
                model.id_table(&data.ids, &data.nums);
                data.decoded = model.decoded();
                if (named.raw.empty())
                    write_base_cache(d.env, family, *source, inventory, model, d.rm, need, data.base, data.ids, data.nums, data.decoded);
                d.log(0, "registry: the base of this start was decoded in full (" + std::to_string(source->keys_read().size()) +
                             " resources, " + ms_text(d.ms() - t_base_start) +
                             (miss_reason.empty() ? ")" : ("; " + miss_reason + ")")));
            }
            // review of jace-b1 (EMBER #10): a template's component traits ("component:<kind>") are read only for the kinds
            // selectors name, and the whole base (its cache too) holds none: the kinds the inputs name are read here as the start
            // read them, or the same edits would select otherwise over it (a hasNot every template, a has none).
            // stage-raw-uaf: so are the raw members they name (a Gate document's raw edit, which the start resolved at the
            // stage), or its first use would refuse what the start applied. The whole base gets a raw resolver either way (a
            // cache-read base has none of its own), so a later raw edit is answered alike after a decode and after the cache.
            model::Need more;
            more.components = named.components;
            for (const auto& [reg, kinds] : named.components) more.traits.insert(reg), more.registries.insert(reg);
            more.raw = named.raw;
            for (const auto& [reg, keys] : named.raw) more.registries.insert(reg);
            if (!more.registries.empty() || !data.base.raw) top_up(model, more, &data.base);
            // d.journal is touched only by run() (before Start) and prepare_live() (serialized by prep_mu): run outside mu.
            ReportMeta::Base::Journal journal_meta;
            json advisory_meta = nullptr;
            d.name_archive(&data.base, data.ids, &model, &journal_meta, &advisory_meta);
            auto next_journal_base = std::make_shared<ReportMeta::Base>(base_meta_snap ? *base_meta_snap : ReportMeta::Base{});
            next_journal_base->journal = std::move(journal_meta);
            if (!advisory_meta.is_null()) next_journal_base->template_advisory = std::move(advisory_meta);
            base_meta_snap = next_journal_base;
            {
                std::shared_ptr<const ReportMeta::Base> old_base_meta;
                {
                    std::lock_guard lock(d.mu);
                    old_base_meta = std::exchange(d.base_meta, base_meta_snap);
                }
            }
            data.old = lazy_old ? lazy_old(model) : (start_maps ? start_maps->old : std::vector<OldWrite>{});
            // no inputs (above), or a data-only start's (G2): its edits over the whole base, as the start composed them over the part
            d.decl().base_into(&data.base);  // G13: the declared registries' entries
            data.result = compose(d.schema, data.base, data.old, inputs);
            data.result.refused.insert(data.result.refused.begin(), outside.begin(), outside.end());
            // Stable live data keeps nothing that points into this model, which is gone at the end of this block: its raw
            // resolver owns what it reads (model.cpp Model::Impl::Raws, shared with it), so the live back-end's recompositions
            // resolve the inputs' raw edits as this composition did.
            d.log_notes(model);
            model.release();
        }
        auto is_reward = [](const FieldRef& ref) {
            return (ref.registry == "knowledge" && ref.field == "skillPoints") ||
                   (ref.registry == "balance" && (ref.field == "skillPoints.shroudRoot" || ref.field == "skillPoints.elixirWell"));
        };
        std::shared_ptr<const Impl::GameTextsSnap> gt_snap;
        std::map<FieldRef, FieldOutcome> boot_snap;
        for (;;) {
            {
                std::lock_guard lock(d.mu);
                // a live handoff copies the runner's maps outside its lock: install only once it is done
                if (!d.installing_live) {
                    gt_snap = d.game_texts_snap;
                    boot_snap = d.boot_fields;
                    break;
                }
            }
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
        }
        // Deferred composition sees the pre-patch table. Keep the actual restart decisions and values
        // from boot, not a second attempt at a restart field whose boot write failed or changed value.
        std::erase_if(data.result.fields, [&](const auto& row) {
            if (is_reward(row.first)) return true;
            const FieldSpec* f = place_spec(d.schema, row.first, row.second);
            return f && f->applies == Applies::Restart &&
                   (has_registry_row(row.second) || row.first.registry == "fog" || boot_snap.contains(row.first));
        });
        for (auto& [ref, fo] : boot_snap) data.result.fields[ref] = std::move(fo);
        if (gt_snap) Impl::apply_game_texts(data.result, *gt_snap);
        if (out) *out = {data.base, data.old, data.result, data.ids, data.nums, data.decoded};
        auto next_base = std::make_shared<const BaseModel>(std::move(data.base));
        auto next_res = std::make_shared<const Result>(std::move(data.result));
        auto next_maps = std::make_shared<const Impl::LiveMaps>(
            Impl::LiveMaps{std::move(data.old), std::move(data.ids), std::move(data.nums), std::move(data.decoded)});
        auto final_base_meta = std::make_shared<ReportMeta::Base>(base_meta_snap ? *base_meta_snap : ReportMeta::Base{});
        final_base_meta->origin = origin;
        std::shared_ptr<const ReportMeta::Base> next_base_meta = std::move(final_base_meta);
        std::shared_ptr<const BaseModel> old_base;
        std::shared_ptr<const Impl::LiveMaps> old_maps;
        std::shared_ptr<const Result> old_live_result, old_result;
        std::shared_ptr<const ReportMeta::Base> old_base_meta;
        OldWritesFn old_lazy_old;
        for (;;) {
            std::shared_ptr<const Impl::GameTextsSnap> cur_gt;
            bool handoff_busy = false;
            {
                std::lock_guard lock(d.mu);
                if (d.installing_live) {
                    handoff_busy = true;
                } else if (d.game_texts_snap != gt_snap) {
                    cur_gt = d.game_texts_snap;
                } else {
                    old_base = std::exchange(d.base, std::move(next_base));
                    old_maps = std::exchange(d.live_maps, std::move(next_maps));
                    old_live_result = std::exchange(d.live_result, next_res);
                    old_result = std::exchange(d.result, std::move(next_res));
                    old_base_meta = std::exchange(d.base_meta, std::move(next_base_meta));
                    d.full_live = true;
                    d.full_live_atomic.store(true, std::memory_order_release);
                    old_lazy_old = std::exchange(d.lazy_old, OldWritesFn{});
                    d.sync_preparing_ready();
                    break;
                }
            }
            if (handoff_busy) {
                std::this_thread::sleep_for(std::chrono::milliseconds(5));
                continue;
            }
            gt_snap = std::move(cur_gt);
            Result rebuilt = *next_res;
            if (gt_snap) Impl::apply_game_texts(rebuilt, *gt_snap);
            if (out) out->result = rebuilt;
            next_res = std::make_shared<const Result>(std::move(rebuilt));
        }
        // old_* locals destruct outside d.mu!
        source.reset();  // after the model and inventory above
        return true;
    } catch (const std::exception& error) {
        *why = std::string("the copied registry base could not be prepared: ") + error.what();
        keep();
        return false;
    }
}

std::vector<FrontEnd> Runner::front_ends() const {
    std::lock_guard lk(d_->mu);
    return d_->fronts;
}

void Runner::finish(const std::vector<BootOutcome>& outcomes, const std::vector<FrontEnd>& applied) {
    Impl& d = *d_;
    const double t_finish = d.ms();
    std::vector<uint64_t> ready;
    LiveHandoff live;
    uint64_t gen = 0;
    std::string plan_rel, plan_text, report_text;  // written after the runner's lock is released (review finding 10)
    uint64_t start_seq = 0;                        // this start's report (a live report written later is newer)
    std::shared_ptr<json> named;                   // this start's report for its names (Env::names), after the file was written
    std::shared_ptr<const Result> start_result;    // keeps live.result immutable and alive across live_(live)
    std::shared_ptr<const BaseModel> start_base;   // keeps live.base immutable and alive across live_(live)
    std::shared_ptr<const Impl::LiveMaps> start_maps;  // keeps live.ids/nums/old/decoded immutable and alive across live_(live)
    struct HandoffGuard {
        Impl* impl = nullptr;
        bool active = false;
        void finish() {
            if (!active) return;
            active = false;
            std::lock_guard lock(impl->mu);
            impl->installing_live = false;
        }
        ~HandoffGuard() { finish(); }
    } handoff_guard{&d, false};
    {
        std::lock_guard lk(d.mu);
        if (phase_.load(std::memory_order_acquire) == Phase::Start || phase_.load(std::memory_order_acquire) == Phase::WorldLoad) return;
        d.load_regmap();
        if (!d.stage_result) d.stage_result = std::make_shared<Result>(d.result ? *d.result : Result{});
        Result& res = *d.stage_result;
        // the front-ends: what the resource patch writer did with each candidate the stage handed it. One it does not name
        // (its resource could not be read, no apply ran) was not written by the registry: its rows are the old path's again.
        std::set<std::string> kept;
        for (FrontEnd& x : d.fronts) {
            if (x.state != "pending") {
                kept.insert(x.mod + "/" + x.key);
                continue;
            }
            const auto a = std::find_if(applied.begin(), applied.end(), [&](const FrontEnd& y) { return y.mod == x.mod && y.key == x.key; });
            if (a != applied.end() && a->state == "registry") {
                x.state = "registry";
                continue;
            }
            x.state = "resourcePatch";
            x.why = a != applied.end() && !a->why.empty() ? a->why : "the resource patch writer did not hand it to the registry";
            kept.insert(x.mod + "/" + x.key);
        }
        if (!kept.empty()) {
            for (auto& [ref, fo] : res.fields)
                for (ChainRow& c : fo.chain)
                    if (c.front && kept.count(c.who)) c.front = false;
            for (OldWrite& w : d.old)
                if (w.front && kept.count(w.who)) w.front = false;
        }
        json front_rows = json::array();
        for (const FrontEnd& x : d.fronts) {
            json row = {{"mod", x.mod}, {"key", x.key}, {"state", x.state}, {"fields", x.fields}};
            if (!x.why.empty()) row["reason"] = x.why;
            front_rows.push_back(std::move(row));
            if (x.state == "registry")
                d.log(0, "registry: " + x.mod + "'s " + x.key + " is written by the registry's boot back-end (" + std::to_string(x.fields) +
                             " field(s), the same bytes as its resource patch)");
            else
                d.log(0, "registry: " + x.mod + "'s " + x.key + " stays a resource patch: " + x.why);
        }
        d.meta.front_ends = front_rows.empty() ? json(nullptr) : std::move(front_rows);
        // One eligibility rule for refusal checks, values, per-field hashes and contribution/order hashes: a field (or a list's leaf)
        // whose client needs its own copy, written by a contribution that is not local. EMBER #11: local is a personal resource patch
        // document's contribution (personal below): it applies here, a dedicated server skips the document.
        auto joins = [&](const std::string& registry, const std::string& field, bool local = false) {
            if (local) return false;
            auto reg = d.rm.registries.find(registry);
            if (reg == d.rm.registries.end()) return false;
            const RegistrySpec* rs = d.schema.registry(registry);
            auto compared = [&](const std::string& name, const map::Row& r) {
                const FieldSpec* f = rs ? rs->field(name) : nullptr;
                return f && f->joined_client != "localOnly" && (r.backend == map::Backend::Boot || r.backend == map::Backend::Hook) && r.client_needs;
            };
            // a raw path has no row: it is compared when its registry allows raw paths and any of its boot fields is
            if (is_raw_field(field))
                return rs && rs->raw &&
                       std::any_of(reg->second.rows.begin(), reg->second.rows.end(),
                                   [&](const auto& x) { return x.second.backend == map::Backend::Boot && compared(x.first, x.second); });
            std::string g = generic_path(field);
            auto row = reg->second.rows.find(g);
            if (row == reg->second.rows.end() && g.size() > 2 && g.ends_with("[]")) row = reg->second.rows.find(g.substr(0, g.size() - 2));
            return row != reg->second.rows.end() && compared(field, row->second);
        };
        auto row_field = [](const FieldRef& ref, const ChainRow& c) {
            return c.element.on && !c.element.leaf.empty() ? c.element.list + "[]." + c.element.leaf : ref.field;
        };
        // EMBER #11: a personal document's contribution: an old path's row of it, or a registry edit it became (a refused one too)
        auto personal = [&](const std::string& mod, const std::string& who, const std::string& source) {
            return d.personal_docs.count(who) != 0 || d.personal_edits.count({mod, source}) != 0;
        };
        auto personal_row = [&](const ChainRow& c) { return personal(c.mod, c.who, c.source); };
        std::map<FieldRef, std::set<FieldRef>> reward_families;
        d.reward_values.clear();
        for (const BootOutcome& o : outcomes) {
            if (o.ok && o.field.registry == "knowledge" && o.field.field == "skillPoints") {
                d.reward_values[o.field] = o.written;
                if (!o.family.registry.empty()) reward_families[o.family].insert(o.field);
            }
            auto fo = res.fields.find(o.field);
            if (fo == res.fields.end()) continue;
            if (o.rejected_writer) {
                const auto& failed = *o.rejected_writer;
                auto& chain = fo->second.chain;
                const auto it = std::find_if(chain.begin(), chain.end(), [&](const ChainRow& c) {
                    return c.kind == failed.kind && (failed.reward_order ? c.reward_order == failed.reward_order :
                           c.mod == failed.mod && c.source == failed.source && c.stage == failed.stage &&
                           c.n == failed.n && c.generation == failed.generation);
                });
                if (it == chain.end()) continue;
                if (!o.why.empty()) {
                    Refusal x{it->mod, it->source, it->stage, it->n, o.field.text() + ": " + o.why + "; this edit was not applied", "",
                              o.field.registry, o.field.id, o.field.field};
                    if (is_raw_field(o.field.field)) {
                        x.reason = o.why == CLIENT_ONLY_SKIP_REASON ? o.why : raw_refusal(o.field, *it, o.why);
                        x.field = it->raw, x.raw = true;
                    }
                    res.refused.push_back(x);
                    d.outside.push_back(x);
                }
                chain.erase(it);
                if (!has_registry_row(fo->second)) res.fields.erase(fo);
                else fo->second.winner = chain.back().who;
                continue;
            }
            if (o.ok) {
                if (!o.writer_values.empty()) {
                    size_t step = 0;
                    for (auto& c : fo->second.chain)
                        if (c.kind == WriterKind::Registry && step < o.writer_values.size()) {
                            c.after = o.writer_values[step++];
                            fo->second.winner = c.who;
                        }
                }
                if (!(fo->second.result == o.written))
                    d.log(1, "registry: " + o.field.text() + ": composed " + fo->second.result.text_of() + ", the resource holds " + o.written.text_of() +
                                 " after the old documents and the registry's rows (the report shows the resource's value)");
                fo->second.result = o.written;
                continue;
            }
            for (const ChainRow& c : fo->second.chain)
                if (c.kind == WriterKind::Registry)
                {
                    // A personal leaf's failed write must not become a refusal of its shared parent at the join.
                    const std::string path = row_field(o.field, c);
                    const std::string field = joins(o.field.registry, o.field.field) && !joins(o.field.registry, path) ? path : o.field.field;
                    Refusal x{c.mod, c.source, c.stage, c.n, o.why == CLIENT_ONLY_SKIP_REASON ? o.why : o.field.registry + " " + o.field.id + ": " + o.field.field + ": " + o.why + "; this edit was not applied", "",
                              o.field.registry, o.field.id, field};
                    if (is_raw_field(o.field.field)) {
                        if (o.why != CLIENT_ONLY_SKIP_REASON) x.reason = raw_refusal(o.field, c, o.why);
                        x.field = c.raw, x.raw = true;
                    }
                    res.refused.push_back(x);
                    d.outside.push_back(x);
                }
            res.fields.erase(fo);  // kiln.log names the refusal (report_log)
        }
        if (d.env.explain_limit_refusals) d.env.explain_limit_refusals(res.refused);
        d.counts.refused = static_cast<uint32_t>(refusal_count(res.refused));
        d.boot_fields.clear();
        for (const auto& [ref, fo] : res.fields) {
            const FieldSpec* f = place_spec(d.schema, ref, fo);
            if (f && f->applies == Applies::Restart) d.boot_fields[ref] = fo;
        }
        // A separate additive fingerprint: never change kiln.boot for old peers. Use only successful boot writes,
        // after their actual resource values are known, and only mappings whose client needs its own copy. Compute
        // before report caps; preserve it across runtime reports (live changes cannot rebuild these boot values).
        std::set<FieldRef> written;
        for (const auto& o : outcomes) if (o.ok) written.insert(o.field);
        cross_registry_boot_conflicts(d.boot, written, &res);
        d.counts.conflicts = static_cast<uint32_t>(res.lines.size() + d.meta.hook_lines.size());
        json values = json::array(), order = json::array();
        std::map<std::string, json> contributions;
        // P3x: the same rows grouped by Kiln field ("difficulty.enemyDamageFactor.max": its entries' values), one digest each, so
        // a join whose values differ can name the registry and field (network.md "Registry boot values and order")
        std::map<std::string, json> by_field;
        auto one_side = [&](const std::string& mod) {
            auto it = d.sides.find(mod);
            return it != d.sides.end() && !it->second.empty() && it->second != "both";
        };
        // TM2 (P3x review, SET review): a settings-bounds layer (source kiln.settings: Kiln.Host's for a Kiln mod, kiln-set's
        // kiln-set.<folder> for a SET mod) comes from this process's own settings store, which the other side does not share:
        // it is kept out of the join part as a one-side mod's writes are, keyed on the row's source (a SET mod is in no load order,
        // and Kiln.Host's layer shares its mod id with the mod's own edits, so neither the side nor the mod could tell it)
        auto own_bound = [](const ChainRow& c) { return c.source == "kiln.settings"; };
        auto side_both_edit = [&](const ChainRow& c) { return c.kind == WriterKind::Registry && !c.mod.empty() && !one_side(c.mod) && !own_bound(c); };
        // Element edits live in the list's outcome. Keep personal leaves in the local report and plan, not in any join digest.
        auto join_value = [&](const FieldRef& ref, const Value& value) {
            json j = value.to_json();
            const RegistrySpec* rs = d.schema.registry(ref.registry);
            const FieldSpec* f = rs ? rs->field(ref.field) : nullptr;
            if (f && f->type == FieldType::List && f->element == FieldType::Struct && j.is_array())
                for (json& element : j)
                    for (const FieldSpec& leaf : f->element_fields)
                        if (!joins(ref.registry, ref.field + "[]." + leaf.name)) element.erase(leaf.name);
            return j;
        };
        // Both sides hash their own fields, so a field one side leaves out and the other keeps would make every join differ, with
        // nothing the player can change. The part is published only when this start applied each client-held boot edit of the mods
        // both sides run (side both) as asked: none refused (by this build's mapping, by composition or by the write, or a refusal
        // Kiln cannot place: a faulted callback, an unreadable file), the base read, and no side server/client mod writing the same
        // field. Otherwise nothing is sent and nothing is compared with this process (kiln.log says why).
        std::set<std::string> ran;
        for (const auto& o : d.meta.order) ran.insert(o.mod);
        std::string not_compared;
        if (d.counts.failed) not_compared = "the stage could not read the game's base";
        for (const Refusal& x : res.refused) {
            if (!not_compared.empty()) break;
            if (client_only_skip(x) || x.mod.empty() || one_side(x.mod) || !ran.count(x.mod) || x.source == "kiln.settings") continue;
            const bool local = personal(x.mod, std::string(), x.source);
            if (x.registry.empty()) {
                if (!local) not_compared = "mod " + x.mod + " has a registry refusal that names no field (" + x.source + ")";
            } else if (!x.field.empty() && joins(x.registry, x.raw ? raw_field(x.field) : x.field, local))
                not_compared = "mod " + x.mod + "'s edit of " + x.registry + " " + x.field + " was refused on this game";
            // 0.2.0-dev.33.3 F: a shared stock entry text joins as <registry>.game_texts (below). A refusal of it here
            // can be this side's alone (a client's text hooks or language selector, a peer's build proof): the other peer keeps the row.
            else if (!local && is_game_text_registry(x.registry) && x.field == "game_texts")
                not_compared = "mod " + x.mod + "'s own texts of " + x.registry + " " + x.id + " were refused on this game";
        }
        // A family and an entry edit share storage even though their registry fields differ. Do not publish a
        // fingerprint for a mix of local and shared edits to the same reward: the other side cannot replay the local band.
        for (const auto& [family, targets] : reward_families) {
            const auto control = d.boot_fields.find(family);
            if (control == d.boot_fields.end()) continue;
            auto shared = [&](const ChainRow& c) { return !personal_row(c) && side_both_edit(c); };
            auto local = [&](const ChainRow& c) { return personal_row(c) || own_bound(c) || one_side(c.mod); };
            const auto& family_chain = control->second.chain;
            const bool shared_family = std::any_of(family_chain.begin(), family_chain.end(), shared);
            const bool local_family = std::any_of(family_chain.begin(), family_chain.end(), local);
            for (const FieldRef& target : targets) {
                if (!not_compared.empty()) break;
                const auto entry = d.boot_fields.find(target);
                const bool mixed = entry != d.boot_fields.end() &&
                    ((shared_family && std::any_of(entry->second.chain.begin(), entry->second.chain.end(), local)) ||
                     (local_family && std::any_of(entry->second.chain.begin(), entry->second.chain.end(), shared)));
                if (mixed || (local_family && shared_family))
                    not_compared = family.text() + " has local and shared edits to the same knowledge reward";
            }
        }
        for (const auto& [ref, fo] : d.boot_fields) {
            auto joined_row = [&](const ChainRow& c) { return joins(ref.registry, row_field(ref, c), personal_row(c)); };
            auto shared_edit = [&](const ChainRow& c) { return joined_row(c) && side_both_edit(c); };
            if (!written.count(ref)) {
                // a refused write left d.result (the refusal scan above names it); this one no write reached at all
                if (not_compared.empty() && joins(ref.registry, ref.field) && std::any_of(fo.chain.begin(), fo.chain.end(), shared_edit))
                    not_compared = ref.text() + " has a side-both mod's edit that no boot write reached";
                continue;
            }
            if (!joins(ref.registry, ref.field)) continue;
            // a field a side server/client mod writes (any writer kind) differs by design: the other side never runs that mod. It
            // stays out on both sides only while no side-both mod edits it too (the other side keeps such a field).
            const auto foreign = std::find_if(fo.chain.begin(), fo.chain.end(),
                                              [&](const ChainRow& c) { return joined_row(c) && (own_bound(c) || (!c.mod.empty() && one_side(c.mod))); });
            if (foreign != fo.chain.end()) {
                const bool shared = std::any_of(fo.chain.begin(), fo.chain.end(), shared_edit);
                if (shared && not_compared.empty())
                    not_compared = own_bound(*foreign)
                                       ? ref.text() + " holds this process's own settings bound (kiln.settings, mod " + foreign->mod +
                                             ") and is edited by a side-both mod"
                                       : ref.text() + " is written by mod " + foreign->mod + " (side " + d.sides[foreign->mod] + ") and edited by a side-both mod";
                continue;
            }
            // EMBER #11: a field with a personal contribution joins on its chain composed without it, row by row as compose did it
            // (what a dedicated server, which skips the document, composes); any other keeps the values this start wrote
            Value joined = fo.result;
            std::vector<Value> after(fo.chain.size());
            if (std::any_of(fo.chain.begin(), fo.chain.end(), personal_row)) {
                const FieldSpec& spec = *place_spec(d.schema, ref, fo);  // joins() found it
                Value v = fo.base, game = fo.base;  // game: compose.cpp game_value, the base and the rows below every edit
                std::optional<Value> below_packs;  // compose.cpp: every old pack/code op uses the value before the first pack
                bool below = true;
                for (size_t i = 0; i < fo.chain.size(); ++i) {
                    const ChainRow& c = fo.chain[i];
                    if (!personal_row(c)) {
                        below = below && (c.kind == WriterKind::ArchiveWriter || c.kind == WriterKind::OldPatch || (c.kind == WriterKind::Registry && c.stand_in));
                        ChainRow r = c;
                        if (r.op.base_game) r.game_base = game;
                        Value from = v;
                        if (r.kind == WriterKind::OldPack || r.kind == WriterKind::Code) {
                            if (!below_packs) below_packs = v;
                            from = *below_packs;
                        }
                        Value next;
                        std::string why;
                        // Join-only replay: an overflow keeps this row's base, without an apply warning about the real write.
                        v = evaluate({r}, from, spec, &next, &why) ? std::move(next) : from;
                        if (below) game = v;
                    }
                    after[i] = v;
                }
                joined = v;
            } else {
                for (size_t i = 0; i < fo.chain.size(); ++i) after[i] = fo.chain[i].after;
            }
            bool edited = false;
            for (size_t i = 0; i < fo.chain.size(); ++i) {
                const ChainRow& c = fo.chain[i];
                if (c.kind != WriterKind::Registry || !joined_row(c)) continue;
                edited = true;
                auto& edits = contributions[c.mod];
                if (edits.is_null()) edits = json::array();
                edits.push_back({ref.registry, ref.id, ref.field, stage_name(c.stage), join_value(ref, after[i])});
            }
            if (edited) {
                json value = join_value(ref, joined);
                if (const auto family = reward_families.find(ref); family != reward_families.end()) {
                    value = json::array();
                    for (const FieldRef& target : family->second) value.push_back({target.id, d.reward_values.at(target).to_json()});
                }
                values.push_back({ref.registry, ref.id, ref.field, value});
                // a join names a registry's raw paths together: the names it carries are Kiln's (letters, digits and dots)
                json& rows = by_field[is_raw_field(ref.field) ? ref.registry + ".raw" : field_cap_name(ref.registry, generic_path(ref.field).c_str())];
                if (rows.is_null()) rows = json::array();
                rows.push_back({ref.id, ref.field, value});
            }
        }
        // The joining client owns its tags. Compare only versioned shared text content, never addresses,
        // derived tags or a player's language. Replay accepted inputs in compose order so a personal overlay
        // cannot hide a shared value from the comparison. The additive boot contract is unchanged without edits.
        if (!res.game_texts.empty()) {
            std::map<EntryRef, TextSlots> shared;
            for (int generation : {0, 1}) for (Stage stage : {Stage::Alter, Stage::Final}) {
                for (const ModInput& mod : d.inputs) {
                    if (mod.generation != generation || one_side(mod.id)) continue;
                    for (const Batch& batch : mod.batches) {
                        if (batch.stage != stage || batch.mod != mod.id || batch.source == "kiln.settings") continue;
                        for (const Edit& edit : batch.edits) {
                            if (!edit.game_texts || !is_game_text_registry(edit.registry)) continue;
                            std::string id = lc(edit.select.id);
                            if (id.find(':') == std::string::npos) id = "game:" + id;
                            const EntryRef ref{edit.registry, id};
                            const auto plan = res.game_texts.find(ref);
                            if (plan == res.game_texts.end()) continue;
                            const auto& mods = plan->second.mods;
                            if (std::find(mods.begin(), mods.end(), mod.id) == mods.end()) continue;
                            auto& edits = contributions[mod.id];
                            if (edits.is_null()) edits = json::array();
                            edits.push_back({"gameTexts", 1, ref.registry, ref.id, stage_name(stage), edit.texts});
                            for (const auto& [slot, texts] : edit.texts) {
                                if (texts.count("*")) shared[ref][slot].clear();  // a plain string takes every language over
                                for (const auto& [lang, text] : texts) shared[ref][slot][lang] = text;
                            }
                        }
                    }
                }
            }
            for (const auto& [ref, texts] : shared) {
                const json row = {"gameTexts", 1, ref.registry, ref.id, texts};
                values.push_back(row);
                by_field[ref.registry + ".game_texts"].push_back(row);
            }
        }
        for (const auto& o : d.meta.order) {
            auto it = contributions.find(o.mod);
            if (it == contributions.end()) continue;
            order.push_back({o.mod, sha_hex(it->second.dump())});
            contributions.erase(it);
        }
        for (const auto& [mod, edits] : contributions) order.push_back({mod, sha_hex(edits.dump())});
        d.meta.boot_sync = nullptr;
        if (not_compared.empty()) {
            json fields = json::object();
            for (const auto& [name, rows] : by_field) fields[name] = sha_hex("kiln-registry-boot-field 1\n" + name + "\n" + rows.dump());
            d.meta.boot_sync = {{"values", sha_hex("kiln-registry-boot-values 1\n" + values.dump())},
                                {"order", sha_hex("kiln-registry-boot-order 1\n" + order.dump())}, {"fields", std::move(fields)}};
        }
        else
            d.log(1, "registry: this start's registry boot values are not compared at joins (" + not_compared +
                         "): players are checked by their mod lists and boot content only (docs/kiln/network.md)");
        d.generation = 1;
        d.meta.generation = 1;
        d.meta.world_load = false;
        d.meta.written = d.env.now ? d.env.now() : "";
        // the plan (P1-PLAN section 6; P1 writes it for debugging and the compat dumps)
        json bootj = json::array();
        for (const BootResource& b : d.boot) {
            json fs = json::array();
            for (const BootField& f : b.fields) fs.push_back({{"field", f.field.text()}, {"rows", f.rows.size()}});
            bootj.push_back({{"resource", key_text(b.key)}, {"type", b.type}, {"fields", fs}});
        }
        json livej = json::array();
        for (const auto& [ref, fo] : res.fields) {
            const FieldSpec* f = place_spec(d.schema, ref, fo);
            if (f && f->applies == Applies::Restart) continue;
            livej.push_back({{"field", ref.text()}, {"applies", f ? applies_word(f->applies) : "now"}, {"result", fo.result.to_json()}});
        }
        json adds = json::array();
        for (const EntryRef& a : res.added) adds.push_back({{"registry", a.registry}, {"id", a.id}, {"guid", model::added_guid(a.registry, a.id)}});
        json removed = json::array();
        for (const EntryRef& e : res.removed) removed.push_back({{"registry", e.registry}, {"id", e.id}});
        json key = {{"exeSha256", d.env.exe_sha256}, {"side", d.env.side}, {"kiln", d.env.kiln_version}, {"decoder", model::kDecoderVersion},
                    {"regmapRecord", d.meta.regmap.record}, {"order", json::array()}};
        for (const auto& o : d.meta.order) key["order"].push_back({{"mod", o.mod}, {"version", o.version}, {"inputs", o.edits_hash}});
        // registry-rollback: the plan keeps what a later start needs to run on it again: each mod's lowered edits (data
        // sections, queued batches and recorded callback turns, in the order they composed) and the values they resolved to
        json inputs = json::array();
        for (const ModInput& in : d.inputs) {
            std::string version;
            for (const auto& o : d.meta.order)
                if (o.mod == in.id) version = o.version;
            json batches = json::array();
            for (const Batch& b : in.batches) batches.push_back(batch_json(b));
            json row = {{"mod", in.id}, {"version", version}, {"batches", std::move(batches)}};
            if (d.replay_ids.count(in.id)) row["standIn"] = true;
            inputs.push_back(std::move(row));
        }
        json plan_values = json::object();
        for (const auto& [ref, fo] : res.fields)
            if (has_registry_row(fo)) plan_values[ref.text()] = fo.result.to_json();
        json plan = {{"format", 2}, {"key", key}, {"boot", bootj}, {"live", livej}, {"adds", adds}, {"removed", removed}, {"values", plan_values}, {"inputs", inputs}};
        const std::string hash = d.rollback.empty() ? plan_hash_of(plan) : d.rollback;
        // previous: the last good plan that is not this one (a world started on it without a refused edit, plans/index.json)
        std::string previous = d.rollback_previous;
        if (d.rollback.empty()) {
            const json good = d.index.contains("good") && d.index["good"].is_object() ? d.index["good"] : json::object();
            const std::string g = good.contains("plan") && good["plan"].is_string() ? good["plan"].get<std::string>() : "";
            const std::string gp = good.contains("previous") && good["previous"].is_string() ? good["previous"].get<std::string>() : "";
            previous = g != hash ? g : gp;
        }
        if (d.env.write_data) {
            // a rolled-back start runs on a plan that is already written (and named by its own content): it is not rewritten
            if (d.rollback.empty()) {
                plan["previous"] = previous.empty() ? json(nullptr) : json(previous);
                plan_rel = "plans/" + hash + ".json", plan_text = plan.dump(1);
            }
            d.meta.plan = {hash, "kiln/data/content/registry/plans/" + hash + ".json", previous};
        }
        d.meta.saves = d.compute_saves_json(res);
        json doc = ::kc::registry::report_json(d.schema, res, d.meta);
        d.report = std::make_shared<const std::string>(report_dump(doc));
        report_text = report_dump(doc, 1);
        if (d.env.names) named = std::make_shared<json>(std::move(doc));
        d.report_job.reset();
        start_seq = d.report_built = ++d.report_seq;
        // Immutable snapshots for lock-free reads and off-lock live publish().
        d.result = d.stage_result;
        d.stage_result.reset();  // *d.result is immutable from Phase::Start onward
        start_result = d.handoff_result = d.result;
        start_base = d.handoff_base = d.base;
        start_maps = d.handoff_maps = d.live_maps = std::make_shared<const Impl::LiveMaps>(
            Impl::LiveMaps{std::move(d.old), std::move(d.ids), std::move(d.nums), std::move(d.decoded)});
        d.game_texts_snap = Impl::make_game_texts_snap(*start_result);
        {
            auto sm = std::make_shared<ReportMeta>(d.meta);
            sm->base = {};
            sm->saves = nullptr;
            sm->hook_lines.clear();
            d.start_meta = std::move(sm);
            d.base_meta = std::make_shared<const ReportMeta::Base>(d.meta.base);
            d.hook_lines_snap = std::make_shared<const std::vector<Line>>(d.meta.hook_lines);
            d.latest_saves = std::make_shared<const json>(d.meta.saves);
        }
        // refusals first (warnings, never crowded out by conflict lines), then the conflict lines, then one total
        const std::vector<std::string> all = report_log(*start_result);  // refusals first (warnings), then conflicts, then the total
        for (size_t i = 0; i < all.size(); ++i) {
            const bool refusal = all[i].rfind("registry: refused ", 0) == 0, total = i + 1 == all.size();
            d.log(refusal || (total && refusal_count(start_result->refused) != 0) ? 1 : 0, all[i]);
        }
        for (const auto& [ref, fo] : start_result->fields) {
            if (is_raw_field(ref.field) || !has_registry_row(fo)) continue;
            const std::string gf = generic_path(ref.field);
            if (!d.rm.field_never_read(ref.registry, gf)) continue;
            const std::string q = ref.registry + "." + gf;
            if (!d.not_read_logged.insert(q).second) continue;
            if (ref.registry == "fog" && (gf == "height.density" || gf == "height.extinction"))
                d.log(1, "registry: " + q + ": edit accepted, but this game version does not read the startup fog resource value "
                                            "(weather overwrites it every frame; use WorldLoad or live edits)");
            else
                d.log(1, "registry: " + q + ": edit accepted, but this game version does not read this field");
        }
        d.log(0, "registry: the stage ran (" + d.meta.order_source + " order, " + std::to_string(d.meta.order.size()) + " mod(s)): " + std::to_string(d.counts.edits) +
                     " edit(s) in effect or waiting for the world, " + std::to_string(d.counts.refused) + " refused, " + std::to_string(d.counts.conflicts) +
                     " conflict line(s); restart fields are final (phase start)");
        // Mark installing_live BEFORE publishing Phase::Start so prepare_live() cannot race ahead of live_(live) or
        // snapshot game_texts_snap before handoff reconciliation completes.
        d.installing_live = true;
        handoff_guard.active = true;
        d.sync_snapshot();
        d.sync_preparing_ready();
        phase_.store(Phase::Start, std::memory_order_release);
        gen = d.generation;
        for (const auto& [h, s] : d.ready_subs) ready.push_back(h);
        live = {&d.schema, &d.rm, start_result.get(), &start_maps->ids, &start_maps->nums, start_base.get(), &start_maps->old,
                &d.inputs, &start_maps->decoded, nullptr, &d.outside, &d.boot_fields, nullptr};
        live.rollback = d.rollback;
        live.left_out = d.left_out;
        live.generations = &d.generations;
        live.sides = &d.sides;
        live.partial_base = d.data_only && !d.full_live;
        std::string text_why;
        live.can_receive_item_texts = d.env.side == "client" && d.game_text_reason("items", &text_why) == KILN_CAP_REASON_NONE;
        live.can_receive_perk_texts = d.env.side == "client" && d.game_text_reason("perks", &text_why) == KILN_CAP_REASON_NONE;
        live.can_receive_buff_texts = d.env.side == "client" && d.game_text_reason("buffs", &text_why) == KILN_CAP_REASON_NONE;
        live.can_receive_lore_texts = d.env.side == "client" && d.game_text_reason("lore", &text_why) == KILN_CAP_REASON_NONE;
        live.not_read_logged = &d.not_read_logged;
        // Reconstruct the accepted layers in compose order, including personal overlays that the
        // boot comparison omits. Each turn belongs to this process. An owner never crosses the wire.
        if (!start_result->game_texts.empty()) {
            for (int generation : {0, 1}) for (const Stage stage : {Stage::Alter, Stage::Final})
                for (const auto& mod : d.inputs) if (mod.generation == generation)
                    for (const auto& batch : mod.batches) if (batch.stage == stage && batch.mod == mod.id)
                        for (const auto& edit : batch.edits) {
                            if (!edit.game_texts) continue;
                            std::string id = lc(edit.select.id);
                            if (id.find(':') == std::string::npos) id = "game:" + id;
                            const auto plan = start_result->game_texts.find({edit.registry, id});
                            if (plan == start_result->game_texts.end()) continue;
                            const auto& mods = plan->second.mods;
                            if (std::find(mods.begin(), mods.end(), mod.id) == mods.end()) continue;
                            const auto key = edit.registry + "|" + id;
                            const auto side = d.sides.find(mod.id);
                            const bool send = side != d.sides.end() && side->second == "server" && batch.source != "kiln.settings";
                            const auto id_it = start_maps->ids.find(key);
                            const auto guid = id_it != start_maps->ids.end() ? id_it->second : std::string();
                            for (const auto& [slot, texts] : edit.texts)
                                live.game_text_rows.push_back({edit.registry, id, start_maps->nums.at(key), slot, texts, mod.id,
                                                               guid, edit.text_owner, send});
                        }
        }
        // rm, schema and env.entry_support are immutable once Phase::Start is reached: no mu acquisition needed.
        live.check = [this](Batch* b, std::vector<Refusal>* refused) {
            refuse_unmapped(d_->rm, d_->schema, b, refused, d_->env.entry_support);
        };
        live.report = [this](Result r, bool application) { publish(std::move(r), application, application, application); };
        live.changed = [this](Result r, bool world) { publish(std::move(r), true, false, world); };
        if (d.env.prepare_live && !d.full_live) live.prepare = [this](LiveData* data, std::string* why) { return prepare_live(data, why); };
    }
    const bool plan_written = !plan_rel.empty() && d.env.write_data(plan_rel, plan_text);
    if (!plan_rel.empty() && !plan_written) d.log(1, "registry: the plan could not be written");
    if (start_seq) {
        std::lock_guard w(d.write_mu);
        if (start_seq > d.report_written) {
            if (d.env.write_report && !d.env.write_report(report_text)) d.log(1, "registry: state/registry.json could not be written");
            d.report_written = start_seq;
        }
    }
    // the names (dev.32): never on the stage thread when there is a report writer, never inside the runner's lock
    if (named && d.env.post_report) d.env.post_report([d = d_.get(), named, start_seq] { d->write_start_names(*named, start_seq); });
    else if (named) d.write_start_names(*named, start_seq);
    // The installer copies borrowed handoff maps outside this lock (store -> runner is the lock order).
    // Fail closed for polling readers until that copy completes (installing_live was already armed before Phase::Start).
    const double t_handoff = d.ms();
    if (live_) live_(live);
    else {
        bool any = false;
        for (const auto& [ref, fo] : start_result->fields) {
            const FieldSpec* f = place_spec(d.schema, ref, fo);
            any = any || !f || f->applies != Applies::Restart;
        }
        if (any) d.log(1, "registry: this build of kiln.content has no live back-end: now and worldLoad fields are composed and reported, not applied");
    }
    handoff_guard.finish();
    {
        const double t_end = d.ms();
        std::lock_guard lk(d.mu);
        if (gen) d.log(0, d.times_line(t_handoff - t_finish, t_end - t_handoff));
    }
    // a mod that reads registry views whose base the stage could not read: prepared on Kiln's worker now (dev.32 J1b)
    bool readers = false;
    {
        std::lock_guard lock(d.mu);
        readers = d.view_readers;
    }
    if (readers) warm();
    {  // G13: the declared registries' resolved values, and the edits that made them, to the Host (binders and readers get them)
        std::shared_ptr<const Result> cur;
        std::vector<ModInput> in;
        {
            std::lock_guard lock(d.mu);
            cur = d.result;
            in = d.declared_inputs();
        }
        const Result part = d.declared_part(*cur);
        d.decl().take(part, in);
        for (const std::string& line : d.decl().summary_lines(part)) d.log(line.find("refused") != std::string::npos ? 1 : 0, line);
        // review-gate-g13 R8: after a recompose (a binder's entries, a live change) registry.json shows what it applied
        d.decl().on_recomposed([gate = std::weak_ptr<Impl::RepublishGate>(d.republish_gate)] {
            auto g = gate.lock();
            if (!g) return;
            Runner* self = nullptr;
            {
                std::lock_guard lk(g->mu);
                if (!g->runner) return;
                self = g->runner;
                ++g->active;
            }
            struct ActiveGuard {
                std::shared_ptr<Impl::RepublishGate> g;
                ~ActiveGuard() {
                    std::lock_guard lk(g->mu);
                    if (--g->active == 0) g->cv.notify_all();
                }
            } active_guard{std::move(g)};
            self->publish(std::nullopt, false, false, false);
        });
    }
    if (d.env.warm_views && d.view_catalog) d.env.warm_views();  // review of J1d: the view catalog on Kiln's worker, never on the tick
    notify_ready(ready, Phase::Start, gen);
    // the end of a successful start: plans no start needs any more go (never on an error path: a start without a base, an
    // index that could not be read, a refused rollback, a plan that was not written; an exception above never gets here)
    if (plan_written) prune_plans();
}

void Runner::publish(std::optional<Result> incoming, bool application, bool world_event, bool world) {
    std::vector<uint64_t> handles;
    uint64_t g2 = 0;
    bool index_write_failed = false;
    std::vector<std::pair<int, std::string>> save_logs;
    // Superseded objects kept here so destruction happens outside both mu and publish_mu.
    std::shared_ptr<const Result> old_result, snap_cur;
    std::shared_ptr<const Impl::ReportJob> old_job;
    std::shared_ptr<const Impl::GameTextsSnap> old_gt_snap;
    std::shared_ptr<const json> old_saves;
    json old_index;
    {
        std::unique_lock<std::mutex> pub_lk(d_->publish_mu);
        Result r;
        if (incoming.has_value()) {
            r = std::move(*incoming);
        } else {
            // Declared-registry republish: snapshot the newest published Result under publish_mu so a stale
            // copy can never overwrite a newer live publish.
            {
                std::lock_guard l2(d_->mu);
                snap_cur = d_->result;
            }
            if (snap_cur) r = *snap_cur;
        }
        r = d_->decl().overlay(std::move(r));  // review-gate-g13 R8: the declared registries' rows as the Host composed them last

        // 1. Snapshot tiny/immutable inputs under mu (O(1) shared_ptr copies).
        bool keep_gt = false;
        std::shared_ptr<const Impl::GameTextsSnap> gt_snap;
        bool failed_flag = false;
        std::string plan_hash;
        json idx_copy;
        {
            std::lock_guard l2(d_->mu);
            keep_gt = application || !d_->installing_live;
            if (keep_gt) gt_snap = d_->game_texts_snap;
            failed_flag = d_->counts.failed;
            plan_hash = d_->meta.plan.hash;
            if (world_event && !plan_hash.empty() && d_->env.write_data) idx_copy = d_->index;
        }

        // 2. All heavy work outside mu: game_texts, counts, plans/index.json, saves_json, ReportJob construction.
        std::shared_ptr<const Impl::GameTextsSnap> next_gt_snap;
        if (keep_gt) {
            if (gt_snap) Impl::apply_game_texts(r, *gt_snap, /*keep_live_lore=*/true);
        } else {
            next_gt_snap = Impl::make_game_texts_snap(r);
        }

        const uint32_t refused_cnt = static_cast<uint32_t>(refusal_count(r.refused));
        uint32_t edits_cnt = static_cast<uint32_t>(r.added.size() + r.removed.size() + r.game_texts.size());
        for (const auto& [ref, field] : r.fields)
            for (const auto& row : field.chain) edits_cnt += row.kind == WriterKind::Registry;

        bool update_index = false;
        std::string index_text;
        if (world_event && !plan_hash.empty() && d_->env.write_data) {
            update_index = true;
            const std::string at = d_->env.now ? d_->env.now() : "";
            idx_copy["format"] = 1;
            idx_copy["world"] = {{"plan", plan_hash}, {"at", at}};
            // the highest max stack each item a registry edit touches had in a world (saves.h stackCut): never lowered
            if (!idx_copy.contains("stacks") || !idx_copy["stacks"].is_object()) idx_copy["stacks"] = json::object();
            if (!idx_copy.contains("levels") || !idx_copy["levels"].is_object()) idx_copy["levels"] = json::object();
            for (const auto& [ref, fo] : r.fields) {
                if (ref.registry != "items" || (ref.field != "maxStack" && ref.field != "levels.max") || !has_registry_row(fo) || !fo.result.numeric()) continue;
                json& top = idx_copy[ref.field == "levels.max" ? "levels" : "stacks"][ref.text()];
                if (!top.is_number() || top.get<double>() < fo.result.as_double()) top = fo.result.to_json();
            }
            // review: a start whose stage had no base to read applied nothing of its plan: never the last good plan
            if (refused_cnt == 0 && !failed_flag) {
                const json good = idx_copy.contains("good") && idx_copy["good"].is_object() ? idx_copy["good"] : json::object();
                const std::string g = good.contains("plan") && good["plan"].is_string() ? good["plan"].get<std::string>() : "";
                if (g != plan_hash) idx_copy["good"] = {{"plan", plan_hash}, {"previous", g.empty() ? json(nullptr) : json(g)}, {"at", at}};
                else idx_copy["good"]["at"] = at;
            }
            index_text = idx_copy.dump(1);
        }

        const std::string written_ts = d_->env.now ? d_->env.now() : "";
        auto next_saves = std::make_shared<const json>(d_->compute_saves_json(r, &save_logs));
        const size_t result_lines = r.lines.size();
        // Move r once into an immutable shared_ptr shared by d_->result and job->result (zero deep copies).
        auto next_result = std::make_shared<const Result>(std::move(r));

        auto job = std::make_shared<Impl::ReportJob>();
        job->result = next_result;
        job->saves = next_saves;
        job->written = written_ts;

        // 3. Commit under mu: pure O(1) pointer swaps and scalar updates only (microseconds, zero copies/allocations).
        {
            std::lock_guard l2(d_->mu);
            if (next_gt_snap) old_gt_snap = std::exchange(d_->game_texts_snap, std::move(next_gt_snap));
            if (update_index) old_index = std::exchange(d_->index, std::move(idx_copy));

            job->start_meta = d_->start_meta;
            job->base_meta = d_->base_meta;
            job->hook_lines = d_->hook_lines_snap;

            const size_t hook_lines_n = d_->hook_lines_snap ? d_->hook_lines_snap->size() : 0;
            old_result = std::exchange(d_->result, std::move(next_result));
            old_saves = std::exchange(d_->latest_saves, std::move(next_saves));

            d_->counts.refused = refused_cnt;
            d_->counts.conflicts = static_cast<uint32_t>(result_lines + hook_lines_n);
            d_->counts.edits = edits_cnt;
            if (application) {
                d_->meta.generation = ++d_->generation;
                d_->meta.world_load = world;
                g2 = d_->generation;
            }
            job->generation = d_->meta.generation;
            job->world_load = d_->meta.world_load;
            job->seq = ++d_->report_seq;
            old_job = std::exchange(d_->report_job, std::move(job));

            d_->sync_snapshot();
            if (world_event) {
                phase_.store(Phase::WorldLoad, std::memory_order_release);
                for (const auto& [h, s] : d_->ready_subs) handles.push_back(h);
            }
        }

        // Write plans/index.json serialized by publish_mu (still outside mu) so two world loads never race on the file.
        if (!index_text.empty() && !d_->env.write_data("plans/index.json", index_text)) index_write_failed = true;
    }
    // 4. Destroy superseded objects outside both mu and publish_mu.
    old_job.reset();
    old_result.reset();
    snap_cur.reset();
    old_gt_snap.reset();
    old_saves.reset();
    old_index = json();

    // 5. Log, post report writer, and notify ready subscribers outside all runner locks.
    for (const auto& [lvl, line] : save_logs) d_->log(lvl, line);
    if (index_write_failed) d_->log(1, "registry: kiln/data/content/registry/plans/index.json could not be written");
    if (d_->env.post_report) d_->env.post_report([d = d_.get()] { d->write_live_report(); });
    else d_->write_live_report();
    notify_ready(handles, Phase::WorldLoad, g2);
}

std::vector<std::string> plans_to_prune(const std::vector<Env::DataEntry>& files, const std::set<std::string>& keep, size_t newest) {
    std::vector<const Env::DataEntry*> others;
    for (const Env::DataEntry& f : files) {
        if (f.name.size() != 64 + 5 || f.name.compare(64, 5, ".json") != 0 || !is_hash(f.name.substr(0, 64))) continue;  // only plans
        if (!keep.count(f.name.substr(0, 64))) others.push_back(&f);
    }
    std::sort(others.begin(), others.end(), [](const Env::DataEntry* a, const Env::DataEntry* b) {
        return a->time != b->time ? a->time > b->time : a->name < b->name;
    });
    std::vector<std::string> out;
    for (size_t i = newest; i < others.size(); ++i) out.push_back(others[i]->name);
    return out;
}

// registry-fixes item 6 (review-registry-rollback Q5): each start with registry edits writes its plan, and none was ever
// removed, so the plans folder grew without bound. Kept: the last good plan and its previous, the plan the last world ran on
// (plans/index.json as this start read it), this start's plan and its previous, every plan a pending rollback.json names
// (read again now: kilnctl may have written one since the stage read it) with the plan it rolls away from, and the newest
// kKeptOtherPlans others; the other plan files are removed. Nothing is removed when which plans are needed is not known (an
// index or a rollback request that cannot be read) or when this start failed (no base, a refused rollback).
void Runner::prune_plans() {
    Impl& d = *d_;
    std::set<std::string> keep;
    {
        std::lock_guard lk(d.mu);
        if (!d.env.list_data || !d.env.remove_data || !d.env.read_data || d.counts.failed || d.index_unreadable ||
            d.meta.plan.hash.empty() || (d.meta.rollback.is_object() && d.meta.rollback.value("state", std::string()) == "refused"))
            return;
        keep.insert(d.meta.plan.hash);
        if (is_hash(d.meta.plan.previous)) keep.insert(d.meta.plan.previous);
        for (const char* k : {"good", "world"})
            if (d.index.contains(k) && d.index[k].is_object())
                for (const char* m : {"plan", "previous"})
                    if (d.index[k].contains(m) && d.index[k][m].is_string() && is_hash(d.index[k][m].get<std::string>()))
                        keep.insert(d.index[k][m].get<std::string>());
        if (is_hash(d.rollback)) keep.insert(d.rollback);
        if (is_hash(d.rollback_previous)) keep.insert(d.rollback_previous);
    }
    if (const auto req = d.env.read_data("rollback.json")) {
        const json q = json::parse(*req, nullptr, false);
        if (!q.is_object() || !q.contains("plan") || !q["plan"].is_string() || !is_hash(q["plan"].get<std::string>())) {
            d.log(1, "registry: plans: kiln/data/content/registry/rollback.json cannot be read, so no plan is removed at this start");
            return;
        }
        keep.insert(q["plan"].get<std::string>());
        if (q.contains("from") && q["from"].is_string() && is_hash(q["from"].get<std::string>())) keep.insert(q["from"].get<std::string>());
    }
    const std::vector<std::string> gone = plans_to_prune(d.env.list_data("plans"), keep, kKeptOtherPlans);
    size_t removed = 0;
    std::string failed;
    for (const std::string& name : gone) {
        if (d.env.remove_data("plans/" + name)) ++removed;
        else failed += (failed.empty() ? "" : ", ") + name.substr(0, 12);
    }
    if (removed)
        d.log(0, "registry: plans: removed " + std::to_string(removed) + " older plan(s) from kiln/data/content/registry/plans (kept: the last good "
                 "plan and its previous, the plan the last world ran on, this start's, a pending rollback's, and the newest " +
                 std::to_string(kKeptOtherPlans) + " others)");
    if (!failed.empty()) d.log(1, "registry: plans: could not remove " + failed + " (they stay; the next start tries again)");
}

uint64_t Runner::generation() const {
    return d_->snap.generation.load(std::memory_order_seq_cst);
}
Runner::Counts Runner::counts() const {
    return d_->snap.load_counts();
}

uint64_t Runner::report_number() const {
    return d_->snap.report_seq.load(std::memory_order_seq_cst);
}

std::string Runner::schema_json() {
    std::lock_guard lk(d_->mu);
    d_->load_regmap();
    json regs = json::object();
    for (const auto& [name, reg] : d_->schema.registries) {
        json fields = json::object();
        for (const auto& [fn, f] : reg.fields) {
            std::string reason;
            const map::Mapping mp = d_->rm.mapping(name, fn, &reason);
            json row = {{"applies", applies_word(f.applies)}, {"readOnly", f.read_only},
                        {"mapping", mp == map::Mapping::Mapped ? "mapped" : mp == map::Mapping::Unmapped ? "unmapped" : mp == map::Mapping::Unproven ? "unproven" : "removed"}};
            row["side"] = f.side;
            row["joinedClient"] = f.joined_client;
            if (!reason.empty()) row["reason"] = reason;
            if (f.min) row["min"] = *f.min;
            if (f.max) row["max"] = *f.max;
            if (!f.enum_values.empty()) row["values"] = f.enum_values;
            if (!f.ref.empty()) row["ref"] = f.ref;
            fields[fn] = std::move(row);
        }
        regs[name] = {{"version", reg.version}, {"fields", fields}};
        if (reg.experimental) regs[name]["experimental"] = "KILNX031";  // a stable registry (gameFunctions, all of them in 1.0) says nothing
    }
    json doc = {{"registrySchema", d_->schema.format}, {"registries", regs}};
    if (!d_->meta.boot_sync.is_null()) doc["bootSync"] = d_->meta.boot_sync;
    if (!d_->replay_join.is_null()) doc["replaySync"] = d_->replay_join;  // J3c: effect replay at the join (Kiln.Network ReplayGate)
    return doc.dump();
}

bool Runner::field_info(const std::string& q, FieldInfo* out) {
    const size_t dot = q.find('.');
    if (dot == std::string::npos) return false;
    const std::string reg = q.substr(0, dot), field = q.substr(dot + 1);
    auto fill = [&]() -> bool {
        const RegistrySpec* rs = d_->schema.registry(reg);
        const FieldSpec* f = rs ? rs->field(field) : nullptr;
        if (!f) return false;
        out->applies = static_cast<uint32_t>(f->applies);
        out->mapping = declared::is_declared_name(reg) ? 0u : static_cast<uint32_t>(d_->rm.mapping(reg, generic_path(field), &out->reason));  // G13
        out->type = f->type == FieldType::Int ? 1 : f->type == FieldType::Float ? 2 : f->type == FieldType::Bool ? 3 : f->type == FieldType::Enum ? 4 : f->type == FieldType::Id ? 5 : 6;
        out->read_only = f->read_only;
        if (out->mapping == 0) out->reason.clear();
        return true;
    };
    // After Phase::Start (once regmap is loaded), both schema and rm are immutable: lock-free hot path.
    if (phase_.load(std::memory_order_acquire) >= Phase::Start && d_->rm_loaded_atomic.load(std::memory_order_acquire)) return fill();
    std::lock_guard lk(d_->mu);
    d_->load_regmap();
    return fill();
}

KilnResult Runner::read(uint32_t view, const std::string& registry, const std::string& id, const std::string& field, std::string* out,
                        size_t limit) {
    if (view != 1 && declared::is_declared_name(registry)) return static_cast<KilnResult>(d_->decl().read(view, registry, id, field, out, limit));  // G13
    // Codex R4-02: a value's text over limit is refused before any of it is made (the whole field was written, then measured)
    const auto give = [&](const Value& v) -> KilnResult {
        if (limit != SIZE_MAX && text_size(v, limit) > limit) return KILN_ERR_BUFFER_TOO_SMALL;
        *out = v.to_json().dump();
        return KILN_OK;
    };
    std::string read_field = field;
    if (is_raw_field(field)) {
        std::string norm, err;
        if (!raw_key(field.substr(4), &norm, &err)) return KILN_ERR_INVALID_ARGUMENT;
        read_field = raw_field(norm);
    }
    const auto resolve_field = [&](const RegistrySpec* rs, ElementRef* elem, bool* indexed) -> bool {
        *elem = ElementRef{};
        *indexed = false;
        if (!rs) return false;
        if (is_raw_field(field)) return true;
        if (field.find('[') != std::string::npos || field.find(']') != std::string::npos) {
            std::string err;
            if (!indexed_read_of(field, elem, &err)) return false;
            const FieldSpec* lf = rs->field(elem->list);
            if (!lf || lf->type != FieldType::List) return false;
            if (!elem->leaf.empty() && (lf->element != FieldType::Struct || !lf->element_field(elem->leaf))) return false;
            *indexed = true;
            return true;
        }
        return rs->field(field) != nullptr;
    };
    const std::string lid = lc(id);
    if (view == 1) {
        std::lock_guard lk(d_->mu);
        const RegistrySpec* rs = d_->schema.registry(registry);
        ElementRef elem;
        bool indexed = false;
        if (!resolve_field(rs, &elem, &indexed)) return KILN_ERR_INVALID_ARGUMENT;
        if (!(d_->stage_thread_set && d_->stage_thread == std::this_thread::get_id())) return KILN_ERR_WRONG_THREAD;
        if (!d_->turn || !d_->turn->view) return KILN_ERR_UNAVAILABLE;
        if (!d_->turn->view->exists(registry, lid)) return KILN_ERR_NOT_FOUND;
        if (indexed) {
            const auto lv = d_->turn->view->get({registry, lid, elem.list});
            if (!lv) return KILN_ERR_UNAVAILABLE;
            Value el;
            std::string why;
            if (!extract_element(*lv, elem, &el, &why)) return *out = why, KILN_ERR_UNAVAILABLE;
            return give(el);
        }
        const auto v = d_->turn->view->get({registry, lid, read_field});
        if (v) return give(*v);
        *out = "null";
        return KILN_OK;
    }
    auto lookup = [&](const RegistrySpec* rs, const ElementRef& elem, bool indexed, const BaseModel& base, const Result& res) -> KilnResult {
        const std::string& lookup_field = indexed ? elem.list : read_field;
        const FieldRef ref{registry, lid, lookup_field};
        const auto give_maybe_indexed = [&](const Value& v) -> KilnResult {
            if (!indexed) return give(v);
            Value el;
            std::string why;
            if (!extract_element(v, elem, &el, &why)) return *out = why, KILN_ERR_UNAVAILABLE;
            return give(el);
        };
        // dev.32 R2d: a raw map, or one of its keys: the entry's map as the base holds it (view 0), with the composed keys over it
        // (view 2: a key's own chain, or the named field's whose place the key is); a key the entry does not carry reads null
        if (!indexed) {
            if (const FieldSpec* fs = rs->field(field); fs && fs->type == FieldType::Map) {
                std::string map_field = field, key;
                const bool keyed = map_key_of(field, &map_field, &key);
                if (view == 2)
                    for (const EntryRef& e : res.removed)
                        if (e.registry == registry && e.id == lid) return KILN_ERR_NOT_FOUND;
                const auto reg = base.registries.find(registry);
                if (reg != base.registries.end())
                    for (const BaseModel::Entry& e : reg->second) {
                        if (e.id != lid || !e.removed_in.empty()) continue;
                        const auto f = e.fields.find(map_field);
                        if (f == e.fields.end()) return KILN_ERR_UNAVAILABLE;  // not read in this start
                        const Value m = map_overlay(f->second, map_field, e.covers, [&](const std::string& place) -> const Value* {
                            if (view != 2) return nullptr;
                            const auto it = res.fields.find({registry, lid, place});
                            return it == res.fields.end() ? nullptr : &it->second.result;
                        });
                        Value v;
                        if (!keyed) return give(m);
                        if (map_cell(m, key, nullptr, &v)) return give(v);
                        if (view == 2) {
                            if (const auto cov = e.covers.find(field); cov != e.covers.end())
                                if (const auto it = res.fields.find({registry, lid, cov->second}); it != res.fields.end()) return give(it->second.result);
                            if (fs->adds_keys)
                                if (const auto it = res.fields.find({registry, lid, field}); it != res.fields.end()) return give(it->second.result);
                        }
                        return *out = "null", KILN_OK;
                    }
                if (view == 2)
                    if (const auto entry = res.definitions.find({registry, lid}); entry != res.definitions.end()) {
                        if (keyed) {
                            if (const auto it = res.fields.find({registry, lid, field}); it != res.fields.end()) return give(it->second.result);
                            const auto mv = entry->second.values.find(map_field);
                            Value v;
                            if (mv != entry->second.values.end() && map_cell(mv->second, key, nullptr, &v)) return give(v);
                            return *out = "null", KILN_OK;
                        }
                        const auto mv = entry->second.values.find(map_field);
                        if (mv == entry->second.values.end()) return KILN_ERR_UNAVAILABLE;
                        return give(mv->second);
                    }
                return KILN_ERR_NOT_FOUND;
            }
        }
        if (view == 2) {
            for (const EntryRef& e : res.removed)
                if (e.registry == registry && e.id == lid) return KILN_ERR_NOT_FOUND;
            if (const auto it = d_->reward_values.find(ref); it != d_->reward_values.end()) return give_maybe_indexed(it->second);
            if (const auto it = res.fields.find(ref); it != res.fields.end()) return give_maybe_indexed(it->second.result);
            if (const auto entry = res.definitions.find({registry, lid}); entry != res.definitions.end()) {
                const auto value = entry->second.values.find(lookup_field);
                if (value == entry->second.values.end()) return KILN_ERR_UNAVAILABLE;
                return give_maybe_indexed(value->second);
            }
        }
        const auto reg = base.registries.find(registry);
        if (reg != base.registries.end())
            for (const BaseModel::Entry& e : reg->second) {
                if (e.id != lid || !e.removed_in.empty()) continue;
                if (is_raw_field(lookup_field)) {
                    std::string why;
                    if (base.raw)
                        if (const auto m = base.raw(registry, lid, lookup_field.substr(4), &why)) return give(m->value);
                    return KILN_ERR_UNAVAILABLE;
                }
                const auto f = e.fields.find(lookup_field);
                if (f == e.fields.end()) return KILN_ERR_UNAVAILABLE;  // not read in this start
                return give_maybe_indexed(f->second);
            }
        return KILN_ERR_NOT_FOUND;
    };
    for (;;) {
        const Phase ph = phase_.load(std::memory_order_acquire);
        if (ph >= Phase::Start) {
            // Schema and reward_values are immutable once Phase::Start is reached; snapshot base/result in O(1) under mu.
            const RegistrySpec* rs = d_->schema.registry(registry);
            ElementRef elem;
            bool indexed = false;
            if (view > 2 || !resolve_field(rs, &elem, &indexed)) return KILN_ERR_INVALID_ARGUMENT;
            if (d_->env.prepare_live) {
                std::string why;
                if (!live_for_read(&why)) return KILN_ERR_UNAVAILABLE;
            }
            std::shared_ptr<const BaseModel> base;
            std::shared_ptr<const Result> res;
            {
                std::lock_guard lk(d_->mu);
                base = d_->base;
                res = d_->result;
            }
            static const BaseModel kEmptyBase;
            static const Result kEmptyResult;
            return lookup(rs, elem, indexed, base ? *base : kEmptyBase, res ? *res : kEmptyResult);
        }
        std::lock_guard lk(d_->mu);
        if (phase_.load(std::memory_order_acquire) >= Phase::Start) continue;
        const RegistrySpec* rs = d_->schema.registry(registry);
        ElementRef elem;
        bool indexed = false;
        if (view > 2 || !resolve_field(rs, &elem, &indexed)) return KILN_ERR_INVALID_ARGUMENT;
        const Phase cur = phase_.load(std::memory_order_acquire);
        if (view == 2 && cur != Phase::Start && cur != Phase::WorldLoad) return KILN_ERR_UNAVAILABLE;
        if (view == 0 && cur == Phase::None) return KILN_ERR_UNAVAILABLE;
        static const BaseModel kEmptyBase;
        static const Result kEmptyResult;
        return lookup(rs, elem, indexed, d_->base ? *d_->base : kEmptyBase, d_->result ? *d_->result : kEmptyResult);
    }
}

KilnResult Runner::select(uint32_t view, const std::string& registry, const std::string& selector, std::string* out) {
    if (view != 1 && declared::is_declared_name(registry)) {  // G13: the Host's entries (an id glob; where/has are the stage view's)
        const json s = json::parse(selector, nullptr, false);
        const std::string glob = s.is_string() ? s.get<std::string>() : s.is_object() && s.contains("id") && s["id"].is_string() ? s["id"].get<std::string>() : "*";
        return static_cast<KilnResult>(d_->decl().select(view, registry, glob, out));
    }
    const json s = json::parse(selector, nullptr, false);
    std::string glob;
    std::vector<std::string> has, has_not;
    if (s.is_string()) glob = s.get<std::string>();
    else if (s.is_object() && s.contains("id") && s["id"].is_string()) {
        glob = s["id"].get<std::string>();
        if (s.contains("where")) return KILN_ERR_UNAVAILABLE;  // P2
        if (s.contains("has")) has = s["has"].get<std::vector<std::string>>();
        if (s.contains("hasNot")) has_not = s["hasNot"].get<std::vector<std::string>>();
    } else {
        return KILN_ERR_INVALID_ARGUMENT;
    }
    auto scan = [&](const BaseModel& base, const Result& res) -> KilnResult {
        json ids = json::array();
        auto take = [&](const std::string& id, const std::set<std::string>& traits) {
            if (!glob_ci(glob, id)) return;
            for (const std::string& t : has)
                if (!traits.count(t)) return;
            for (const std::string& t : has_not)
                if (traits.count(t)) return;
            ids.push_back(id);
        };
        std::set<std::string> removed;
        if (view == 2)
            for (const EntryRef& e : res.removed)
                if (e.registry == registry) removed.insert(e.id);
        if (const auto reg = base.registries.find(registry); reg != base.registries.end())
            for (const BaseModel::Entry& e : reg->second)
                if (e.removed_in.empty() && !removed.count(e.id)) take(e.id, e.traits);
        if (view == 2)
            for (const EntryRef& a : res.added)
                if (a.registry == registry && !removed.count(a.id)) {
                    const auto definition = res.definitions.find(a);
                    take(a.id, definition == res.definitions.end() ? std::set<std::string>{} : definition->second.traits);
                }
        return *out = ids.dump(), KILN_OK;
    };
    if (view == 1) {
        std::lock_guard lk(d_->mu);
        if (!d_->schema.registry(registry)) return KILN_ERR_INVALID_ARGUMENT;
        if (!(d_->stage_thread_set && d_->stage_thread == std::this_thread::get_id())) return KILN_ERR_WRONG_THREAD;
        if (!d_->turn || !d_->turn->view) return KILN_ERR_UNAVAILABLE;
        json ids = json::array();
        for (const std::string& id : d_->turn->view->ids(registry)) {
            if (!glob_ci(glob, id)) continue;
            bool ok = true;
            for (const std::string& t : has) if (!d_->turn->view->has_trait(registry, id, t)) { ok = false; break; }
            if (ok) for (const std::string& t : has_not) if (d_->turn->view->has_trait(registry, id, t)) { ok = false; break; }
            if (ok) ids.push_back(id);
        }
        return *out = ids.dump(), KILN_OK;
    }
    for (;;) {
        const Phase ph = phase_.load(std::memory_order_acquire);
        if (ph >= Phase::Start) {
            if (!d_->schema.registry(registry) || view > 2) return KILN_ERR_INVALID_ARGUMENT;
            if (d_->env.prepare_live) {
                std::string why;
                if (!live_for_read(&why)) return KILN_ERR_UNAVAILABLE;
            }
            std::shared_ptr<const BaseModel> base;
            std::shared_ptr<const Result> res;
            {
                std::lock_guard lk(d_->mu);
                base = d_->base;
                res = d_->result;
            }
            static const BaseModel kEmptyBase;
            static const Result kEmptyResult;
            return scan(base ? *base : kEmptyBase, res ? *res : kEmptyResult);
        }
        std::lock_guard lk(d_->mu);
        if (phase_.load(std::memory_order_acquire) >= Phase::Start) continue;
        if (!d_->schema.registry(registry) || view > 2) return KILN_ERR_INVALID_ARGUMENT;
        const Phase cur = phase_.load(std::memory_order_acquire);
        if (cur == Phase::None || (view == 2 && cur != Phase::Start && cur != Phase::WorldLoad)) return KILN_ERR_UNAVAILABLE;
        static const BaseModel kEmptyBase;
        static const Result kEmptyResult;
        return scan(d_->base ? *d_->base : kEmptyBase, d_->result ? *d_->result : kEmptyResult);
    }
}

KilnResult Runner::report_json(std::string* out) {
    std::shared_ptr<const Impl::ReportJob> job;
    std::shared_ptr<const std::string> cached;
    {
        std::lock_guard lk(d_->mu);
        const Phase ph = phase_.load(std::memory_order_acquire);
        if (ph != Phase::Start && ph != Phase::WorldLoad) return KILN_ERR_UNAVAILABLE;
        if (!d_->report_job || d_->report_job->seq <= d_->report_built) cached = d_->report;
        else job = d_->report_job;  // a live report the writer has not made yet: made here, outside the lock
    }
    if (!job) {
        *out = cached ? *cached : std::string();
        return KILN_OK;
    }
    auto text = std::make_shared<const std::string>(report_dump(d_->report_doc(*job)));
    std::shared_ptr<const std::string> old_report;
    {
        std::lock_guard lk(d_->mu);
        if (job->seq > d_->report_built) {
            old_report = std::exchange(d_->report, text);
            d_->report_built = job->seq;
            cached = text;
        } else {
            cached = d_->report;
        }
    }
    old_report.reset();
    *out = cached ? *cached : std::string();  // this job's text, or a newer one made meanwhile
    return KILN_OK;
}

void Runner::set_hook_lines(std::vector<Line> lines) {
    auto same = [](const std::vector<Line>& a, const std::vector<Line>& b) {
        if (a.size() != b.size()) return false;
        for (size_t i = 0; i < a.size(); ++i)
            if (a[i].field != b[i].field || a[i].kind != b[i].kind || a[i].winner != b[i].winner || a[i].loser != b[i].loser ||
                a[i].certainty != b[i].certainty || a[i].text != b[i].text)
                return false;
        return true;
    };
    // Fast no-op check outside mu (O(1) shared_ptr copy under mu; zero allocations when unchanged).
    {
        std::shared_ptr<const std::vector<Line>> cur_hooks;
        {
            std::lock_guard lk(d_->mu);
            cur_hooks = d_->hook_lines_snap;
        }
        if (cur_hooks && same(lines, *cur_hooks)) return;
    }
    // Prepare the immutable snapshot and ReportJob shell outside mu, then commit in one O(1) critical section
    // (no retry loop, so concurrent publish() storms can never starve or livelock set_hook_lines()).
    auto next_hook_snap = std::make_shared<const std::vector<Line>>(lines);
    auto job = std::make_shared<Impl::ReportJob>();
    job->written = d_->env.now ? d_->env.now() : "";
    std::vector<Line> old_hook_lines;
    std::shared_ptr<const std::vector<Line>> old_hook_snap;
    std::shared_ptr<const Impl::ReportJob> old_job;
    {
        std::lock_guard lk(d_->mu);
        if (d_->hook_lines_snap && same(*next_hook_snap, *d_->hook_lines_snap)) return;
        const Phase ph = phase_.load(std::memory_order_acquire);
        if (ph != Phase::Start && ph != Phase::WorldLoad) {
            old_hook_lines = std::exchange(d_->meta.hook_lines, std::move(lines));
            old_hook_snap = std::exchange(d_->hook_lines_snap, std::move(next_hook_snap));
            d_->counts.conflicts = static_cast<uint32_t>((d_->result ? d_->result->lines.size() : 0) + d_->hook_lines_snap->size());
            d_->sync_snapshot();
            return;  // the start's report (finish) takes them
        }
        const size_t hook_n = next_hook_snap->size();
        job->result = d_->result ? d_->result : d_->empty_result;
        job->start_meta = d_->start_meta;
        job->base_meta = d_->base_meta;
        job->saves = d_->latest_saves;
        job->hook_lines = next_hook_snap;
        job->generation = d_->meta.generation;
        job->world_load = d_->meta.world_load;
        job->seq = ++d_->report_seq;
        old_hook_snap = std::exchange(d_->hook_lines_snap, std::move(next_hook_snap));
        d_->counts.conflicts = static_cast<uint32_t>(job->result->lines.size() + hook_n);
        old_job = std::exchange(d_->report_job, std::move(job));
        d_->sync_snapshot();
    }
    old_job.reset();
    old_hook_snap.reset();
    old_hook_lines.clear();
    if (d_->env.post_report) d_->env.post_report([d = d_.get()] { d->write_live_report(); });
    else d_->write_live_report();
}

std::string Runner::winner_of(const FieldRef& ref) const {
    if (phase_.load(std::memory_order_acquire) >= Phase::Start) {
        std::shared_ptr<const Result> res;
        {
            std::lock_guard lk(d_->mu);
            res = d_->result;
        }
        if (!res) return {};
        const auto it = res->fields.find(ref);
        return it == res->fields.end() ? std::string() : it->second.winner;
    }
    std::lock_guard lk(d_->mu);
    if (!d_->result) return {};
    const auto it = d_->result->fields.find(ref);
    return it == d_->result->fields.end() ? std::string() : it->second.winner;
}

}  // namespace kc::registry::stage
