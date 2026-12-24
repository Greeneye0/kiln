// SPDX-License-Identifier: MIT
// kiln.content registry views: the service behind kiln.registry.view (view_service.h).
#include "view_service.h"
#include "declared.h"

#include <algorithm>
#include <cctype>
#include <charconv>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <iterator>
#include <new>
#include <set>

#include "live_table.h"
#include "schema_ir.h"

namespace kc::registry::views {

namespace {

// The game's text of a GUID (kc::guid_text, game.cpp: the first three groups are numbers stored little-endian), as the game's
// members, the registries, the build record and .NET's Guid.ToString() write it (review of J1d: the key's bytes in order gave
// another text, so a reference by GUID never found its entry, and unnamed ids and clash suffixes were not the registries')
std::string guid_of(const uint8_t g[16]) {
    const auto le = [&](int at, int n) {
        uint32_t v = 0;
        for (int i = n - 1; i >= 0; --i) v = (v << 8) | g[at + i];
        return v;
    };
    char b[40];
    std::snprintf(b, sizeof b, "%08x-%04x-%04x-%02x%02x-%02x%02x%02x%02x%02x%02x", static_cast<unsigned>(le(0, 4)), static_cast<unsigned>(le(4, 2)),
                  static_cast<unsigned>(le(6, 2)), g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
    return b;
}

constexpr size_t kMaxNotes = 256;

// fix-views-perf: a value appended as json::dump() writes it (compact), without a string of its own per value: numbers and plain
// ASCII text written directly, anything else (a float, text that needs escaping or is not ASCII) through dump() itself, so the
// text is the same. A chunk part's lists or a batch of reads are megabytes of small values.
// Codex R3-03: limit, the length o may reach (a batch's answer): false as soon as o is longer, the rest of the value never written
// (a value longer than the answer has left was written whole before its length was looked at); a text that cannot fit is not
// copied at all.
bool append_json(std::string& o, const json& v, size_t limit = SIZE_MAX) {
    const auto text = [&o, limit](const std::string& s) {
        if (s.size() + 2 > limit || o.size() > limit - s.size() - 2) return false;  // escaped, it is longer still
        for (const char c : s)
            if (c == '"' || c == '\\' || static_cast<unsigned char>(c) < 0x20 || static_cast<unsigned char>(c) >= 0x7f) {
                o += json(s).dump();
                return o.size() <= limit;
            }
        o += '"';
        o += s;
        o += '"';
        return true;
    };
    char b[24];
    switch (v.type()) {
        case json::value_t::null: o += "null"; break;
        case json::value_t::boolean: o += v.get<bool>() ? "true" : "false"; break;
        case json::value_t::number_integer: {
            const auto r = std::to_chars(b, b + sizeof b, v.get<int64_t>());
            o.append(b, r.ptr);
            break;
        }
        case json::value_t::number_unsigned: {
            const auto r = std::to_chars(b, b + sizeof b, v.get<uint64_t>());
            o.append(b, r.ptr);
            break;
        }
        case json::value_t::string: return text(v.get_ref<const std::string&>());
        case json::value_t::array: {
            o += '[';
            bool first = true;
            for (const json& x : v) {
                if (!first) o += ',';
                first = false;
                if (!append_json(o, x, limit)) return false;
            }
            o += ']';
            break;
        }
        case json::value_t::object: {
            o += '{';
            bool first = true;
            for (auto it = v.begin(); it != v.end(); ++it) {
                if (!first) o += ',';
                first = false;
                if (!text(it.key())) return false;
                o += ':';
                if (!append_json(o, it.value(), limit)) return false;
            }
            o += '}';
            break;
        }
        default: o += v.dump(); break;  // a float, binary
    }
    return o.size() <= limit;
}

std::string lower_ascii(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}
// 8-4-4-4-12 lower-case hex digits
bool guid_text_ok(const std::string& g) {
    if (g.size() != 36) return false;
    for (size_t i = 0; i < g.size(); ++i) {
        const bool dash = i == 8 || i == 13 || i == 18 || i == 23;
        if (dash ? g[i] != '-' : !std::isxdigit(static_cast<unsigned char>(g[i]))) return false;
    }
    return true;
}

// A "guid:<GUID>" selector (the game's text, any case, braces allowed): Ok and *guid its text in lower case; Bad: malformed; None:
// another selector
enum class GuidSel { None, Ok, Bad };
GuidSel guid_selector(const std::string& selector, std::string* guid) {
    if (selector.size() < 5 || lower_ascii(selector.substr(0, 5)) != "guid:") return GuidSel::None;
    *guid = lower_ascii(selector.substr(5));
    if (guid->size() == 38 && guid->front() == '{' && guid->back() == '}') *guid = guid->substr(1, 36);
    return guid_text_ok(*guid) ? GuidSel::Ok : GuidSel::Bad;
}
constexpr const char* kGuidForm = "a GUID selector is guid:<GUID>, its 32 hex digits as 8-4-4-4-12 (guid:023b8911-d151-4d56-887b-40c0f09da660)";

}  // namespace

Service::Service(ServiceEnv env) : env_(std::move(env)) {}

bool Service::stamp(Stamp* out) {
    std::string why;
    if (env_.ready && !env_.ready(&why)) return false;
    *out = Stamp{};
    if (env_.revision) env_.revision(&out->content, &out->world, &out->live);
    else if (env_.generation) out->content = env_.generation();
    out->declared = declared::host().revision();  // Codex R4-03: a declared registry's change, as it is committed
    return true;
}

void Service::failed(const char* what) noexcept {
    try {
        note(std::string("a call failed (its caller got KILN_ERR_INTERNAL): ") + what);
    } catch (...) {
    }
}

void Service::note(const std::string& line) {
    std::lock_guard lock(mu_);
    if (!env_.log || noted_.size() >= kMaxNotes || !noted_.insert(line).second) return;
    env_.log(0, "registry view: " + line + (noted_.size() == kMaxNotes ? " (the last view refusal kiln.log names this start)" : ""));
}

KilnResult Service::prepare(std::string* why) {
    if (env_.ready && !env_.ready(why)) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(mu_);
    if (!warmed_) {
        warmed_ = true;
        if (env_.warm) env_.warm();  // posts only: the preparation runs on the registry's worker
    }
    if (built_) return KILN_OK;
    schema_ = env_.schema ? *env_.schema : generated_schema();
    declared::host().merge_into(&schema_);  // G13: the declared registries are stable views too (their reads go to the Host)
    const Schema& schema = schema_;
    map::RegMap& rm = rm_;
    have_rm_ = env_.regmap && env_.regmap(&rm);
    const bool have_rm = have_rm_;
    std::vector<std::string> errs;
    if (env_.aliases && !env_.aliases(&aliases_, &errs)) aliases_ = {};
    for (const std::string& e : errs) note(e + " (the alias table is not used)");
    std::vector<TypeDesc> types;
    std::string no_types;
    if (env_.resource_types && env_.describe) {
        for (const auto& [name, hash] : env_.resource_types(&no_types))
            if (auto d = env_.describe(name)) {
                d->name = name, d->hash = hash;
                types.push_back(std::move(*d));
            }
    } else {
        no_types = "the game's type list is not available here";
    }
    if (types.empty() && !no_types.empty()) unbuilt_ = no_types;
    catalog_ = catalog(schema, types, aliases_, have_rm ? &rm : nullptr);
    for (const std::string& n : catalog_.notes) note(n);
    for (const auto& [name, why] : catalog_.refused) note(why + " (a maintainer pins it in the alias table, regmap/views.json)");
    if (env_.exported) {
        // review of J1d (G3b): the catalog file says how many parts the resources of a view have (views_check.py: a change moves what
        // the "<id>.p<k>" ids name)
        if (env_.parts)
            for (View& v : catalog_.views)
                if (!v.stable) v.parts = env_.parts(v.type_hash);
        env_.exported(views_json(catalog_, {}, true));
    }
    built_ = true;  // catalog_, aliases_ and unbuilt_ never change from here on: read without the lock
    return KILN_OK;
}

namespace {
bool same_keys(const std::vector<KilnAssetKey>& a, const std::vector<KilnAssetKey>& b) {
    if (a.size() != b.size()) return false;
    for (size_t i = 0; i < a.size(); ++i)
        if (std::memcmp(a[i].guid, b[i].guid, 16) != 0 || a[i].type != b[i].type || a[i].part != b[i].part) return false;
    return true;
}
}  // namespace

Service::Listing Service::entries(const View& v, std::string* why) {
    // INT3: the listing of this generation, while the type's count is the same, without listing every key again
    const uint64_t gen = env_.generation ? env_.generation() : 0;
    if (env_.generation && env_.count) {
        const size_t n = env_.count(v.type_hash);
        std::lock_guard lock(mu_);
        const auto it = entries_.find(v.name);
        if (it != entries_.end() && it->second->generation == gen && it->second->keys.size() == n) return it->second;
    }
    std::vector<KilnAssetKey> keys;
    if (!env_.list || !env_.list(v.type_hash, &keys)) return *why = v.name + ": its entries cannot be listed on this game build", nullptr;
    std::shared_ptr<std::mutex> one;
    {
        std::lock_guard lock(mu_);
        const auto it = entries_.find(v.name);
        if (it != entries_.end() && it->second->generation == gen && same_keys(it->second->keys, keys)) return it->second;
        auto& m = listing_[v.name];
        if (!m) m = std::make_shared<std::mutex>();
        one = m;
    }
    // one listing of this view at a time (another thread asking for it waits for that one); the service lock is not held, so
    // every other view, the registries and the catalog answer meanwhile
    std::lock_guard listing(*one);
    {
        std::lock_guard lock(mu_);
        const auto it = entries_.find(v.name);
        if (it != entries_.end() && it->second->generation == gen && same_keys(it->second->keys, keys)) return it->second;
    }
    auto es = std::make_shared<Entries>();
    es->keys = std::move(keys);
    es->generation = gen;
    // review of J1d (G3b): a resource in several parts (a world scene's chunks) is one entry per part (views.h part_ids). Its name
    // is read from the key that names it (part 0, or its first part when the listing has no part 0 of it) and given to that
    // entry alone: a name selects the resource's part 0, and a reference by GUID names that entry.
    std::set<std::string> whole;  // GUIDs listed with their part 0
    for (const KilnAssetKey& k : es->keys)
        if (k.part == 0) whole.insert(guid_of(k.guid));
    std::vector<map::GameEntry> game;
    std::vector<uint32_t> parts;
    std::vector<bool> names_it;
    game.reserve(es->keys.size());
    std::set<std::string> named;
    for (const KilnAssetKey& k : es->keys) {
        map::GameEntry e;
        e.guid = guid_of(k.guid);
        const bool it = (k.part == 0 || !whole.count(e.guid)) && named.insert(e.guid).second;
        if (it && !v.name_member.empty()) {
            json n;
            std::string ignored;
            if (env_.member && env_.member(k, v.type, v.name_member, &n, &ignored, nullptr) && n.is_string()) e.name = n.get<std::string>();
        }
        es->names.push_back(e.name);
        es->guids.push_back(e.guid);
        parts.push_back(k.part);
        names_it.push_back(it);
        game.push_back(std::move(e));
    }
    std::vector<std::string> notes;
    es->ids = part_ids(v, aliases_, game, parts, &notes, have_rm_ ? &rm_ : nullptr);  // the record's pins, as the registries' (one table)
    for (const std::string& n : notes) note(n);
    es->by_id.reserve(es->ids.size());
    es->by_guid.reserve(es->ids.size());
    for (size_t i = 0; i < es->ids.size(); ++i) {
        es->by_id[es->ids[i]] = i;
        if (names_it[i]) es->by_guid[game[i].guid] = i;
    }
    for (size_t i = 0; i < es->ids.size(); ++i) {  // fix-views-perf: a resource's other parts, in the view's order
        const auto it = es->by_guid.find(es->guids[i]);
        if (it == es->by_guid.end() || it->second != i) es->other_parts[es->guids[i]].push_back(i);
    }
    Listing done = std::move(es);
    std::lock_guard lock(mu_);
    entries_[v.name] = done;  // a call still holding the previous listing keeps it whole
    return done;
}

KilnResult Service::find_entry(const View& v, const std::string& id, Listing* es, size_t* i, std::string* why) {
    *es = entries(v, why);
    if (!*es) return KILN_ERR_UNAVAILABLE;
    const auto it = (*es)->by_id.find(id);
    if (it == (*es)->by_id.end()) return *why = v.name + " has no entry " + id + " on this game build", KILN_ERR_NOT_FOUND;
    *i = it->second;
    return KILN_OK;
}

RefFn Service::refs_of(Taken* taken) {
    // an id's entry, from one listing of its view per call (this call's own view: the listing it started on)
    return [this, taken](const std::string& view, const std::string& guid) -> std::optional<std::string> {
        Listing te;
        if (const auto it = taken->find(view); it != taken->end()) {
            te = it->second;
        } else if (const View* t = catalog_.find(view)) {
            std::string ignored;
            te = entries(*t, &ignored);
            (*taken)[view] = te;
        }
        if (!te) return std::nullopt;
        const auto it = te->by_guid.find(guid);
        return it == te->by_guid.end() ? std::nullopt : std::optional<std::string>(te->ids[it->second]);
    };
}

std::shared_ptr<const KindView> Service::kind_view(const View& v, const ViewField& variant, const Kind& k, std::string* why) {
    const std::string key = v.name + "|" + variant.path + "[" + k.name + "]";
    std::lock_guard lock(mu_);
    if (const auto it = kinds_.find(key); it != kinds_.end()) return it->second;
    std::optional<TypeDesc> t = env_.describe ? env_.describe(k.type) : std::nullopt;
    if (!t) return *why = v.name + "." + variant.path + "[" + k.name + "]: its fields cannot be listed on this game build", nullptr;
    auto kv = std::make_shared<KindView>(derive_kind(v, variant, k, *t, aliases_, have_rm_ ? &rm_ : nullptr));
    // an id field names the view of its referenced type, as the catalog's own fields do (review of J1d: a kind's named none, so a
    // component's reference read as the GUID text)
    for (ViewField& f : kv->fields)
        if (!f.ref_type.empty()) {
            const auto it = catalog_.by_type.find(f.ref_type);
            f.ref = it == catalog_.by_type.end() ? "" : it->second;
        }
    mark_writable(&kv->fields, schema_);
    kinds_[key] = kv;
    return kv;
}

KilnResult Service::find_field(const View& v, const std::string& generic, Found* out, std::string* why) {
    *out = Found{};
    std::string var, kind, rest;
    if (!last_kind(generic, &var, &kind, &rest)) {
        if (const ViewField* f = v.field(generic)) return out->field = f, KILN_OK;
        if (generic.size() > 2 && generic.compare(generic.size() - 2, 2, "[]") == 0) {
            const ViewField* f = v.field(generic.substr(0, generic.size() - 2));
            if (f && f->kind == FieldKind::List && f->element != FieldKind::Struct) return out->field = f, out->element = true, KILN_OK;
        }
        return *why = v.name + " has no field " + generic + " on this game build", KILN_ERR_NOT_FOUND;
    }
    Found parent;
    if (const KilnResult rc = find_field(v, var, &parent, why); rc != KILN_OK) return rc;
    if (!parent.field || parent.whole || parent.element || !parent.field->variant())
        return *why = v.name + "." + var + " holds no kinds of value: " + v.name + " has no field " + generic + " on this game build", KILN_ERR_NOT_FOUND;
    const Kind* k = parent.field->kind_named(kind);
    if (!k) {
        if (const auto r = parent.field->kinds_refused.find(kind); r != parent.field->kinds_refused.end()) return *why = r->second, KILN_ERR_NOT_FOUND;
        return *why = v.name + "." + var + " has no kind " + kind + " on this game build", KILN_ERR_NOT_FOUND;
    }
    auto kv = kind_view(v, *parent.field, *k, why);
    if (!kv) return KILN_ERR_UNAVAILABLE;
    if (rest.empty()) return out->field = parent.field, out->whole = k, out->kv = std::move(kv), KILN_OK;
    const std::string full = kv->prefix + "." + rest;
    if (const ViewField* f = kv->field_at(full)) return out->field = f, out->kv = std::move(kv), KILN_OK;
    if (full.size() > 2 && full.compare(full.size() - 2, 2, "[]") == 0) {
        const ViewField* f = kv->field_at(full.substr(0, full.size() - 2));
        if (f && f->kind == FieldKind::List && f->element != FieldKind::Struct) return out->field = f, out->element = true, out->kv = std::move(kv), KILN_OK;
    }
    return *why = v.name + " has no field " + generic + " on this game build", KILN_ERR_NOT_FOUND;
}

namespace {
constexpr size_t kMaxPlans = 4096;
// A path's shape: each index in brackets as "#" ("entities[12].transform.positionX0" -> "entities[#].transform.positionX0"); false:
// it has no index. Every path of one shape without a kind reads the same row, its member path with the path's own indices. An index
// is 1 to 9 digits, as game_path and kind_generic take one (Codex R2-08: a longer run took a warm shape's plan, "[0000000000]"
// read element 0 where a cold read refused it).
bool shape_of(const std::string& field, std::string* shape) {
    bool any = false;
    shape->clear();
    for (size_t i = 0; i < field.size(); ++i) {
        shape->push_back(field[i]);
        if (field[i] != '[' || i + 1 >= field.size() || !std::isdigit(static_cast<unsigned char>(field[i + 1]))) continue;
        size_t e = i + 1;
        while (e < field.size() && std::isdigit(static_cast<unsigned char>(field[e]))) ++e;
        if (e >= field.size() || field[e] != ']' || e - i - 1 > 9) continue;  // not one index ("[2a]", ten digits): as written
        shape->push_back('#');
        i = e - 1, any = true;
    }
    return any;
}
}  // namespace

// The member path of one path of a plan's shape: the plan's member path with "[]" where its indices go, each filled with the
// path's own, in order ("entities[].transform.positionX0" and "entities[12].transform.positionX0").
std::string Service::filled(const Plan& p, const std::string& field) {
    std::string out;
    size_t from = 0;
    for (size_t i = 0; i < p.game.size(); ++i) {
        if (p.game.compare(i, 2, "[]") != 0) {
            out += p.game[i];
            continue;
        }
        const size_t open = field.find('[', from), close = open == std::string::npos ? open : field.find(']', open);
        if (close == std::string::npos) return p.game;  // never: one shape has the same brackets
        out.append(field, open, close - open + 1);
        from = close + 1, ++i;
    }
    return out;
}

Service::PlanP Service::plan_of(const View& v, const std::string& field) {
    // a path with indices is kept by its shape (a world's chunk names thousands of its entities' positions); one with a kind, or
    // that is no index of one row, is made for the call
    std::string shape;
    const bool indexed = shape_of(field, &shape);
    const std::string key = v.name + (indexed ? '\1' : '\n') + (indexed ? shape : field);  // a shape never takes a path's plan
    {
        std::lock_guard lock(mu_);
        if (const auto it = plans_.find(key); it != plans_.end()) return it->second;
    }
    Plan made = make_plan(v, field);  // outside the lock (a kind's catalog may be derived)
    const bool keep = !indexed || (made.rc == KILN_OK && !made.kind && !made.column);
    if (indexed && keep) made.game = made.one.game + (made.element ? "[]" : ""), made.fill = true;  // the shape's member path
    auto p = std::make_shared<const Plan>(std::move(made));
    if (!keep) return p;
    std::lock_guard lock(mu_);
    if (plans_.size() >= kMaxPlans) return p;
    return plans_.try_emplace(key, std::move(p)).first->second;  // a racing call's plan, made the same way, may be the one kept
}

Service::Plan Service::make_plan(const View& v, const std::string& field) {
    Plan p;
    const std::string generic = kind_generic(field);
    std::string var, kind, rest;
    const bool kinded = last_kind(generic, &var, &kind, &rest);
    // the kiln.log line of a refusal: once per field and kind of refusal, the entry's id left out ("" : the refusal's own text)
    if (kinded) {
        Found fd;
        std::string ignored;
        if (find_field(v, generic, &fd, &ignored) == KILN_OK)
            p.note = v.name + "." + generic + " refused: " + (fd.whole || fd.field->reason.empty() ? "an entry has no value of it" : fd.field->reason);
    } else if (const ViewField* f = v.field(field)) {
        p.note = v.name + "." + f->path + " refused: " + (f->reason.empty() ? "an entry has no value of it" : f->reason);
    }
    // fix-views-perf: a column, "[]" with no index: one member of every element of a list ("entities[].templateIndex")
    if (const size_t col = field.find("[]"); col != std::string::npos) {
        const std::string list = field.substr(0, col), after = field.substr(col + 2);
        const auto refuse = [&](KilnResult rc, std::string why) {
            p.rc = rc, p.why = std::move(why);
            return p;
        };
        if (field.find("[]", col + 2) != std::string::npos)
            return refuse(KILN_ERR_INVALID_ARGUMENT, v.name + "." + field + ": a path reads the elements of one list at a time ([] once)");
        if (!after.empty() && (after[0] != '.' || after.find('[') != std::string::npos))
            return refuse(KILN_ERR_INVALID_ARGUMENT,
                          v.name + "." + field + ": a column names one member of each element, below the [] (rewardItems[].count): no index or kind there");
        Plan lp = make_plan(v, list);  // the list, as a read of it whole
        if (lp.rc != KILN_OK) return lp;
        if (lp.column || lp.whole || lp.element || lp.one.kind != FieldKind::List)
            return refuse(KILN_ERR_INVALID_ARGUMENT, v.name + "." + list + " is not a list");
        if (after.empty()) return lp;  // every element whole: the list itself
        if (lp.one.element == FieldKind::Variant) {  // a list of kinds of value: each element's kind ("components[].$kind")
            if (after != ".$kind")
                return refuse(KILN_ERR_INVALID_ARGUMENT, v.name + "." + list + " is a list of kinds of value: read it whole, one element at a time, or each "
                                                         "element's kind (" + list + "[].$kind)");
            p.column = p.kinds = true, p.kind = lp.kind, p.kv = std::move(lp.kv), p.one = std::move(lp.one);
            p.game = std::move(lp.game), p.rest = "$type", p.checks = std::move(lp.checks), p.generic = kind_generic(field);
            return p;
        }
        Found fd;
        if (const KilnResult rc = find_field(v, kind_generic(field), &fd, &p.why); rc != KILN_OK) return p.rc = rc, p;
        const ViewField& f = *fd.field;
        if (f.removed || f.kind == FieldKind::Unread || (f.kind == FieldKind::List && f.element == FieldKind::Unread))
            return refuse(KILN_ERR_UNAVAILABLE, v.name + "." + f.path + ": " + f.reason);
        const std::string under = lp.one.game + "[].";
        if (fd.whole || fd.element || f.game.compare(0, under.size(), under) != 0 || f.game.find('[', under.size()) != std::string::npos)
            return refuse(KILN_ERR_INVALID_ARGUMENT, v.name + "." + field + ": not one member of each element of " + list);
        p.column = true, p.kind = fd.kv != nullptr, p.kv = std::move(fd.kv), p.one = f;
        p.game = std::move(lp.game), p.rest = f.game.substr(under.size()), p.checks = std::move(lp.checks), p.generic = kind_generic(field);
        return p;
    }
    if (kinded) {  // dev.32 J1d: a path through a kind ("components[lifeTime].lifeTime", "components[lifeTime#1]", "a.shape[sphere].radius")
        Found fd;
        if ((p.rc = find_field(v, generic, &fd, &p.why)) != KILN_OK) return p;
        ViewField one = *fd.field;
        if (fd.whole) {
            one.path = fd.field->path + "[" + fd.whole->name + "]";
            one.game = fd.field->game + (fd.field->kind == FieldKind::Variant ? "[=" : "[") + fd.whole->type + "]";
        } else if (fd.element) {
            one.path += "[]", one.game += "[]", one.kind = fd.field->element;
        } else if (one.removed || one.kind == FieldKind::Unread || (one.kind == FieldKind::List && one.element == FieldKind::Unread)) {
            p.why = v.name + "." + one.path + ": " + one.reason;
            return p.rc = KILN_ERR_UNAVAILABLE, p;
        }
        std::string err;
        const auto gp = concrete_game_path(v.name, one, field, &p.checks, &err);
        if (!gp) return p.why = err, p.rc = KILN_ERR_INVALID_ARGUMENT, p;
        p.kind = true, p.whole = fd.whole != nullptr, p.generic = generic, p.game = *gp;
        p.object = fd.whole || (fd.element && fd.field->element == FieldKind::Variant);
        // a kind of a list of kinds that is the root's member: the first bracket of the path selects it ("components[level#1]...")
        if (const ViewField* list = var.find('[') == std::string::npos ? v.field(var) : nullptr;
            list && fd.kv && list->kind == FieldKind::List && list->element == FieldKind::Variant && p.checks.empty()) {
            const size_t open = field.find('['), close = field.find(']', open);
            std::string name;
            uint32_t nth = 0;
            if (open == var.size() && close != std::string::npos && kind_selector_of(field.substr(open + 1, close - open - 1), &name, &nth))
                p.presence = list->game, p.presence_type = fd.kv->kind.type, p.presence_nth = nth;
        }
        p.kv = std::move(fd.kv), p.one = std::move(one);
        return p;
    }
    const ViewField* f = nullptr;
    const auto gp = game_path(v, field, &f, &p.why);
    if (!gp) return p.rc = f ? KILN_ERR_UNAVAILABLE : KILN_ERR_NOT_FOUND, p;
    if (f->kind == FieldKind::Unread || (f->kind == FieldKind::List && f->element == FieldKind::Unread)) {
        p.why = v.name + "." + f->path + ": " + f->reason;
        return p.rc = KILN_ERR_UNAVAILABLE, p;
    }
    // a list element by index reads as the element's kind; dev.32 J1d: one member holding a variant, and one element of a list of
    // them, are read as the object of its kind's members (a kind of one scalar too: the walker's path ends at the variant's value)
    const bool element = field.size() > 1 && field.back() == ']' && f->kind == FieldKind::List && generic_path(field) != f->path;
    p.object = (element && f->element == FieldKind::Variant) || f->kind == FieldKind::Variant;
    p.element = element;
    p.one = *f;
    if (element) p.one.kind = f->element;
    p.game = *gp;
    return p;
}

std::string Service::no_value(const View& v, const Plan& p, const Listing& es, size_t i) {
    return v.name + "[" + es->ids[i] + "]." + (p.kind || p.column ? p.generic : p.one.path) + ": this entry has no value of it on this game build";
}

bool Service::kinds_held(const View& v, const Listing& es, size_t i, const std::string& list, std::unordered_map<std::string, uint32_t>* held) {
    held->clear();
    std::string err;
    // Codex R4-02: each element's tag looked at, counted by type, without a list of every element's type name (a list of a million
    // kinds was a million names before the answer's length was looked at)
    if (env_.kinds) return env_.kinds(es->keys[i], v.type, list, held, &err);
    if (env_.column) {  // each element's type counted as it is read, none kept
        const Each count = [held](json&& t) {
            if (t.is_string()) ++(*held)[t.get_ref<const std::string&>()];
            return true;
        };
        return env_.column(es->keys[i], v.type, list, "$type", count, &err, nullptr) == StreamResult::Ok;
    }
    // the list read whole, each element's type picked out (a fake game's member read)
    json whole;
    if (!env_.member || !env_.member(es->keys[i], v.type, list, &whole, &err, nullptr) || !whole.is_array()) return false;
    for (const json& x : whole)
        if (const auto t = x.is_object() ? x.find("$type") : x.end(); x.is_object() && t != x.end() && t->is_string()) ++(*held)[t->get<std::string>()];
    return true;
}

KilnResult Service::read_plan(const View& v, const Plan& p, const std::string& field, const Listing& es, size_t i, Taken* taken, Conv* conv,
                              json* out, std::string* why, Budget* budget, Budget* guard) {
    if (p.rc != KILN_OK) return *why = p.why, p.rc;
    const auto& object = env_.member_object ? env_.member_object : env_.member;
    const auto no_value = [&] {
        *why = this->no_value(v, p, es, i);
        return KILN_ERR_UNAVAILABLE;
    };
    const auto place = [&] { return v.name + "[" + es->ids[i] + "]." + (p.kind || p.column ? p.generic : p.one.path); };
    // Codex R3-03, R4-02: the value's Kiln text would go over what the answer has left (a batch's caller refuses the whole call);
    // Codex R4-04: or its reads over the guard (the game's form of one value). budget->over and guard->over say which it is.
    const auto too_long = [&] {
        if (budget) budget->over = true, budget->left = 0;
        *why = place() + ": its value is more than the answer may still take";
        return KILN_ERR_INVALID_ARGUMENT;
    };
    const auto too_big = [&] {
        if (guard) guard->over = true, guard->left = 0;
        *why = place() + ": the game's data of it is more than a batch reads of one value";
        return KILN_ERR_INVALID_ARGUMENT;
    };
    const auto over = [&] { return budget && budget->over ? too_long() : too_big(); };
    std::string err;
    // the reads' errors: never a refusal's text (no_value words it), so a conversion's err is not overwritten while a list is read
    std::string read_err;
    for (const TypeCheck& c : p.checks) {  // one member holding a kind: it must hold that kind (the check's read is not the answer)
        if (env_.kinds) {  // Codex R4-02: its tag, not the member made whole
            std::unordered_map<std::string, uint32_t> held;
            if (!env_.kinds(es->keys[i], v.type, c.path, &held, &read_err) || !held.count(c.type)) return no_value();
            continue;
        }
        json held;
        if (!object || !object(es->keys[i], v.type, c.path, &held, &read_err, nullptr) || !held.is_object() || held.value("$type", std::string()) != c.type)
            return no_value();
    }
    const RefFn refs = refs_of(taken);
    const KindFn kinds = [this, &v](const ViewField& variant, const Kind& k, std::string* w) { return kind_view(v, variant, k, w).get(); };
    const auto convert = [&](const json& game) {
        return p.whole  ? kind_object(v, *p.kv, game, refs, &err, kinds, conv, budget)
               : p.kind ? kind_value(v, *p.kv, p.one, game, refs, &err, kinds, conv, budget)
                        : kiln_value(v, p.one, game, refs, &err, kinds, conv, budget);
    };
    const auto refused = [&] {
        // "quest.kind: ..." -> "quest[game:quest_odd].kind: ..."
        const std::string place = v.name + "[" + es->ids[i] + "]";
        *why = err.compare(0, v.name.size() + 1, v.name + ".") == 0 ? place + err.substr(v.name.size()) : place + ": " + err;
        return KILN_ERR_UNAVAILABLE;
    };
    const auto spent = [&] { return (budget && budget->over) || (guard && guard->over); };
    // Codex R4-02: a list's elements, each converted and charged as it is read, the list's brackets and the comma before each element
    // charged as they are written: a list whose Kiln text would go over stops at the element that does, never read nor made whole.
    // false: a conversion refused an element (err), or the budget stopped it
    json list;  // made at its first element (a read of no list makes none)
    size_t made = 0;
    bool refused_element = false;
    const auto add = [&](std::optional<json> val) {
        if (!val) return refused_element = !spent(), false;
        if (!made++) list = json::array();
        list.push_back(std::move(*val));
        return true;
    };
    const auto comma = [&] { return !budget || budget->take(made ? 1 : 2); };  // the brackets with the first element, then a comma each
    const auto close = [&] {
        if (!made && budget && !budget->take(2)) return false;  // an empty list's brackets
        *out = made ? std::move(list) : json::array();
        return true;
    };
    const auto stream = [&](const auto& read) {
        const Budget initial = budget ? *budget : Budget{};
        for (int attempt = 0; attempt < 2; ++attempt) {
            const StreamResult rc = read();
            if (rc != StreamResult::Changed) return rc;
            list = nullptr;
            made = 0;
            refused_element = false;
            err.clear();
            read_err.clear();
            if (budget) *budget = initial;
        }
        return StreamResult::Changed;
    };
    const auto changed = [&] {
        *why = place() + ": the resource changed while being read";
        return KILN_ERR_UNAVAILABLE;
    };
    if (p.column) {  // fix-views-perf: every element's member, in the list's order
        const auto one = [&](json&& x) -> std::optional<json> {
            if (!p.kinds) return convert(x);
            if (x.is_null()) return !budget || budget->take(4) ? std::optional<json>(json(nullptr)) : std::nullopt;  // an empty variant
            const Kind* k = x.is_string() ? kind_typed(conv, p.one, x.get_ref<const std::string&>()) : nullptr;  // each element's kind
            if (!k) return err = v.name + "." + p.one.path + ": the game holds a kind of value Kiln has no name for on this build", std::nullopt;
            if (budget && !budget->take(text::string_text(k->name))) return std::nullopt;
            return json(k->name);
        };
        if (env_.column) {
            // Codex R3-03, R4-02: each value as the column's read makes it, converted and charged before the next is read
            const Each each = [&](json&& x) { return comma() && add(one(std::move(x))); };
            const auto rc = stream([&] { return env_.column(es->keys[i], v.type, p.game, p.rest, each, &read_err, guard); });
            if (rc == StreamResult::Changed) return changed();
            if (spent()) return over();
            if (refused_element) return refused();
            if (rc != StreamResult::Ok) return no_value();
            return close() ? KILN_OK : over();
        }
        json whole;  // the list read whole, each element's member picked out (a fake game's member read)
        const bool ok = env_.member && env_.member(es->keys[i], v.type, p.game, &whole, &read_err, guard);
        if (spent()) return over();
        if (!ok || !whole.is_array()) return no_value();
        for (const json& x : whole) {
            const json* cur = &x;
            for (size_t start = 0; cur;) {
                const size_t dot = p.rest.find('.', start);
                const std::string seg = p.rest.substr(start, dot == std::string::npos ? std::string::npos : dot - start);
                const auto it = cur->is_object() ? cur->find(seg) : cur->end();
                cur = cur->is_object() && it != cur->end() ? &*it : nullptr;
                if (dot == std::string::npos) break;
                start = dot + 1;
            }
            if (!comma() || !add(one(cur ? json(*cur) : json(nullptr)))) return spent() ? over() : refused();
        }
        return close() ? KILN_OK : over();
    }
    const auto& member = p.object ? object : env_.member;
    const std::string path = p.fill ? filled(p, field) : p.game;
    json game;
    if (p.one.kind == FieldKind::List && !p.whole && !p.object && env_.elements) {
        // Codex R4-02: a list read whole, one element at a time: each converted and charged as it is read
        const Each each = [&](json&& x) {
            return comma() && add(p.kind ? kind_element(v, *p.kv, p.one, x, refs, &err, kinds, conv, budget)
                                         : kiln_element(v, p.one, x, refs, &err, kinds, conv, budget));
        };
        bool listed = false;
        const auto rc = stream([&] { return env_.elements(es->keys[i], v.type, path, each, &game, &listed, &read_err, guard); });
        if (rc == StreamResult::Changed) return changed();
        if (spent()) return over();
        if (refused_element) return refused();
        if (rc != StreamResult::Ok) return no_value();
        if (listed) return close() ? KILN_OK : over();
        // no list here: its value converted as it is (the conversion's refusal names it)
    } else {
        const bool ok = member && member(es->keys[i], v.type, path, &game, &read_err, guard);
        if (spent()) return over();
        if (!ok) return no_value();
    }
    auto val = convert(game);  // Codex R4-02: its text charged as it is made
    if (!val) return spent() ? over() : refused();
    *out = std::move(*val);
    return KILN_OK;
}

KilnResult Service::read_one(const View& v, const Listing& es, size_t i, const std::string& field, Taken* taken, json* out, std::string* why) {
    const PlanP p = plan_of(v, field);  // outlives the converter (Codex R2-02)
    Conv conv;
    return read_plan(v, *p, field, es, i, taken, &conv, out, why);
}

// dev.32 J1b: a name the catalog refuses (two kinds of game data derive it, or its pinned type is gone) says why
std::string Service::no_view(const std::string& view) const {
    const std::string why = catalog_.why_not(view);
    return why.empty() ? "there is no view " + view + " on this game build" : why;
}

KilnResult Service::views(std::string* out) {
    std::string why;
    if (const KilnResult rc = prepare(&why); rc != KILN_OK) return *out = why, rc;
    std::map<std::string, size_t> counts;
    {
        std::lock_guard lock(mu_);
        for (const auto& [name, es] : entries_) counts[name] = es->keys.size();
    }
    json j = views_json(catalog_, counts);
    if (!unbuilt_.empty()) j["advanced"] = unbuilt_;
    *out = j.dump();
    return KILN_OK;
}

KilnResult Service::fields(const std::string& view, std::string* out) {
    std::string why;
    if (const KilnResult rc = prepare(&why); rc != KILN_OK) return *out = why, rc;
    const View* v = catalog_.find(view);
    if (!v) return *out = no_view(view), KILN_ERR_NOT_FOUND;
    json j = fields_json(*v);
    if (v->stable && env_.registry_mapping)
        for (json& f : j["fields"]) {
            std::string state, reason;
            if (!env_.registry_mapping(view + "." + f["path"].get<std::string>(), &state, &reason)) continue;
            f["state"] = state;
            if (!reason.empty()) f["reason"] = reason;
        }
    *out = j.dump();
    return KILN_OK;
}

bool live_answers(KilnResult* rc, const std::string& text) {
    switch (*rc) {
        case KILN_OK:
        case KILN_ERR_BUFFER_TOO_SMALL: return true;
        case KILN_ERR_NOT_FOUND:
        case KILN_ERR_INVALID_ARGUMENT:
            if (text.empty()) return false;
            *rc = KILN_ERR_UNAVAILABLE;
            return true;
        default: return !text.empty();
    }
}

KilnResult Service::read_stable(const View& v, const std::string& id, const std::string& field, std::string* out, size_t limit) {
    const ViewField* f = nullptr;
    const ViewField* ef = nullptr;
    if (field.find('[') != std::string::npos || field.find(']') != std::string::npos) {
        const size_t open = field.find('[');
        const size_t close = open == std::string::npos ? std::string::npos : field.find(']', open);
        if (open == std::string::npos || open == 0 || close == std::string::npos)
            return *out = v.name + "." + field + ": an element is <list>[n]", KILN_ERR_INVALID_ARGUMENT;
        const std::string list_name = field.substr(0, open);
        f = v.field(list_name);
        if (!f) return *out = v.name + " has no field " + list_name, KILN_ERR_NOT_FOUND;
        if (f->kind != FieldKind::List) return *out = v.name + "." + list_name + " is not a list", KILN_ERR_INVALID_ARGUMENT;
        ElementRef elem;
        std::string err;
        if (!indexed_read_of(field, &elem, &err))
            return *out = v.name + "." + field + ": " + err, KILN_ERR_INVALID_ARGUMENT;
        if (!elem.leaf.empty()) {
            if (f->element != FieldKind::Struct)
                return *out = v.name + "." + f->path + "'s elements have no fields", KILN_ERR_INVALID_ARGUMENT;
            ef = v.field(f->path + "[]." + elem.leaf);
            if (!ef) return *out = v.name + " has no field " + field, KILN_ERR_NOT_FOUND;
        }
    } else {
        f = v.field(field);
        if (!f) return *out = v.name + " has no field " + field, KILN_ERR_NOT_FOUND;
    }
    std::string state, reason;
    if (env_.registry_mapping && env_.registry_mapping(v.name + "." + f->path, &state, &reason) && state != "mapped")
        return *out = v.name + "[" + id + "]." + f->path + ": " + (reason.empty() ? state : reason), KILN_ERR_UNAVAILABLE;
    if (ef && env_.registry_mapping && env_.registry_mapping(v.name + "." + ef->path, &state, &reason) && state != "mapped")
        return *out = v.name + "[" + id + "]." + ef->path + ": " + (reason.empty() ? state : reason), KILN_ERR_UNAVAILABLE;
    if (!env_.registry_read) return *out = "the registry is not available here", KILN_ERR_UNAVAILABLE;
    out->clear();
    const KilnResult rc = env_.registry_read(v.name, id, field, out, limit);
    if (rc == KILN_ERR_BUFFER_TOO_SMALL && limit != SIZE_MAX)
        *out = v.name + "[" + id + "]." + field + ": its value is more than the answer may still take";
    else if (rc == KILN_ERR_NOT_FOUND)
        *out = v.name + " has no entry " + id;
    else if (rc != KILN_OK) {
        const std::string prefix = v.name + "[" + id + "]." + field + ": ";
        if (out->empty()) *out = prefix + "the registry cannot read it now";
        else if (out->compare(0, prefix.size(), prefix) != 0) *out = prefix + *out;
    }
    return rc;
}

KilnResult Service::read(const std::string& view, const std::string& id, const std::string& field, std::string* out) {
    std::string why;
    if (const KilnResult rc = prepare(&why); rc != KILN_OK) return *out = why, rc;
    const View* v = catalog_.find(view);
    if (!v) return *out = no_view(view), KILN_ERR_NOT_FOUND;
    if (v->stable) return read_stable(*v, id, field, out);
    Listing es;
    size_t i = 0;
    if (const KilnResult rc = find_entry(*v, id, &es, &i, &why); rc != KILN_OK) return *out = why, rc;
    json val;
    Taken taken{{v->name, es}};
    const PlanP p = plan_of(*v, field);
    Conv conv;
    const KilnResult rc = read_plan(*v, *p, field, es, i, &taken, &conv, &val, &why);
    if (rc != KILN_OK) {
        // logged once per field and kind of refusal (the entry's id is left out, so a refusal of every entry is one line)
        note(p->note.empty() ? why : p->note);
        return *out = why, rc;
    }
    out->clear();
    append_json(*out, val);
    return KILN_OK;
}

KilnResult Service::select(const std::string& view, const std::string& selector, std::string* out) {
    std::string why;
    if (const KilnResult rc = prepare(&why); rc != KILN_OK) return *out = why, rc;
    const View* v = catalog_.find(view);
    if (!v) return *out = no_view(view), KILN_ERR_NOT_FOUND;
    if (selector.empty()) return *out = "a selector is an id, a glob over ids or a name", KILN_ERR_INVALID_ARGUMENT;
    // review of J1d (G3b): "guid:<GUID>" selects the entries of the resource with that GUID (the game's text, any case, braces
    // allowed): the Kiln id of a GUID a live API gave (Spawn's Template, an event's template); a resource in parts gives part 0
    // first, then its other parts in the view's order
    std::string guid;
    const GuidSel gs = guid_selector(selector, &guid);
    const bool by_guid = gs != GuidSel::None;
    if (by_guid) {
        if (gs == GuidSel::Bad) return *out = kGuidForm, KILN_ERR_INVALID_ARGUMENT;
        if (v->stable)
            return *out = view + " is a registry: guid:<GUID> selects an advanced view's entries (a template's: the template view, whose ids "
                                 "are the template registries' too)",
                   KILN_ERR_INVALID_ARGUMENT;
    }
    if (v->stable) {
        if (!env_.registry_select) return *out = "the registry is not available here", KILN_ERR_UNAVAILABLE;
        // the old debug-name forms name game entries, as in a registry edit (D3): "Material_T1_Wood_Logs" is
        // game:material_t1_wood_logs, "Material_*" game:material_*; Kiln ids are lower case
        std::string sel = selector;
        if (sel != "*" && sel.find(':') == std::string::npos) sel = "game:" + sel;
        for (char& c : sel) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
        const KilnResult rc = env_.registry_select(view, json(sel).dump(), out);
        if (rc != KILN_OK) *out = view + ": the registry cannot select now";
        return rc;
    }
    const Listing es = entries(*v, &why);
    if (!es) return *out = why, KILN_ERR_UNAVAILABLE;
    json a = json::array();
    for (size_t i : selected(*es, selector, by_guid ? &guid : nullptr)) a.push_back(es->ids[i]);
    *out = a.dump();
    return KILN_OK;
}

// The entries of one listing a selector names, in the view's order (guid: the resource's entry that names it, then its other parts
// in the view's order); Codex R2-05: a batch selects in the listing it reads.
std::vector<size_t> Service::selected(const Entries& es, const std::string& selector, const std::string* guid) {
    std::vector<size_t> at;
    if (guid) {
        if (const auto first = es.by_guid.find(*guid); first != es.by_guid.end()) at.push_back(first->second);
        if (const auto more = es.other_parts.find(*guid); more != es.other_parts.end()) at.insert(at.end(), more->second.begin(), more->second.end());
        return at;
    }
    for (size_t i = 0; i < es.ids.size(); ++i)
        if (selects(selector, es.ids[i], es.names[i])) at.push_back(i);
    return at;
}

KilnResult Service::entry(const std::string& view, const std::string& id, std::string* out) {
    std::string why;
    if (const KilnResult rc = prepare(&why); rc != KILN_OK) return *out = why, rc;
    const View* v = catalog_.find(view);
    if (!v) return *out = no_view(view), KILN_ERR_NOT_FOUND;
    json fields = json::object(), refused = json::object();
    if (v->stable) {
        for (const ViewField& f : v->fields) {
            if (f.path.find("[]") != std::string::npos) continue;  // element leaves come with their list
            std::string text;
            if (read_stable(*v, id, f.path, &text) == KILN_OK) fields[f.path] = json::parse(text, nullptr, false);
            else refused[f.path] = text;
        }
        if (fields.empty() && !refused.empty() && refused.begin()->get<std::string>().find("has no entry") != std::string::npos)
            return *out = view + " has no entry " + id, KILN_ERR_NOT_FOUND;
    } else {
        Listing es;
        size_t i = 0;
        if (const KilnResult rc = find_entry(*v, id, &es, &i, &why); rc != KILN_OK) return *out = why, rc;
        Taken taken{{v->name, es}};  // every field of the entry from the listing it was found in
        // Codex R2-02: the fields' plans live as long as the converter they share (it keeps pointers into each plan's row; a plan the
        // cache did not keep, made for this call, died after its field and a later field's plan could take its memory)
        std::vector<PlanP> plans;
        Conv conv;
        for (const ViewField& f : v->fields) {
            if (f.path.find("[]") != std::string::npos) continue;
            json val;
            std::string r;
            plans.push_back(plan_of(*v, f.path));
            if (read_plan(*v, *plans.back(), f.path, es, i, &taken, &conv, &val, &r) == KILN_OK) fields[f.path] = std::move(val);
            else refused[f.path] = r;
        }
    }
    *out = json{{"view", view}, {"id", id}, {"tier", v->stable ? "stable" : "advanced"}, {"fields", fields}, {"refused", refused}}.dump();
    return KILN_OK;
}

void Service::warm() {
    std::string why;
    prepare(&why);
}

KilnResult Service::kind_fields(const std::string& view, const std::string& kind, std::string* out) {
    std::string why;
    if (const KilnResult rc = prepare(&why); rc != KILN_OK) return *out = why, rc;
    const View* v = catalog_.find(view);
    if (!v) return *out = no_view(view), KILN_ERR_NOT_FOUND;
    if (v->stable) return *out = view + " is a registry: its fields are its own (fields_json), no kinds of value", KILN_ERR_NOT_FOUND;
    const std::string generic = kind_generic(kind);
    std::string var, k, rest;
    if (!last_kind(generic, &var, &k, &rest) || !rest.empty())
        return *out = "name one kind of a variant field: " + view + ".<field>[<kind>] (template.components[lifeTime])", KILN_ERR_INVALID_ARGUMENT;
    Found fd;
    if (const KilnResult rc = find_field(*v, generic, &fd, &why); rc != KILN_OK) return *out = why, rc;
    *out = kind_fields_json(*fd.kv).dump();
    return KILN_OK;
}

namespace {
constexpr size_t kMaxManyIds = 65536, kMaxManyFields = 256, kMaxFieldPath = 1024;
// Codex R2-03: a batch's values (entries x fields) and its answer's bytes (kiln_registry_view.h); its entries are kMaxManyIds, a
// selector's too
constexpr size_t kMaxManyValues = 1u << 20, kMaxManyBytes = 64u << 20;
const char* const kManyForm = "a request is {\"ids\": [\"<id>\" or \"guid:<GUID>\", ...] or \"<selector>\", \"fields\": [\"<field>\", ...], \"reasons\"?: true or false}";
}  // namespace

// fix-views-perf: many fields of many entries in one call (kiln_registry_view.h read_many_json). One preparation, one listing and one
// plan of each field for the whole call; each value as read() gives it, each refusal as read() words it (kiln.log: once a field).
KilnResult Service::read_many(const std::string& view, const std::string& request, std::string* out) {
    std::string why;
    if (const KilnResult rc = prepare(&why); rc != KILN_OK) return *out = why, rc;
    const View* v = catalog_.find(view);
    if (!v) return *out = no_view(view), KILN_ERR_NOT_FOUND;
    const json req = json::parse(request, nullptr, false);
    if (!req.is_object()) return *out = kManyForm, KILN_ERR_INVALID_ARGUMENT;
    const auto fit = req.find("fields");
    const auto iit = req.find("ids");
    const auto rit = req.find("reasons");
    if (fit == req.end() || !fit->is_array() || fit->size() > kMaxManyFields || iit == req.end() || (!iit->is_array() && !iit->is_string()) ||
        (iit->is_array() && iit->size() > kMaxManyIds) || (rit != req.end() && !rit->is_boolean()))
        return *out = std::string(kManyForm) + " (at most 65536 ids and 256 fields)", KILN_ERR_INVALID_ARGUMENT;
    std::vector<std::string> fields;
    for (const json& f : *fit) {
        if (!f.is_string() || f.get_ref<const std::string&>().empty() || f.get_ref<const std::string&>().size() > kMaxFieldPath)
            return *out = std::string(kManyForm) + ": each field is a path of 1 to 1024 bytes", KILN_ERR_INVALID_ARGUMENT;
        fields.push_back(f.get<std::string>());
    }
    const bool reasons = rit == req.end() || rit->get<bool>();
    // Codex R2-03: one batch's bounds, its entries (a selector's too) and values before a read, its answer's bytes while it is made (a
    // valid batch of many long lists was made whole, in the game's process, before the 64 MiB a kept answer may hold was looked at)
    const size_t max_entries = env_.many_entries ? env_.many_entries : kMaxManyIds;
    const size_t max_values = env_.many_values ? env_.many_values : kMaxManyValues;
    const size_t max_bytes = env_.many_bytes ? env_.many_bytes : kMaxManyBytes;
    const size_t max_decode = env_.many_decode ? env_.many_decode : kMaxManyBytes;  // Codex R4-04: the decode guard of one value
    const auto too_many = [&](size_t n) {
        *out = view + ": a batch reads at most " + std::to_string(max_entries) + " entries a call (this one names " + std::to_string(n) + ")";
        return KILN_ERR_INVALID_ARGUMENT;
    };
    // the entries asked, in order: (the id asked, its entry; -1 none)
    std::vector<std::pair<std::string, long>> asked;
    Listing es;
    std::vector<std::string> stable_ids;
    if (v->stable) {
        if (iit->is_string()) {
            std::string text;
            if (const KilnResult rc = select(view, iit->get<std::string>(), &text); rc != KILN_OK) return *out = text, rc;
            const json a = json::parse(text, nullptr, false);
            if (a.is_array())
                for (const json& x : a)
                    if (x.is_string()) stable_ids.push_back(x.get<std::string>());
            for (size_t k = 0; k < stable_ids.size(); ++k) asked.emplace_back(stable_ids[k], static_cast<long>(k));
        } else {
            for (const json& id : *iit) {
                if (!id.is_string()) return *out = std::string(kManyForm) + ": each id is text", KILN_ERR_INVALID_ARGUMENT;
                stable_ids.push_back(id.get<std::string>());
            }
            // Codex R2-09: each id looked up in the registry on its own (its every entry, one select), as an advanced view's ids are in
            // its listing: an unknown id was an entry unless every field asked said the registry has none (no fields, or only fields
            // the registry has not or cannot read). A registry entry's id is its Kiln id in lower case, as read takes it.
            std::set<std::string> have;
            if (!stable_ids.empty()) {
                if (!env_.registry_select) return *out = "the registry is not available here", KILN_ERR_UNAVAILABLE;
                std::string text;
                if (const KilnResult rc = env_.registry_select(view, "\"*\"", &text); rc != KILN_OK) return *out = view + ": the registry cannot select now", rc;
                const json all = json::parse(text, nullptr, false);
                if (all.is_array())
                    for (const json& x : all)
                        if (x.is_string()) have.insert(x.get<std::string>());
            }
            for (size_t k = 0; k < stable_ids.size(); ++k) asked.emplace_back(stable_ids[k], have.count(lower_ascii(stable_ids[k])) ? static_cast<long>(k) : -1L);
        }
    } else {
        es = entries(*v, &why);
        if (!es) return *out = why, KILN_ERR_UNAVAILABLE;
        if (iit->is_string()) {
            const std::string sel = iit->get<std::string>();
            if (sel.empty() || sel.size() > 4096) return *out = "a selector is an id, a glob over ids or a name", KILN_ERR_INVALID_ARGUMENT;
            if (sel == "*") {
                if (es->ids.size() > max_entries) return too_many(es->ids.size());
                for (size_t i = 0; i < es->ids.size(); ++i) asked.emplace_back(es->ids[i], static_cast<long>(i));
            } else {  // Codex R2-05: selected in this batch's listing (select() took one of its own)
                std::string guid;
                const GuidSel gs = guid_selector(sel, &guid);
                if (gs == GuidSel::Bad) return *out = kGuidForm, KILN_ERR_INVALID_ARGUMENT;
                const std::vector<size_t> at = selected(*es, sel, gs == GuidSel::Ok ? &guid : nullptr);
                if (at.size() > max_entries) return too_many(at.size());
                for (size_t i : at) asked.emplace_back(es->ids[i], static_cast<long>(i));
            }
        } else {
            for (const json& id : *iit) {
                if (!id.is_string() || id.get_ref<const std::string&>().size() > kMaxFieldPath)
                    return *out = std::string(kManyForm) + ": each id is text of at most 1024 bytes", KILN_ERR_INVALID_ARGUMENT;
                const std::string& s = id.get_ref<const std::string&>();
                long at = -1;
                if (s.size() >= 5 && lower_ascii(s.substr(0, 5)) == "guid:") {  // the entry that names the resource (part 0 first)
                    std::string g = lower_ascii(s.substr(5));
                    if (g.size() == 38 && g.front() == '{' && g.back() == '}') g = g.substr(1, 36);
                    if (const auto it = es->by_guid.find(g); it != es->by_guid.end()) at = static_cast<long>(it->second);
                } else if (const auto it = es->by_id.find(s); it != es->by_id.end()) {
                    at = static_cast<long>(it->second);
                }
                asked.emplace_back(s, at);
            }
        }
    }
    if (asked.size() > max_entries) return too_many(asked.size());
    if (asked.size() * fields.size() > max_values)
        return *out = view + ": a batch reads at most " + std::to_string(max_values) + " values a call (entries x fields; this one asks " +
                      std::to_string(asked.size() * fields.size()) + ")",
               KILN_ERR_INVALID_ARGUMENT;
    const auto too_long = [&] {
        *out = view + ": a batch's answer is at most " + std::to_string(max_bytes) + " bytes (ask fewer entries or fields a call)";
        return KILN_ERR_INVALID_ARGUMENT;
    };
    std::vector<PlanP> plans;
    if (!v->stable)
        for (const std::string& f : fields) plans.push_back(plan_of(*v, f));
    std::vector<bool> noted(fields.size(), false);  // each field's kiln.log line once a call (note() keeps it once a start)
    const auto log = [&](size_t k, const std::string& r) {
        const std::string& line = plans.empty() || plans[k]->note.empty() ? r : plans[k]->note;
        if (line == r || !noted[k]) note(line);
        noted[k] = true;
    };
    std::string o = "{\"view\":" + json(view).dump() + ",\"fields\":" + json(fields).dump();
    json every = json::object();  // fields no entry reads, each named once
    for (size_t k = 0; k < plans.size(); ++k)
        if (plans[k]->rc != KILN_OK) every[std::to_string(k)] = plans[k]->why, log(k, plans[k]->why);
    if (!every.empty()) o += ",\"refused\":" + every.dump();
    o += ",\"entries\":[";
    Taken taken;
    if (es) taken[v->name] = es;
    Conv conv;
    for (size_t n = 0; n < asked.size(); ++n) {
        const auto& [id, at] = asked[n];
        if (n) o += ',';
        if (at < 0) {
            // as read words it: a registry "has no entry <id>", an advanced view "... on this game build"
            o += "{\"id\":" + json(id).dump() + ",\"missing\":" + json(view + " has no entry " + id + (v->stable ? "" : " on this game build")).dump() + "}";
            if (o.size() > max_bytes) return too_long();
            continue;
        }
        const size_t i = static_cast<size_t>(at);
        o += "{\"id\":" + json(v->stable ? id : es->ids[i]).dump();
        if (!v->stable) o += ",\"guid\":\"" + es->guids[i] + "\"";
        o += ",\"values\":[";
        std::vector<size_t> refused;
        json said = json::object();
        std::map<std::string, std::pair<bool, std::unordered_map<std::string, uint32_t>>> held;  // list -> (read, kinds held: how many of each)
        for (size_t k = 0; k < fields.size(); ++k) {
            if (k) o += ',';
            KilnResult rc;
            std::string r;
            if (v->stable) {
                std::string text;
                // Codex R4-02: the registry measures the value against what the answer has left before it writes its text (it wrote
                // the field's whole text first)
                rc = read_stable(*v, id, fields[k], &text, o.size() < max_bytes ? max_bytes - o.size() : 0);
                if (rc == KILN_ERR_BUFFER_TOO_SMALL) return too_long();
                if (rc == KILN_OK) {
                    // Codex R3-03: the registry's text (compact, as its value is written here) longer than the answer has left is never
                    // parsed (a second copy of it as values)
                    if (o.size() > max_bytes || text.size() > max_bytes - o.size()) return too_long();
                    json val = json::parse(text, nullptr, false);
                    if (!val.is_discarded()) {
                        if (!append_json(o, val, max_bytes)) return too_long();
                        continue;
                    }
                    rc = KILN_ERR_UNAVAILABLE, text = view + "[" + id + "]." + fields[k] + ": the registry's answer is not JSON";
                }
                r = std::move(text);
            } else {
                if (plans[k]->rc != KILN_OK) {
                    o += "null";
                    continue;
                }
                const Plan& pk = *plans[k];
                if (!pk.presence.empty()) {  // a kind of the root's list of kinds: the entry's kinds, once an entry
                    auto [h, fresh] = held.try_emplace(pk.presence);
                    if (fresh) h->second.first = kinds_held(*v, es, i, pk.presence, &h->second.second);
                    const auto n = h->second.second.find(pk.presence_type);
                    if (h->second.first && (n == h->second.second.end() || n->second <= pk.presence_nth)) {
                        r = no_value(*v, pk, es, i), rc = KILN_ERR_UNAVAILABLE;
                        o += "null";
                        refused.push_back(k);
                        if (reasons) said[std::to_string(k)] = r;
                        log(k, r);
                        continue;
                    }
                }
                // Codex R3-03: the value's read, its conversion and its text get what the answer has left, each stopping where it would go
                // over (one long column was decoded, converted and written whole before the answer's length was looked at). Codex R4-02:
                // the Kiln text, charged as the conversion makes it, a list one element at a time
                json val;
                Budget left{o.size() < max_bytes ? max_bytes - o.size() : 0};
                // Codex R4-04: the reads decode the game's form of the value within their own guard, never what the answer has left
                // (a value whose Kiln text fit was refused when its game form did not: its GUIDs' text, member names and "$type")
                Budget guard{max_decode};
                rc = read_plan(*v, pk, fields[k], es, i, &taken, &conv, &val, &r, &left, &guard);
                if (left.over) return too_long();
                if (guard.over)
                    return *out = view + ": " + r + " (at most " + std::to_string(max_decode) + " bytes of its text; read it alone)", KILN_ERR_INVALID_ARGUMENT;
                if (rc == KILN_OK) {
                    if (!append_json(o, val, max_bytes)) return too_long();
                    continue;
                }
            }
            o += "null";
            refused.push_back(k);
            if (reasons) said[std::to_string(k)] = r;
            log(k, r);
        }
        o += "]";
        if (!refused.empty()) o += ",\"refused\":" + json(refused).dump();
        if (!said.empty()) o += ",\"reasons\":" + said.dump();
        o += "}";
        if (o.size() > max_bytes) return too_long();
    }
    o += "]}";
    if (o.size() > max_bytes) return too_long();
    *out = std::move(o);
    return KILN_OK;
}

// ---- the C table

namespace {

Service* g_service = nullptr;
using stage::copy_out;
using stage::str;
using stage::str_ok;
constexpr size_t kMaxName = 1024, kMaxSelector = 4096, kMaxRequest = 4u << 20, kMaxKept = 64u << 20;

// fix-views-perf: the answer a call could not copy (KILN_ERR_BUFFER_TOO_SMALL), kept on the calling thread for the same call again
// (the header's retry with cap >= *out_len + 1), which copies it instead of making it twice: a chunk's lists or a batch of reads
// are megabytes, and every caller's first buffer is smaller. Any other call on the thread forgets it, and it serves only a retry
// within kKeptFor (a caller back much later reads the game's values again: a live edit may have changed them).
// Codex R2-04: and only a retry it fits (one still too short makes the answer again: a short retry kept the same answer again
// with a new time, so it could outlive its 2 s for good), of the game data it was made of (Service::stamp: no edit, no world
// started or stopped since), while the views are ready; its time and stamp are taken before it was made.
struct Kept {
    int member = -1;
    std::string args, text;
    std::chrono::steady_clock::time_point at;
    Service::Stamp stamp;
};
thread_local Kept t_kept;
constexpr auto kKeptFor = std::chrono::seconds(2);

std::string args_of(std::initializer_list<KilnStr> in) {
    std::string a;
    for (const KilnStr& s : in) a.append(s.ptr ? s.ptr : "", s.len).push_back('\0');
    return a;
}

// Codex R2-03: a call that could not make its answer (an allocation that failed, a value that is no JSON text: the game's text in
// bytes that are not UTF-8) returns KILN_ERR_INTERNAL with its reason, copied without an allocation; no exception leaves the table
KilnResult failed(const char* why, char* buf, size_t cap, size_t* out_len) noexcept {
    const size_t n = std::strlen(why);
    if (out_len) *out_len = n;
    if (buf && cap) {
        const size_t k = n < cap - 1 ? n : cap - 1;
        std::memcpy(buf, why, k);
        buf[k] = 0;
    }
    return KILN_ERR_INTERNAL;
}

template <class Make>
KilnResult answer(int member, std::initializer_list<KilnStr> in, Make make, char* buf, size_t cap, size_t* out_len) noexcept {
    if (!g_service) return KILN_ERR_UNAVAILABLE;
    if (!buf && cap) return KILN_ERR_INVALID_ARGUMENT;
    try {
        std::string args = args_of(in), text;
        Service::Stamp now;
        const bool ready = g_service->stamp(&now);
        const auto at = std::chrono::steady_clock::now();
        if (ready && t_kept.member == member && t_kept.args == args && t_kept.stamp == now && at - t_kept.at < kKeptFor && t_kept.text.size() < cap) {
            const KilnResult copied = copy_out(t_kept.text, buf, cap, out_len);
            t_kept = Kept{};
            return copied;
        }
        t_kept = Kept{};
        const KilnResult rc = make(&text);
        const KilnResult copied = copy_out(text, buf, cap, out_len);
        if (rc == KILN_OK && ready && copied == KILN_ERR_BUFFER_TOO_SMALL && text.size() <= kMaxKept)
            t_kept = Kept{member, std::move(args), std::move(text), at, now};
        return rc == KILN_OK ? copied : rc;  // a refusal keeps its code; its reason is in buf as far as it fits
    } catch (const std::bad_alloc&) {
        t_kept = Kept{};
        g_service->failed("out of memory");
        return failed("kiln.registry.view: the answer could not be made: out of memory", buf, cap, out_len);
    } catch (const std::exception& e) {
        t_kept = Kept{};
        char why[512];
        std::snprintf(why, sizeof why, "kiln.registry.view: the answer could not be made: %s", e.what());
        g_service->failed(why);
        return failed(why, buf, cap, out_len);
    } catch (...) {
        t_kept = Kept{};
        return failed("kiln.registry.view: the answer could not be made", buf, cap, out_len);
    }
}
KilnResult KILN_CALL t_views(char* buf, size_t cap, size_t* out_len) {
    return answer(0, {}, [](std::string* o) { return g_service->views(o); }, buf, cap, out_len);
}
KilnResult KILN_CALL t_fields(KilnStr view, char* buf, size_t cap, size_t* out_len) {
    if (!str_ok(view, kMaxName)) return KILN_ERR_INVALID_ARGUMENT;
    return answer(1, {view}, [&](std::string* o) { return g_service->fields(str(view), o); }, buf, cap, out_len);
}
KilnResult KILN_CALL t_read(KilnStr view, KilnStr id, KilnStr field, char* buf, size_t cap, size_t* out_len) {
    if (!str_ok(view, kMaxName) || !str_ok(id, kMaxName) || !str_ok(field, kMaxName)) return KILN_ERR_INVALID_ARGUMENT;
    return answer(2, {view, id, field}, [&](std::string* o) { return g_service->read(str(view), str(id), str(field), o); }, buf, cap, out_len);
}
KilnResult KILN_CALL t_select(KilnStr view, KilnStr selector, char* buf, size_t cap, size_t* out_len) {
    if (!str_ok(view, kMaxName) || !str_ok(selector, kMaxSelector)) return KILN_ERR_INVALID_ARGUMENT;
    return answer(3, {view, selector}, [&](std::string* o) { return g_service->select(str(view), str(selector), o); }, buf, cap, out_len);
}
KilnResult KILN_CALL t_entry(KilnStr view, KilnStr id, char* buf, size_t cap, size_t* out_len) {
    if (!str_ok(view, kMaxName) || !str_ok(id, kMaxName)) return KILN_ERR_INVALID_ARGUMENT;
    return answer(4, {view, id}, [&](std::string* o) { return g_service->entry(str(view), str(id), o); }, buf, cap, out_len);
}
KilnResult KILN_CALL t_kind_fields(KilnStr view, KilnStr kind, char* buf, size_t cap, size_t* out_len) {
    if (!str_ok(view, kMaxName) || !str_ok(kind, kMaxName)) return KILN_ERR_INVALID_ARGUMENT;
    return answer(5, {view, kind}, [&](std::string* o) { return g_service->kind_fields(str(view), str(kind), o); }, buf, cap, out_len);
}
KilnResult KILN_CALL t_read_many(KilnStr view, KilnStr request, char* buf, size_t cap, size_t* out_len) {
    if (!str_ok(view, kMaxName) || !str_ok(request, kMaxRequest)) return KILN_ERR_INVALID_ARGUMENT;
    return answer(6, {view, request}, [&](std::string* o) { return g_service->read_many(str(view), str(request), o); }, buf, cap, out_len);
}
const KilnRegistryViewApi kTable = {{sizeof(KilnRegistryViewApi), KILN_REGISTRY_VIEW_VERSION}, &t_views, &t_fields, &t_read, &t_select, &t_entry,
                                    &t_kind_fields, &t_read_many};

}  // namespace

const KilnRegistryViewApi* view_table(Service* service) {
    g_service = service;
    return &kTable;
}

// review of J1b: the file follows the catalog, not just the build. The catalog also holds what this Kiln makes of the build (the
// registries, the alias table's pins, the collisions), so a Kiln update on the same game build changes it; and a file a start
// left cut (written in place, then the process ended) was kept for good, the maintainer's check failing to read it. The same text
// is not written again (every start of the build gives the same catalog); a new one goes to a temporary file renamed over it.
bool write_catalog_file(const std::filesystem::path& file, const std::string& text) {
    namespace fs = std::filesystem;
    std::error_code ec;
    {
        std::ifstream in(file, std::ios::binary);
        if (in) {
            const std::string was((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
            if (was == text) return true;
        }
    }
    fs::create_directories(file.parent_path(), ec);
    fs::path tmp = file;
    tmp += ".tmp";
    {
        std::ofstream f(tmp, std::ios::binary | std::ios::trunc);
        if (!f) return false;
        f << text;
        f.flush();
        if (!f) {
            f.close();
            fs::remove(tmp, ec);
            return false;
        }
    }
    fs::rename(tmp, file, ec);  // replaces the older file
    if (ec) fs::remove(tmp, ec);
    return !ec;
}

}  // namespace kc::registry::views
