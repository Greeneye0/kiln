// SPDX-License-Identifier: MIT
// kiln.screen's backdrop: exposure levelling of the blur, the part without Vulkan. The world behind Kiln's menu keeps a steadier brightness
// whatever the scene does (a dark cave and a sunlit field end up closer), within clamps, adapting slowly. No Windows, no GPU, so a host test
// runs it (tests/test_exposure.cpp); the GPU part (the measure step and its read back) is chain.cpp.
//
// How: each blurred frame, the GPU measures the eighth the blur runs on (soft-clipped, linear light): shaders/backdrop.hlsl's MEASURE step
// averages log2 luminance over a 16x16 grid of blocks, the grid is copied to a host buffer per frame slot of the pass, and when that slot's
// fence has signalled (Chain::collect) reduce_measure gives the frame's log2 geometric-mean luminance. measured() moves the adapted level
// toward it by 1 - exp(-dt / tau) of the way (dt: the frames' compose times, so the speed is the same at any frame rate); gain() is what
// the look multiplies the blur by, (target / adapted) ^ strength clamped to [min_gain, max_gain]. The readback is a few frames late,
// which a slow adaptation does not notice.
#pragma once
#include <cstdint>
#include <mutex>
#include <string>

namespace kscreen {

struct ExposureTuning {
    float target;      // the log-average luminance (linear, soft-clipped, SDR white 1.0) that gets gain 1
    float strength;    // how much of the way to the target, in stops: 1 levels fully (within the clamps), 0 is off
    float min_gain;    // a bright scene comes down at most this far (so it does not turn to mud)
    float max_gain;    // a dark scene is lifted at most this far (so night does not turn grey)
    float tau;         // seconds: the adaptation's time constant (63% of a change after tau)
    double reseed_gap; // seconds without a measurement (the backdrop was away): the next one seeds the level at once
};

// Tuning, not game data, and the only place these numbers live (docs/kiln/services/screen.md "The backdrop" says what they are; test_gpu.py
// reads them from here): target 0.12, strength 0.75, gain 0.6..1.6, tau 0.9 s, re-seed after 1 s. Picked so that a usual daytime scene
// stays near gain 1 (the approved look) and night and bright snow move toward it by about a stop at most.
constexpr ExposureTuning kExposureTuning{0.12f, 0.75f, 0.6f, 1.6f, 0.9f, 1.0};
// The measure step's grid (shaders/backdrop.hlsl Grid): 16x16 RGBA16F texels, r the mean log2 luminance of a block, g its texel count.
constexpr uint32_t kExposureGrid = 16;
// Measurements are kept in this range of log2 luminance (the shader floors luminance at 2^-12).
constexpr float kExposureLog2Min = -12.0f;
constexpr float kExposureLog2Max = 4.0f;

// An IEEE half float's bits as a float.
float half_to_float(uint16_t h);
// The measure step's grid (texels RGBA16F, 4 halves each) to the frame's mean log2 luminance, blocks weighted by their counts. False: no
// texel counted, or a value that is not finite (the measurement is dropped).
bool reduce_measure(const uint16_t* texels, uint32_t count, float* log2_mean);
// The gain for an adapted log2 luminance (1 for NaN).
float gain_for(float adapted_log2, const ExposureTuning& t = kExposureTuning);
// kiln/config/screen.json "backdropExposure" in the file's text with its white space removed: false or 0 turns the levelling off; absent,
// true, another number or anything else leaves it on (the switch has to be said to count).
bool exposure_from_config(const std::string& compact_json);

// The blur's exposure levelling, for tests and diagnostics (Chain::exposure).
struct ExposureStatus {
    bool on = false;            // built for this swapchain (the measure step and its read back) and switched on
    bool seeded = false;        // measured at least once (else the gain is 1)
    float gain = 1;             // what the next blurred frame is multiplied by
    float used = 1;             // what the last recorded blurred frame was multiplied by
    float adapted = 0;          // log2 luminance
    float measured = 0;         // log2 luminance of the last measurement
    uint32_t measurements = 0;  // since the device's objects were built
};

class Exposure {
public:
    // A frame's measurement: its compose time (seconds, a clock that only goes up) and log2 mean luminance. The first one, or one after a
    // gap longer than reseed_gap (the backdrop was away), seeds the level; any older than the last (images read back out of order) is
    // dropped, even after a long delay; the rest move it toward the measurement. NaN is ignored.
    void measured(double when, float log2_mean);
    // Forget: gain 1 until the next measurement (a lost device).
    void reset();

    float gain() const;          // what the blurred backdrop is multiplied by now
    bool seeded() const;
    float adapted() const;       // log2
    float last_measured() const; // log2
    uint32_t measurements() const;
    // How many times the level was seeded (never goes back, also not at reset): the blur's smoothing writes its kept picture over when this
    // changes, so the newly levelled picture shows at once rather than drifting in.
    uint32_t seeds() const;

private:
    mutable std::mutex mu_;
    bool seeded_ = false;
    double last_ = 0;
    float adapted_ = 0;
    float measured_ = 0;
    uint32_t count_ = 0;
    uint32_t seeds_ = 0;
};

}  // namespace kscreen
