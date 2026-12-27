// SPDX-License-Identifier: MIT
// kiln.creature_control: the layout guard (types_guard.h). Resolves every path of kGuardPaths through kiln.types.
#include "types_guard.h"

#include <cstdio>
#include <cstring>
#include <string_view>

namespace kcc {

namespace {

KilnStr ks(std::string_view s) { return KilnStr{s.data(), s.size()}; }
std::string_view sv(KilnStr s) { return s.ptr ? std::string_view(s.ptr, s.len) : std::string_view(); }

bool info(const KilnTypesApi* t, const KilnType* type, KilnTypeInfo* out) {
    *out = KilnTypeInfo{};
    out->size = sizeof *out;
    return type && t->type_info(type, out) == KILN_OK;
}

// A field of `type` or of its base classes (a struct's inner), offset from `type`'s start. A typedef is looked
// through to what it names.
bool field(const KilnTypesApi* t, const KilnType* type, std::string_view name, const KilnType** ftype, uint64_t* off) {
    for (int depth = 0; type && depth < 16; ++depth) {
        KilnTypeInfo ti{};
        if (!info(t, type, &ti)) return false;
        if (ti.kind == KILN_TYPE_TYPEDEF) {
            type = ti.inner;
            continue;
        }
        for (uint32_t i = 0; i < ti.field_count; ++i) {
            KilnTypeField f{};
            if (t->type_field(type, i, &f) == KILN_OK && sv(f.name) == name) {
                *ftype = f.type;
                *off = f.offset;  // base classes start at 0 of the derived struct
                return true;
            }
        }
        if (ti.kind != KILN_TYPE_STRUCT) return false;
        type = ti.inner;  // the base class
    }
    return false;
}

// Resolves one table entry; *found is what the game has (offset, size or value). False: it does not resolve.
bool resolve(const KilnTypesApi* t, const GuardPath& p, uint64_t* found, uint32_t* found_size, std::string* what) {
    *found = 0;
    *found_size = 0;
    const KilnType* type = t->type_by_name(ks(p.type));
    if (!type) return *what = "no such type", false;
    KilnTypeInfo ti{};
    if (!info(t, type, &ti)) return *what = "type_info failed", false;
    std::string_view path = p.path;
    if (path.empty()) {
        *found = ti.type_size;
        return true;
    }
    if (path.substr(0, 2) == "::") {
        if (ti.kind != KILN_TYPE_ENUM) return *what = "not an enum", false;
        const std::string_view name = path.substr(2);
        bool seen = false;
        for (uint32_t i = 0; i < ti.field_count; ++i) {
            KilnStr n{};
            int64_t v = 0;
            if (t->type_enum(type, i, &n, &v) != KILN_OK || !n.ptr) return *what = "unreadable enum entry", false;
            if (sv(n) == name) {
                if (seen) return *what = "ambiguous enum name", false;
                seen = true;
                *found = static_cast<uint64_t>(v);
            } else if (v == p.expect) return *what = "enum value belongs to another entry", false;
        }
        if (!seen) return *what = "no such value", false;
        return true;
    }
    uint64_t off = 0;
    while (!path.empty()) {
        const size_t dot = path.find('.');
        const std::string_view seg = path.substr(0, dot);
        const KilnType* ft = nullptr;
        uint64_t fo = 0;
        if (!field(t, type, seg, &ft, &fo)) return *what = "no field " + std::string(seg), false;
        KilnTypeInfo member{};
        if (!info(t, ft, &member) || fo > ti.type_size || member.type_size > ti.type_size - fo)
            return *what = "invalid extent for " + std::string(seg), false;
        off += fo;
        ti = member;
        type = ft;
        path = dot == std::string_view::npos ? std::string_view() : path.substr(dot + 1);
    }
    if (p.enumeration) {
        if (ti.type_size != p.size) return *what = "unexpected enum field size", false;
        for (int i = 0; ti.kind == KILN_TYPE_TYPEDEF && i < 16; ++i) {
            type = ti.inner;
            if (!info(t, type, &ti) || ti.type_size != p.size) return *what = "invalid typedef", false;
        }
        const auto* expected = t->type_by_name(ks(p.enumeration));
        if (!expected || ti.kind != p.kind || (p.kind == KILN_TYPE_ENUM ? type : ti.inner) != expected)
            return *what = "unexpected enum type", false;
    }
    *found = off;
    *found_size = ti.type_size;
    return true;
}

}  // namespace

GuardResult run_guard(const KilnTypesApi* types, Layout* out) {
    GuardResult r;
    r.total = static_cast<uint32_t>(sizeof kGuardPaths / sizeof kGuardPaths[0]);
    bool broker = true, footprint = true, ground = true, jump = true, flight = true, landing = true, flight_profile = true, entry = true, run = true, attitude = true, flight_body = true, contact = true, water = true;
    bool pivot = true, abilities = true;
    const bool usable = types && types->header.size >= sizeof(KilnTypesApi) && types->type_by_name && types->type_info &&
                        types->type_field && types->type_enum;
    for (const GuardPath& p : kGuardPaths) {
        uint64_t found = 0;
        uint32_t size = 0;
        std::string what;
        const bool resolved = usable && resolve(types, p, &found, &size, &what);
        const bool ok = resolved && found == p.expect && size == p.size;
        char item[224];
        const char* sep = p.path[0] == ':' || p.path[0] == 0 ? "" : ".";
        if (ok) {
            std::snprintf(item, sizeof item, "%s%s%s ok", p.type, sep, p.path[0] ? p.path : " size");
            ++r.matched;
        } else if (!resolved) {
            std::snprintf(item, sizeof item, "%s%s%s MISSING (%s)", p.type, sep, p.path[0] ? p.path : " size",
                          usable ? what.c_str() : "kiln.types is not loaded");
        } else {
            std::snprintf(item, sizeof item, "%s%s%s MISMATCH (0x%llx/%u, expected 0x%x/%u)", p.type, sep,
                          p.path[0] ? p.path : " size", static_cast<unsigned long long>(found), size, p.expect, p.size);
        }
        if (!r.line.empty()) r.line += "; ";
        r.line += item;
        if (!ok) {
            if (p.use == GuardUse::Broker) {
                if (broker) r.why = item;
                broker = false;
            } else if (p.use == GuardUse::Ground) {
                if (ground) r.ground_why = item;
                ground = false;
            } else if (p.use == GuardUse::GroundPivot) {
                pivot = false;
            } else if (p.use == GuardUse::Abilities) {
                if (abilities) r.abilities_why = item;
                abilities = false;
            } else if (p.use == GuardUse::GroundJump) {
                if (jump) r.jump_why = item;
                jump = false;
            } else if (p.use == GuardUse::Flight) {
                if (flight) r.flight_why = item;
                flight = false;
            } else if (p.use == GuardUse::Landing) {
                landing = false;
            } else if (p.use == GuardUse::FlightProfile) {
                flight_profile = false;
            } else if (p.use == GuardUse::FlightEntry) {
                entry = false;
            } else if (p.use == GuardUse::FlightRun) {
                run = false;
            } else if (p.use == GuardUse::Attitude) {
                attitude = false;
            } else if (p.use == GuardUse::FlightBody) {
                flight_body = false;
            } else if (p.use == GuardUse::Contact) {
                contact = false;
            } else if (p.use == GuardUse::Water) {
                water = false;
            } else {
                footprint = false;
            }
        }
    }
    r.broker_ok = broker;
    r.ground_ok = ground;
    r.jump_ok = jump;
    r.pivot_ok = pivot;
    r.abilities_ok = abilities;
    r.flight_ok = flight;
    r.landing_ok = landing && footprint && flight;
    r.flight_profile_ok = flight_profile;
    r.flight_entry_ok = entry && flight;
    r.flight_run_ok = run && r.landing_ok;
    r.attitude_ok = attitude;
    r.flight_body_ok = flight_body;
    r.contact_ok = contact;
    r.water_ok = water;
    r.footprint_ok = footprint;
    if (out) *out = Layout{};  // the table's values: used only when broker_ok
    return r;
}

void log_guard(const KilnApi* api, KilnOwner owner, const GuardResult& guard) {
    // The path list alone exceeds logf's 1 KiB buffer, even on a matching build.
    char prefix[128];
    std::snprintf(prefix, sizeof prefix, "guard: %u of %u field paths matched (broker %s, footprint %s): ",
                  guard.matched, guard.total, guard.broker_ok ? "ok" : "MISMATCH", guard.footprint_ok ? "ok" : "MISMATCH");
    const auto message = prefix + guard.line;
    api->log(owner, guard.broker_ok ? KILN_LOG_INFO : KILN_LOG_WARN, ks(message));
}

}  // namespace kcc
