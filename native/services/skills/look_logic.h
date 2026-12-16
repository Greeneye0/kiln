// SPDX-License-Identifier: MIT
// kiln.skills look (kiln#283, 0.2.0-dev.33.4), the pure part: the SKILLS page's spec labels (the game's classHints: a
// label's text, place on the canvas, colour and primary flag) and node colours (the glow and hover-card colours the page
// picks by a node's class). Plain C++ with no game calls, so tests/test_look.cpp runs it on the host. look.cpp is the
// game side.
//
// What the game does (docs/re/game-ui.md, "The SKILLS page's spec labels and node colours"; sigdb
// client.d/skills-look.json):
//   - Labels are rows of the UI bundle's menu.skilltree.classHints (a BlobArray: a self-relative offset and a count).
//     Each row names its text (a LocaTagReference GUID; the text's tag id is FNV-1a-32 of those 16 bytes), whether it is
//     primary (which of the page's two open timers fades it in), its UiColor ({0xAABBGGRR, intensity}), a direction in
//     whole degrees and a distance from the tree's centre ring. The page draws a row at
//     canvas centre + (ring radius + distance) * (cos, sin)(direction), in the header1 style at the caps_small size,
//     scaled with the zoom and faded by how far the view looks away from it.
//   - A node's glow takes the {idle, activated} pair of its class (glowColors.warrior / mage / ranger / neutral), and its
//     hover card the class's key colour, both chosen in code by the class byte of the node's page record.
//   - A link's state selects one style for its core and glow. Link colours follow the destination node.
// Every offset comes from sigdb via look.cpp.
#pragma once
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <map>
#include <set>
#include <string>
#include <unordered_map>
#include <utility>
#include <vector>

#include "nlohmann/json.hpp"

namespace kiln::skills::look {
using json = nlohmann::json;

inline uint32_t fnv1a32(const void* p, size_t n, uint32_t h = 0x811c9dc5u) {
    const auto* b = static_cast<const uint8_t*>(p);
    for (size_t i = 0; i < n; ++i) h = (h ^ b[i]) * 0x01000193u;
    return h;
}

// keen::UiColor as the bundle keeps it: the colour (0xAABBGGRR) and an intensity.
struct UiColor {
    uint32_t value = 0;
    float intensity = 1.0f;
    bool operator==(const UiColor& o) const { return value == o.value && intensity == o.intensity; }
};

// "#rrggbb" or "#rrggbbaa" -> 0xAABBGGRR (alpha 0xff when not given).
inline bool parse_hex(const std::string& s, uint32_t* abgr, bool* has_alpha) {
    if ((s.size() != 7 && s.size() != 9) || s[0] != '#') return false;
    uint32_t v = 0;
    for (size_t i = 1; i < s.size(); ++i) {
        const char c = s[i];
        const int h = c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;
        if (h < 0) return false;
        v = v << 4 | static_cast<uint32_t>(h);
    }
    const bool alpha = s.size() == 9;
    const uint32_t r = alpha ? v >> 24 : v >> 16 & 0xff, g = alpha ? v >> 16 & 0xff : v >> 8 & 0xff, b = alpha ? v >> 8 & 0xff : v & 0xff;
    const uint32_t a = alpha ? v & 0xff : 0xff;
    *abgr = a << 24 | b << 16 | (g & 0xff) << 8 | (r & 0xff);
    *has_alpha = alpha;
    return true;
}

// 0xAABBGGRR -> "#rrggbbaa"
inline std::string hex_of(uint32_t abgr) {
    char buf[10];
    std::snprintf(buf, sizeof buf, "#%02x%02x%02x%02x", abgr & 0xff, abgr >> 8 & 0xff, abgr >> 16 & 0xff, abgr >> 24);
    return buf;
}

// One colour a mod gives: its RGB replaces the game's; its alpha only when written (#rrggbbaa); the intensity stays the game's.
struct Paint {
    bool set = false;
    uint32_t abgr = 0;
    bool has_alpha = false;
    bool any() const { return set; }
};

inline UiColor paint(UiColor game, const Paint& p) {
    if (!p.set) return game;
    const uint32_t alpha = p.has_alpha ? p.abgr & 0xff000000u : game.value & 0xff000000u;
    game.value = alpha | (p.abgr & 0x00ffffffu);
    return game;
}

// ---- node colours ----

// "color": "#rrggbb[aa]" (the glow, idle and lit, and the hover card) or {"idle", "activated", "key"} (each optional).
struct NodeColor {
    Paint idle, activated, key;
    bool any() const { return idle.set || activated.set || key.set; }
    bool operator==(const NodeColor& o) const {
        auto eq = [](const Paint& a, const Paint& b) { return a.set == b.set && (!a.set || (a.abgr == b.abgr && a.has_alpha == b.has_alpha)); };
        return eq(idle, o.idle) && eq(activated, o.activated) && eq(key, o.key);
    }
};

inline bool parse_paint(const json& v, Paint* p) {
    if (!v.is_string()) return false;
    if (!parse_hex(v.get<std::string>(), &p->abgr, &p->has_alpha)) return false;
    p->set = true;
    return true;
}

inline bool parse_node_color(const json& j, NodeColor* out, std::string* why) {
    *out = NodeColor{};
    if (j.is_string()) {
        Paint p;
        if (!parse_paint(j, &p)) return *why = "\"color\" must be \"#rrggbb\" or \"#rrggbbaa\" (or {\"idle\", \"activated\", \"key\"})", false;
        out->idle = out->activated = out->key = p;
        return true;
    }
    if (!j.is_object()) return *why = "\"color\" must be \"#rrggbb\", \"#rrggbbaa\" or {\"idle\", \"activated\", \"key\"}", false;
    for (auto& [k, v] : j.items()) {
        Paint* p = k == "idle" ? &out->idle : k == "activated" ? &out->activated : k == "key" ? &out->key : nullptr;
        if (!p) return *why = "\"color\": \"" + k + "\" is not one of idle, activated, key", false;
        if (!parse_paint(v, p)) return *why = "\"color\"." + k + " must be \"#rrggbb\" or \"#rrggbbaa\"", false;
    }
    if (!out->any()) return *why = "\"color\" names no colour", false;
    return true;
}

inline json color_json(const NodeColor& c) {
    if (c.idle.set && c.activated.set && c.key.set && c.idle.abgr == c.activated.abgr && c.idle.abgr == c.key.abgr &&
        c.idle.has_alpha == c.activated.has_alpha && c.idle.has_alpha == c.key.has_alpha) {
        const std::string h = hex_of(c.idle.abgr);
        return c.idle.has_alpha ? h : h.substr(0, 7);
    }
    json o = json::object();
    auto put = [&](const char* k, const Paint& p) {
        if (!p.set) return;
        const std::string h = hex_of(p.abgr);
        o[k] = p.has_alpha ? h : h.substr(0, 7);
    };
    put("idle", c.idle), put("activated", c.activated), put("key", c.key);
    return o;
}

// The colours each node draws with. `own`: a node's own colour (its definition's, or the last edit's of a game node).
// `entries`: Kiln's section entry nodes, in definition order. `kiln`: Kiln's own nodes (the ones a section is made of).
// `links`: every node's linked nodes, both ways (tree.h native_graph). A section entry with a colour gives it to the Kiln
// nodes linked to it through Kiln nodes that have none of their own, the nearest entry first (ties: the earlier entry).
template <class Color = NodeColor>
inline std::unordered_map<uint32_t, Color> node_colors(const std::vector<std::pair<uint32_t, Color>>& own,
                                                      const std::vector<uint32_t>& entries, const std::set<uint32_t>& kiln,
                                                      const std::unordered_map<uint32_t, std::vector<uint32_t>>& links) {
    std::unordered_map<uint32_t, Color> out;
    for (const auto& [id, c] : own)
        if (c.any()) out[id] = c;
    std::unordered_map<uint32_t, uint32_t> section;  // node -> the entry whose section it is in
    std::vector<uint32_t> q;
    for (uint32_t e : entries) {
        auto it = out.find(e);
        if (it == out.end() || section.count(e)) continue;
        section[e] = e;
        q.push_back(e);
    }
    for (size_t i = 0; i < q.size(); ++i) {
        const uint32_t u = q[i];
        auto l = links.find(u);
        if (l == links.end()) continue;
        for (uint32_t v : l->second) {
            if (!kiln.count(v) || section.count(v)) continue;
            section[v] = section[u];
            if (!out.count(v)) out[v] = out[section[u]];
            q.push_back(v);
        }
    }
    return out;
}

// ---- incoming links ----

// LinkStyle is per UI thread. DrawLink consumes the selected style synchronously, with no recursive page draw
// or retained pointer. Redirect the one call's RDX. The shared bundle, link state and page entries are read-only.
struct alignas(16) LinkStyle {
    uint8_t bytes[256];  // kiln-game-value: not a game value: local storage bound, actual size from sigdb
};

struct LinkLayout {
    int64_t entries = -1, stride = -1, id = -1, capacity = -1;
    int64_t configs = -1, size = -1, core = -1, glow = -1;
    bool ok() const {
        // kiln-game-value: not a game value: sanity bounds on displacements, u16 indices and private scratch
        return entries >= 0 && entries < (1 << 18) && stride >= 4 && stride <= 4096 && id >= 0 && id <= stride - 4 &&
               capacity > 0 && capacity <= 0xffff && configs >= 0 && configs < (1 << 20) &&
               size > 0 && size <= static_cast<int64_t>(sizeof(LinkStyle)) && core >= 0 && core <= size - 8 &&
               glow >= 0 && glow <= size - 8 && (glow >= core + 8 || core >= glow + 8);
    }
};

// Lifecycle of a checked SKILLS tap: init -> mark_hooked -> ready -> on. disable() from any phase
// (including before ready() or racing with init/ready) keeps it off permanently and returns true exactly once
// so the caller logs and lowers the capability once. retire_hooked() transitions Hooked -> Disabled when a
// prerequisite is absent at ready() without colliding with an earlier disable() or an unhooked Initial state.
class LinkTapState {
    // Make Disabled terminal even if ready() was interrupted before publishing On.
    enum class Phase : uint8_t { Initial, Hooked, On, Disabled };
    std::atomic<Phase> phase{Phase::Initial};

public:
    void mark_hooked() {
        auto expected = Phase::Initial;
        phase.compare_exchange_strong(expected, Phase::Hooked);
    }
    bool ready() {
        auto expected = Phase::Hooked;
        return phase.compare_exchange_strong(expected, Phase::On);
    }
    bool retire_hooked() {
        auto expected = Phase::Hooked;
        return phase.compare_exchange_strong(expected, Phase::Disabled);
    }
    bool disable() {
        return phase.exchange(Phase::Disabled) != Phase::Disabled;
    }
    bool is_on() const { return phase.load(std::memory_order_acquire) == Phase::On; }
};

using LinkColors = std::unordered_map<uint32_t, Paint>;

// false is a failed read. An unrecognised entry or a style another subscriber already redirected is left alone.
template <class Event, class Read>
bool tint_link(Event& ev, const LinkLayout& l, uintptr_t bundle, const LinkColors& colors, LinkStyle& scratch, Read&& read) {
    const uintptr_t page = reinterpret_cast<uintptr_t>(ev.page);
    const uintptr_t dest = reinterpret_cast<uintptr_t>(ev.destination);
    const uintptr_t style = reinterpret_cast<uintptr_t>(ev.style);
    if (colors.empty() || !page || !bundle || !l.ok()) return true;
    const uintptr_t stride = static_cast<uintptr_t>(l.stride), size = static_cast<uintptr_t>(l.size);
    const uintptr_t first = page + static_cast<uintptr_t>(l.entries), base = bundle + static_cast<uintptr_t>(l.configs);
    // Bounds are against the physical inline storage, not the current node count. For a large tree the pager draws
    // links with a pair of scratch entries near the end of that storage even when its visible count is small.
    if (first < page || dest < first || (dest - first) % stride || (dest - first) / stride >= static_cast<uintptr_t>(l.capacity) ||
        dest > UINTPTR_MAX - stride || base < bundle || style < base || style > UINTPTR_MAX - size ||
        (style - base) % size || (style - base) / size >= 3) return true;  // kiln-game-value: sigdb @skills/TreePageDrawLink.layout
    uint32_t id = 0;
    if (!read(dest + static_cast<uintptr_t>(l.id), &id, sizeof id)) return false;
    const auto it = colors.find(id);
    if (it == colors.end() || !it->second.set) return true;
    if (!read(style, scratch.bytes, size)) return false;
    for (const auto offset : {l.core, l.glow}) {
        UiColor c;
        std::memcpy(&c.value, scratch.bytes + offset, sizeof c.value);
        c = paint(c, it->second);
        std::memcpy(scratch.bytes + offset, &c.value, sizeof c.value);
    }
    ev.style = scratch.bytes;
    return true;
}

// ---- labels ----

// Where the fields of a classHints row are (sigdb skills/hint.*); ok() is Kiln's own sanity check.
struct HintLayout {
    int64_t size = -1, label = -1, primary = -1, color = -1, direction = -1, distance = -1;
    bool ok() const {
        auto in = [&](int64_t v, int64_t n) { return v >= 0 && v + n <= size; };
        return size > 0 && size <= 256 && in(label, 16) && in(primary, 1) && in(color, 8) && in(direction, 4) && in(distance, 4);
    }
};

struct Hint {
    uint8_t label[16] = {};
    bool primary = true;
    UiColor color;
    int32_t direction = 0;
    float distance = 0;
    uint32_t tag() const { return fnv1a32(label, 16); }
};

inline Hint read_hint(const uint8_t* row, const HintLayout& L) {
    Hint h;
    std::memcpy(h.label, row + L.label, 16);
    h.primary = row[L.primary] != 0;
    std::memcpy(&h.color.value, row + L.color, 4);
    std::memcpy(&h.color.intensity, row + L.color + 4, 4);
    std::memcpy(&h.direction, row + L.direction, 4);
    std::memcpy(&h.distance, row + L.distance, 4);
    return h;
}

// Writes a row over `row` (L.size bytes): a copy of a game row keeps the bytes Kiln does not know (padding, later fields).
inline void write_hint(uint8_t* row, const HintLayout& L, const Hint& h) {
    std::memcpy(row + L.label, h.label, 16);
    row[L.primary] = h.primary ? 1 : 0;
    std::memcpy(row + L.color, &h.color.value, 4);
    std::memcpy(row + L.color + 4, &h.color.intensity, 4);
    std::memcpy(row + L.direction, &h.direction, 4);
    std::memcpy(row + L.distance, &h.distance, 4);
}

// The page's geometry: the canvas point the directions turn around and the centre ring's radius (both the game's, read
// where the page reads them).
struct Geometry {
    float cx = 0, cy = 0, ring = 0;
};

constexpr double kPi = 3.14159265358979323846;

inline void point_of(const Geometry& g, int32_t direction, float distance, float* x, float* y) {
    const double a = static_cast<double>(direction) * kPi / 180.0, r = static_cast<double>(g.ring) + distance;
    *x = static_cast<float>(g.cx + r * std::cos(a));
    *y = static_cast<float>(g.cy + r * std::sin(a));
}

// A canvas point -> the game's direction (whole degrees, 0..359) and distance from the ring. The direction is rounded:
// the label lands within half a degree of the point (r * 0.0087 canvas units off along the circle).
inline void polar_of(const Geometry& g, float x, float y, int32_t* direction, float* distance) {
    const double dx = static_cast<double>(x) - g.cx, dy = static_cast<double>(y) - g.cy;
    const double r = std::sqrt(dx * dx + dy * dy);
    double deg = r > 0 ? std::atan2(dy, dx) * 180.0 / kPi : 0.0;
    long d = std::lround(deg);
    d = ((d % 360) + 360) % 360;
    *direction = static_cast<int32_t>(d);
    *distance = static_cast<float>(r - g.ring);
}

// A label a mod defines (skills/*.json "gameTree": {"labels": [...]}, define's "labels"): one of the game's (by "label") or a
// new one. Every field but the target is optional; several mods' changes of one game label apply in mod-id order, then
// definition order, a later field winning.
struct LabelDef {
    bool game = false;          // "label": a game label, by its tag id or GUID
    uint32_t target_tag = 0;    // its tag id (FNV-1a-32 of its GUID)
    std::string name;           // a new label's name in its mod (its key: the same name again replaces it); default its text
    json text;                  // "text": a string or {"*": .., "en": .., ..}; null keeps the game label's
    bool has_pos = false;
    float x = 0, y = 0;         // "position": a canvas point (the tree's units, like a node's position)
    bool has_dir = false;
    int32_t direction = 0;      // "direction": whole degrees
    bool has_dist = false;
    float distance = 0;         // "distance": from the centre ring
    int cls = -1;               // "class": the colour of the game's labels of that class (0 Warrior, 1 Mage, 2 Ranger, 3 Neutral)
    Paint color;                // "color"
    bool has_intensity = false;
    float intensity = 1.0f;     // "intensity"
    int primary = -1;           // "primary": -1 unchanged (a new label: true)
    int hidden = -1;            // "hidden": 1 left out, 0 shown again (a later mod's)
    // the service's
    std::string owner_id, source;
    uint64_t seq = 0;
    uint8_t guid[16] = {};      // the label GUID drawn when the label has its own text (label_guid)
};

inline int label_class_of(const std::string& s) {
    if (s == "Warrior") return 0;
    if (s == "Mage") return 1;
    if (s == "Ranger") return 2;
    if (s == "Neutral" || s == "None") return 3;
    return -1;
}

inline bool parse_tag_or_guid(const std::string& s, uint32_t* tag) {
    if (s.size() >= 3 && s.size() <= 10 && s[0] == '0' && (s[1] == 'x' || s[1] == 'X')) {
        uint32_t v = 0;
        for (size_t i = 2; i < s.size(); ++i) {
            const char c = s[i];
            const int h = c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;
            if (h < 0) return false;
            v = v << 4 | static_cast<uint32_t>(h);
        }
        *tag = v;
        return v != 0;
    }
    // a GUID (.NET Guid.ToByteArray() order, the game's), "xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx"
    std::string hex;
    for (char c : s)
        if (c != '-' && c != '{' && c != '}') hex += c;
    if (hex.size() != 32 || s.size() < 32) return false;
    uint8_t raw[16];
    for (int i = 0; i < 16; ++i) {
        int v = 0;
        for (int k = 0; k < 2; ++k) {
            const char c = hex[static_cast<size_t>(i * 2 + k)];
            const int h = c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;
            if (h < 0) return false;
            v = v * 16 + h;
        }
        raw[i] = static_cast<uint8_t>(v);
    }
    // the text form's first three groups are little-endian in the bytes
    const uint8_t g[16] = {raw[3], raw[2], raw[1], raw[0], raw[5], raw[4], raw[7], raw[6],
                           raw[8], raw[9], raw[10], raw[11], raw[12], raw[13], raw[14], raw[15]};
    *tag = fnv1a32(g, 16);
    return true;
}

inline bool text_ok(const json& t) {
    if (t.is_string()) return !t.get<std::string>().empty();
    if (!t.is_object() || t.empty()) return false;
    for (auto& [k, v] : t.items())
        if (!v.is_string()) return false;
    return true;
}

inline bool parse_label(const json& j, LabelDef* d, std::string* why) {
    if (!j.is_object()) return *why = "a label is a JSON object", false;
    static const char* const kKnown[] = {"label", "name", "text", "position", "direction", "distance", "class",
                                         "color", "intensity", "primary", "hidden", "comment"};
    for (auto& [k, _] : j.items()) {
        bool known = false;
        for (const char* n : kKnown) known |= k == n;
        if (!known) return *why = "\"" + k + "\" is not a field of a label", false;
    }
    if (j.contains("label")) {
        if (!j["label"].is_string() || !parse_tag_or_guid(j["label"].get<std::string>(), &d->target_tag))
            return *why = "\"label\" must be a game label's \"0x<tag id>\" or its GUID (docs: the game's twelve labels)", false;
        d->game = true;
    }
    if (j.contains("name")) {
        if (!j["name"].is_string() || j["name"].get<std::string>().empty() || j["name"].get<std::string>().size() > 96)
            return *why = "\"name\" must be 1..96 characters (a new label's key in its mod)", false;
        d->name = j["name"].get<std::string>();
    }
    if (j.contains("text")) {
        if (!text_ok(j["text"])) return *why = "\"text\" must be a string or {\"*\": \"..\", \"en\": \"..\", ..}", false;
        d->text = j["text"];
    }
    if (j.contains("position")) {
        const json& p = j["position"];
        if (p.is_array() && p.size() == 2 && p[0].is_number() && p[1].is_number()) d->x = p[0].get<float>(), d->y = p[1].get<float>();
        else if (p.is_object() && p.contains("x") && p.contains("y") && p["x"].is_number() && p["y"].is_number())
            d->x = p["x"].get<float>(), d->y = p["y"].get<float>();
        else return *why = "\"position\" must be [x, y] (the tree's canvas units, like a node's position)", false;
        if (!std::isfinite(d->x) || !std::isfinite(d->y)) return *why = "\"position\" must be finite", false;
        d->has_pos = true;
    }
    if (j.contains("direction")) {
        if (!j["direction"].is_number() || !std::isfinite(j["direction"].get<double>()) || std::fabs(j["direction"].get<double>()) > 1e6)
            return *why = "\"direction\" must be a number of degrees (the game keeps whole degrees)", false;
        // whole degrees in 0..359, as the game's own rows have them: the page turns a row's angle into 0..2pi with one add or
        // subtract of 2pi, so 400 or -400 would not land where they point
        const long deg = std::lround(j["direction"].get<double>());
        d->direction = static_cast<int32_t>(((deg % 360) + 360) % 360);
        d->has_dir = true;
    }
    if (j.contains("distance")) {
        if (!j["distance"].is_number() || !std::isfinite(j["distance"].get<double>()))
            return *why = "\"distance\" must be a number (canvas units from the centre ring)", false;
        d->distance = j["distance"].get<float>();
        d->has_dist = true;
    }
    if (d->has_pos && (d->has_dir || d->has_dist))
        return *why = "give \"position\" or \"direction\" / \"distance\", not both", false;
    if (j.contains("class")) {
        d->cls = j["class"].is_string() ? label_class_of(j["class"].get<std::string>()) : -1;
        if (d->cls < 0) return *why = "\"class\" must be Warrior, Mage, Ranger or Neutral", false;
    }
    if (j.contains("color") && !parse_paint(j["color"], &d->color)) return *why = "\"color\" must be \"#rrggbb\" or \"#rrggbbaa\"", false;
    if (j.contains("intensity")) {
        if (!j["intensity"].is_number() || !std::isfinite(j["intensity"].get<double>()))
            return *why = "\"intensity\" must be a number (the game's labels use 0.7 and 1)", false;
        d->intensity = j["intensity"].get<float>();
        d->has_intensity = true;
    }
    for (const char* k : {"primary", "hidden"}) {
        if (!j.contains(k)) continue;
        if (!j[k].is_boolean()) return *why = std::string("\"") + k + "\" must be true or false", false;
        (std::string(k) == "primary" ? d->primary : d->hidden) = j[k].get<bool>() ? 1 : 0;
    }
    if (!d->game) {
        if (d->text.is_null()) return *why = "a new label needs a \"text\" (or \"label\": a game label to change)", false;
        if (!d->has_pos && !d->has_dir) return *why = "a new label needs a \"position\" (or a \"direction\")", false;
        if (d->name.empty()) d->name = d->text.is_string() ? d->text.get<std::string>() : d->text.dump();
    } else if (!d->name.empty()) {
        return *why = "\"name\" is a new label's: a game label is named by \"label\"", false;
    }
    return true;
}

// The GUID a mod's label draws its text under: from the mod and the label's key (deterministic: every client agrees), so
// the same name again replaces it. A game label given its own text by a mod: key "0x<tag id>".
inline void label_guid(const std::string& mod, const std::string& key, uint8_t out[16]) {
    const std::string s = "kiln.skills.label/" + mod + "/" + key;
    for (int i = 0; i < 4; ++i) {
        const uint32_t h = fnv1a32(s.data(), s.size(), 0x811c9dc5u ^ (0x9e3779b9u * static_cast<uint32_t>(i + 1)));
        std::memcpy(out + 4 * i, &h, 4);
    }
    out[7] = static_cast<uint8_t>((out[7] & 0x0f) | 0x40);  // a version-4-looking GUID, never one of the game's by chance
    out[8] = static_cast<uint8_t>((out[8] & 0x3f) | 0x80);
}

// The colour a new label of class `cls` takes: the colour of the game's own labels of that class (each game label is the
// class whose key colour its colour is nearest; the brightest of them), else the class's key colour at intensity 1.
// `keys`: the key colours by class (0 Warrior, 1 Mage, 2 Ranger, 3 Neutral).
struct ClassColors {
    UiColor c[4];
};

inline ClassColors class_colors(const std::vector<Hint>& game, const UiColor keys[4]) {
    ClassColors out;
    bool found[4] = {};
    auto dist = [](uint32_t a, uint32_t b) {
        long d = 0;
        for (int s = 0; s < 24; s += 8) {
            const long x = static_cast<long>(a >> s & 0xff) - static_cast<long>(b >> s & 0xff);
            d += x * x;
        }
        return d;
    };
    for (int c = 0; c < 4; ++c) out.c[c] = UiColor{keys[c].value, 1.0f};
    for (const Hint& h : game) {
        int best = 0;
        for (int c = 1; c < 4; ++c)
            if (dist(h.color.value, keys[c].value) < dist(h.color.value, keys[best].value)) best = c;
        if (!found[best] || h.color.intensity > out.c[best].intensity) out.c[best] = h.color;
        found[best] = true;
    }
    return out;
}

// What the page draws after the mods' labels: the game's labels (changed, or left out) in their order, then the new ones.
struct Drawn {
    Hint hint;
    bool game = false;       // one of the game's labels
    bool changed = false;    // a game label a mod changed
    std::string owner_id;    // a new label's mod; a changed game label's last mod
    uint32_t game_tag = 0;   // a game label's own tag id (its text may be a mod's now)
};

struct Outcome {
    std::vector<Drawn> drawn;
    std::vector<std::string> problems;  // a label naming no game label
    bool changed = false;               // differs from the game's
};

// `defs` in apply order (mod id, then definition order).
inline Outcome build_labels(const std::vector<Hint>& game, const std::vector<const LabelDef*>& defs, const Geometry& g, const UiColor keys[4]) {
    Outcome o;
    const ClassColors cc = class_colors(game, keys);
    std::vector<int> hidden(game.size(), 0);
    for (size_t i = 0; i < game.size(); ++i) o.drawn.push_back(Drawn{game[i], true, false, {}, game[i].tag()});
    struct New {
        Drawn d;
        bool hidden = false;
    };
    std::vector<New> added;
    auto apply = [&](Hint& h, const LabelDef& d, bool fresh) {
        if (d.has_pos) polar_of(g, d.x, d.y, &h.direction, &h.distance);
        if (d.has_dir) h.direction = d.direction;
        if (d.has_dist) h.distance = d.distance;
        if (d.cls >= 0) h.color = cc.c[d.cls];
        else if (fresh) h.color = cc.c[3];
        if (d.color.set) h.color = paint(fresh && d.cls < 0 ? UiColor{0xff000000u, 1.0f} : h.color, d.color);
        if (d.has_intensity) h.color.intensity = d.intensity;
        if (d.primary >= 0) h.primary = d.primary == 1;
        if (!d.text.is_null()) std::memcpy(h.label, d.guid, 16);
    };
    for (const LabelDef* d : defs) {
        if (d->game) {
            size_t i = 0;
            while (i < game.size() && game[i].tag() != d->target_tag) ++i;
            if (i == game.size()) {
                char t[16];
                std::snprintf(t, sizeof t, "0x%08x", d->target_tag);
                o.problems.push_back(std::string("label ") + t + " (" + d->owner_id + ", " + d->source + "): the game has no label with this tag id");
                continue;
            }
            apply(o.drawn[i].hint, *d, false);
            if (d->hidden >= 0) hidden[i] = d->hidden;
            o.drawn[i].changed = true;
            o.drawn[i].owner_id = d->owner_id;
            continue;
        }
        Hint h;
        std::memcpy(h.label, d->guid, 16);
        apply(h, *d, true);
        auto it = std::find_if(added.begin(), added.end(), [&](const New& n) { return std::memcmp(n.d.hint.label, d->guid, 16) == 0; });
        New n{Drawn{h, false, false, d->owner_id, 0}, d->hidden == 1};
        if (it != added.end()) *it = n;  // the same name again replaces it
        else added.push_back(n);
    }
    std::vector<Drawn> out;
    for (size_t i = 0; i < game.size(); ++i) {
        if (hidden[i] == 1) {
            o.changed = true;
            continue;
        }
        const Hint& a = o.drawn[i].hint;
        const Hint& b = game[i];
        if (std::memcmp(a.label, b.label, 16) != 0 || a.primary != b.primary || !(a.color == b.color) || a.direction != b.direction ||
            a.distance != b.distance)
            o.changed = true;
        else
            o.drawn[i].changed = false;
        out.push_back(o.drawn[i]);
    }
    for (const New& n : added)
        if (!n.hidden) out.push_back(n.d), o.changed = true;
    o.drawn = std::move(out);
    return o;
}

// Honest warning / capability-lower text when a SKILLS look feature faults or exhausts near memory.
// Never promises that restarting the game will fix a persistent address-space or layout failure (kiln#328).
inline constexpr const char* kNoNearMemoryReason = "could not allocate memory within 2 GB of the UI bundle for the labels";

inline std::string disabled_message(const char* feature, const char* what,
                                    const char* fallback = "the SKILLS page draws the game's own") {
    return std::string(feature) + ": " + what + "; " + fallback + " (feature disabled)";
}

}  // namespace kiln::skills::look
