// SPDX-License-Identifier: MIT
#pragma once
// The pure half of the bars_state and bars_edit commands (docs/kiln/devbridge.md): the bar names, reading an edit request, calling
// kiln.ui.playerbars' table (any table, so the tests give a fake one) and writing the answers as JSON. Provisional like the table's
// set_bar_edits (abi/services/kiln_ui_playerbars.h, since 0.2.0-dev.33.5).
#include <cstdint>
#include <optional>
#include <string>

#include "hud.h"
#include "json.h"
#include "services/kiln_ui_playerbars.h"

namespace kiln::devbridge {

// "health", "mana", "stamina", "focus" for an id below KILN_UI_PLAYERBAR_COUNT, "" above.
const char* bar_name(uint32_t id);
// A bar by name (ignoring case) or by number (a JSON number or a string of digits), 0-3.
std::optional<uint32_t> bar_id(const json::Value& v);
// A colour as "#rrggbb" (alpha 0: the game's alpha stays) or "#rrggbbaa", with or without the '#', as Kiln's 0xRRGGBBAA.
std::optional<uint32_t> parse_bar_colour(const json::Value& v);

// What bars_edit's request holds: the bar edits and, when any of order, panel or status_up is named, the layout.
struct BarsRequest {
    bool owner_plugin = false;  // "owner": "plugin": this plugin's own owner; the default is owner 0 (Kiln's)
    std::vector<KilnUiPlayerBarEdit> edits;
    bool has_layout = false;
    KilnUiPlayerBarsLayout layout{{0, 0, 0}, 0, 0};
};
// {"owner": 0|"plugin", "bars": [{"bar": <name or 0-2>, "dx", "dy", "hidden", "fill", "empty", "fill_end", "damage", "heal"}],
// "order": [<bar>, <bar>, <bar>], "panel": "<colour>", "status_up": true|false}. "bars" is needed (an empty one with nothing else
// clears the owner's set). What is named is set: dx, dy or hidden place the bar (the others of the three are 0 / false), a colour
// is set, order, panel and status_up are set. false and *err: what is wrong with it (nothing is kept).
bool parse_bars_request(const json::Value& body, BarsRequest* out, std::string* err);

// prepare, then copy: the four bars and what the edits can do. `api` NULL, or a table without set_bar_edits (header.size): a clear
// error from bars_edit; bars_state answers from an older table too (the edits part says it is not there).
HudAnswer bars_state_answer(const KilnUiPlayerBarsApi* api);
// set_bar_edits for `owner` with exactly the request (nothing: drops the owner's set), then prepare for what is on; the answer
// names the KilnResult.
HudAnswer bars_edit_answer(const KilnUiPlayerBarsApi* api, KilnOwner owner, const BarsRequest& request);

}  // namespace kiln::devbridge
