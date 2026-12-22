// SPDX-License-Identifier: MIT
// kiln-emf's real canvas adapter (native/plugins/emf/src/canvas_host.cpp on canvas_model.cpp) for a test of kiln.map's
// producer: what a mod calls and what kiln-emf calls by itself, without kiln-emf's internal headers (they have a windows.h
// shim of their own). Built by test-ui-map.sh as ui_map_emf_adapter.cpp.
#pragma once
#include <cstdint>
#include <string>
#include <vector>

#include "../../plugins/emf/include/emf/emf_api.h"
#include "services/kiln_map.h"

namespace emfadapter {

constexpr uint64_t kOwner = 77;      // kiln-emf's own owner, of the canvases of a mod that has none
constexpr uint64_t kModOwner = 100;  // mod n's own owner ("emf:<id>" in a game): kModOwner + n

void start(const KilnMapApi* map);  // a plugin just started: no canvases, this kiln.map (null: none)
void use(const KilnMapApi* map);    // kiln.map comes, goes or answers differently
void stop();                        // the plugin unloads

// EMF v35 canvas_set / canvas_draw, called by "mod1", "mod2", ...
bool set(int mod, const char* id, const EmfCanvas* c);
bool draw(int mod, const char* id, const EmfCanvasCmd* cmds, uint32_t count);

void step(uint64_t ms = 16);  // a client step, so many milliseconds after the last one
void world_stops();           // the client's world

// What kiln-emf's private service tells Kiln.Ui.
struct Item {
    uint32_t kind = 0;  // KILN_EMF_ITEM_*
    uint64_t image = 0;
    float a[9] = {};
    std::string text;
};
std::vector<Item> items(const char* id);
bool map_ready(const char* id);
size_t canvases();
std::vector<std::string>& log();

}  // namespace emfadapter
