// SPDX-License-Identifier: MIT
#include "bars.h"

#include <cctype>
#include <cmath>
#include <cstddef>
#include <cstring>

#include "json_out.h"

namespace kiln::devbridge {

namespace {

constexpr const char* kNames[KILN_UI_PLAYERBAR_COUNT] = {"health", "mana", "stamina", "focus"};

bool same_nocase(const std::string& a, const char* b) {
    const size_t n = std::strlen(b);
    if (a.size() != n) return false;
    for (size_t i = 0; i < n; ++i)
        if (std::tolower(static_cast<unsigned char>(a[i])) != b[i]) return false;
    return true;
}

bool reads_number(const json::Value* v, const char* key, float* out, std::string* err) {
    if (!v) return true;
    if (!v->is(json::Value::Type::Number) || !std::isfinite(v->n)) {
        *err = std::string("\"") + key + "\" must be a number";
        return false;
    }
    *out = static_cast<float>(v->n);
    return true;
}

bool reads_bool(const json::Value* v, const char* key, bool* out, std::string* err) {
    if (!v) return true;
    if (!v->is(json::Value::Type::Bool)) {
        *err = std::string("\"") + key + "\" must be true or false";
        return false;
    }
    *out = v->b;
    return true;
}

HudAnswer fail(const char* code, std::string error) {
    HudAnswer a;
    a.code = code;
    a.error = std::move(error);
    return a;
}

bool has_member(const KilnUiPlayerBarsApi* api, size_t end) { return api && api->header.size >= end; }
bool has_edits(const KilnUiPlayerBarsApi* api) {
    return has_member(api, offsetof(KilnUiPlayerBarsApi, set_bar_edits) + sizeof(api->set_bar_edits)) && api->set_bar_edits;
}
std::string bounded_reason(const char (&buf)[KILN_UI_PLAYERBARS_REASON_MAX]) {
    const void* end = std::memchr(buf, '\0', sizeof buf);
    return std::string(buf, end ? static_cast<size_t>(static_cast<const char*>(end) - buf) : sizeof buf);
}

}  // namespace

const char* bar_name(uint32_t id) { return id < KILN_UI_PLAYERBAR_COUNT ? kNames[id] : ""; }

std::optional<uint32_t> bar_id(const json::Value& v) {
    if (v.is(json::Value::Type::Number)) {
        if (v.n >= 0 && v.n < KILN_UI_PLAYERBAR_COUNT && v.n == std::floor(v.n)) return static_cast<uint32_t>(v.n);
        return std::nullopt;
    }
    if (!v.is(json::Value::Type::String) || v.s.empty()) return std::nullopt;
    for (uint32_t i = 0; i < KILN_UI_PLAYERBAR_COUNT; ++i)
        if (same_nocase(v.s, kNames[i])) return i;
    if (v.s.size() == 1 && v.s[0] >= '0' && v.s[0] < static_cast<char>('0' + KILN_UI_PLAYERBAR_COUNT)) return static_cast<uint32_t>(v.s[0] - '0');
    return std::nullopt;
}

std::optional<uint32_t> parse_bar_colour(const json::Value& v) {
    if (!v.is(json::Value::Type::String)) return std::nullopt;
    std::string t = v.s;
    if (!t.empty() && t[0] == '#') t.erase(0, 1);
    if (t.size() != 6 && t.size() != 8) return std::nullopt;
    uint32_t rgba = 0;
    for (char c : t) {
        if (!std::isxdigit(static_cast<unsigned char>(c))) return std::nullopt;
        const uint32_t d = c <= '9' ? static_cast<uint32_t>(c - '0') : static_cast<uint32_t>(std::tolower(static_cast<unsigned char>(c)) - 'a' + 10);
        rgba = rgba << 4 | d;
    }
    return t.size() == 6 ? rgba << 8 : rgba;  // no alpha given: 0, the game's own alpha stays
}

bool parse_bars_request(const json::Value& body, BarsRequest* out, std::string* err) {
    *out = BarsRequest{};
    if (const json::Value* owner = body.get("owner")) {
        const bool zero = owner->is(json::Value::Type::Number) && owner->n == 0;
        const bool self = owner->is(json::Value::Type::String) && (owner->s == "plugin" || owner->s == "self");
        if (!zero && !self) {
            *err = "\"owner\" must be 0 (Kiln's own set, the default) or \"plugin\" (this plugin's own owner)";
            return false;
        }
        out->owner_plugin = self;
    }
    const json::Value* list = body.get("bars");
    if (!list || !list->is(json::Value::Type::Array)) {
        *err = "\"bars\" must be an array (an empty one, with no order, panel or status_up, clears every edit)";
        return false;
    }
    for (size_t i = 0; i < list->arr.size(); ++i) {
        const json::Value& e = list->arr[i];
        const std::string at = "bars[" + std::to_string(i) + "]: ";
        if (!e.is(json::Value::Type::Object)) {
            *err = at + "must be an object {\"bar\", \"dx\", \"dy\", \"hidden\", \"fill\", \"empty\", \"fill_end\", \"damage\", \"heal\"}";
            return false;
        }
        const json::Value* bar = e.get("bar");
        const auto id = bar ? bar_id(*bar) : std::nullopt;
        if (!id || *id >= KILN_UI_PLAYERBAR_EDIT_COUNT) {
            *err = at + "\"bar\" must be health, mana or stamina (or 0-2): the focus bar cannot be edited";
            return false;
        }
        KilnUiPlayerBarEdit d{};
        d.bar = *id;
        bool hidden = false;
        std::string why;
        if (!reads_number(e.get("dx"), "dx", &d.dx, &why) || !reads_number(e.get("dy"), "dy", &d.dy, &why) ||
            !reads_bool(e.get("hidden"), "hidden", &hidden, &why)) {
            *err = at + why;
            return false;
        }
        if (e.get("dx") || e.get("dy") || e.get("hidden")) d.flags |= KILN_UI_PLAYERBAR_EDIT_PLACE_SET;
        if (hidden) d.flags |= KILN_UI_PLAYERBAR_EDIT_HIDDEN;
        struct Colour {
            const char* key;
            uint32_t flag;
            uint32_t* to;
        };
        for (const Colour& c : {Colour{"fill", KILN_UI_PLAYERBAR_EDIT_FILL_SET, &d.fill}, Colour{"empty", KILN_UI_PLAYERBAR_EDIT_EMPTY_SET, &d.empty},
                                Colour{"fill_end", KILN_UI_PLAYERBAR_EDIT_FILL_END_SET, &d.fill_end},
                                Colour{"damage", KILN_UI_PLAYERBAR_EDIT_DAMAGE_SET, &d.damage}, Colour{"heal", KILN_UI_PLAYERBAR_EDIT_HEAL_SET, &d.heal}}) {
            const json::Value* v = e.get(c.key);
            if (!v) continue;
            const auto rgba = parse_bar_colour(*v);
            if (!rgba) {
                *err = at + "\"" + c.key + "\" must be a colour \"#rrggbb\" or \"#rrggbbaa\"";
                return false;
            }
            d.flags |= c.flag;
            *c.to = *rgba;
        }
        out->edits.push_back(d);
    }
    const json::Value* order = body.get("order");
    const json::Value* panel = body.get("panel");
    const json::Value* up = body.get("status_up");
    if (order) {
        if (!order->is(json::Value::Type::Array) || order->arr.size() != 3) {
            *err = "\"order\" must be an array of the three bars from the top down, for example [\"stamina\", \"mana\", \"health\"]";
            return false;
        }
        for (size_t i = 0; i < 3; ++i) {
            const auto id = bar_id(order->arr[i]);
            if (!id || *id >= KILN_UI_PLAYERBAR_EDIT_COUNT) {
                *err = "\"order\"[" + std::to_string(i) + "] must be health, mana or stamina (or 0-2)";
                return false;
            }
            out->layout.order[i] = static_cast<uint8_t>(*id);
        }
        out->layout.flags |= KILN_UI_PLAYERBARS_LAYOUT_ORDER_SET;
        out->has_layout = true;
    }
    if (panel) {
        const auto rgba = parse_bar_colour(*panel);
        if (!rgba) {
            *err = "\"panel\" must be a colour \"#rrggbb\" or \"#rrggbbaa\"";
            return false;
        }
        out->layout.flags |= KILN_UI_PLAYERBARS_LAYOUT_PANEL_COLOR_SET;
        out->layout.panel = *rgba;
        out->has_layout = true;
    }
    if (up) {
        bool v = false;
        std::string why;
        if (!reads_bool(up, "status_up", &v, &why)) {
            *err = why;
            return false;
        }
        out->layout.flags |= KILN_UI_PLAYERBARS_LAYOUT_STATUS_SET | (v ? KILN_UI_PLAYERBARS_LAYOUT_STATUS_UP : 0u);
        out->has_layout = true;
    }
    return true;
}

HudAnswer bars_state_answer(const KilnUiPlayerBarsApi* api) {
    if (!api) return fail("unavailable", "kiln.ui.playerbars is not there (a server, or a core without it)");
    if (api->header.size < offsetof(KilnUiPlayerBarsApi, copy) + sizeof(api->copy) || !api->prepare || !api->copy)
        return fail("unavailable", "this Kiln core's kiln.ui.playerbars table has no prepare and copy (header.size " + std::to_string(api->header.size) + ")");
    KilnUiPlayerBarsStatus st{};
    st.size = sizeof st;
    const KilnResult r = api->prepare(&st);
    if (r != KILN_OK) return fail("unavailable", "kiln.ui.playerbars prepare answered " + hud_result_name(r) + ": " + bounded_reason(st.reason));
    KilnUiPlayerBarSnapshot rows[KILN_UI_PLAYERBAR_COUNT]{};
    uint32_t n = 0;
    uint64_t frame = 0;
    const KilnResult c = api->copy(rows, KILN_UI_PLAYERBAR_COUNT, &n, &frame);
    if (c != KILN_OK) return fail("unavailable", "kiln.ui.playerbars copy answered " + hud_result_name(c));
    std::vector<std::string> items;
    for (uint32_t i = 0; i < n && i < KILN_UI_PLAYERBAR_COUNT; ++i) {
        const KilnUiPlayerBarSnapshot& b = rows[i];
        JsonObj o;
        o.num("id", b.bar).str("name", bar_name(b.bar));
        o.boolean("visible", (b.flags & KILN_UI_PLAYERBAR_SNAP_VISIBLE) != 0).boolean("seen", (b.flags & KILN_UI_PLAYERBAR_SNAP_SEEN) != 0)
            .boolean("edited", (b.flags & KILN_UI_PLAYERBAR_SNAP_EDITED) != 0);
        o.num("value", b.value).num("max", b.max);
        o.num("x", b.canvas_x).num("y", b.canvas_y).num("w", b.canvas_w).num("h", b.canvas_h);
        o.num("frame", static_cast<double>(b.frame));
        items.push_back(o.text());
    }
    const bool has = has_edits(api);
    JsonObj edits;
    const uint32_t owners = has ? (st.edits >> KILN_UI_PLAYERBARS_EDITS_OWNERS_SHIFT) & KILN_UI_PLAYERBARS_EDITS_OWNERS_MASK : 0u;
    edits.boolean("table", has).num("bits", has ? st.edits & 0xffu : 0).num("owners", owners).boolean("bars", has && (st.edits & KILN_UI_PLAYERBARS_EDITS_BARS) != 0)
        .boolean("panel", has && (st.edits & KILN_UI_PLAYERBARS_EDITS_PANEL) != 0);
    JsonObj o;
    o.boolean("ready", st.ready != 0).num("frame", static_cast<double>(frame)).raw("edits", edits.text()).raw("bars", json_list(items));
    HudAnswer a;
    a.ok = true;
    a.members = o.members();
    return a;
}

HudAnswer bars_edit_answer(const KilnUiPlayerBarsApi* api, KilnOwner owner, const BarsRequest& request) {
    if (!api) return fail("unavailable", "kiln.ui.playerbars is not there (a server, or a core without it)");
    if (!has_edits(api))
        return fail("unavailable", "this Kiln core is older than the bar edits: kiln.ui.playerbars' table has no set_bar_edits (header.size " +
                                       std::to_string(api->header.size) + ", needs " + std::to_string(sizeof(KilnUiPlayerBarsApi)) + ")");
    const KilnResult r = api->set_bar_edits(owner, request.edits.empty() ? nullptr : request.edits.data(), static_cast<uint32_t>(request.edits.size()),
                                            request.has_layout ? &request.layout : nullptr);
    if (r == KILN_ERR_INVALID_ARGUMENT)
        return fail("bad_request", "set_bar_edits answered INVALID_ARGUMENT: nothing was kept (a move is at most 4000 units, a bar once, not the focus bar, "
                                   "the order a permutation of the three)");
    if (r == KILN_ERR_BUFFER_TOO_SMALL) return fail("refused", "set_bar_edits answered BUFFER_TOO_SMALL: 32 owners have a set already");
    if (r != KILN_OK) return fail("unavailable", "set_bar_edits answered " + hud_result_name(r) + " (see kiln.log for ui.player_bar_edits; prepare's reason says which kind is off)");
    KilnUiPlayerBarsStatus st{};
    st.size = sizeof st;
    if (api->prepare) (void)api->prepare(&st);
    JsonObj o;
    o.str("result", hud_result_name(r)).num("count", static_cast<double>(request.edits.size())).boolean("layout", request.has_layout);
    o.num("edits", st.edits & 0xffu).num("owners", (st.edits >> KILN_UI_PLAYERBARS_EDITS_OWNERS_SHIFT) & KILN_UI_PLAYERBARS_EDITS_OWNERS_MASK)
        .str("reason", bounded_reason(st.reason)).boolean("bars", (st.edits & KILN_UI_PLAYERBARS_EDITS_BARS) != 0).boolean("panel", (st.edits & KILN_UI_PLAYERBARS_EDITS_PANEL) != 0);
    HudAnswer a;
    a.ok = true;
    a.members = o.members();
    return a;
}

}  // namespace kiln::devbridge
