// SPDX-License-Identifier: MIT
// Client-side AnimationGraphSlotComponent retargeting around client_entity_attachment.
//
// In enshrouded.exe, #605 update_animation_graph_slots_2 computes AnimationGraphSlotComponent
// from RenderTransform BEFORE #608 client_entity_attachment snaps an attached entity's
// RenderTransform to its parent (e.g. a mounted rider snapped to a horse) and BEFORE #609
// slot_attachment positions held weapons, shield, and quiver from AnimationGraphSlotComponent.
// Wrapping client_entity_attachment on KILN_WORLD_CLIENT and retargeting the entity's
// AnimationGraphSlotComponent to the post-attachment RenderTransform removes weapon/shield/quiver
// jitter and detachment without requiring any new SigDB symbols.
#pragma once
#include "kiln_api.h"

namespace kw::client_attachment_slots {

void ready();                                    // on_ready: validate reflected layouts on client
bool pre(const KilnTickInfo* tick);              // client world Pre: install/check wrap; true when a new wrap was queued
void world_event(const KilnWorldEvent* event);   // client world STARTED/STOPPING: reset session-scoped slot index
void shutdown();                                 // on_unload: unwrap and disable

}  // namespace kw::client_attachment_slots
