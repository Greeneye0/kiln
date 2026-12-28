// SPDX-License-Identifier: MIT
// Copyright (c) 2026 GreeneyeDS (Town Portals 2.0.14: a game-owned picture of the scene kept between frames)
// Game pictures kept for the game's own passes (scene_picture.cpp). The rules are scene_picture_core.h's.
#pragma once
#include <memory>

#include "scene_picture_core.h"
#include "view_target_core.h"

namespace kui::scene_pictures {
// Keeps the world captures of a render texture as a game image, too, while the lease lives. Null: `why` says why.
// Any thread. Nothing of the game is hooked, read or allocated before the first lease.
using Lease = std::shared_ptr<const uint64_t>;
Lease keep(KilnOwner owner, KilnHandle texture, uint32_t width, uint32_t height, bool depth, const char** why);
bool leased();                        // one relaxed load: a pass may have a picture to write
bool expects(KilnHandle texture);     // a single capture waits for the pass that fills the game's image too
void drop(KilnHandle texture);        // the render texture ended
void retire(KilnOwner owner);
void invalidate();                    // another world

// The game's render thread, while it records a pass.
bool begin(KilnHandle texture, uint64_t graph, const kpicture::Description& what, kpicture::Write* out);
void abandon(uint64_t serial);
bool unposed();                       // one relaxed load: a view's end has a camera to give
void pose(uint64_t view, uint64_t frame, const kpicture::Camera& camera);
bool sample(uint64_t lease, uintptr_t graph, uint64_t frame, kpicture::Shown* out, const char** why);
// The game's command executor: check the declaration before recording, then mark the copy recorded.
bool pending(KilnHandle texture, uint64_t serial);
void executed(uint64_t serial);
// Any thread.
bool latest(uint64_t lease, kpicture::Description* out, const char** why);

// What a second view is drawn into: a colour and a depth image of the game's graph that belong together
// (view_target_core.h). They are made at the start of the next frame and go back by themselves after the lease ended and
// the graphics card is past the last frame that used them. Any thread; null: `why` says why. Nothing before the first one.
Lease keep_target(KilnOwner owner, uint32_t width, uint32_t height, const char** why);
// The game's render thread, for a view recorded in this frame. False: not yet, `why` says why.
bool target(const Lease& lease, uintptr_t graph, uint64_t frame, ktarget::Target* out, const char** why);

// character_preview.cpp's RecordHook link: nothing without a lease or an image that is still going back.
bool busy();
void frame(uintptr_t app);
void shutdown();
}  // namespace kui::scene_pictures
