// SPDX-License-Identifier: MIT
// gate: binder localMarkers (the client world's markers and the game's map and compass icon catalog kiln.markers reads
// on this client: the client-owned kind localMarkers, schema/registry/localMarkers.json; a server's sends are
// playerMarkers' actions; DESIGN 8.1 G15)
// kiln.markers' surfaces (chapter 04 §4.5, §4.6; plan S5, S6): at each client Post the client's rows (local and received)
// are admitted per surface (select.h), their visibility events are made (visibility.h) and the admitted map rows are
// appended to the game's map list (map_list.h), and written again after every client SimStep (issue 159). Rows:
// markers.map, markers.map_text (here: a NativeTooltip row's text in its map entry, issue 160), markers.map_color (a
// row's pin colour in its map entry, issue 162), markers.map_delete (the game's own map Remove on a Kiln row, issue
// 163), markers.compass, markers.world and markers.nameplates (the drawn surfaces).
//
// Threads: everything here runs on the client world's thread (its Post, its lifecycle, the link after its SimStep, the
// mid at the map's Remove, which acts only there), except the frame callback of the drawn surfaces, which only reads an
// immutable snapshot, and the replicate's hidden-test mid (one atomic load).
#include <algorithm>
#include <array>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

#include "services/kiln_caps.h"
#include "services/kiln_content.h"
#include "services/kiln_ui_gamehud.h"

#include "game_rows.h"

namespace kmk::detail {

struct TextCacheKey {
    bool valid = false;
    uint64_t lang_gen = 0;     // content->text_language().generation (language or table changes)
    uint32_t language = 0;     // effective language id (or text_info().language fallback)
    uint64_t content_gen = 0;  // content->status().generation (world load / pack reload)
    bool operator==(const TextCacheKey&) const = default;
};

inline TextCacheKey read_text_cache_key(const KilnContentApi* content) {
    TextCacheKey key{};
    if (!content) return key;
    if (content->header.size >= offsetof(KilnContentApi, status) + sizeof content->status && content->status) {
        KilnContentStatus st{};
        st.size = sizeof st;
        if (content->status(&st) == KILN_OK) key.content_gen = st.generation;
    }
    if (content->header.size >= offsetof(KilnContentApi, text_language) + sizeof content->text_language &&
        content->text_language) {
        KilnContentTextLanguage tl{};
        tl.size = sizeof tl;
        if (content->text_language(&tl) == KILN_OK && tl.state == KILN_CAP_AVAILABLE && tl.generation != 0) {
            key.valid = true;
            key.lang_gen = tl.generation;
            key.language = tl.effective ? tl.effective : tl.selected;
            return key;
        }
    }
    if (content->header.size >= offsetof(KilnContentApi, text_info) + sizeof content->text_info && content->text_info) {
        KilnContentTextInfo ti{};
        ti.size = sizeof ti;
        if (content->text_info(&ti) == KILN_OK && ti.state == KILN_CAP_AVAILABLE && ti.language != 0) {
            key.valid = true;
            key.language = ti.language;
        }
    }
    return key;
}

struct LocaTextCache {
    static constexpr size_t kMaxEntries = 4096;
    TextCacheKey key{};
    std::unordered_map<uint32_t, std::string> entries;

    void clear() {
        key = {};
        entries.clear();
        scratch_.clear();
    }

    // Resolves loca_id using cached translations keyed by (loca_id, lang_gen/language/content_gen).
    // Caches hits and NOT_FOUND when cur.valid; never caches transient UNAVAILABLE failures.
    std::string_view resolve(const KilnContentApi* content, const TextCacheKey& cur, uint32_t loca_id,
                             bool* unavailable, bool* retry) {
        if (!loca_id || !content || content->header.size < offsetof(KilnContentApi, text) + sizeof content->text ||
            !content->text)
            return {};
        if (cur.valid) {
            if (cur != key) {
                entries.clear();
                key = cur;
            }
            if (const auto it = entries.find(loca_id); it != entries.end()) return it->second;
        } else if (!entries.empty() || key.valid) {
            entries.clear();
            key = {};
        }
        if (*unavailable) {
            *retry = true;
            return {};
        }
        char name[256]{};
        size_t needed = 0;
        const KilnResult rc = content->text(loca_id, name, sizeof name, &needed);
        name[sizeof name - 1] = 0;
        if (rc == KILN_OK || rc == KILN_ERR_BUFFER_TOO_SMALL) {
            if (cur.valid) {
                if (entries.size() >= kMaxEntries) entries.clear();
                auto [it, _] = entries.emplace(loca_id, std::string(name));
                return it->second;
            }
            scratch_.assign(name);
            return scratch_;
        }
        if (rc == KILN_ERR_NOT_FOUND) {
            if (cur.valid) {
                if (entries.size() >= kMaxEntries) entries.clear();
                auto [it, _] = entries.emplace(loca_id, std::string{});
                return it->second;
            }
            return {};
        }
        if (rc == KILN_ERR_UNAVAILABLE || rc == KILN_ERR_WRONG_THREAD) *unavailable = true;
        *retry = true;
        return {};
    }

private:
    std::string scratch_;
};

inline bool same_raw_row(const GameRowInfo& a, const GameRowInfo& b) {
    return a.type == b.type && a.shown_type == b.shown_type && a.visibility == b.visibility &&
           a.flags == b.flags && a.loca_id == b.loca_id && a.x == b.x && a.y == b.y && a.z == b.z &&
           a.entity == b.entity && a.name_loca == b.name_loca && a.identity_known == b.identity_known;
}

inline bool same_raw_rows(const std::vector<GameRowInfo>& a, const std::vector<GameRowInfo>& b) {
    if (a.size() != b.size()) return false;
    for (size_t i = 0; i < a.size(); ++i)
        if (!same_raw_row(a[i], b[i])) return false;
    return true;
}

struct GameSnapshotUpdater {
    LocaTextCache texts;
    std::vector<GameRowInfo> last_raw;
    TextCacheKey last_text_key{};
    uint64_t last_catalog_id = 0;
    bool published = false;
    bool last_retry = false;

    void clear() {
        texts.clear();
        last_raw.clear();
        last_text_key = {};
        last_catalog_id = 0;
        published = false;
        last_retry = false;
    }

    // Republishes the detailed snapshot only when raw rows, text cache key, or catalog changed (or the prior step hit a
    // transient content->text failure). Returns true when a new snapshot was published.
    template <class AliasFn>
    bool update(const std::vector<GameRowInfo>& raw, const KilnContentApi* content, uint64_t catalog_id,
                AliasFn&& alias_of, GameRowsSnapshot* snap, uint64_t* step) {
        const TextCacheKey cur_key = read_text_cache_key(content);
        if (published && !last_retry && cur_key == last_text_key && catalog_id == last_catalog_id &&
            same_raw_rows(raw, last_raw))
            return false;

        std::vector<GameRowInfo> resolved = raw;
        const bool has_text_fn = content && content->header.size >= offsetof(KilnContentApi, text) + sizeof content->text &&
                                 content->text;
        bool unavailable = false;
        bool retry = false;
        bool any_name_loca = false;
        for (auto& row : resolved) {
            if (row.name_loca) any_name_loca = true;
            const std::string_view name = texts.resolve(content, cur_key, row.name_loca, &unavailable, &retry);
            row.display_name = game_row_display_name(row.type, name, alias_of(row.type));
        }
        last_raw = raw;
        last_text_key = cur_key;
        last_catalog_id = catalog_id;
        last_retry = retry || (has_text_fn && any_name_loca && !cur_key.valid);
        published = true;
        snap->publish(std::move(resolved), ++(*step));
        return true;
    }
};

}  // namespace kmk::detail

#ifndef KILN_MARKERS_SURFACES_CACHE_ONLY

#include <windows.h>

#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <map>
#include <memory>
#include <mutex>
#include <tuple>

#include "game_functions/core.g.h"
#include "game_functions/markers.g.h"
#include "services/kiln_client.h"
#include "services/kiln_hooks.h"
#include "services/kiln_map.h"
#include "services/kiln_render.h"
#include "services/kiln_ui.h"

#include "compass.h"
#include "compass_control.h"
#include "glue.h"
#include "map_hits.h"
#include "map_list.h"
#include "marker_kinds.h"
#include "marker_looks.h"
#include "marker_rules.h"
#include "pin_size.h"
#include "select.h"
#include "visibility.h"
#include "world_label.h"

namespace kmk {

namespace {

namespace gf = kiln::gate::functions;

constexpr char kMap[] = "markers.map";
constexpr char kCompass[] = "markers.compass";
constexpr char kWorld[] = "markers.world";
constexpr char kTextStyles[] = "markers.text_styles";
constexpr char kNameplates[] = "markers.nameplates";
constexpr char kMapText[] = "markers.map_text";
constexpr char kMapColor[] = "markers.map_color";

KilnStr str(const char* s) { return KilnStr{s, std::strlen(s)}; }

// ---- the native map ---------------------------------------------------------------------------------------------------

MapLayout g_layout;
void reset_game_rows(); // a new client world or UI object must not reuse remembered original rows
void update_game_rules_row();
bool g_map_guards = false;        // markers.client_map resolved and its layout is the measured one
std::string g_map_static_off;     // why not (the row's text)
uint32_t g_map_static_reason = KILN_CAP_REASON_SYMBOL_MISSING;
bool g_map_latched = false;       // a guard failed at run time: off until the game restarts
std::string g_map_latch_reason;
int g_map_reported = -1;          // the row's last reported state (KILN_CAP_*), -1 none
std::string g_map_reported_text;
uint64_t g_ui_epoch = 0;          // the client world epoch g_ui belongs to
uintptr_t g_ui = 0;               // that world's G38UiPlayData
Appended g_appended;
MapKeep g_keep;                   // the rows the last client Post wrote, written again after each client SimStep
// The player's deletes (issue 163): which record each kept row is, and which the list's Kiln rows are now (the last
// append's or rewrite's, in the list's order). Only with markers.map_delete on; the client world's thread.
struct RowRef {
    uint32_t source = KILN_MARKER_LOCAL;
    uint64_t publisher_generation = 0, remote_generation = 0, wire_id = 0;
    std::string ns, key;
    bool same(const RowRef& o) const {
        return source == o.source && publisher_generation == o.publisher_generation && remote_generation == o.remote_generation &&
               wire_id == o.wire_id && ns == o.ns && key == o.key;
    }
};
using RowRefs = std::shared_ptr<const std::vector<RowRef>>;
RowRefs g_keep_refs;              // parallel to g_keep.rows
RowRefs g_list_refs;              // the rows the list ends with now (g_appended's), in order
std::vector<RowRef> g_deletes;    // removed by the player since the last client Post
std::atomic<bool> g_delete_on{false};  // markers.map_delete now (the mid reads it)
void update_delete_row(bool map_on);
// the tooltip text (issue 160): markers.map_tooltip_text resolved and the entry's text view is the measured one
bool g_text_guards = false;
std::string g_text_off = "needs the native map list's guards (markers.client_map)";
uint32_t g_text_reason = KILN_CAP_REASON_SYMBOL_MISSING;
int g_text_reported = -1;         // markers.map_text's last reported state, -1 none
std::string g_text_reported_text;
// the pin colour (issue 162): markers.map_pin_color resolved and the entry's colour byte is the measured one
bool g_color_guards = false;
std::string g_color_off = "needs the native map list's guards (markers.client_map)";
uint32_t g_color_reason = KILN_CAP_REASON_SYMBOL_MISSING;
bool g_color_on = false;          // markers.map_color now (the client thread's: update_map_row and post_map)
int g_color_reported = -1;        // markers.map_color's last reported state, -1 none
std::string g_color_reported_text;

bool constant(const char* name, int64_t* out) { return g.api->constant && g.api->constant(str(name), out) == KILN_OK; }

void map_setup() {
    if (!g.api->feature || !g.api->feature(str("markers.client_map"))) {
        g_map_static_off = "the native map list's guards did not resolve on this game build (markers.client_map)";
        return;
    }
    if (!g.api->feature(str("singletons")) || !g.api->singleton) {
        g_map_static_off = "the client world's UI data cannot be found on this build (feature singletons)";
        return;
    }
    int64_t count = 0, cap_off = 0, cap = 0, size = 0, pos = 0, z = 0, type = 0, vis = 0;
    if (!constant("markers/main.count", &count) || !constant("markers/main.capacity_offset", &cap_off) || !constant("markers/list.capacity", &cap) ||
        !constant("markers/entry.size", &size) || !constant("markers/entry.position", &pos) || !constant("markers/entry.z", &z) ||
        !constant("markers/entry.type", &type) || !constant("markers/entry.visibility", &vis)) {
        g_map_static_off = "a constant of the native map list is missing (markers.client_map)";
        return;
    }
    g_layout.header = count - 8;
    g_layout.capacity = static_cast<uint64_t>(cap);
    g_layout.entry_size = static_cast<uint32_t>(size);
    g_layout.position = static_cast<uint32_t>(pos);
    g_layout.z = static_cast<uint32_t>(z);
    g_layout.type = static_cast<uint32_t>(type);
    g_layout.visibility = static_cast<uint32_t>(vis);
    // the measured header: data, count, capacity in a row; the entry as chapter 04 §2.3 traced it
    if (cap_off != count + 8 || !g_layout.valid() || z != pos + 16) {
        g_map_static_off = "the native map list's layout differs from the measured one (markers.client_map)";
        g_map_static_reason = KILN_CAP_REASON_FAULTED;
        return;
    }
    g_map_guards = true;
}

// ---- the tooltip text (GitHub issue 160) ------------------------------------------------------------------------------
// MapLabel.NativeTooltip: a row's text goes into its map entry's text view (+0x50, +0x58, +0x60), which the game's name
// resolver (client 0xd3d350) takes before anything else; the crosshair window's tooltip starts from that name. Kiln calls
// and hooks nothing for it: the feature's symbols are guards, and the view holds the record's bytes in kiln.markers'
// arena, never moved or freed while the process lives (docs/re/map.md, "The tooltip's name"). Without the feature
// markers.map_text stays off, Set and Send refuse NativeTooltip as before, and kiln.log says so once.
void text_setup() {
    if (!g_map_guards) return;  // markers.map is off for good: the map row says why, and this row needs it
    int64_t label = 0, len = 0, hash = 0;
    if (!g.api->feature(str("markers.map_tooltip_text")) || !constant("markers/entry.label", &label) ||
        !constant("markers/entry.label_len", &len) || !constant("markers/entry.label_hash", &hash)) {
        g_text_off = "the game's map tooltip cannot be found on this build (markers.map_tooltip_text)";
        logf(KILN_LOG_WARN, "markers: the game's map tooltip cannot be found on this build (markers.map_tooltip_text): "
                            "MapLabel.NativeTooltip is refused (markers.map_text off), map icons keep the game's own names");
        return;
    }
    MapLayout l = g_layout;
    const bool in_entry = label > 0 && hash > 0 && label < g_layout.entry_size && hash < g_layout.entry_size;
    if (in_entry) {
        l.label = static_cast<uint32_t>(label);
        l.label_hash = static_cast<uint32_t>(hash);
    }
    if (!in_entry || len != label + 8 || !l.has_label()) {
        g_text_off = "the map entry's text view differs from the measured one (markers.map_tooltip_text)";
        g_text_reason = KILN_CAP_REASON_FAULTED;
        logf(KILN_LOG_WARN, "markers: %s: MapLabel.NativeTooltip is refused (markers.map_text off)", g_text_off.c_str());
        return;
    }
    g_layout = l;
    g_text_guards = true;
}

// ---- the pin colour (GitHub issue 162) --------------------------------------------------------------------------------
// A Map row's Rgba becomes the nearest of the game's 8 custom-marker colours: its scheme byte goes into the entry's colour
// byte (+0x80), which the map's pin draw (client 0xd7a4c0) reads from the slot every frame for a custom-pin icon type and
// looks up in the UI bundle's colour schemes; other types never read it. Kiln calls and hooks nothing for it: the
// feature's symbols are guards (docs/re/map.md, "The pin colour"). Without the feature markers.map_color stays off, map
// pins stay white (scheme 0, the byte of before; Rgba still colours the compass and world labels) and kiln.log says so once.
void color_setup() {
    if (!g_map_guards) return;  // markers.map is off for good: the map row says why, and this row needs it
    int64_t color = 0, count = 0;
    if (!g.api->feature(str("markers.map_pin_color")) || !constant("markers/entry.color", &color) ||
        !constant("markers/pin_colors.count", &count)) {
        g_color_off = "the game's map pin colours cannot be found on this build (markers.map_pin_color)";
        logf(KILN_LOG_WARN, "markers: the game's map pin colours cannot be found on this build (markers.map_pin_color): map "
                            "icons stay white (markers.map_color off); Rgba still colours the compass and world labels");
        return;
    }
    MapLayout l = g_layout;
    if (color > 0 && color < g_layout.entry_size) l.color = static_cast<uint32_t>(color);
    if (!l.color || !l.has_color() || count != kPinColorCount) {
        g_color_off = "the map entry's colour byte or the game's colour table differs from the measured one (markers.map_pin_color)";
        g_color_reason = KILN_CAP_REASON_FAULTED;
        logf(KILN_LOG_WARN, "markers: %s: map icons stay white (markers.map_color off)", g_color_off.c_str());
        return;
    }
    g_layout = l;
    g_color_guards = true;
}

// markers.map_color now: on exactly when markers.map is on and the guards above hold (map_list.h map_color_row).
void update_color_row(bool map_on) {
    const TextRow t = map_color_row(map_on, g_color_guards, g_color_reason, g_color_off.c_str());
    g_color_on = t.state == KILN_CAP_AVAILABLE;
    if (static_cast<int>(t.state) == g_color_reported && g_color_reported_text == t.text) return;
    g_color_reported = static_cast<int>(t.state);
    g_color_reported_text = t.text;
    report(kMapColor, t.state, t.reason, t.text);
}

// markers.map_text now: on exactly when markers.map is on and the guards above hold (map_list.h map_text_row).
void update_text_row(bool map_on) {
    const TextRow t = map_text_row(map_on, g_text_guards, g_text_reason, g_text_off.c_str());
    g.sw->map_text.store(t.state == KILN_CAP_AVAILABLE);
    if (static_cast<int>(t.state) == g_text_reported && g_text_reported_text == t.text) return;
    g_text_reported = static_cast<int>(t.state);
    g_text_reported_text = t.text;
    report(kMapText, t.state, t.reason, t.text);
}

// markers.map now: the guards, the run-time latch and the icon catalog (warming: available, Set answers
// CatalogNotReady; published and verified for this build: available; otherwise off with the catalog's reason).
void update_map_row() {
    int state = KILN_CAP_AVAILABLE;
    uint32_t reason = KILN_CAP_REASON_NONE;
    std::string text;
    if (!g_map_guards) {
        state = KILN_CAP_UNAVAILABLE, reason = g_map_static_reason, text = g_map_static_off;
    } else if (g_map_latched) {
        state = KILN_CAP_UNAVAILABLE, reason = KILN_CAP_REASON_FAULTED, text = g_map_latch_reason;
    } else if (g.catalog->get() && (!g.catalog->map_verified() || g.catalog->changed())) {
        state = KILN_CAP_UNAVAILABLE, reason = KILN_CAP_REASON_POLICY, text = g.catalog->map_reason();
    }
    // the text and the colour need the map: they go off before the map does and on after it
    const bool map_on = state == KILN_CAP_AVAILABLE;
    if (!map_on) update_text_row(false), update_color_row(false), update_delete_row(false);
    g.sw->map.store(map_on);
    if (map_on) update_text_row(true), update_color_row(true), update_delete_row(true);
    if (state == g_map_reported && text == g_map_reported_text) return;
    g_map_reported = state;
    g_map_reported_text = text;
    report(kMap, static_cast<uint32_t>(state), reason, text.c_str());
}

void latch_map(const char* why) {
    if (g_map_latched) return;
    g_map_latched = true;
    g_map_latch_reason = why;
    draw_looks().clear();
    logf(KILN_LOG_WARN, "markers: %s: native map icons are off until the game restarts", why);
    update_map_row();
    update_game_rules_row();
}

struct AppendCall {
    uint8_t* ui;
    const MapRow* rows;
    uint32_t n;
    uint32_t written;
    ListState state;
};

// The game's memory under a fault guard (no C++ object with a destructor in this frame).
bool guarded_read(uint8_t* ui, uint64_t* count, uint64_t* room, ListState* state) {
    __try {
        *state = read_append_room(ui, g_layout, g_appended, count, room);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool guarded_append(AppendCall* c) {
    __try {
        c->written = append_rows(c->ui, g_layout, c->rows, c->n, &g_appended, &c->state);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// The client world's G38UiPlayData, looked up again at every use (review N1): a pointer kept for the whole world could
// outlive the object if the game ever reallocated it, and the list guards would then run on freed memory. When the
// epoch or the object changes, our own rows of the last step are no longer ours to recognise.
uint8_t* ui_data(uint64_t epoch) {
    const uintptr_t w = g.api->world ? g.api->world(KILN_WORLD_CLIENT) : 0;
    const uintptr_t ui = w ? g.api->singleton(w, str("G38UiPlayData")) : 0;
    if (g_ui_epoch != epoch || g_ui != ui) {
        g_ui_epoch = epoch;
        g_ui = ui;
        g_appended = Appended{};
        reset_game_rows();
    }
    return reinterpret_cast<uint8_t*>(g_ui);
}

// ---- the camera and the viewport (kiln.render, kiln.ui) ---------------------------------------------------------------

const KilnRenderApi* g_render = nullptr;
const KilnUiApi* g_uiapi = nullptr;
const KilnUiGameHudApi* g_gamehud = nullptr;
bool g_ui_status = false;  // kiln.ui's status() is in its table

void read_view(View* v) {
    if (g_render) {
        KilnRenderCamera c{};
        c.size = sizeof c;
        double fwd[3];
        if (g_render->camera(&c) == KILN_OK && c.valid && forward_of(c.rotation, fwd) && std::isfinite(c.position[0]) &&
            std::isfinite(c.position[1]) && std::isfinite(c.position[2])) {
            v->camera = true;
            for (int i = 0; i < 3; ++i) v->cam[i] = c.position[i], v->fwd[i] = fwd[i];
            v->near_plane = c.near_plane > 0 && std::isfinite(c.near_plane) ? c.near_plane : 0.1;
        }
    }
    if (g_uiapi && g_ui_status) {
        KilnUiStatus s{};
        s.size = sizeof s;
        if (g_uiapi->status(&s) == KILN_OK) v->viewport = s.width > 0 && s.height > 0;
    }
}

// ---- admission and visibility -----------------------------------------------------------------------------------------

Visibility g_vis;
std::vector<ClientRow> g_rows;
std::vector<Candidate> g_cand;
std::vector<Admitted> g_adm;
std::vector<MapRow> g_maprows;

void candidates(const std::vector<ClientRow>& rows, std::vector<Candidate>* out) {
    out->resize(rows.size());
    const double now_ms = static_cast<double>(
        std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch()).count());
    for (size_t i = 0; i < rows.size(); ++i) {
        const ClientRow& r = rows[i];
        Candidate& c = (*out)[i];
        c = Candidate{};
        c.requested = r.rec.surfaces;
        c.source_rank = r.source == KILN_MARKER_LOCAL ? 0 : 1;
        c.priority = r.rec.priority;
        c.ns = r.ns;
        c.key = r.key;
        c.publisher_generation = r.publisher_generation;
        c.height = r.rec.height;
        c.max_distance = r.rec.max_distance;
        c.x = r.rec.x, c.y = r.rec.y, c.z = r.rec.z;
        c.source_state = r.source_reason;
        if (r.source != KILN_MARKER_LOCAL && r.followed) {
            // a received followed row: from its previous pose to its latest over 100 ms after the latest arrived (§4.4 POSE)
            const double from[3] = {r.pose_prev.x, r.pose_prev.y, r.pose_prev.z}, to[3] = {r.pose_last.x, r.pose_last.y, r.pose_last.z};
            double p[3];
            interpolate(from, to, now_ms - static_cast<double>(r.pose_last_ms), p);
            c.x = p[0], c.y = p[1], c.z = p[2];
        }
        if (r.source == KILN_MARKER_LOCAL && r.rec.follow) {
            KilnVec3 p{};
            uint32_t why = KILN_MARKER_ANCHOR_ENDED;
            if (anchors_follow(r.rec.follow, &p, &why)) {
                c.source_state = why;
                if (why == KILN_MARKER_READY) c.x = p.x, c.y = p.y, c.z = p.z;
            } else {
                c.source_state = KILN_MARKER_ANCHOR_ENDED;
            }
        }
    }
}

// kiln.markers.map (issue 154): the rows of this step that go on the map, for Kiln.Map's hit test. Published whether or
// not the native list takes them this step (a latched list publishes none).
uint64_t g_hits_step = 0;
void post_hits(const std::vector<uint32_t>& order) {
    const bool on = g.sw->map.load();
    // the same rows as the last publish (the map did not change): only the step moves, nothing is copied
    const auto same = [&](const std::vector<MapHit>& was) {
        if (was.size() != (on ? order.size() : 0)) return false;
        for (size_t k = 0; k < was.size(); ++k) {
            const MapHit& h = was[k];
            const uint32_t i = order[k];
            if (h.source != g_rows[i].source || h.icon != g_rows[i].rec.icon || h.x != g_cand[i].x || h.y != g_cand[i].y ||
                h.z != g_cand[i].z || h.owner != g_rows[i].ns || h.key != g_rows[i].key)
                return false;
        }
        return true;
    };
    if (map_hits().restep_if(same, ++g_hits_step)) return;
    std::vector<MapHit> hits;
    if (on) {
        hits.reserve(order.size());
        for (uint32_t i : order)
            hits.push_back(MapHit{g_rows[i].source, g_rows[i].rec.icon, g_cand[i].x, g_cand[i].y, g_cand[i].z, g_rows[i].ns,
                                  g_rows[i].key});
    }
    map_hits().publish(std::move(hits), g_hits_step);
}

// kiln.markers.map v5: a row whose icon is a mod's own kind. The kind's type goes into the entry only while the game's
// lookup answers for it (marker_kinds.h); else, and once the kind is gone, the base type's. Without a text of its own its
// tooltip is the kind's name, not the base type's.
struct KindRow {
    uint32_t icon;
    std::string_view name;
};
KindRow kind_row(const KindSet& kinds, uint32_t icon) {
    if (kinds.records.empty() || !kinds.record(icon)) return {icon, {}};
    const Kind* k = kinds.find(icon);
    std::string_view name;
    const char* text = nullptr;
    uint64_t hash = 0;
    if (k && marker_titles().intern(k->name, &text, &hash)) name = {text, k->name.size()};
    if (k && marker_kinds_on() && marker_kinds_now().record(icon)) return {icon, name};
    return {marker_kinds().base_of(icon), name};
}

// The rows the player turned off with their kind in the map's filter are not on the map.
void drop_kinds_off(const KindSet& kinds, std::vector<uint32_t>* order) {
    if (kinds.kinds.empty()) return;
    std::erase_if(*order, [&](uint32_t i) {
        const Kind* k = kinds.find(g_rows[i].rec.icon);
        return k && !k->on;
    });
}

void post_map(uint64_t epoch, const std::vector<uint32_t>& order, const KindSet& kinds) {
    if (!g.sw->map.load() || (order.empty() && !g_appended.n)) return row_sizes().publish(g_layout, nullptr, 0);
    uint8_t* ui = ui_data(epoch);
    if (!ui) return row_sizes().publish(g_layout, nullptr, 0);
    g_maprows.clear();
    const bool text_on = g.sw->map_text.load();  // issue 160: a NativeTooltip row's text (the arena's bytes) in its entry
    for (uint32_t i : order) {
        const Record& rec = g_rows[i].rec;
        // issue 162: the pin colour nearest to its Rgba, with markers.map_color on
        const KindRow kind = kind_row(kinds, rec.icon);
        const bool named = !kind.name.empty() && (rec.label_mode != KILN_MARKER_LABEL_NATIVE_TOOLTIP || std::string_view(rec.text).empty());
        g_maprows.push_back(map_row(g_cand[i].x, g_cand[i].y, g_cand[i].z, kind.icon,
                                    named ? static_cast<uint32_t>(KILN_MARKER_LABEL_NATIVE_TOOLTIP) : rec.label_mode,
                                    named ? kind.name : std::string_view(rec.text), text_on, rec.rgba, g_color_on));
        if ((rec.appearance & KILN_MARKER_APPEAR_MAP_SCALE) && rec.map_scale > 0) g_maprows.back().scale = rec.map_scale;
    }
    AppendCall c{ui, g_maprows.data(), static_cast<uint32_t>(g_maprows.size()), 0, ListState::Ok};
    if (!guarded_append(&c)) return latch_map("writing the native map list faulted");
    if (c.state != ListState::Ok) return latch_map("the native map list's header failed its guards (data pointer, capacity or count)");
    g_keep.set(epoch, g_maprows.data(), static_cast<uint32_t>(g_maprows.size()));
    row_sizes().publish(g_layout, g_maprows.data(), g_maprows.size());  // kiln#330: which rows the draw sizes
    // issue 163: which record each row is, for the game's Remove on one of them
    g_keep_refs = nullptr;
    if (g_delete_on.load() && !g_keep.rows.empty()) {
        auto refs = std::make_shared<std::vector<RowRef>>();
        refs->reserve(order.size());
        for (uint32_t i : order) {
            const ClientRow& r = g_rows[i];
            refs->push_back(RowRef{r.source, r.publisher_generation, r.remote_generation, r.wire_id, r.ns, r.key});
        }
        g_keep_refs = std::move(refs);
    }
    g_list_refs = g_keep_refs;
}

// ---- the end of every client step (GitHub issue 159) ------------------------------------------------------------------
// The game clears and refills the map list at every client SimStep, once per frame on the main thread: the client world
// update (client 0xa1fae0) calls SimStep with ticked 0 on frames without a new step, and SimStep runs StepPrograms either
// way (clear_map_markers_for_ui, then replicate_map_markers_for_ui). The core's Post runs only at the ticked SimSteps
// (60 Hz), so above 60 fps the map drew the frames in between from a list without Kiln's rows. A link around SimStep
// writes the last Post's rows again once every client SimStep has returned: StepPrograms has waited for the step's jobs
// (replicate's chunks among them) by then, and the UI frame that reads the list runs outside SimStep on the same thread.
// docs/re/map.md, "The list in a frame". Feature markers.client_map_steps; without it the rows are written at the Post
// only, as before, and kiln.log says so once.

int64_t g_world_storage = 0;  // world -> its storage, SimStep's first argument
int64_t g_storage_kind = 0;   // storage -> its kind byte (KILN_WORLD_*)

// The kind byte of the storage SimStep was called with (the game's live argument), or 0xff if it cannot be read.
uint8_t storage_kind(uintptr_t storage) {
    __try {
        return *reinterpret_cast<const uint8_t*>(storage + static_cast<uintptr_t>(g_storage_kind));
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0xff;
    }
}

struct RewriteCall {
    uint8_t* ui;
    uint64_t epoch;
    uint32_t written;
    ListState state;
};

bool guarded_rewrite(RewriteCall* c) {
    __try {
        c->written = rewrite_kept(c->ui, g_layout, g_keep, c->epoch, &g_appended, &c->state);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool game_wanted(std::shared_ptr<const RuleSet>* rules, bool* snapshot);
void game_step(uint8_t* ui, const RuleSet& rules, bool snapshot);
void kinds_step(uint8_t* ui);

// After a SimStep returned. Only the client world's, on its own thread, touches the kept rows (the server world of a
// hosted game steps on its GameServer thread; the prediction world's kind is 1). A ticked step without our Post drops them
// (MapKeep::end_step): they never outlive the Post that would move or remove them. kiln.markers.map v2's rules change the
// game's own rows first (game_step), then the kept rows are written again behind them.
void step_end(uintptr_t storage, bool ticked) {
    if (storage_kind(storage) != KILN_WORLD_CLIENT || !g.api->on_world_thread(KILN_WORLD_CLIENT)) return;
    const bool keep = g_keep.end_step(ticked) && g.sw->map.load();
    std::shared_ptr<const RuleSet> rules;
    bool snapshot = false;
    const bool game = game_wanted(&rules, &snapshot);
    const bool kinds = marker_kinds_wanted() && !g_map_latched;
    if (!keep && !game && !kinds) return;
    const uintptr_t w = g.api->world(KILN_WORLD_CLIENT);
    if (!w || storage != w + static_cast<uintptr_t>(g_world_storage)) return;
    uint64_t epoch = 0;
    g.store->world_epoch(KILN_WORLD_CLIENT, &epoch);
    if (!epoch) return;
    uint8_t* ui = ui_data(epoch);
    if (!ui) return;
    if (game) game_step(ui, *rules, snapshot);
    if (kinds) kinds_step(ui);
    if (!keep || epoch != g_keep.epoch || g_map_latched) return;
    RewriteCall c{ui, epoch, 0, ListState::Ok};
    if (!guarded_rewrite(&c)) return latch_map("writing the native map list faulted");
    if (c.state != ListState::Ok) return latch_map("the native map list's header failed its guards (data pointer, capacity or count)");
    g_list_refs = g_keep_refs;  // issue 163: the list ends with the kept rows again (a player's delete left out)
}

// SimStep(Storage*, bool ticked): an AFTER on core.simStep. The core's Pre and Post are not subscribers: they live in
// tick.cpp's own link, the innermost on SimStep (kBasePriority), so the multiplexer's link wraps it and every AFTER here
// runs once the Pre, the game's step and the Post are done (as the old link pinned before "kiln" did). ticked is the
// bool's byte, as the core's link reads it.
void on_sim_step_after(gf::core::simStep::AfterEvent& ev) {
    try {
        step_end(reinterpret_cast<uintptr_t>(ev.storage), (ev.ticked & 0xff) != 0);
    } catch (...) {  // never into the game; a fault in the list itself latches the map (step_end)
    }
}

// surfaces_ready, once the map list's guards hold and the client Post is ours (no Post, no rows to keep): the AFTER
// above (after the core's Post, see there).
bool steps_setup() {
    if (!g_map_guards || !g.client_post) return false;
    if (!g.api->feature(str("markers.client_map_steps")) || !gf::core::simStep::is_resolved() ||
        !constant("world.storage", &g_world_storage) || g_world_storage <= 0 || !constant("storage.kind", &g_storage_kind) ||
        g_storage_kind < 0) {
        logf(KILN_LOG_WARN, "markers: the end of each client step cannot be found on this build (markers.client_map_steps): map "
                            "icons are written at the client's 60 Hz steps only and can flicker at a higher frame rate");
        return false;
    }
    auto sub = gf::core::simStep::after(g.owner, &on_sim_step_after, 100, 0, "markers/SimStep");
    if (!sub.ok()) {
        logf(KILN_LOG_WARN, "markers: the link after each client step could not be installed (refused): map icons are written at the "
                            "client's 60 Hz steps only and can flicker at a higher frame rate");
        return false;
    }
    (void)sub.detach();
    logf(KILN_LOG_INFO, "markers: map icons are written again after every client step (markers.client_map_steps)");
    return true;
}

// ---- the game's own rows (kiln.markers.map v2, lane gel-native-map) ----------------------------------------------------
// Guided by Worst Map (GreeneyeDS, worst-map-mod-enshrouded, MIT): its Map Key filters and its replicate patch site 1.
// Kiln changes the game's rows of the normal map list after each client step (step_end, the client world's thread)
// through game_rows.h's rules: HIDE takes rows out, RETYPE writes another type id, SHOW keeps hidden rows. The hidden
// rows reach the list only through the mid at the replicate's hidden test (feature markers.game_hidden), installed at the
// first step a SHOW rule is in force and active only while one is: it sends a marker with a visibility component down the
// game's own path for a marker without one (rip = the no-visibility je's target), so the entry's fill copies its
// visibility byte (Hidden 0) and the rules here keep only the SHOW types' rows. docs/re/map.md "Hidden markers".

constexpr char kGameRows[] = "markers.game_rows";
constexpr char kGameRules[] = "markers.game_rules";
// the sigdb feature's row: kiln-markers reports it unavailable too where it cannot use it (an unmeasured build, a
// missing step link): the registry shows the worst report, so Kiln.Map's CanShowHidden reads the row alone
constexpr char kGameHidden[] = "markers.game_hidden";
// kiln-game-value: not a game value: the end of the no-visibility je inside markers/ReplicateHiddenTest's literal pattern
// bytes (mov rax, [rsp + x]: 5, test rax, rax: 3, je rel8: 2); the je's displacement is sigdb's markers/replicate.no_state
constexpr uintptr_t kHiddenJeEnd = 10;
// kiln-game-value: not a game value: Kiln's own bound in milliseconds (a game_rows() reader keeps the snapshot alive)
constexpr uint64_t kSnapshotKeepMs = 2000;
std::atomic<bool> g_game_on{false}; // markers.game_rows: measured list, step link and visibility translation
bool g_game_identity = false;
uint32_t g_game_tag = 0;             // markers/entry.tag, resolved (never a guessed offset)
GameVisibility g_game_visibility;   // qualified per-build bytes in public-ordinal order
std::atomic<uint64_t> g_game_asked_ms{0};
uint64_t g_game_step = 0;
GameRowPass g_game_pass;
bool g_had_game_rules = false;      // one more pass after the last rule goes, so the cached looks are restored
const KilnMapApi* g_map_cache = nullptr;
const KilnContentApi* g_content = nullptr;
bool g_map_refresh_feature = false;
std::atomic<bool> g_game_rules_on{false};
std::atomic<uint64_t> g_rules_gen{0};
std::shared_ptr<const RuleSet> g_rules_cached;
uint64_t g_rules_seen = ~0ull;
uint32_t g_rules_check_ticks = 0;
detail::GameSnapshotUpdater g_snap_updater;
bool g_game_retirement = false;
// v5: the rules for single markers (marker_rules.h), on the same rows
MarkerRulePass g_marks;
uint64_t g_marks_seen = ~0ull;
std::atomic<uint64_t> g_hits_asked_ms{0};
uint64_t g_marker_hits_step = 0;
std::vector<uint32_t> g_slot_types;
int g_kinds_refresh = 0;  // client steps that still tell the map to look its markers up again after a change of kinds
int g_game_rules_reported = -1;
std::string g_game_rules_text;

void reset_game_rows() {
    g_game_pass.clear();
    g_had_game_rules = false;
    g_snap_updater.clear();
    game_snapshot().clear();
    g_marks.use(nullptr);
    g_marks_seen = ~0ull;
    draw_looks().clear();
    marker_hits().clear();
    marker_kinds_reset();
}
bool g_hidden_ok = false;  // markers.game_hidden resolved and qualified for this build
int g_hidden_state = 0;    // 0 not asked, 1 in, -1 refused (kiln.log says why)
uintptr_t g_hidden_to = 0;
std::atomic<bool> g_show_on{false};

uint64_t steady_ms() {
    return static_cast<uint64_t>(
        std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch()).count());
}

// the mid at the replicate's hidden test, on the replicate's job threads: one atomic load
void on_hidden_test(gf::markers::replicateHiddenTest::tap_hiddenTest::ModifyEvent& ev) {
    if (g_show_on.load(std::memory_order_relaxed)) ev.nextIp = reinterpret_cast<void*>(g_hidden_to);
}

void KILN_CALL game_owner_retiring(KilnOwner owner, void*) {
    game_rules().drop(owner); // GameRules atomically marks retired and drops, under the same mutex as set
    marker_rules().drop(owner);  // v5's, the same way
    hidden_watch().drop(owner);
    marker_kinds().drop(owner);
    g_rules_gen.fetch_add(1, std::memory_order_release);
}

void update_game_rules_row() {
    const char* why = "";
    if (!g_game_on.load(std::memory_order_relaxed) || g_map_latched)
        why = "needs markers.game_rows with its measured visibility translation and healthy map list";
    else if (!g_game_retirement)
        why = "kiln.hooks could not subscribe owner retirement: rules are refused instead of outliving a mod";
    else if (!g_map_cache)
        why = "needs kiln.map's shared marker-cache invalidation (map.markers.refresh, since 0.2.0-dev.32.13)";
    else if (g_map_cache->invalidate_markers(0) != KILN_OK)
        why = g_map_refresh_feature
            ? "map.markers.refresh: its UI-thread hook is not ready (or went off); try after a completed UI frame"
            : "map.markers.refresh is unavailable on this build: Retype, Hide and Show rules are refused (kiln.log says why)";
    const bool on = why[0] == '\0';
    g_game_rules_on.store(on, std::memory_order_release);
    if (g_game_rules_reported == static_cast<int>(on) && g_game_rules_text == why) return;
    g_game_rules_reported = on;
    g_game_rules_text = why;
    report(kGameRules, on ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
           on ? KILN_CAP_REASON_NONE : KILN_CAP_REASON_SERVICE_MISSING, why);
}

// surfaces_ready, after steps_setup: markers.game_rows' row, the hidden test's site, the owners' retirement.
void game_setup(bool steps) {
    auto unavailable = [&](const char* why) {
        report(kGameRows, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, why);
        report("markers.game_identity", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, why);
        report(kGameHidden, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "needs markers.game_rows");
        update_game_rules_row();
    };
    if (!steps) {
        unavailable(g_map_guards ? "needs the end of each client step (markers.client_map_steps)"
                                  : "needs the native map list's guards (markers.client_map)");
        return;
    }
    int64_t tag = 0;
    if (!constant("markers/entry.tag", &tag) || tag < 0 || tag + 4 > static_cast<int64_t>(g_layout.entry_size)) {
        unavailable("markers/entry.tag did not resolve to a field of the measured entry");
        return;
    }
    g_game_tag = static_cast<uint32_t>(tag);
    int64_t entity = -1, name_loca = -1;
    g_game_identity = g.api->feature(str("qualified/markers.game_identity")) &&
                      constant("markers/entry.entity", &entity) && entity >= 0 && entity + 4 <= g_layout.entry_size;
    g_layout.entity = g_game_identity ? entity : -1;
    report("markers.game_identity", g_game_identity ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
           g_game_identity ? KILN_CAP_REASON_NONE : KILN_CAP_REASON_SYMBOL_MISSING,
           g_game_identity ? "" : "the map entry's entity field is not qualified on this build");
    if (g.api->feature(str("qualified/map.hover")) && constant("map/entry.loca", &name_loca) &&
        name_loca >= 0 && name_loca + 4 <= g_layout.entry_size) g_layout.name_loca = name_loca;
    const char* names[] = {"markers/visibility.hidden", "markers/visibility.hint", "markers/visibility.visible",
                           "markers/visibility.completed"};
    bool visibility = g.api->feature(str("qualified/markers.game_visibility"));
    for (size_t i = 0; i < g_game_visibility.bytes.size() && visibility; ++i) {
        int64_t value = -1;
        visibility = constant(names[i], &value) && value >= 0 && value <= 255;
        if (visibility) g_game_visibility.bytes[i] = static_cast<uint8_t>(value);
    }
    if (!visibility || !g_game_visibility.valid()) {
        unavailable("markers.game_visibility: the per-build Hidden/Hint/Visible/Completed translation is missing or invalid");
        return;
    }
    const auto* hooks = static_cast<const KilnHooksApi*>(g.api->service(str(KILN_HOOKS_SERVICE), KILN_HOOKS_VERSION));
    KilnHandle h = 0;
    g_game_retirement = hooks &&
        hooks->header.size >= offsetof(KilnHooksApi, subscribe_owner_retiring) + sizeof hooks->subscribe_owner_retiring &&
        hooks->subscribe_owner_retiring && hooks->subscribe_owner_retiring(g.owner, &game_owner_retiring, nullptr, &h) == KILN_OK && h;
    const auto* map = static_cast<const KilnMapApi*>(g.api->service(str(KILN_MAP_SERVICE), 1));
    if (map && map->header.version >= 3 &&
        map->header.size >= offsetof(KilnMapApi, invalidate_markers) + sizeof map->invalidate_markers && map->invalidate_markers)
        g_map_cache = map;
    g_map_refresh_feature = g.api->feature(str("map.markers.refresh"));
    g_content = static_cast<const KilnContentApi*>(g.api->service(str(KILN_CONTENT_SERVICE), 1));
    g_game_on = true;
    report(kGameRows, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    update_game_rules_row(); // plans the core's hook; rule writes wait for the first completed UI tick
    const uintptr_t site = gf::markers::replicateHiddenTest::tap_hiddenTest::address();
    int64_t skip = 0;
    g_hidden_ok = g.api->feature(str("qualified/markers.game_hidden")) &&
                  gf::markers::replicateHiddenTest::tap_hiddenTest::is_resolved() && site &&
                  constant("markers/replicate.no_state", &skip) && skip > 0 && skip < 0x80;
    if (g_hidden_ok) {
        g_hidden_to = site + kHiddenJeEnd + static_cast<uintptr_t>(skip);
        report(kGameHidden, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    } else {
        logf(KILN_LOG_WARN, "markers: the game's hidden-marker test cannot be found on this build (markers.game_hidden): "
                            "SHOW rules for the game's map markers are kept but show nothing");
        report(kGameHidden, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
               "the game's hidden-marker test is not measured on this game build: SHOW rules show nothing");
    }
}

// Whether a reader asked within the last kSnapshotKeepMs; an older question is forgotten.
bool asked_lately(std::atomic<uint64_t>* at) {
    uint64_t asked = at->load(std::memory_order_relaxed);
    if (!asked) return false;
    if (steady_ms() < asked + kSnapshotKeepMs) return true;
    at->compare_exchange_strong(asked, 0, std::memory_order_relaxed);
    return false;
}

// step_end: whether the game's rows are wanted at this step (rules set, a watch on the markers not found yet, or a reader
// asked for the snapshot).
bool game_wanted(std::shared_ptr<const RuleSet>* rules, bool* snapshot) {
    if (!g_game_on.load(std::memory_order_relaxed) || g_map_latched) {
        g_show_on = false;
        return false;
    }
    static const auto none = std::make_shared<const RuleSet>();
    if (g_game_rules_on.load(std::memory_order_relaxed)) {
        const uint64_t gen = g_rules_gen.load(std::memory_order_acquire);
        if (gen != g_rules_seen || !g_rules_cached) {
            g_rules_cached = game_rules().get();
            g_rules_seen = gen;
        }
        *rules = g_rules_cached;
    } else {
        *rules = none;
    }
    *snapshot = !(*rules)->rules.empty() || asked_lately(&g_game_asked_ms);
    const bool show = (*rules)->show || hidden_watch().any();
    if (show && g_hidden_ok && g_hidden_state == 0) {
        auto sub = gf::markers::replicateHiddenTest::tap_hiddenTest::modify(g.owner, &on_hidden_test, 0, 0,
                                                                            "markers/ReplicateHiddenTest");
        if (!sub.ok()) {
            g_hidden_state = -1;
            logf(KILN_LOG_WARN, "markers: the mid at the game's hidden-marker test could not be installed (refused): SHOW rules show "
                                "nothing");
            report(kGameHidden, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                   "the mid at the game's hidden-marker test could not be installed: SHOW rules show nothing");
        } else {
            (void)sub.detach();
            g_hidden_state = 1;
            logf(KILN_LOG_INFO, "markers: the game's hidden map markers are listed while a SHOW rule is set (markers.game_hidden)");
        }
    }
    g_show_on = show && g_hidden_state == 1;
    const bool single = g_game_rules_on.load(std::memory_order_relaxed) && marker_rules().any();
    return !(*rules)->rules.empty() || single || g_show_on || *snapshot || g_had_game_rules;
}

struct GameCall {
    uint8_t* ui;
    const RuleSet* rules;
    bool snapshot;
    bool done;  // the list changed (or the snapshot was taken)
    ListState state;
    bool changed = false, refused = false;
    const uint8_t* data = nullptr;  // the list's first row, for the draw's table
};

// The game's rows under game_step's fault guard (C++ objects live here, not in the guarded frame).
void game_apply(GameCall* c) {
    uint64_t count = 0, room = 0;
    c->state = read_list(c->ui, g_layout, &count, &room);
    if (c->state != ListState::Ok) return;
    uint8_t* h = c->ui + g_layout.header;
    uintptr_t at = 0;
    std::memcpy(&at, h, 8);  // read_list checked it is the inline storage right after the header
    uint8_t* data = reinterpret_cast<uint8_t*>(at);
    const bool tail = tail_is_ours(c->ui, g_layout, g_appended, count);
    const uint64_t game = tail ? g_appended.base : count;
    uint64_t kept = 0;
    const uint64_t total = g_game_pass.apply(data, game, count, g_layout, g_game_tag, *c->rules, g_game_visibility,
                                            &kept, &c->changed, &g_marks);
    if (total == kGameRowsRefused) { c->refused = true; return; }
    if (total != count) std::memcpy(h + 8, &total, 8);
    if (tail) {
        g_appended.base = kept; // own rows moved behind the kept game rows; restore may reclaim some of their room
        g_appended.n = total - kept;
    }
    g_slot_types.clear();
    if (g_marks.active() && (g_marks.set()->looks & kDrawLooks)) {
        g_slot_types.resize(static_cast<size_t>(kept));
        for (uint64_t i = 0; i < kept; ++i) std::memcpy(&g_slot_types[i], data + i * g_layout.entry_size + g_layout.type, 4);
    }
    c->data = data;
    c->done = true;
}

bool guarded_game(GameCall* c) {
    __try {
        game_apply(c);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// The picture of a marker type: a kind's, else the icon catalog's.
bool picture_of(uint32_t type, std::array<uint8_t, 16>* image, void*) {
    if (const TypeRecord* r = marker_kinds_now().record(type)) {
        std::memcpy(image->data(), r->data() + TypeField::icon, 16);
        return true;
    }
    const auto catalog = g.catalog ? g.catalog->get() : nullptr;
    const IconRow* icon = catalog ? catalog->by_id(type) : nullptr;
    if (!icon) return false;
    std::memcpy(image->data(), icon->image, 16);
    return true;
}

// v5, after the rows: which rule each marker got for the reader, and what the draw changes for the map.
void marks_step(const GameCall& c) {
    if (c.done && g_marks.active() && (g_marks.set()->looks & kDrawLooks) && marker_looks_on()) {
        draw_looks().publish(c.data, g_layout.entry_size, g_marks.slots(), g_slot_types, &picture_of, nullptr);
        marker_looks_step();
    } else if (draw_looks().any()) {
        draw_looks().clear();
    }
    if (!asked_lately(&g_hits_asked_ms)) return;
    std::vector<KilnMarkerRuleHit> hits;
    g_marks.collect(&hits);
    marker_hits().publish(std::move(hits), ++g_marker_hits_step);
}

struct KindsCall {
    uint8_t* ui;
    bool changed;
};

bool guarded_kinds(KindsCall* c) {
    __try {
        c->changed = marker_kinds_step(c->ui);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void kinds_step(uint8_t* ui) {
    KindsCall c{ui, false};
    if (!guarded_kinds(&c)) return marker_kinds_fault();
    // the rows get a new kind's type at the next Post, so the map has to look again after that one, too
    if (c.changed) g_kinds_refresh = 3;
    if (g_kinds_refresh > 0) {
        --g_kinds_refresh;
        if (g_map_cache) (void)g_map_cache->invalidate_markers(1);
    }
}

void game_step(uint8_t* ui, const RuleSet& rules, bool snapshot) {
    // ui_data may have reset the pass for a replacement UI since game_wanted ran.
    const bool had_marks = g_marks.active();
    if (g_game_rules_on.load(std::memory_order_relaxed)) {
        if (const uint64_t gen = marker_rules().generation(); gen != g_marks_seen) {
            g_marks.use(marker_rules().get());
            g_marks_seen = gen;
        }
    } else if (g_marks.set()) {
        g_marks.use(nullptr);
        g_marks_seen = ~0ull;
    }
    if (had_marks && !g_marks.active()) marker_hits().clear();
    GameCall c{ui, &rules, snapshot, false, ListState::Ok};
    if (!guarded_game(&c)) return latch_map("changing the game's rows of the native map list faulted");
    if (c.state != ListState::Ok) return latch_map("the native map list's header failed its guards (data pointer, capacity or count)");
    if (c.refused) {
        g_game_on = false;
        g_show_on = false;
        game_snapshot().clear();
        draw_looks().clear();
        marker_hits().clear();
        report(kGameRows, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
               "markers.game_visibility: a live game byte is not in this build's translation; no rows were written");
        update_game_rules_row();
        return;
    }
    marks_step(c);
    const bool any_rules = !rules.rules.empty() || g_marks.active() || g_show_on;
    if (c.done && c.changed && (g_had_game_rules || any_rules)) {
        if (!g_map_cache || g_map_cache->invalidate_markers(1) != KILN_OK) update_game_rules_row();
    }
    g_had_game_rules = any_rules;
    if (c.done && snapshot) {
        const auto catalog = g.catalog ? g.catalog->get() : nullptr;
        const uint64_t catalog_id = catalog && g.catalog ? g.catalog->generation() : 0;
        g_snap_updater.update(
            g_game_pass.info(), g_content, catalog_id,
            [&](uint32_t type) -> std::string_view {
                const auto* icon = catalog ? catalog->by_id(type) : nullptr;
                return icon ? std::string_view(icon->alias) : std::string_view{};
            },
            &game_snapshot(), &g_game_step);
    }
}

// ---- the drawn surfaces: world labels and the compass strip (S6) -------------------------------------------------------
// One process-lifetime frame callback reads an immutable snapshot the client Post publishes; it makes no game read and
// calls no author code. Frames are leased from kiln.render only while the snapshot has something to draw.

struct Drawable {
    double from[3] = {0, 0, 0}, to[3] = {0, 0, 0};  // smoothed over 100 ms from the drawn position to the newest
    float height = 0;
    uint32_t rgba = 0xffffffffu;
    uint32_t text_style = 0;
    uint8_t show_icon = 1;
    uint32_t appearance = 0, shape = 0;
    float bar = 0, scale = 1.0f;
    KilnHandle image = 0;
    std::string text;
};
struct FrameSnap {
    std::chrono::steady_clock::time_point at;
    std::vector<Drawable> world, compass;  // best first
};

std::mutex g_frame_mu;  // guards the pointer only; the snapshot itself is immutable
std::shared_ptr<const FrameSnap> g_frame;
bool g_drawn_ok = false;     // kiln.render's camera, kiln.ui's frame callback and screen state
std::string g_drawn_off = "not set up";
uint32_t g_drawn_reason = KILN_CAP_REASON_SERVICE_MISSING;
bool g_screen_ok = false;
KilnHandle g_lease = 0;      // kiln.render acquire_frames while there is something to draw
int g_nameplates_reported = -1;
using RowKey = std::tuple<uint32_t, uint64_t, std::string, std::string>;
struct Segment {
    double from[3], to[3];
};
std::map<RowKey, Segment> g_drawn_at;  // each drawn row's segment in the last snapshot

void publish_frame(std::shared_ptr<const FrameSnap> s) {
    std::lock_guard l(g_frame_mu);
    g_frame = std::move(s);
}

std::shared_ptr<const FrameSnap> frame_snapshot() {
    std::lock_guard l(g_frame_mu);
    return g_frame;
}

void set_lease(bool want) {
    if (!g_render) return;
    if (want && !g_lease) {
        KilnHandle h = 0;
        if (g_render->acquire_frames(g.owner, &h) == KILN_OK) g_lease = h;
    } else if (!want && g_lease) {
        g_render->release(g_lease);
        g_lease = 0;
    }
}

// Inside kiln.ui's frame: only on the play screen (in game or typing in chat), the Kiln menu closed, a fresh camera.
void KILN_CALL on_frame(const KilnUiFrame* f, void*) {
    if (!f || f->menu_open || !g_render || !g_screen_ok) return;
    const auto s = frame_snapshot();
    if (!s || (s->world.empty() && s->compass.empty())) return;
    KilnUiScreen sc{};
    sc.size = sizeof sc;
    if (g_uiapi->screen(&sc) != KILN_OK || !sc.available || sc.ui_state != KILN_UI_STATE_PLAY ||
        (sc.hud_screen != KILN_UI_HUD_INGAME && sc.hud_screen != KILN_UI_HUD_TEXT_CHAT))
        return;
    if (sc.hud_screen == KILN_UI_HUD_INGAME && !f->menu_open && g_gamehud) {
        uint8_t hidden = 0;
        if (g_gamehud->play_hidden(nullptr, &hidden) == KILN_OK && hidden) return;
    }
    KilnRenderCamera c{};
    c.size = sizeof c;
    double fwd[3];
    if (g_render->camera(&c) != KILN_OK || !c.valid || !forward_of(c.rotation, fwd) || !(f->width > 0) || !(f->height > 0)) return;
    static double s_heading = 0;  // the frame callback's own: the last valid heading (initially north)
    s_heading = heading_of(fwd, s_heading);
    const float scale = f->dpi_scale > 0 && std::isfinite(f->dpi_scale) ? f->dpi_scale : 1.0f;
    const double ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - s->at).count();
    const bool styled_ok = has_text_styles(g_render);
    for (const Drawable& d : s->world) {
        if (!world_label_has_draw(d.rgba, d.text, d.text_style, styled_ok)) continue;
        double p[3];
        interpolate(d.from, d.to, ms, p);
        p[1] += d.height;
        float out[3];
        if (!g_render->world_to_screen(p, f->width, f->height, out)) continue;  // behind the near plane
        const double dx = p[0] - c.position[0], dy = p[1] - d.height - c.position[1], dz = p[2] - c.position[2];
        draw_world_label(*g_render, out[0], out[1], scale, d.rgba, d.text, d.text_style, d.show_icon != 0,
                         d.appearance, d.bar, d.image, d.shape, std::sqrt(dx * dx + dy * dy + dz * dz), d.scale);
    }
    if (!s->compass.empty()) {
        const Strip st = strip_of(f->width, scale, static_cast<float>(compass_control().scale()));
        std::array<CompassItem, kCompassBudget> items;
        size_t count = 0;
        for (const Drawable& d : s->compass) {
            if ((d.rgba & 0xffu) == 0) continue;
            if (count == items.size()) break;
            double p[3];
            interpolate(d.from, d.to, ms, p);
            const double dx = p[0] - c.position[0], dy = p[1] - c.position[1], dz = p[2] - c.position[2];
            items[count++] = CompassItem{
                strip_x(st, s_heading, bearing_to(c.position, p[0], p[2])),
                d.rgba,
                d.text,
                std::sqrt(dx * dx + dy * dy + dz * dz),
                d.scale,
            };
        }
        draw_compass_strip(*g_render, st, items.data(), count);
    }
}

void drawn_setup() {
    if (!g_render) {
        g_drawn_off = "needs kiln.render";
        return;
    }
    if (!g.api->feature(str("render.camera"))) {
        g_drawn_off = "needs kiln.render's camera (render.camera) on this build";
        g_drawn_reason = KILN_CAP_REASON_SYMBOL_MISSING;
        return;
    }
    const bool frames = g_uiapi && g_uiapi->header.size >= offsetof(KilnUiApi, subscribe_frame) + sizeof(g_uiapi->subscribe_frame) && g_uiapi->subscribe_frame;
    g_screen_ok = g_uiapi && g_uiapi->header.size >= offsetof(KilnUiApi, screen) + sizeof(g_uiapi->screen) && g_uiapi->screen &&
                  g.api->feature(str("ui.screens"));
    if (!frames || !g_screen_ok) {
        g_drawn_off = !frames ? "needs kiln.ui's frame callback" : "needs kiln.ui's screen state (ui.screens): labels are drawn only on the play screen";
        g_drawn_reason = !frames ? KILN_CAP_REASON_SERVICE_MISSING : KILN_CAP_REASON_SYMBOL_MISSING;
        return;
    }
    KilnHandle h = 0;
    if (g_uiapi->subscribe_frame(g.owner, &on_frame, nullptr, &h) != KILN_OK) {
        g_drawn_off = "kiln.ui refused the frame callback";
        g_drawn_reason = KILN_CAP_REASON_FAULTED;
        return;
    }
    g_drawn_ok = true;
}

void update_nameplates_row() {
    const bool on = g_drawn_ok && g.sw->anchors_client.load();
    if (static_cast<int>(on) == g_nameplates_reported) return;
    g_nameplates_reported = on;
    if (on)
        report(kNameplates, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    else
        report(kNameplates, KILN_CAP_UNAVAILABLE, g_drawn_ok ? KILN_CAP_REASON_SERVICE_MISSING : g_drawn_reason,
               g_drawn_ok ? "needs markers.world and markers.anchors.client (following an entity of the client world)" : g_drawn_off.c_str());
}

void post_frame(const std::vector<uint32_t>& world, const std::vector<uint32_t>& compass) {
    if (!g_drawn_ok) return;
    const auto prev = frame_snapshot();
    const auto now = std::chrono::steady_clock::now();
    const double ms = prev ? std::chrono::duration<double, std::milli>(now - prev->at).count() : 0;
    std::map<RowKey, Segment> drawn;
    auto make = [&](uint32_t i) {
        const ClientRow& r = g_rows[i];
        Drawable d;
        d.to[0] = g_cand[i].x, d.to[1] = g_cand[i].y, d.to[2] = g_cand[i].z;
        RowKey key{r.source, r.publisher_generation, r.ns, r.key};
        // a row drawn before starts where it is drawn right now, so a moving one goes on smoothly; a new one at its point
        if (auto it = g_drawn_at.find(key); it != g_drawn_at.end())
            interpolate(it->second.from, it->second.to, ms, d.from);
        else
            for (int k = 0; k < 3; ++k) d.from[k] = d.to[k];
        d.height = r.rec.height;
        d.rgba = r.rec.rgba;
        d.text_style = r.rec.text_style;
        d.show_icon = r.rec.show_icon;
        d.appearance = r.rec.appearance; d.bar = r.rec.bar; d.image = r.rec.image; d.shape = r.rec.shape;
        d.scale = (r.rec.appearance & KILN_MARKER_APPEAR_SCALE) && r.rec.scale > 0.0f ? r.rec.scale : 1.0f;
        d.text.assign(r.rec.text.data(), r.rec.text.size());
        Segment seg;
        for (int k = 0; k < 3; ++k) seg.from[k] = d.from[k], seg.to[k] = d.to[k];
        drawn[key] = seg;
        return d;
    };
    auto s = std::make_shared<FrameSnap>();
    s->at = now;
    for (uint32_t i : world) s->world.push_back(make(i));
    for (uint32_t i : compass) s->compass.push_back(make(i));
    g_drawn_at.swap(drawn);
    const bool styled_ok = has_text_styles(g_render);
    bool any = false;
    for (const Drawable& d : s->world)
        if (world_label_has_draw(d.rgba, d.text, d.text_style, styled_ok)) {
            any = true;
            break;
        }
    if (!any) {
        for (const Drawable& d : s->compass)
            if ((d.rgba & 0xffu) != 0) {
                any = true;
                break;
            }
    }
    publish_frame(std::move(s));
    set_lease(any);
}

// ---- the game's Remove on a Kiln row (GitHub issue 163) ----------------------------------------------------------------
// The map's context menu offers the game's own Remove for a marker whose type is a custom-pin type, Kiln's rows of such a
// type too. On Remove the map's input handler reads the picked entry's custom-pin handle (markers/MapDeleteRead: mov ebx,
// [r14 + markers/entry.custom_handle]) and queues the UI command that removes that registry pin. A Kiln row's handle is 0
// (encode_entry zeroes the entry), so without this the game removed the player's own pin in slot 0, and the Kiln marker
// came back at the next step. The mid there (feature markers.map_delete, qualified per build) tells a Kiln row apart by
// its place in the list (appended_row_of: one of the rows the list ends with, as written) on the client world's thread,
// does the site's load itself and continues at the push's own null branch (site + 17 + markers/delete.skip: no command
// queued, the menu sound plays); the row leaves the kept rows at once, and the record goes at the next client Post
// (surfaces_apply_deletes): a local one from the store, a received one through the link. Any other entry runs the
// game's code unchanged. docs/re/map.md, "The game's delete of a custom pin".

constexpr char kMapDelete[] = "markers.map_delete";
// kiln-game-value: not a game value: the end of the push's null je inside markers/MapDeleteRead's literal pattern bytes
// (mov ebx, [r14 + d32]: 7, call rel32: 5, test rax, rax: 3, je rel8: 2); the je's displacement is sigdb's markers/delete.skip
constexpr uintptr_t kDeleteJeEnd = 17;
// kiln-game-value: not a game value: Kiln's own bound on the player's deletes waiting for one client Post
constexpr size_t kDeleteQueue = 64;
bool g_delete_guards = false;     // markers.map_delete qualified for this build, its handle inside the entry, the mid in
std::string g_delete_off = "needs the native map list's guards (markers.client_map)";
uint32_t g_delete_reason = KILN_CAP_REASON_SYMBOL_MISSING;
uintptr_t g_delete_to = 0;
uint32_t g_custom_handle = 0;
int g_delete_reported = -1;       // markers.map_delete's last reported state, -1 none
std::string g_delete_reported_text;
std::atomic<bool> g_delete_thread_warned{false};
bool g_delete_link_warned = false;
const KilnClientApi* g_client = nullptr;

// markers.map_delete now: the guards, the mid and markers.map.
void update_delete_row(bool map_on) {
    const TextRow t = map_delete_row(map_on, g_delete_guards, g_delete_reason, g_delete_off.c_str());
    g_delete_on = t.state == KILN_CAP_AVAILABLE;
    if (static_cast<int>(t.state) == g_delete_reported && g_delete_reported_text == t.text) return;
    g_delete_reported = static_cast<int>(t.state);
    g_delete_reported_text = t.text;
    report(kMapDelete, t.state, t.reason, t.text);
}

struct RowOfCall {
    uint8_t* ui;
    const uint8_t* entry;
    int64_t index;
    uint32_t handle;
};

// Which of the list's Kiln rows the picked entry is, and its handle (the site's own load), under a fault guard.
bool guarded_row_of(RowOfCall* c) {
    __try {
        uint64_t count = 0, room = 0;
        if (read_list(c->ui, g_layout, &count, &room) != ListState::Ok) return true;  // not ours to tell apart
        c->index = appended_row_of(c->ui, g_layout, g_appended, count, c->entry);
        if (c->index >= 0) c->handle = *reinterpret_cast<const uint32_t*>(c->entry + g_custom_handle);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// The picked entry is a Kiln row: true (and its handle), after the row left the kept rows and its record was queued. A
// received row whose server does not take deletes stays (true as well: the game's removal of the player's slot-0 pin
// is never run for a Kiln row).
bool take_delete(uintptr_t entry, uint32_t* handle) {
    if (g_map_latched || !g_ui || !g_list_refs) return false;
    RowOfCall c{reinterpret_cast<uint8_t*>(g_ui), reinterpret_cast<const uint8_t*>(entry), -1, 0};
    if (!guarded_row_of(&c) || c.index < 0 || static_cast<size_t>(c.index) >= g_list_refs->size()) return false;
    *handle = c.handle;
    const RowRef& ref = (*g_list_refs)[static_cast<size_t>(c.index)];
    if (ref.source != KILN_MARKER_LOCAL && !link_takes_deletes()) {
        if (!g_delete_link_warned) {
            g_delete_link_warned = true;
            logf(KILN_LOG_WARN, "markers: the player removed a server's marker ('%s' of '%s') on the map, but the server does not "
                                "take player deletes (an older Kiln, or the link is not up): it stays", ref.key.c_str(), ref.ns.c_str());
        }
        return true;
    }
    if (!g_keep_refs) return true;
    const auto& keep = *g_keep_refs;
    const auto it = std::find_if(keep.begin(), keep.end(), [&](const RowRef& k) { return k.same(ref); });
    if (it == keep.end()) return true;  // removed already (a second Remove before the next step)
    const uint32_t j = static_cast<uint32_t>(it - keep.begin());
    if (j >= g_keep.rows.size()) return true;
    if (g_deletes.size() >= kDeleteQueue) return true;  // pathological: it stays this time
    g_deletes.push_back(ref);
    g_keep.erase(j);
    auto rest = std::make_shared<std::vector<RowRef>>(keep);
    rest->erase(rest->begin() + j);
    g_keep_refs = std::move(rest);
    return true;
}

// The mid at the map's Remove (the game's UI frame).
void on_map_delete(gf::markers::mapDeleteRead::tap_deleteRead::ModifyEvent& ev) {
    if (!g_delete_on.load(std::memory_order_relaxed)) return;
    if (g.api->on_world_thread && !g.api->on_world_thread(KILN_WORLD_CLIENT)) {
        if (!g_delete_thread_warned.exchange(true))
            logf(KILN_LOG_WARN, "markers: the game's map Remove ran off the client world's thread: a Kiln marker is not told apart "
                                "there, and the game's Remove runs as before (markers.map_delete)");
        return;
    }
    try {
        uint32_t handle = 0;
        if (!take_delete(reinterpret_cast<uintptr_t>(ev.mapEntry), &handle)) return;
        ev.customHandle = handle;       // the site's own load (a 32-bit mov zero-extends)
        ev.nextIp = reinterpret_cast<void*>(g_delete_to);  // the push's null branch: nothing queued, the menu sound plays
    } catch (...) {           // never into the game; the game's code runs
    }
}

// surfaces_ready, after map_setup: the site, its constants and the mid (a game client with the map list's guards).
void delete_setup() {
    g_client = static_cast<const KilnClientApi*>(g.api->service(str(KILN_CLIENT_SERVICE), KILN_CLIENT_VERSION));
    if (g_client && g_client->header.size < offsetof(KilnClientApi, state) + sizeof g_client->state) g_client = nullptr;
    if (!g_map_guards) return;  // the default text: needs markers.client_map
    const uintptr_t site = gf::markers::mapDeleteRead::tap_deleteRead::address();
    int64_t handle = 0, skip = 0;
    std::string why;
    const bool feature = g.api->feature(str("qualified/markers.map_delete"));
    if (!feature) {
        why = "the game's map Remove is not measured on this game build (markers.map_delete): its Remove on a Kiln marker "
              "is not seen";
    } else if (!gf::markers::mapDeleteRead::tap_deleteRead::is_resolved() || !site ||
               !constant("markers/entry.custom_handle", &handle) || handle < 0 ||
               handle + 4 > static_cast<int64_t>(g_layout.entry_size) || !constant("markers/delete.skip", &skip) || skip <= 0 ||
               skip >= 0x80) {
        why = "markers.map_delete's site or constants did not resolve to the measured layout";
    }
    if (!why.empty()) {
        g_delete_off = why;
        logf(KILN_LOG_WARN, "markers: %s", why.c_str());
        return;
    }
    g_custom_handle = static_cast<uint32_t>(handle);
    g_delete_to = site + kDeleteJeEnd + static_cast<uintptr_t>(skip);
    auto sub = gf::markers::mapDeleteRead::tap_deleteRead::modify(g.owner, &on_map_delete, 0, 0, "markers/MapDeleteRead");
    if (!sub.ok()) {
        g_delete_off = "the mid at the game's map Remove could not be installed: refused";
        g_delete_reason = KILN_CAP_REASON_FAULTED;
        logf(KILN_LOG_WARN, "markers: %s", g_delete_off.c_str());
        return;
    }
    (void)sub.detach();
    g_delete_guards = true;
    logf(KILN_LOG_INFO, "markers: the game's map Remove on a Kiln marker removes that marker and tells its owner (markers.map_delete)");
}

KilnEntity local_player() {
    if (!g_client) return 0;
    KilnClientState st{};
    st.size = sizeof st;
    return g_client->state(&st) == KILN_OK && (st.flags & KILN_CLIENT_LOCAL_PLAYER) ? st.local_player : 0;
}

}  // namespace

void surfaces_ready() {
    if (g.side != KILN_SIDE_CLIENT) {
        static const char kSide[] = "drawn and native map surfaces are a game client's; a server sends markers (markers.send)";
        for (const char* name : {kMap, kCompass, kWorld, kNameplates, kTextStyles, kGameRows, kGameRules, "markers.game_identity", "markers.map_pin_size"}) report(name, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, kSide);
        return;
    }
    g_render = static_cast<const KilnRenderApi*>(g.api->service(str(KILN_RENDER_SERVICE), 1));
    if (g_render && g_render->header.size < offsetof(KilnRenderApi, outline)) g_render = nullptr;
    const auto* hud = static_cast<const KilnUiGameHudApi*>(g.api->service(str(KILN_UI_GAMEHUD_SERVICE), KILN_UI_GAMEHUD_VERSION));
    g_gamehud = hud && hud->header.size >= sizeof(KilnUiGameHudApi) && hud->play_hidden ? hud : nullptr;
    g_uiapi = static_cast<const KilnUiApi*>(g.api->service(str(KILN_UI_SERVICE), KILN_UI_VERSION));
    g_ui_status = g_uiapi && g_uiapi->header.size >= offsetof(KilnUiApi, status) + sizeof(g_uiapi->status) && g_uiapi->status;
    map_setup();
    text_setup();
    color_setup();
    delete_setup();
    update_map_row();
    game_setup(steps_setup());
    pin_size_setup();
    marker_looks_setup();
    marker_kinds_setup();
    drawn_setup();
    for (const char* name : {kCompass, kWorld}) {
        if (g_drawn_ok)
            report(name, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
        else
            report(name, KILN_CAP_UNAVAILABLE, g_drawn_reason, g_drawn_off.c_str());
    }
    if (g_drawn_ok && has_text_styles(g_render))
        report(kTextStyles, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    else
        report(kTextStyles, KILN_CAP_UNAVAILABLE, g_drawn_ok ? KILN_CAP_REASON_SERVICE_MISSING : g_drawn_reason,
               g_drawn_ok ? "needs kiln.render v4 text_styled" : g_drawn_off.c_str());
    g.sw->compass.store(g_drawn_ok);
    g.sw->world.store(g_drawn_ok);
    update_nameplates_row();
}

void surfaces_world(const KilnWorldEvent& e, std::vector<Note>* notes) {
    if (g.side != KILN_SIDE_CLIENT || e.kind != KILN_WORLD_CLIENT) return;
    if (e.event == KILN_WORLD_STOPPING) {
        uint64_t epoch = 0;
        g.store->world_epoch(KILN_WORLD_CLIENT, &epoch);
        g_vis.clear(epoch, notes);
        g_keep.clear();
        g_keep_refs = nullptr;
        g_list_refs = nullptr;
        g_deletes.clear();  // the records went with the world
        g_appended = Appended{};
        g_ui = 0;
        g_ui_epoch = 0;
        map_hits().clear();
        g_show_on = false;
        reset_game_rows();
        // the frame callback draws nothing from here; the lease goes
        compass_control().set_hidden(0);
        publish_frame(nullptr);
        g_drawn_at.clear();
        set_lease(false);
    }
}

void surfaces_client_post(std::vector<Note>* notes) {
    if (g.side != KILN_SIDE_CLIENT) return;
    pin_size_client_post();
    marker_kinds().deliver();  // the filter's changes since the last step, to whoever asked
    g_keep.begin_post();  // post_map keeps what it writes at this Post
    g_keep_refs = nullptr;
    uint64_t epoch = 0;
    g.store->world_epoch(KILN_WORLD_CLIENT, &epoch);
    update_map_row();
    if (g_game_on.load(std::memory_order_relaxed) && !g_map_latched && g_game_retirement && g_map_cache &&
        g_map_refresh_feature &&
        (!g_game_rules_on.load(std::memory_order_relaxed) || (++g_rules_check_ticks & 63) == 0))
        update_game_rules_row();
    update_nameplates_row();
    g.store->snapshot_client(&g_rows);
    if (g_rows.empty() && !g_vis.size() && !g_appended.n) {
        if (compass_control().hidden() != 0) compass_control().set_hidden(0);
        map_hits().publish({}, ++g_hits_step);
        if (g_lease) {
            publish_frame(nullptr);
            g_drawn_at.clear();
            set_lease(false);
        }
        return;
    }
    View v;
    v.world_active = epoch != 0;
    v.cap[kSurfMap] = g.sw->map.load();
    v.cap[kSurfCompass] = g.sw->compass.load();
    v.cap[kSurfWorld] = g.sw->world.load();
    read_view(&v);
    if (v.cap[kSurfMap] && epoch) {
        if (uint8_t* ui = ui_data(epoch)) {
            uint64_t count = 0, room = 0;
            ListState st = ListState::Ok;
            if (!guarded_read(ui, &count, &room, &st)) {
                latch_map("reading the native map list faulted");
            } else if (st != ListState::Ok) {
                latch_map("the native map list's header failed its guards (data pointer, capacity or count)");
            } else {
                v.map_room = static_cast<uint32_t>(room);
            }
            v.cap[kSurfMap] = g.sw->map.load();
        }
    }
    bool limit_active = false;
    if (compass_control().has_limit()) {
        const CompassLimitState lim = compass_control().limit();
        limit_active = lim.active;
        if (lim.active) {
            v.compass_has_max_count = (lim.flags & KILN_MARKER_COMPASS_MAX_COUNT) != 0;
            v.compass_max_count = lim.max_count;
            v.compass_has_max_distance = (lim.flags & KILN_MARKER_COMPASS_MAX_DISTANCE) != 0;
            v.compass_max_distance = lim.max_distance;
            v.compass_has_keep_priority = (lim.flags & KILN_MARKER_COMPASS_KEEP_PRIORITY) != 0;
            v.compass_keep_priority = lim.keep_priority_at_least;
        }
    }
    candidates(g_rows, &g_cand);
    std::vector<uint32_t> order[3];
    uint32_t hidden = 0;
    admit(v, g_cand, &g_adm, order, &hidden);
    const uint32_t next_hidden = limit_active ? hidden : 0;
    if (compass_control().hidden() != next_hidden) compass_control().set_hidden(next_hidden);
    g_vis.step(epoch, g_rows, g_adm, notes);
    const auto changed = marker_kinds().generation() ? marker_kinds().get() : nullptr;
    const auto& kinds = changed ? *changed : marker_kinds_now();
    drop_kinds_off(kinds, &order[kSurfMap]);
    post_map(epoch, order[kSurfMap], kinds);
    post_hits(order[kSurfMap]);
    post_frame(order[kSurfWorld], order[kSurfCompass]);
}

// The player's map Removes since the last client Post (the client world's thread, at the start of its Post).
void surfaces_apply_deletes() {
    if (g.side != KILN_SIDE_CLIENT || g_deletes.empty()) return;
    std::vector<RowRef> list;
    list.swap(g_deletes);
    const uint32_t player = local_player();
    for (const RowRef& d : list) {
        const bool local = d.source == KILN_MARKER_LOCAL;
        const bool ok = local ? g.store->player_delete_local(d.publisher_generation, d.key, player)
                              : link_player_delete(d.ns, d.remote_generation, d.key, d.wire_id, player);
        logf(KILN_LOG_INFO, "markers: the player removed %s marker '%s' of '%s' on the map%s", local ? "the local" : "a server's",
             d.key.c_str(), d.ns.c_str(), ok ? "" : " (it had changed or gone already, or the link went: nothing to tell)");
    }
}

// ---- kiln.markers.map v2's table (markers.cpp) ----

namespace {
bool catalog_has(uint32_t type, void*) {
    const auto c = g.catalog ? g.catalog->get() : nullptr;
    return !c || c->by_id(type) != nullptr;
}
bool icon_known(uint32_t type, void*) { return catalog_has(type, nullptr) || marker_kinds().has(type); }
}  // namespace

KilnResult game_rules_set(KilnOwner owner, const KilnMarkerGameRule* rules, uint32_t count) {
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    const KilnResult rc = check_game_rules(rules, count, &catalog_has, nullptr);
    if (rc != KILN_OK) return rc;
    if (g.side != KILN_SIDE_CLIENT || (count && (!g_game_on.load() || !g_game_rules_on.load())))
        return KILN_ERR_UNAVAILABLE;
    if (count && (!g_map_cache || g_map_cache->invalidate_markers(0) != KILN_OK)) {
        g_game_rules_on = false;
        report(kGameRules, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
               "map.markers.refresh went off: nonempty rules, including Retype, are refused");
        return KILN_ERR_UNAVAILABLE;
    }
    const KilnResult set_rc = game_rules().set(owner, rules, count); // retired check and publication share the retirement/drop mutex
    if (set_rc == KILN_OK) g_rules_gen.fetch_add(1, std::memory_order_release);
    return set_rc;
}

// ---- v5: rules for single markers, the markers not found yet, a mod's own kinds ----

KilnResult marker_rules_set(KilnOwner owner, uint32_t group, const KilnMarkerRule* rules, uint32_t count) {
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    if (const KilnResult rc = check_marker_rules(rules, count, &icon_known, nullptr); rc != KILN_OK) return rc;
    if (g.side != KILN_SIDE_CLIENT || (count && (!g_game_on.load() || !g_game_rules_on.load()))) return KILN_ERR_UNAVAILABLE;
    uint32_t untitled = 0;
    const KilnResult rc = marker_rules().set(owner, group, rules, count, &marker_titles(), &untitled);
    if (untitled)
        logf(KILN_LOG_WARN, "markers: %u map marker rules lost their title: the mods used up the room for different titles in "
                            "this game session (4 MB)", untitled);
    return rc;
}

KilnResult marker_rules_order(KilnOwner owner, uint32_t group, uint64_t* order) {
    if (!owner || !order) return KILN_ERR_INVALID_ARGUMENT;
    *order = marker_rules().order(owner, group);
    return KILN_OK;
}

KilnResult marker_rule_hits_copy(KilnMarkerRuleHit* hits, uint32_t capacity, uint32_t* count, uint64_t* step) {
    if (g.side != KILN_SIDE_CLIENT || !g_game_on) return KILN_ERR_UNAVAILABLE;
    g_hits_asked_ms.store(std::max<uint64_t>(1, steady_ms()), std::memory_order_relaxed);
    return marker_hits().copy(hits, capacity, count, step);
}

KilnResult hidden_watch_set(KilnOwner owner, uint32_t on) {
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    if (g.side != KILN_SIDE_CLIENT || (on && (!g_game_on || !g_hidden_ok || !g_game_retirement))) return KILN_ERR_UNAVAILABLE;
    return hidden_watch().set(owner, on != 0);
}

KilnResult kind_add(KilnOwner owner, const KilnMarkerKind* kind, uint32_t* type) {
    if (!kind || !type) return KILN_ERR_INVALID_ARGUMENT;
    *type = 0;
    const auto catalog = g.side == KILN_SIDE_CLIENT && g.catalog ? g.catalog->get() : nullptr;
    if (!catalog || !g_game_retirement) return KILN_ERR_UNAVAILABLE;
    return marker_kinds().add(owner, *kind, *catalog, type);
}

KilnResult kind_remove(KilnOwner owner, uint32_t type) {
    return owner ? marker_kinds().remove(owner, type) : KILN_ERR_INVALID_ARGUMENT;
}

KilnResult kinds_copy(KilnMarkerKind* kinds, uint32_t capacity, uint32_t* count) {
    return marker_kinds().copy(kinds, capacity, count);
}

KilnResult kind_set_on(uint32_t type, uint32_t on) { return marker_kinds().set_on(type, on != 0, false); }

KilnResult kind_subscribe(KilnOwner owner, KilnMarkerKindFilterFn fn, void* user) {
    return marker_kinds().subscribe(owner, fn, user);
}

IconAnswer icon_answer(uint32_t id, void* ctx) {
    const IconAnswer a = CatalogHolder::check(id, ctx);
    return a == IconAnswer::Unknown && marker_kinds().has(id) ? IconAnswer::Ok : a;
}

KilnResult game_rows_detail_copy(KilnMarkerGameRowDetail* rows, uint32_t capacity, uint32_t* count, uint64_t* step) {
    if (!count || (capacity && (!rows || rows[0].size < sizeof(KilnMarkerGameRowDetail)))) return KILN_ERR_INVALID_ARGUMENT;
    if (g.side != KILN_SIDE_CLIENT || !g_game_on || !g_game_identity) { *count = 0; return KILN_ERR_UNAVAILABLE; }
    g_game_asked_ms.store(std::max<uint64_t>(1, steady_ms()), std::memory_order_relaxed);
    return game_snapshot().copy_detail(rows, capacity, count, step);
}

KilnResult game_rows_copy(KilnMarkerGameRow* rows, uint32_t capacity, uint32_t* count, uint64_t* step) {
    if (g.side != KILN_SIDE_CLIENT || !g_game_on) return KILN_ERR_UNAVAILABLE;
    g_game_asked_ms.store(std::max<uint64_t>(1, steady_ms()), std::memory_order_relaxed);
    return game_snapshot().copy(rows, capacity, count, step);
}

}  // namespace kmk
#endif  // KILN_MARKERS_SURFACES_CACHE_ONLY
