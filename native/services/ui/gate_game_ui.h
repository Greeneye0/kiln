// SPDX-License-Identifier: MIT
// localRender.gameUi (schema/registry/localRender.json; v1-gate-local): Kiln's own lines in the game's menus and popups are a
// record, made once each under kiln.ui when they go in (gate_kind.cpp gate_game_ui). No mod's request runs them, so a
// request is answered with that, in plain words. Header only, so the host tests answer it as kiln.ui does.
#pragma once

#include "../../core/src/gate_actions.h"

namespace kui {

inline void gate_game_ui_request(void*, kiln::gate::actions::Call& c) {
    c.refuse("gate:refused: gameUi: Kiln's own menu and popup lines are a record of what Kiln shows; no mod's request runs "
             "them");
}

}  // namespace kui
