/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with header.version and header.size, never an ABI promise.
 *
 * kiln.internal.vfx.subsurface v1 (light under the skin; docs/kiln/modding/materials.md): from kiln.vfx to kiln.ui.
 * kiln.vfx counts, while it builds this start's materials, those that ask for it. kiln.ui asks when the game creates its
 * lighting shader and its model shaders: 0 leaves every one of them the game's own. Published by kiln-vfx.dll in the game
 * client only; resolved through the KilnApi of kiln/services DLLs only (the core's kiln.internal. rule). Without the table
 * (another kiln.vfx) the shaders stay the game's.
 *  - wanted(): the number of this start's materials with light under the skin; 0 also before they are built. Any thread.
 *  - report(state, reason, why): kiln.ui's outcome, for the capability row vfx.subsurface (KILN_VFX_SUBSURFACE_*). With
 *    OFF, reason KILN_CAP_REASON_POLICY when a switch turned it off; any other is kept as KILN_CAP_REASON_FAULTED. The
 *    first OFF stays for the session. Any thread.
 */
#pragma once
#include <cstddef>
#include <cstdint>

#include "kiln_api.h"

#define KILN_VFX_SUBSURFACE_INTERNAL_SERVICE "kiln.internal.vfx.subsurface"
#define KILN_VFX_SUBSURFACE_INTERNAL_VERSION 1u

extern "C" {

/* report() states */
enum {
    KILN_VFX_SUBSURFACE_PATCHED = 1, /* patched shaders went to the driver; the lighting pipeline isn't made yet */
    KILN_VFX_SUBSURFACE_RUNS = 2,    /* the lighting pipeline was made with the patched shader */
    KILN_VFX_SUBSURFACE_OFF = 3,     /* the game's light stays (switched off, refused by the matcher or the driver) */
};

typedef struct KilnVfxSubsurfaceInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnVfxSubsurfaceInternalApi), KILN_VFX_SUBSURFACE_INTERNAL_VERSION } */
    uint32_t(KILN_CALL* wanted)(void);
    void(KILN_CALL* report)(uint32_t state, uint32_t reason, const char* why);
} KilnVfxSubsurfaceInternalApi;

}  // extern "C"

#include <algorithm>
#include <atomic>
#include <cstring>
#include <mutex>
#include <string>

#include "services/kiln_caps.h"

namespace kvx::subsurface {

// Only the first replacement accepted for a game material is served. Called after serve, under the boot lock.
inline uint32_t served_count(const auto& materials, const auto& replacements) {
    uint32_t count = 0;
    for (const auto& m : materials) {
        if (!m.subsurface) continue;
        if (!m.replaces) {
            ++count;
            continue;
        }
        // For an edit, the first override in load order already owns the request while the game loads its
        // original bytes. The editor holds all overrides of that GUID together until resources are ready.
        const auto first = std::find_if(replacements.begin(), replacements.end(), [&](const auto& r) {
            if (r.guid != m.guid) return false;
            if constexpr (requires { r.waiting; }) return r.served || r.waiting;
            return r.served;
        });
        if (first != replacements.end() && first->mod == m.mod && first->name == m.name) ++count;
    }
    return count;
}
uint32_t built_count();  // boot.cpp, after the client file build

// Only kiln.vfx owns this state. The table exposes a count and a report, never STL objects across DLLs.
class State {
    struct Row {
        uint32_t state, reason;
        std::string text;
    };
    const KilnCapsApi* caps_ = nullptr;
    KilnOwner owner_ = 0;
    std::atomic<uint32_t> count_{0};
    std::mutex mu_;
    Row row_{KILN_CAP_PENDING, KILN_CAP_REASON_SESSION, "Waiting for the mods' materials."};
    uint32_t ui_ = 0;
    bool publishing_ = false, again_ = false;

    // A subscriber may report back. Publish unlocked and always finish with the newest row.
    void refresh(std::unique_lock<std::mutex>& lock) {
        if (!caps_ || !caps_->report) return;
        if (publishing_) {
            again_ = true;
            return;
        }
        do {
            again_ = false;
            const Row r = row_;
            publishing_ = true;
            lock.unlock();
            constexpr char name[] = "vfx.subsurface";
            caps_->report(owner_, {name, sizeof name - 1}, r.state, r.reason, {r.text.data(), r.text.size()});
            lock.lock();
            publishing_ = false;
        } while (again_);
    }

public:
    void start(const KilnCapsApi* caps, KilnOwner owner) {
        std::unique_lock lock(mu_);
        if (caps && caps->header.size >= offsetof(KilnCapsApi, report) + sizeof(void*)) caps_ = caps;
        owner_ = owner;
        refresh(lock);
    }

    uint32_t wanted() const { return count_.load(std::memory_order_acquire); }

    void publish(uint32_t count, bool has_ui) {
        std::unique_lock lock(mu_);
        count_.store(has_ui ? count : 0, std::memory_order_release);
        if (ui_) return;
        if (!has_ui)
            row_ = {KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "Kiln's UI service is missing or disabled."};
        else if (!count)
            row_ = {KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SESSION, "No material of a mod asks for light under the skin this start."};
        else
            row_ = {KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SESSION, "Waiting for the game's lighting pipeline."};
        refresh(lock);
    }

    void report(uint32_t state, uint32_t reason, const char* why) {
        std::unique_lock lock(mu_);
        if (state <= ui_ || state > KILN_VFX_SUBSURFACE_OFF) return;
        if (state == KILN_VFX_SUBSURFACE_OFF)
            row_ = {KILN_CAP_UNAVAILABLE, reason == KILN_CAP_REASON_POLICY ? reason : static_cast<uint32_t>(KILN_CAP_REASON_FAULTED),
                    why && *why ? std::string(why, strnlen(why, 400)) : "The game keeps its own light."};
        else if (!wanted()) return;
        else if (state == KILN_VFX_SUBSURFACE_RUNS)
            row_ = {KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "The game made its lighting pipeline with light under the skin."};
        else
            row_ = {KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SESSION, "The driver has the shader and has yet to make its pipeline."};
        ui_ = state;
        refresh(lock);
    }
};

}  // namespace kvx::subsurface
