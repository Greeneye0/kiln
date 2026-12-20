// SPDX-License-Identifier: MIT
// kiln.content registry stage: registry.json (report.h).
// gate: exempt kiln record (registry.json, the Conflicts model: Kiln's own record of the stage's result and the Gate's report;
// no game memory: write_value writes JSON rows)
#include "report.h"

#include <cstring>
#include <functional>

#include <algorithm>
#include <map>
#include <optional>
#include <set>

namespace kc::registry {

namespace {

const char* applies_name(Applies a) { return a == Applies::Now ? "now" : a == Applies::WorldLoad ? "worldLoad" : "restart"; }

json list_json(const std::vector<Value>& list, size_t cap) {
    json values = json::array();
    for (size_t i = 0; i < std::min(list.size(), cap); ++i) values.push_back(list[i].to_json());
    return values;
}

void write_value(json& row, const char* key, const Value& value, const char* omitted_key, size_t cap) {
    if (value.kind == Value::List) {
        row[key] = list_json(value.list, cap);
        if (value.list.size() > cap) row[omitted_key] = value.list.size() - cap;
    } else {
        row[key] = value.to_json();
    }
}

// beneath: the value below this row (the previous row's, or the field's base); spec: the field's (null: none known)
json writer_json(const ChainRow& r, size_t list_cap, const Value& beneath, const FieldSpec* spec) {
    json w = {{"kind", writer_kind_name(r.kind)}};
    if (!r.mod.empty()) w["mod"] = r.mod;
    if (r.who != r.mod) w["who"] = r.who;
    if (r.kind == WriterKind::Registry) {
        w["stage"] = stage_name(r.stage);
        if (!r.source.empty()) w["source"] = r.source;
        w["n"] = r.n;
        if (r.exclusive) w["exclusive"] = true;
        if (r.stand_in) w["standIn"] = true;  // a replayed package's recorded value (effect replay, replay.h)
        // the Gate (decision 5): a row of a mod built for the Gate; its relative op stacks on the value beneath (kiln.worldtables
        // applies such an op over a MaterialTweakBlock's value by it, G11b). A generation-0 row says nothing, as before the Gate
        if (r.generation) w["generation"] = r.generation;
    }
    if (r.front) w["frontEnd"] = true;  // an old path's value the registry's back-end wrote (compose.h OldWrite::front)
    if (!r.raw.empty()) w["raw"] = r.raw;
    if (!r.raw_map.empty()) w["rawMap"] = r.raw_map;  // dev.32 R2d: this named field written as a raw map key
    if (r.element.on)
        w["element"] = r.element.list + "[" + (r.element.all ? std::string("*") : std::to_string(r.element.index)) + "]" +
                       (r.element.leaf.empty() ? "" : "." + r.element.leaf);
    if (r.kind == WriterKind::ArchiveWriter) {
        // no op: kiln-eml's journal names the entry's resource (or, format 2, this field), not what the package did to the
        // field (archive_journal.h)
        w["named"] = r.archive_field ? "field" : "entry";
    } else if (r.list == ListOp::None) {
        if (r.op.set) write_value(w, "op", r.op.value, "opEntriesLeftOut", list_cap);
        else w["op"] = r.op.to_json();
    } else if (r.list == ListOp::Clear) {
        w["list"] = {{"clear", true}};
    } else {
        const char* op = r.list == ListOp::Append ? "append" : r.list == ListOp::Remove ? "remove" : "replace";
        w["list"] = {{op, list_json(r.list_values, list_cap)}};
        if (r.list_values.size() > list_cap) w["listEntriesLeftOut"] = r.list_values.size() - list_cap;
    }
    write_value(w, "value", r.after, "valueEntriesLeftOut", list_cap);
    // The Gate (DESIGN 3.2-3.4, 7.1): a mod built for the Gate says so (absent: 0, every row before the Gate); a relative op
    // of a registry edit names its base: the value beneath (the chain's), or with "base": "game" the game's value, and then
    // what it would give had it stacked on the value beneath (Conflicts shows both). Old paths' rows carry their values only.
    if (r.generation == 1) w["generation"] = 1;
    if ((r.kind == WriterKind::Registry || r.kind == WriterKind::Check) && r.list == ListOp::None && !r.element.on && !r.op.set) {
        w["base"] = r.op.base_game ? "game" : "beneath";
        if (r.op.base_game) {
            if (r.game_base.kind != Value::None) w["gameValue"] = r.game_base.to_json();
            if (spec) {
                Op stacked = r.op;
                stacked.base_game = false;
                Value value;
                std::string why;
                if (op_result(stacked, beneath, *spec, &value, &why)) w["stacked"] = value.to_json();
                else w["stacked"] = "refused: " + why;
            }
        }
    }
    // the check's own rows too are Kiln's: certain; a package from the journal, or a run-time writer from kiln.assets' write
    // records (sfi R3): named; the drift probe: best effort
    w["certainty"] = r.kind == WriterKind::ArchiveWriter || r.kind == WriterKind::Runtime ? "named"
                     : r.kind == WriterKind::Drift                                         ? "bestEffort"
                                                                                           : "certain";
    return w;
}

// What a field row and a conflict line call a place: the Kiln field, or the raw path as written.
std::string field_name(const FieldRef& ref, const FieldOutcome* fo) {
    if (!is_raw_field(ref.field)) return ref.field;
    return fo && !fo->raw.empty() ? fo->raw : ref.field.substr(4);
}

}  // namespace

json report_json(const Schema& schema, const Result& r, const ReportMeta& meta, const ReportCaps& caps) {
    json doc = {{"format", 1}, {"pid", meta.pid}, {"written", meta.written}};
    if (!meta.kiln.empty()) doc["kiln"] = meta.kiln;
    doc["generation"] = meta.generation;
    doc["phase"] = meta.world_load ? "worldLoad" : "start";
    json versions = json::object();
    for (const auto& [name, reg] : schema.registries) versions[name] = reg.version;
    doc["schema"] = {{"registrySchema", schema.format}, {"registries", versions}};
    doc["regmap"] = {{"side", meta.regmap.side}, {"exeSha256", meta.regmap.exe_sha256}, {"verified", meta.regmap.verified}};
    doc["regmap"]["record"] = meta.regmap.record.empty() ? json(nullptr) : json(meta.regmap.record);
    doc["base"] = {{"origin", meta.base.origin}, {"writer", meta.base.writer}};
    if (!meta.base.token.empty()) doc["base"]["token"] = meta.base.token;
    if (meta.base.archive.is_object()) doc["base"]["archive"] = meta.base.archive;
    if (meta.base.template_advisory.is_object()) doc["base"]["templateAdvisory"] = meta.base.template_advisory;
    {
        const auto& jr = meta.base.journal;
        json journal = {{"state", jr.state}, {"packages", jr.packages}, {"entries", jr.entries}, {"truncated", jr.truncated}};
        if (!jr.text.empty()) journal["text"] = jr.text;
        if (!jr.writer.empty()) journal["writer"] = jr.writer;
        doc["base"]["journal"] = std::move(journal);
    }
    json order = json::array();
    for (const ReportMeta::Order& o : meta.order) {
        json row = {{"mod", o.mod}, {"version", o.version}};
        if (!o.edits_hash.empty()) row["editsHash"] = o.edits_hash;
        order.push_back(std::move(row));
    }
    doc["order"] = std::move(order);
    doc["orderSource"] = meta.order_source;
    if (!meta.boot_sync.is_null()) doc["bootSync"] = meta.boot_sync;
    if (meta.plan.hash.empty()) {
        doc["plan"] = nullptr;
    } else {
        doc["plan"] = {{"hash", meta.plan.hash}, {"file", meta.plan.file}};
        doc["plan"]["previous"] = meta.plan.previous.empty() ? json(nullptr) : json(meta.plan.previous);
    }
    doc["rollback"] = meta.rollback.is_object() ? meta.rollback : json(nullptr);
    if (meta.saves.is_array() && !meta.saves.empty()) doc["saves"] = meta.saves;
    if (meta.migrated.is_array() && !meta.migrated.empty()) doc["migrated"] = meta.migrated;
    if (meta.front_ends.is_array() && !meta.front_ends.empty()) doc["frontEnds"] = meta.front_ends;
    if (meta.replay.is_array() && !meta.replay.empty()) doc["replay"] = meta.replay;

    std::set<EntryRef> added(r.added.begin(), r.added.end());
    size_t writers_cut = 0;
    json fields = json::array();
    for (const auto& [ref, fo] : r.fields) {
        if (fields.size() >= caps.fields) break;
        const RegistrySpec* reg = schema.registry(ref.registry);
        const FieldSpec* spec = is_raw_field(ref.field) || (is_map_key(ref.field) && fo.raw_spec) ? fo.raw_spec.get() : (reg ? reg->field(ref.field) : nullptr);
        json row = {{"registry", ref.registry}, {"id", ref.id}, {"field", field_name(ref, &fo)}};
        if (is_raw_field(ref.field)) row["raw"] = true;
        if (is_map_key(ref.field)) row["rawMap"] = true;  // dev.32 R2d: a raw map key's own chain (the raw tier)
        row["applies"] = applies_name(spec ? spec->applies : Applies::Restart);
        const std::string origin = added.count({ref.registry, ref.id}) ? "added" : meta.origin ? meta.origin(ref) : "archive";
        row["base"] = {{"origin", origin}};
        write_value(row["base"], "value", fo.base, "entriesLeftOut", caps.list_entries);
        json writers = json::array();
        const size_t skip = fo.chain.size() > caps.writers ? fo.chain.size() - caps.writers : 0;  // the last ones decide the result
        for (size_t k = skip; k < fo.chain.size(); ++k)
            writers.push_back(writer_json(fo.chain[k], caps.list_entries, k ? fo.chain[k - 1].after : fo.base, spec));
        row["writers"] = std::move(writers);
        if (skip) row["writersLeftOut"] = skip;
        writers_cut += skip;
        write_value(row, "result", fo.result, "resultEntriesLeftOut", caps.list_entries);
        if (!fo.formula_inputs.empty()) row["formulaInputs"] = fo.formula_inputs;
        row["winner"] = fo.winner.empty() ? json(nullptr) : json(fo.winner);
        if (ref.registry == "fog") {
            const auto sample = r.fog_samples.find(ref.field);
            if (sample != r.fog_samples.end()) {
                const auto& [value, winner] = sample->second;
                row["result"] = value ? json(*value) : json(nullptr);
                row["winner"] = value && !winner.empty() ? json(winner) : json(nullptr);
            }
        }
        fields.push_back(std::move(row));
    }
    doc["fields"] = std::move(fields);

    json conflicts = json::array();
    std::vector<const Line*> lines;
    lines.reserve(r.lines.size() + meta.hook_lines.size());
    for (const Line& l : r.lines) lines.push_back(&l);
    for (const Line& l : meta.hook_lines) lines.push_back(&l);
    for (const Line* lp : lines) {
        const Line& l = *lp;
        if (conflicts.size() >= caps.conflicts) break;
        const auto fo = r.fields.find(l.field);
        json row = {{"field", l.field.registry + "[" + l.field.id + "]." + field_name(l.field, fo == r.fields.end() ? nullptr : &fo->second)},
                    {"registry", l.field.registry},
                    {"id", l.field.id},
                    {"kind", line_kind_name(l.kind)}};
        row["winner"] = l.winner.empty() ? json(nullptr) : json(l.winner);
        row["loser"] = l.loser.empty() ? json(nullptr) : json(l.loser);
        row["certainty"] = certainty_name(l.certainty);
        row["text"] = l.text;
        if (is_raw_field(l.field.field)) row["raw"] = true;
        if (!l.raw_map.empty()) row["rawMap"] = l.raw_map;  // dev.32 R2d: a raw map key either side named
        conflicts.push_back(std::move(row));
    }
    doc["conflicts"] = std::move(conflicts);

    json refused = json::array(), skipped = json::array();
    const size_t errors = refusal_count(r.refused), skips = r.refused.size() - errors;
    for (const Refusal& x : r.refused) {
        json& target = client_only_skip(x) ? skipped : refused;
        if (target.size() >= caps.refused) continue;
        json row = {{"mod", x.mod}, {"source", x.source}, {"stage", stage_name(x.stage)}, {"n", x.n}, {"reason", x.reason}};
        if (!x.registry.empty()) row["registry"] = x.registry;
        if (!x.id.empty()) row["id"] = x.id;
        if (!x.field.empty()) row["field"] = x.field;
        if (x.raw) row["raw"] = true;
        if (is_map_key(x.field)) row["rawMap"] = true;  // dev.32 R2d: an edit of a raw map key
        target.push_back(std::move(row));
    }
    doc["refused"] = std::move(refused);
    if (skips) doc["skipped"] = std::move(skipped);

    auto entries = [&](const std::vector<EntryRef>& list, bool adding) {
        json a = json::array();
        for (const EntryRef& e : list) {
            if (a.size() >= caps.entries) break;
            json row = {{"registry", e.registry}, {"id", e.id},
                {"state", meta.world_load ? (adding ? "registered" : e.registry == "loot" ? "disabled" : "hidden") : "pendingWorld"}};
            if (adding) {
                if (const auto d = r.definitions.find(e); d != r.definitions.end()) {
                    row["mod"] = d->second.mod; row["source"] = d->second.source; row["n"] = d->second.n;
                    row["like"] = d->second.like; row["base"] = d->second.base;
                    // 32.37 lane G: the shown texts it was given ({"name": {"*": ..., "de": ...}}), and who wrote each
                    if (!d->second.texts.empty()) row["texts"] = d->second.texts, row["textsBy"] = d->second.texts_by;
                }
            } else if (const auto removal = r.removals.find(e); removal != r.removals.end()) {
                row["mod"] = removal->second.mod; row["source"] = removal->second.source;
                row["n"] = removal->second.n; row["reason"] = removal->second.reason;
            }
            a.push_back(std::move(row));
        }
        return a;
    };
    doc["added"] = entries(r.added, true);
    doc["removed"] = entries(r.removed, false);
    // 0.2.0-dev.33.3 F: game entries' own texts ("gameTexts"), who shows each and every mod that gave one; left out when none
    if (!r.game_texts.empty()) {
        json g = json::array();
        for (const auto& [ref, t] : r.game_texts) {
            if (g.size() >= caps.entries) break;
            g.push_back({{"registry", ref.registry}, {"id", ref.id}, {"texts", t.texts}, {"by", t.by}, {"mods", t.mods}});
        }
        doc["gameTexts"] = std::move(g);
    }

    doc["counts"] = {{"fields", r.fields.size()}, {"conflicts", lines.size()}, {"refused", errors}, {"added", r.added.size()}, {"removed", r.removed.size()}};
    // refused rows that wait for a restart (the stable token RESTART_REQUIRED_TOKEN first): what a reload, a live edit or a
    // runtime pass left for the next start. Counted over every row, also those the refused cap leaves out.
    doc["counts"]["restartRequired"] = std::count_if(r.refused.begin(), r.refused.end(), [](const Refusal& x) { return restart_required(x); });
    doc["truncated"] = {{"fields", r.fields.size() - doc["fields"].size()},
                        {"conflicts", lines.size() - doc["conflicts"].size()},
                        {"refused", errors - doc["refused"].size()},
                        {"added", r.added.size() - doc["added"].size()},
                        {"removed", r.removed.size() - doc["removed"].size()},
                        {"writers", writers_cut}};
    if (!r.game_texts.empty()) {
        doc["counts"]["gameTexts"] = r.game_texts.size();
        doc["truncated"]["gameTexts"] = r.game_texts.size() - doc["gameTexts"].size();
    }
    if (skips) {
        doc["counts"]["skipped"] = skips;
        doc["truncated"]["skipped"] = skips - doc["skipped"].size();
    }
    return doc;
}

// ---- names (report.h) ----

bool complete_name(const char* buf, size_t capacity, size_t length) {
    return length != 0 && length < capacity && buf[length] == '\0' && !std::memchr(buf, '\0', length);
}

const char* name_source_word(uint32_t source) {
    switch (source) {
        case 0: return "derived";  // KILN_REGISTRY_NAME_DERIVED
        case 1: return "game";     // KILN_REGISTRY_NAME_GAME
        case 2: return "catalog";  // KILN_REGISTRY_NAME_CATALOG
        case 3: return "mod";      // KILN_REGISTRY_NAME_MOD
        default: return nullptr;
    }
}

namespace {
constexpr const char* kNamedRows[] = {"fields", "conflicts", "refused", "added", "removed"};
}  // namespace

namespace {
// 32.37 lane G review: an entry a mod added through the registry is named as its DisplayName names it once the world has it, from the
// composed result itself, so registry.json says so already at the start (the names callback is asked before kiln.content has the
// entry's definition, when it could only make a name from the id): its own name (the add's or a later edit's text: "en", else the
// every-language one, else its first language's), else its like entry's name (the copy keeps the like's loca tag). An entry an older
// front-end defined (a block, NewContent.Register, kiln.gamedata define: "source" front-end:...) keeps the callback's name: its
// definition names it.
struct AddedRow {
    std::string name, like;  // name: its own text ("" none); like: the entry it copies ("" none)
    bool front_end = false;
};

std::string own_name(const json& row) {
    const auto texts = row.find("texts");
    if (texts == row.end() || !texts->is_object()) return {};
    const auto name = texts->find("name");
    if (name == texts->end() || !name->is_object() || name->empty()) return {};
    for (const char* k : {"en", "*"})
        if (const auto t = name->find(k); t != name->end() && t->is_string() && !t->get_ref<const std::string&>().empty()) return t->get<std::string>();
    for (const auto& [k, t] : name->items())
        if (t.is_string() && !t.get_ref<const std::string&>().empty()) return t.get<std::string>();
    return {};
}
}  // namespace

void add_names(json& doc, const NameFn& names) {
    if (!names || !doc.is_object()) return;
    std::map<std::pair<std::string, std::string>, AddedRow> added;
    if (const auto rows = doc.find("added"); rows != doc.end() && rows->is_array())
        for (const json& row : *rows) {
            if (!row.is_object() || !row.contains("registry") || !row.contains("id") || !row["registry"].is_string() || !row["id"].is_string()) continue;
            AddedRow a;
            a.name = own_name(row);
            if (const auto like = row.find("like"); like != row.end() && like->is_string()) a.like = like->get<std::string>();
            if (const auto src = row.find("source"); src != row.end() && src->is_string()) a.front_end = src->get_ref<const std::string&>().rfind("front-end:", 0) == 0;
            added[{row["registry"].get<std::string>(), row["id"].get<std::string>()}] = std::move(a);
        }
    std::map<std::pair<std::string, std::string>, std::optional<std::pair<std::string, std::string>>> known;  // once per entry
    // the callback's name of an entry, asked once; never throws
    std::function<const std::optional<std::pair<std::string, std::string>>&(const std::string&, const std::string&, int)> name_of;
    name_of = [&](const std::string& reg, const std::string& id, int depth) -> const std::optional<std::pair<std::string, std::string>>& {
        auto [at, fresh] = known.try_emplace({reg, id});
        if (!fresh) return at->second;
        const auto a = added.find({reg, id});
        if (a != added.end() && !a->second.front_end) {
            if (!a->second.name.empty()) return at->second = std::make_pair(a->second.name, std::string("mod"));
            // its like entry's name (a copy of a copy: that one's), at most a few steps (a cycle is no entry the stage adds)
            if (!a->second.like.empty() && a->second.like != id && depth < 8)
                if (const auto& like = name_of(reg, a->second.like, depth + 1)) return at->second = like;  // map nodes stay put
        }
        std::string name, source;
        bool ok = false;
        try {
            ok = names(reg, id, &name, &source);
        } catch (...) {
            ok = false;  // never into the writer: that entry has no name
        }
        if (ok && !name.empty() && !source.empty()) at->second = std::make_pair(std::move(name), std::move(source));
        return at->second;
    };
    for (const char* list : kNamedRows) {
        const auto rows = doc.find(list);
        if (rows == doc.end() || !rows->is_array()) continue;
        for (json& row : *rows) {
            if (!row.is_object()) continue;
            const auto reg = row.find("registry"), id = row.find("id");
            if (reg == row.end() || id == row.end() || !reg->is_string() || !id->is_string() || id->get_ref<const std::string&>().empty()) continue;
            if (const auto& n = name_of(reg->get<std::string>(), id->get<std::string>(), 0)) {
                row["displayName"] = n->first;
                row["displayNameSource"] = n->second;
            }
        }
    }
}

std::string fit_report_names(std::string text, size_t limit) {
    if (text.size() <= limit) return text;
    json doc = json::parse(text, nullptr, false);
    if (!doc.is_object()) return text;
    std::vector<json*> named;
    for (const char* list : kNamedRows) {
        auto rows = doc.find(list);
        if (rows == doc.end() || !rows->is_array()) continue;
        for (json& row : *rows)
            if (row.is_object() && row.contains("displayName") && row.contains("displayNameSource")) named.push_back(&row);
    }
    if (named.empty()) return text;
    std::string compact = doc.dump();
    if (compact.size() <= limit) return compact;
    for (json* row : named) {
        row->erase("displayName");
        row->erase("displayNameSource");
    }
    compact = doc.dump();
    // The original data alone exceeds the limit. Keep the complete report for file readers.
    if (compact.size() <= limit) return compact;
    return text;
}

// ---- the Gate's members (report.h) ----

std::pair<std::string, std::string> removal_outcome(const std::string& text) {
    static const char* const words[] = {"reverted", "kept", "drifted", "parked", "dropped", "released", "pending", "uncertain", "restored", "unpatched"};
    for (const char* w : words) {
        const std::string word = w;
        if (text == word) return {word, ""};
        if (text.rfind(word + ": ", 0) == 0) return {word, text.substr(word.size() + 2)};
        if (text.size() > word.size() + 2 && text.compare(text.size() - word.size() - 2, std::string::npos, ": " + word) == 0)
            return {word, text.substr(0, text.size() - word.size() - 2)};
    }
    return {"other", text};
}

namespace {

// the first `cap` rows of a list member (a missing or non-list one: none); *cut: the rows left out
json first_rows(const json& from, const char* key, size_t cap, size_t* cut) {
    json out = json::array();
    *cut = 0;
    if (!from.is_object()) return out;
    const auto it = from.find(key);
    if (it == from.end() || !it->is_array()) return out;
    for (const json& row : *it) {
        if (!row.is_object()) continue;
        if (out.size() < cap) out.push_back(row);
        else ++*cut;
    }
    return out;
}
json capped_writers(json row, size_t cap) {
    if (row.contains("writers") && row["writers"].is_array() && row["writers"].size() > cap) {
        const size_t n = row["writers"].size();
        json w = json::array();
        for (size_t i = 0; i < cap; ++i) w.push_back(row["writers"][i]);
        row["writers"] = std::move(w);
        row["writersLeftOut"] = n - cap;
    }
    return row;
}
uint64_t count_of(const json& row, const char* key) {
    const auto it = row.find(key);
    return it != row.end() && it->is_number_unsigned() ? it->get<uint64_t>() : it != row.end() && it->is_number_integer() && it->get<int64_t>() > 0 ? static_cast<uint64_t>(it->get<int64_t>()) : 0;
}
std::string text_of(const json& row, const char* key) {
    const auto it = row.find(key);
    return it != row.end() && it->is_string() ? it->get<std::string>() : std::string();
}

}  // namespace

json gate_members(const GateInputs& in, const GateCaps& caps) {
    json out = json::object();
    const json& g = in.gate;
    if (g.is_object()) {
        json gate = {{"format", 1}, {"written", in.written}};
        gate["worlds"] = g.contains("gate") && g["gate"].is_object() ? g["gate"] : json::object();
        gate["holdsEnabled"] = g.value("holdsEnabled", true);
        json truncated = json::object();
        size_t cut = 0;
        gate["owners"] = first_rows(g, "owners", caps.rows, &cut);
        if (cut) truncated["owners"] = cut;
        // a removal's outcome word apart from the Gate's detail; counted over every row
        json removals = json::array();
        std::map<std::string, uint64_t> outcomes;
        size_t removals_cut = 0;
        if (g.contains("removed") && g["removed"].is_array())
            for (const json& r : g["removed"]) {
                if (!r.is_object()) continue;
                auto [word, detail] = removal_outcome(text_of(r, "outcome"));
                ++outcomes[word];
                if (removals.size() >= caps.rows) {
                    ++removals_cut;
                    continue;
                }
                json row = {{"mod", text_of(r, "mod")}, {"ref", text_of(r, "ref")}, {"outcome", word}};
                if (!detail.empty()) row["detail"] = detail;
                if (r.contains("who") && r["who"].is_string() && !r["who"].get<std::string>().empty()) row["who"] = r["who"];
                if (r.contains("why") && r["why"].is_string()) row["detail"] = r["why"];
                if (r.contains("step") && r["step"].is_number()) row["step"] = r["step"];
                removals.push_back(std::move(row));
            }
        gate["removals"] = std::move(removals);
        if (removals_cut) truncated["removals"] = removals_cut;
        gate["sameTurn"] = first_rows(g, "sameTurn", caps.rows, &cut);
        const size_t same_turn = gate["sameTurn"].size() + cut;
        if (cut) truncated["sameTurn"] = cut;
        gate["refusals"] = first_rows(g, "refusals", caps.rows, &cut);
        if (cut) truncated["refusals"] = cut;

        // instance rows: as the Gate aggregates them, writers capped
        json instance = json::array();
        uint64_t once = 0;
        std::set<std::string> hold_mods;
        size_t instance_cut = 0;
        if (g.contains("instance") && g["instance"].is_array())
            for (const json& row : g["instance"]) {
                if (!row.is_object()) continue;
                if (row.contains("writers") && row["writers"].is_array())
                    for (const json& w : row["writers"]) {
                        if (!w.is_object()) continue;
                        const std::string kind = text_of(w, "kind");
                        if (kind == "once") once += count_of(w, "keys");
                        if (kind.rfind("hold:", 0) == 0) hold_mods.insert(text_of(w, "who"));
                    }
                if (instance.size() < caps.rows) instance.push_back(capped_writers(row, caps.writers));
                else ++instance_cut;
            }
        if (instance_cut) truncated["instance"] = instance_cut;
        out["gate"] = std::move(gate);
        out["instance"] = std::move(instance);

        json raw = first_rows(g, "raw", caps.rows, &cut);
        const size_t raw_all = raw.size() + cut;
        if (cut) truncated["raw"] = cut;
        out["raw"] = std::move(raw);

        // events: one row per event kind and field ("<registry>[event].<field>"), its writers in the Gate's order
        json events = json::array();
        std::map<std::string, size_t> at;
        size_t events_cut = 0;
        if (g.contains("events") && g["events"].is_array())
            for (const json& e : g["events"]) {
                if (!e.is_object()) continue;
                const std::string ref = text_of(e, "field");
                auto it = at.find(ref);
                if (it == at.end()) {
                    if (events.size() >= caps.rows) {
                        ++events_cut;
                        continue;
                    }
                    const size_t lb = ref.find('['), dot = ref.find("].");
                    json row = {{"ref", ref}, {"event", lb == std::string::npos ? ref : ref.substr(0, lb)},
                                {"field", dot == std::string::npos ? std::string() : ref.substr(dot + 2)}, {"writers", json::array()}};
                    it = at.emplace(ref, events.size()).first;
                    events.push_back(std::move(row));
                }
                json& row = events[it->second];
                if (row["writers"].size() >= caps.writers) {
                    row["writersLeftOut"] = row.value("writersLeftOut", 0) + 1;
                    continue;
                }
                json w = {{"who", text_of(e, "who")}, {"writes", count_of(e, "writes")}, {"overridden", count_of(e, "overridden")}};
                if (!text_of(e, "overriddenBy").empty()) w["overriddenBy"] = e["overriddenBy"];
                row["writers"].push_back(std::move(w));
            }
        if (events_cut) truncated["events"] = events_cut;
        out["events"] = std::move(events);

        // actions: kiln.gate.actions' records (every call, noted ones of old APIs too); without them the Gate's queued counts
        json actions = json::array();
        std::map<std::string, size_t> act_at;
        size_t actions_cut = 0;
        auto add_action = [&](const std::string& name, json w) {
            auto it = act_at.find(name);
            if (it == act_at.end()) {
                if (actions.size() >= caps.rows) return void(++actions_cut);
                it = act_at.emplace(name, actions.size()).first;
                actions.push_back({{"action", name}, {"writers", json::array()}});
            }
            json& row = actions[it->second];
            if (row["writers"].size() >= caps.writers) row["writersLeftOut"] = row.value("writersLeftOut", 0) + 1;
            else row["writers"].push_back(std::move(w));
        };
        if (in.actions.is_object() && in.actions.contains("actions") && in.actions["actions"].is_array()) {
            for (const json& a : in.actions["actions"])
                if (a.is_object())
                    add_action(text_of(a, "action"), {{"who", text_of(a, "who")}, {"calls", count_of(a, "calls")}, {"noted", count_of(a, "noted")},
                                                      {"refused", count_of(a, "refused")}, {"pending", count_of(a, "pending")}, {"slow", count_of(a, "slow")}});
        } else if (g.contains("actions") && g["actions"].is_array()) {
            for (const json& a : g["actions"])
                if (a.is_object()) add_action(text_of(a, "action"), {{"who", text_of(a, "who")}, {"calls", count_of(a, "count")}});
        }
        if (actions_cut) truncated["actions"] = actions_cut;
        out["actions"] = std::move(actions);

        json loaders = first_rows(g, "loaders", caps.rows, &cut);
        uint64_t best_effort = 0;
        for (const json& l : loaders) best_effort += l.value("bestEffort", false) || text_of(l, "ownCode") == "bestEffort";
        if (cut) truncated["loaders"] = cut;
        out["loaders"] = std::move(loaders);

        uint64_t holds = 0;
        for (const auto& [side, w] : out["gate"]["worlds"].items())
            if (w.is_object()) holds += count_of(w, "holds");
        json counts = {{"holds", holds}, {"holdMods", hold_mods.size()}, {"once", once}, {"raw", raw_all}, {"sameTurn", same_turn}, {"bestEffort", best_effort}};
        for (const char* w : {"reverted", "kept", "drifted", "parked", "dropped", "released", "pending", "uncertain", "restored", "unpatched", "other"})
            counts[w] = outcomes.count(w) ? outcomes[w] : 0;
        out["gate"]["counts"] = std::move(counts);
        out["gate"]["truncated"] = std::move(truncated);
    }
    if (in.declared.is_array() && !in.declared.empty()) {
        json declared = json::array();
        for (const json& d : in.declared)
            if (d.is_object() && declared.size() < caps.rows) declared.push_back(d);
        out["declared"] = std::move(declared);
    }
    if (in.game_functions.is_object()) {
        const json& gf = in.game_functions;
        json out_gf = {{"format", gf.value("format", 1)}};
        out_gf["counts"] = gf.contains("counts") && gf["counts"].is_object() ? gf["counts"] : json::object();
        size_t fn_cut = 0, cf_cut = 0;
        out_gf["functions"] = first_rows(gf, "functions", caps.rows, &fn_cut);
        out_gf["conflicts"] = first_rows(gf, "conflicts", caps.rows, &cf_cut);
        if (fn_cut || cf_cut) {
            json gf_trunc = json::object();
            if (fn_cut) gf_trunc["functions"] = fn_cut;
            if (cf_cut) gf_trunc["conflicts"] = cf_cut;
            out_gf["truncated"] = std::move(gf_trunc);
        }
        out["gameFunctions"] = std::move(out_gf);
    }
    return out;
}

std::string gate_members_key(const json& members) {
    json k = members;
    if (k.contains("gate") && k["gate"].is_object()) k["gate"].erase("worlds"), k["gate"].erase("written");
    return k.dump(-1, ' ', false, json::error_handler_t::replace);
}

std::string splice_members(const std::string& text, const json& members) {
    const size_t close = text.find_last_of('}');
    if (close == std::string::npos || !members.is_object() || members.empty()) return text;
    const size_t before = close == 0 ? std::string::npos : text.find_last_not_of(" \t\r\n", close - 1);
    bool empty = before == std::string::npos || text[before] == '{';
    std::string add;
    for (const char* name : {"gate", "instance", "raw", "events", "actions", "loaders", "declared", "gameFunctions"}) {
        const auto it = members.find(name);
        if (it == members.end()) continue;
        add += std::string(empty ? "" : ",") + "\"" + name + "\":" + it->dump(-1, ' ', false, json::error_handler_t::replace);
        empty = false;
    }
    return text.substr(0, close) + add + text.substr(close);
}

std::vector<std::string> report_log(const Result& r, const ReportCaps& caps) {
    std::vector<std::string> out;
    const size_t all = r.lines.size() + r.refused.size();
    if (all == 0) return out;
    // refusals first: an edit that did not apply is what an author needs to see, even behind many conflicts
    for (bool skips : {false, true})
        for (const Refusal& x : r.refused) {
            if (out.size() >= caps.log) break;
            if (client_only_skip(x) != skips) continue;
            out.push_back(std::string(skips ? "registry: skipped " : "registry: refused ") + x.mod + " " +
                          (x.source.empty() ? std::string("(no source)") : x.source) + " #" + std::to_string(x.n) + " (" +
                          stage_name(x.stage) + "): " + x.reason);
        }
    for (const Line& l : r.lines) {
        if (out.size() >= caps.log) break;
        out.push_back("registry: " + std::string(line_kind_name(l.kind)) + ": " + l.text);
    }
    const size_t left = all - out.size();
    const size_t errors = refusal_count(r.refused), skips = r.refused.size() - errors;
    std::string total = "registry: " + std::to_string(r.lines.size()) + (r.lines.size() == 1 ? " conflict, " : " conflicts, ") + std::to_string(errors) +
                        (errors == 1 ? " refused edit" : " refused edits");
    if (skips) total += ", " + std::to_string(skips) + " client-only edit(s) skipped";
    total += left ? "; " + std::to_string(left) + " not in kiln.log: state/registry.json has them all" : "; state/registry.json has them all";
    out.push_back(std::move(total));
    return out;
}

}  // namespace kc::registry
