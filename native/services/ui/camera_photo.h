// SPDX-License-Identifier: MIT
// Protected by the texture lock. At most one recording can spend the current
// streak. No call arguments or pointers to the renderer are dereferenced later.
#pragma once
#include "photo.h"
#include "photo_draw.h"
#include "render_texture_vk.h"
#include "render_texture_core.h"
#include "services/kiln_client.h"
#include "../camera/cam_math.h"

namespace kui::photo {
inline void explain(KilnCameraPhoto& info, uint32_t reason, const char* detail) {
    info.reason = reason;
    std::snprintf(info.detail, sizeof info.detail, "%s", detail);
}
inline void progress(KilnCameraPhoto& info, const KilnRenderPhoto& p, const char* waiting) {
    info.progress = p;
    switch (p.state) {
    case KILN_PHOTO_READY: return explain(info, KILN_CAMERA_PHOTO_OK, "");
    case KILN_PHOTO_CANCELLED: return explain(info, KILN_CAMERA_PHOTO_CANCELLED, "The photo was cancelled.");
    case KILN_PHOTO_NO_SOURCE: return explain(info, KILN_CAMERA_PHOTO_SOURCE, "No pre-HUD colour was available from the upscaler.");
    case KILN_PHOTO_TIMEOUT: return explain(info, KILN_CAMERA_PHOTO_TIMEOUT, waiting);
    case KILN_PHOTO_BUSY: return explain(info, KILN_CAMERA_PHOTO_BUSY, "The texture or the photo service is busy.");
    case KILN_PHOTO_UNAVAILABLE: return explain(info, KILN_CAMERA_PHOTO_UNAVAILABLE, "A required camera, render or device link is unavailable.");
    default: return explain(info, KILN_CAMERA_PHOTO_OK, waiting);
    }
}

struct Exposure {
    kphoto::Draw draw{};
    Lease tentative{};
    KilnRenderPhoto progress{};
    rtex::WorldSource source{};
    uint64_t number{}, nonce{};
    bool offered{}, eligible{}, returned{}, captured{}, copied{};
    bool joined() const { return captured && copied; }
    bool evidence(bool hide, uint64_t now) const {
        if (!eligible || !Evidence::recent(now, tentative.last)) return false;
        if (!hide) return true;
        const auto e = workers.sample();
        return tentative.valid(progress, now, e, number) && (!progress.unequipped || !e.armed);
    }
};

struct Attempt {
    const kphoto::Api* api{};
    const KilnClientApi* client{};
    kphoto::Pin pin{};
    uint32_t generation{};
    bool hide{};
    uintptr_t renderer{}, graph{}, device{};
    uint64_t epoch{}, nonce{}, admission{};
    Exposure exposure{};
    const char* waiting{"Waiting for a new primary view from the selected camera."};
    bool actor(bool initial = false) {
        KilnClientState state{};
        state.size = sizeof state;
        if (client->state(&state) != KILN_OK || state.client_session != pin.session ||
            !state.local_player || state.local_player != pin.player) return false;
        if (initial) generation = state.generation;
        return state.generation == generation;
    }
    bool valid(uint64_t now) {
        return now >= admission && now - admission < pin.remaining_ms && actor() &&
               api->valid(pin, false) != kphoto::Hold::gone;
    }
    bool identify(const stages::Frame& f) {
        if (!nonce) {
            renderer = f.client;
            graph = f.graph;
            device = f.device;
            epoch = f.epoch;
        }
        return f.session == pin.session && renderer && renderer == f.client && graph && graph == f.graph &&
               device && device == f.device && epoch && epoch == f.epoch;
    }
    KilnCameraPhotoStamp stamp(const krtex::Texture& t) const {
        const auto& d = exposure.draw;
        KilnCameraPhotoStamp s{};
        s.size = sizeof s;
        s.hide_local = hide;
        s.lease = pin.lease;
        s.revision = pin.revision;
        s.player = pin.player;
        s.session = pin.session;
        s.frame = d.frame;
        for (int i = 0; i < 3; ++i) s.position[i] = kcam::fixed_to_metres(d.view.position[i]);
        std::memcpy(s.rotation, d.view.rotation, sizeof s.rotation);
        s.fov = d.view.fov;
        s.aspect = d.aspect;
        s.near_plane = d.view.near_plane;
        s.far_plane = d.view.far_plane;
        s.x0 = t.x0; s.y0 = t.y0; s.x1 = t.x1; s.y1 = t.y1;
        return s;
    }
};
} // namespace kui::photo
