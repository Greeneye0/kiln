// SPDX-License-Identifier: MIT
#pragma once
// The pure half of the hud_parts and hud_edit commands (docs/kiln/devbridge.md): the part names, reading an edit list from
// a request, calling kiln.ui.gamehud's table (any table, so the tests give a fake one) and writing the answers as JSON.
#include <cstdint>
#include <optional>
#include <string>
#include <vector>

#include "json.h"
#include "services/kiln_ui_gamehud.h"

namespace kiln::devbridge {

// The play scope names followed by "mapEdge" (hide only), or "" for an unknown id.
const char* hud_part_name(uint32_t id);
// A part by name (ignoring case) or by number (a JSON number or a string of digits).
std::optional<uint32_t> hud_part_id(const json::Value& v);
// The KilnResult as its name ("OK", "INVALID_ARGUMENT", ..., "UNAVAILABLE"), "RESULT_<n>" for another.
std::string hud_result_name(int32_t r);

// An edit list as hud_edit takes it: [{"part": <name or id>, "dx", "dy", "scale", "hidden", "outline"}], missing fields at their
// defaults (0, 0, 1, false, false). false and *err: what is wrong with it (nothing is kept).
bool parse_hud_edits(const json::Value& list, std::vector<KilnUiGameHudPartEdit>* out, std::string* err);

struct HudAnswer {
    bool ok = false;
    std::string code;     // when not ok: "unavailable", "refused" or "bad_request"
    std::string error;    // when not ok
    std::string members;  // when ok: reply members, without braces
};

// prepare(PARTS | PART_SCALE), then parts. `api` NULL, or a table with no parts member (header.size): a clear error.
HudAnswer hud_parts_answer(const KilnUiGameHudApi* api);
// prepare, then set_part_edits with exactly `edits` (empty clears); the answer names the KilnResult.
HudAnswer hud_edit_answer(const KilnUiGameHudApi* api, const std::vector<KilnUiGameHudPartEdit>& edits);

}  // namespace kiln::devbridge
