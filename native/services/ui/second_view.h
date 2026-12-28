// SPDX-License-Identifier: MIT
// kiln.ui: a second view of the world, live (second_view.cpp over second_view_core.h; since 1.0). kiln.render's view_set and
// view_read, and the ends of what they take part in.
#pragma once
#include "services/kiln_render.h"

namespace kui::wview {

KilnResult KILN_CALL view_set(KilnOwner owner, KilnHandle handle, const KilnRenderView* view, KilnHandle* out);
KilnResult KILN_CALL view_read(KilnOwner owner, KilnHandle handle, KilnRenderViewState* out);

// The views of all mods, and those of them whose pictures arrive (registry localRender: views.open, views.live). Any thread.
void views_count(uint32_t* open, uint32_t* live, uint32_t* objects, uint32_t* actors);

// The end of a mod is told to kiln.ui on this build: without that no view is taken.
void views_ready(bool cleanup);
void views_retire(KilnOwner owner);  // a mod is unloading: its views are over for it at once
void views_shutdown();               // the process ends: nothing more is made or drawn

}  // namespace kui::wview
