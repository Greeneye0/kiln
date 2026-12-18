// SPDX-License-Identifier: MIT
// The overlap report and the rule outcomes (compat.h): pure functions over a hook map document, chain entries,
// ShroudForge's status text and the facts of one start.
#include <algorithm>
#include <cctype>

#include "compat.h"
#include "hook_owner.h"
#include "module_place.h"

namespace kiln::compat {
namespace {

std::string lower(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}

bool same_name(const std::string& a, const std::string& b) { return !a.empty() && lower(a) == lower(b); }

std::string join(const std::vector<std::string>& v, const char* sep = ", ") {
    std::string out;
    for (const auto& s : v) out += (out.empty() ? "" : sep) + s;
    return out;
}

void add_unique(std::vector<std::string>& v, const std::string& s) {
    if (!s.empty() && std::find(v.begin(), v.end(), s) == v.end()) v.push_back(s);
}

// The chain entry named `module`; an entry that is on wins over one that is not. With the module's path text (hooks.json
// "path", module_place.h) only the entries at that path count, when one is: two DLLs can share a file name (two Library
// dinput8.dll, netjunk's report 2026-11-20). A path in the game folder itself ("dinput8.dll") narrows nothing.
const ChainRow* find_row(const std::vector<ChainRow>& rows, const std::string& module, const std::string& path = {}) {
    const bool by_path = path.find_first_of("/\\") != std::string::npos &&
                         std::any_of(rows.begin(), rows.end(), [&](const ChainRow& r) {
                             return same_name(r.file, module) && module_path_matches(r.path, path);
                         });
    const ChainRow* found = nullptr;
    for (const ChainRow& r : rows) {
        if (!same_name(r.file, module) || (by_path && !module_path_matches(r.path, path))) continue;
        if (r.on()) return &r;
        if (!found) found = &r;
    }
    return found;
}

ojson chain_entry_json(const ChainRow* row) {
    if (!row) return nullptr;
    ojson o;
    o["path"] = row->path;
    o["source"] = row->source;
    o["status"] = row->status == "late" ? "skipped" : row->status;  // "late" = the core has not loaded it (yet)
    o["late"] = row->late && !row->late_ignored;
    if (row->late_ignored) o["lateIgnored"] = true;  // named in [late], but another loader had started it first
    return o;
}

// Another loader starts this chain entry (or it is that loader), so moving it behind Kiln is not in Kiln's hands.
bool not_ours_to_move(const ChainRow* row) { return row && (row->loader || row->started_by_loader || row->late_ignored); }

// late: a chain entry that loads early (moving it after Kiln changes who hooks first); rule: not a chain entry, or
// another loader starts it; none: nothing a player can do.
const char* fix_for(const ChainRow* row) {
    if (!row) return "rule";
    if ((row->late && !row->late_ignored) || !row->on()) return "none";
    if (not_ours_to_move(row)) return "rule";
    return "late";
}

// Why [late] cannot be the fix for this module (a sentence ending in a full stop).
std::string why_not_late(const ChainRow* row, const std::string& module) {
    if (!row) return module.empty() ? "Kiln cannot tell which module that is." : module + " is not a chain entry, so Kiln cannot move it.";
    if (row->loader) return module + " is EMF's loader: it starts EMF itself, so it always loads first.";
    if (row->late_ignored) return module + " is named in [late], but another loader started it first, so [late] had no effect.";
    if (row->started_by_loader) return module + " is started by EMF's loader (dinput8-chain.ini), so [late] cannot move it.";
    if (row->late) return module + " already loads late.";
    return module + " is not loaded by Kiln's chain (" + row->status + ").";
}

std::string hex_text(const ojson& v) { return v.is_string() ? v.get<std::string>() : std::string(); }

// A target's Kiln links as "<label> (<owner>)", as kiln.log's "chained over" line names them (hook_owner.h): the hook and
// who placed it, not the sigdb name of the address. `fallback` (the target's label) stands in for a link without one.
std::string links_text(const ojson& t, const std::string& fallback) {
    std::vector<std::string> v;
    if (t.contains("links") && t["links"].is_array())
        for (const auto& l : t["links"]) {
            const std::string label = json_text(l, "label");
            add_unique(v, kiln::hook_link_text(label.empty() ? fallback : label, json_text(l, "owner")));
        }
    return v.empty() ? fallback : join(v);
}

std::string module_at(const ojson& f) {
    const std::string module = json_text(f, "module");
    if (module.empty()) {
        const std::string address = hex_text(f.value("address", ojson()));
        // hooks.json "game": the other module's jump goes into the game's own code (hooks_foreign.h)
        if (json_flag(f, "game"))
            return address.empty() ? "an unnamed module (its jump goes into the game's own code)"
                                   : "an unnamed module (its jump goes into the game's own code at " + address + ")";
        return address.empty() ? "an unnamed module" : "an unnamed module (jump target " + address + ")";
    }
    return module + "+" + hex_text(f.value("offset", ojson())) + module_place_suffix(json_text(f, "path"));
}

}  // namespace

std::string json_text(const ojson& obj, const char* key) {
    if (!obj.is_object()) return {};
    const auto it = obj.find(key);
    return it != obj.end() && it->is_string() ? it->get<std::string>() : std::string();
}

bool json_flag(const ojson& obj, const char* key) {
    if (!obj.is_object()) return false;
    const auto it = obj.find(key);
    return it != obj.end() && it->is_boolean() && it->get<bool>();
}

std::string overlap_key(const ojson& o) {
    const ojson none = ojson::object();
    const ojson& foreign = o.is_object() && o.contains("foreign") && o["foreign"].is_object() ? o["foreign"] : none;
    const bool symbol = o.is_object() && o.contains("symbol") && o["symbol"].is_string();
    return json_text(o, "kind") + "|" + (symbol ? json_text(o, "symbol") : json_text(o, "hook")) + "|" +
           json_text(foreign, "module") + "|" + json_text(foreign, "offset");
}

std::string normalize_owner(std::string_view owner) {
    std::string s(owner);
    for (const char* prefix : {"service:", "plugin:"}) {
        const std::string p(prefix);
        if (s.compare(0, p.size(), p) == 0) {
            s.erase(0, p.size());
            break;
        }
    }
    if (s.compare(0, 5, "kiln-") == 0 && s.size() > 5) s.erase(0, 5);
    if (s.size() > 4 && lower(s.substr(s.size() - 4)) == ".dll") s.erase(s.size() - 4);
    return s;
}

bool sf_running(std::string_view text) {
    const ojson doc = ojson::parse(text.begin(), text.end(), nullptr, false);
    if (!doc.is_object()) return false;
    const std::string mode = json_text(doc, "mode");
    return mode == "hosted" || mode == "self-hosted";
}

std::vector<Refused> parse_sf_status(std::string_view text) {
    std::vector<Refused> out;
    const ojson doc = ojson::parse(text.begin(), text.end(), nullptr, false);
    if (!doc.is_object() || !doc.contains("native") || !doc["native"].is_string()) return out;
    const std::string native = doc["native"].get<std::string>();
    const std::string key = "game_thread=unavailable(";
    const size_t at = native.find(key);
    if (at == std::string::npos) return out;
    const size_t start = at + key.size();
    const size_t end = native.find(')', start);
    if (end == std::string::npos || end == start) return out;
    const std::string what = native.substr(start, end - start);
    Refused r;
    const size_t colon = what.find(':');
    if (colon == std::string::npos) {
        r.hook = "game-thread";
        r.reason = what;
    } else {
        r.hook = what.substr(0, colon);
        r.reason = what.substr(colon + 1);
    }
    out.push_back(std::move(r));
    return out;
}

size_t mark_known(ojson& overlaps, const std::vector<const Rule*>& fired) {
    size_t n = 0;
    if (!overlaps.is_array()) return n;
    for (auto& o : overlaps) {
        if (!o.is_object() || !o.contains("foreign") || !o["foreign"].is_object()) continue;
        const std::string module = json_text(o["foreign"], "module");
        if (module.empty()) continue;
        for (const Rule* r : fired) {
            if (!r || r->action != "known" || r->subject.kind != Matcher::Kind::Module || !glob_match(r->subject.value, module)) continue;
            // what happened stays (who hooked what, Kiln chained over it); the advice gives way to the rule's words
            std::string msg = json_text(o, "message");
            for (const char* end : {" chained over it.", " cannot tell if its hook still runs."}) {
                const size_t at = msg.find(end);
                if (at != std::string::npos) {
                    msg.resize(at + std::string_view(end).size());
                    if (msg.back() == ';') msg.back() = '.';
                    break;
                }
            }
            o["known"] = r->id;
            o["fix"] = "none";
            o["message"] = msg + " Known: " + (r->message.empty() ? std::string("nothing to fix") : r->message) + " (compat rule " + r->id + ")";
            ++n;
            break;
        }
    }
    return n;
}

bool contains_text(std::string_view bytes, std::string_view text) {
    if (text.empty()) return false;
    auto low = [](unsigned char c) { return static_cast<unsigned char>(c >= 'A' && c <= 'Z' ? c + 32 : c); };
    for (const size_t step : {size_t{1}, size_t{2}}) {
        const size_t len = text.size() * step;
        if (bytes.size() < len) continue;
        for (size_t i = 0; i + len <= bytes.size(); ++i) {
            size_t k = 0;
            for (; k < text.size(); ++k) {
                if (low(static_cast<unsigned char>(bytes[i + k * step])) != low(static_cast<unsigned char>(text[k]))) break;
                if (step == 2 && bytes[i + k * 2 + 1] != 0) break;
            }
            if (k == text.size()) return true;
        }
    }
    return false;
}

ojson compute_overlaps(const ojson& map, const std::vector<ChainRow>& chain, const std::vector<Refused>& refused) {
    ojson out = ojson::array();
    const ojson no_array = ojson::array();
    const ojson& targets = map.contains("targets") && map["targets"].is_array() ? map["targets"] : no_array;
    const ojson& foreign = map.contains("foreign") && map["foreign"].is_array() ? map["foreign"] : no_array;

    // Modules that patched game code (own = Kiln's)
    std::vector<std::string> suspects;
    for (const auto& f : foreign)
        if (f.is_object() && !json_flag(f, "own")) add_unique(suspects, json_text(f, "module"));
    for (const auto& t : targets)
        for (const char* key : {"foreignBefore", "foreignOver"})
            if (t.is_object() && t.contains(key) && t[key].is_object() && !json_flag(t[key], "own"))
                add_unique(suspects, json_text(t[key], "module"));

    for (const auto& t : targets) {
        if (!t.is_object() || !t.contains("links") || !t["links"].is_array()) continue;
        std::vector<std::string> owners;
        for (const auto& l : t["links"]) add_unique(owners, normalize_owner(json_text(l, "owner")));
        if (owners.empty()) continue;  // nothing Kiln-hosted is left on it
        std::string label = json_text(t, "label");
        if (label.empty()) label = "?";
        const std::string game_fn = json_text(t, "gameFunction");
        for (const char* kind : {"foreign-before", "foreign-over"}) {
            const bool before = std::string(kind) == "foreign-before";
            const char* key = before ? "foreignBefore" : "foreignOver";
            if (!t.contains(key) || !t[key].is_object() || json_flag(t[key], "own")) continue;
            const ojson& f = t[key];
            const std::string module = json_text(f, "module");
            const std::string path = json_text(f, "path");
            const ChainRow* row = module.empty() ? nullptr : find_row(chain, module, path);
            ojson o;
            o["symbol"] = t.contains("symbol") && t["symbol"].is_string() ? t["symbol"] : ojson(nullptr);
            o["rva"] = t.contains("rva") && t["rva"].is_string() ? t["rva"] : ojson(nullptr);
            if (!game_fn.empty()) o["gameFunction"] = game_fn;
            o["kind"] = kind;
            ojson fo;
            fo["module"] = module;
            fo["offset"] = f.contains("offset") && f["offset"].is_string() ? f["offset"] : ojson(nullptr);
            if (f.contains("address")) fo["address"] = f["address"];
            if (json_flag(f, "inPlace")) fo["inPlace"] = true;
            if (json_flag(f, "game")) fo["game"] = true;
            if (!path.empty()) fo["path"] = path;
            o["foreign"] = fo;
            o["owners"] = owners;
            const char* fix = before ? fix_for(row) : "none";
            o["fix"] = fix;
            o["chainEntry"] = chain_entry_json(row);
            std::string msg;
            const std::string hooks = links_text(t, label);
            if (before) {
                const std::string fn_subject = game_fn.empty() ? std::string("the function") : ("function " + game_fn);
                msg = module_at(f) + " hooked " + fn_subject + " before Kiln did; Kiln's " + hooks + " chained over it. ";
                if (std::string(fix) == "late")
                    msg += "Load " + module + " late (kiln/chain.ini [late], or the launcher's \"Load after Kiln and ShroudForge\"): "
                           "Kiln then hooks first and " + module + " hooks over it.";
                else if (row && row->late && !row->late_ignored)
                    msg += module + " is already a late entry; it hooks early on its own.";
                else
                    msg += why_not_late(row, module) + " Add a rule to compat-rules.json or switch one side off.";
            } else {
                const std::string over_target =
                    (game_fn.empty() || hooks.find(game_fn) != std::string::npos) ? hooks : (hooks + " on " + game_fn);
                msg = module_at(f) + " hooked over Kiln's " + over_target + ". Kiln cannot tell if its hook still runs.";
            }
            o["message"] = msg;
            out.push_back(std::move(o));
        }
    }

    for (const Refused& r : refused) {
        const bool foreign_cause = r.reason == "original-bytes-mismatch" || r.reason == "safe-code-write-rejected";
        // the only module that patched game code is the likely culprit
        const std::string module = foreign_cause && suspects.size() == 1 ? suspects[0] : std::string();
        const ChainRow* row = module.empty() ? nullptr : find_row(chain, module);
        ojson o;
        o["symbol"] = nullptr;
        o["rva"] = nullptr;
        o["kind"] = "refused";
        ojson fo;
        fo["module"] = module.empty() ? ojson(nullptr) : ojson(module);
        fo["offset"] = nullptr;
        o["foreign"] = fo;
        o["owners"] = ojson::array({"shroudforge"});
        o["hook"] = r.hook;
        o["reason"] = r.reason;
        o["suspects"] = suspects;
        const char* fix = foreign_cause && row ? fix_for(row) : (foreign_cause && !suspects.empty() ? "rule" : "none");
        o["fix"] = fix;
        o["chainEntry"] = chain_entry_json(row);
        std::string msg = "ShroudForge refused its " + r.hook + " hook (" + r.reason + "): ";
        if (!foreign_cause) {
            msg += "this is not another module's doing that Kiln can see.";
        } else {
            msg += "another module patched the game code first";
            if (!module.empty()) msg += ", probably " + module;
            else if (!suspects.empty()) msg += " (modules that patched game code: " + join(suspects) + ")";
            msg += ". ";
            if (std::string(fix) == "late") msg += "Load " + module + " late (kiln/chain.ini [late], or the launcher's \"Load after Kiln and ShroudForge\").";
            else if (std::string(fix) == "rule")
                msg += (not_ours_to_move(row) ? why_not_late(row, module) + " " : std::string()) +
                       "Add a rule to compat-rules.json or switch the other module off.";
            else if (!module.empty()) msg += why_not_late(row, module);
            else msg += "Kiln cannot tell which module it was.";
        }
        o["message"] = msg;
        out.push_back(std::move(o));
    }
    return out;
}

namespace {

// The chain rows a module matcher names, and those of them that are on.
bool subject_rows(const Rule& r, const std::vector<ChainRow>& rows, std::vector<const ChainRow*>* on) {
    bool any = false;
    for (const ChainRow& row : rows) {
        if (!glob_match(r.subject.value, row.file)) continue;
        any = true;
        if (row.on()) on->push_back(&row);
    }
    return any;
}

// The rows a matcher names, for `before` (including unsuccessful loads): a module by file name,
// an engine or a mod by what the row knows of its DLL. A symbol names no row.
std::vector<size_t> rows_of(const Matcher& m, const std::vector<ChainRow>& rows) {
    std::vector<size_t> out;
    for (size_t i = 0; i < rows.size(); ++i) {
        const ChainRow& row = rows[i];
        // the row as the facts of one DLL: matched as the rules match a start (kiln:, native: and plugin: name one mod)
        Facts one;
        one.modules.push_back(row.file);
        if (!row.engine.empty()) one.engines.push_back(row.engine);
        if (!row.mod.empty()) one.mods.push_back(row.mod);
        if (m.kind != Matcher::Kind::Symbol && present(m, one)) out.push_back(i);
    }
    return out;
}

std::string files_of(const std::vector<size_t>& at, const std::vector<ChainRow>& rows) {
    std::string out;
    for (size_t i : at) out += (out.empty() ? "" : ", ") + rows[i].file;
    return out;
}

// dev.29: did every subject row load before every target row? A late row (that the late phase loaded) comes after every
// early one; within a phase the rows load in list order.
Outcome before_outcome(const Rule& r, const std::vector<ChainRow>& rows) {
    Outcome o;
    const std::vector<size_t> first = rows_of(r.subject, rows), last = rows_of(r.target, rows);
    if (first.empty() || last.empty()) {
        o.applied = false;
        o.note = "rule " + r.id + ": no chain entry of this start is " + matcher_text(first.empty() ? r.subject : r.target) +
                 ", so the order cannot be checked";
        return o;
    }
    for (const auto& side : {first, last}) {
        for (size_t i : side) {
            const ChainRow& row = rows[i];
            if (row.status != "loaded" || row.late_ignored) {
                o.applied = false;
                o.note = "rule " + r.id + ": cannot establish load order for " + row.file +
                         " (" + row.status + "); subject " + matcher_text(r.subject) +
                         ", target " + matcher_text(r.target);
                return o;
            }
        }
    }
    auto when = [&](size_t i) { return std::make_pair(rows[i].late && !rows[i].late_ignored ? 1 : 0, i); };
    bool held = true;
    for (size_t a : first)
        for (size_t b : last)
            if (!(when(a) < when(b))) held = false;
    if (held) {
        o.note = files_of(first, rows) + " loaded before " + files_of(last, rows);
    } else {
        o.applied = false;
        o.note = "rule " + r.id + " asks " + files_of(first, rows) + " to load before " + files_of(last, rows) +
                 ", but it did not this start; activate the profile again in the launcher (it writes chain.ini [late])";
    }
    return o;
}

}  // namespace

Outcome outcome_of(const Rule& r, const std::vector<ChainRow>& rows, const Facts& facts, const RuleContext& ctx) {
    Outcome o;
    if (r.action == "warn") return o;
    if (r.action == "known") {
        o.note = "overlaps of " + r.subject.value + " are known; kiln.log says so as info";
        return o;
    }
    if (r.action == "before") return before_outcome(r, rows);
    if (r.action == "defer") {
        // The native loader does the wait and logs it (info, or a warning on its timeout); this report only points
        // there, so a working wait is no warning at every start.
        o.applied = true;
        o.note = "the native loader handles this wait; see native.json and kiln.log";
        return o;
    }
    const std::string what = matcher_text(r.subject);
    if (r.action == "late") {
        if (r.subject.kind == Matcher::Kind::Symbol) {
            o.applied = false;
            o.note = "only a chain entry can load late, not " + what + "; nothing was changed";
            return o;
        }
        // A module names rows by file name. 0.2.0-dev.33.13: an engine or a mod names the rows whose DLL is that, as for
        // `before` (rows_of): the shipped ultimate-asi-loader-after-kiln rule names Ultimate ASI Loader by its export,
        // whatever the launcher chained it as. The notes name a module as the rule does, else the rows' files.
        std::vector<const ChainRow*> on;
        std::string name = r.subject.value;
        if (r.subject.kind == Matcher::Kind::Module) {
            subject_rows(r, rows, &on);
        } else {
            std::vector<size_t> at;
            for (size_t i : rows_of(r.subject, rows)) {
                if (!rows[i].on()) continue;
                at.push_back(i);
                on.push_back(&rows[i]);
            }
            if (!at.empty()) name = files_of(at, rows);
        }
        auto any_of = [&](bool ChainRow::*flag) {
            return std::any_of(on.begin(), on.end(), [&](const ChainRow* c) { return c->*flag; });
        };
        if (on.empty()) {
            o.applied = false;
            o.note = r.subject.kind == Matcher::Kind::Module ? "no chain entry named " + r.subject.value + " in this start; nothing to move"
                                                             : "no chain entry of this start is " + what + "; nothing to move";
        } else if (any_of(&ChainRow::loader)) {
            // the proxy loads EMF's loader normally whatever chain.ini says: it holds the start of the game
            o.applied = false;
            o.note = name + " is EMF's loader: it starts EMF itself, so it always loads first and cannot be moved late";
        } else if (any_of(&ChainRow::late_ignored)) {
            o.applied = false;
            o.note = name + " is named in chain.ini [late], but another loader started it first, so it did not load late";
        } else if (std::all_of(on.begin(), on.end(), [](const ChainRow* c) { return c->late; })) {
            o.note = name + " already loads late";
        } else if (any_of(&ChainRow::started_by_loader)) {
            o.applied = false;
            o.note = name + " is started by EMF's loader (dinput8-chain.ini), so chain.ini [late] cannot move it";
        } else {
            o.applied = false;
            o.note = "rule " + r.id + " asks " + name + " to load late; apply it in the launcher";
        }
        return o;
    }
    // disable
    if (r.subject.kind == Matcher::Kind::Module) {
        std::vector<const ChainRow*> on;
        subject_rows(r, rows, &on);
        const bool loaded = !on.empty() || (present(r.subject, facts));
        if (loaded) {
            o.applied = false;
            o.note = "rule " + r.id + " asks " + r.subject.value + " to be disabled; apply it in the launcher";
        } else {
            o.note = r.subject.value + " is not loaded in this start";
        }
    } else if (r.subject.kind == Matcher::Kind::Mod) {
        const auto early = std::find_if(ctx.early.begin(), ctx.early.end(), [&](const auto& e) { return e.first == r.id; });
        if (early != ctx.early.end()) {
            if (ctx.proxy_loaded.count(r.id)) {
                // the profile entry is off, but the proxy started the DLL in DllMain, before this rule could be read
                o.applied = false;
                o.note = "rule " + r.id + " asks " + r.subject.value + " to be disabled, but its DLL was loaded by the proxy before "
                         "kiln-core started; apply it in the launcher (activate the profile again)";
            } else {
                o.note = early->second;
            }
        } else if (present(r.subject, facts) && ctx.rule_off.count(r.subject.value) == 0) {
            o.applied = false;
            o.note = "rule " + r.id + " asks " + r.subject.value + " to be disabled, but it is not in the profile's lists "
                     "(a drop-in folder?); apply it in the launcher";
        } else {
            o.note = r.subject.value + " is not in this start";
        }
    } else {
        if (present(r.subject, facts)) {
            o.applied = false;
            o.note = "rule " + r.id + " asks " + what + " to be disabled; apply it in the launcher";
        } else {
            o.note = what + " is not in this start";
        }
    }
    return o;
}

}  // namespace kiln::compat
