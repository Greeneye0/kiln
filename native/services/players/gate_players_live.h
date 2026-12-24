// SPDX-License-Identifier: MIT
// gate: binder playerState (the production Backend's entry points, gate_players_live.cpp)
#pragma once
#include <cstdint>

#include "kiln_api.h"

namespace kiln::gate_players_live {
// kiln_plugin_main: publishes kiln.internal.players.gate (other DLLs' old APIs tell their changes through it)
void main(const KilnApi* api, KilnOwner owner);
// on_ready: registers playerState with the Gate (kiln.internal.gate, kiln.internal.gate.actions)
void ready();
// every server-world Pre, before player join/leave events are delivered (tick thread): detaches/projects Gate rules
void sync_rules();
// every server-world Pre, after kiln.progression's (tick thread)
void pre(uint64_t step);
// the server world's session ended
void session_end();
}  // namespace kiln::gate_players_live
