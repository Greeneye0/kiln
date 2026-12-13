// SPDX-License-Identifier: MIT
// ui.local_silhouette (api-appearance S, 0.2.0-dev.33): the row of Ui.World.LocalSilhouette, a faint tinted copy of the local player's
// animated pose that only this player sees while the body is hidden. kiln-ui reports it (character_preview.cpp, next to the preview's rows:
// the silhouette would reuse the preview renderer's lifetime). Off on every build for now. A pass needs the hidden local body's evaluated pose
// and skin palette before the game discards it, a material-independent mask drawn at that pose, a match of the local body every frame and
// scene occlusion, and none of these is proved. An unverified pass is withheld. ui.self_invisible is untouched: no write to the game's Hide,
// state flags, materials or dissolve, and nothing is sent. Plain logic: host-tested in tests/local_silhouette_test.cpp.
#pragma once
#include <cstdint>
#include <cstdio>
#include "services/kiln_caps.h"

namespace kui::silhouette {

struct Row {
    uint32_t state = KILN_CAP_UNAVAILABLE, reason = KILN_CAP_REASON_POLICY;
    char text[256] = "";
};

inline Row capability_row(bool client) {
    Row r;
    r.reason = client ? KILN_CAP_REASON_POLICY : KILN_CAP_REASON_WRONG_SIDE;
    std::snprintf(r.text, sizeof r.text, "%s",
                  client ? "held: the hidden local body's evaluated pose and skin palette, and a mask drawn from them, are not proved on "
                           "this game build; no extra pass is drawn"
                         : "the local silhouette draws only in a game client");
    return r;
}

}  // namespace kui::silhouette
