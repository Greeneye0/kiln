// SPDX-License-Identifier: MIT
// What a frame costs (1.0): Kiln's own processor time and the game's own time stamps of its graphics work, the whole
// frame's and a second view's (kiln_render.h KilnRenderWork). work_time.cpp; the sums are work_time_core.h.
#pragma once
#include <cstdint>

#include "frame_stages.h"
#include "work_time_core.h"

namespace kui::work_time {
using kwork::Part;
extern kwork::Core core;

// kiln.render's work_read. Any thread. The first question puts the link in; it goes about two seconds after the last.
KilnResult KILN_CALL read(KilnHandle view, KilnRenderWork* out);

// The render thread, at the start of every frame. One relaxed load while nobody asks.
void frame();

inline bool wanted() { return core.wanted(); }

// Kiln's own work in this scope, to one part of a frame (0: the frame being recorded). Not around the game's own code.
// Reads no clock while nobody asks.
class Own {
    const Part part_;
    const uint64_t frame_;
    int64_t start_ = 0;

public:
    explicit Own(Part part, uint64_t frame = 0);
    ~Own();
    Own(const Own&) = delete;
    Own& operator=(const Own&) = delete;
};

// A second view's drawing, around the call that records it, on the thread that records it. `scope`: the pass scope or
// engine context the drawing gets; `f`: the checked frame, with its device and number. Counts nothing while nobody asks.
class Drawing {
    const uint64_t view_;
    uintptr_t frame_object_ = 0;
    uint64_t number_ = 0;
    uint32_t first_ = 0;

public:
    Drawing(uint64_t view, const stages::Frame& f, const void* scope);
    ~Drawing();
    Drawing(const Drawing&) = delete;
    Drawing& operator=(const Drawing&) = delete;
};

// on_ready: sigdb's names. Without them the processor's share is still counted.
void ready();
void invalidate();
void shutdown();
}  // namespace kui::work_time
