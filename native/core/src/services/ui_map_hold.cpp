// SPDX-License-Identifier: MIT
// gate: binder localMap (the game's world map as this client draws it: held while a mod drags, a marker pointed at or
// selected, client-owned kind localMap, schema/registry/localMap.json; DESIGN 8.1 G15)
// kiln.map since 1.0 (kiln#453 points 1, 4 and 8; abi/services/kiln_map.h "map.hold"): the open world map held still, its
// hover card pointed at a marker, its selected marker read and set, and the card's texts read.
//   raw ui/MapViewportUpdate   the map's mouse and pad input, called by ui/MapInput once per map frame. Goes in with the
//                              first hold. While one lasts Kiln takes the presses and the glide out of the view block,
//                              lets the game's update run without zoom and pad, and answers "no action": no pan, no
//                              click on a free place. Other pan-and-zoom views call the same function with their own view
//                              block: those pass through.
//   raw markers/TooltipTexts   the card's title and text. Goes in with the first read of the card.
// The rest uses what runs anyway: the mid at ui/MapHoverRead (ui_map.cpp's map.hover: rcx = the live map screen, inside
// the map screen's own draw) and the end of the UI frame, where a click a marker took while the map was held is taken
// back before the next ui/MapInput opens its menu. With no hold, point or read, those two calls only store and compare.
// Evidence: sigdb/symbols/client.d/map-hold.json (static only), docs/re/map.md section 17.
#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <utility>
#include <vector>

#include "ui_values_internal.h"

namespace kiln::uivalues {
namespace {

constexpr const char* kHoldRow = "map.hold";
constexpr const char* kSelectRow = "map.select";
constexpr const char* kCardRow = "map.card";

struct HoldSites {
    uintptr_t viewport = 0, texts = 0;
    int64_t view = 0, menu = 0, selected = 0, place = 0, anchor = 0, tooltip = 0;     // in the map screen
    int64_t press = 0, press_last = 0, glide = 0;                                     // in its view block
    int64_t zoom = 0, size = 0, frame = 0, pivot = 0, pan = 0, cursor = 0;
    int64_t cap_off[4] = {}, cap = 0;                                                 // the marker lists, in the play data
    int64_t e_size = 0, e_pos = 0, e_z = 0, e_type = 0, e_tag = 0, e_loca = 0;
};
HoldSites g_hs;                             // map_hold_plan's (inst_mu), read once a plan below is 1
std::atomic<int> g_plan_hold{0}, g_plan_select{0}, g_plan_card{0};  // 0 not planned, 1 planned, -1 off (why says why)
std::atomic<bool> g_hold_wanted{false}, g_hold_hooked{false};       // map.hold's link: asked for, in
std::atomic<bool> g_card_wanted{false}, g_card_hooked{false};       // map.card's

using ViewportFn = void (*)(void* view, void* action, uint8_t suppress);
using TextsFn = void (*)(const void* entry, void* title, void* text, void* colour);
ViewportFn g_viewport_next = nullptr;
TextsFn g_texts_next = nullptr;

struct Hold {
    KilnHandle handle = 0;
    KilnOwner owner = 0;
    uint32_t kind = 0;
    KilnMapPick pick{};
    uint64_t frames = 0;
    uint64_t last_drag = 0;
};
struct HoldState {
    std::vector<Hold> list;  // oldest first
    KilnHandle next = 1;
    std::string why_hold, why_select, why_card;
    uint64_t frames[2] = {};  // map frames each kind acted in
    KilnMapCard card{};       // of the last completed frame
};
std::mutex& hold_mu() {
    static auto* m = new std::mutex;  // never destroyed: the UI thread may run a link while the process ends
    return *m;
}
HoldState& holds() {
    static auto* s = new HoldState;
    return *s;
}

// What the links and the frame's end read without the lock.
std::atomic<uint32_t> g_inputs{0}, g_points{0};  // holds and points alive
std::atomic<uint32_t> g_tail{0};                 // map frames without input left after the last hold
std::atomic<bool> g_open{false};                 // the map screen drew in the last completed UI frame
std::atomic<uintptr_t> g_screen{0};              // the map screen of the last map frame, 0 with the map closed
std::atomic<uintptr_t> g_view{0};                // its view block (while the map is held)
std::atomic<uint8_t> g_menu{0};                  // its open sub-menu (while the map is held)
std::atomic<bool> g_input_acts{false}, g_point_acts{false};
uint64_t g_generation = 0;                       // the map screen the holds belong to (the UI thread's)

// The UI thread's.
uintptr_t t_live_screen = 0;
uintptr_t t_pointed = 0;     // the entry Kiln made the card's in this frame
uintptr_t t_card_entry = 0;  // the entry this frame's card is about, until its texts came
KilnMapCard t_card{};        // this frame's
struct Found {               // the pointed marker's place in the game's lists, checked again each frame with one read
    KilnHandle handle = 0;
    uint32_t list = 0;
    uint64_t index = 0;
    uint32_t wait = 0;       // frames until the lists are searched again after a miss
};
Found t_found;

uintptr_t at(uintptr_t base, int64_t off) { return base + static_cast<uintptr_t>(off); }
bool client_side() { return env().client_side && env().client_side(); }

void recount_locked(const HoldState& s) {
    uint32_t inputs = 0, points = 0;
    for (const Hold& h : s.list) (h.kind == KILN_MAP_HOLD_INPUT ? inputs : points) += 1;
    // the last hold ends: the button's release still has to go past the map
    if (g_inputs.load() && !inputs) g_tail = g_open.load() ? KILN_MAP_HOLD_TAIL : 0u;
    g_inputs = inputs;
    g_points = points;
}
void end_all() {
    std::lock_guard lk(hold_mu());
    HoldState& s = holds();
    s.list.clear();
    recount_locked(s);
    g_tail = 0;
    g_view = 0;
    g_menu = 0;
    g_input_acts = false;
    g_point_acts = false;
}

bool held() { return g_inputs.load(std::memory_order_acquire) != 0 || g_tail.load(std::memory_order_acquire) != 0; }

// Takes marked presses, drags and the glide out of the view block: without a press the game pans nothing and a release
// is no click.
bool clear_press(uintptr_t view) {
    const std::array<uint8_t, 16> zero{};
    const size_t n = static_cast<size_t>(g_hs.press_last - g_hs.press + 1);  // the plan keeps it within 16
    return env().write(at(view, g_hs.press), zero.data(), n) && env().write(at(view, g_hs.glide), zero.data(), 16);
}

void hold_fault(const char* what) {
    g_plan_hold.store(-1, std::memory_order_release);
    end_all();
    {
        std::lock_guard lk(hold_mu());
        holds().why_hold = std::string("map.hold: ") + what + " failed: the map can't be held until the game restarts";
    }
    logf(KILN_LOG_ERROR, "kiln.map: %s failed: map.hold is off until the game restarts", what);
    if (env().row_off) env().row_off(kHoldRow, "writing the world map's input state failed (kiln.log)");
}

void hk_viewport(void* view, void* action, uint8_t suppress) {
    const uintptr_t v = reinterpret_cast<uintptr_t>(view);
    if (!held() || !v || v != g_view.load(std::memory_order_acquire) || g_menu.load(std::memory_order_acquire) ||
        g_plan_hold.load(std::memory_order_acquire) != 1)
        return g_viewport_next(view, action, suppress);
    const bool before = clear_press(v);
    g_viewport_next(view, action, 1);  // the cursor, the size and the bounds go on; no zoom, no pad
    const uint16_t none = 0;
    if (!before || !clear_press(v) || !env().write(reinterpret_cast<uintptr_t>(action), &none, sizeof none))
        hold_fault("writing the map's input state");
}

// ---- the game's marker lists ----

struct EntryNow {
    uintptr_t at = 0;
    KilnMapMarker m{};
};

// kiln-game-value: not a game value: 32.32 fixed point, the list entry's position format (docs/re/map.md, MapEntry)
constexpr double kFixed = 4294967296.0;

bool parse_entry(const uint8_t* raw, KilnMapMarker* m) {
    int64_t xy[2] = {}, z = 0;
    std::memcpy(xy, raw + g_hs.e_pos, sizeof xy);
    std::memcpy(&z, raw + g_hs.e_z, sizeof z);
    std::memcpy(&m->type, raw + g_hs.e_type, 4);
    std::memcpy(&m->marker, raw + g_hs.e_tag, 4);
    std::memcpy(&m->name, raw + g_hs.e_loca, 4);
    m->x = static_cast<double>(xy[0]) / kFixed;
    m->y = static_cast<double>(xy[1]) / kFixed;
    m->z = static_cast<double>(z) / kFixed;
    m->flags = KILN_MAP_MARKER_FOUND;
    return m->type != 0;
}
constexpr size_t kEntryMax = 0x100;  // the plan refuses a larger entry
bool read_entry(uintptr_t e, KilnMapMarker* m) {
    std::array<uint8_t, kEntryMax> raw;
    return e && env().read(raw.data(), e, static_cast<size_t>(g_hs.e_size)) && parse_entry(raw.data(), m);
}

bool fits(const KilnMapPick& p, const KilnMapMarker& m, double* d2) {
    if ((p.type && m.type != p.type) || (p.marker && m.marker != p.marker)) return false;
    const double dx = m.x - p.x, dz = m.z - p.z;
    *d2 = dx * dx + dz * dz;
    return *d2 <= static_cast<double>(p.radius) * p.radius;
}

// One list's entries and count: {entries*, count, capacity} ends at the capacity's offset.
bool list_of(uintptr_t play, uint32_t i, uintptr_t* data, uint64_t* count) {
    struct Header { uintptr_t data; uint64_t count, capacity; } h{};
    if (!play || !game_read(at(play, g_hs.cap_off[i] - 16), &h) || !h.data ||
        h.count > h.capacity || h.capacity > static_cast<uint64_t>(g_hs.cap)) return false;
    *data = h.data;
    *count = h.count;
    return true;
}

bool in_list(uintptr_t play, uintptr_t e) {
    const size_t size = static_cast<size_t>(g_hs.e_size);
    for (uint32_t i = 0; i < 4; ++i) {
        uintptr_t data = 0;
        uint64_t count = 0;
        if (list_of(play, i, &data, &count) && e >= data && (e - data) % size == 0 && (e - data) / size < count)
            return true;
    }
    return false;
}

// A map entry is a reusable slot. Remember the entry Kiln selected until the game or player takes over.
constexpr uint32_t kPlaceList = 4;  // in none of the four lists: the free place inside the map screen
struct Selected {
    uintptr_t screen = 0, play = 0, entry = 0;
    uint32_t list = 0;
    uint64_t index = 0;
    std::array<uint8_t, kEntryMax> row{};
};
Selected t_selected;

bool still_selected(uintptr_t screen, uintptr_t e, uint8_t menu) {
    const Selected& s = t_selected;
    if (!s.entry || s.screen != screen || s.entry != e ||
        (menu != KILN_MAP_MENU_NONE && menu != KILN_MAP_MENU_MARKER)) {
        t_selected = {};
        return true;
    }
    const uintptr_t play = map_play_data();
    if (s.list == kPlaceList && play == s.play) return true;  // part of the screen: no other entry takes its slot
    uintptr_t data = 0;
    uint64_t count = 0;
    std::array<uint8_t, kEntryMax> now{};
    // The prefix has entity, tag, position and type. On the custom list compare the pin handle too, even
    // when a player puts an identical pin in the old one's place. No marker text pointer is followed.
    const size_t bytes = static_cast<size_t>(s.list == 1 ? g_hs.e_size : g_hs.e_type + 4);
    if (play == s.play && list_of(play, s.list, &data, &count) && s.index < count &&
        data + s.index * g_hs.e_size == e && env().read(now.data(), e, bytes) &&
        !std::memcmp(now.data(), s.row.data(), bytes)) return true;
    const uintptr_t zero = 0;
    const uint8_t none = KILN_MAP_MENU_NONE;
    if (play == s.play && env().write(at(screen, g_hs.selected), &zero, sizeof zero) && menu == KILN_MAP_MENU_MARKER)
        env().write(at(screen, g_hs.menu), &none, sizeof none);
    t_selected = {};
    return false;
}

// The nearest entry the pick fits (all four lists, 32 entries a read). Only when a mod asks, or a pointed marker's place
// in its list changed.
bool find_entry(const KilnMapPick& p, EntryNow* out, uint32_t* list, uint64_t* index) {
    const uintptr_t play = map_play_data();
    if (!play) return false;
    constexpr uint64_t kChunk = 32;
    static auto* raw = new std::array<uint8_t, kChunk * kEntryMax>;  // the UI thread's
    const size_t size = static_cast<size_t>(g_hs.e_size);
    double best = 0;
    bool found = false;
    for (uint32_t i = 0; i < 4; ++i) {
        uintptr_t data = 0;
        uint64_t count = 0;
        if (!list_of(play, i, &data, &count)) continue;
        for (uint64_t k = 0; k < count; k += kChunk) {
            const uint64_t n = std::min(kChunk, count - k);
            if (!env().read(raw->data(), data + k * size, n * size)) break;
            for (uint64_t j = 0; j < n; ++j) {
                KilnMapMarker m{};
                double d2 = 0;
                if (!parse_entry(raw->data() + j * size, &m) || !fits(p, m, &d2) || (found && d2 >= best)) continue;
                found = true;
                best = d2;
                *out = {data + (k + j) * size, m};
                *list = i;
                *index = k + j;
            }
        }
    }
    return found;
}

// Where the card and a marker's menu stand: a small square on the marker, as the game writes for the entry it draws
// (MapCanvas: point * zoom + pivot + half the frame - pan, the map's metres with y down).
bool write_anchor(uintptr_t screen, uintptr_t view, const KilnMapMarker& m) {
    float zoom = 0, size[2] = {}, frame[2] = {}, pivot[2] = {}, pan[2] = {};
    if (!game_read(at(view, g_hs.zoom), &zoom) || !env().read(size, at(view, g_hs.size), sizeof size) ||
        !env().read(frame, at(view, g_hs.frame), sizeof frame) ||
        !env().read(pivot, at(view, g_hs.pivot), sizeof pivot) || !env().read(pan, at(view, g_hs.pan), sizeof pan))
        return false;
    // kiln-game-value: not a game value: about a marker's icon at the usual zoom, UI units
    constexpr float kSide = 40;
    const float cx = static_cast<float>(m.x) * zoom + pivot[0] + frame[0] * 0.5f - pan[0];
    const float cy = (size[1] - static_cast<float>(m.z)) * zoom + pivot[1] + frame[1] * 0.5f - pan[1];
    if (!std::isfinite(cx) || !std::isfinite(cy)) return false;
    const float rect[4] = {cx - kSide / 2, cy - kSide / 2, kSide, kSide};
    return env().write(at(screen, g_hs.anchor), rect, sizeof rect);
}

// The newest point's marker becomes the card's when the cursor is on none and no menu of the map is open.
bool point_now(uintptr_t screen) {
    Hold h;
    {
        std::unique_lock lk(hold_mu(), std::try_to_lock);
        if (!lk) return false;
        const auto& l = holds().list;
        const auto it = std::find_if(l.rbegin(), l.rend(), [](const Hold& x) { return x.kind == KILN_MAP_HOLD_POINT; });
        if (it == l.rend()) return false;
        h = *it;
    }
    uint8_t menu = 0;
    uintptr_t tip = 0, view = 0;
    if (!game_read(at(screen, g_hs.menu), &menu) || menu || !game_read(at(screen, g_hs.tooltip), &tip) || tip ||
        !game_read(at(screen, g_hs.view), &view) || !view)
        return false;
    EntryNow e;
    bool ok = false;
    if (t_found.handle == h.handle && !t_found.wait) {  // still where it was?
        uintptr_t data = 0;
        uint64_t count = 0;
        double d2 = 0;
        const uintptr_t play = map_play_data();
        if (play && list_of(play, t_found.list, &data, &count) && t_found.index < count) {
            e.at = data + t_found.index * static_cast<uintptr_t>(g_hs.e_size);
            ok = read_entry(e.at, &e.m) && fits(h.pick, e.m, &d2);
        }
    }
    if (!ok) {
        if (t_found.handle == h.handle && t_found.wait) {
            --t_found.wait;
            return false;
        }
        t_found = {};
        t_found.handle = h.handle;
        ok = find_entry(h.pick, &e, &t_found.list, &t_found.index);
        if (!ok) t_found.wait = 30;  // not on the map: look again about twice a second
    }
    if (!ok || !write_anchor(screen, view, e.m) || !env().write(at(screen, g_hs.tooltip), &e.at, sizeof e.at)) return false;
    t_pointed = e.at;
    std::unique_lock lk(hold_mu(), std::try_to_lock);
    if (!lk) return true;
    for (Hold& x : holds().list)
        if (x.handle == h.handle) ++x.frames;
    ++holds().frames[1];
    return true;
}

// ---- the card's texts ----

// Copies one of the game's texts ({chars, length, hash}) up to `room` - 1 bytes, cut at a whole character.
void copy_text(uintptr_t text, char* out, size_t room) {
    uintptr_t p = 0;
    uint64_t n = 0;
    out[0] = 0;
    if (!text || !game_read(text, &p) || !game_read(text + 8, &n) || !p || !n) return;
    size_t k = static_cast<size_t>(std::min<uint64_t>(n, room - 1));
    if (!env().read(out, p, k)) {
        out[0] = 0;
        return;
    }
    if (k < n) {  // the byte after the cut may continue a character: drop the whole character then
        uint8_t next = 0;
        if (game_read(p + k, &next) && (next & 0xc0) == 0x80) {
            while (k > 0 && (static_cast<unsigned char>(out[k - 1]) & 0xc0) == 0x80) --k;
            if (k > 0) --k;
        }
    }
    out[k] = 0;
}

void hk_texts(const void* entry, void* title, void* text, void* colour) {
    g_texts_next(entry, title, text, colour);
    // the function also fills the head of a marker's menu: only the first call for this frame's card counts
    if (!entry || reinterpret_cast<uintptr_t>(entry) != t_card_entry) return;
    t_card_entry = 0;
    KilnMapCard c{};
    if (!read_entry(reinterpret_cast<uintptr_t>(entry), &c.marker)) return;
    copy_text(reinterpret_cast<uintptr_t>(title), c.title, sizeof c.title);
    copy_text(reinterpret_cast<uintptr_t>(text), c.text, sizeof c.text);
    // the game draws no card without a title
    t_card = c.title[0] ? c : KilnMapCard{};
}

// ---- plan ----

struct Need {
    const char* name;
    int64_t* out;
    int64_t hi;
};
std::string plan_row(const char* row, bool hover, const std::vector<Need>& need) {
    std::string q;
    if (!env().row_available || !env().row_available(row)) return std::string(row) + " did not resolve on this build";
    if (!env().qualified || !env().qualified(row, &q))
        return q.empty() ? std::string(row) + " is not qualified for this build" : q;
    if (!env().write) return std::string(row) + ": this kiln-core cannot write the game's memory";
    if (!hover) return std::string(row) + ": map.hover is off on this build, and with it the live map screen";
    for (const Need& n : need)
        if (!env().constant(n.name, n.out) || *n.out < 0 || *n.out > n.hi)
            return std::string(row) + ": " + n.name + " did not resolve or looks wrong";
    return {};
}
void set_plan(std::atomic<int>* plan, std::string* why, std::string text) {
    if (!text.empty()) logf(KILN_LOG_INFO, "kiln.map: %s", text.c_str());
    {
        std::lock_guard lk(hold_mu());
        *why = std::move(text);
        plan->store(why->empty() ? 1 : -1, std::memory_order_release);
    }
}

bool pick_ok(const KilnMapPick* p) {
    // kiln-game-value: not a game value: Kiln's bound for a map position, metres
    constexpr double kFar = 1e7;
    return p && p->size >= sizeof(KilnMapPick) && std::isfinite(p->x) && std::isfinite(p->z) && std::fabs(p->x) <= kFar &&
           std::fabs(p->z) <= kFar && std::isfinite(p->radius) && p->radius > 0 && p->radius <= 1000;
}

bool is_place(const KilnMapPick* p) { return p && p->size >= sizeof(KilnMapPick) && p->radius == 0 && !p->type && !p->marker; }

// The free place the player last clicked, as the game keeps it: its position inside the map screen, and the click in the
// view block, from which the map's draw writes that position while nothing is selected.
bool write_place(uintptr_t screen, uintptr_t view, double x, double z, const float cursor[2]) {
    const uintptr_t e = at(screen, g_hs.place);
    const int64_t xy[2] = {static_cast<int64_t>(x * kFixed), 0}, deep = static_cast<int64_t>(z * kFixed);
    return env().write(at(e, g_hs.e_pos), xy, sizeof xy) && env().write(at(e, g_hs.e_z), &deep, sizeof deep) &&
           env().write(at(view, g_hs.cursor), cursor, 2 * sizeof(float));
}

KilnResult no_select(uint32_t* why, uint32_t reason, KilnResult rc) {
    if (why) *why = reason;
    return rc;
}

}  // namespace

// plan_map (inst_mu; nothing patched). hover: map.hover is planned, its mid gives the live map screen.
void map_hold_plan(bool hover) {
    HoldSites s;
    std::string hold = plan_row(kHoldRow, hover,
                                {{"map/screen.view", &s.view, 0x1000}, {"map/screen.menu", &s.menu, 0x1000},
                                 {"map/screen.selected", &s.selected, 0x100000}, {"map/screen.tooltip", &s.tooltip, 0x1000},
                                 {"map/view.press", &s.press, 0x1000}, {"map/view.press_last", &s.press_last, 0x1000},
                                 {"map/view.glide", &s.glide, 0x1000}});
    if (hold.empty() && (s.press_last < s.press || s.press_last - s.press >= 16))
        hold = "map.hold: the view block's press marks look wrong on this build";
    if (hold.empty() && !sig_symbol("ui/MapViewportUpdate", &s.viewport))
        hold = "map.hold: ui/MapViewportUpdate did not resolve";
    std::string select = plan_row(
        kSelectRow, hover,
        {{"map/screen.view", &s.view, 0x1000}, {"map/screen.menu", &s.menu, 0x1000},
         {"map/screen.selected", &s.selected, 0x100000}, {"map/screen.place", &s.place, 0x1000},
         {"map/screen.anchor", &s.anchor, 0x1000}, {"map/screen.tooltip", &s.tooltip, 0x1000},
         {"map/view.zoom", &s.zoom, 0x1000}, {"map/view.size", &s.size, 0x1000}, {"map/view.frame", &s.frame, 0x1000},
         {"map/view.pivot", &s.pivot, 0x1000}, {"map/view.pan", &s.pan, 0x1000}, {"map/view.cursor", &s.cursor, 0x1000},
         {"markers/main.capacity_offset", &s.cap_off[0], 0x1000000},
         {"markers/custom.capacity_offset", &s.cap_off[1], 0x1000000},
         {"markers/special.capacity_offset", &s.cap_off[2], 0x1000000},
         {"markers/labels.capacity_offset", &s.cap_off[3], 0x1000000}, {"markers/list.capacity", &s.cap, 0x10000},
         {"markers/entry.size", &s.e_size, kEntryMax}, {"markers/entry.position", &s.e_pos, 0x38},
         {"markers/entry.z", &s.e_z, 0x40}, {"markers/entry.type", &s.e_type, 0x40}, {"markers/entry.tag", &s.e_tag, 0x40},
         {"map/entry.loca", &s.e_loca, 0x40}});
    if (select.empty() && (s.e_size < 0x48 || std::any_of(std::begin(s.cap_off), std::end(s.cap_off),
                                                          [](int64_t o) { return o < 16 || (o & 7); })))
        select = "map.select: the marker lists' offsets look wrong on this build";
    std::string card = plan_row(
        kCardRow, hover,
        {{"map/screen.tooltip", &s.tooltip, 0x1000}, {"markers/entry.position", &s.e_pos, 0x38},
         {"markers/entry.z", &s.e_z, 0x40}, {"markers/entry.type", &s.e_type, 0x40}, {"markers/entry.tag", &s.e_tag, 0x40},
         {"map/entry.loca", &s.e_loca, 0x40}});
    if (card.empty() && !sig_symbol("markers/TooltipTexts", &s.texts)) card = "map.card: markers/TooltipTexts did not resolve";
    if (s.e_size < 0x48 || s.e_size > static_cast<int64_t>(kEntryMax)) s.e_size = 0x48;  // the card's read of one entry
    g_hs = s;
    HoldState& st = holds();
    set_plan(&g_plan_hold, &st.why_hold, std::move(hold));
    set_plan(&g_plan_select, &st.why_select, std::move(select));
    set_plan(&g_plan_card, &st.why_card, std::move(card));
}

// install_map: the hover card's mid is not in after all.
void map_hold_no_screen() {
    const char* text = "hooking the map's hover-card read failed, and with it the live map screen (kiln.log)";
    HoldState& st = holds();
    const std::pair<std::atomic<int>*, std::string*> rows[] = {
        {&g_plan_hold, &st.why_hold}, {&g_plan_select, &st.why_select}, {&g_plan_card, &st.why_card}};
    for (const auto& [plan, why] : rows)
        if (plan->load() == 1) set_plan(plan, why, text);
}

// Each UI tick once installed: the links a mod asked for.
void map_hold_tick() {
    if (g_hold_wanted.load(std::memory_order_acquire) && !g_hold_hooked.load() && g_plan_hold.load() == 1) {
        const KilnResult rc = env().hook_raw
            ? env().hook_raw(g_hs.viewport, "map.hold/MapViewportUpdate", 0, reinterpret_cast<void*>(&hk_viewport),
                             reinterpret_cast<void**>(&g_viewport_next))
            : KILN_ERR_UNAVAILABLE;
        if (rc == KILN_OK && g_viewport_next) {
            g_hold_hooked = true;
            logf(KILN_LOG_INFO, "kiln.map: a mod holds the world map (map.hold)");
        } else {
            hold_fault("hooking the map's input");
        }
    }
    if (g_card_wanted.load(std::memory_order_acquire) && !g_card_hooked.load() && g_plan_card.load() == 1) {
        const KilnResult rc = env().hook_raw
            ? env().hook_raw(g_hs.texts, "map.card/TooltipTexts", 0, reinterpret_cast<void*>(&hk_texts),
                             reinterpret_cast<void**>(&g_texts_next))
            : KILN_ERR_UNAVAILABLE;
        if (rc == KILN_OK && g_texts_next) {
            g_card_hooked = true;
        } else {
            set_plan(&g_plan_card, &holds().why_card, "map.card: hooking the hover card's texts failed (kiln.log)");
            if (env().row_off) env().row_off(kCardRow, "hooking the hover card's texts failed (kiln.log)");
        }
    }
}

void map_hold_begin() {
    t_live_screen = 0;
    if (!t_selected.entry && !held() && !g_points.load()) return;
    // MapInput takes the pointer before calling the viewport update. A check in that hook is already too late.
    const uintptr_t screen = g_screen.load();
    if (!screen || !map_same_session() || !map_play_data()) return map_hold_frame(false, 0);
    uint8_t menu = 0;
    if (!game_read(at(screen, g_hs.menu), &menu)) return map_hold_frame(false, 0);
    if (t_selected.entry) {
        uintptr_t e = 0;
        if (!game_read(at(screen, g_hs.selected), &e)) return map_hold_frame(false, 0);
        still_selected(screen, e, menu);
    }
    if (held()) {
        uintptr_t view = 0;
        if (!game_read(at(screen, g_hs.view), &view) || !view) return map_hold_frame(false, 0);
        g_view = view;
        g_menu = menu;
    }
}

// The hover card's entry, inside the map screen's own draw, before Kiln's and the game's read of the card's marker.
void map_hold_card(uintptr_t screen) {
    t_live_screen = screen;
    if (g_open.load() && g_screen.load() != screen) {
        g_open = false;
        end_all();
        t_selected = {};
    }
    if (g_points.load(std::memory_order_acquire)) {
        const bool acts = g_plan_select.load() == 1 && point_now(screen);
        g_point_acts.store(acts, std::memory_order_release);
    }
    if (g_card_hooked.load(std::memory_order_acquire) && !game_read(at(screen, g_hs.tooltip), &t_card_entry)) t_card_entry = 0;
}

// After each UI frame. open: the map screen drew in it; generation: which one (another number: closed and opened again,
// another screen, another world).
void map_hold_frame(bool open, uint64_t generation) {
    open = open && t_live_screen;
    const uintptr_t screen = open ? t_live_screen : 0;
    if (t_pointed) {  // the card is drawn: the game's next input must not take the marker for one under the cursor
        uintptr_t tip = 0;
        const uintptr_t zero = 0;
        if (screen && game_read(at(screen, g_hs.tooltip), &tip) && tip == t_pointed)
            env().write(at(screen, g_hs.tooltip), &zero, sizeof zero);
        t_pointed = 0;
    }
    const bool was = g_open.load(std::memory_order_relaxed);
    if (was && (!open || generation != g_generation)) {
        g_open = false;  // a worker cannot add a hold between the sweep and closing the screen
        end_all();
        t_selected = {};
        t_found = {};
    }
    if (g_card_hooked.load(std::memory_order_relaxed)) {
        std::lock_guard lk(hold_mu());
        holds().card = open ? t_card : KilnMapCard{};
        t_card = {};
        t_card_entry = 0;
    }
    g_generation = generation;
    g_screen.store(screen, std::memory_order_release);
    g_open.store(open, std::memory_order_release);
    if (!open || !held()) return;
    uintptr_t view = 0, zero = 0;
    uint8_t menu = 0;
    if (!game_read(at(screen, g_hs.view), &view) || !view || !game_read(at(screen, g_hs.menu), &menu)) return end_all();
    g_view.store(view, std::memory_order_release);
    g_menu.store(menu, std::memory_order_release);
    // A marker drawn in this frame may have taken a click: its menu would open at the next input. The card's marker goes
    // too, so that a key pressed while the map is held acts on none. The card itself is drawn already.
    uintptr_t selected = 0;
    const bool explicit_pick = t_selected.entry && game_read(at(screen, g_hs.selected), &selected) && selected == t_selected.entry;
    if (!menu && ((!explicit_pick && !env().write(at(screen, g_hs.selected), &zero, sizeof zero)) ||
                  !env().write(at(screen, g_hs.tooltip), &zero, sizeof zero)))
        return hold_fault("writing the map's selected marker");
    const bool acts = !menu && g_hold_hooked.load() && g_inputs.load() != 0;
    g_input_acts.store(acts, std::memory_order_release);
    if (g_inputs.load() == 0) {
        uint32_t left = g_tail.load();
        if (left && !map_mouse_held()) g_tail.compare_exchange_strong(left, left - 1);
    } else if (acts) {
        const uint64_t now = env().tick_ms ? env().tick_ms() : 0;
        const bool down = map_mouse_held();
        std::unique_lock lk(hold_mu(), std::try_to_lock);
        if (!lk) return;
        for (Hold& h : holds().list) {
            if (h.kind != KILN_MAP_HOLD_INPUT) continue;
            ++h.frames;
            if (down || !h.last_drag) h.last_drag = now;
        }
        // A mod that never disposes a hold cannot keep a responsive map locked after the drag.
        if (std::erase_if(holds().list, [now](const Hold& h) {
                return h.kind == KILN_MAP_HOLD_INPUT && now > h.last_drag && now - h.last_drag >= 30000;
            })) recount_locked(holds());
        ++holds().frames[0];
    }
}

void map_hold_owner_retired(KilnOwner owner) {
    std::lock_guard lk(hold_mu());
    HoldState& s = holds();
    if (std::erase_if(s.list, [owner](const Hold& h) { return h.owner == owner; })) recount_locked(s);
}

void map_hold_reset_for_tests() {
    std::lock_guard lk(hold_mu());
    holds() = HoldState{};
    g_hs = HoldSites{};
    g_plan_hold = g_plan_select = g_plan_card = 0;
    g_hold_wanted = g_hold_hooked = g_card_wanted = g_card_hooked = false;
    g_viewport_next = nullptr;
    g_texts_next = nullptr;
    g_inputs = g_points = g_tail = 0;
    g_open = g_input_acts = g_point_acts = false;
    g_screen = g_view = 0;
    g_menu = 0;
    g_generation = 0;
    t_live_screen = 0;
    t_selected = {};
    t_pointed = t_card_entry = 0;
    t_card = {};
    t_found = {};
}

KilnResult KILN_CALL map_hold(KilnOwner owner, const KilnMapPick* pick, KilnHandle* out) {
    try {
        if (!owner || !out || (pick && !pick_ok(pick))) return KILN_ERR_INVALID_ARGUMENT;
        std::atomic<int>& plan = pick ? g_plan_select : g_plan_hold;
        if (!client_side() || !map_native_ensure() || plan.load(std::memory_order_acquire) != 1) return KILN_ERR_UNAVAILABLE;
        std::lock_guard lk(hold_mu());
        // under the lock: a retirement's sweep either sees this entry or happened before
        if (env().owner_alive && !env().owner_alive(owner)) return KILN_ERR_REVOKED;
        if (plan.load(std::memory_order_acquire) != 1) return KILN_ERR_UNAVAILABLE;
        const uintptr_t screen = g_screen.load(std::memory_order_acquire);
        if (!g_open.load(std::memory_order_acquire) || !screen) return KILN_ERR_NOT_FOUND;
        HoldState& s = holds();
        Hold h;
        h.handle = s.next++;
        h.owner = owner;
        h.kind = pick ? KILN_MAP_HOLD_POINT : KILN_MAP_HOLD_INPUT;
        if (pick) {
            h.pick = *pick;
            h.pick.size = sizeof h.pick;
        }
        if (!pick) g_hold_wanted.store(true, std::memory_order_release);
        s.list.push_back(h);
        recount_locked(s);
        *out = h.handle;
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL map_hold_remove(KilnHandle hold) {
    try {
        std::lock_guard lk(hold_mu());
        HoldState& s = holds();
        if (!hold || !std::erase_if(s.list, [hold](const Hold& h) { return h.handle == hold; })) return KILN_ERR_NOT_FOUND;
        recount_locked(s);
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL map_hold_info(KilnHandle hold, KilnMapHoldInfo* out) {
    try {
        if (!out || out->size < sizeof(KilnMapHoldInfo) ||
            (!hold && out->kind != KILN_MAP_HOLD_INPUT && out->kind != KILN_MAP_HOLD_POINT))
            return KILN_ERR_INVALID_ARGUMENT;
        const bool on = client_side() && map_native_ensure();
        KilnMapHoldInfo r{};
        r.size = sizeof r;
        r.kind = out->kind;
        std::string why;
        {
            std::lock_guard lk(hold_mu());
            const HoldState& s = holds();
            const Hold* newest = nullptr;
            if (hold) {
                for (const Hold& h : s.list)
                    if (h.handle == hold) newest = &h;
                if (!newest || (env().owner_alive && !env().owner_alive(newest->owner))) return KILN_ERR_NOT_FOUND;
                r.kind = newest->kind;
            }
            const bool input = r.kind == KILN_MAP_HOLD_INPUT;
            for (const Hold& h : s.list) {
                if (h.kind != r.kind) continue;
                ++r.holds;
                if (!hold) newest = &h;
            }
            if (newest) {
                r.owner = newest->owner;
                r.pick = newest->pick;
            }
            r.frames = hold ? newest->frames : s.frames[input ? 0 : 1];
            const int plan = (input ? g_plan_hold : g_plan_select).load(std::memory_order_acquire);
            if (!client_side()) why = "the world map is a game client's";
            else if (plan < 0) why = input ? s.why_hold : s.why_select;
            else if (!on) why = map_refused() ? "kiln.map's map view is off on this build (kiln.log says why)"
                                              : "the map view or its UI tick is unavailable";
            // holds all act at once, of several points only the newest one does
            KilnHandle top = 0;
            for (const Hold& h : s.list)
                if (h.kind == r.kind) top = h.handle;
            const bool shows = input || !hold || hold == top;
            r.state = !why.empty() ? KILN_MAP_HOLD_OFF
                      : !r.holds   ? KILN_MAP_HOLD_NONE
                      : shows && (input ? g_input_acts : g_point_acts).load() ? KILN_MAP_HOLD_ACTIVE
                                                                               : KILN_MAP_HOLD_WAITING;
        }
        std::snprintf(r.reason, sizeof r.reason, "%s", why.c_str());
        std::memcpy(out, &r, sizeof r);
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL map_selected(KilnMapSelection* out) {
    try {
        if (!out || out->size < sizeof(KilnMapSelection)) return KILN_ERR_INVALID_ARGUMENT;
        if (!client_side() || !map_native_ensure() || g_plan_select.load(std::memory_order_acquire) != 1)
            return KILN_ERR_UNAVAILABLE;
        if (!map_ui_thread()) return KILN_ERR_WRONG_THREAD;
        const uintptr_t screen = g_screen.load(std::memory_order_acquire);
        uint8_t menu = 0;
        uintptr_t e = 0;
        if (!g_open.load(std::memory_order_acquire) || !screen || !map_same_session() || !game_read(at(screen, g_hs.menu), &menu) ||
            !game_read(at(screen, g_hs.selected), &e))
            return KILN_ERR_NOT_FOUND;
        KilnMapSelection r{};
        r.size = sizeof r;
        if (!still_selected(screen, e, menu)) e = 0, menu = KILN_MAP_MENU_NONE;
        r.menu = menu;
        // a free place is an entry inside the map screen; it needs no marker type (read_entry fills it in either way)
        const bool place = e && e == at(screen, g_hs.place);
        const bool typed = e && (place || in_list(map_play_data(), e)) && read_entry(e, &r.selected);
        if (!typed && !(place && r.selected.flags)) r.selected = {};
        else if (place) r.selected.flags |= KILN_MAP_MARKER_PLACE;
        std::memcpy(out, &r, sizeof r);
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL map_select(KilnOwner owner, const KilnMapPick* pick, uint32_t* why) {
    if (why) *why = KILN_MAP_WHY_NONE;
    try {
        const bool place = is_place(pick);
        KilnMapPick somewhere = pick ? *pick : KilnMapPick{};
        if (place) somewhere.radius = 1;  // the other fields are checked as a marker's
        if (!owner || (pick && !pick_ok(&somewhere))) return KILN_ERR_INVALID_ARGUMENT;
        if (!client_side() || !map_native_ensure() || g_plan_select.load(std::memory_order_acquire) != 1)
            return no_select(why, KILN_MAP_WHY_UNAVAILABLE, KILN_ERR_UNAVAILABLE);
        if (env().owner_alive && !env().owner_alive(owner)) return KILN_ERR_REVOKED;
        if (!map_ui_thread()) return KILN_ERR_WRONG_THREAD;
        const uintptr_t screen = g_screen.load(std::memory_order_acquire);
        uint8_t menu = 0;
        uintptr_t view = 0;
        if (!g_open.load(std::memory_order_acquire) || !screen || !map_same_session() || !game_read(at(screen, g_hs.menu), &menu) ||
            !game_read(at(screen, g_hs.view), &view) || !view)
            return no_select(why, KILN_MAP_WHY_NOT_OPEN, KILN_ERR_NOT_FOUND);
        if (menu != KILN_MAP_MENU_NONE && menu != KILN_MAP_MENU_MARKER)
            return no_select(why, KILN_MAP_WHY_BUSY, KILN_ERR_NOT_FOUND);
        uintptr_t e = 0;
        if (!pick) {
            const uint8_t none = 0;
            const float nowhere[2] = {};
            uintptr_t now = 0;
            t_selected = {};
            // a free place goes with its click, as when the player closes its menu: else the map's draw brings it back
            const bool gone = !game_read(at(screen, g_hs.selected), &now) || now != at(screen, g_hs.place) ||
                              write_place(screen, view, 0, 0, nowhere);
            return gone && env().write(at(screen, g_hs.selected), &e, sizeof e) && env().write(at(screen, g_hs.menu), &none, 1)
                       ? KILN_OK
                       : no_select(why, KILN_MAP_WHY_UNAVAILABLE, KILN_ERR_UNAVAILABLE);
        }
        if (place) {
            float size[2] = {};
            uint32_t type = 0;
            e = at(screen, g_hs.place);
            if (!env().read(size, at(view, g_hs.size), sizeof size) || !game_read(at(e, g_hs.e_type), &type) || !type)
                return no_select(why, KILN_MAP_WHY_UNAVAILABLE, KILN_ERR_UNAVAILABLE);
            // the game's map takes a click at 0 for none
            const float cursor[2] = {static_cast<float>(pick->x), size[1] - static_cast<float>(pick->z)};
            if (!(cursor[0] > 0 && cursor[0] < size[0] && cursor[1] > 0 && cursor[1] < size[1]))
                return no_select(why, KILN_MAP_WHY_NOT_SEEN, KILN_ERR_NOT_FOUND);
            KilnMapMarker m{};
            m.x = pick->x;
            m.z = pick->z;
            const Selected candidate{screen, map_play_data(), e, kPlaceList, 0};
            if (!candidate.play || !write_anchor(screen, view, m) || !write_place(screen, view, pick->x, pick->z, cursor) ||
                !env().write(at(screen, g_hs.selected), &e, sizeof e))
                return no_select(why, KILN_MAP_WHY_UNAVAILABLE, KILN_ERR_UNAVAILABLE);
            t_selected = candidate;
            return KILN_OK;
        }
        EntryNow found;
        uint32_t list = 0;
        uint64_t index = 0;
        if (!find_entry(*pick, &found, &list, &index)) return no_select(why, KILN_MAP_WHY_NOT_SEEN, KILN_ERR_NOT_FOUND);
        Selected candidate{screen, map_play_data(), found.at, list, index};
        if (!candidate.play || !env().read(candidate.row.data(), found.at, static_cast<size_t>(g_hs.e_size)))
            return no_select(why, KILN_MAP_WHY_NOT_SEEN, KILN_ERR_NOT_FOUND);
        // as the game's own click on a marker: the last click's place goes, the entry is the selected one
        const uint64_t no_place = 0;
        if (!write_anchor(screen, view, found.m) || !env().write(at(view, g_hs.cursor), &no_place, sizeof no_place) ||
            !env().write(at(screen, g_hs.selected), &found.at, sizeof found.at))
            return no_select(why, KILN_MAP_WHY_UNAVAILABLE, KILN_ERR_UNAVAILABLE);
        t_selected = candidate;
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL map_card(KilnMapCard* out) {
    try {
        if (!out || out->size < sizeof(KilnMapCard)) return KILN_ERR_INVALID_ARGUMENT;
        if (!client_side() || !map_native_ensure() || g_plan_card.load(std::memory_order_acquire) != 1)
            return KILN_ERR_UNAVAILABLE;
        g_card_wanted.store(true, std::memory_order_release);
        std::lock_guard lk(hold_mu());
        KilnMapCard r = holds().card;
        r.size = sizeof r;
        std::memcpy(out, &r, sizeof r);
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

}  // namespace kiln::uivalues
