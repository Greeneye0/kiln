// SPDX-License-Identifier: MIT
// kiln.client's localPlayer.build action (schema/registry/localPlayer.json, lane G15): its arguments (checked against the
// schema by gate_actions.h) read into kiln.client's own KilnBuildingInput, which building input validates as for any
// caller. No game memory: the host test runs it (core/tests/client_gate_test.cpp).
//   localPlayer[world].build {action: select | place | remove | undo | dismantle, item, material, slot,
//                             position: [x, y, z], rotation: [x, y, z, w], scale: [x, y, z], target}
#pragma once
#include <cmath>
#include <string>

#include "../gate_actions.h"
#include "services/kiln_client.h"
#include "services/kiln_client_game_input.h"

namespace kiln::clientgate {

inline bool build_from_args(const kiln::gate::actions::Args& a, KilnEntity player, KilnBuildingInput* out, std::string* why) {
    KilnBuildingInput in{};
    in.size = sizeof in;
    in.player = player;
    const std::string act = a.text("action");
    in.action = act == "select" ? KILN_BUILDING_ACTION_SELECT : act == "place" ? KILN_BUILDING_ACTION_PLACE
              : act == "remove" ? KILN_BUILDING_ACTION_REMOVE : act == "undo" ? KILN_BUILDING_ACTION_UNDO
              : KILN_BUILDING_ACTION_DISMANTLE;
    in.item_id = static_cast<uint32_t>(a.integer("item", 0));
    in.material_item_id = static_cast<uint32_t>(a.integer("material", 0));
    in.slot = static_cast<uint32_t>(a.integer("slot", 0));
    in.target_entity_id = static_cast<uint32_t>(a.integer("target", 0));
    const auto p = a.vec3("position");
    in.position[0] = p.x, in.position[1] = p.y, in.position[2] = p.z;
    const auto s = a.vec3("scale", {1, 1, 1});
    in.scale[0] = s.x, in.scale[1] = s.y, in.scale[2] = s.z;
    in.rotation[3] = 1;
    const auto& r = a.json("rotation");
    if (!r.is_null()) {
        if (!r.is_array() || r.size() != 4) return *why = "gate:range: build: \"rotation\" is a quaternion [x, y, z, w]", false;
        double n = 0;
        for (size_t i = 0; i < 4; ++i) {
            if (!r[i].is_number() || !std::isfinite(r[i].get<double>())) return *why = "gate:range: build: \"rotation\" holds four numbers", false;
            in.rotation[i] = r[i].get<double>();
            n += in.rotation[i] * in.rotation[i];
        }
        if (n < 1e-12) return *why = "gate:range: build: \"rotation\" is a zero quaternion", false;
    }
    if (in.action == KILN_BUILDING_ACTION_SELECT && !in.item_id) return *why = "gate:range: build: select needs its item", false;
    if (in.action == KILN_BUILDING_ACTION_DISMANTLE && !in.target_entity_id) return *why = "gate:range: build: dismantle needs its target", false;
    const bool placed = in.action == KILN_BUILDING_ACTION_PLACE || in.action == KILN_BUILDING_ACTION_REMOVE || in.action == KILN_BUILDING_ACTION_DISMANTLE;
    if (placed && !a.has("position")) return *why = "gate:range: build: " + act + " needs its position", false;
    for (double v : in.scale)
        if (!(v > 0 && v <= 1024)) return *why = "gate:range: build: each scale is in (0, 1024]", false;
    *out = in;
    return true;
}

// kiln-core only (client_gate_kinds.cpp): the localPlayer kind's registration, and an old call of kiln.client recorded
// under its caller (action 0 build, 1 input; request: a building request's id, 0 for none)
void client_gate_start();
// a dedicated server: names the client-owned kinds no service of a server registers (client_gate_server.h)
void client_gate_server_start();
void client_gate_noted(KilnOwner owner, uint32_t action, const char* source, KilnResult rc, uint32_t request);
// localPlayer.input (v1-gate-local, client_gate_input.h): kiln.client.game_input's plays as its binder calls them, without the
// public table's record (client_game_input_service.cpp), and a revoked owner's open requests answered before the service
// ends its plays without a done (client_gate_kinds.cpp)
KilnResult game_input_play(KilnOwner owner, uint32_t flags, KilnGameInputDoneFn done, KilnHandle* out);
KilnResult game_input_play_step(KilnHandle play, const KilnGameInputStep* step, void* user, KilnGameInputResult* out);
KilnResult game_input_unsubscribe(KilnHandle handle);
void client_gate_input_owner_gone(KilnOwner owner);

}  // namespace kiln::clientgate
