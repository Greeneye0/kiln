// SPDX-License-Identifier: MIT
// A native mod's own code inside the game's glide step (docs/kiln/services/rules.md, "Your own code in the glide step").
// While a gliding player holds the stick forward, this builds up to 6 m/s of extra speed along the way they fly. It keeps
// that part apart from the game's own speed: out of the velocity before the game's part of the step, back in after it, and
// gone in the step the stick is let go. The server and the player's own game load the mod and do the same from the same
// input, so the two agree. The numbers are this sample's own.
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>

#include "game_functions/rules.g.h"
#include "kiln_native.h"
#include "services/kiln_gate.h"

namespace {
namespace glide = kiln::gate::functions::rules::glideStep;

constexpr float kPerStep = 0.2f, kMost = 6.0f;  // m/s
constexpr int64_t kStaleMs = 250;               // a part not touched for this long belongs to a glide that ended

int64_t g_velocity = -1, g_input = -1, g_stick = -1;  // where the glide step keeps them (sigdb layout constants)
kiln::gate::functions::Subscription g_before, g_after;

// The mod's part of one velocity. A server and a player's game in one process have their own velocity each.
struct Part {
    std::atomic<float*> of{nullptr};
    std::atomic<int64_t> at{0};
    float v[3]{};
};
Part g_parts[32];

int64_t now_ms() {
    using namespace std::chrono;
    return duration_cast<milliseconds>(steady_clock::now().time_since_epoch()).count();
}

// on the game's job workers: no allocation, no lock
Part* part_of(float* velocity) {
    const int64_t now = now_ms();
    for (Part& p : g_parts)
        if (p.of.load() == velocity) {
            if (now - p.at.exchange(now) > kStaleMs) p.v[0] = p.v[1] = p.v[2] = 0;
            return &p;
        }
    for (Part& p : g_parts) {
        float* old = p.of.load();
        if ((!old || now - p.at.load() > kStaleMs) && p.of.compare_exchange_strong(old, velocity)) {
            p.v[0] = p.v[1] = p.v[2] = 0;
            p.at.store(now);
            return &p;
        }
    }
    return nullptr;
}

// this row's pointer to a component; nullptr when the character has none
template <class T>
T* row(void* iterator, int64_t at) {
    T* p = nullptr;
    std::memcpy(&p, static_cast<const uint8_t*>(iterator) + at, sizeof p);
    return p;
}

// before the game's part: the speed is the game's own again
void before(glide::BeforeEvent& ev) {
    float* v = row<float>(ev.iterator, g_velocity);
    if (!v || !row<const uint8_t>(ev.iterator, g_input)) return;  // players only
    if (Part* p = part_of(v))
        for (int i = 0; i < 3; ++i) v[i] -= p->v[i];
}

// after it: read the speed and the input, change the mod's part, put it back
void after(glide::AfterEvent& ev) {
    float* v = row<float>(ev.iterator, g_velocity);
    const uint8_t* input = row<const uint8_t>(ev.iterator, g_input);
    if (!v || !input) return;
    Part* p = part_of(v);
    if (!p) return;
    float stick[2];  // the movement stick: x right, y forward
    std::memcpy(stick, input + g_stick, sizeof stick);
    const float speed = std::sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
    const float had = std::sqrt(p->v[0] * p->v[0] + p->v[1] * p->v[1] + p->v[2] * p->v[2]);
    const float mine = stick[1] > 0.5f && std::isfinite(speed) && speed > 0.1f ? std::fmin(had + kPerStep, kMost) : 0.0f;
    for (int i = 0; i < 3; ++i) {
        p->v[i] = mine > 0 ? v[i] / speed * mine : 0;
        v[i] += p->v[i];
    }
}

bool constant(const KilnApi* api, const char* name, int64_t* out) {
    return api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK && *out >= 0;
}
}  // namespace

extern "C" __declspec(dllexport) int KILN_CALL kiln_native_init(const KilnNativeContext* ctx) {
    if (!KILN_NATIVE_CONTEXT_HAS_V1(ctx)) return KILN_NATIVE_INIT_UNSUPPORTED;
    const KilnApi* api = ctx->api;
    if (!ctx->hooks_enabled || !kiln::gate::functions::bind_from(api) || !glide::is_resolved() ||
        !constant(api, "rules/glide.velocity", &g_velocity) || !constant(api, "rules/loco.player_input", &g_input) ||
        !constant(api, "rules/input.stick", &g_stick))
        return KILN_NATIVE_INIT_UNSUPPORTED;  // this game build has no place for one of them

    // say which fields the mod's own code writes, so that other mods' holds on them can tell
    const auto* gate = static_cast<const KilnGateApi*>(
        api->service(KilnStr{KILN_GATE_SERVICE, sizeof(KILN_GATE_SERVICE) - 1}, KILN_GATE_VERSION));
    if (gate && gate->header.size >= offsetof(KilnGateApi, declare_in_place) + sizeof(void*))
        for (const char* ref : {"playerState[*].velocity.x", "playerState[*].velocity.y", "playerState[*].velocity.z"})
            gate->declare_in_place(ctx->owner, KilnStr{ref, std::strlen(ref)});

    g_before = glide::before<&before>(ctx->owner);
    g_after = glide::after<&after>(ctx->owner);
    return g_before.ok() && g_after.ok() ? KILN_NATIVE_INIT_OK : KILN_NATIVE_INIT_FAILED;
}
