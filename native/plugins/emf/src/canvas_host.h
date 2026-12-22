// SPDX-License-Identifier: MIT
// gate: binder hosted (kiln-emf: calls into kiln.map's canvases and its own private service; it writes no game memory)
// EMF v35 canvases on Kiln, the part that touches Kiln (canvas_host.cpp; the model without the game is canvas_model.*).
// The store of canvases is kiln-emf's, the owner of a canvas is the calling mod. Two things draw them:
//  - the MAP command: the game, through kiln.map v5's canvases. For every canvas that is not hidden and whose list has a MAP,
//    one kiln.map canvas (owner: the calling mod's own, "emf:<id>", so the frame's draw limit counts the mods one by one;
//    kiln-emf's for a mod that has none; every Lua script is the one mod "lua") is kept after each client step, laid out
//    against the game's UI canvas. A valid list is taken whether kiln.map can draw it or not: it is kept, and the map comes
//    by itself when kiln.map can;
//  - everything else: Kiln.Ui, from the private service kiln.emf.canvas (canvas_service.h), which gets the canvases as flat
//    items in canvas units.
// Where the items' inputs come from is given at start (canvas_init), so the host tests can give their own.
#pragma once
#include <functional>
#include <vector>

#include "canvas_model.h"
#include "emf_internal.h"

namespace kemf {

struct CanvasSources {
    // The fog of war as a copy of this moment (0 unexplored .. 1 explored at a world point); false without one. Asking
    // keeps the copy fresh (api_map.cpp).
    bool (*fog)(std::function<float(double, double)>* out) = nullptr;
    // The markers flagged EMF_MARKER_MINIMAP, placed (api_markers.cpp).
    void (*markers)(std::vector<canvas::MiniMarker>* out) = nullptr;
    // image_load's handle as a kiln.ui image: true when the picture exists or is on its way; *out is 0 until it is there
    // (api_windows.cpp image_native).
    bool (*image)(uint32_t icon, KilnHandle* out) = nullptr;
};
void canvas_init(const CanvasSources& sources);

// canvas_set / canvas_draw of the calling mod (api_view.cpp); the return values and refusals are EMF's.
bool canvas_api_set(Mod* m, const char* id, const EmfCanvas* c);
bool canvas_api_draw(Mod* m, const char* id, const EmfCanvasCmd* cmds, uint32_t count);

// After each client step, on that world's thread: the kiln.map canvases follow the store.
void canvas_client_step();
// A world stops. The client's: its map canvases go; the canvases and their lists stay, as in EMF (a mod may set them once), and
// are drawn again in the next client world.
void canvas_world_stopping(uint8_t kind);
// The plugin unloads: the kiln.map canvases are destroyed and the store is emptied; nothing is taken or made after that until
// canvas_init. (No mod is ever unloaded before that; a Lua script removes its own canvases when it goes.)
void canvas_shutdown();

canvas::CanvasStore& canvas_store();  // tests

// api_map.cpp: a sampler over the fog copy of this moment, false without one (it also notes that the fog is wanted).
bool fog_source(std::function<float(double, double)>* out);
// api_markers.cpp: the markers of marker_set that carry EMF_MARKER_MINIMAP; a marker that follows an entity is where that
// entity was after the last client step (minimap_follow reads it, api_view.cpp).
void minimap_markers(std::vector<canvas::MiniMarker>* out);
bool minimap_markers_follow();  // true: some marker follows an entity
void minimap_follow_step(const std::function<bool(uint32_t entity, double* x, double* z)>& where);

}  // namespace kemf
