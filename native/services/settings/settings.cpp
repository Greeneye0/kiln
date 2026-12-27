// SPDX-License-Identifier: MIT
// gate: binder worldState (the settings part of the Gate's worldState kind; set/reset are its old front-ends, noted)
// kiln.settings: read and change the server's live game settings (keen::ecs::GameSettings, the "gameSettings" block
// of enshrouded_server.json) and write them back to that file on request.
//
// How it finds them (docs/re/settings.md):
//  - The GameServer instance holds the pointer to the live 144-byte block (+0x1758 on svn 1285601) and a byte flag
//    (+0x18E0) that makes SendServerInfo put the block into the next server-info message for every player and clear
//    the flag. kiln.settings hooks SendServerInfo(instance) to learn the instance; that is all the hook does, apart
//    from counting how often the game sent the block after kiln.settings asked it to.
//  - The field layout and enum names come from the game's own reflection: TypeByHash(fnv1a("keen::ecs::GameSettings")).
//  - The block is cross-checked against the world's named singleton "ecs::GameSettings" (the object every game system
//    is bound to; the core's api->singleton). ShroudForge (bonsaibauer, MIT) validates its GameSettings service the
//    same way (ShroudForge, modules/game-runtime/native/named-services/resolve_named_service.cpp).
//  - The day/night clock (g38_daytime::Daytime) is read for status: it takes new durations from the block every step,
//    which is the lab-observable proof that a live change took effect.
// Writes happen on the tick thread in Pre/Post, when no world job runs, exactly as the game's admin_player program
// writes the same block when an in-game admin changes the settings.
//  - save(): on a dedicated server into enshrouded_server.json (config.cpp); on a client-hosted world into the world's
//    own settings, its save slot record (world_save.cpp, docs/re/world-settings.md): the live values are taken on the
//    tick thread and handed to the game's main thread, where the game's own store (the one its world settings menu
//    reaches) puts them into the record with the Custom preset and the game's save system writes the slot; then, back on
//    the tick thread (the server world's, which commits the world's own saves), into the save system's copy of the
//    running world, from which those saves write the slot (while the game is not saving the world: else a later step).
// The Gate (lane G9, docs/kiln/services/worldstate.md): the settings are worldState.settings.<name>, served here as a part
// of kiln-time.dll's worldState hub. A Gate write or hold reaches set_value() at the Gate turn with its writer's owner (so
// owner-calls' widened bounds follow a Gate write too); set() and reset() keep their write at once for every caller and
// tell the Gate's journal (note, ONCE) under their owner; a change the game makes itself (the admin menu) is the journal's
// "game" change. save() and resend() change no value: they persist and send what the Gate's journal already knows.
#include <windows.h>

#include <atomic>
#include <cmath>
#include <cstdarg>
#include <cstddef>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <mutex>
#include <set>
#include <string>
#include <vector>

#include "bounds.h"
#include "catalog.h"
#include "config.h"
#include "game.h"
#include "game_functions/content.g.h"
#include "game_functions/settings.g.h"
#include "kiln_api.h"
#include "../../core/src/owners_internal.h"  // kiln.internal.owners (Kiln-internal): a caller's mod id
#include "../../core/src/state_writer.h"
#include "services/kiln_registry.h"
#include "services/kiln_settings.h"
#include "world_save.h"
#include "../time/include/kiln_worldstate.h"

namespace {

namespace gf = kiln::gate::functions;
using namespace kset;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
Layout L;
uintptr_t g_image = 0;

constexpr const char* kTypeName = "keen::ecs::GameSettings";
constexpr const char* kSingletonName = "ecs::GameSettings";
constexpr const char* kDaytimeName = "g38_daytime::Daytime";

// ---- shared with the hook (GameServer thread = tick thread) and with any-thread readers ----
std::atomic<uintptr_t> g_instance{0};
std::atomic<bool> g_ready{false};
std::atomic<uint32_t> g_count{0};  // catalog published (release) once, never changed afterwards
std::atomic<uint64_t> g_revision{0}, g_sets{0}, g_resends_requested{0}, g_resends_sent{0};
std::atomic<bool> g_pending_resend{false};
std::atomic<bool> g_verified{false};
std::atomic<int32_t> g_preset{-1};
std::atomic<bool> g_hook_thread_warned{false};

struct DaytimeCache {
    bool valid = false;
    int64_t day = 0, night = 0, tod = 0;
    uint32_t changes = 0;
};
std::mutex g_daytime_mutex;
DaytimeCache g_daytime;

std::string g_config_path;   // UTF-8; empty on a game client (no server config)
std::wstring g_config_wpath;
bool g_client = false;       // a game client hosting its own world: no enshrouded_server.json

// save() on a client-hosted world: the world's save slot record (sigdb feature settings.world_save, client only)
kset::world::Layout WL;
bool g_world_save = false;        // the feature is on and its layout complete
uintptr_t g_world_store = 0;      // the game's own store (settings/WorldSettingsStore); 0: Kiln writes the record itself
std::atomic<bool> g_world_direct_warned{false};
std::atomic<uint64_t> g_world_epoch{0};  // +1 when the server world closes: a store posted before it is dropped
std::atomic<uint64_t> g_world_seq{0};    // the latest save() on a client-hosted world: an older store still waiting is dropped
constexpr unsigned kWorldStoreTries = 600;  // server world steps (10 s at 60/s) the copy waits for the game's own world save
const kset::world::Memory kWorldMem{&kset::read, &kset::write};

// ---- tick-thread state ----
struct Setting {
    std::string name, group, effect;
    uint32_t kind = 0, flags = 0, offset = 0, width = 0;
    bool is_signed = false;
    double min = 0, max = 0;            // the game's own range (info min/max; the readme's until the registry says)
    double kept_min = 0, kept_max = 0;  // what the game keeps at this start: the range with Kiln's layers for mods' values
    // the range the registry's difficulty bound fields hold (schema_json): how far Kiln can widen a bound; 0/0: not known
    double field_lo = 0, field_hi = 0;
    bool from_registry = false;         // min/max are the registry's (else the readme's table)
    KilnSettingValue def{};
    std::vector<Option> options;
};
std::vector<Setting> g_settings;  // built once
uint32_t g_block_size = 0;
uintptr_t g_live_instance = 0, g_block = 0;
std::vector<uint8_t> g_initial, g_last;
uint64_t g_step = 0, g_next_try = 0;
bool g_bounds_pending = true;  // the registry's difficulty bounds not read yet (apply_registry_bounds)
bool g_bounds_asked = false;   // a read of them was refused while the registry prepared its values: waits for that (dev.32.17)
bool g_schema_ranges = false;  // the schema's ranges of the bound fields are applied (at the first read, they need no values)
std::string g_last_init_error;
std::set<std::string> g_said_outside;  // settings kiln.log already named a mod's value outside the game's range for

// kiln/state/settings-bounds.json (bounds.h Store): the bounds Kiln widens per mod for the values it set outside the game's range
std::wstring g_store_wpath;
Store g_store;

thread_local std::string t_error;

// ------------------------------------------------------------------------------------------------ helpers
void logf(int32_t level, const char* fmt, ...) {
    char buf[2048];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n <= 0) return;
    g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n < static_cast<int>(sizeof buf) ? n : sizeof buf - 1)});
}

KilnResult fail(KilnResult rc, std::string why) {
    t_error = std::move(why);
    return rc;
}

KilnResult copy_out(const std::string& s, char* buf, size_t cap, size_t* out_len) {
    if (out_len) *out_len = s.size();
    if (!buf || cap == 0) return KILN_OK;
    const size_t n = s.size() < cap - 1 ? s.size() : cap - 1;
    std::memcpy(buf, s.data(), n);
    buf[n] = '\0';
    return n == s.size() ? KILN_OK : KILN_ERR_BUFFER_TOO_SMALL;
}

std::string str(KilnStr s) { return s.ptr ? std::string(s.ptr, s.len) : std::string(); }
KilnStr ks(const std::string& s) { return KilnStr{s.data(), s.size()}; }

bool ieq(const std::string& a, const std::string& b) {
    if (a.size() != b.size()) return false;
    for (size_t i = 0; i < a.size(); ++i) {
        char x = a[i], y = b[i];
        if (x >= 'A' && x <= 'Z') x += 32;
        if (y >= 'A' && y <= 'Z') y += 32;
        if (x != y) return false;
    }
    return true;
}

std::string num(double v) {
    char b[64];
    std::snprintf(b, sizeof b, "%.6g", v);
    return b;
}

const Option* option_of(const Setting& s, int64_t value) {
    for (const Option& o : s.options)
        if (o.value == value) return &o;
    return nullptr;
}

// ---- value <-> bytes ----
KilnSettingValue decode(const Setting& s, const uint8_t* p) {
    KilnSettingValue v{};
    v.kind = s.kind;
    switch (s.kind) {
        case KILN_SETTING_BOOL: v.integer = p[0] != 0; break;
        case KILN_SETTING_FLOAT: {
            float f;
            std::memcpy(&f, p, 4);
            v.number = f;
            v.integer = float_integer(f);
            return v;
        }
        case KILN_SETTING_DURATION: std::memcpy(&v.integer, p, 8); break;
        default: {  // INT / ENUM
            uint64_t u = 0;
            std::memcpy(&u, p, s.width);
            if (s.is_signed && s.width < 8) {
                const uint64_t sign = uint64_t{1} << (s.width * 8 - 1);
                if (u & sign) u |= ~((sign << 1) - 1);
            }
            v.integer = static_cast<int64_t>(u);
        }
    }
    v.number = static_cast<double>(v.integer);
    return v;
}

void encode(const Setting& s, const KilnSettingValue& v, uint8_t* p) {
    switch (s.kind) {
        case KILN_SETTING_BOOL: p[0] = v.integer ? 1 : 0; break;
        case KILN_SETTING_FLOAT: {
            const float f = static_cast<float>(v.number);
            std::memcpy(p, &f, 4);
            break;
        }
        case KILN_SETTING_DURATION: std::memcpy(p, &v.integer, 8); break;
        default: std::memcpy(p, &v.integer, s.width);
    }
}

std::string show(const Setting& s, const KilnSettingValue& v) {
    switch (s.kind) {
        case KILN_SETTING_BOOL: return v.integer ? "true" : "false";
        case KILN_SETTING_FLOAT: return num(v.number);
        case KILN_SETTING_DURATION: return num(static_cast<double>(v.integer) / 60e9) + " min";
        case KILN_SETTING_ENUM: {
            const Option* o = option_of(s, v.integer);
            return o ? o->name : std::to_string(v.integer) + " (?)";
        }
        default: return std::to_string(v.integer);
    }
}

// Normalises an incoming value to the setting's kind and checks it. false + t_error when refused. No range (owner 2026-11-27:
// "no limits for mods, allow them to break things"): only what the value's kind or its storage needs (bounds.h storable), an
// option of the list for an enum, and SET_ANY_VALUE for a field Kiln does not know.
bool accept(const Setting& s, const KilnSettingValue& in, uint32_t flags, KilnSettingValue& out) {
    const bool any = (flags & KILN_SETTINGS_SET_ANY_VALUE) != 0;
    if ((s.flags & KILN_SETTING_F_UNKNOWN) && !any)
        return t_error = s.name + ": not a setting Kiln knows on this game build (needs SET_ANY_VALUE)", false;
    if (!storable(s.name, s.kind, s.width, s.is_signed, in, &out, &t_error)) return false;
    if (s.kind == KILN_SETTING_ENUM && !option_of(s, out.integer)) {
        std::string all;
        for (const Option& o : s.options) all += (all.empty() ? "" : ", ") + o.name + " (" + std::to_string(o.value) + ")";
        return t_error = s.name + ": one of " + all, false;
    }
    return true;
}

// A value the block may plausibly hold (layout sanity check before kiln.settings writes anything).
bool plausible(const Setting& s, const KilnSettingValue& v) {
    switch (s.kind) {
        case KILN_SETTING_BOOL: return v.integer == 0 || v.integer == 1;
        case KILN_SETTING_ENUM: return option_of(s, v.integer) != nullptr;
        default: return plausible_number(s.kind, s.kept_min, s.kept_max, s.max, v);  // bounds.cpp
    }
}

bool on_tick() { return g_api->on_tick_thread(); }

// The server world (the instance's own pointer, which the core's server_world() must agree with when it knows one) and
// a singleton in it (core lookup; 0 when the core's feature "singletons" is off).
uintptr_t world_of(uintptr_t instance) {
    uintptr_t world = 0;
    if (L.inst_world < 0 || !rd(instance + L.inst_world, world) || !world) return 0;
    const uintptr_t core = g_api->server_world();
    return core && core != world ? 0 : world;
}

uintptr_t singleton(uintptr_t world, const char* name) {
    return world ? g_api->singleton(world, KilnStr{name, std::strlen(name)}) : 0;
}

// ------------------------------------------------------------------------------------------------ catalog
void build_catalog(const Reflected& R) {
    for (const Field& f : R.fields) {
        Setting s;
        s.name = f.name;
        s.kind = f.kind;
        s.offset = f.offset;
        s.width = f.width;
        s.is_signed = f.is_signed;
        s.options = f.options;
        const Known* k = known(f.name.c_str());
        if (!f.kind) {
            logf(KILN_LOG_WARN, "settings: field %s (%s, +0x%x) has a type kiln.settings cannot read; left out",
                 f.name.c_str(), f.type_name.c_str(), f.offset);
            continue;
        }
        if (k && k->kind == f.kind) {
            s.group = k->group;
            s.effect = k->effect;
            s.flags = k->flags;
            if (f.kind == KILN_SETTING_FLOAT || f.kind == KILN_SETTING_INT || f.kind == KILN_SETTING_DURATION) {
                s.flags |= KILN_SETTING_F_RANGE;
                s.min = s.kept_min = k->min, s.max = s.kept_max = k->max;
            }
            s.def.kind = f.kind;
            if (f.kind == KILN_SETTING_ENUM) {
                for (const Option& o : f.options)
                    if (k->def_option && o.name == k->def_option) s.def.integer = o.value, s.def.number = double(o.value);
            } else {
                s.def.number = k->def;
                s.def.integer = static_cast<int64_t>(k->def);
            }
        } else {
            if (k) logf(KILN_LOG_WARN, "settings: %s has kind %u in this game build, Kiln expected %u: treated as unknown",
                        f.name.c_str(), f.kind, k->kind);
            else logf(KILN_LOG_INFO, "settings: %s (%s, +0x%x) is new to Kiln: readable, writable only with SET_ANY_VALUE",
                      f.name.c_str(), f.type_name.c_str(), f.offset);
            s.group = "Other";
            s.effect = "unknown: not documented for this game build";
            s.flags = KILN_SETTING_F_UNKNOWN;
        }
        if (f.kind == KILN_SETTING_BOOL) s.min = 0, s.max = 1;
        if (f.kind == KILN_SETTING_ENUM && !f.options.empty()) {
            s.min = s.max = static_cast<double>(f.options[0].value);
            for (const Option& o : f.options) {
                s.min = std::fmin(s.min, static_cast<double>(o.value));
                s.max = std::fmax(s.max, static_cast<double>(o.value));
            }
        }
        g_settings.push_back(std::move(s));
    }
    // A setting Kiln knows that this build's GameSettings does not have is absent here, as if Kiln did not know it: not
    // listed, not settable (unknown name), no row in any settings UI. A game update removes settings (27054986 removed
    // fishingDifficulty), so this is said once, as information.
    std::string absent;
    for (uint32_t i = 0; i < known_count(); ++i) {
        const Known* k = known_at(i);
        bool found = false;
        for (const Setting& s : g_settings) found = found || s.name == k->name;
        if (!found) absent += std::string(absent.empty() ? "" : ", ") + k->name;
    }
    if (!absent.empty())
        logf(KILN_LOG_INFO, "settings: not on this game build (its GameSettings has no such field), so absent here: %s",
             absent.c_str());
}

// dev.32: the game's own range of each setting from Kiln's difficulty registry (bounds.h). The game keeps a world's Custom value
// inside those bounds at start; since 0.2.0-dev.32 kiln.settings reports them (info min/max) without refusing a mod's value
// outside them (owner 2026-11-27). Per setting: registry.json's row when some writer touched the bound (the game's own: without
// kiln.settings' layers for mods' values; what the game keeps: with them), else the registry's resolved value (the game's data).
// Restart fields: final once the registry's stage ended (START), so this runs once per process; before START it is tried again
// at a later step. Without kiln.registry, or for a bound it cannot read (not mapped on this build), the readme's table stands.
// Tick thread (info and set read the ranges there). Never waits there for the registry's values (0.2.0-dev.32.17, a 15.8 s wait at
// load on a slow drive): the readme's ranges stand and the schema's are applied at once; the registry's values, which a start
// that read none prepares on Kiln's worker at the first read (kiln_registry.h KILN_REGISTRY_STATUS_PREPARING), are applied at the
// first step they are ready (bounds.h registry_bounds_step).
void apply_registry_bounds() {
    if (!g_bounds_pending) return;
    static const auto* R = static_cast<const KilnRegistryApi*>(
        g_api->service(KilnStr{KILN_REGISTRY_SERVICE, sizeof(KILN_REGISTRY_SERVICE) - 1}, KILN_REGISTRY_VERSION));
    if (!R || R->header.size < offsetof(KilnRegistryApi, report_json) + sizeof(R->report_json) || !R->status || !R->report_json ||
        !R->read || !R->schema_json) {
        g_bounds_pending = false;
        return;
    }
    KilnRegistryStatus st{};
    st.size = sizeof st;
    const bool status_ok = R->status(&st) == KILN_OK;
    switch (registry_bounds_step(status_ok, st.phase, st.flags, g_bounds_asked)) {
        case BoundsStep::Wait: return;  // a later step
        case BoundsStep::Skip: g_bounds_pending = false; return;
        case BoundsStep::Read: break;
    }
    KilnResult rc = KILN_OK;
    if (!g_schema_ranges) {  // how far Kiln can widen each bound: the schema's, ready at the stage's end (no values needed)
        g_schema_ranges = true;
        std::string schema;
        if (read_all([](char* buf, size_t cap, size_t* len) { return R->schema_json(buf, cap, len); }, &schema, &rc) && !schema.empty())
            for (Setting& s : g_settings) {
                if (!(s.flags & KILN_SETTING_F_RANGE)) continue;
                double lo = 0, hi = 0;
                const double unit = s.kind == KILN_SETTING_DURATION ? 1e9 : 1.0;
                if (schema_range(schema, "difficulty", s.name + ".min", &lo, &hi)) s.field_lo = lo * unit;
                if (schema_range(schema, "difficulty", s.name + ".max", &lo, &hi)) s.field_hi = hi * unit;
            }
    }
    std::string text;
    std::map<std::string, RegistryBound> bounds;
    const bool have_report = read_all([](char* buf, size_t cap, size_t* len) { return R->report_json(buf, cap, len); }, &text, &rc);
    if (have_report) bounds = registry_bounds(text);
    const KilnStr reg{"difficulty", 10}, id{"game:difficulty", 15};
    bool refused = false;  // a resolved read answered UNAVAILABLE (not mapped on this build, or the values are not ready here)
    auto resolved = [&](const std::string& field, double* out) {
        std::string json;
        KilnResult r = KILN_OK;
        const KilnStr f{field.data(), field.size()};
        if (!read_all([&](char* buf, size_t cap, size_t* len) { return R->read(KILN_REGISTRY_VIEW_RESOLVED, reg, id, f, buf, cap, len); },
                      &json, &r)) {
            if (r == KILN_ERR_UNAVAILABLE) {
                KilnRegistryFieldInfo info{};
                info.size = sizeof info;
                const std::string qualified = "difficulty." + field;
                const bool mapped = !R->field_info ||
                    R->field_info(KilnStr{qualified.data(), qualified.size()}, &info) != KILN_OK ||
                    info.mapping == KILN_REGISTRY_MAPPED;
                refused = refused || mapped;  // an unmapped field is final; an unreadable mapped field is not
            }
            return false;
        }
        char* end = nullptr;
        const double v = std::strtod(json.c_str(), &end);
        if (end == json.c_str() || !std::isfinite(v)) return false;
        *out = v;
        return true;
    };
    // the registry's resolved values first, for every setting the report leaves out; nothing is changed before they all came
    std::map<std::string, RegistryBound> found;
    for (const Setting& s : g_settings) {
        if (!(s.flags & KILN_SETTING_F_RANGE)) continue;
        std::string key = s.name;
        for (char& c : key)
            if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
        RegistryBound b;
        if (const auto it = bounds.find(key); it != bounds.end()) b = it->second;
        for (const char* side : {"min", "max"}) {
            std::optional<double>& kept = side[1] == 'i' ? b.min : b.max;
            std::optional<double>& game = side[1] == 'i' ? b.game_min : b.game_max;
            double v = 0;
            if (!kept && resolved(s.name + "." + side, &v)) kept = game = v;
        }
        found[s.name] = std::move(b);
    }
    if (refused) {
        KilnRegistryStatus now{};
        now.size = sizeof now;
        const bool now_ok = R->status(&now) == KILN_OK;
        if (wait_for_prepared(true, now_ok, now.flags, g_bounds_asked)) {
            // the refused read asked Kiln's worker to prepare the registry's values: read again once they are ready, at a later step
            if (!g_bounds_asked && (now.flags & KILN_REGISTRY_STATUS_PREPARING))
                logf(KILN_LOG_INFO, "settings: the registry prepares its values on Kiln's worker; the game's ranges from its difficulty "
                                    "bounds follow when they are ready (the server readme's until then)");
            g_bounds_asked = true;
            return;
        }
    }
    g_bounds_pending = false;
    if (!have_report)
        logf(KILN_LOG_INFO, "settings: the registry's report is not readable (%d): the game's ranges are read field by field", static_cast<int>(rc));
    else
        // review of OWNER-CALLS: a widened bound a later writer overrode (later wins, as for any registry edit) is said, not silent
        for (const std::string& line : overridden_widenings(text))
            logf(KILN_LOG_WARN, "settings: difficulty.%s (later wins): at this start the game keeps that mod's value only up to the later edit",
                 line.c_str());
    std::string differ, widened;
    int ranged = 0;
    for (Setting& s : g_settings) {
        if (!(s.flags & KILN_SETTING_F_RANGE)) continue;
        const auto at = found.find(s.name);
        if (at == found.end()) continue;
        RegistryBound& b = at->second;
        if (!b.min && !b.max) continue;  // the registry cannot say on this build: the readme's range
        const double table_min = s.min, table_max = s.max;
        effective_range(s.kind, table_min, table_max, &b, &s.min, &s.max, true);
        effective_range(s.kind, table_min, table_max, &b, &s.kept_min, &s.kept_max, false);
        s.from_registry = true;
        ++ranged;
        const double unit = s.kind == KILN_SETTING_DURATION ? 60e9 : 1.0;
        const char* u = s.kind == KILN_SETTING_DURATION ? " min" : "";
        // the registry's bounds are the game's float32s (0.2f is not 0.2): equal within their precision is the same range
        auto same = [](double a, double b) { return std::fabs(a - b) <= 1e-6 * std::fmax(1.0, std::fabs(b)); };
        if (!same(s.min, table_min) || !same(s.max, table_max))
            differ += (differ.empty() ? "" : ", ") + s.name + " " + num(s.min / unit) + u + " to " + num(s.max / unit) + u + " (readme " +
                      num(table_min / unit) + " to " + num(table_max / unit) + ")";
        if (!same(s.kept_min, s.min) || !same(s.kept_max, s.max))
            widened += (widened.empty() ? "" : ", ") + s.name + " " + num(s.kept_min / unit) + u + " to " + num(s.kept_max / unit) + u +
                       " (" + (b.max_by.empty() ? b.min_by : b.max_by) + ")";
    }
    logf(KILN_LOG_INFO, "settings: the game's own ranges of %d settings from the registry's difficulty bounds%s%s", ranged,
         differ.empty() ? "" : "; where they differ from the server readme's: ", differ.c_str());
    if (!widened.empty())
        logf(KILN_LOG_INFO, "settings: at this start the game keeps values outside its own range through Kiln's layers for mods' values "
             "(kiln/state/settings-bounds.json): %s", widened.c_str());
}

// ---- kiln/state/settings-bounds.json: the bounds Kiln widens for the values mods set outside the game's range ----

// The mod behind an owner, as the store names it (bounds.h store_key): a Kiln mod's (Kiln.Host's "mod:<manifest id>") manifest id,
// a SET mod's (kiln-set's "set:<folder>", or an older "kiln-set/<folder>", SET-NOLIMITS) "kiln-set/<folder>", an EMF package's
// (kiln-emf's "emf:<package>", G5b) "emf:<package>", in lower case; empty for any other owner (a plugin, a native mod, the core):
// only Kiln mods, SET mods and EMF packages get a layer (Kiln.Host submits a Kiln mod's, kiln-set a SET mod's, kiln-emf an EMF
// package's, for the mods installed at a start).
std::string mod_of(KilnOwner owner) {
    static const auto* T = static_cast<const KilnOwnersInternalApi*>(
        g_api->service(KilnStr{KILN_OWNERS_INTERNAL_SERVICE, sizeof(KILN_OWNERS_INTERNAL_SERVICE) - 1}, 2));
    if (!owner || !T || T->header.size < offsetof(KilnOwnersInternalApi, owner_id) + sizeof(void*) || !T->owner_id) return {};
    char buf[512];  // a SET mod's folder name may be long
    size_t len = 0;
    if (T->owner_id(owner, buf, sizeof buf, &len) != KILN_OK || len >= sizeof buf) return {};
    return store_key(std::string(buf, len));
}

void load_store() {
    if (g_store_wpath.empty()) return;
    FILE* f = _wfopen(g_store_wpath.c_str(), L"rb");
    if (!f) return;
    std::string text;
    char buf[4096];
    for (size_t n; (n = std::fread(buf, 1, sizeof buf, f)) > 0;) text.append(buf, n);
    std::fclose(f);
    if (auto store = read_store(text)) {
        g_store = std::move(*store);
        return;
    }
    // review of OWNER-CALLS: a file cut short, edited by hand or of a newer Kiln was taken for an empty store, and the next save
    // wrote over it (every mod's widened bounds gone, without a word): it is kept aside for a person, and the store starts empty
    const std::wstring aside = g_store_wpath + L".unreadable";
    const bool kept = MoveFileExW(g_store_wpath.c_str(), aside.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH) != 0;
    logf(KILN_LOG_WARN,
         "settings: kiln/state/settings-bounds.json is not a store Kiln can read (%zu bytes): %s; the bounds Kiln widens for mods' values "
         "start empty",
         text.size(), kept ? "kept as settings-bounds.json.unreadable" : "it could not be moved aside, so nothing is written over it");
    if (!kept) g_store_wpath.clear();  // never write over a file that may still be a person's
}

bool write_store(const std::filesystem::path& file, const std::string& text) {
    const std::wstring tmp = file.wstring() + L".tmp";
    // the bytes reach the disk before the rename (as config.cpp's write_file): after a power loss the store is the old
    // one or the new one, never a new name over zeros that the next start moves aside as unreadable
    const HANDLE h = CreateFileW(tmp.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    DWORD put = 0;
    const bool ok = WriteFile(h, text.data(), static_cast<DWORD>(text.size()), &put, nullptr) && put == text.size() &&
                    FlushFileBuffers(h);
    CloseHandle(h);
    if (ok && MoveFileExW(tmp.c_str(), file.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)) return true;
    DeleteFileW(tmp.c_str());
    return false;
}

// Process-owned even if an exit times out. No worker until a bound actually changes. Only the tick reads
// the live store, and only the worker touches the temporary file.
kiln::StateWriter& bounds_writer() {
    static auto* writer = new kiln::StateWriter([](const std::filesystem::path& file, const std::string& text) {
        if (!write_store(file, text))
            logf(KILN_LOG_WARN, "settings: could not save settings-bounds.json. The previous bounds stay in place.");
    });
    return *writer;
}

bool save_store() {
    return !g_store_wpath.empty() && bounds_writer().submit(g_store_wpath, store_json(g_store));
}

void KILN_CALL on_unload(void*) { bounds_writer().stop(); }

// After a mod's value v of s was written: its widening of s follows it (bounds.h note): outside the game's own range the bound is
// widened to keep it, inside it the widening goes. kiln.log names a value outside the range once per setting. After a Reset (v the
// world's own value) only a widening the mod already has follows it (bounds.h note_reset).
void follow(KilnOwner owner, const Setting& s, const KilnSettingValue& v, bool reset = false) {
    if (!(s.flags & KILN_SETTING_F_RANGE)) return;
    const std::string mod = mod_of(owner);
    std::optional<Widening> w = widening(s.name, s.kind, s.min, s.max, v);
    const double unit = s.kind == KILN_SETTING_DURATION ? 1e9 : 1.0, shown = s.kind == KILN_SETTING_DURATION ? 60e9 : 1.0;
    const char* u = s.kind == KILN_SETTING_DURATION ? " min" : "";
    std::string capped;
    if (w && s.field_hi > s.field_lo) {  // as far as the registry's bound field reaches
        const double cap = (w->raise ? s.field_hi : s.field_lo) / unit;
        if (w->raise ? w->value > cap : w->value < cap) {
            capped = "; the registry's difficulty bound reaches only " + num(cap * unit / shown) + u + ", so after a restart the game keeps it at " +
                     num(cap * unit / shown) + u;
            w->value = cap;
        }
    }
    if (reset) {
        // back to the world's own value: a widening the mod has follows it; a mod with none gets none (the world's value can be outside
        // the range only through another mod's widening, and removing that mod must still take it away; review of OWNER-CALLS)
        if (mod.empty()) return;
        if (note_reset(g_store, mod, s.name, w) && !save_store())
            logf(KILN_LOG_WARN, "settings: kiln/state/settings-bounds.json could not be written: %s's widened bound of %s is not kept", mod.c_str(),
                 s.name.c_str());
        return;
    }
    if (w && !g_said_outside.count(s.name)) {
        g_said_outside.insert(s.name);
        logf(KILN_LOG_INFO,
             "settings: %s: %s set %s, outside the game's own range %s%s to %s%s (Kiln does not limit mods' values: Min/Max still say the "
             "game's range, the setting is flagged OutsideGameRange)%s%s",
             s.name.c_str(), mod.empty() ? "a caller that is not a Kiln mod, a SET mod or an EMF package" : mod.c_str(), show(s, v).c_str(), num(s.min / shown).c_str(), u,
             num(s.max / shown).c_str(), u,
             mod.empty() ? "; only a Kiln mod's, a SET mod's or an EMF package's value gets a layer in the difficulty registry: the game takes it back into its range at the next start"
                         : ("; Kiln widens difficulty." + w->field + " for " + mod +
                            " (its layer in the difficulty registry from the next start, registry.json) so the game keeps the value after a restart")
                               .c_str(),
             capped.c_str());
    }
    if (mod.empty()) return;
    if (!note(g_store, mod, s.name, w)) return;
    if (!save_store()) logf(KILN_LOG_WARN, "settings: kiln/state/settings-bounds.json could not be written: %s's widened bound of %s is not kept",
                            mod.c_str(), s.name.c_str());
}

// A mod's value of s was removed by the Gate (gate_mod: its Gate mod id): its widening of s goes (bounds.h note_removed).
void drop_removed(const std::string& gate_mod, const Setting& s) {
    if (!(s.flags & KILN_SETTING_F_RANGE)) return;
    if (!note_removed(g_store, gate_mod, s.name)) return;
    if (!save_store())
        logf(KILN_LOG_WARN, "settings: kiln/state/settings-bounds.json could not be written: %s's widened bound of %s stays", gate_mod.c_str(),
             s.name.c_str());
    else
        logf(KILN_LOG_INFO, "settings: %s: %s's value was removed (the Gate), and its widened bound of the setting with it", s.name.c_str(),
             gate_mod.c_str());
}

// ------------------------------------------------------------------------------------------------ live block
bool read_block(std::vector<uint8_t>& out) {
    out.resize(g_block_size);
    return g_block && read(g_block, out.data(), out.size());
}

// The day/night clock, read every step (four fields); its address is looked up again every 25 steps.
uintptr_t g_daytime_obj = 0;
uint64_t g_daytime_lookup = 0;

void probe_daytime(uintptr_t instance) {
    DaytimeCache c;
    if (L.daytime) {
        if (!g_daytime_obj || g_step >= g_daytime_lookup) {
            g_daytime_obj = singleton(world_of(instance), kDaytimeName);
            g_daytime_lookup = g_step + 25;
        }
        const uintptr_t dt = g_daytime_obj;
        c.valid = dt && rd(dt + L.dt_day, c.day) && rd(dt + L.dt_night, c.night) && rd(dt + L.dt_tod, c.tod) &&
                  rd(dt + L.dt_changes, c.changes);
        if (!c.valid) g_daytime_obj = 0;
    }
    std::lock_guard lock(g_daytime_mutex);
    g_daytime = c;
}

// quiet: the caller says why itself (the world closing), so the loss is no news.
void unready(const char* why, bool quiet = false) {
    if (g_ready.exchange(false) && !quiet) logf(KILN_LOG_WARN, "settings: live block lost (%s); kiln.settings waits for it", why);
    g_block = 0;
    g_next_try = g_step + 25;
}

void try_init(uintptr_t instance) {
    g_next_try = g_step + 25;  // about once a second while it fails
    auto give_up = [&](std::string why) {
        if (why != g_last_init_error) logf(KILN_LOG_WARN, "settings: not ready: %s", why.c_str());
        g_last_init_error = std::move(why);
    };
    uintptr_t block = 0;
    if (!rd(instance + L.inst_settings, block) || !block) return give_up("the GameServer instance has no settings block yet");
    if (g_count.load(std::memory_order_acquire) == 0) {
        const uintptr_t type = type_by_hash(fnv1a(kTypeName));
        Reflected R;
        std::string err;
        if (!reflect(L, type, kTypeName, R, err)) return give_up(std::string("reflection of ") + kTypeName + ": " + err);
        g_block_size = R.size;
        build_catalog(R);
        if (g_settings.empty()) return give_up("no readable field in GameSettings");
        apply_registry_bounds();  // before the plausibility check below: a world may hold a value only the registry allows
        g_count.store(static_cast<uint32_t>(g_settings.size()), std::memory_order_release);
        logf(KILN_LOG_INFO, "settings: reflection: %s is %u bytes, %zu fields, %zu usable", kTypeName, R.size,
             R.fields.size(), g_settings.size());
    }
    g_block = block;
    std::vector<uint8_t> snap;
    if (!read_block(snap)) {
        g_block = 0;
        return give_up("settings block unreadable");
    }
    for (const Setting& s : g_settings) {
        const KilnSettingValue v = decode(s, snap.data() + s.offset);
        if (!plausible(s, v)) {
            g_block = 0;
            // a world may hold a value only the registry's bounds allow (a mod's, kept by Kiln's layer): until they are read
            // (dev.32.17: never waited for on the tick), that is the likelier reason, and it is tried again
            if (g_bounds_pending)
                return give_up("waiting for the registry's difficulty bounds before the block's check (" + s.name + " = " + show(s, v) + ")");
            return give_up("the block does not look like GameSettings (" + s.name + " = " + show(s, v) +
                           "): changes stay off on this build");
        }
    }
    // Cross-check: the block must be the world's registered ecs::GameSettings, the object game systems are bound to.
    const uintptr_t world = world_of(instance);
    const char* check = "not checked (world or singleton map unavailable)";
    g_verified.store(false);
    if (world) {
        const uintptr_t obj = singleton(world, kSingletonName);
        if (obj && obj != block) {
            g_block = 0;
            return give_up("the instance's block differs from the world singleton ecs::GameSettings; changes stay off");
        }
        if (obj == block) g_verified.store(true), check = "same block";
        else check = "not found in the world map";
    }
    uint8_t preset = 0xFF;
    if (L.inst_preset >= 0 && rd(instance + L.inst_preset, preset) && preset <= 4) g_preset.store(preset);
    if (g_live_instance == instance && !g_initial.empty()) {
        // the same world came back (block moved): keep the world's own values from the first read
    } else {
        g_initial = snap;
    }
    g_last = snap;
    g_live_instance = instance;
    g_last_init_error.clear();
    probe_daytime(instance);
    g_ready.store(true, std::memory_order_release);
    static const char* kPresets[] = {"Default", "Relaxed", "Hard", "Survival", "Custom"};
    const int32_t p = g_preset.load();
    logf(KILN_LOG_INFO,
         "settings: ready: %zu settings in the %u-byte block at %p (instance %p, world %p); world singleton %s: %s; "
         "preset %s; resend %s",
         g_settings.size(), g_block_size, reinterpret_cast<void*>(block), reinterpret_cast<void*>(instance),
         reinterpret_cast<void*>(world), kSingletonName, check, p >= 0 ? kPresets[p] : "?",
         L.inst_resend >= 0 ? "on" : "off (players keep old values until they reconnect)");
    std::string line;
    for (const Setting& s : g_settings) {
        line += (line.empty() ? "" : ", ") + s.name + "=" + show(s, decode(s, snap.data() + s.offset));
        if (line.size() > 1500) {
            logf(KILN_LOG_INFO, "settings: values: %s", line.c_str());
            line.clear();
        }
    }
    if (!line.empty()) logf(KILN_LOG_INFO, "settings: values: %s", line.c_str());
}

void gate_foreign(const Setting& s, const KilnSettingValue& now);

// Changes made by someone else (the game's admin menu, another tool): log them and bump the revision.
void watch() {
    std::vector<uint8_t> cur;
    if (!read_block(cur)) return unready("block unreadable");
    if (std::memcmp(cur.data(), g_last.data(), cur.size()) == 0) return;
    for (const Setting& s : g_settings) {
        if (std::memcmp(cur.data() + s.offset, g_last.data() + s.offset, s.width) == 0) continue;
        logf(KILN_LOG_INFO, "settings: %s changed outside kiln.settings (in-game admin menu?): %s -> %s", s.name.c_str(),
             show(s, decode(s, g_last.data() + s.offset)).c_str(), show(s, decode(s, cur.data() + s.offset)).c_str());
        gate_foreign(s, decode(s, cur.data() + s.offset));
    }
    g_last = cur;
    g_revision.fetch_add(1);
}

void attach_world_state();  // the Gate's worldState hub (below the table)

void KILN_CALL on_pre(const KilnTickInfo*, void*) {
    ++g_step;
    if ((g_step & 63) == 1) attach_world_state();
    const uintptr_t instance = g_instance.load(std::memory_order_acquire);
    if (!instance) return;
    if (g_bounds_pending && g_count.load(std::memory_order_relaxed)) apply_registry_bounds();
    if (!g_ready.load(std::memory_order_relaxed) || instance != g_live_instance) {
        if (g_ready.load() && instance != g_live_instance) unready("the GameServer instance changed");
        if (g_step >= g_next_try) try_init(instance);
        return;
    }
    uintptr_t block = 0;
    if (!rd(instance + L.inst_settings, block) || block != g_block) return unready("the instance points elsewhere");
    watch();
    probe_daytime(instance);
}

// The game closes the server world (a client leaving its hosted game; the next one may reuse the addresses): the
// instance, the block and the world's original values belong to that world.
void drop_world(const char* why) {
    g_world_epoch.fetch_add(1, std::memory_order_acq_rel);
    g_instance.store(0, std::memory_order_release);
    unready(why, true);  // the line below says it
    g_live_instance = 0;
    g_initial.clear();
    g_last.clear();
    g_daytime_obj = 0;
    g_pending_resend.store(false);
    g_verified.store(false);
    {
        std::lock_guard lock(g_daytime_mutex);
        g_daytime = {};
    }
    logf(KILN_LOG_INFO, "settings: server world closed (%s); waiting for the next GameServer", why);
}

bool g_closed = false;  // tick thread

void KILN_CALL on_world(const KilnWorldEvent* ev, void*) {
    if (ev->kind != KILN_WORLD_SERVER) return;
    if (ev->event == KILN_WORLD_STOPPING) {
        drop_world("the game is closing it");
        g_closed = true;
    } else if (ev->event == KILN_WORLD_STARTED) {
        if (ev->session > 1 && !g_closed) drop_world("a new server world started");
        g_closed = false;
        attach_world_state();
    }
}

bool request_resend() {
    if (L.inst_resend < 0 || !g_live_instance) return false;
    const uint8_t one = 1;
    if (!write(g_live_instance + L.inst_resend, &one, 1)) return false;
    g_resends_requested.fetch_add(1);
    g_pending_resend.store(true);
    return true;
}

// SendServerInfo(GameServer instance): runs on the GameServer thread after the world stepped. kiln.settings only
// learns the instance here and counts the sends it asked for; the original runs unchanged.
struct ResendFrame {
    void* game_server = nullptr;
    uintptr_t caller = 0;
};
constexpr uint32_t kResendCap = 8;
thread_local ResendFrame t_resend_stack[kResendCap]{};
thread_local uint32_t t_resend_depth = 0;

void on_send_server_info_before(gf::settings::sendServerInfo::BeforeEvent& ev) {
    const uintptr_t instance = reinterpret_cast<uintptr_t>(ev.gameServer);
    if (instance && instance != g_instance.load(std::memory_order_relaxed)) {
        g_instance.store(instance, std::memory_order_release);
        logf(KILN_LOG_INFO, "settings: GameServer instance %p (SendServerInfo)", ev.gameServer);
        if (!g_api->on_tick_thread() && !g_hook_thread_warned.exchange(true))
            logf(KILN_LOG_WARN, "settings: SendServerInfo runs on thread %lu, not on the tick thread", GetCurrentThreadId());
    }
    uint8_t before = 0;
    const bool have = instance && L.inst_resend >= 0 && rd(instance + L.inst_resend, before);
    if (have && before != 0 && t_resend_depth < kResendCap) {
        t_resend_stack[t_resend_depth++] = ResendFrame{ev.gameServer, ev.caller()};
    }
}

void on_send_server_info_after(gf::settings::sendServerInfo::AfterEvent& ev) {
    if (t_resend_depth == 0) return;
    const ResendFrame& top = t_resend_stack[t_resend_depth - 1];
    if (top.game_server != ev.gameServer || top.caller != ev.caller()) return;
    --t_resend_depth;
    if (ev.cancelled()) return;
    const uintptr_t instance = reinterpret_cast<uintptr_t>(ev.gameServer);
    uint8_t after = 1;
    if (instance && rd(instance + L.inst_resend, after) && !after) {
        const uint64_t n = g_resends_sent.fetch_add(1) + 1;
        if (g_pending_resend.exchange(false))
            logf(KILN_LOG_INFO, "settings: the game sent the settings block to the players (send #%llu)",
                 static_cast<unsigned long long>(n));
    }
}

// ------------------------------------------------------------------------------------------------ table
KilnResult guard_ready(bool need_tick = true) {
    if (need_tick && !on_tick()) return fail(KILN_ERR_WRONG_THREAD, "kiln.settings: call on the tick thread");
    if (!g_ready.load(std::memory_order_acquire) || !g_block)
        return fail(KILN_ERR_UNAVAILABLE, g_last_init_error.empty() ? "kiln.settings: the live settings are not found yet"
                                                                    : "kiln.settings: " + g_last_init_error);
    return KILN_OK;
}

bool live_value(const Setting& s, KilnSettingValue& out) {
    uint8_t buf[8] = {};
    if (!read(g_block + s.offset, buf, s.width)) return false;
    out = decode(s, buf);
    return true;
}

KilnResult KILN_CALL api_status(KilnSettingsStatus* out) {
    if (!out || out->size < sizeof(KilnSettingsStatus)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->ready = g_ready.load() ? 1 : 0;
    out->resend = L.inst_resend >= 0 ? 1 : 0;
    out->verified = g_verified.load() ? 1 : 0;
    out->count = g_count.load(std::memory_order_acquire);
    out->revision = g_revision.load();
    out->sets = g_sets.load();
    out->resends_requested = g_resends_requested.load();
    out->resends_sent = g_resends_sent.load();
    out->preset = g_preset.load();
    {
        std::lock_guard lock(g_daytime_mutex);
        out->daytime = g_daytime.valid ? 1 : 0;
        out->day_duration_ns = g_daytime.day;
        out->night_duration_ns = g_daytime.night;
        out->time_of_day_ns = g_daytime.tod;
        out->daytime_changes = g_daytime.changes;
    }
    out->config_path = ks(g_config_path);
    return KILN_OK;
}

uint32_t KILN_CALL api_count() { return g_count.load(std::memory_order_acquire); }

KilnResult KILN_CALL api_info(uint32_t index, KilnSettingInfo* out) {
    if (!out || out->size < sizeof(KilnSettingInfo)) return KILN_ERR_INVALID_ARGUMENT;
    if (KilnResult rc = guard_ready(); rc != KILN_OK) return rc;
    if (index >= g_settings.size()) return KILN_ERR_NOT_FOUND;
    const Setting& s = g_settings[index];
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->index = index;
    out->name = ks(s.name);
    out->group = ks(s.group);
    out->effect = ks(s.effect);
    out->kind = s.kind;
    out->offset = s.offset;
    out->option_count = static_cast<uint32_t>(s.options.size());
    out->min = s.min;
    out->max = s.max;
    if (!live_value(s, out->value)) return fail(KILN_ERR_INTERNAL, "settings block unreadable");
    out->initial = decode(s, g_initial.data() + s.offset);
    out->default_value = s.def;
    out->flags = s.flags;
    uint8_t now[8] = {};
    encode(s, out->value, now);
    if (std::memcmp(now, g_initial.data() + s.offset, s.width) != 0) out->flags |= KILN_SETTING_F_CHANGED;
    // outside the game's own range (min..max): a mod set it, or the world holds it through a mod's widened bound (dev.32)
    if ((s.flags & KILN_SETTING_F_RANGE) && outside(s.kind, s.min, s.max, out->value)) out->flags |= KILN_SETTING_F_OUTSIDE;
    return KILN_OK;
}

KilnResult KILN_CALL api_find(KilnStr name, uint32_t* out_index) {
    const uint32_t n = g_count.load(std::memory_order_acquire);
    const std::string want = str(name);
    for (uint32_t i = 0; i < n; ++i)
        if (ieq(g_settings[i].name, want)) {
            if (out_index) *out_index = i;
            return KILN_OK;
        }
    return n ? KILN_ERR_NOT_FOUND : KILN_ERR_UNAVAILABLE;
}

KilnResult KILN_CALL api_option(uint32_t index, uint32_t ordinal, KilnStr* out_name, int64_t* out_value) {
    const uint32_t n = g_count.load(std::memory_order_acquire);
    if (index >= n || ordinal >= g_settings[index].options.size()) return n ? KILN_ERR_NOT_FOUND : KILN_ERR_UNAVAILABLE;
    const Option& o = g_settings[index].options[ordinal];
    if (out_name) *out_name = ks(o.name);
    if (out_value) *out_value = o.value;
    return KILN_OK;
}

KilnResult KILN_CALL api_get(uint32_t index, KilnSettingValue* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    if (KilnResult rc = guard_ready(); rc != KILN_OK) return rc;
    if (index >= g_settings.size()) return KILN_ERR_NOT_FOUND;
    return live_value(g_settings[index], *out) ? KILN_OK : fail(KILN_ERR_INTERNAL, "settings block unreadable");
}

// Writes one field (already validated). Updates the watcher's snapshot so the change is not reported as the game's.
KilnResult write_field(const Setting& s, const KilnSettingValue& v, KilnSettingValue* before, bool& changed) {
    uint8_t old_bytes[8] = {}, new_bytes[8] = {}, check[8] = {};
    if (!read(g_block + s.offset, old_bytes, s.width)) return fail(KILN_ERR_INTERNAL, s.name + ": block unreadable");
    if (before) *before = decode(s, old_bytes);
    encode(s, v, new_bytes);
    changed = std::memcmp(old_bytes, new_bytes, s.width) != 0;
    if (!changed) return KILN_OK;
    if (!write(g_block + s.offset, new_bytes, s.width) || !read(g_block + s.offset, check, s.width) ||
        std::memcmp(check, new_bytes, s.width) != 0) {
        write(g_block + s.offset, old_bytes, s.width);
        return fail(KILN_ERR_INTERNAL, s.name + ": the write did not stick; old value restored");
    }
    std::memcpy(g_last.data() + s.offset, new_bytes, s.width);
    g_sets.fetch_add(1);
    g_revision.fetch_add(1);
    return KILN_OK;
}

void gate_note(KilnOwner owner, const Setting& s, const KilnSettingValue& before, const KilnSettingValue& after, const char* source);

// One setting's write: set() for its caller (noted in the Gate's journal), or the Gate's own write (note false: the Gate
// journals it itself).
KilnResult set_value(KilnOwner owner, uint32_t index, const KilnSettingValue* value, uint32_t flags, KilnSettingValue* out_before,
                     bool note) {
    t_error.clear();
    if (!value) return fail(KILN_ERR_INVALID_ARGUMENT, "no value");
    if (flags & ~(KILN_SETTINGS_SET_NO_RESEND | KILN_SETTINGS_SET_ANY_VALUE)) return fail(KILN_ERR_INVALID_ARGUMENT, "unknown flags");
    if (KilnResult rc = guard_ready(); rc != KILN_OK) return rc;
    if (index >= g_settings.size()) return fail(KILN_ERR_NOT_FOUND, "no setting with index " + std::to_string(index));
    const Setting& s = g_settings[index];
    KilnSettingValue v;
    if (!accept(s, *value, flags, v)) {
        logf(KILN_LOG_INFO, "settings: refused: %s", t_error.c_str());
        return KILN_ERR_INVALID_ARGUMENT;
    }
    KilnSettingValue before{};
    bool changed = false;
    if (KilnResult rc = write_field(s, v, &before, changed); rc != KILN_OK) {
        logf(KILN_LOG_ERROR, "settings: %s", t_error.c_str());
        return rc;
    }
    if (out_before) *out_before = before;
    follow(owner, s, v);  // the mod's widened bound follows its value (no limit, only a report and a layer: dev.32)
    if (!changed) return KILN_OK;
    if (note) gate_note(owner, s, before, v, "Settings.Set");
    const bool resend = !(flags & KILN_SETTINGS_SET_NO_RESEND) && request_resend();
    logf(KILN_LOG_INFO, "settings: %s %s -> %s (owner %llu)%s", s.name.c_str(), show(s, before).c_str(),
         show(s, v).c_str(), static_cast<unsigned long long>(owner),
         resend ? "; resend to players requested" : (flags & KILN_SETTINGS_SET_NO_RESEND) ? "; no resend yet" : "");
    return KILN_OK;
}

KilnResult KILN_CALL api_set(KilnOwner owner, uint32_t index, const KilnSettingValue* value, uint32_t flags,
                             KilnSettingValue* out_before) {
    return set_value(owner, index, value, flags, out_before, true);
}

KilnResult KILN_CALL api_reset(KilnOwner owner, uint32_t index, uint32_t flags) {
    t_error.clear();
    if (KilnResult rc = guard_ready(); rc != KILN_OK) return rc;
    if (index != UINT32_MAX && index >= g_settings.size()) return fail(KILN_ERR_NOT_FOUND, "no such setting");
    size_t n = 0;
    for (uint32_t i = 0; i < g_settings.size(); ++i) {
        if (index != UINT32_MAX && i != index) continue;
        const Setting& s = g_settings[i];
        KilnSettingValue before{};
        bool changed = false;
        if (KilnResult rc = write_field(s, decode(s, g_initial.data() + s.offset), &before, changed); rc != KILN_OK)
            return rc;
        follow(owner, s, decode(s, g_initial.data() + s.offset), /*reset=*/true);
        if (changed) {
            ++n;
            gate_note(owner, s, before, decode(s, g_initial.data() + s.offset), "Settings.Reset");
            logf(KILN_LOG_INFO, "settings: %s %s -> %s (reset to the world's own value, owner %llu)", s.name.c_str(),
                 show(s, before).c_str(), show(s, decode(s, g_initial.data() + s.offset)).c_str(),
                 static_cast<unsigned long long>(owner));
        }
    }
    if (n && !(flags & KILN_SETTINGS_SET_NO_RESEND)) request_resend();
    return KILN_OK;
}

KilnResult KILN_CALL api_resend() {
    if (KilnResult rc = guard_ready(); rc != KILN_OK) return rc;
    if (!request_resend()) return fail(KILN_ERR_UNAVAILABLE, "the game's send flag is not known on this build");
    logf(KILN_LOG_INFO, "settings: resend to players requested");
    return KILN_OK;
}

// ---- the Gate's worldState part: settings.<name> (lane G9) ----
// Bound by the shipped catalog's names (kKnown: the services may attach before the live block is read); at a call the
// name is looked up in the live catalog. Values: a factor is a float, a bool true/false, an option or a whole number an int,
// a duration seconds (the game's nanoseconds).
std::atomic<const KilnWorldStateApi*> g_ws{nullptr};
std::vector<uint32_t> g_ws_field;  // kKnown index -> the hub's field index + 1 (set once at attach)

KilnContentValue to_gate(const Setting& s, const KilnSettingValue& v) {
    KilnContentValue c{};
    switch (s.kind) {
        case KILN_SETTING_FLOAT:  // a float32 factor: its shortest decimal, so a hold of 1.7 reads back 1.7
            c.type = KILN_CV_FLOAT, c.f = kiln_worldstate_float_value(static_cast<float>(v.number)), c.i = float_integer(c.f);
            break;
        case KILN_SETTING_BOOL: c.type = KILN_CV_BOOL, c.i = v.integer ? 1 : 0, c.f = static_cast<double>(c.i); break;
        case KILN_SETTING_DURATION: c.type = KILN_CV_FLOAT, c.f = static_cast<double>(v.integer) / 1e9, c.i = v.integer / 1000000000; break;
        default: c.type = KILN_CV_INT, c.i = v.integer, c.f = static_cast<double>(v.integer); break;
    }
    return c;
}
bool from_gate(const Setting& s, const KilnContentValue& c, KilnSettingValue* out) {
    const double d = c.type == KILN_CV_FLOAT || c.type == KILN_CV_TIME ? c.f : static_cast<double>(c.i);
    *out = KilnSettingValue{};
    out->kind = s.kind;
    if (!std::isfinite(d)) return false;
    if (s.kind == KILN_SETTING_FLOAT) {
        out->number = d;
        out->integer = float_integer(d);
    } else if (s.kind == KILN_SETTING_DURATION) {
        if (std::fabs(d) > 9.2e9) return false;
        out->integer = std::llround(d * 1e9);
        out->number = static_cast<double>(out->integer);
    } else {
        out->integer = c.type == KILN_CV_FLOAT || c.type == KILN_CV_TIME ? std::llround(d) : c.i;
        out->number = static_cast<double>(out->integer);
    }
    return true;
}
// the live setting of a known index (kKnown order), or -1 when the block is not read yet / the build lacks it
int live_index(uint32_t known) {
    const kset::Known* k = kset::known_at(known);
    if (!k || !g_ready.load()) return -1;
    for (uint32_t i = 0; i < g_settings.size(); ++i)
        if (ieq(g_settings[i].name, k->name)) return static_cast<int>(i);
    return -1;
}
uint32_t field_of(const Setting& s) {
    if (!g_ws.load()) return 0;
    for (uint32_t i = 0; i < kset::known_count() && i < g_ws_field.size(); ++i)
        if (ieq(kset::known_at(i)->name, s.name)) return g_ws_field[i];
    return 0;
}
void gate_note(KilnOwner owner, const Setting& s, const KilnSettingValue& before, const KilnSettingValue& after, const char* source) {
    const KilnWorldStateApi* ws = g_ws.load();
    const uint32_t f = field_of(s);
    if (!ws || !f) return;
    const KilnContentValue b = to_gate(s, before), a = to_gate(s, after);
    ws->note(owner ? owner : g_owner, f, &b, &a, KILN_GATE_ONCE, KilnStr{source, std::strlen(source)});
}
void gate_foreign(const Setting& s, const KilnSettingValue& now) {
    const KilnWorldStateApi* ws = g_ws.load();
    const uint32_t f = field_of(s);
    if (!ws || !f) return;
    const KilnContentValue v = to_gate(s, now);
    ws->foreign(f, &v, KilnStr{"game", 4});
}

KilnResult KILN_CALL part_bind(void*, KilnStr f, uint32_t* id) {
    const std::string n(f.ptr, f.len);
    if (n.rfind("settings.", 0) != 0) return KILN_ERR_NOT_FOUND;
    const kset::Known* k = kset::known(n.c_str() + 9);
    if (!k) return KILN_ERR_NOT_FOUND;
    for (uint32_t i = 0; i < kset::known_count(); ++i)
        if (kset::known_at(i) == k) return *id = i, KILN_OK;
    return KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL part_read(void*, uint32_t id, KilnContentValue* out) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    const int i = live_index(id);
    if (i < 0) return KILN_ERR_UNAVAILABLE;
    KilnSettingValue v{};
    if (!live_value(g_settings[static_cast<size_t>(i)], v)) return KILN_ERR_UNAVAILABLE;
    *out = to_gate(g_settings[static_cast<size_t>(i)], v);
    return KILN_OK;
}
KilnResult KILN_CALL part_write(void*, uint32_t id, const KilnGateBindWrite* w, KilnGateResult* out) {
    auto refuse = [out](const std::string& why) {
        out->outcome = KILN_GATE_REFUSED;
        std::snprintf(out->reason, sizeof out->reason, "%s", why.c_str());
        return KILN_OK;
    };
    if (w->bind == KILN_GATE_BIND_ARM || w->bind == KILN_GATE_BIND_DISARM)
        return refuse("gate:read_only: the settings are held at the step (cadence step), not inline");
    const int i = live_index(id);
    if (i < 0) return refuse("gate:unmapped: the settings block is not read yet (the server's first world step), or this build lacks the setting");
    const Setting& s = g_settings[static_cast<size_t>(i)];
    KilnSettingValue v{};
    if (!from_gate(s, w->value, &v)) return refuse("gate:not_exact: " + s.name + " cannot hold that value");
    KilnSettingValue before{};
    const KilnResult rc = set_value(w->owner, static_cast<uint32_t>(i), &v, 0, &before, false);
    if (rc != KILN_OK) return refuse((rc == KILN_ERR_INVALID_ARGUMENT ? "gate:range: " : "gate:refused: ") + t_error);
    // G5b (review of G9): a removal puts the value back with no owner, so follow() cannot drop the removed mod's widened bound
    // of this setting: the Gate names that mod in source, and its widening goes with its value
    if (w->bind == KILN_GATE_BIND_REVERT && w->source.ptr && w->source.len) drop_removed(std::string(w->source.ptr, w->source.len), s);
    KilnSettingValue now{};
    out->outcome = KILN_GATE_APPLIED;
    out->after = live_value(s, now) ? to_gate(s, now) : w->value;
    return KILN_OK;
}

// kiln-time.dll publishes the hub and may load after kiln-settings: tried at start, on_ready (before CLR and step-1
// world load restore), world start, and every 64th Pre until it is there.
void attach_world_state() {
    if (g_ws.load()) return;
    const auto* ws = static_cast<const KilnWorldStateApi*>(
        g_api->service(KilnStr{KILN_WORLDSTATE_INTERNAL_SERVICE, sizeof(KILN_WORLDSTATE_INTERNAL_SERVICE) - 1},
                       KILN_WORLDSTATE_INTERNAL_VERSION));
    if (!ws || ws->header.size < sizeof(KilnWorldStateApi) || ws->part_size != sizeof(KilnWorldStatePart)) return;
    static const KilnWorldStatePart part = {sizeof(KilnWorldStatePart), 0, {"settings.", 9}, {"kiln.settings", 13}, nullptr,
                                            &part_bind, &part_read, &part_write, nullptr};
    std::vector<uint32_t> fields(kset::known_count(), 0);
    for (uint32_t i = 0; i < kset::known_count(); ++i) {
        const std::string n = std::string("settings.") + kset::known_at(i)->name;
        fields[i] = ws->field(KilnStr{n.data(), n.size()});
    }
    g_ws_field = std::move(fields);
    KilnHandle h = 0;
    if (ws->attach(g_owner, &part, &h) != KILN_OK) {
        logf(KILN_LOG_WARN, "settings: the Gate's worldState hub did not take the settings");
        return;
    }
    g_ws.store(ws);
    logf(KILN_LOG_INFO, "settings: worldState.settings.* is served by kiln.settings (the Gate)");
}


// ---- save() on a client-hosted world (world_save.h) ----
struct WorldJob {
    kset::world::Target target;
    std::vector<uint8_t> image;
    size_t count = 0;
    uint64_t epoch = 0;
    uint64_t seq = 0;
    unsigned tries = 0;
    std::string record;  // what the main thread's store said
};

void log_world_job(const WorldJob* job, bool ok, const std::string& msg) {
    logf(ok ? KILN_LOG_INFO : KILN_LOG_ERROR, "settings: save: the world '%s' (slot 0x%04x): %zu settings: %s",
         job->target.name.c_str(), static_cast<unsigned>(job->target.slot), job->count, msg.c_str());
}

// On the tick thread (posted to the server world after the record was stored): the running world's copy, from which the
// world's own saves write the slot. Those saves are committed on this thread (the server's save state machine, on a
// hosted client the GameServer thread), so while the save thread's world flag is 0 here no save can start before the
// copy is written; while it is 1 the job waits for a later step.
void KILN_CALL world_copy_task(void* user) {
    WorldJob* job = static_cast<WorldJob*>(user);
    bool ok = false, retry = false;
    std::string msg;
    if (job->seq != g_world_seq.load(std::memory_order_acquire))
        ok = true, msg = "a later Save() writes the running world's copy";
    else if (job->epoch != g_world_epoch.load(std::memory_order_acquire))
        msg = "the world closed before the running world's copy took them: its last save had the old values";
    else
        ok = kset::world::store_running(WL, kWorldMem, job->target, job->image, retry, msg);
    if (!ok && retry) {
        if (++job->tries < kWorldStoreTries &&
            g_api->post_world(g_owner, KILN_WORLD_SERVER, &world_copy_task, job) == KILN_OK)
            return;
        msg += " (still after " + std::to_string(job->tries) + " steps): its next save writes the old values back; Save() again";
    }
    log_world_job(job, ok, job->record + "; " + msg);
    delete job;
}

// On the game's main thread (posted to the client world, which steps there): the game's own store puts the values into
// the world's save slot record, where its world settings menu and the next start read them, and marks the record for
// its save system, which writes the slot at its next update; then the tick thread writes the running world's copy.
void KILN_CALL world_store_task(void* user) {
    WorldJob* job = static_cast<WorldJob*>(user);
    if (job->seq != g_world_seq.load(std::memory_order_acquire)) {
        delete job;  // a later save() holds every value and stores them itself
        return;
    }
    bool direct = false;
    std::string msg;
    const bool ok =
        job->epoch == g_world_epoch.load(std::memory_order_acquire)
            ? kset::world::store(WL, kWorldMem, g_world_store, &kset::call_world_store, job->target, job->image, direct,
                                 msg)
            : (msg = "the world closed before the game's main thread took the values; nothing written", false);
    if (ok && direct && !g_world_direct_warned.exchange(true))
        logf(KILN_LOG_WARN, "settings: save: the game's own world settings store (settings/WorldSettingsStore) is not "
                            "known on this game build; Kiln wrote the world's save slot record itself (the same three "
                            "fields: settings, preset, the changed mark)");
    if (ok) {
        job->record = std::move(msg);
        if (g_api->post_world(g_owner, KILN_WORLD_SERVER, &world_copy_task, job) == KILN_OK) return;
        msg = job->record + "; the server world's thread cannot be reached, so the running world's copy keeps the old "
                            "values and its next save writes them back; Save() again";
        log_world_job(job, false, msg);
        delete job;
        return;
    }
    log_world_job(job, false, msg);
    delete job;
}

KilnResult save_world(char* out_msg, size_t capacity, size_t* out_len) {
    using namespace kset::world;
    Gate g;
    g.hosting = g_api->world(KILN_WORLD_SERVER) != 0;
    g.in_world = g_api->world(KILN_WORLD_CLIENT) != 0;
    g.ready = g_ready.load(std::memory_order_acquire);
    g.feature = g_world_save;
    std::string why;
    if (KilnResult rc = gate(g, "kiln.settings: the live settings are not found yet", why); rc != KILN_OK)
        return fail(rc, why);
    if (!on_tick()) return fail(KILN_ERR_WRONG_THREAD, "kiln.settings: call on the tick thread");
    if (KilnResult rc = guard_ready(); rc != KILN_OK) return rc;  // the tick thread's own view (block, instance)
    if (!g_live_instance) return fail(KILN_ERR_UNAVAILABLE, "kiln.settings: the live settings are not found yet");
    Target t;
    if (!find(WL, kWorldMem, g_live_instance, t, why)) return fail(KILN_ERR_UNAVAILABLE, "client-hosted world: " + why);
    std::vector<uint8_t> live, now;
    if (!read_block(live)) return fail(KILN_ERR_INTERNAL, "settings block unreadable");
    if (!read_settings(WL, kWorldMem, t.record, now)) return fail(KILN_ERR_INTERNAL, "the world's save slot record is unreadable");
    std::vector<Span> all, held;
    std::vector<std::string> refused, outside;
    for (const Setting& s : g_settings) all.push_back({s.name, s.offset, s.width});
    split(WL, all, held, refused);
    if (held.empty()) return fail(KILN_ERR_UNAVAILABLE, "client-hosted world: the world's own settings hold none of the settings");
    std::vector<uint8_t> image = merge(WL, now, live, held);
    if (image.empty())
        return fail(KILN_ERR_UNAVAILABLE, "client-hosted world: the live block (" + std::to_string(live.size()) +
                                              " bytes) does not fit the world's record (" +
                                              std::to_string(WL.settings_size) + " bytes)");
    const size_t changes = changed(now, image, held).size();
    for (const Setting& s : g_settings) {
        if (!(s.flags & KILN_SETTING_F_RANGE)) continue;
        const KilnSettingValue v = decode(s, live.data() + s.offset);
        const double x = s.kind == KILN_SETTING_FLOAT ? v.number : static_cast<double>(v.integer);
        if (x < s.min - 1e-6 || x > s.max + 1e-6) outside.push_back(s.name + " " + show(s, v));
    }
    WorldJob* job = new WorldJob{t, std::move(image), held.size(), g_world_epoch.load(std::memory_order_acquire),
                                 g_world_seq.fetch_add(1, std::memory_order_acq_rel) + 1};
    if (KilnResult rc = g_api->post_world(g_owner, KILN_WORLD_CLIENT, &world_store_task, job); rc != KILN_OK) {
        delete job;
        return fail(KILN_ERR_UNAVAILABLE, "client-hosted world: the game's main thread cannot be reached (error " +
                                              std::to_string(rc) + "); nothing written");
    }
    const std::string msg = kset::world::message(t, held.size(), changes, refused, outside);
    logf(KILN_LOG_INFO, "settings: save: %s", msg.c_str());
    copy_out(msg, out_msg, capacity, out_len);  // a truncated message does not undo the save
    return KILN_OK;
}

KilnResult KILN_CALL api_save(uint32_t flags, char* message, size_t capacity, size_t* out_len) {
    t_error.clear();
    if (flags) return fail(KILN_ERR_INVALID_ARGUMENT, "unknown flags");
    if (g_client) return save_world(message, capacity, out_len);
    if (KilnResult rc = guard_ready(); rc != KILN_OK) return rc;
    if (g_config_wpath.empty()) return fail(KILN_ERR_UNAVAILABLE, "the server folder is unknown");
    std::vector<std::pair<std::string, Json>> values;
    for (const Setting& s : g_settings) {
        KilnSettingValue v;
        if (!live_value(s, v)) return fail(KILN_ERR_INTERNAL, "settings block unreadable");
        Json j;
        switch (s.kind) {
            case KILN_SETTING_BOOL: j = v.integer != 0; break;
            case KILN_SETTING_FLOAT: {
                const double r = std::round(v.number * 1e6) / 1e6;  // float32 -> the decimal it was set from
                if (r == std::floor(r) && std::fabs(r) < 1e15) j = static_cast<int64_t>(r);
                else j = r;
                break;
            }
            case KILN_SETTING_ENUM: {
                const Option* o = option_of(s, v.integer);
                if (o) j = o->name;
                else j = v.integer;
                break;
            }
            default: j = v.integer;
        }
        values.emplace_back(s.name, std::move(j));
    }
    std::string msg;
    const bool ok = save_config(g_config_wpath, values, msg);
    logf(ok ? KILN_LOG_INFO : KILN_LOG_ERROR, "settings: save: %s", msg.c_str());
    copy_out(msg, message, capacity, out_len);  // a truncated message does not undo the save
    if (!ok) return fail(KILN_ERR_INTERNAL, msg);
    return KILN_OK;
}

KilnResult KILN_CALL api_last_error(char* buffer, size_t capacity, size_t* out_len) {
    return copy_out(t_error, buffer, capacity, out_len);
}

const KilnSettingsApi kTable = {
    {sizeof(KilnSettingsApi), KILN_SETTINGS_VERSION},
    &api_status, &api_count, &api_info, &api_find, &api_option, &api_get, &api_set, &api_reset, &api_resend,
    &api_save, &api_last_error,
};

// ------------------------------------------------------------------------------------------------ boot
bool constant(const char* name, int64_t& out) {
    return g_api->constant(KilnStr{name, std::strlen(name)}, &out) == KILN_OK;
}
bool feature(const char* name) { return g_api->feature(KilnStr{name, std::strlen(name)}); }

bool load_layout() {
    bool ok = constant("settings/instance.settings", L.inst_settings);
    const char* names[] = {"settings/type.hash", "settings/type.qname", "settings/type.inner", "settings/type.size",
                           "settings/type.count", "settings/type.kind", "settings/type.fields",
                           "settings/type.enum_values", "settings/field.stride", "settings/field.type",
                           "settings/field.offset", "settings/enum.stride", "settings/enum.value"};
    int64_t* slots[] = {&L.type_hash, &L.type_qname, &L.type_inner, &L.type_size, &L.type_count, &L.type_kind,
                        &L.type_fields, &L.type_enum_values, &L.field_stride, &L.field_type, &L.field_offset,
                        &L.enum_stride, &L.enum_value};
    for (size_t i = 0; i < sizeof names / sizeof names[0]; ++i) ok = constant(names[i], *slots[i]) && ok;
    if (!ok) return false;
    if (!feature("settings.resend") || !constant("settings/instance.resend", L.inst_resend)) L.inst_resend = -1;
    if (!constant("settings/instance.preset", L.inst_preset)) L.inst_preset = -1;
    if (!feature("settings.world") || !constant("settings/instance.world", L.inst_world)) L.inst_world = -1;
    L.daytime = feature("settings.daytime") && constant("settings/daytime.day", L.dt_day) &&
                constant("settings/daytime.night", L.dt_night) && constant("settings/daytime.changes", L.dt_changes) &&
                constant("settings/daytime.tod", L.dt_tod);
    return true;
}

// save() on a client-hosted world: the world's save slot record (sigdb/symbols/client.d/settings.json).
void load_world_layout() {
    if (!g_client || !feature("settings.world_save")) return;
    struct {
        const char* name;
        int64_t* slot;
    } const names[] = {
        {"settings/instance.save2", &WL.inst_save2},          {"settings/instance.slot", &WL.inst_slot},
        {"settings/save2.world_slot", &WL.s2_world_slot},     {"settings/save2.world_slot_set", &WL.s2_world_slot_set},
        {"settings/save2.slots", &WL.s2_slots},               {"settings/save2.storage_stride", &WL.s2_storage_stride},
        {"settings/save2.slot_count", &WL.slot_count},        {"settings/save2.storage_count", &WL.storage_count},
        {"settings/slot.stride", &WL.slot_stride},            {"settings/slot.name", &WL.slot_name},
        {"settings/slot.preset", &WL.slot_preset},            {"settings/slot.settings", &WL.slot_settings},
        {"settings/slot.settings_size", &WL.settings_size},   {"settings/slot.dirty", &WL.slot_dirty},
        {"settings/slot.loaded_min", &WL.slot_loaded_min},    {"settings/slot.loaded_max", &WL.slot_loaded_max},
        {"settings/preset.custom", &WL.preset_custom},
        {"settings/save2.loaded_slot", &WL.s2_loaded_slot},   {"settings/save2.loaded_preset", &WL.s2_loaded_preset},
        {"settings/save2.loaded_settings", &WL.s2_loaded_settings}, {"settings/save2.world_job", &WL.s2_world_job},
    };
    bool ok = true;
    for (const auto& n : names) ok = constant(n.name, *n.slot) && ok;
    g_world_save = ok && WL.complete();
    if (!g_world_save) {
        WL = kset::world::Layout{};
        return;
    }
    g_world_store = gf::settings::worldSettingsStore::address();
}

void init_paths() {
    char buf[1024];
    size_t n = 0;
    // kiln/state/settings-bounds.json (client and server: a client-hosted world keeps its settings in its save, read at start too)
    if (g_api->path(KILN_PATH_STATE, buf, sizeof buf, &n) == KILN_OK && n > 0 && n < sizeof buf) {
        std::string state(buf, n);
        if (state.back() != '\\' && state.back() != '/') state += '\\';
        state += "settings-bounds.json";
        const int w = MultiByteToWideChar(CP_UTF8, 0, state.data(), static_cast<int>(state.size()), nullptr, 0);
        g_store_wpath.assign(static_cast<size_t>(w), L'\0');
        MultiByteToWideChar(CP_UTF8, 0, state.data(), static_cast<int>(state.size()), g_store_wpath.data(), w);
    }
    n = 0;
    if (g_client) return;  // a client-hosted world has no server config file
    if (g_api->path(KILN_PATH_GAME, buf, sizeof buf, &n) != KILN_OK || n == 0 || n >= sizeof buf) return;
    g_config_path.assign(buf, n);
    if (g_config_path.back() != '\\' && g_config_path.back() != '/') g_config_path += '\\';
    g_config_path += "enshrouded_server.json";
    const int w = MultiByteToWideChar(CP_UTF8, 0, g_config_path.data(), static_cast<int>(g_config_path.size()), nullptr, 0);
    g_config_wpath.assign(static_cast<size_t>(w), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, g_config_path.data(), static_cast<int>(g_config_path.size()), g_config_wpath.data(), w);
}

void KILN_CALL on_ready(void*) { attach_world_state(); }

}  // namespace

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    if (api->abi_version != KILN_ABI_VERSION || api->size < sizeof(KilnApi)) return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    gf::bind_from(api);
    kset::set_owner(owner);
    info->id = KilnStr{KILN_SETTINGS_SERVICE, sizeof(KILN_SETTINGS_SERVICE) - 1};
    info->version = KilnStr{"1", 1};
    if (info->size >= offsetof(KilnPluginInfo, on_ready) + sizeof(info->on_ready)) info->on_ready = &on_ready;
    g_image = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
    const uintptr_t send = gf::settings::sendServerInfo::address();
    if (!feature("settings.live") || !send || !gf::content::typeByHash::is_resolved() || !load_layout()) {
        logf(KILN_LOG_WARN, "settings: unavailable on this game build (sigdb feature settings.live is off)");
        return KILN_ERR_UNAVAILABLE;
    }
    g_client = api->side() == KILN_SIDE_CLIENT;
    init_paths();
    load_store();  // before the game starts, never in set, reset or a Gate turn
    if (info->size >= offsetof(KilnPluginInfo, on_unload) + sizeof(info->on_unload)) info->on_unload = &on_unload;
    load_world_layout();
    // Subscribe after before before so an in-flight call can never push an unmatched resend frame.
    auto sub_after = gf::settings::sendServerInfo::after(owner, &on_send_server_info_after, 0, 0, "settings.sendServerInfo");
    auto sub_before =
        sub_after ? gf::settings::sendServerInfo::before(owner, &on_send_server_info_before, 0, 0, "settings.sendServerInfo")
                  : gf::Subscription{};
    if (!sub_after || !sub_before) {
        logf(KILN_LOG_ERROR, "settings: hooking SendServerInfo at %p failed (%d %d); unavailable", reinterpret_cast<void*>(send),
             sub_before.status(), sub_after.status());
        return KILN_ERR_UNAVAILABLE;
    }
    sub_after.detach();
    sub_before.detach();
    KilnHandle h = 0;
    api->subscribe_world(owner, &on_world, nullptr, &h);
    if (KilnResult rc = api->subscribe_tick(owner, KILN_TICK_PRE, &on_pre, nullptr, &h); rc != KILN_OK) return rc;
    char flag[32] = "unknown";
    if (L.inst_resend >= 0) std::snprintf(flag, sizeof flag, "instance+0x%llx", static_cast<unsigned long long>(L.inst_resend));
    logf(KILN_LOG_INFO,
         "settings: SendServerInfo hooked (rva 0x%llx); block at instance+0x%llx, send flag %s, world check %s, "
         "day/night probe %s; config %s",
         static_cast<unsigned long long>(send - g_image), static_cast<unsigned long long>(L.inst_settings), flag,
         L.inst_world >= 0 && feature("singletons") ? "on" : "off", L.daytime ? "on" : "off",
         g_client ? (!g_world_save ? "none (client-hosted world; save() off: sigdb feature settings.world_save is off)"
                     : g_world_store ? "the hosted world's own settings (its save slot record, through the game's store)"
                                     : "the hosted world's own settings (its save slot record; the game's store not found: "
                                       "Kiln writes the record itself)")
                  : (g_config_path.empty() ? "?" : g_config_path.c_str()));
    const KilnResult rc = api->register_service(owner, KilnStr{KILN_SETTINGS_SERVICE, sizeof(KILN_SETTINGS_SERVICE) - 1}, &kTable);
    attach_world_state();  // if kiln-time.dll is up already; else at the first Pres
    return rc;
}
