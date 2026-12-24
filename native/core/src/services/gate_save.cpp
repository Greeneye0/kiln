// SPDX-License-Identifier: MIT
// The Gate's instance records saved with the world (gate_save.h; DESIGN 2.5): the format 1 codec, migration by ids.lock
// id, and the engine that stages the core's records and decides, per saved record, at a world's load.
// gate: exempt kiln record (Kiln's own save records; no game memory)
#include "gate_save.h"

#include <algorithm>
#include <charconv>
#include <cmath>
#include <cstring>

#include "nlohmann/json.hpp"

namespace kiln::gate_save {
namespace {
using json = nlohmann::json;
using ojson = nlohmann::ordered_json;  // the bundle keeps the design's member order: diffs of two saves stay readable

const char* hold_name(uint32_t h) {
    switch (h) {
        case kHoldPin: return "pin";
        case kHoldMin: return "min";
        case kHoldMax: return "max";
        case kHoldRange: return "range";
        default: return nullptr;
    }
}
uint32_t hold_of(const std::string& s) {
    if (s == "pin") return kHoldPin;
    if (s == "min") return kHoldMin;
    if (s == "max") return kHoldMax;
    if (s == "range") return kHoldRange;
    return kHoldNone;
}
const char* cadence_name(uint32_t c) {
    switch (c) {
        case kCadenceStep: return "step";
        case kCadenceChange: return "change";
        case kCadenceInline: return "inline";
        default: return nullptr;
    }
}
uint32_t cadence_of(const std::string& s) {
    if (s == "step") return kCadenceStep;
    if (s == "change") return kCadenceChange;
    if (s == "inline") return kCadenceInline;
    return kCadenceDefault;
}

std::string hex(const uint8_t* p, size_t n) {
    static const char* d = "0123456789abcdef";
    std::string s;
    for (size_t i = 0; i < n; ++i) {
        s += d[p[i] >> 4];
        s += d[p[i] & 15];
    }
    return s;
}
bool unhex(const std::string& s, uint8_t* out, size_t n) {
    if (s.size() != n * 2) return false;
    auto v = [](char c) -> int {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'a' && c <= 'f') return c - 'a' + 10;
        if (c >= 'A' && c <= 'F') return c - 'A' + 10;
        return -1;
    };
    for (size_t i = 0; i < n; ++i) {
        const int hi = v(s[2 * i]), lo = v(s[2 * i + 1]);
        if (hi < 0 || lo < 0) return false;
        out[i] = static_cast<uint8_t>(hi << 4 | lo);
    }
    return true;
}

// A value in JSON: null (none), a bool, an integer (INT), a number with a fraction or exponent (FLOAT), {"time": s},
// {"guid": hex}, or an array (a list field). The JSON number form keeps int and float apart (50 vs 50.0).
bool value_of(const ojson& j, Value& v) {
    v = Value{};
    if (j.is_null()) return true;
    if (j.is_boolean()) {
        v.type = kCvBool;
        v.i = j.get<bool>() ? 1 : 0;
        v.f = static_cast<double>(v.i);
        return true;
    }
    if (j.is_number_integer()) {
        v.type = kCvInt;
        v.i = j.is_number_unsigned() ? static_cast<int64_t>(j.get<uint64_t>()) : j.get<int64_t>();
        v.f = static_cast<double>(v.i);
        return true;
    }
    if (j.is_number_float()) {
        v.type = kCvFloat;
        v.f = j.get<double>();
        return true;
    }
    if (j.is_array()) {
        v.list = j.dump();
        return true;
    }
    if (j.is_object() && j.size() == 1 && j.contains("time") && j["time"].is_number()) {
        v.type = kCvTime;
        v.f = j["time"].get<double>();
        v.i = static_cast<int64_t>(std::llround(v.f * 1e9));
        return true;
    }
    if (j.is_object() && j.size() == 1 && j.contains("guid") && j["guid"].is_string()) {
        v.type = kCvGuid;
        return unhex(j["guid"].get<std::string>(), v.guid, 16);
    }
    return false;
}

// the members encode() writes itself; anything else in a record read is kept in Record::extra
constexpr const char* kKnown[] = {"key",     "field", "name",    "owner",  "generation", "kind", "hold",  "lo",
                                  "hi",      "cadence", "removal", "base", "last",       "since", "game", "missed",
                                  "parked",  "released"};
bool known_member(const std::string& k) {
    for (const char* m : kKnown)
        if (k == m) return true;
    return false;
}

// ---- the writer: JSON text written directly (a staging of 16,000 records runs on the tick thread, twice per autosave;
// a DOM per record cost 20x as much). The same form a DOM would write: members in the design's order, integers as
// integers, a float always with a fraction or an exponent (50.0), strings escaped as JSON.
void put_str(std::string& o, std::string_view v) {
    o += '"';
    for (const char ch : v) {
        const unsigned char c = static_cast<unsigned char>(ch);
        switch (c) {
            case '"': o += "\\\""; break;
            case '\\': o += "\\\\"; break;
            case '\b': o += "\\b"; break;
            case '\f': o += "\\f"; break;
            case '\n': o += "\\n"; break;
            case '\r': o += "\\r"; break;
            case '\t': o += "\\t"; break;
            default:
                if (c < 0x20) {
                    static const char* d = "0123456789abcdef";
                    o += "\\u00";
                    o += d[c >> 4];
                    o += d[c & 15];
                } else {
                    o += ch;
                }
        }
    }
    o += '"';
}
void put_int(std::string& o, int64_t v) {
    char b[24];
    const auto r = std::to_chars(b, b + sizeof b, v);
    o.append(b, r.ptr);
}
void put_uint(std::string& o, uint64_t v) {
    char b[24];
    const auto r = std::to_chars(b, b + sizeof b, v);
    o.append(b, r.ptr);
}
void put_float(std::string& o, double v) {
    if (!std::isfinite(v)) {
        o += "null";
        return;
    }
    char b[40];
    const auto r = std::to_chars(b, b + sizeof b, v);  // shortest text that reads back as the same double
    const std::string_view t(b, static_cast<size_t>(r.ptr - b));
    o += t;
    if (t.find_first_of(".eE") == std::string_view::npos) o += ".0";  // 50.0 stays a float when read back
}
void put_value(std::string& o, const Value& v) {
    if (!v.list.empty()) {
        const ojson j = ojson::parse(v.list, nullptr, false);
        o += j.is_discarded() ? std::string("null") : j.dump();
        return;
    }
    switch (v.type) {
        case kCvBool: o += v.i != 0 ? "true" : "false"; break;
        case kCvInt: put_int(o, v.i); break;
        case kCvFloat: put_float(o, v.f); break;
        case kCvTime: o += "{\"time\":"; put_float(o, v.f); o += '}'; break;
        case kCvGuid: o += "{\"guid\":"; put_str(o, hex(v.guid, 16)); o += '}'; break;
        default: o += "null";
    }
}
void put_record(std::string& o, const Record& r) {
    o += "{\"key\":";
    put_str(o, r.key);
    o += ",\"field\":";
    put_uint(o, r.field);
    o += ",\"name\":";
    put_str(o, r.name);
    o += ",\"owner\":";
    put_str(o, r.owner);
    o += ",\"generation\":";
    put_uint(o, r.generation);
    o += r.kind == Kind::Hold ? ",\"kind\":\"hold\"" : ",\"kind\":\"once\"";
    if (r.kind == Kind::Hold) {
        if (const char* h = hold_name(r.hold)) {
            o += ",\"hold\":\"";
            o += h;
            o += '"';
        }
        if (r.hold == kHoldPin || r.hold == kHoldMin || r.hold == kHoldRange) {
            o += ",\"lo\":";
            put_value(o, r.lo);
        }
        if (r.hold == kHoldMax || r.hold == kHoldRange) {
            o += ",\"hi\":";
            put_value(o, r.hi);
        }
        if (const char* c = cadence_name(r.cadence)) {
            o += ",\"cadence\":\"";
            o += c;
            o += '"';
        }
    }
    o += r.removal == kRemovalKeep ? ",\"removal\":\"keep\"" : ",\"removal\":\"revert\"";
    o += ",\"base\":";
    put_value(o, r.base);
    o += ",\"last\":";
    put_value(o, r.last);
    o += ",\"since\":";
    put_uint(o, r.since);
    if (r.game.count != 0) {
        o += ",\"game\":{\"count\":";
        put_uint(o, r.game.count);
        o += ",\"last\":";
        put_value(o, r.game.last);
        o += ",\"step\":";
        put_uint(o, r.game.step);
        o += '}';
    }
    if (r.missed != 0) {
        o += ",\"missed\":";
        put_uint(o, r.missed);
    }
    if (!r.parked.empty()) {
        o += ",\"parked\":";
        put_str(o, r.parked);
    }
    if (r.released) o += ",\"released\":true";
    if (!r.extra.empty()) {
        const ojson x = ojson::parse(r.extra, nullptr, false);
        if (x.is_object())
            for (const auto& [k, v] : x.items())
                if (!known_member(k)) {
                    o += ',';
                    put_str(o, k);
                    o += ':';
                    o += v.dump();
                }
    }
    o += '}';
}

template <class T>
bool get_uint(const ojson& o, const char* k, T& out) {
    if (!o.contains(k)) return true;
    if (!o[k].is_number_unsigned()) return false;
    out = static_cast<T>(o[k].get<uint64_t>());
    return true;
}

bool record_of(const ojson& o, Record& r, std::string& why) {
    if (!o.is_object()) return why = "not an object", false;
    if (!o.contains("key") || !o["key"].is_string() || o["key"].get<std::string>().empty()) return why = "no key", false;
    if (!o.contains("owner") || !o["owner"].is_string() || o["owner"].get<std::string>().empty()) return why = "no owner", false;
    if (!o.contains("field") || !o["field"].is_number_unsigned()) return why = "no field id", false;
    if (!o.contains("kind") || !o["kind"].is_string()) return why = "no kind", false;
    r = Record{};
    r.key = o["key"].get<std::string>();
    r.owner = o["owner"].get<std::string>();
    r.field = static_cast<uint32_t>(o["field"].get<uint64_t>());
    if (o.contains("name") && o["name"].is_string()) r.name = o["name"].get<std::string>();
    const std::string kind = o["kind"].get<std::string>();
    if (kind == "hold") r.kind = Kind::Hold;
    else if (kind == "once") r.kind = Kind::Once;
    else return why = "unknown kind '" + kind + "'", false;
    if (!get_uint(o, "generation", r.generation) || r.generation > 1) return why = "bad generation", false;
    if (r.kind == Kind::Hold) {
        if (!o.contains("hold") || !o["hold"].is_string() || (r.hold = hold_of(o["hold"].get<std::string>())) == kHoldNone)
            return why = "a hold without a hold kind", false;
        if (o.contains("lo") && !value_of(o["lo"], r.lo)) return why = "bad lo", false;
        if (o.contains("hi") && !value_of(o["hi"], r.hi)) return why = "bad hi", false;
        if ((r.hold == kHoldPin || r.hold == kHoldMin || r.hold == kHoldRange) && r.lo.empty()) return why = "a hold without lo", false;
        if ((r.hold == kHoldMax || r.hold == kHoldRange) && r.hi.empty()) return why = "a hold without hi", false;
        if (o.contains("cadence") && o["cadence"].is_string()) r.cadence = cadence_of(o["cadence"].get<std::string>());
    }
    if (o.contains("removal")) {
        if (!o["removal"].is_string()) return why = "bad removal", false;
        const std::string rm = o["removal"].get<std::string>();
        if (rm == "keep") r.removal = kRemovalKeep;
        else if (rm == "revert") r.removal = kRemovalRevert;
        else return why = "unknown removal '" + rm + "'", false;
    }
    if (o.contains("base") && !value_of(o["base"], r.base)) return why = "bad base", false;
    if (o.contains("last") && !value_of(o["last"], r.last)) return why = "bad last", false;
    if (!get_uint(o, "since", r.since)) return why = "bad since", false;
    if (o.contains("game")) {
        const ojson& g = o["game"];
        if (!g.is_object() || !get_uint(g, "count", r.game.count) || !get_uint(g, "step", r.game.step) ||
            (g.contains("last") && !value_of(g["last"], r.game.last)))
            return why = "bad game", false;
    }
    if (!get_uint(o, "missed", r.missed)) return why = "bad missed", false;
    if (o.contains("parked") && o["parked"].is_string()) r.parked = o["parked"].get<std::string>();
    if (o.contains("released")) {
        if (!o["released"].is_boolean()) return why = "bad released", false;
        r.released = o["released"].get<bool>();
    }
    ojson extra = ojson::object();
    for (const auto& [k, v] : o.items())
        if (!known_member(k)) extra[k] = v;
    if (!extra.empty()) r.extra = extra.dump();
    return true;
}

// Whether a saved value fits a field of KILN_REGISTRY_TYPE_* `type` (0: any). An integer fits a float field (the JSON
// form of 120.0 written by another tool); a fraction never fits an int field.
bool fits(uint32_t type, const Value& v) {
    if (v.empty() || type == 0) return true;
    switch (type) {
        case 1: case 4: case 5: return v.list.empty() && (v.type == kCvInt);           // INT, ENUM, ID
        case 2: return v.list.empty() && (v.type == kCvFloat || v.type == kCvInt || v.type == kCvTime);  // FLOAT
        case 3: return v.list.empty() && (v.type == kCvBool || (v.type == kCvInt && (v.i == 0 || v.i == 1)));  // BOOL
        case 6: return !v.list.empty();                                                 // LIST
        default: return true;
    }
}
}  // namespace

bool operator==(const Value& a, const Value& b) {
    if (a.list != b.list || a.type != b.type) return false;
    switch (a.type) {
        case kCvBool: case kCvInt: return a.i == b.i;
        case kCvFloat: case kCvTime: return a.f == b.f || (std::isnan(a.f) && std::isnan(b.f));
        case kCvGuid: return std::memcmp(a.guid, b.guid, 16) == 0;
        default: return true;
    }
}

std::string encode(const Bundle& b) {
    std::string o;
    o.reserve(128 + b.records.size() * 240);
    o += "{\"format\":";
    put_int(o, kFormat);
    o += ",\"registry\":";
    put_str(o, b.registry);
    o += ",\"schema\":";
    put_str(o, b.schema);
    o += ",\"kiln\":";
    put_str(o, b.kiln);
    o += ",\"records\":[";
    for (size_t i = 0; i < b.records.size(); ++i) {
        if (i) o += ',';
        put_record(o, b.records[i]);
    }
    o += "]}";
    return o;
}

DecodeResult decode(std::string_view text) {
    DecodeResult d;
    if (text.size() > kMaxBundleBytes) {
        d.status = DecodeResult::Status::Malformed;
        d.error = "larger than " + std::to_string(kMaxBundleBytes >> 20) + " MiB";
        return d;
    }
    const ojson o = ojson::parse(text, nullptr, false);
    if (o.is_discarded() || !o.is_object()) {
        d.status = DecodeResult::Status::Malformed;
        d.error = o.is_discarded() ? "not JSON" : "not a JSON object";
        return d;
    }
    if (!o.contains("format") || !o["format"].is_number_integer()) {
        d.status = DecodeResult::Status::Malformed;
        d.error = "no format";
        return d;
    }
    const int64_t format = o["format"].get<int64_t>();
    if (format > kFormat) {
        d.status = DecodeResult::Status::Newer;
        d.error = "format " + std::to_string(format) + " is newer than this Kiln's " + std::to_string(kFormat);
        return d;
    }
    if (format < 1) {
        d.status = DecodeResult::Status::Malformed;
        d.error = "format " + std::to_string(format);
        return d;
    }
    d.bundle.format = static_cast<int>(format);
    if (o.contains("registry") && o["registry"].is_string()) d.bundle.registry = o["registry"].get<std::string>();
    if (o.contains("schema") && o["schema"].is_string()) d.bundle.schema = o["schema"].get<std::string>();
    if (o.contains("kiln") && o["kiln"].is_string()) d.bundle.kiln = o["kiln"].get<std::string>();
    if (o.contains("records")) {
        if (!o["records"].is_array()) {
            d.status = DecodeResult::Status::Malformed;
            d.error = "records is not a list";
            return d;
        }
        for (const ojson& r : o["records"]) {
            Record rec;
            std::string why;
            if (record_of(r, rec, why)) d.bundle.records.push_back(std::move(rec));
            else {
                ++d.skipped;
                if (d.error.empty()) d.error = why;
            }
        }
    }
    return d;
}

Migration migrate(const FieldTable& t, Record& r) {
    for (const FieldInfo& f : t.fields) {
        if (f.id != r.field) continue;
        if (!fits(f.type, r.base) || !fits(f.type, r.last) || !fits(f.type, r.lo) || !fits(f.type, r.hi))
            return Migration::TypeChanged;
        if (r.name == f.name) return Migration::Same;
        r.name = f.name;
        return Migration::Renamed;
    }
    for (const FieldInfo& f : t.retired)
        if (f.id == r.field) return Migration::Retired;
    return Migration::Unknown;
}

const char* migration_token(Migration m) {
    switch (m) {
        case Migration::Retired: return "retired_field";
        case Migration::Unknown: return "unknown_field";
        case Migration::TypeChanged: return "type_changed";
        default: return "";
    }
}

// ---- the engine ----
namespace {
std::string live_text(const Key& k) {
    char b[64];
    char* p = std::to_chars(b, b + 20, k.kind).ptr;
    *p++ = ':';
    p = std::to_chars(p, p + 20, k.a).ptr;
    *p++ = '.';
    p = std::to_chars(p, b + sizeof b, k.b).ptr;
    return std::string(b, p);
}
const char* kind_text(Kind k) { return k == Kind::Hold ? "hold" : "once"; }
// the stable token a refusal starts with ("gate:unmapped: not mapped on this build" -> "gate:unmapped")
std::string token_of(const std::string& reason) {
    if (reason.empty()) return "gate:refused";
    return reason.substr(0, reason.find_first_of(" :", reason.rfind("gate:", 0) == 0 ? 5 : 0));
}
bool key_refusal(const std::string& reason) {   // the core says the matched key names nothing (or another thing) now
    return reason.rfind("gate:stale_key", 0) == 0 || reason.rfind("gate:no_key", 0) == 0;
}
}  // namespace

std::string Engine::since_key(const std::string& registry, uint32_t field, const std::string& key, const std::string& owner,
                              Kind kind) const {
    std::string s;
    s.reserve(registry.size() + key.size() + owner.size() + 24);
    s += registry;
    s += '\n';
    char b[12];
    s.append(b, std::to_chars(b, b + sizeof b, field).ptr);
    s += '\n';
    s += key;
    s += '\n';
    s += owner;
    s += '\n';
    s += kind_text(kind);
    return s;
}

OwnerState Engine::owner_state(const std::string& mod) {
    // Kiln.Saves' answer first: it knows each managed mod's state now (and kiln-core's native mods'), where the core's
    // order rows say what Kiln.Host ordered before any mod loaded (every row "loaded": a mod that then failed to load is
    // still "loaded" there). The rows count for the mods Kiln.Saves cannot tell about (review of G1b; G2's open point 1)
    const OwnerState h = host_.owner_state(mod);
    if (h != OwnerState::Unknown) return h;
    const OwnerState c = core_.owner_state(mod);
    if (c != OwnerState::Unknown) return c;
    // Neither list has it. A hosted loader's package ("emf:<mod>") or a Kiln service ("kiln.<service>") is gone only when
    // its host says so: never revert what nobody can account for. Any other id is in no list: it was uninstalled.
    if (mod.find(':') != std::string::npos || mod.rfind("kiln.", 0) == 0) return OwnerState::Installed;
    return OwnerState::Absent;
}

void Engine::row(const Pending& p, const char* what, std::string detail) {
    if (std::strcmp(what, "parked") == 0) core_.note_parked(p.registry, p.rec.key, p.rec.owner, p.rec.parked + ": " + detail);
    ReportRow r;
    r.registry = p.registry;
    r.key = p.rec.key;
    r.name = p.rec.name;
    r.owner = p.rec.owner;
    r.what = what;
    r.detail = std::move(detail);
    r.field = p.rec.field;
    r.missed = p.rec.missed;
    rows_.push_back(std::move(r));
}

size_t Engine::waiting() const {
    return static_cast<size_t>(std::count_if(pending_.begin(), pending_.end(), [](const Pending& p) { return p.state == State::Waiting; }));
}

std::vector<std::string> Engine::missing_owners() const {
    std::vector<std::string> out;
    for (const Pending& p : pending_)
        if (p.state == State::ParkedOwner && p.rec.parked == "owner_missing") out.push_back(p.rec.owner);
    std::sort(out.begin(), out.end());
    out.erase(std::unique(out.begin(), out.end()), out.end());
    return out;
}

void Engine::close() {
    pending_.clear();
    opaque_.clear();
    schemas_.clear();
    since_live_.clear();
    rows_.clear();
    loaded_ = window_over_ = false;
    loaded_at_ = 0;
    session_only_ = malformed_ = 0;
    revision_ = 0;
}

// The key matched: what the owner's state says happens to the record. False: the record left the engine (adopted by
// the core, or removed); true: it stays carried (parked).
bool Engine::after_match(Pending& p) {
    std::string reason, who;
    // what a hold left when it ended while its key was away (released) is that hold's removal waiting for the key, no longer
    // the mod's: removed whatever the mod's state, never adopted
    const OwnerState o = p.rec.released ? OwnerState::Absent : owner_state(p.rec.owner);
    const std::string gone = p.rec.released ? "its hold ended while its key was away" : "its mod is not installed";
    if (o == OwnerState::Loaded) {
        if (core_.adopt(p.registry, p.rec, p.live, reason) == Applied::Adopted) {
            since_live_[since_key(p.registry, p.rec.field, live_text(p.live), p.rec.owner, p.rec.kind)] = p.rec.since;
            p.rec.missed = 0;
            p.rec.parked.clear();
            row(p, "adopted", p.rec.kind == Kind::Hold ? "hold re-armed" : "journal record restored");
            return false;
        }
        p.state = key_refusal(reason) ? State::ParkedKey : State::ParkedApply;
        p.rec.parked = token_of(reason);
        row(p, "parked", reason);
        return true;
    }
    if (o == OwnerState::Installed && kParkFailedOwners) {
        p.state = State::ParkedOwner;
        p.rec.parked = "owner_failed";
        row(p, "parked", "its mod is installed but not loaded: set aside for the session, never reverted (Q2)");
        return true;
    }
    // A field whose value lives only in Kiln (KILN_GATE_F_RESTORE: no game save behind it): removal=keep cannot leave it
    // as plain game data, so keep the record set aside until its mod returns. Released holds are still removed.
    if (!p.rec.released && p.rec.removal == kRemovalKeep && core_.restore_field(p.registry, p.rec.field)) {
        p.state = State::ParkedOwner;
        p.rec.parked = "owner_missing";
        p.rec.missed = 0;
        row(p, "parked", "its mod is not installed; saved value waits for it");
        return true;
    }
    // not in the order: removal per record (D11), compare-before-write against `last`. Only on a key that names its thing
    // now: a character not in game waits (never a miss) for its join, since the core drops a removal on a dead key and the
    // mod's value would stay for good
    if (!core_.alive(p.registry, p.rec.field, p.live)) {
        p.state = State::Waiting;
        p.away = true;
        p.rec.parked = "away";
        return true;
    }
    switch (core_.remove(p.registry, p.rec, p.live, who, reason)) {
        case Applied::Reverted: row(p, "reverted", gone + ": the value before it came back"); return false;
        case Applied::Kept: row(p, "kept", gone + " and asked to keep the value: plain game data now"); return false;
        case Applied::Queued:
            row(p, "queued", gone + ": reverted (if the field still holds its value) or kept at the next turn");
            return false;
        case Applied::Drifted:
            row(p, "drifted", gone + "; the field no longer held its value" + (who.empty() ? std::string() : " (" + who + ")") +
                                  ": left as it is");
            return false;
        default:
            p.state = State::ParkedApply;
            p.rec.parked = token_of(reason);
            row(p, "parked", "removal refused: " + reason);
            return true;
    }
}

// Asks the host for the record's key. False: the record left the engine.
bool Engine::decide(Pending& p) {
    Key live;
    std::string reason;
    Match m = host_.match(p.registry, p.rec.key, live, reason);
    if (m == Match::NoMatcher) m = core_.match_key(p.registry, p.rec.field, p.rec.key, live);  // the binder's own identity
    p.away = false;
    switch (m) {
        case Match::Matched:
            if (p.counted) {  // found after the window: that load's miss is undone (EntityData's rule)
                p.counted = false;
                if (p.rec.missed > 0) --p.rec.missed;
            }
            p.live = live;
            return after_match(p);
        case Match::Away:
            p.state = State::Waiting;
            p.away = true;
            p.rec.parked = "away";
            return true;
        case Match::NoMatcher:
            p.state = State::NoMatcher;
            p.rec.parked = "no_matcher";
            return true;
        case Match::Ambiguous:
            p.state = State::Waiting;
            p.rec.parked = "ambiguous";
            return true;
        case Match::Unmatched:
            p.state = State::Waiting;
            p.rec.parked = "unmatched";
            return true;
        case Match::Waiting:
        default:
            p.state = State::Waiting;
            if (p.rec.parked.empty()) p.rec.parked = "waiting";
            return true;
    }
}

void Engine::load(const std::vector<std::pair<std::string, std::string>>& bundles, uint32_t revision, uint64_t now_ms) {
    close();
    loaded_ = true;
    loaded_at_ = now_ms;
    revision_ = revision;
    for (const auto& [scope, text] : bundles) {
        const std::string registry = scope.substr(0, scope.find('~'));
        const DecodeResult d = decode(text);
        if (d.status != DecodeResult::Status::Ok) {
            opaque_.push_back({scope, text, d.error});
            ReportRow r;
            r.registry = registry;
            r.what = "kept";
            r.detail = std::string(d.status == DecodeResult::Status::Newer ? "newer bundle" : "unreadable bundle") + " (" + d.error +
                       "): kept as it is and written back unchanged";
            rows_.push_back(std::move(r));
            continue;
        }
        malformed_ += d.skipped;
        if (!d.bundle.schema.empty()) schemas_.emplace(registry, d.bundle.schema);
        for (const Record& rec : d.bundle.records) {
            Pending p;
            p.registry = registry;
            p.rec = rec;
            bool known = false;
            const Migration m = core_.migrate_record(registry, p.rec, known);
            if (!known) {
                p.state = State::ParkedField;
                p.rec.parked = "unknown_registry";
                row(p, "parked", "this build has no instance registry " + registry);
                pending_.push_back(std::move(p));
                continue;
            }
            if (m == Migration::Retired || m == Migration::Unknown || m == Migration::TypeChanged) {
                p.state = State::ParkedField;
                p.rec.parked = migration_token(m);
                row(p, "parked", std::string(migration_token(m)) + ": never applied");
                pending_.push_back(std::move(p));
                continue;
            }
            p.rec.parked.clear();
            if (decide(p)) pending_.push_back(std::move(p));
        }
    }
}

void Engine::pump(uint64_t now_ms) {
    if (!loaded_) return;
    for (size_t i = 0; i < pending_.size();) {
        Pending& p = pending_[i];
        bool carried = true;
        if (p.state == State::Waiting) carried = decide(p);
        // the mod loaded (or went) later in the session: its key is matched again first, since the thing it named at the
        // load may be gone and its id reused since (R4)
        else if (p.state == State::ParkedOwner) {
            const OwnerState waiting_for = p.rec.parked == "owner_missing" ? OwnerState::Absent : OwnerState::Installed;
            if (owner_state(p.rec.owner) != waiting_for) carried = decide(p);
        }
        else if (p.state == State::ParkedField && p.rec.parked == "retired_field" && owner_state(p.rec.owner) == OwnerState::Absent) {
            row(p, "dropped", "a retired field of a mod that is not installed");
            carried = false;
        }
        if (carried) ++i;
        else pending_.erase(pending_.begin() + static_cast<std::ptrdiff_t>(i));
    }
    if (window_over_ || now_ms - loaded_at_ < kMatchWindowMs) return;
    window_over_ = true;
    for (size_t i = 0; i < pending_.size();) {
        Pending& p = pending_[i];
        if ((p.state == State::Waiting && !p.away) || p.state == State::ParkedKey) {
            p.counted = true;
            ++p.rec.missed;
            if (p.rec.missed >= kDropAfterLoads) {
                row(p, "dropped", "its key matched nothing in " + std::to_string(p.rec.missed) + " loads");
                pending_.erase(pending_.begin() + static_cast<std::ptrdiff_t>(i));
                continue;
            }
            row(p, "parked", "its key matched nothing in this load (" + std::to_string(p.rec.missed) + " of " +
                                 std::to_string(kDropAfterLoads) + ")");
        }
        ++i;
    }
}

std::vector<std::pair<std::string, std::string>> Engine::stage(uint32_t revision, uint64_t now_ms) {
    pump(now_ms);
    std::map<std::string, Bundle> out;
    std::unordered_map<std::string, bool> live_ids;  // since_key of every live record, when records are carried: a carried
                                                     // record of the same identity is superseded
    for (const std::string& registry : core_.registries()) {
        const std::string schema = core_.schema(registry);
        std::vector<LiveRecord> live;
        core_.records(registry, live);
        out[registry].records.reserve(live.size() + pending_.size());
        since_live_.reserve(since_live_.size() + live.size());
        for (const LiveRecord& lr : live) {
            if (lr.saved_input) {
                // A newly matched key can disappear again before the turn. Keep its original identity,
                // revision and unknown format-1 members until the core has taken the operation.
                Record r = *lr.saved_input;
                r.missed = 0;
                r.parked.clear();
                if (!pending_.empty()) live_ids.emplace(since_key(registry, r.field, r.key, r.owner, r.kind), true);
                Bundle& b = out[registry];
                b.registry = registry;
                b.schema = schema;
                b.records.push_back(std::move(r));
                continue;
            }
            std::string text;
            if (!host_.persist(registry, lr.key, text) && !core_.persist_key(registry, lr.field, lr.key, text)) {
                ++session_only_;  // no saved identity (a creature the game does not save): this session only
                continue;
            }
            Record r;
            r.key = text;
            r.field = lr.field;
            r.name = lr.name;
            r.owner = lr.owner;
            r.generation = lr.generation;
            r.kind = lr.kind;
            r.hold = lr.kind == Kind::Hold ? lr.hold : kHoldNone;
            r.lo = lr.lo;
            r.hi = lr.hi;
            r.cadence = lr.cadence;
            r.removal = lr.removal;
            r.base = lr.base;
            r.last = lr.last;
            r.game = lr.game;
            r.released = lr.released;
            const std::string lk = since_key(registry, r.field, live_text(lr.key), r.owner, r.kind);
            auto [it, fresh] = since_live_.try_emplace(lk, revision);
            r.since = it->second;
            if (!pending_.empty()) live_ids.emplace(since_key(registry, r.field, text, r.owner, r.kind), true);
            Bundle& b = out[registry];
            b.registry = registry;
            b.schema = schema;
            b.records.push_back(std::move(r));
        }
    }
    for (size_t i = 0; i < pending_.size();) {
        Pending& p = pending_[i];
        if (live_ids.count(since_key(p.registry, p.rec.field, p.rec.key, p.rec.owner, p.rec.kind))) {
            row(p, "dropped", "superseded: its mod wrote this field of this key again in this session");
            pending_.erase(pending_.begin() + static_cast<std::ptrdiff_t>(i));
            continue;
        }
        Bundle& b = out[p.registry];
        b.registry = p.registry;
        if (b.schema.empty()) {
            if (auto t = schemas_.find(p.registry); t != schemas_.end()) b.schema = t->second;
        }
        b.records.push_back(p.rec);
        ++i;
    }
    std::vector<std::pair<std::string, std::string>> bundles;
    std::map<std::string, bool> taken;
    for (const Opaque& o : opaque_) {
        bundles.emplace_back(o.scope, o.text);
        taken[o.scope] = true;
    }
    for (auto& [registry, b] : out) {
        if (b.records.empty()) continue;
        b.kiln = kiln_;
        // a bundle this build could not read keeps its scope; this build's records of that registry go beside it
        std::string scope = registry;
        for (int n = 1; taken.count(scope); ++n) scope = registry + "~" + std::to_string(n);
        taken[scope] = true;
        bundles.emplace_back(scope, encode(b));
    }
    (void)revision_;
    return bundles;
}

std::string Engine::report_json() const {
    json o;
    o["format"] = kFormat;
    o["loaded"] = loaded_;
    o["revision"] = revision_;
    o["carried"] = pending_.size();
    o["waiting"] = waiting();
    o["sessionOnly"] = session_only_;
    o["malformed"] = malformed_;
    o["windowOver"] = window_over_;
    json removed = json::array(), parked = json::array(), adopted = json::array(), kept = json::array();
    for (const ReportRow& r : rows_) {
        json j{{"registry", r.registry}, {"key", r.key}, {"field", r.field}, {"name", r.name}, {"owner", r.owner},
               {"what", r.what}, {"detail", r.detail}};
        if (r.missed) j["missed"] = r.missed;
        if (r.what == "adopted") adopted.push_back(std::move(j));
        else if (r.what == "parked") parked.push_back(std::move(j));
        else if (r.what == "kept" && r.key.empty()) kept.push_back(std::move(j));  // a whole bundle kept as it is
        else removed.push_back(std::move(j));  // reverted, kept, drifted, dropped
    }
    o["adopted"] = std::move(adopted);
    o["parked"] = std::move(parked);
    o["removed"] = std::move(removed);
    o["bundlesKept"] = std::move(kept);
    return o.dump();
}

}  // namespace kiln::gate_save
