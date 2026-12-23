// SPDX-License-Identifier: MIT
// kiln.content: the template room over the running game (gamedata_template_room.h; 0.2.0-dev.33.29): the sigdb values, the
// player's switch, how many templates a world is going to be asked for, the capability row gamedata.template_room, what
// kiln.log is told, and the need kept for the next start (kiln/data/content/template-room.json).
// gate: binder definitions (reads the holder's storage pointer, the table's header and the templates' GUIDs through guarded reads and writes the table's data, capacity and GUID map limit; the hooks are gamedata_span_arena.cpp's)
#include <windows.h>

#include <algorithm>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <map>
#include <mutex>
#include <set>
#include <string>
#include <utility>
#include <vector>

#include "gamedata.h"
#include "gamedata_template_room.h"
#include "refs.h"
#include "services/kiln_assets.h"
#include "services/kiln_caps.h"

namespace kc::gd::template_room {
namespace {

namespace fs = std::filesystem;
using json = nlohmann::json;

constexpr char kRow[] = "gamedata.template_room";
constexpr char kRowText[] = "a world gets a template table of 16384 places when mods need more than the game's holds";
constexpr char kFeature[] = "gamedata.template_table_layout";
constexpr char kTemplateType[] = "keen::ecs::TemplateResource";

struct State {
    Manager* manager = nullptr;  // only with the layout verified and the hooks in; lives as long as the process
    Layout layout{};
    std::string off;  // why the larger table may not be used; empty: it may
    uint32_t off_reason = KILN_CAP_REASON_NONE;

    std::mutex mu;  // what is below
    std::map<uintptr_t, std::string> refused;  // storage -> why that world did not get the larger table although nothing was off
    bool row_faulted = false;                  // the capability row says so
    uint64_t game = 0;     // the game's own templates, as the last count found them (0: not counted)
    uint64_t others = 0;   // new templates served by somebody else than a definition
    uint64_t need_mods = 0;  // the most mod templates this process was asked for
    uint64_t written = UINT64_MAX;
    std::set<uintptr_t> told_full;
    std::map<std::string, uint64_t> held;  // mod -> clones not served, since the last line
    std::string held_why;                  // what the last refusal of a full table added
};
State& state() {
    static auto* s = new State;  // the hooks outlive static destruction
    return *s;
}

KilnStr ks(const char* s) { return {s, std::strlen(s)}; }

// ---- the player's switch and the need kept for the next start -------------------------------------------------------------
std::string folder(int kind) {
    char b[1024];
    size_t n = 0;
    if (!g_api->path || g_api->path(kind, b, sizeof b, &n) != KILN_OK || !n || n >= sizeof b) return {};
    return std::string(b, n);
}

fs::path utf8(const std::string& s) { return fs::path(std::u8string(s.begin(), s.end())); }

bool read_text_file(const std::string& path, std::string* out) {
    std::ifstream f(utf8(path), std::ios::binary);
    if (!f) return false;
    out->assign(std::istreambuf_iterator<char>(f), std::istreambuf_iterator<char>());
    return true;
}

// kiln/config/content.json {"expandedRoom": false}. Missing or broken: on, and a broken file says so.
bool read_switch() {
    const std::string dir = folder(KILN_PATH_CONFIG);
    std::string text;
    if (dir.empty() || !read_text_file(dir + "\\content.json", &text)) return true;
    const json j = json::parse(text, nullptr, false, true);
    if (j.is_discarded() || !j.is_object()) {
        LOGW("gamedata: kiln/config/content.json is not valid JSON: using the defaults");
        return true;
    }
    const auto it = j.find("expandedRoom");
    return it == j.end() || !it->is_boolean() || it->get<bool>();
}

std::string record_path() {
    const std::string dir = data_dir();
    return dir.empty() ? std::string() : dir + "\\content\\template-room.json";
}

std::string mods_fingerprint() {
    std::vector<std::string> names;
    for (const fs::path& dir : mod_folder_list())
        names.push_back(lower(reinterpret_cast<const char*>(dir.filename().u8string().c_str())));
    std::sort(names.begin(), names.end());
    std::string all;
    for (const std::string& n : names) all += n + "\n";
    return std::to_string(fnv1a(all));
}

// Missing or damaged: no record.
Kept read_kept() {
    const std::string path = record_path();
    std::string text;
    if (path.empty() || !read_text_file(path, &text)) return {};
    const json j = json::parse(text, nullptr, false);
    if (!j.is_object() || !j.contains("mods") || !j["mods"].is_string() || !j.contains("templates") || !j["templates"].is_number_unsigned())
        return {};
    return {j["mods"].get<std::string>(), std::min<uint64_t>(j["templates"].get<uint64_t>(), kPlaces)};
}

// See keep() in the header: a start whose mods fit makes no record, and one that changes nothing writes nothing.
void keep_need(uint64_t mods, uint64_t game, uint64_t places) {
    const std::string path = record_path();
    if (path.empty()) return;
    Kept kept = read_kept();
    if (!keep(&kept, mods_fingerprint(), mods, game && places > game ? places - game : 0)) return;
    const std::string text = json{{"format", 1}, {"mods", kept.mods}, {"templates", kept.templates}}.dump() + "\n";
    std::error_code ec;
    fs::create_directories(utf8(path).parent_path(), ec);
    const fs::path tmp = utf8(path + ".tmp");
    {
        std::ofstream f(tmp, std::ios::binary | std::ios::trunc);
        if (!f || !(f << text)) return;
    }
    fs::rename(tmp, utf8(path), ec);
}

// ---- how many templates a world is asked for ------------------------------------------------------------------------------
struct Need {
    uint64_t templates = 0;  // the game's and the mods'; 0: not known
    uint64_t game = 0, mods = 0;
    bool from_last_start = false;  // the mods' number is the last start's: this one's definitions are not all there yet
};

// The game's own templates, and those kiln.assets serves beside them: what the game's loop registers into every world. Then
// the definitions Kiln will still add (no resource yet). A mod that defines later is known from the last start's record,
// also when a mod was added, removed or renamed since: the others still need their places, and keep_need() corrects it.
Need count_need() {
    Need out;
    const KilnAssetsApi* A = assets_api();
    if (!A || !A->resource_list || !A->resource_is_new) return out;
    const uint32_t type = fnv1a(std::string(kTemplateType));
    size_t n = 0;
    const KilnResult counted = A->resource_list(type, nullptr, 0, &n);
    if ((counted != KILN_OK && counted != KILN_ERR_BUFFER_TOO_SMALL) || !n || n > (size_t{1} << 20)) return out;
    std::vector<KilnAssetKey> keys(n + 64);
    if (A->resource_list(type, keys.data(), keys.size(), &n) != KILN_OK || n > keys.size()) return out;
    uint64_t listed = 0, added = 0;
    for (size_t i = 0; i < n; ++i) {
        if (keys[i].part != 0) continue;
        ++listed;
        added += A->resource_is_new(&keys[i]) != 0 ? 1 : 0;
    }
    size_t built = 0;
    const size_t defs = clones_template_defs(&built);
    out.game = listed - added;
    out.mods = added + (defs - built);
    const uint64_t last = read_kept().templates;
    if (last > out.mods) out.mods = last, out.from_last_start = true;
    out.templates = out.game + out.mods;
    {
        State& s = state();
        std::lock_guard lock(s.mu);
        s.game = out.game;
        s.others = added > built ? added - built : 0;
    }
    return out;
}

// ---- the capability row ---------------------------------------------------------------------------------------------------
void report(uint32_t reason, const std::string& text) {
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(ks(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(caps->report) || !caps->report) return;
    caps->report(g_owner, ks(kRow), reason == KILN_CAP_REASON_NONE ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE, reason,
                 KilnStr{text.data(), text.size()});
}

// Places the game's own table leaves mods; the game's count as measured, else not said.
std::string left_of_table(uint64_t game, uint64_t places) {
    return game && places > game ? std::to_string(places - game) + " for mods" : std::to_string(places) + " places in all";
}

// ---- the hooks (gamedata_span_arena.cpp) ------------------------------------------------------------------------------------
void decide(uintptr_t storage) {
    State& s = state();
    const Need need = count_need();
    if (!need.templates) {  // the game's table then; a full one is still caught before the game reads address 0
        std::lock_guard lock(s.mu);
        s.refused[storage] = "the templates could not be counted";
        return;
    }
    const Outcome o = s.manager->first_template(storage, need.templates, s.off);
    const uint64_t own = static_cast<uint64_t>(s.layout.inline_cap);
    const bool fault = o.decision == Decision::Refused && s.off.empty();
    bool works_again = false;  // the row told of a world that is gone
    {
        std::lock_guard lock(s.mu);
        if (fault) s.refused[storage] = o.why, s.row_faulted = true;
        else s.refused.erase(storage);
        if (o.decision == Decision::Larger && s.refused.empty()) works_again = std::exchange(s.row_faulted, false);
    }
    if (fault) report(KILN_CAP_REASON_FAULTED, o.why);
    if (works_again) report(KILN_CAP_REASON_NONE, kRowText);
    if (o.decision == Decision::Larger) {
        LOGI("gamedata: the world's template table holds %llu (%llu without Kiln): %llu the game's, %llu for mods (mods need %llu%s)",
             static_cast<unsigned long long>(kPlaces), static_cast<unsigned long long>(own),
             static_cast<unsigned long long>(need.game), static_cast<unsigned long long>(kPlaces - std::min(need.game, kPlaces)),
             static_cast<unsigned long long>(need.mods), need.from_last_start ? ", as at the last start" : "");
    } else if (o.decision == Decision::Refused) {
        LOGW("gamedata: the larger template table is off: %s; mods need %llu places for templates, the game's table holds %llu (%s)",
             o.why.c_str(), static_cast<unsigned long long>(need.mods), static_cast<unsigned long long>(own),
             left_of_table(need.game, own).c_str());
    }
}

// What the refusal of a full table adds: why it is not the larger one, and what to do where that helps.
std::string full_reason(uintptr_t storage) {
    State& s = state();
    std::string why = s.off;
    if (why.empty()) {
        std::lock_guard lock(s.mu);
        if (const auto it = s.refused.find(storage); it != s.refused.end()) why = it->second;
    }
    if (!why.empty()) return "; the larger table is off: " + why;
    if (s.manager && !s.manager->larger(storage))
        return "; this world was made before Kiln knew of every mod template: load it again (a server: start it again) for the larger table";
    return {};
}

bool on_before_register(uintptr_t holder, uintptr_t guid_ptr) {
    State& s = state();
    Manager* m = s.manager;
    if (!m || !holder) return false;
    uintptr_t storage = 0;
    uint64_t count = 0, cap = 0;
    if (!rdv(holder, storage) || !storage) return false;
    const uintptr_t table = storage + static_cast<uintptr_t>(s.layout.tmpl_array);
    if (!rdv(table + static_cast<uintptr_t>(s.layout.count), count)) return false;
    if (count == 0) {  // once per world, before its first template
        try {
            decide(storage);
        } catch (...) {  // no memory for the count: the game's table, and both hooks stay in
        }
    }
    if (!rdv(table + static_cast<uintptr_t>(s.layout.cap), cap) || !cap || count < cap) return false;
    Guid guid;
    if (!guid_ptr || !rd(guid_ptr, guid.data(), guid.size()) || !m->full_for(storage, guid)) return false;
    bool tell = false;
    {
        std::lock_guard lock(s.mu);
        tell = s.told_full.insert(storage).second;
    }
    if (tell)
        // the game's own come first in the list its loop walks (kiln.assets appends): what is past the table is mods'
        LOGW("gamedata: the world's template table is full (%llu of %llu): the mod templates past it are left out, the first %s%s",
             static_cast<unsigned long long>(count), static_cast<unsigned long long>(cap), guid_text(guid.data()).c_str(),
             full_reason(storage).c_str());
    return true;
}

bool on_before_destroy(uintptr_t table) {
    State& s = state();
    Manager* m = s.manager;
    if (!m) return true;
    if (table >= static_cast<uintptr_t>(s.layout.tmpl_array)) {
        const uintptr_t storage = table - static_cast<uintptr_t>(s.layout.tmpl_array);
        std::lock_guard lock(s.mu);
        s.told_full.erase(storage);
        s.refused.erase(storage);
    }
    if (m->before_destroy(table)) return true;
    LOGE("gamedata: the game's own template table could not be put back: the world's template storage is not destroyed "
         "(its memory stays until the game closes)");
    return false;
}

// ---- what the clones ask ----------------------------------------------------------------------------------------------------
bool on_holds(uintptr_t storage, const uint8_t* guid) {
    Manager* m = state().manager;
    if (!m) return false;
    Guid g;
    std::memcpy(g.data(), guid, g.size());
    return m->holds(storage, g);
}

std::string on_full_reason(uintptr_t storage) {
    std::string why = full_reason(storage);
    State& s = state();
    std::lock_guard lock(s.mu);
    s.held_why = why;
    return why;
}

void on_held_back(const std::string& mod) {
    State& s = state();
    std::lock_guard lock(s.mu);
    ++s.held[mod.empty() ? std::string("another mod") : mod];
}

void on_world_registered() {
    State& s = state();
    size_t built = 0;
    const size_t defs = clones_template_defs(&built);
    std::string who, why;
    uint64_t n = 0, most = 0, game = 0;
    bool write = false;
    {
        std::lock_guard lock(s.mu);
        for (const auto& [mod, count] : s.held) who += (who.empty() ? "" : ", ") + mod + " " + std::to_string(count), n += count;
        s.held.clear();
        why = s.held_why;
        if (s.game) {
            s.need_mods = std::max<uint64_t>(s.need_mods, defs + s.others);
            if (s.need_mods != s.written) s.written = most = s.need_mods, game = s.game, write = true;
        }
    }
    if (n)
        LOGW("gamedata: %llu mod templates are held back, the world's template table is full: %s%s",
             static_cast<unsigned long long>(n), who.c_str(), why.c_str());
    if (write && s.manager) keep_need(most, game, static_cast<uint64_t>(s.layout.inline_cap));
}

bool on_larger(uintptr_t storage) {
    Manager* m = state().manager;
    return m && m->larger(storage);
}

// The sigdb values; false: one is missing.
bool read_layout(const KilnApi* api, Layout* l) {
    const struct {
        const char* name;
        int64_t* out;
    } all[] = {{"gamedata/tmpl.array", &l->tmpl_array}, {"gamedata/tmap.map", &l->map},
               {"gamedata/tarr.count", &l->count},      {"gamedata/tarr.cap", &l->cap},
               {"gamedata/tarr.grow", &l->grow},        {"gamedata/tarr.alloc", &l->alloc},
               {"gamedata/tarr.inline_buf", &l->inline_buf}, {"gamedata/tmap.slots", &l->slots},
               {"gamedata/tmap.limit", &l->limit},      {"gamedata/tmap.count", &l->map_count},
               {"gamedata/tmap.slots_abs", &l->slots_abs}, {"gamedata/tmap.count_abs", &l->count_abs},
               {"gamedata/tmpl.inline_cap", &l->inline_cap}, {"gamedata/tinfo.size", &l->record}};
    for (const auto& c : all)
        if (api->constant(ks(c.name), c.out) != KILN_OK) return false;
    return true;
}

}  // namespace

void arm(const KilnApi* api, KilnOwner owner) {
    if (!api || !api->feature || !api->constant) return;
    State& s = state();
    if (s.manager) return;
    const bool on = read_switch();
    g_expanded_room.store(on, std::memory_order_release);
    const auto off = [&](uint32_t reason, std::string why) {
        if (s.off.empty()) s.off = std::move(why), s.off_reason = reason;
    };
    Layout l;
    if (!api->feature(ks(kFeature)) || !read_layout(api, &l))
        off(KILN_CAP_REASON_SYMBOL_MISSING, "the game's template table was not found on this game build");
    else if (!l.valid())
        off(KILN_CAP_REASON_FAULTED, "the game's template table is not laid out as Kiln expects");
    else if (!span_arena::active())  // its hooks: without the teardown one a larger table crashes the game
        off(KILN_CAP_REASON_SERVICE_MISSING, "the hooks of gamedata.template_span_overflow are not in");
    const bool machinery = s.off.empty();
    if (machinery) {
        s.layout = l;
        s.manager = new Manager(l);
        const auto* caps = static_cast<const KilnCapsApi*>(api->service(ks(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
        if (caps && kiln_caps_held(caps, ks(kRow))) off(KILN_CAP_REASON_POLICY, "held by the client gate");
        if (!on) off(KILN_CAP_REASON_POLICY, "\"expandedRoom\" is false in kiln/config/content.json");
    }

    Bridge& b = bridge();
    b.held_back.store(&on_held_back, std::memory_order_release);
    b.full_reason.store(&on_full_reason, std::memory_order_release);
    b.world_registered.store(&on_world_registered, std::memory_order_release);
    if (machinery) {
        b.holds.store(&on_holds, std::memory_order_release);
        b.larger.store(&on_larger, std::memory_order_release);
        b.before_destroy.store(&on_before_destroy, std::memory_order_release);  // the way out first
        b.before_register.store(&on_before_register, std::memory_order_release);
    }

    // The row says why it is off. kiln.log says it only when mods have more templates than fit (decide, full_reason).
    report(s.off_reason, s.off.empty() ? std::string(kRowText) : s.off);
}

}  // namespace kc::gd::template_room
