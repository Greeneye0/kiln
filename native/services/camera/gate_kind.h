// SPDX-License-Identifier: MIT
// kiln.camera's kinds on the Gate (lane G15): the client-owned localCamera (schema/registry/localCamera.json: the local
// player's render-only leases) and the server-owned playerCamera (playerCamera.json: one player's stock mode and remote
// visual, keyed by that player). The actions' arguments (checked against the schema by gate_actions.h) become the service's
// own KilnCameraRequest, which kiln.camera validates as for any caller. No game memory: the host test runs it
// (core/tests/client_gate_test.cpp).
//   localCamera[world].apply / playerCamera[e:<player>].visual {durationMs, fov, shakeAmplitude, shakeFrequency,
//                                                               shakeFalloffMs, priority, blendInMs, blendOutMs}
//   playerCamera[e:<player>].mode {camera, durationMs, priority, transition: none | blink | lerp}
#pragma once
#include <string>

#include "../../core/src/gate_actions.h"
#include "services/kiln_camera.h"

namespace kcam {

// a render-only lease (LOCAL_VISUAL for the local player, REMOTE_VISUAL for player): a lens, a shake, or both
inline bool visual_from_args(const kiln::gate::actions::Args& a, uint32_t endpoint, uint32_t player, KilnCameraRequest* out,
                             std::string* why) {
    KilnCameraRequest r{};
    r.size = sizeof r;
    r.endpoint = endpoint;
    r.player_entity = endpoint == KILN_CAMERA_LOCAL_VISUAL ? 0 : player;
    r.input_policy = KILN_CAMERA_VISUAL_ONLY;
    r.duration_ms = static_cast<uint32_t>(a.integer("durationMs", 0));
    r.blend_in_ms = static_cast<uint32_t>(a.integer("blendInMs", 0));
    r.blend_out_ms = static_cast<uint32_t>(a.integer("blendOutMs", 0));
    r.priority = static_cast<int32_t>(a.integer("priority", 0));
    if (a.has("near") || a.has("far")) {
        if (endpoint != KILN_CAMERA_LOCAL_VISUAL || !a.has("near") || !a.has("far"))
            return *why = "gate:range: both planes belong to the local camera", false;
        r.near_plane = static_cast<float>(a.number("near"));
        r.far_plane = static_cast<float>(a.number("far"));
        if (!(r.near_plane > 0 && r.near_plane < r.far_plane))
            return *why = "gate:range: clip planes need 0 < near < far", false;
        r.parts |= KILN_CAMERA_CLIP;
    }
    const bool slope = a.has("cutPointX") || a.has("cutPointZ") || a.has("cutRiseX") || a.has("cutRiseZ");
    if (slope || a.has("cutAbove") || a.has("detailX") || a.has("detailY") || a.has("detailZ") || a.has("detailRadius")) {
        if (endpoint != KILN_CAMERA_LOCAL_VISUAL) return *why = "gate:range: a level view belongs to the local camera", false;
        if (a.has("cutAbove")) {
            r.cut_above = static_cast<float>(a.number("cutAbove"));
            r.parts |= KILN_CAMERA_CUT_ABOVE;
        }
        if (slope) {
            if (!a.has("cutAbove") || !a.has("cutPointX") || !a.has("cutPointZ") || !a.has("cutRiseX") || !a.has("cutRiseZ"))
                return *why = "gate:range: a slope needs cutAbove, cutPointX, cutPointZ, cutRiseX and cutRiseZ together", false;
            r.cut_point_x = a.number("cutPointX");
            r.cut_point_z = a.number("cutPointZ");
            r.cut_rise_x = static_cast<float>(a.number("cutRiseX"));
            r.cut_rise_z = static_cast<float>(a.number("cutRiseZ"));
            r.parts |= KILN_CAMERA_CUT_SLOPE;
        }
        if (a.has("detailX") || a.has("detailY") || a.has("detailZ") || a.has("detailRadius")) {
            if (!a.has("detailX") || !a.has("detailY") || !a.has("detailZ"))
                return *why = "gate:range: terrain detail needs detailX, detailY and detailZ together", false;
            r.detail_centre[0] = a.number("detailX");
            r.detail_centre[1] = a.number("detailY");
            r.detail_centre[2] = a.number("detailZ");
            r.parts |= KILN_CAMERA_DETAIL_CENTRE;
            if (a.has("detailRadius")) {
                r.detail_radius = static_cast<float>(a.number("detailRadius"));
                if (!(r.detail_radius > 0)) return *why = "gate:range: detailRadius must be positive", false;
                r.parts |= KILN_CAMERA_DETAIL_RADIUS;
            }
        }
    }
    if (a.has("fov")) {
        r.parts |= KILN_CAMERA_LENS;
        r.lens_source = KILN_CAMERA_LENS_CONSTANT;
        r.fov_y_degrees = static_cast<float>(a.number("fov"));
    }
    if (a.has("shakeAmplitude")) {
        r.parts |= KILN_CAMERA_SHAKE;
        r.shake.amplitude_metres = static_cast<float>(a.number("shakeAmplitude"));
        r.shake.frequency_hz = static_cast<float>(a.number("shakeFrequency", 8.0));
        r.shake.falloff_ms = static_cast<uint32_t>(a.integer("shakeFalloffMs", 0));
    } else if (a.has("shakeFrequency") || a.has("shakeFalloffMs")) {
        return *why = "gate:range: a shake needs its shakeAmplitude", false;
    }
    if (!r.parts) return *why = "gate:range: set a lens, shake, clip planes, cut or terrain centre", false;
    if (static_cast<uint64_t>(r.blend_in_ms) + r.blend_out_ms > r.duration_ms)
        return *why = "gate:range: blendInMs + blendOutMs is more than durationMs", false;
    if (r.shake.falloff_ms > r.duration_ms) return *why = "gate:range: shakeFalloffMs is more than durationMs", false;
    *out = r;
    return true;
}

// a stock camera mode for player (SERVER_MODE): stands alone, the game picks its own blend
inline bool mode_from_args(const kiln::gate::actions::Args& a, uint32_t player, KilnCameraRequest* out, std::string* why) {
    if (!player) return *why = "gate:no_key: a mode is for one player (playerCamera[e:<player>])", false;
    KilnCameraRequest r{};
    r.size = sizeof r;
    r.parts = KILN_CAMERA_MODE;
    r.endpoint = KILN_CAMERA_SERVER_MODE;
    r.player_entity = player;
    r.input_policy = KILN_CAMERA_STOCK_MODE;
    r.duration_ms = static_cast<uint32_t>(a.integer("durationMs", 0));
    r.priority = static_cast<int32_t>(a.integer("priority", 0));
    r.camera_id = static_cast<uint8_t>(a.integer("camera", 0));
    const std::string t = a.text("transition", "none");
    r.transition_override = t == "blink" ? KILN_CAMERA_TRANSITION_BLINK : t == "lerp" ? KILN_CAMERA_TRANSITION_LERP : KILN_CAMERA_TRANSITION_NONE;
    *out = r;
    return true;
}

// the Gate's words for an immediate refusal of kiln.camera's table
inline std::string refusal(KilnResult rc) {
    switch (rc) {
    case KILN_ERR_WRONG_THREAD: return "gate:wrong_thread: not the endpoint's world thread";
    case KILN_ERR_UNAVAILABLE: return "gate:unavailable: the endpoint's capability is off on this build (kiln/state caps camera.*)";
    case KILN_ERR_NOT_FOUND: return "gate:no_key: the endpoint's world is not running";
    case KILN_ERR_BUFFER_TOO_SMALL: return "gate:queue_full: 64 camera operations wait already";
    case KILN_ERR_REVOKED: return "gate:revoked: the owner is gone";
    default: return "gate:range: kiln.camera refused the request (" + std::to_string(rc) + ")";
    }
}

}  // namespace kcam
