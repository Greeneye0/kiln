#!/usr/bin/env bash
# Host tests of kiln-emf against fake Kiln services (no game, no Wine): terrain, ground, the map and its actions, markers,
# spawning, hits, players, texts, buffs, canvases, mod messages, portraits, the entity listing, mod costs and villagers.
set -euo pipefail
. "$(cd "$(dirname "$0")" && pwd)/common.sh"
t_terrain() {
# v44/v45/v47 terrain translation, async queue and callback timing (ASan+UBSan, then TSan for the concurrent cases).
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/terrain_test.cpp" "$here/../src/api_terrain.cpp" -o "$out/terrain_test"
"$out/terrain_test"
"$out/terrain_test" unload
"$out/terrain_test" unload-pre
}
par terrain t_terrain
t_terrain_tsan() {
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=thread -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/terrain_test.cpp" "$here/../src/api_terrain.cpp" -o "$out/terrain_test_tsan"
terrain_tsan=("$out/terrain_test_tsan")
if command -v setarch >/dev/null; then terrain_tsan=(setarch "$(uname -m)" -R "${terrain_tsan[@]}"); fi
"${terrain_tsan[@]}"
"${terrain_tsan[@]}" unload
"${terrain_tsan[@]}" unload-pre
}
par terrain_tsan t_terrain_tsan
t_ground() {
# v34 ground_at (kiln#142 G1): EMF's ground search on kiln.queries rays/water and kiln.build loading, the model and the
# production adapter on fake services.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/ground_test.cpp" "$here/../src/api_v40.cpp" "$here/../src/api_ground.cpp" "$here/../src/ground_model.cpp" -o "$out/ground_test"
"$out/ground_test"
}
par ground t_ground
t_map() {
# v34 cursor/clicks and v35 fog/game-map snapshots on native map services.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/map_test.cpp" "$here/../src/api_map.cpp" -o "$out/map_test"
"$out/map_test"
}
par map t_map
t_actions() {
# Native map-action registration and callback translation, with the owning registry model.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    -I"$here/../../../core/src/services" "$here/actions_test.cpp" "$here/../src/api_v40.cpp" "$here/../src/api_actions.cpp" -o "$out/actions_test"
"$out/actions_test"
}
par actions t_actions
t_markers() {
# v33 markers and v47 bars on kiln.markers (0.2.0-dev.31.13): the production adapter with a fake kiln.markers.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/markers_test.cpp" "$here/../src/api_markers.cpp" -o "$out/markers_test"
"$out/markers_test"
"$out/markers_test" no-service
}
par markers t_markers
t_spawn() {
# Spawn-time yaw and component forwarding use the production adapter (no game).
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/spawn_test.cpp" "$here/../src/api_spawn.cpp" -o "$out/spawn_test"
"$out/spawn_test"
}
par spawn t_spawn
t_hits() {
# v31 on_hit through the production event relay (0.2.0-dev.30.3)
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/hits_test.cpp" "$here/../src/api_hits.cpp" "$here/../src/hits_model.cpp" "$here/../src/api_events.cpp" \
    "$here/../src/api_hit_rules.cpp" "$here/../src/hit_rules_model.cpp" "$here/../src/api_environment_hits.cpp" -o "$out/hits_test"
for mode in "" before environment no-mods no-relay mod-event bad-layout bad-size item-layout; do "$out/hits_test" $mode; done
}
par hits t_hits
t_players() {
# v28 on_player through the production event relay, v29 item_name and game_language (0.2.0-dev.32.17; also built
# natively: emf-players-test, emf-text-test)
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/players_test.cpp" "$here/../src/api_players.cpp" "$here/../src/players_model.cpp" "$here/../src/api_events.cpp" \
    -o "$out/players_test"
for mode in "" host unavailable goes-off no-types no-mods; do "$out/players_test" $mode; done
}
par players t_players
t_text() {
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/text_test.cpp" "$here/../src/api_text.cpp" -o "$out/text_test"
"$out/text_test"
}
par text t_text
t_buffs() {
# v32 buffs and v35 player_view (0.2.0-dev.31.13): the production adapters with fake services; the two Impact programs
# through kiln.abilities' own verifier
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread -D__fastcall= \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    -I"$here/../../../services/abilities" \
    "$here/buffs_test.cpp" "$here/../src/buffs_model.cpp" "$here/../src/api_buffs.cpp" "$here/../src/api_view.cpp" \
    "$here/../src/canvas_host.cpp" "$here/../src/canvas_model.cpp" \
    "$here/../src/api_v40.cpp" "$here/../src/api_terrain.cpp" "$here/../../../services/abilities/verify.cpp" -o "$out/buffs_test"
for mode in "" client server; do "$out/buffs_test" $mode; done
}
par buffs t_buffs
t_canvas() {
# v35 canvases: the model without the game (src/canvas_model.*: the store, the layout, the fog cells, the kiln.map canvas of a
# MAP command and the list as flat items), then canvas_host.cpp over a fake kiln.map v5 (the calling mod's canvases, the
# private service kiln.emf.canvas and the kiln.map canvases)
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/../include" -I"$here/../src" \
    "$here/canvas_test.cpp" "$here/../src/canvas_model.cpp" -o "$out/canvas_test"
"$out/canvas_test"
}
par canvas t_canvas
t_canvas_host() {
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/canvas_host_test.cpp" "$here/../src/canvas_host.cpp" "$here/../src/canvas_model.cpp" -o "$out/canvas_host_test"
"$out/canvas_host_test"
}
par canvas_host t_canvas_host
t_canvas_host_tsan() {
# the same under TSan (canvases set, drawn, read, stepped and ended from several threads at once)
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=thread -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/canvas_host_test.cpp" "$here/../src/canvas_host.cpp" "$here/../src/canvas_model.cpp" -o "$out/canvas_host_test_tsan"
if command -v setarch >/dev/null; then setarch "$(uname -m)" -R "$out/canvas_host_test_tsan"; else "$out/canvas_host_test_tsan"; fi
}
par canvas_host_tsan t_canvas_host_tsan
t_net() {
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread -DKEMF_NET_CLIENT_TEST \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../core/src" -I"$here/../../../third_party" -I"$here/../../../services/players" \
    "$here/net_test.cpp" "$here/../src/api_net.cpp" "$here/../src/api_net_client.cpp" \
    "$here/../src/net/net_service.cpp" "$here/../src/net/net_link.cpp" "$here/../src/net/net_line.cpp" "$here/../src/net/net_peers.cpp" \
    "$here/../../../core/src/services/game_functions_core.cpp" \
    -o "$out/net_test"
"$out/net_test"
}
par net t_net
t_portraits() {
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread -DKEMF_PORTRAIT_TEST \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" -I"$here/../../../third_party" \
    "$here/portraits_test.cpp" "$here/../src/api_portraits.cpp" "$here/../src/v26_model.cpp" -o "$out/portraits_test"
"$out/portraits_test" "$out"
}
par portraits t_portraits
t_entity_scan() {
# for_each_entity's entity-map read and the per-mod cost line (0.2.0-dev.30.7); the benchmark at -O2 without sanitizers
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/../src" \
    "$here/entity_scan_test.cpp" -o "$out/entity_scan_test"
"$out/entity_scan_test"
}
par entity_scan t_entity_scan
t_mod_cost() {
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/mod_cost_test.cpp" -o "$out/mod_cost_test"
"$out/mod_cost_test"
}
par mod_cost t_mod_cost
t_villagers() {
# v46 typed villager movement and HOLD rules, production adapter/model.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/villagers_test.cpp" "$here/../src/api_villagers.cpp" "$here/../src/villager_model.cpp" -o "$out/villagers_test"
"$out/villagers_test"
}
par villagers t_villagers
par_wait
