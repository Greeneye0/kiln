// SPDX-License-Identifier: MIT
// gate: binder declared (Kiln-held values of mod-declared and Kiln's own registries: no game memory)
// kiln.content registry stage: mod-declared registries (declared.h; the Gate, DESIGN 6.2, D15; lane G13).
#include "declared.h"

#include <algorithm>
#include <array>
#include <cctype>
#include <cstring>
#include <limits>

#include "kiln_api.h"
#include "../../../core/src/services/boot_gamedata.h"

namespace kc::registry::declared {

namespace {

std::string sha_hex(const std::string& s) { return kiln::boot_gd::hex_of(kiln::boot_gd::sha256(s)); }

std::string dump(const json& j) { return j.dump(-1, ' ', false, json::error_handler_t::replace); }

// Whether a JSON value nests deeper than max levels, counted without recursion (nlohmann parses and destroys without it; its
// writer and its copies recurse: a declaration's digest, its schema kept for views).
bool too_deep(const json& j, size_t max) {
    std::vector<std::pair<const json*, size_t>> todo{{&j, 1}};
    while (!todo.empty()) {
        const auto [v, d] = todo.back();
        todo.pop_back();
        if (!v->is_structured()) continue;
        if (d > max) return true;
        for (const json& x : *v) todo.emplace_back(&x, d + 1);
    }
    return false;
}

// Kiln names (registrygen NAME): lower camel case, letters and digits.
bool kiln_name(const std::string& s) {
    if (s.empty() || s.size() > 64 || !(s[0] >= 'a' && s[0] <= 'z')) return false;
    return std::all_of(s.begin(), s.end(), [](unsigned char c) { return std::isalnum(c) != 0; });
}

bool type_name_ok(const std::string& s) {
    if (s.empty() || s.size() > 64 || !(s[0] >= 'A' && s[0] <= 'Z')) return false;
    return std::all_of(s.begin(), s.end(), [](unsigned char c) { return std::isalnum(c) != 0; });
}

bool version_ok(const std::string& v) {
    int parts = 0;
    size_t i = 0;
    while (i <= v.size()) {
        const size_t j = v.find('.', i);
        const std::string p = v.substr(i, j == std::string::npos ? std::string::npos : j - i);
        if (p.empty() || p.size() > 9 || !std::all_of(p.begin(), p.end(), [](unsigned char c) { return std::isdigit(c) != 0; })) return false;
        ++parts;
        if (j == std::string::npos) break;
        i = j + 1;
    }
    return parts == 3;
}

// A library contributor explicitly pins its input, independently of any provider's reader.
// Only an additive version within the same breaking line can satisfy the contributor.
bool number_pin(const json& pin, const NumberSnapshot& active) {
    if (!pin.is_object() || pin.size() != 7 || !pin.contains("version") || !pin["version"].is_string()) return false;
    const auto& floor = pin["version"].get_ref<const std::string&>();
    if (!version_ok(floor) || !version_ok(active.version)) return false;
    auto parts = [](const std::string& text) {
        std::array<uint32_t, 3> digits{};
        size_t at = 0;
        for (char c : text) {
            if (c == '.') ++at;
            else digits[at] = 10 * digits[at] + unsigned(c - '0');
        }
        return digits;
    };
    const auto want = parts(floor), have = parts(active.version);
    if (want[0] != have[0] || (!want[0] && want[1] != have[1]) || have < want) return false;
    const auto phase = active.applies == Applies::Now ? "now" : active.applies == Applies::WorldLoad ? "worldLoad" : "restart";
    return pin.contains("type") && pin["type"] == "int" &&
           pin.contains("min") && pin["min"].is_number_integer() && pin["min"] == active.minimum &&
           pin.contains("max") && pin["max"].is_number_integer() && pin["max"] == active.maximum &&
           pin.contains("default") && pin["default"].is_number_integer() && pin["default"] == active.fallback &&
           pin.contains("ops") && pin["ops"] == (active.ops == FieldOps::Number ? "number" : "set") &&
           pin.contains("applies") && pin["applies"] == phase;
}

// A Kiln entry id: "<mod or game>:<name>", lower case (registrygen KILN_ID without the clash suffix).
// The two read-only pet binders key by PetDefinitionRules.ValidId, which also
// admits '~' (even before .revive or .s150) and punctuation at the start.
bool entry_id_ok(const std::string& id, bool pet = false) {
    const size_t colon = id.find(':');
    if (colon == std::string::npos || colon == 0 || colon + 1 >= id.size() || id.size() > 256) return false;
    auto ok = [](unsigned char c) { return (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '.' || c == '-'; };
    if (!pet && !((id[0] >= 'a' && id[0] <= 'z') || (id[0] >= '0' && id[0] <= '9'))) return false;
    for (size_t k = 0; k < id.size(); ++k)
        if (k != colon && !(pet && id[k] == '~') && !ok(static_cast<unsigned char>(id[k]))) return false;
    return true;
}

// registrygen GAME_WORDS: Kiln names only in a schema's texts (no keen:: names, no hex offsets).
bool game_words(const std::string& s, std::string* word) {
    for (size_t i = 0; i < s.size(); ++i) {
        if (s.compare(i, 6, "keen::") == 0 && (i == 0 || !std::isalnum(static_cast<unsigned char>(s[i - 1])))) {
            size_t j = i + 6;
            while (j < s.size() && (std::isalnum(static_cast<unsigned char>(s[j])) || s[j] == '_' || s[j] == ':')) ++j;
            *word = s.substr(i, j - i);
            return true;
        }
        if (s[i] == '0' && i + 1 < s.size() && (s[i + 1] == 'x' || s[i + 1] == 'X')) {
            const bool plus = i > 0 && s[i - 1] == '+';
            if (!plus && i > 0 && std::isalnum(static_cast<unsigned char>(s[i - 1]))) continue;
            size_t j = i + 2;
            while (j < s.size() && std::isxdigit(static_cast<unsigned char>(s[j]))) ++j;
            const size_t n = j - i - 2;
            if ((plus && n >= 1) || (n >= 4 && (j == s.size() || !std::isalnum(static_cast<unsigned char>(s[j]))))) {
                *word = s.substr(plus ? i - 1 : i, j - i + (plus ? 1 : 0));
                return true;
            }
        }
    }
    return false;
}

FieldType type_of(const std::string& t) {
    if (t == "int") return FieldType::Int;
    if (t == "float" || t == "time") return FieldType::Float;
    if (t == "bool") return FieldType::Bool;
    if (t == "enum") return FieldType::Enum;
    if (t == "flags") return FieldType::Flags;
    if (t == "ref") return FieldType::Id;
    if (t == "list") return FieldType::List;
    return FieldType::Struct;
}

bool applies_of(const std::string& a, Applies* out) {
    if (a == "now") return *out = Applies::Now, true;
    if (a == "worldLoad") return *out = Applies::WorldLoad, true;
    if (a == "restart") return *out = Applies::Restart, true;
    return false;
}

const std::set<std::string>& field_keys() {
    static const std::set<std::string> k = {"type", "doc", "applies", "ops", "readOnly", "min", "max", "unit", "values", "registry", "fields", "of",
                                            "maxItems", "side", "since", "typeName", "optional", "fixedLength", "lengthField", "lengthOffset",
                                            "joinedClient", "default"};
    return k;
}

const std::set<std::string>& top_keys() {
    static const std::set<std::string> k = {"$schema", "registrySchema", "registry", "declaredBy", "version", "stability", "experimentalId",
                                            "editsPerCall", "doc", "typeName", "ids", "traits", "entry", "raw", "backend", "applies", "fields",
                                            "entries", "kind"};
    return k;
}

Refusal refusal(const Batch& b, const Edit& e, std::string why) {
    Refusal r;
    r.mod = b.mod, r.source = b.source, r.stage = b.stage, r.n = e.n, r.reason = std::move(why);
    r.registry = e.registry, r.id = e.select.id, r.field = e.field;
    return r;
}

bool is_number_type(const std::string& t) { return t == "int" || t == "float" || t == "time"; }

struct Walk {
    Declaration* d;
    std::vector<std::string>* errs;
    std::vector<std::pair<std::string, json>> defaults;  // path, its default (checked once every row is in)
    const std::string& name;
    void err(const std::string& s) { errs->push_back(name + "." + s); }
    void warn(const std::string& s) { d->warnings.push_back(name + "." + s); }

    // registrygen check_ops: a read-only field takes none; a writable one needs ops that fit its type.
    FieldOps ops(const std::string& q, const json& spec, const std::string& t, bool ro) {
        const bool has = spec.contains("ops");
        const std::string o = has && spec["ops"].is_string() ? spec["ops"].get<std::string>() : "";
        if (ro) {
            if (has && o != "none") err(q + ": a read-only field takes no ops");
            return FieldOps::None;
        }
        static const std::map<std::string, std::vector<std::string>> fit = {
            {"int", {"number", "set"}}, {"float", {"number", "set"}}, {"time", {"number", "set"}}, {"bool", {"set"}}, {"enum", {"set"}},
            {"flags", {"set"}}, {"ref", {"set"}}, {"list", {"list", "indexed"}}};
        const auto& ok = fit.at(t);
        if (!has) {
            err(q + ": ops is missing (" + ok[0] + (ok.size() > 1 ? " or " + ok[1] : "") + ")");
            return FieldOps::None;
        }
        if (std::find(ok.begin(), ok.end(), o) == ok.end()) {
            err(q + ": ops \"" + o + "\" does not fit a " + t);
            return FieldOps::None;
        }
        return o == "number" ? FieldOps::Number : o == "set" ? FieldOps::Set : o == "list" ? FieldOps::List : FieldOps::Indexed;
    }

    // registrygen check_scalar + check_range, into the row's spec
    void scalar(const std::string& q, const json& spec, FieldSpec* f) {
        const std::string t = spec.value("type", "");
        for (const char* k : {"min", "max"}) {
            if (!spec.contains(k)) continue;
            if (!is_number_type(t)) err(q + ": " + k + " is for numbers");
            else if (!spec[k].is_number() || spec[k].is_boolean()) err(q + ": " + k + " must be a number");
        }
        if (is_number_type(t)) {
            if (!spec.contains("min") || !spec.contains("max")) err(q + ": a number field needs min and max (the IR refuses values outside them)");
            else if (spec["min"].is_number() && spec["max"].is_number()) {
                f->min = spec["min"].get<double>(), f->max = spec["max"].get<double>();
                if (*f->min > *f->max) err(q + ": min is above max");
            }
        }
        if (t == "enum" || t == "flags") {
            const json& v = spec.contains("values") ? spec["values"] : json();
            if (!v.is_array() || v.empty()) err(q + ": an " + t + " needs values");
            else {
                std::set<std::string> seen;
                for (const json& x : v) {
                    if (!x.is_string() || !kiln_name(x.get<std::string>())) {
                        err(q + ": value " + dump(x) + " is not a Kiln name (lower camel case)");
                        continue;
                    }
                    if (!seen.insert(x.get<std::string>()).second) err(q + ": values repeat");
                    f->enum_values.push_back(x.get<std::string>());
                }
                if (t == "flags" && v.size() > 32) err(q + ": at most 32 flags");
            }
        }
        if (t == "ref") {
            if (!spec.contains("registry") || !spec["registry"].is_string() || spec["registry"].get<std::string>().empty())
                err(q + ": a ref names its registry");
            else f->ref = spec["registry"].get<std::string>();  // known or declared: checked by the Host / parse below
        }
    }

    void fields(const json& fs, const std::string& prefix, const std::optional<Applies>& applies, const std::string& list_path, bool read_only) {
        if (!fs.is_object() || fs.empty()) {
            err((prefix.empty() ? std::string("(root)") : prefix) + ": fields must be a non-empty object");
            return;
        }
        for (auto it = fs.begin(); it != fs.end(); ++it) {
            const std::string key = it.key(), path = prefix + key;
            const json& spec = it.value();
            if (!kiln_name(key)) { err(path + ": \"" + key + "\" is not a Kiln name (lower camel case, letters and digits)"); continue; }
            if (!spec.is_object()) { err(path + ": a field is an object"); continue; }
            for (auto k = spec.begin(); k != spec.end(); ++k)
                if (!field_keys().count(k.key())) err(path + ": unknown key \"" + k.key() + "\"");
            const std::string t = spec.contains("type") && spec["type"].is_string() ? spec["type"].get<std::string>() : "";
            static const std::set<std::string> types = {"int", "float", "bool", "enum", "flags", "ref", "time", "struct", "list"};
            if (!types.count(t)) { err(path + ": type \"" + t + "\" is not one of int, float, bool, enum, flags, ref, time, struct, list"); continue; }
            std::optional<Applies> a = applies;
            if (spec.contains("applies")) {
                Applies x{};
                if (!spec["applies"].is_string() || !applies_of(spec["applies"].get<std::string>(), &x)) err(path + ": applies is now, worldLoad or restart");
                else a = x;
            }
            if (!a) { err(path + ": no applies (now, worldLoad or restart), on the field, its parent or the registry"); a = Applies::Restart; }
            if (spec.contains("side") && !(spec["side"].is_string() && (spec["side"] == "both" || spec["side"] == "server" || spec["side"] == "client")))
                err(path + ": side is one of both, server, client");
            if (spec.contains("joinedClient")) {
                static const std::set<std::string> jc = {"now", "worldLoad", "rejoin", "restart", "serverOnly", "localOnly", "unknown"};
                if (!spec["joinedClient"].is_string() || !jc.count(spec["joinedClient"].get<std::string>())) err(path + ": joinedClient is one of now, worldLoad, rejoin, restart, serverOnly, localOnly, unknown");
            }
            for (const char* k : {"doc", "unit", "since"})
                if (spec.contains(k)) {
                    std::string w;
                    if (!spec[k].is_string()) err(path + ": " + k + " must be text");
                    else if (game_words(spec[k].get<std::string>(), &w)) err(path + "." + k + ": names the game's \"" + w + "\" (Kiln names only)");
                    else if (const size_t n = spec[k].get<std::string>().size(); n > kMaxDocBytes)
                        warn(path + "." + k + ": text is " + std::to_string(n) + " bytes (known to work up to " + std::to_string(kMaxDocBytes) +
                             " bytes; continuing, bounded by the 1 MiB declaration limit)");
                }
            if (spec.contains("typeName") && !(spec["typeName"].is_string() && type_name_ok(spec["typeName"].get<std::string>())))
                err(path + ": typeName must be a C# type name");
            const bool ro = spec.contains("readOnly") ? spec["readOnly"].is_boolean() && spec["readOnly"].get<bool>() : read_only;
            if (spec.contains("readOnly") && !spec["readOnly"].is_boolean()) err(path + ": readOnly is true or false");
            if (spec.contains("optional") && (t != "ref" || !spec["optional"].is_boolean())) err(path + ": optional (true or false) is for ref fields only");
            for (const char* k : {"fixedLength", "lengthField", "lengthOffset"})
                if (spec.contains(k) && t != "list") err(path + ": " + std::string(k) + " is for lists only");
            if (t == "struct") {
                if (spec.contains("ops")) err(path + ": a struct has no ops (its fields have)");
                if (spec.contains("default")) err(path + ": a struct has no default (its fields have)");
                fields(spec.contains("fields") ? spec["fields"] : json(), path + ".", a, list_path, ro);
                continue;
            }
            FieldSpec f;
            f.name = path;
            f.read_only = ro;
            f.applies = *a;
            if (t == "list") {
                if (!list_path.empty()) { err(path + ": a list inside a list's elements is not supported"); continue; }
                const json& of = spec.contains("of") ? spec["of"] : json();
                const std::string ot = of.is_object() && of.contains("type") && of["type"].is_string() ? of["type"].get<std::string>() : "";
                if (!types.count(ot)) { err(path + ": a list needs \"of\" (its element)"); continue; }
                if (ot == "list") { err(path + ": a list of lists is not supported"); continue; }
                f.type = FieldType::List;
                f.ops = ops(path, spec, "list", ro);
                const bool fixed = spec.contains("fixedLength") || spec.contains("lengthField");
                if (spec.contains("fixedLength")) {
                    if (!spec["fixedLength"].is_number_integer() || spec["fixedLength"].get<int64_t>() < 1 || spec["fixedLength"].get<int64_t>() > 4096)
                        err(path + ": fixedLength is a whole number from 1 to 4096");
                    else f.fixed_length = spec["fixedLength"].get<size_t>();
                }
                if (spec.contains("lengthField")) {
                    if (!spec["lengthField"].is_string() || spec["lengthField"].get_ref<const std::string&>().empty()) err(path + ": lengthField names a field");
                    else f.length_field = spec["lengthField"].get<std::string>();
                }
                if (spec.contains("lengthOffset")) {
                    if (!spec["lengthOffset"].is_number_integer() || !spec.contains("lengthField") ||
                        (spec["lengthOffset"].is_number_unsigned() && spec["lengthOffset"].get<uint64_t>() > std::numeric_limits<int64_t>::max()))
                        err(path + ": lengthOffset is a signed whole number beside lengthField");
                    else f.length_offset = spec["lengthOffset"].get<int64_t>();
                }
                if (spec.contains("fixedLength") && spec.contains("lengthField")) err(path + ": fixedLength or lengthField, not both");
                if (fixed && !ro && f.ops != FieldOps::Indexed) err(path + ": a list of fixed length takes only indexed edits (ops indexed)");
                if (f.ops == FieldOps::Indexed && !fixed) err(path + ": ops indexed is for a list of fixed length (fixedLength or lengthField)");
                if (f.ops == FieldOps::Indexed && (ot == "struct" || ot == "flags")) err(path + ": ops indexed needs plain values");
                if (spec.contains("maxItems")) {
                    constexpr int64_t kMaxInt32 = std::numeric_limits<int32_t>::max();
                    const bool bad = !spec["maxItems"].is_number_integer() ||
                                     (spec["maxItems"].is_number_unsigned()
                                          ? (spec["maxItems"].get<uint64_t>() < 1 || spec["maxItems"].get<uint64_t>() > static_cast<uint64_t>(kMaxInt32))
                                          : (spec["maxItems"].get<int64_t>() < 1 || spec["maxItems"].get<int64_t>() > kMaxInt32));
                    if (bad) err(path + ": maxItems is a whole number from 1 to " + std::to_string(kMaxInt32));
                    else {
                        f.max_items = spec["maxItems"].get<size_t>();
                        if (f.max_items > kMaxListValues)
                            warn(path + ": maxItems is " + std::to_string(f.max_items) + " (known to work up to " + std::to_string(kMaxListValues) +
                                 "; single list values and list ops stay capped at " + std::to_string(kMaxListValues) +
                                 " in the IR, while composed lists can grow up to maxItems via appends)");
                    }
                }
                f.element = type_of(ot);
                if (ot != "struct") {
                    if (ot == "flags") err(path + ": a list of flags is not supported (flags are a set already)");
                    if (of.contains("ops") || of.contains("default") || of.contains("applies")) err(path + "[]: an element takes the list's ops, default and applies");
                    scalar(path + "[]", of, &f);
                }
                if (spec.contains("default")) defaults.emplace_back(path, spec["default"]);
                d->spec.fields[path] = f;
                if (ot == "struct") fields(of.contains("fields") ? of["fields"] : json(), path + "[].", a, path, ro);
                continue;
            }
            f.type = type_of(t);
            f.element = f.type;
            f.ops = ops(path, spec, t, ro);
            if (spec.contains("optional") && spec["optional"].is_boolean()) f.optional = spec["optional"].get<bool>();
            scalar(path, spec, &f);
            if (f.type == FieldType::Flags) f.max_items = f.enum_values.size();
            if (spec.contains("default")) {
                if (!list_path.empty()) err(path + ": default is for an entry's fields, not a list element's");
                else defaults.emplace_back(path, spec["default"]);
            }
            d->spec.fields[path] = f;
        }
    }
};

}  // namespace

const char* backend_name(Backend b) { return b == Backend::Binder ? "binder" : "kiln"; }

bool name_ok(const std::string& name, std::string* mod, std::string* local, std::string* why) {
    const size_t colon = name.find(':');
    if (colon == std::string::npos || name.find(':', colon + 1) != std::string::npos)
        return *why = "\"" + name + "\" is not <mod>:<name>", false;
    *mod = name.substr(0, colon);
    *local = name.substr(colon + 1);
    std::string err;
    if (*mod != "kiln" && !mod_id_ok(*mod, &err)) return *why = "\"" + name + "\": " + err, false;
    if (!kiln_name(*local)) return *why = "\"" + name + "\": the name after the mod is lower camel case (letters and digits, at most 64)", false;
    return true;
}

namespace {
std::string list_length_error(const RegistrySpec& spec, const std::map<std::string, Value>& fields, bool defaults) {
    for (const auto& [path, value] : fields) {
        if (value.kind != Value::List) continue;
        const FieldSpec& f = spec.fields.at(path);
        if (f.fixed_length && value.list.size() != f.fixed_length)
            return path + " holds exactly " + std::to_string(f.fixed_length) + " values";
        if (f.length_field.empty()) continue;
        const auto it = fields.find(f.length_field);
        if (it == fields.end()) {
            if (defaults) continue;  // an entry may supply the count for a default list
            return path + " needs its lengthField " + f.length_field;
        }
        const int64_t count = it->second.i, offset = f.length_offset;
        if ((offset > 0 && count > std::numeric_limits<int64_t>::max() - offset) ||
            (offset < 0 && count < std::numeric_limits<int64_t>::min() - offset) ||
            count + offset != static_cast<int64_t>(value.list.size()))
            return path + " has " + std::to_string(value.list.size()) + " values; its lengthField " + f.length_field +
                   " is " + std::to_string(count) + " with lengthOffset " + std::to_string(offset);
    }
    return {};
}

bool parse_checked(const json& doc, const std::string& mod, const std::string& source, bool kiln_own, const Schema& known, Declaration* out,
                   std::vector<std::string>* errors);
}  // namespace

bool parse(const json& doc, const std::string& mod, const std::string& source, bool kiln_own, const Schema& known, Declaration* out,
           std::vector<std::string>* errors) {
    *out = Declaration{};
    // review-gate-g13 R1: a hostile document never throws out of here nor overflows the stack (kiln-content's start and
    // kiln.registry.declared declare call this): nesting first, before anything walks or copies it; then every member's type
    if (too_deep(doc, kMaxDepth))
        return errors->push_back(source + ": the declaration nests deeper than " + std::to_string(kMaxDepth) + " levels"), false;
    const size_t before = errors->size();
    try {
        return parse_checked(doc, mod, source, kiln_own, known, out, errors);
    } catch (const std::exception& e) {
        *out = Declaration{};
        errors->resize(before);
        errors->push_back(source + ": the declaration could not be read: " + e.what());
        return false;
    }
}

namespace {
bool parse_checked(const json& doc, const std::string& mod, const std::string& source, bool kiln_own, const Schema& known, Declaration* out,
                   std::vector<std::string>* errors) {
    const size_t before = errors->size();
    if (!doc.is_object()) return errors->push_back(source + ": a declaration is a JSON object"), false;
    const std::string name = doc.contains("registry") && doc["registry"].is_string() ? doc["registry"].get<std::string>() : "";
    const std::string who = name.empty() ? source : name;
    auto err = [&](const std::string& s) { errors->push_back(who + ": " + s); };
    for (auto it = doc.begin(); it != doc.end(); ++it)
        if (!top_keys().count(it.key())) err("unknown key \"" + it.key() + "\"");
    for (const char* k : {"registrySchema", "registry", "declaredBy", "version", "doc", "fields"})
        if (!doc.contains(k)) err(std::string("\"") + k + "\" is missing");
    if (doc.contains("registry") && name.empty()) err("\"registry\" is the registry's name, a text \"<mod>:<name>\"");
    if (doc.contains("registrySchema") && doc["registrySchema"] != 1) err("registrySchema must be 1");
    std::string dmod, local, why;
    if (!name.empty() && !name_ok(name, &dmod, &local, &why)) err(why);
    const std::string by = doc.contains("declaredBy") && doc["declaredBy"].is_string() ? doc["declaredBy"].get<std::string>() : "";
    if (doc.contains("declaredBy") && by.empty()) err("declaredBy is the declaring mod's id");
    if (kiln_own) {
        if (by != "kiln" || dmod != "kiln") err("Kiln's own registries are \"kiln:<name>\", declaredBy \"kiln\"");
    } else {
        if (dmod == "kiln" || by == "kiln") err("\"kiln:\" registries are Kiln's own; a mod declares \"" + mod + ":<name>\"");
        else if (!by.empty() && by != mod) err("declaredBy is \"" + by + "\", but the declaration is " + mod + "'s (" + source + ")");
        else if (!dmod.empty() && dmod != mod) err("a mod declares registries under its own id: \"" + mod + ":" + local + "\", not \"" + name + "\"");
    }
    if (!name.empty() && known.registry(name)) err("the name is taken by one of Kiln's registries");
    if (doc.contains("kind") && doc["kind"] != "definitions") err("a declared registry is of kind definitions (instance registries are Kiln's, DESIGN 2.1)");
    out->name = name;
    out->mod = kiln_own ? "kiln" : mod;
    out->source = source;
    out->spec.name = name;
    out->version = doc.contains("version") && doc["version"].is_string() ? doc["version"].get<std::string>() : "";
    if (!version_ok(out->version)) err("version must be <major>.<minor>.<patch> (a text)");
    out->stability = !doc.contains("stability") ? "experimental" : doc["stability"].is_string() ? doc["stability"].get<std::string>() : "";
    if (out->stability != "experimental" && out->stability != "stable") err("stability is experimental or stable");
    out->spec.version = out->version;
    if (doc.contains("doc")) {
        if (!doc["doc"].is_string() || doc["doc"].get<std::string>().empty()) err("doc must be non-empty text");
        else {
            out->doc = doc["doc"].get<std::string>();
            if (out->doc.size() > kMaxDocBytes)
                out->warnings.push_back(who + ".doc: text is " + std::to_string(out->doc.size()) + " bytes (known to work up to " +
                                        std::to_string(kMaxDocBytes) + " bytes; continuing, bounded by the 1 MiB declaration limit)");
        }
    }
    if (doc.contains("experimentalId") && !(doc["experimentalId"].is_string() && doc["experimentalId"].get<std::string>().size() == 8 &&
                                            doc["experimentalId"].get<std::string>().rfind("KILNX", 0) == 0))
        err("experimentalId is KILNX<nnn>");
    if (doc.contains("typeName")) {
        if (!doc["typeName"].is_string() || !type_name_ok(doc["typeName"].get<std::string>())) err("typeName must be a C# type name");
        else out->type_name = doc["typeName"].get<std::string>();
    }
    if (doc.contains("editsPerCall")) {
        if (!doc["editsPerCall"].is_number_integer() || doc["editsPerCall"].get<int64_t>() < 4096 || doc["editsPerCall"].get<int64_t>() > 16384)
            err("editsPerCall is a whole number from 4096 to 16384");
        else out->spec.edits_per_call = doc["editsPerCall"].get<uint32_t>();
    }
    out->backend = Backend::Kiln;
    if (doc.contains("backend")) {
        if (doc["backend"] == "binder") out->backend = Backend::Binder;
        else if (doc["backend"] != "kiln") err("backend is kiln (Kiln holds the values) or binder (the declaring code maps them)");
    }
    if (doc.contains("raw") && doc["raw"] != "refused") err("raw is refused: a declared registry has no game paths (the Advanced tier is the game's registries')");
    out->spec.raw = false;
    out->spec.add = true;
    out->spec.remove = false;
    if (doc.contains("entry")) {
        const json& e = doc["entry"];
        if (!e.is_object()) err("entry is {\"add\": true|false, \"remove\": false|\"hidden\"}");
        else {
            for (auto it = e.begin(); it != e.end(); ++it)
                if (it.key() != "add" && it.key() != "remove" && it.key() != "removeDoc") err("entry: unknown key \"" + it.key() + "\"");
            if (e.contains("add")) {
                if (!e["add"].is_boolean()) err("entry.add is true or false");
                else out->spec.add = e["add"].get<bool>();
            }
            if (e.contains("remove")) {
                if (e["remove"] == false) out->spec.remove = false;
                else if (e["remove"] == "hidden") out->spec.remove = true;
                else err("entry.remove is false or \"hidden\"");
            }
        }
    }
    if (doc.contains("ids") && !(doc["ids"].is_object())) err("ids is an object ({\"rule\": \"...\"})");
    if (doc.contains("traits")) {
        if (!doc["traits"].is_object()) err("traits is an object of trait -> its doc");
        else
            for (auto it = doc["traits"].begin(); it != doc["traits"].end(); ++it) {
                if (!kiln_name(it.key()) || !it.value().is_string()) err("trait \"" + it.key() + "\" is a Kiln name with its doc");
                else out->traits[it.key()] = it.value().get<std::string>();
            }
    }
    {
        std::vector<std::pair<std::string, std::string>> texts;
        if (!out->doc.empty()) texts.emplace_back("doc", out->doc);
        if (doc.contains("ids") && doc["ids"].is_object())
            for (auto it = doc["ids"].begin(); it != doc["ids"].end(); ++it)
                if (it.value().is_string()) texts.emplace_back("ids." + it.key(), it.value().get<std::string>());
        for (const auto& [k, v] : out->traits) texts.emplace_back("traits." + k, v);
        for (const auto& [where, text] : texts) {
            std::string w;
            if (game_words(text, &w)) err(where + ": names the game's \"" + w + "\" (Kiln names only; a declared registry has no game names)");
        }
    }
    std::optional<Applies> top;
    if (doc.contains("applies")) {
        Applies a{};
        if (!doc["applies"].is_string() || !applies_of(doc["applies"].get<std::string>(), &a)) err("applies is now, worldLoad or restart");
        else top = a;
    }
    Walk w{out, errors, {}, who};
    if (doc.contains("fields")) w.fields(doc["fields"], "", top, "", false);
    if (out->spec.fields.size() > kMaxFields)
        out->warnings.push_back(who + ": " + std::to_string(out->spec.fields.size()) + " fields (known to work up to " +
                                std::to_string(kMaxFields) + "; continuing, bounded by the 1 MiB declaration limit)");
    // lengthField: a read-only whole number of the same registry (registrygen check_lengths)
    for (const auto& [p, f] : out->spec.fields) {
        if (f.length_field.empty()) continue;
        const auto o = out->spec.fields.find(f.length_field);
        if (o == out->spec.fields.end() || o->second.type != FieldType::Int) err(p + ": lengthField \"" + f.length_field + "\" is not a whole-number field of " + name);
        else if (!o->second.read_only) err(p + ": lengthField \"" + f.length_field + "\" must be read-only");
    }
    // refs: a registry Kiln has, this declaration itself, or another declaration (the Host checks those once all are in); a
    // declared one by its name's rules (review-gate-g13 R4: any text with a colon was taken, "keen::Thing" too)
    for (const auto& [p, f] : out->spec.fields) {
        if (f.ref.empty() || known.registry(f.ref) || f.ref == name) continue;
        std::string rm, rl, rw;
        if (!is_declared_name(f.ref)) err(p + ": ref names registry \"" + f.ref + "\", which Kiln does not know");
        else if (!name_ok(f.ref, &rm, &rl, &rw)) err(p + ": ref names \"" + f.ref + "\", which is no registry name (" + rw + ")");
    }
    {
        Schema one;
        one.registries[name] = out->spec;
        link_elements(&one);
        out->spec = one.registries[name];
    }
    size_t default_values = 0;
    for (const auto& [p, j] : w.defaults) {
        const FieldSpec* f = out->spec.field(p);
        Value v;
        std::string e;
        if (!f) continue;
        if (!value_of(j, *f, false, &v, &e)) err("default of " + e);
        else default_values += values_of(v), out->defaults[p] = std::move(v);
    }
    if (const std::string why = list_length_error(out->spec, out->defaults, true); !why.empty()) err("default of " + why);
    if (default_values > kMaxValues) err("the defaults hold " + std::to_string(default_values) + " values: at most " + std::to_string(kMaxValues) + " of one declared registry");
    if (doc.contains("entries") && errors->size() == before) {
        std::vector<std::string> ee;
        if (!parse_entries(doc["entries"], *out, &out->entries, &ee))
            for (const std::string& e : ee) err("entries: " + e);
    }
    out->schema = doc;
    out->digest = sha_hex(dump(doc));
    return errors->size() == before;
}
}  // namespace

bool parse_text(const std::string& text, const std::string& mod, const std::string& source, bool kiln_own, const Schema& known, Declaration* out,
                std::vector<std::string>* errors) {
    if (text.size() > kMaxSchemaBytes) return errors->push_back(source + ": a declaration is at most 1 MiB"), false;
    const json doc = json::parse(text, nullptr, false, true);  // comments allowed, as packs
    if (doc.is_discarded()) return errors->push_back(source + ": not JSON"), false;
    return parse(doc, mod, source, kiln_own, known, out, errors);
}

bool parse_entries(const json& doc, const Declaration& d, std::vector<BaseModel::Entry>* out, std::vector<std::string>* errors) {
    out->clear();
    const size_t before = errors->size();
    if (!doc.is_object()) return errors->push_back("entries is an object of \"<kiln id>\": {\"<field>\": <value>}"), false;
    if (doc.size() > kMaxEntries) return errors->push_back("at most " + std::to_string(kMaxEntries) + " entries"), false;
    const bool pet = d.mod == "kiln" && (d.name == "kiln:itemCosts" || d.name == "kiln:clearance");
    size_t held = 0;  // review-gate-g13 R2: counted while read, refused past kMaxValues (before: entries x defaults, unbounded)
    for (auto it = doc.begin(); it != doc.end(); ++it) {
        const std::string id = it.key();
        if (!entry_id_ok(id, pet)) {
            errors->push_back("\"" + id + "\" is not a Kiln id (\"<mod>:<name>\", lower case: a-z, 0-9, '.', '_', '-')");
            continue;
        }
        if (!it.value().is_object()) {
            errors->push_back(id + ": an entry is {\"<field>\": <value>, ...}");
            continue;
        }
        BaseModel::Entry e;
        e.id = id;
        std::function<void(const json&, const std::string&)> fill = [&](const json& o, const std::string& prefix) {
            for (auto f = o.begin(); f != o.end(); ++f) {
                if (prefix.empty() && f.key() == "_traits") {
                    if (!f.value().is_array()) { errors->push_back(id + ": _traits is a list of trait names"); continue; }
                    for (const json& t : f.value()) {
                        if (!t.is_string() || !kiln_name(t.get<std::string>()) || (!d.traits.empty() && !d.traits.count(t.get<std::string>())))
                            errors->push_back(id + ": trait " + dump(t) + " is not one of " + d.name + "'s traits");
                        else e.traits.insert(t.get<std::string>());
                    }
                    continue;
                }
                const std::string path = prefix + f.key();
                const FieldSpec* spec = path.find('[') == std::string::npos ? d.spec.field(path) : nullptr;
                if (spec) {
                    Value v;
                    std::string why;
                    if (!value_of(f.value(), *spec, false, &v, &why)) errors->push_back(id + ": " + why);
                    else e.fields[path] = std::move(v);
                    continue;
                }
                const auto sub = d.spec.fields.lower_bound(path + ".");
                if (f.value().is_object() && sub != d.spec.fields.end() && sub->first.rfind(path + ".", 0) == 0) {
                    fill(f.value(), path + ".");
                    continue;
                }
                errors->push_back(id + ": " + d.name + " has no field \"" + path + "\"");
            }
        };
        fill(it.value(), "");
        for (const auto& [p, v] : d.defaults)
            if (!e.fields.count(p)) e.fields[p] = v;
        if (const std::string why = list_length_error(d.spec, e.fields, false); !why.empty()) errors->push_back(id + ": " + why);
        for (const auto& [p, v] : e.fields) held += values_of(v);
        if (held > kMaxValues) {
            errors->push_back("the entries hold more than " + std::to_string(kMaxValues) + " values (every entry's fields with " + d.name +
                              "'s defaults, a list's elements one each): Kiln holds at most that many of one declared registry");
            break;
        }
        out->push_back(std::move(e));
    }
    if (errors->size() != before) out->clear();
    return errors->size() == before;
}

size_t values_of(const Value& v) {
    size_t n = 1;
    for (const Value& x : v.list) n += values_of(x);  // a list of structs: two levels (the schema allows no deeper value)
    return n;
}

json resolved_json(const std::string& registry, const Resolved& r) {
    json entries = json::object();
    for (const auto& [id, fields] : r.entries) {
        json o = json::object();
        for (const auto& [k, v] : fields) o[k] = v.to_json();
        entries[id] = std::move(o);
    }
    return {{"registry", registry}, {"generation", r.generation}, {"entries", std::move(entries)}};
}

// ---------------------------------------------------------------- the Host

// NumberView is read by a compiled binding without re-parsing the schema or looking up
// a field by name on a call. Revision zero is permanently unavailable until a valid stage.
void NumberView::publish(NumberSnapshot next, uint64_t& revision) {
    std::lock_guard lk(mu_);
    next.revision = value_.revision;
    if (value_ == next && value_.revision) return;
    next.revision = ++revision;
    value_ = std::move(next);
    revision_.store(value_.revision, std::memory_order_release);
}

void NumberView::close() {
    std::lock_guard lk(mu_);
    value_ = {};
    revision_.store(0, std::memory_order_release);
}

Host::~Host() { close_numbers_locked(); }

void Host::set_warn(WarnFn fn) {
    std::lock_guard lk(mu_);
    warn_ = std::move(fn);
}

void Host::close_numbers_locked() {
    for (const auto& weak : numbers_)
        if (auto number = weak.lock()) number->close();
    numbers_.clear();
}

std::shared_ptr<NumberView> Host::watch_number(const FieldRef& target, const std::string& mod, const std::string& key,
                                               const std::string& source_digest) {
    if (!kiln_name(target.field) || !entry_id_ok(target.id) || target.registry.size() > 129 ||
        (mod.empty() != key.empty()) || (!key.empty() && (mod.size() > 64 || !kiln_name(key)))) return {};
    std::lock_guard lk(mu_);
    if (!staged_ || !staged_names_.count(target.registry)) return {};
    if (!source_digest.empty()) {
        const auto* source = decl_locked(target.registry);
        if (!source || source->number_source_digest != source_digest) return {};
    }
    std::erase_if(numbers_, [](const auto& w) { return w.expired(); });
    if (numbers_.size() >= 1024) return {};
    auto view = std::make_shared<NumberView>();
    view->target_ = target;
    view->mod_ = mod;
    view->key_ = key;
    const auto state = number_locked(*view);
    if (!state) return {};
    view->publish(*state, number_revision_);
    numbers_.push_back(view);
    return view;
}

void Host::refresh_numbers_locked() {
    std::erase_if(numbers_, [this](const auto& weak) {
        auto view = weak.lock();
        if (!view) return true;
        if (auto state = number_locked(*view)) view->publish(std::move(*state), number_revision_);
        else view->close();
        return false;
    });
}

std::optional<NumberSnapshot> Host::number_locked(const NumberView& input) const {
    const FieldRef& target = input.target_;
    auto reg = resolved_.find(target.registry);
    const auto* decl = decl_locked(target.registry);
    if (!decl || reg == resolved_.end() || decl->d.backend != Backend::Kiln || left_out_.count(target.registry)) return {};
    const Declaration& d = decl->d;
    const auto& resolved = reg->second;
    const auto spec = d.spec.fields.find(target.field);
    const auto fallback = d.defaults.find(target.field);
    const auto entry = resolved.index.find(target.id);
    if (spec == d.spec.fields.end() || fallback == d.defaults.end() || entry == resolved.index.end()) return {};
    const auto& f = spec->second;
    auto whole = [](std::optional<double> v) {
        return v && *v >= INT32_MIN && *v <= INT32_MAX && *v == static_cast<int32_t>(*v);
    };
    if (f.type != FieldType::Int || !whole(f.min) || !whole(f.max) || f.read_only || f.optional ||
        (f.ops != FieldOps::Number && f.ops != FieldOps::Set) || fallback->second.kind != Value::Int ||
        f.side == "client" || f.raw_tier) return {};
    const auto& fields = resolved.entries[entry->second].second;
    auto value = fields.find(target.field);
    if (value == fields.end() || value->second.kind != Value::Int) return {};
    NumberSnapshot snapshot;
    snapshot.version = d.version;
    snapshot.minimum = int64_t(*f.min);
    snapshot.maximum = int64_t(*f.max);
    snapshot.fallback = fallback->second.i;
    snapshot.value = value->second.i;
    snapshot.ops = f.ops;
    snapshot.applies = f.applies;
    if (input.key_.empty()) return snapshot;
    auto match = std::find_if(live_.begin(), live_.end(), [&](const auto& pair) {
        return pair.second.mod == input.mod_ && pair.second.key == input.key_;
    });
    if (match == live_.end()) return snapshot;
    const auto& batch = match->second.batch;
    // Live source names are assigned by this host. A same-named recorded batch is ambiguous.
    for (const auto& m : kept_)
        if (m.id == input.mod_)
            for (const Batch& recorded : m.batches)
                if (recorded.source == batch.source) return snapshot;
    if (batch.edits.size() != 1) return snapshot;
    const Edit& e = batch.edits.front();
    if (e.registry != target.registry || e.select.id != target.id || e.field != target.field) return snapshot;
    const auto found = shown_.fields.find(target);
    if (found == shown_.fields.end()) return snapshot;
    for (const ChainRow& row : found->second.chain) {
        if (row.kind == WriterKind::Registry && !row.stand_in && row.mod == input.mod_ &&
            row.source == batch.source && row.n == e.n && row.op.set) {
            snapshot.effective = snapshot.accepted = true;
            snapshot.contributor = match->second.owner;
        } else if (row.op.set || row.op.base_game || row.kind != WriterKind::Registry || row.list != ListOp::None) {
            // A subsequent relative addition composes over the set. A later absolute
            // assignment or operation from the game base discards its contribution.
            snapshot.effective = false;
        }
    }
    return snapshot;
}

bool Host::declare(const json& doc, const std::string& mod, const std::string& source, uint64_t owner, bool kiln_own, const Schema& known,
                   std::vector<std::string>* errors) {
    return declare_impl(doc, mod, source, owner, kiln_own, known, errors, {});
}

bool Host::declare_impl(const json& doc, const std::string& mod, const std::string& source, uint64_t owner, bool kiln_own,
                        const Schema& known, std::vector<std::string>* errors, std::string source_digest) {
    Declaration d;
    std::vector<std::string> errs;
    const bool ok = parse(doc, mod, source, kiln_own, known, &d, &errs);
    std::vector<std::pair<std::string, std::string>> pushes;
    std::vector<std::string> warnings;
    WarnFn warn_cb;
    {
        std::lock_guard lk(mu_);
        if (known_.registries.empty()) known_ = known;
        if (ok) {
            if (const auto it = decls_.find(d.name); it != decls_.end() && it->second.d.source != source)
                errs.push_back(d.name + ": already declared by " + it->second.d.mod + " (" + it->second.d.source + "); this declaration (" + source + ") is not taken");
            else if (it != decls_.end() && staged_)
                errs.push_back(d.name + ": a changed declaration waits for the next start (the registry was composed at this start's stage)");
        }
        if (!ok || !errs.empty()) {
            refused_[{mod, source}] = errs;
            errors->insert(errors->end(), errs.begin(), errs.end());
            return false;
        }
        refused_.erase({mod, source});
        Decl& x = decls_[d.name];
        const bool fresh = x.d.name.empty();
        x.d = std::move(d);
        if (fresh && decls_.size() > kMaxDeclared && declared_warned_.insert(x.d.mod).second) {
            x.d.warnings.push_back(x.d.name + ": " + std::to_string(decls_.size()) +
                                   " declared registries in this process (known to work up to " + std::to_string(kMaxDeclared) +
                                   "; continuing as the table grows, while state/registry.json lists at most 2000 declared rows)");
        }
        warnings = x.d.warnings;
        warn_cb = warn_;
        x.number_source_digest = std::move(source_digest);
        x.owner = owner;
        x.kiln_own = kiln_own;
        ++generation_;
        if (staged_ && fresh) {  // declared after the stage: its entries are there for reads and live changes, edits at the next start
            Resolved r = base_resolved_locked(x);
            r.generation = generation_;
            resolved_[x.d.name] = r;
            pushes.emplace_back(x.d.name, dump(resolved_json(x.d.name, r)));
        }
    }
    if (warn_cb)
        for (const std::string& w : warnings) warn_cb(w);
    push(pushes);
    return true;
}

bool Host::declare_text(const std::string& text, const std::string& mod, const std::string& source, uint64_t owner, bool kiln_own,
                        const Schema& known, std::vector<std::string>* errors, bool pin_numbers) {
    if (text.size() > kMaxSchemaBytes) {
        errors->push_back(source + ": a declaration is at most 1 MiB");
        std::lock_guard lk(mu_);
        refused_[{mod, source}] = *errors;
        return false;
    }
    const json doc = json::parse(text, nullptr, false, true);
    if (doc.is_discarded()) {
        errors->push_back(source + ": not JSON");
        std::lock_guard lk(mu_);
        refused_[{mod, source}] = {source + ": not JSON"};
        return false;
    }
    return declare_impl(doc, mod, source, owner, kiln_own, known, errors,
                        pin_numbers && !owner && !kiln_own ? sha_hex(text) : std::string{});
}

void Host::forget_source(const std::string& source) {
    std::lock_guard lk(mu_);
    std::erase_if(refused_, [&](const auto& kv) { return kv.first.second == source; });
    if (staged_) return;  // composed at this start: kept until the next one
    for (auto it = decls_.begin(); it != decls_.end();)
        if (it->second.d.source == source) it = decls_.erase(it), ++generation_;
        else ++it;
}

const Host::Decl* Host::decl_locked(const std::string& registry) const {
    const auto it = decls_.find(registry);
    return it == decls_.end() ? nullptr : &it->second;
}

bool Host::provide(const std::string& registry, const std::string& mod, bool kiln_own, const json& entries, std::string* why) {
    std::vector<std::pair<std::string, std::string>> pushes;
    {
        std::lock_guard lk(mu_);
        const auto it = decls_.find(registry);
        if (it == decls_.end()) return *why = "no declared registry " + registry, false;
        Decl& x = it->second;
        if (x.d.backend != Backend::Binder) return *why = registry + " is held by Kiln (backend kiln): its entries are the declaration's and the mods' adds", false;
        if (kiln_own != x.kiln_own || (!kiln_own && mod != x.d.mod))
            return *why = registry + " is " + x.d.mod + "'s: only its declaring code gives its entries", false;
        std::vector<BaseModel::Entry> got;
        std::vector<std::string> errs;
        if (too_deep(entries, kMaxDepth)) return *why = "the entries nest deeper than " + std::to_string(kMaxDepth) + " levels", false;
        if (dump(entries).size() > kMaxEntriesBytes) return *why = "an entries document is at most 16 MiB", false;
        bool read = false;
        try {
            read = parse_entries(entries, x.d, &got, &errs);
        } catch (const std::exception& e) {
            errs.assign(1, std::string("the entries could not be read: ") + e.what());
        }
        if (!read) {
            *why = errs.empty() ? "the entries cannot be read" : errs.front();
            if (errs.size() > 1) *why += " (and " + std::to_string(errs.size() - 1) + " more)";
            return false;
        }
        {  // review-gate-g13 R2: the declaration's entries and the binder's together, as entries_locked joins them
            std::set<std::string> ids;
            size_t held = 0;
            for (const BaseModel::Entry& e : got) {
                ids.insert(e.id);
                for (const auto& [p, v] : e.fields) held += values_of(v);
            }
            for (const BaseModel::Entry& e : x.d.entries)
                if (ids.insert(e.id).second)
                    for (const auto& [p, v] : e.fields) held += values_of(v);
            if (ids.size() > kMaxEntries) return *why = "with the declaration's, " + std::to_string(ids.size()) + " entries: at most " + std::to_string(kMaxEntries), false;
            if (held > kMaxValues)
                return *why = "with the declaration's, the entries hold " + std::to_string(held) + " values (every entry's fields with " + registry +
                              "'s defaults, a list's elements one each): at most " + std::to_string(kMaxValues), false;
        }
        x.provided = std::move(got);
        x.has_provided = true;
        x.provided_digest = sha_hex(dump(entries));
        ++generation_;
        if (staged_ && !recompose_locked(why, &pushes)) return false;
    }
    push(pushes);
    told();
    return true;
}

std::vector<BaseModel::Entry> Host::entries_locked(const Decl& x) const {
    std::vector<BaseModel::Entry> out = x.d.entries;
    for (const BaseModel::Entry& p : x.provided) {
        const auto same = std::find_if(out.begin(), out.end(), [&](const BaseModel::Entry& e) { return e.id == p.id; });
        if (same != out.end()) *same = p;  // a binder's value of a declared entry is the entry's base
        else out.push_back(p);
    }
    if (out.size() > kMaxEntries) out.resize(kMaxEntries);
    return out;
}

Resolved Host::base_resolved_locked(const Decl& x) const {
    Resolved r;
    for (BaseModel::Entry& e : entries_locked(x)) {
        r.index[e.id] = r.entries.size();
        r.entries.emplace_back(e.id, std::move(e.fields));
    }
    return r;
}

std::vector<std::string> Host::unresolved_locked(const Decl& x) const {
    std::vector<std::string> out;
    for (const auto& [p, f] : x.d.spec.fields)
        if (!f.ref.empty() && f.ref != x.d.name && !known_.registry(f.ref) && !decls_.count(f.ref))
            out.push_back(p + ": ref names registry \"" + f.ref + "\", which nobody declares: " + x.d.name + " is left out of the stage (its edits are refused as of no registry)");
    return out;
}

void Host::merge_into(Schema* schema) const {
    std::lock_guard lk(mu_);
    for (const auto& [name, x] : decls_) {
        bool refs_ok = true;
        for (const auto& [p, f] : x.d.spec.fields)
            if (!f.ref.empty() && !schema->registry(f.ref) && !decls_.count(f.ref)) refs_ok = false;
        if (!refs_ok) continue;  // report_json names it
        schema->registries[name] = x.d.spec;
    }
}

void Host::base_into(BaseModel* base) const {
    std::lock_guard lk(mu_);
    for (const auto& [name, x] : decls_) base->registries[name] = entries_locked(x);
}

bool Host::declared(const std::string& registry) const {
    std::lock_guard lk(mu_);
    return decls_.count(registry) != 0;
}

std::optional<Declaration> Host::find(const std::string& registry) const {
    std::lock_guard lk(mu_);
    const Decl* x = decl_locked(registry);
    return x ? std::optional<Declaration>(x->d) : std::nullopt;
}

std::vector<std::string> Host::names() const {
    std::lock_guard lk(mu_);
    std::vector<std::string> out;
    for (const auto& [n, x] : decls_) out.push_back(n);
    return out;
}

std::string Host::digest() const {
    std::lock_guard lk(mu_);
    std::string s;
    for (const auto& [n, x] : decls_) s += n + " " + x.d.digest + " " + (x.has_provided ? x.provided_digest : "-") + "\n";
    return s.empty() ? std::string() : sha_hex(s);
}

std::vector<std::pair<std::string, std::string>> Host::resolve_locked(const Result& r, std::map<std::string, Resolved>* out) {
    std::vector<std::pair<std::string, std::string>> pushes;
    left_out_.clear();
    for (const auto& [name, x] : decls_) {
        std::set<std::string> removed;
        for (const EntryRef& e : r.removed)
            if (e.registry == name) removed.insert(e.id);
        Resolved res;
        size_t held = 0;
        // review-gate-g13 R2: an entry another mod added past kMaxValues values is left out, and said (the declaration's and the
        // binder's own are bounded when they are given)
        auto put = [&](const std::string& id, std::map<std::string, Value> fields, bool added) {
            for (auto it = r.fields.lower_bound({name, id, ""}); it != r.fields.end() && it->first.registry == name && it->first.id == id; ++it)
                if (!is_raw_field(it->first.field)) fields[it->first.field] = it->second.result;
            size_t n = 0;
            for (const auto& [p, v] : fields) n += values_of(v);
            for (const auto& [p, v] : x.d.defaults)
                if (!fields.count(p)) n += values_of(v);
            if (added && held + n > kMaxValues) return ++left_out_[name], void();
            held += n;
            for (const auto& [p, v] : x.d.defaults)
                if (!fields.count(p)) fields[p] = v;
            res.index[id] = res.entries.size();
            res.entries.emplace_back(id, std::move(fields));
        };
        for (BaseModel::Entry& e : entries_locked(x))
            if (!removed.count(e.id)) put(e.id, std::move(e.fields), false);
        for (const EntryRef& a : r.added) {
            if (a.registry != name || removed.count(a.id) || res.index.count(a.id)) continue;
            const auto def = r.definitions.find(a);
            put(a.id, def == r.definitions.end() ? std::map<std::string, Value>{} : def->second.values, true);
        }
        const auto prev = resolved_.find(name);
        const std::string before = prev == resolved_.end() ? std::string() : dump(resolved_json(name, Resolved{0, prev->second.entries, {}}));
        const std::string after = dump(resolved_json(name, Resolved{0, res.entries, {}}));
        res.generation = prev == resolved_.end() || before != after ? ++generation_ : prev->second.generation;
        if (prev == resolved_.end() || before != after || !staged_) pushes.emplace_back(name, dump(resolved_json(name, res)));
        (*out)[name] = std::move(res);
    }
    return pushes;
}

Schema Host::schema_locked() const {
    Schema s;
    for (const auto& [name, x] : decls_) s.registries[name] = x.d.spec;
    // Even an empty target registry has a type. The reference checker permits game ids in a partial base
    // and requires a matching entry for every mod id, including refs inside list elements.
    for (const auto& [name, x] : decls_)
        for (const auto& [p, f] : x.d.spec.fields) {
            if (f.ref.empty() || s.registry(f.ref) || !known_.registry(f.ref)) continue;
            RegistrySpec stub;
            stub.name = f.ref;
            stub.add = stub.remove = false;
            s.registries.emplace(f.ref, std::move(stub));
        }
    return s;
}

void Host::take(const Result& r, const std::vector<ModInput>& inputs) {
    std::vector<std::pair<std::string, std::string>> pushes;
    {
        std::lock_guard lk(mu_);
        kept_.clear();
        shown_ = Result{}, composed_.clear(), recomposed_ = nullptr, tell_ = false;
        for (const ModInput& in : inputs) {
            ModInput k;
            k.id = in.id;
            k.generation = in.generation;
            for (const Batch& b : in.batches) {
                Batch c = b;
                c.edits.clear();
                for (const Edit& e : b.edits)
                    if (decls_.count(e.registry)) c.edits.push_back(e);
                if (!c.edits.empty()) k.batches.push_back(std::move(c));
            }
            kept_.push_back(std::move(k));  // its place and generation also apply to future live edits
        }
        // Built-in base ids have the game: prefix. The stage's surviving additions are the mod ids
        // a live ref can name, including a registry declared after this handoff.
        stub_ids_.clear();
        for (const EntryRef& a : r.added)
            if (!is_declared_name(a.registry)) stub_ids_[a.registry].insert(a.id);
        for (const EntryRef& a : r.removed)
            if (auto ids = stub_ids_.find(a.registry); ids != stub_ids_.end()) ids->second.erase(a.id);
        composed_.clear();
        for (const ModInput& k : kept_)
            for (const Batch& b : k.batches)
                for (const Edit& e : b.edits) composed_.insert({k.id, b.source, e.n});
        shown_locked(r);
        std::map<std::string, Resolved> next;
        pushes = resolve_locked(r, &next);
        resolved_ = std::move(next);
        staged_ = true;
        staged_names_.clear();
        for (const auto& [name, decl] : decls_)
            if (unresolved_locked(decl).empty()) staged_names_.insert(name);
        refresh_numbers_locked();
    }
    push(pushes);
}

void Host::shown_locked(const Result& r) {
    shown_ = Result{};
    for (const auto& [ref, fo] : r.fields)
        if (decls_.count(ref.registry)) shown_.fields.emplace(ref, fo);
    for (const Line& l : r.lines)
        if (decls_.count(l.field.registry)) shown_.lines.push_back(l);
    for (const Refusal& x : r.refused)  // a live change's own refusals are its caller's (change's report), not registry.json's
        if (decls_.count(x.registry) && x.source.rfind("live:", 0) != 0 && composed_.count({x.mod, x.source, x.n})) shown_.refused.push_back(x);
}

Result Host::overlay(Result r) const {
    std::lock_guard lk(mu_);
    if (!staged_) return r;
    auto ours = [&](const std::string& registry) { return decls_.count(registry) != 0; };
    for (auto it = r.fields.begin(); it != r.fields.end();) it = ours(it->first.registry) ? r.fields.erase(it) : std::next(it);
    for (const auto& [ref, fo] : shown_.fields) r.fields[ref] = fo;
    std::erase_if(r.lines, [&](const Line& l) { return ours(l.field.registry); });
    r.lines.insert(r.lines.end(), shown_.lines.begin(), shown_.lines.end());
    std::erase_if(r.refused, [&](const Refusal& x) { return ours(x.registry) && composed_.count({x.mod, x.source, x.n}); });
    r.refused.insert(r.refused.end(), shown_.refused.begin(), shown_.refused.end());
    return r;
}

void Host::on_recomposed(std::function<void()> fn) {
    std::lock_guard lk(mu_);
    recomposed_ = std::move(fn);
}

void Host::told() {
    std::function<void()> fn;
    {
        std::lock_guard lk(mu_);
        if (!tell_) return;
        tell_ = false;
        fn = recomposed_;
    }
    if (fn) fn();
}

bool Host::staged() const {
    std::lock_guard lk(mu_);
    return staged_;
}

bool Host::recompose_locked(std::string* why, std::vector<std::pair<std::string, std::string>>* pushes) {
    if (!staged_) return true;  // before the stage: the stage composes
    const Schema s = schema_locked();
    BaseModel b;
    for (const auto& [name, x] : decls_) b.registries[name] = entries_locked(x);
    for (const auto& [reg, ids] : stub_ids_) {
        if (!s.registry(reg)) continue;
        auto& es = b.registries[reg];
        for (const std::string& id : ids) {
            BaseModel::Entry e;
            e.id = id;
            es.push_back(std::move(e));
        }
    }
    std::vector<ModInput> in = kept_;
    for (const auto& [h, l] : live_) {
        const auto it = std::find_if(in.begin(), in.end(), [&](const ModInput& m) { return m.id == l.mod; });
        if (it != in.end()) it->batches.push_back(l.batch);
        else {
            ModInput m;
            m.id = l.mod;
            m.batches.push_back(l.batch);
            in.push_back(std::move(m));
        }
    }
    Result r;
    try {
        r = compose(s, b, {}, in);
    } catch (const std::exception& e) {
        // In particular, owner withdrawal must never leave its previous witnesses usable.
        close_numbers_locked();
        return *why = std::string("the declared registries could not be composed: ") + e.what(), false;
    }
    std::map<std::string, Resolved> next;
    *pushes = resolve_locked(r, &next);
    resolved_ = std::move(next);
    last_refused_ = r.refused;
    shown_locked(r);  // R8: registry.json's part, written again (told)
    refresh_numbers_locked();  // before releasing the lock and before any queued value watcher
    tell_ = true;
    return true;
}

bool Host::recompose(std::string* why) {
    std::vector<std::pair<std::string, std::string>> pushes;
    {
        std::lock_guard lk(mu_);
        if (!recompose_locked(why, &pushes)) return false;
    }
    push(pushes);
    told();
    return true;
}

int Host::change(uint64_t owner, const std::string& mod, const std::string& ir, uint64_t* handle, std::string* report) {
    *handle = 0;
    std::vector<std::pair<std::string, std::string>> pushes;
    std::string warn_msg;
    WarnFn warn_cb;
    json rep = {{"accepted", 0}, {"refused", json::array()}};
    {
        std::lock_guard lk(mu_);
        if (!staged_) {
            rep["error"] = "declared registries take live changes once the stage ran; before it, submit the edits (kiln.registry submit)";
            *report = dump(rep);
            return KILN_ERR_UNAVAILABLE;
        }
        size_t held = 0, bytes = 0;
        for (const auto& [h, l] : live_) held += l.owner == owner, bytes += l.bytes;
        if (bytes + ir.size() > kMaxLiveBytes) {
            rep["error"] = "the live changes of declared registries would hold more than 64 MiB of IR: revert some first";
            *report = dump(rep);
            return KILN_ERR_INVALID_ARGUMENT;
        }
        const Schema s = schema_locked();
        Batch b;
        std::vector<Refusal> refused;
        std::string err;
        if (ir.size() > (16u << 20)) {
            rep["error"] = "the IR document is larger than 16 MiB";
            *report = dump(rep);
            return KILN_ERR_INVALID_ARGUMENT;
        }
        const auto doc = json::parse(ir, nullptr, false, true);
        // The envelope deliberately has no root "ir". An older v1 table therefore
        // rejects it before applying anything. Ordinary v1 batches keep their semantics.
        const bool named = doc.contains("libraryEdit") && !doc.contains("ir");
        auto reject = [&](const char* why) {
            rep["error"] = why;
            *report = dump(rep);
            return KILN_ERR_INVALID_ARGUMENT;
        };
        if (named && (doc.size() != 4 || !doc["libraryEdit"].is_number_integer() || doc["libraryEdit"] != 1 ||
                      !doc.contains("batch") || !doc.contains("key") || !doc.contains("requires")))
            return reject("libraryEdit needs a key, a schema requirement and a single IR batch");
        const auto& payload = named ? doc["batch"] : doc;
        if (doc.is_discarded() || !parse_batch(payload, s, &b, &refused, &err)) {
            if (doc.is_discarded()) err = "the IR document is not JSON";
            rep["error"] = err;
            *report = dump(rep);
            return KILN_ERR_INVALID_ARGUMENT;
        }
        if (b.mod != mod) {
            rep["error"] = "the batch names mod \"" + b.mod + "\"; this owner is " + mod + "'s";
            *report = dump(rep);
            return KILN_ERR_INVALID_ARGUMENT;
        }
        // Opt-in exact scalar edits use the same owner, IR permission checks and merge
        // rules. A caller-supplied source label or an ordinary edit cannot certify a key.
        std::string key;
        if (named) {
            const auto& k = doc["key"];
            if (!owner || !k.is_string() || !kiln_name(key = k.get<std::string>()) ||
                b.stage != Stage::Alter || !refused.empty() || b.edits.size() != 1 ||
                !payload.contains("edits") || !payload["edits"].is_array() || payload["edits"].size() != 1 ||
                !payload["edits"][0].contains("op") || !payload["edits"][0]["op"].is_number_integer())
                return reject("libraryEdit requires one named live set by a mod owner");
            const auto& edit = b.edits.front();
            const auto reg = s.registry(edit.registry);
            const auto field = reg ? reg->field(edit.field) : nullptr;
            if (!field || field->type != FieldType::Int || !kiln_name(edit.field) || !edit.op.set ||
                !entry_id_ok(edit.select.id) || !edit.select.where.empty() ||
                !edit.select.has.empty() || !edit.select.has_not.empty() || edit.entry != EntryOp::None ||
                edit.list != ListOp::None || !edit.raw.empty() || edit.map_key || !edit.texts.empty())
                return reject("libraryEdit supports only one whole-number set on an exact entry and field");
            NumberView input;
            input.target_ = {edit.registry, edit.select.id, edit.field};
            const auto state = number_locked(input);
            if (!state || !number_pin(doc["requires"], *state))
                return reject("libraryEdit needs the matching applied registry, entry, field, breaking version and constraints");
            for (const auto& [_, layer] : live_)
                if (layer.mod == mod && layer.key == key)
                    return reject("that libraryEdit key is already active for this mod");
        }
        std::vector<Edit> kept;
        for (Edit& e : b.edits) {
            if (!decls_.count(e.registry))
                refused.push_back(refusal(b, e, e.registry + " is not a declared registry: the game's registries change through kiln.registry.live"));
            else if (e.entry != EntryOp::None)
                refused.push_back(refusal(b, e, e.registry + ": entries are added and removed at the game's start (stage add); a live change edits fields"));
            else kept.push_back(std::move(e));
        }
        b.edits = std::move(kept);
        b.stage = Stage::Alter;
        const uint64_t h = next_handle_++;
        b.source = "live:" + std::to_string(h);
        if (!b.edits.empty()) {
            live_[h] = Live{owner, mod, b, ir.size(), std::move(key)};
            std::vector<Refusal> before = last_refused_;
            if (!recompose_locked(&err, &pushes)) {
                live_.erase(h);
                rep["error"] = err;
                *report = dump(rep);
                return KILN_ERR_INTERNAL;
            }
            // the composition's refusals of this change: taken out of it (they are refused once, not at every recompose)
            std::set<uint32_t> out;
            for (const Refusal& x : last_refused_)
                if (x.source == b.source) refused.push_back(x), out.insert(x.n);
            Batch& keep = live_[h].batch;
            std::erase_if(keep.edits, [&](const Edit& e) { return out.count(e.n) != 0; });
            if (keep.edits.empty()) live_.erase(h);
            rep["accepted"] = b.edits.size() - out.size();
            if (!live_.count(h)) {
                std::string ignore;
                pushes.clear();
                recompose_locked(&ignore, &pushes);
            } else {
                *handle = h;
                rep["handle"] = h;
                if (held + 1 > kMaxLiveChanges && live_warned_.insert(owner).second) {
                    warn_msg = "owner for mod " + mod + " holds " + std::to_string(held + 1) +
                               " live changes of declared registries (known to work up to " + std::to_string(kMaxLiveChanges) +
                               "; continuing as the table grows, bounded by 64 MiB total live IR)";
                    rep["warnings"] = json::array({warn_msg});
                    warn_cb = warn_;
                }
            }
        }
        for (const Refusal& x : refused) rep["refused"].push_back({{"n", x.n}, {"reason", x.reason}});
    }
    if (warn_cb && !warn_msg.empty()) warn_cb(warn_msg);
    push(pushes);
    told();
    *report = dump(rep);
    return KILN_OK;
}

int Host::revert(uint64_t owner, uint64_t handle) {
    std::vector<std::pair<std::string, std::string>> pushes;
    {
        std::lock_guard lk(mu_);
        const auto it = live_.find(handle);
        if (it == live_.end() || it->second.owner != owner) return KILN_ERR_NOT_FOUND;  // another owner's change is not this one's to take back
        live_.erase(it);
        std::string why;
        if (!recompose_locked(&why, &pushes)) return KILN_ERR_INTERNAL;
    }
    push(pushes);
    told();
    return KILN_OK;
}

void Host::owner_gone(uint64_t owner) {
    std::vector<std::pair<std::string, std::string>> pushes;
    {
        std::lock_guard lk(mu_);
        bool any = false;
        for (auto it = live_.begin(); it != live_.end();)
            if (it->second.owner == owner) it = live_.erase(it), any = true;
            else ++it;
        live_warned_.erase(owner);
        for (auto it = subs_.begin(); it != subs_.end();)
            if (it->second.owner == owner) it = subs_.erase(it);
            else ++it;
        for (auto it = decls_.begin(); it != decls_.end();)  // a revoked owner's code declarations, before the stage
            if (!staged_ && it->second.owner == owner && owner) it = decls_.erase(it), any = true, ++generation_;
            else ++it;
        std::string why;
        if (any && staged_) recompose_locked(&why, &pushes);
    }
    push(pushes);
    told();
}

uint64_t Host::revision() const {
    std::lock_guard lk(mu_);
    return generation_;
}

int Host::read(uint32_t view, const std::string& registry, const std::string& id, const std::string& field, std::string* out, size_t limit) const {
    std::lock_guard lk(mu_);
    const Decl* x = decl_locked(registry);
    if (!x || (view != 0 && view != 2)) return KILN_ERR_INVALID_ARGUMENT;
    ElementRef elem;
    bool indexed = false;
    if (field.find('[') != std::string::npos || field.find(']') != std::string::npos) {
        std::string err;
        if (!indexed_read_of(field, &elem, &err)) return KILN_ERR_INVALID_ARGUMENT;
        const FieldSpec* lf = x->d.spec.field(elem.list);
        if (!lf || lf->type != FieldType::List) return KILN_ERR_INVALID_ARGUMENT;
        if (!elem.leaf.empty() && (lf->element != FieldType::Struct || !lf->element_field(elem.leaf))) return KILN_ERR_INVALID_ARGUMENT;
        indexed = true;
    } else if (!x->d.spec.field(field)) {
        return KILN_ERR_INVALID_ARGUMENT;
    }
    std::string lid = id;
    for (char& c : lid) c = static_cast<char>(c >= 'A' && c <= 'Z' ? c - 'A' + 'a' : c);
    const auto res = view == 2 ? resolved_.find(registry) : resolved_.end();
    const Resolved r = res != resolved_.end() ? res->second : base_resolved_locked(*x);
    const auto at = r.index.find(lid);
    if (at == r.index.end()) return KILN_ERR_NOT_FOUND;
    const std::string& lookup_field = indexed ? elem.list : field;
    const auto& fields = r.entries[at->second].second;
    const auto f = fields.find(lookup_field);
    const Value* v = f == fields.end() ? nullptr : &f->second;
    if (!v) {
        const auto d = x->d.defaults.find(lookup_field);
        if (d == x->d.defaults.end()) return KILN_ERR_UNAVAILABLE;
        v = &d->second;
    }
    Value extracted;
    const Value* result = v;
    if (indexed) {
        std::string why;
        if (!extract_element(*v, elem, &extracted, &why)) return *out = why, KILN_ERR_UNAVAILABLE;
        result = &extracted;
    }
    if (limit != SIZE_MAX && text_size(*result, limit) > limit) return KILN_ERR_BUFFER_TOO_SMALL;  // Never written whole first.
    *out = dump(result->to_json());
    return KILN_OK;
}

int Host::select(uint32_t view, const std::string& registry, const std::string& glob, std::string* out) const {
    std::lock_guard lk(mu_);
    const Decl* x = decl_locked(registry);
    if (!x || (view != 0 && view != 2)) return KILN_ERR_INVALID_ARGUMENT;
    const auto res = view == 2 ? resolved_.find(registry) : resolved_.end();
    const Resolved r = res != resolved_.end() ? res->second : base_resolved_locked(*x);
    json ids = json::array();
    for (const auto& [id, f] : r.entries)
        if (glob_ci(glob.empty() ? "*" : glob, id)) ids.push_back(id);
    *out = dump(ids);
    return KILN_OK;
}

std::optional<std::string> Host::resolved_text(const std::string& registry) const {
    std::lock_guard lk(mu_);
    const Decl* x = decl_locked(registry);
    if (!x) return std::nullopt;
    const auto res = resolved_.find(registry);
    json j = resolved_json(registry, res != resolved_.end() ? res->second : base_resolved_locked(*x));
    j["backend"] = backend_name(x->d.backend);
    j["staged"] = staged_;
    return dump(j);
}

json Host::report_json() const {
    std::lock_guard lk(mu_);
    json out = json::array();
    for (const auto& [name, x] : decls_) {
        const auto res = resolved_.find(name);
        out.push_back({{"registry", name}, {"declaredBy", x.d.mod}, {"source", x.d.source}, {"backend", backend_name(x.d.backend)},
                       {"version", x.d.version}, {"fields", x.d.spec.fields.size()},
                       {"entries", res != resolved_.end() ? res->second.entries.size() : entries_locked(x).size()},
                       {"provided", x.has_provided}});
        if (const auto lo = left_out_.find(name); lo != left_out_.end() && lo->second) out.back()["leftOut"] = lo->second;
        if (const auto why = unresolved_locked(x); !why.empty()) out.back()["refused"] = why;  // review-gate-g13 R4: said, never silent
    }
    for (const auto& [who, errs] : refused_)
        out.push_back({{"source", who.second}, {"declaredBy", who.first}, {"refused", errs}});
    return out;
}

std::vector<std::string> Host::summary_lines(const Result& r) const {
    std::lock_guard lk(mu_);
    std::vector<std::string> out;
    for (const auto& [name, x] : decls_) {
        const auto res = resolved_.find(name);
        const size_t n = res != resolved_.end() ? res->second.entries.size() : entries_locked(x).size();
        std::string edited;
        size_t k = 0;
        for (auto it = r.fields.lower_bound({name, "", ""}); it != r.fields.end() && it->first.registry == name; ++it, ++k)
            if (k < 4) edited += (edited.empty() ? "" : ", ") + it->first.id + "." + it->first.field + " = " + it->second.result.text_of();
        out.push_back("registry: declared registry " + name + " (" + backend_name(x.d.backend) + ", declared by " + x.d.mod + " in " + x.d.source + "): " +
                      std::to_string(n) + " entr" + (n == 1 ? "y" : "ies") + ", " + std::to_string(k) + " field(s) edited" + (edited.empty() ? "" : ": " + edited) +
                      (k > 4 ? ", ..." : ""));
        if (const auto lo = left_out_.find(name); lo != left_out_.end() && lo->second)
            out.push_back("registry: refused: declared registry " + name + ": " + std::to_string(lo->second) + " added entr" + (lo->second == 1 ? "y" : "ies") +
                          " left out of its values: Kiln holds at most " + std::to_string(kMaxValues) + " values of one declared registry");
        for (const std::string& why : unresolved_locked(x)) out.push_back("registry: refused: declared registry " + name + ": " + why);
        for (const std::string& w : x.d.warnings) out.push_back("registry: warning: " + w);
    }
    for (const auto& [who, errs] : refused_)
        out.push_back("registry: a declaration was refused (" + who.first + ", " + who.second + "): " + (errs.empty() ? std::string("?") : errs.front()) +
                      (errs.size() > 1 ? " (and " + std::to_string(errs.size() - 1) + " more)" : ""));
    return out;
}

json Host::list_json() const {
    std::lock_guard lk(mu_);
    json out = json::array();
    for (const auto& [name, x] : decls_)
        out.push_back({{"registry", name}, {"declaredBy", x.d.mod}, {"source", x.d.source}, {"backend", backend_name(x.d.backend)},
                       {"schema", x.d.schema}});
    return out;
}

uint64_t Host::subscribe(uint64_t owner, const std::string& registry, Fn fn) {
    std::vector<std::pair<std::string, std::string>> now;
    uint64_t h = 0;
    std::shared_ptr<Fn> f = std::make_shared<Fn>(std::move(fn));
    {
        std::lock_guard lk(mu_);
        h = next_handle_++;
        subs_[h] = Sub{owner, registry, f};
        if (staged_)
            for (const auto& [name, r] : resolved_)
                if (registry == "*" || registry == name) now.emplace_back(name, dump(resolved_json(name, r)));
    }
    for (const auto& [name, text] : now) {
        const json j = json::parse(text, nullptr, false);
        (*f)(name, text, j.is_object() ? j.value("generation", uint64_t{0}) : 0);
    }
    return h;
}

bool Host::unsubscribe(uint64_t handle) {
    std::lock_guard lk(mu_);
    return subs_.erase(handle) != 0;
}

void Host::push(const std::vector<std::pair<std::string, std::string>>& pushes) {
    if (pushes.empty()) return;
    std::vector<std::pair<std::string, std::shared_ptr<Fn>>> fns;
    {
        std::lock_guard lk(mu_);
        for (const auto& [h, s] : subs_) fns.emplace_back(s.registry, s.fn);
    }
    for (const auto& [name, text] : pushes) {
        const json j = json::parse(text, nullptr, false);
        const uint64_t g = j.is_object() ? j.value("generation", uint64_t{0}) : 0;
        for (const auto& [reg, fn] : fns)
            if (reg == "*" || reg == name) (*fn)(name, text, g);
    }
}

void Host::reset() {
    std::lock_guard lk(mu_);
    close_numbers_locked();
    staged_names_.clear();
    decls_.clear(), refused_.clear(), resolved_.clear(), kept_.clear(), stub_ids_.clear(), live_.clear(), subs_.clear(), left_out_.clear();
    declared_warned_.clear(), live_warned_.clear();
    last_refused_.clear();
    staged_ = false;
    known_ = Schema{};
}

Host& host() {
    static Host h;
    return h;
}

}  // namespace kc::registry::declared
