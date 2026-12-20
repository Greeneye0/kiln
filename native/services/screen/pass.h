// SPDX-License-Identifier: MIT
// kiln.screen's Vulkan work inside one present: copy the frame, draw over it, chain into the present through a semaphore. No Windows here, so
// the same code runs under tests/screengpu.cpp on any Vulkan device, with validation layers on.
//
// The promise: a present never waits for this. Everything that can take long (the pipeline, memory) is built on a thread of its own; until it
// is there frames pass through untouched. Each swapchain image has two frame slots (frames.h): a frame whose image's last frame is still on the
// GPU records into the other one; only with both on the GPU is it left alone, after a wait of at most 2 ms. Any failure turns the pass off
// with one log line and leaves the game's semaphores unused, so the present goes on as the game asked.
#pragma once
#include <cstdint>
#include <memory>
#include <string>

#include "backdrop.h"
#include "core.h"
#include "exposure.h"
#include "services/kiln_ui.h"

namespace kscreen {

using LogFn = void (*)(int level, const char* text);

struct PassStatus {
    bool off = false;
    bool ready = false;
    uint32_t transfer = 0;
    uint32_t format = 0, width = 0, height = 0;
    uint64_t frames = 0, skipped = 0;
    double pipeline_ms = 0;
    std::string reason;
    // the backdrop (chain.cpp)
    bool backdrop_off = false;   // it cannot run here (backdrop_reason); the effects may still
    bool blur = true;            // the blur can run (else BLUR is drawn as DIM)
    bool stepped_aside = false;  // it costs more than the budget on this swapchain: Kiln's menus dim the game themselves
    uint32_t shown = 0;          // KILN_SCREEN_BACKDROP_* of the last present
    uint64_t backdrop_frames = 0;
    uint32_t backdrop_width = 0, backdrop_height = 0;
    float backdrop_gpu_ms = 0;
    std::string backdrop_reason;
};

class Pass {
public:
    explicit Pass(LogFn log);
    ~Pass();

    // Render thread, never waits. True: this swapchain can be drawn to now. False: not yet (it starts the build), or it is off. backdrop: a
    // backdrop is asked for, so its chain is built too (on its own thread, once the rest is there; backdrop_ready says when).
    bool prepare(const KilnUiPreOverlay& p, bool backdrop = false);
    // After prepare said true: the backdrop can be drawn on this swapchain now (at least dimmed).
    bool backdrop_ready() const;

    // Render thread, after prepare said true. True: the work is submitted, it waited on p.wait_semaphores, and *out_semaphore is what the
    // present waits on instead. False: nothing was submitted, and the game's semaphores are untouched. frame.resolution and frame.transfer are
    // filled here. frame.count 0: no effects; backdrop.weight 0: no backdrop (one of the two is drawn, else nothing is submitted).
    bool present(const KilnUiPreOverlay& p, GpuFrame& frame, const BackdropFrame& backdrop, void** out_semaphore);

    // What a swapchain or (swapchain null) a whole device owned goes. Blocks until the work in flight is done, for at most a second; past that
    // the objects are left alone rather than destroyed under the GPU.
    void gone(void* device, void* swapchain);

    // Frees the copy of the frame and the rest of what only a playing effect or a backdrop needs (the blur's levels), once nothing is in
    // flight. Never waits: false means "not yet", so call it again next frame. The pipelines stay.
    bool release_when_idle();

    bool off() const;
    // The backdrop cannot run (its chain could not be built): the effects may still.
    bool backdrop_off() const;
    PassStatus status() const;
    // KILN_SCREEN_BACKDROP_* the last present drew (NONE: it drew none, or present said false).
    uint32_t drawn_mode() const;
    // The backdrop steps aside on this swapchain: it costs more than the budget (until that swapchain goes or another one is built).
    bool backdrop_stepped_aside() const;
    // Low end: a backdrop whose fastest frame of a window of 31 (no effects in them) took longer than this, in ms, steps aside on this
    // swapchain (Kiln's menus dim the game themselves). kBackdropBudgetMs by default; tests set it.
    void set_backdrop_budget(float ms);
    // The blur's exposure levelling (chain.h): tests and diagnostics.
    ExposureStatus backdrop_exposure() const;
    // The levelling on (the default) or off: kiln/config/screen.json "backdropExposure".
    void set_backdrop_exposure(bool on);
    // The blur's temporal smoothing (chain.h): its time constant in seconds, kBackdropSmoothSeconds by default; 0 turns it off.
    void set_backdrop_smoothing(float seconds);

private:
    struct Impl;
    std::unique_ptr<Impl> d_;
};

}  // namespace kscreen
