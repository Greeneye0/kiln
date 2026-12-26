// SPDX-License-Identifier: MIT
#include "hud.h"

#include <cctype>
#include <cmath>
#include <cstddef>
#include <cstring>

#include "json_out.h"

namespace kiln::devbridge {

namespace {

constexpr const char* kNames[KILN_UI_GAMEHUD_PART_COUNT] = {"vitals", "buffs", "hotbar", "compass", "shroud", "quests", "oxygen",
                                                            "loot", "boss", "crosshair", "chat", "notifications", "multitool",
                                                            "stamina_ring"};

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

// The table has the member `at` (offset of the member's last byte already counted by the caller).
bool has_member(const KilnUiGameHudApi* api, size_t end) { return api && api->header.size >= end; }

HudAnswer fail(const char* code, std::string error) {
    HudAnswer a;
    a.code = code;
    a.error = std::move(error);
    return a;
}

// prepare(PARTS | PART_SCALE); false and *why when the table cannot do it.
bool prepare(const KilnUiGameHudApi* api, KilnUiGameHudState* st, HudAnswer* no) {
    if (!api) {
        *no = fail("unavailable", "kiln.ui.gamehud is not there (a server, or a core older than the HUD parts)");
        return false;
    }
    if (!has_member(api, offsetof(KilnUiGameHudApi, set_part_edits) + sizeof(api->set_part_edits)) || !api->prepare ||
        !api->parts || !api->set_part_edits) {
        *no = fail("unavailable", "this Kiln core is older than the HUD parts: kiln.ui.gamehud's table has no parts and set_part_edits (header.size " +
                                      std::to_string(api->header.size) + ", needs " +
                                      std::to_string(offsetof(KilnUiGameHudApi, set_play_hidden)) + ")");
        return false;
    }
    std::memset(st, 0, sizeof *st);
    st->size = sizeof *st;
    const KilnResult r = api->prepare(KILN_UI_GAMEHUD_PARTS | KILN_UI_GAMEHUD_PART_SCALE, st);
    if (r != KILN_OK) {
        *no = fail("unavailable", "kiln.ui.gamehud prepare answered " + hud_result_name(r));
        return false;
    }
    if (!(st->ready & KILN_UI_GAMEHUD_PARTS)) {
        *no = fail("unavailable", "the HUD parts are not on (ready bits " + std::to_string(st->ready) +
                                      "): see kiln.log for ui.game_hud_parts");
        return false;
    }
    return true;
}

}  // namespace

const char* hud_part_name(uint32_t id) { return id < KILN_UI_GAMEHUD_PART_COUNT ? kNames[id] : ""; }

std::optional<uint32_t> hud_part_id(const json::Value& v) {
    if (v.is(json::Value::Type::Number)) {
        if (v.n >= 0 && v.n < KILN_UI_GAMEHUD_PART_COUNT && v.n == std::floor(v.n)) return static_cast<uint32_t>(v.n);
        return std::nullopt;
    }
    if (!v.is(json::Value::Type::String) || v.s.empty()) return std::nullopt;
    for (uint32_t i = 0; i < KILN_UI_GAMEHUD_PART_COUNT; ++i)
        if (same_nocase(v.s, kNames[i])) return i;
    uint32_t n = 0;
    for (char c : v.s) {
        if (c < '0' || c > '9' || n > 99) return std::nullopt;
        n = n * 10 + static_cast<uint32_t>(c - '0');
    }
    if (n < KILN_UI_GAMEHUD_PART_COUNT) return n;
    return std::nullopt;
}

std::string hud_result_name(int32_t r) {
    switch (r) {
        case KILN_OK: return "OK";
        case KILN_ERR_INVALID_ARGUMENT: return "INVALID_ARGUMENT";
        case KILN_ERR_NOT_FOUND: return "NOT_FOUND";
        case KILN_ERR_UNAVAILABLE: return "UNAVAILABLE";
        case KILN_ERR_WRONG_THREAD: return "WRONG_THREAD";
        case KILN_ERR_BUFFER_TOO_SMALL: return "BUFFER_TOO_SMALL";
        case KILN_ERR_REVOKED: return "REVOKED";
        case KILN_ERR_INTERNAL: return "INTERNAL";
        default: return "RESULT_" + std::to_string(r);
    }
}

bool parse_hud_edits(const json::Value& list, std::vector<KilnUiGameHudPartEdit>* out, std::string* err) {
    out->clear();
    if (!list.is(json::Value::Type::Array)) {
        *err = "\"edits\" must be an array (an empty one clears every edit)";
        return false;
    }
    for (size_t i = 0; i < list.arr.size(); ++i) {
        const json::Value& e = list.arr[i];
        const std::string at = "edits[" + std::to_string(i) + "]: ";
        if (!e.is(json::Value::Type::Object)) {
            *err = at + "must be an object {\"part\", \"dx\", \"dy\", \"scale\", \"hidden\", \"outline\"}";
            return false;
        }
        const json::Value* part = e.get("part");
        const auto id = part ? hud_part_id(*part) : std::nullopt;
        if (!id) {
            *err = at + "\"part\" must be a part name (vitals, buffs, hotbar, compass, shroud, quests, oxygen, loot, boss, crosshair, chat, "
                        "notifications, multitool, stamina_ring) or its number 0-13";
            return false;
        }
        KilnUiGameHudPartEdit d{};
        d.id = *id;
        d.scale = 1.0f;
        bool hidden = false, outline = false;
        std::string why;
        if (!reads_number(e.get("dx"), "dx", &d.dx, &why) || !reads_number(e.get("dy"), "dy", &d.dy, &why) ||
            !reads_number(e.get("scale"), "scale", &d.scale, &why) || !reads_bool(e.get("hidden"), "hidden", &hidden, &why) ||
            !reads_bool(e.get("outline"), "outline", &outline, &why)) {
            *err = at + why;
            return false;
        }
        d.flags = (hidden ? KILN_UI_GAMEHUD_PART_HIDDEN : 0u) | (outline ? KILN_UI_GAMEHUD_PART_OUTLINE : 0u);
        out->push_back(d);
    }
    return true;
}

HudAnswer hud_parts_answer(const KilnUiGameHudApi* api) {
    KilnUiGameHudState st;
    HudAnswer a;
    if (!prepare(api, &st, &a)) return a;
    KilnUiGameHudPart parts[KILN_UI_GAMEHUD_PART_COUNT] = {};
    uint32_t n = 0;
    float w = 0, h = 0;
    const KilnResult r = api->parts(parts, KILN_UI_GAMEHUD_PART_COUNT, &n, &w, &h);
    if (r != KILN_OK) return fail("unavailable", "kiln.ui.gamehud parts answered " + hud_result_name(r));
    std::vector<std::string> items;
    for (uint32_t i = 0; i < n && i < KILN_UI_GAMEHUD_PART_COUNT; ++i) {
        const KilnUiGameHudPart& p = parts[i];
        JsonObj o;
        o.num("id", p.id).str("name", std::string(p.name.ptr ? p.name.ptr : "", p.name.ptr ? p.name.len : 0));
        o.boolean("seen", (p.flags & KILN_UI_GAMEHUD_PART_SEEN) != 0)
            .boolean("drawn", (p.flags & KILN_UI_GAMEHUD_PART_DRAWN) != 0)
            .boolean("edited", (p.flags & KILN_UI_GAMEHUD_PART_EDITED) != 0);
        o.num("x", p.x).num("y", p.y).num("w", p.w).num("h", p.h);
        items.push_back(o.text());
    }
    JsonObj ready;
    ready.num("bits", st.ready)
        .boolean("parts", (st.ready & KILN_UI_GAMEHUD_PARTS) != 0)
        .boolean("scale", (st.ready & KILN_UI_GAMEHUD_PART_SCALE) != 0);
    JsonObj space;
    space.num("w", w).num("h", h);
    JsonObj o;
    o.raw("ready", ready.text()).raw("space", space.text()).raw("parts", json_list(items));
    a.ok = true;
    a.members = o.members();
    return a;
}

HudAnswer hud_edit_answer(const KilnUiGameHudApi* api, const std::vector<KilnUiGameHudPartEdit>& edits) {
    KilnUiGameHudState st;
    HudAnswer a;
    if (!prepare(api, &st, &a)) return a;
    const KilnResult r = api->set_part_edits(edits.empty() ? nullptr : edits.data(), static_cast<uint32_t>(edits.size()));
    if (r == KILN_ERR_INVALID_ARGUMENT)
        return fail("bad_request", "set_part_edits answered INVALID_ARGUMENT: nothing was kept (a move is at most 4000 units, a scale 0.5 to 2, "
                                   "a part once)");
    if (r != KILN_OK) return fail("unavailable", "set_part_edits answered " + hud_result_name(r));
    JsonObj o;
    o.str("result", hud_result_name(r)).num("count", static_cast<double>(edits.size())).num("ready", st.ready);
    a.ok = true;
    a.members = o.members();
    return a;
}

}  // namespace kiln::devbridge
