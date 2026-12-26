// SPDX-License-Identifier: MIT
#pragma once
#include "frame_stages.h"
namespace kui::mesh {
KilnResult KILN_CALL submit(KilnOwner, KilnHandle, const KilnRenderMesh*, KilnHandle*);
KilnResult KILN_CALL read(KilnOwner, KilnHandle, KilnRenderMeshState*);
KilnResult KILN_CALL material(KilnOwner, KilnHandle, KilnRenderMaterial*);
void visit(const stages::Frame&, const stages::Stage&);
bool room_for_picture(uintptr_t graph, uintptr_t heap, uint64_t bytes);
void pictures_pumped(uintptr_t graph, uint64_t completed);
void retire(KilnOwner);
void invalidate(uint32_t);
void shutdown();
} // namespace kui::mesh
