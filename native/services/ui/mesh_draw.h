// SPDX-License-Identifier: MIT
#pragma once
#include "frame_stages.h"
namespace kui::mesh {
KilnResult KILN_CALL submit(KilnOwner, KilnHandle, const KilnRenderMesh*, KilnHandle*);
KilnResult KILN_CALL read(KilnOwner, KilnHandle, KilnRenderMeshState*);
void visit(const stages::Frame&, const stages::Stage&);
void retire(KilnOwner);
void invalidate(uint32_t);
void shutdown();
} // namespace kui::mesh
