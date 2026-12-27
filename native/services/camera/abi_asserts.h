/* SPDX-License-Identifier: MIT
 * kiln.camera v1 as bytes: the sizes, offsets and numbers of services/kiln_camera.h. Compiled into the service (the
 * game's ABI) and into tests/abi_test.c (the host's; both are 64-bit with the same layout for these types). A number
 * here changes only with a new table version or an appended slot: the managed mirror, the test kit's fake and the wire
 * codec repeat them. */
#ifndef KILN_CAMERA_ABI_ASSERTS_H
#define KILN_CAMERA_ABI_ASSERTS_H
#include <assert.h>
#include <stddef.h>

#include "services/kiln_camera.h"

static_assert(KILN_CAMERA_SERVER_MODE == 1 && KILN_CAMERA_LOCAL_VISUAL == 2 && KILN_CAMERA_REMOTE_VISUAL == 3, "endpoints");
static_assert(KILN_CAMERA_MODE == 1 && KILN_CAMERA_PATH == 2 && KILN_CAMERA_PROFILE == 4 && KILN_CAMERA_SHAKE == 8 && KILN_CAMERA_LENS == 16, "parts; the lens stands alone");
static_assert(KILN_CAMERA_VISUAL_ONLY == 0 && KILN_CAMERA_STOCK_MODE == 1 && KILN_CAMERA_AIM_TOO == 2, "input policies");
static_assert(KILN_CAMERA_LENS_NONE == 0 && KILN_CAMERA_LENS_CONSTANT == 1 && KILN_CAMERA_LENS_KEYS == 2, "lens sources");
static_assert(KILN_CAMERA_FREE_ORBIT == 0 && KILN_CAMERA_FOLLOW_HEADING == 1 && KILN_CAMERA_FIXED_WORLD == 2 && KILN_CAMERA_COLLISION_NONE == 0 &&
                  KILN_CAMERA_COLLISION_CLOSER == 1,
              "profile enums");
static_assert(KILN_CAMERA_TRANSITION_NONE == 0 && KILN_CAMERA_TRANSITION_BLINK == 1 && KILN_CAMERA_TRANSITION_LERP == 2, "transitions");
static_assert(KILN_CAMERA_PRESERVE_TIMELINE == 0 && KILN_CAMERA_RESTART_TIMELINE == 1, "update timing");
static_assert(KILN_CAMERA_APPLIED == 1 && KILN_CAMERA_UPDATED == 2 && KILN_CAMERA_ENDED == 3, "change kinds");
static_assert(KILN_CAMERA_END_NONE == 0 && KILN_CAMERA_END_RELEASED == 1 && KILN_CAMERA_END_EXPIRED == 2 && KILN_CAMERA_END_TARGET_LOST == 3 &&
                  KILN_CAMERA_END_PLAYER_LEFT == 4 && KILN_CAMERA_END_WORLD_STOPPED == 5 && KILN_CAMERA_END_SUPERSEDED == 6 &&
                  KILN_CAMERA_END_CAPABILITY_LOST == 7 && KILN_CAMERA_END_OWNER_RETIRED == 8 && KILN_CAMERA_END_PEER_DISCONNECTED == 9 &&
                  KILN_CAMERA_END_AUTHORITY_TIMEOUT == 10 && KILN_CAMERA_END_SAFETY_REJECTED == 11 && KILN_CAMERA_END_TRANSPORT_TIMEOUT == 12 &&
                  KILN_CAMERA_END_CANCELLED_BEFORE_APPLY == 13,
              "end reasons");
static_assert(KILN_CAMERA_REASON_NONE == 0 && KILN_CAMERA_REASON_BUSY == 1 && KILN_CAMERA_REASON_ALREADY_OWNED == 2 && KILN_CAMERA_REASON_UNKNOWN_LEASE == 3 &&
                  KILN_CAMERA_REASON_FOREIGN_OWNER == 4 && KILN_CAMERA_REASON_WRONG_ENDPOINT == 5 && KILN_CAMERA_REASON_INPUT_POLICY == 6 &&
                  KILN_CAMERA_REASON_REQUIRES_KILN_CLIENT == 7 && KILN_CAMERA_REASON_PEER_UNAVAILABLE == 8 && KILN_CAMERA_REASON_NEGOTIATION == 9 &&
                  KILN_CAMERA_REASON_TARGET_UNAVAILABLE == 10 && KILN_CAMERA_REASON_NO_CAMERA_FRAME == 11 && KILN_CAMERA_REASON_STALE_WORLD == 12 &&
                  KILN_CAMERA_REASON_EXPIRED_UPDATE == 13 && KILN_CAMERA_REASON_COLLISION == 14 && KILN_CAMERA_REASON_TRANSPORT_TIMEOUT == 15 &&
                  KILN_CAMERA_REASON_MALFORMED_REMOTE == 16 && KILN_CAMERA_REASON_RESOURCE_BUSY == 17 && KILN_CAMERA_REASON_FRAME_FAULT == 18 &&
                  KILN_CAMERA_REASON_SNAPSHOT_BUSY == 19 && KILN_CAMERA_REASON_SNAPSHOT_STALE == 20 && KILN_CAMERA_REASON_BOUNDS == 21 &&
                  KILN_CAMERA_REASON_RATE_LIMIT == 22 && KILN_CAMERA_REASON_LEASE_KIND == 23 && KILN_CAMERA_REASON_CANCELLED == 24 &&
                  KILN_CAMERA_REASON_CLIENT_CAPABILITY == 25 && KILN_CAMERA_REASON_INSUFFICIENT_LIFETIME == 26 && KILN_CAMERA_REASON_BODY_TOO_LARGE == 27,
              "refusal reasons");
static_assert(KILN_CAMERA_COMMIT_NONE == 0 && KILN_CAMERA_COMMIT_SERVER_STATE == 1 && KILN_CAMERA_COMMIT_CLIENT_FRAME == 2, "commit scopes");
static_assert(KILN_CAMERA_MAY_HAVE_APPLIED == 1 && KILN_CAMERA_ALREADY_ENDED == 2, "result flags");
static_assert(KILN_CAMERA_CAP_SERVER_MODE == 1 && KILN_CAMERA_CAP_LOCAL_POSE == 2 && KILN_CAMERA_CAP_LOCAL_FOV == 4 && KILN_CAMERA_CAP_LOCAL_PROFILE == 8 &&
                  KILN_CAMERA_CAP_LOCAL_SHAKE == 16 && KILN_CAMERA_CAP_RENDERED_SNAPSHOT == 32 && KILN_CAMERA_CAP_REMOTE == 64 &&
                  KILN_CAMERA_CAP_RESOURCE_PROFILE == 128 && KILN_CAMERA_CAP_LOCAL_AIM == 256 && KILN_CAMERA_CAP_LOCAL_CLOSER == 512 &&
                  KILN_CAMERA_CAP_LOCAL_MOTION == 1024 && KILN_CAMERA_CAP_LOCAL_KICK == 2048 && KILN_CAMERA_CAP_LOCAL_TILT == 4096,
              "capability bits");
static_assert(KILN_CAMERA_MAX_KEYS == 256 && KILN_CAMERA_MAX_DURATION_MS == 120000 && KILN_CAMERA_MAX_PENDING == 64 && KILN_CAMERA_MAX_KICKS == 16, "limits");

static_assert(sizeof(KilnCameraPose) == 40 && offsetof(KilnCameraPose, rotation) == 24, "pose");
static_assert(sizeof(KilnCameraKey) == 56 && offsetof(KilnCameraKey, pose) == 8 && offsetof(KilnCameraKey, fov_y_degrees) == 48, "key");
static_assert(sizeof(KilnCameraProfile) == 52 && offsetof(KilnCameraProfile, distance) == 16 && offsetof(KilnCameraProfile, offset_world_y) == 32 &&
                  offsetof(KilnCameraProfile, rotation) == 36,
              "profile");
static_assert(sizeof(KilnCameraShake) == 16, "shake");
static_assert(sizeof(KilnCameraCloser) == 16, "closer");
static_assert(KILN_CAMERA_REQUEST_V1_BYTES == 128 && offsetof(KilnCameraRequest, closer) == KILN_CAMERA_REQUEST_V1_BYTES, "a request's released part");
static_assert(sizeof(KilnCameraSpeedRow) == 16 && KILN_CAMERA_MAX_SPEED_ROWS == 16 && sizeof(KilnCameraMotion) == 280 && offsetof(KilnCameraMotion, speed_rows) == 24, "motion");
static_assert(sizeof(KilnCameraTilt) == 16 && sizeof(KilnCameraKick) == 24 && offsetof(KilnCameraKick, rise_ms) == 16, "tilt and kick");
static_assert(KILN_CAMERA_CLIP == 32 && KILN_CAMERA_CUT_ABOVE == 64 && KILN_CAMERA_DETAIL_CENTRE == 128 && KILN_CAMERA_DETAIL_RADIUS == 256, "local view parts");
static_assert(KILN_CAMERA_CAP_LOCAL_CUT == 8192 && KILN_CAMERA_CAP_LOCAL_DETAIL == 16384, "local view capabilities");
static_assert(offsetof(KilnCameraRequest, cut_above) == 448 && offsetof(KilnCameraRequest, detail_radius) == 452 &&
                  offsetof(KilnCameraRequest, detail_centre) == 456, "level view");
static_assert(KILN_CAMERA_CUT_SLOPE == 512 && offsetof(KilnCameraRequest, cut_point_x) == 480 &&
              offsetof(KilnCameraRequest, cut_point_z) == 488 && offsetof(KilnCameraRequest, cut_rise_x) == 496 &&
              offsetof(KilnCameraRequest, cut_rise_z) == 500, "cut slope");
static_assert(sizeof(KilnCameraRequest) == 504 && offsetof(KilnCameraRequest, near_plane) == 440 && offsetof(KilnCameraRequest, tilt) == 424 && offsetof(KilnCameraRequest, motion) == 144 && offsetof(KilnCameraRequest, priority) == 32 && offsetof(KilnCameraRequest, fov_y_degrees) == 40 &&
                  offsetof(KilnCameraRequest, camera_id) == 44 && offsetof(KilnCameraRequest, profile) == 48 && offsetof(KilnCameraRequest, shake) == 100 &&
                  offsetof(KilnCameraRequest, key_count) == 116 && offsetof(KilnCameraRequest, keys) == 120,
              "request");
static_assert(sizeof(KilnCameraResult) == 72 && offsetof(KilnCameraResult, lease) == 32 && offsetof(KilnCameraResult, reason) == 56, "result");
static_assert(sizeof(KilnCameraChange) == 72 && offsetof(KilnCameraChange, lease) == 32 && offsetof(KilnCameraChange, reason) == 56, "change");
static_assert(sizeof(KilnCameraVisual) == 128 && offsetof(KilnCameraVisual, pose) == 40 && offsetof(KilnCameraVisual, fov_y_radians) == 80 &&
                  offsetof(KilnCameraVisual, held_closer_metres) == KILN_CAMERA_VISUAL_V1_BYTES &&
                  offsetof(KilnCameraVisual, target_speed) == 100 && offsetof(KilnCameraVisual, target_turn_rate) == 104 &&
                  offsetof(KilnCameraVisual, tilt_degrees) == 108 && offsetof(KilnCameraVisual, kick_metres) == 112 && KILN_CAMERA_VISUAL_V1_BYTES == 96,
              "visual snapshot");
static_assert(sizeof(KilnCameraTransport) == 40 && offsetof(KilnCameraTransport, kick) == 32, "transport bridge v1 and what 0.2.0-dev.33.28 added");
/* since 1.0: the lease read, appended (the version stays 1). Its info ends with the request and grows with it. */
static_assert(KILN_CAMERA_LEASE_PENDING == 1 && KILN_CAMERA_LEASE_ACTIVE == 2 && KILN_CAMERA_LEASE_ENDING == 3 && KILN_CAMERA_LEASE_UPDATE_PENDING == 1,
              "lease states and flags");
static_assert(offsetof(KilnCameraLeaseInfo, flags) == 20 && offsetof(KilnCameraLeaseInfo, owner) == 24 && offsetof(KilnCameraLeaseInfo, lease) == 32 &&
                  offsetof(KilnCameraLeaseInfo, revision) == 40 && offsetof(KilnCameraLeaseInfo, elapsed_ms) == 48 && offsetof(KilnCameraLeaseInfo, request) == 56 &&
                  sizeof(KilnCameraLeaseInfo) == 560 && sizeof(KilnCameraLeaseInfo) == 56 + sizeof(KilnCameraRequest),
              "lease info");
static_assert(sizeof(KilnCameraApi) == 112 && offsetof(KilnCameraApi, capabilities) == 8 && offsetof(KilnCameraApi, get_visual) == 56 &&
                  offsetof(KilnCameraApi, transport_ended) == 80 && offsetof(KilnCameraApi, lease_info) == 88 && offsetof(KilnCameraApi, leases_of) == 96 &&
                  offsetof(KilnCameraApi, kick) == 104,
              "kiln.camera v1 is 88 bytes, 104 with 1.0's lease read, 112 with the kick of 0.2.0-dev.33.28");
#endif
