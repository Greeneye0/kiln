// SPDX-License-Identifier: MIT
#pragma once
// The game-facing half of load_world and of state.character: it asks Kiln whether this game build is qualified, resolves what
// sigdb names, checks the four command posters, fills MenuStart's layout and posts, and hooks the three game functions
// MenuStart needs (the UI frame, the pregame state handler, the "character selected?" check) through kiln.hooks. Everything
// with logic is in menu_wire.h and menu_start.h (host-tested); this file only joins them to the real game, and runs only
// when the bridge is on and the feature is qualified. See docs/kiln/devbridge.md "load_world".
#include <functional>
#include <string>

#include "kiln_api.h"
#include "menu_start.h"
#include "service.h"

namespace kiln::devbridge {

struct GameMenuParams {
    const KilnApi* api = nullptr;
    KilnOwner owner = 0;
    std::function<void(int level, const std::string& text)> log;  // KILN_LOG_* level
    // The started world is ready: a world this game hosts steps and the local player is in it.
    std::function<bool()> world_ready;
    // Any world steps in this process (hosted or someone else's).
    std::function<bool()> any_world_running;
};

// What the plugin plugs into the service and the state. Empty unless game_menu_start returned Started.
struct GameMenu {
    std::function<Refusal(const LoadWorldParams&, std::function<void(const LoadWorldReply&)> done)> load_world;
    std::function<CharacterSelection()> character;  // the selected character, as the main menu has it
    std::function<void()> poll;                     // ends a request whose time is up (any thread)
};

enum class GameMenuResult {
    Started,        // hooked; the pieces in GameMenu work
    NotQualified,   // Kiln does not qualify this game build for it (or this is not the game client): nothing was touched
    Refused,        // qualified, but a check failed: nothing is left hooked; `why` says which
};

// Must run once, before the bridge's service starts. `why` is one plain sentence for the log.
GameMenuResult game_menu_start(const GameMenuParams& p, GameMenu* out, std::string* why);

// Stop posting when the pipe shuts down. Keep guarding an outstanding Start until it settles or the plugin unloads.
void game_menu_stop(bool unloading = false);

}  // namespace kiln::devbridge
