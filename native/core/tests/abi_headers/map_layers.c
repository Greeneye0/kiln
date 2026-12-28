/* SPDX-License-Identifier: MIT
 * kiln.map v4's layer slots and structs (abi/services/kiln_map.h, kiln#184) and the internal seam kiln.ui.native_image v1
 * (abi/services/kiln_native_image.h): every size, alignment, offset and value, compiled as C11 and C++20 by
 * test-abi-headers.sh (also for Windows x64 when cc is clang) and by the native build (kiln-abi-headers, MSVC on Windows).
 * The v1-v3 members keep their offsets: a v3 caller's 96-byte table reads the same. A change here is an ABI break, never a
 * test update. */
#include <stddef.h>

#include "services/kiln_map.h"
#include "services/kiln_native_image.h"

#ifdef __cplusplus
#define KILN_TEST_ASSERT static_assert
#define KILN_TEST_ALIGNOF alignof
#else
#define KILN_TEST_ASSERT _Static_assert
#define KILN_TEST_ALIGNOF _Alignof
#endif

KILN_TEST_ASSERT(KILN_MAP_VERSION == 4u && KILN_MAP_V4_SIZE == 160u && KILN_MAP_LAYER_NAME == 128u, "kiln.map v4");
KILN_TEST_ASSERT(offsetof(KilnMapApi, canvas_create) == KILN_MAP_V4_SIZE && KILN_TEST_ALIGNOF(KilnMapApi) == 8,
                 "KilnMapApi: the v4 table ends at 160 bytes, the v5 tail follows");
KILN_TEST_ASSERT(offsetof(KilnMapApi, view) == 8 && offsetof(KilnMapApi, state) == 16 && offsetof(KilnMapApi, request) == 24,
                 "KilnMapApi v1/v2");
KILN_TEST_ASSERT(offsetof(KilnMapApi, fog) == 32 && offsetof(KilnMapApi, zoom_steps) == 64 &&
                 offsetof(KilnMapApi, invalidate_markers) == 72 && offsetof(KilnMapApi, cursor) == 80 &&
                 offsetof(KilnMapApi, fog_extent) == 88, "KilnMapApi v3 and its tail (96 bytes)");
KILN_TEST_ASSERT(offsetof(KilnMapApi, layer_create) == 96 && offsetof(KilnMapApi, layer_update) == 104 &&
                 offsetof(KilnMapApi, layer_destroy) == 112 && offsetof(KilnMapApi, layer_draw_tile) == 120 &&
                 offsetof(KilnMapApi, layer_supply) == 128 && offsetof(KilnMapApi, layer_release_tile) == 136 &&
                 offsetof(KilnMapApi, layer_clear) == 144 && offsetof(KilnMapApi, layer_info) == 152, "KilnMapApi v4 slots");

KILN_TEST_ASSERT(sizeof(KilnMapLayerDesc) == 40 && KILN_TEST_ALIGNOF(KilnMapLayerDesc) == 8, "KilnMapLayerDesc");
KILN_TEST_ASSERT(offsetof(KilnMapLayerDesc, fog) == 4 && offsetof(KilnMapLayerDesc, display_name) == 8 &&
                 offsetof(KilnMapLayerDesc, sort_order) == 24 && offsetof(KilnMapLayerDesc, transparency) == 28 &&
                 offsetof(KilnMapLayerDesc, flags) == 32 && offsetof(KilnMapLayerDesc, reserved) == 36, "KilnMapLayerDesc fields");
KILN_TEST_ASSERT(sizeof(KilnMapWorldBounds) == 32 && offsetof(KilnMapWorldBounds, min_z) == 8 &&
                 offsetof(KilnMapWorldBounds, max_x) == 16 && offsetof(KilnMapWorldBounds, max_z) == 24, "KilnMapWorldBounds");
KILN_TEST_ASSERT(sizeof(KilnMapLayerFrame) == 80 && offsetof(KilnMapLayerFrame, screen) == 4 &&
                 offsetof(KilnMapLayerFrame, layer) == 8 && offsetof(KilnMapLayerFrame, view) == 16 &&
                 offsetof(KilnMapLayerFrame, frame) == 24 && offsetof(KilnMapLayerFrame, visible) == 32 &&
                 offsetof(KilnMapLayerFrame, pixels_per_metre) == 64 && offsetof(KilnMapLayerFrame, generation) == 72,
                 "KilnMapLayerFrame");
KILN_TEST_ASSERT(sizeof(KilnMapLayerInfo) == 344 && offsetof(KilnMapLayerInfo, available) == 4 &&
                 offsetof(KilnMapLayerInfo, sort_order) == 16 && offsetof(KilnMapLayerInfo, transparency) == 20 &&
                 offsetof(KilnMapLayerInfo, tiles) == 24 && offsetof(KilnMapLayerInfo, pending) == 28 &&
                 offsetof(KilnMapLayerInfo, gpu_bytes) == 32 && offsetof(KilnMapLayerInfo, uploaded) == 40 &&
                 offsetof(KilnMapLayerInfo, evicted) == 48 && offsetof(KilnMapLayerInfo, display_name) == 56 &&
                 offsetof(KilnMapLayerInfo, reason) == 184, "KilnMapLayerInfo");
KILN_TEST_ASSERT(KILN_MAP_LAYER_BELOW_FOG == 0u && KILN_MAP_LAYER_ABOVE_FOG == 1u && KILN_MAP_LAYER_HIDDEN == 1u, "layer values");
KILN_TEST_ASSERT(KILN_MAP_TILE_DRAWN == 1u && KILN_MAP_TILE_PENDING == 2u && KILN_MAP_TILE_MISSING == 3u, "tile values");
KILN_TEST_ASSERT(KILN_MAP_SUPPLY_ACCEPTED == 1u && KILN_MAP_SUPPLY_DEFERRED == 2u && KILN_MAP_SUPPLY_REFUSED == 3u,
                 "supply status values");
KILN_TEST_ASSERT(KILN_MAP_SUPPLY_WHY_NONE == 0u && KILN_MAP_SUPPLY_WHY_BAD_SIZE == 1u && KILN_MAP_SUPPLY_WHY_BAD_STRIDE == 2u &&
                 KILN_MAP_SUPPLY_WHY_TOO_LARGE == 3u && KILN_MAP_SUPPLY_WHY_NOT_READY == 4u &&
                 KILN_MAP_SUPPLY_WHY_OUT_OF_MEMORY == 5u && KILN_MAP_SUPPLY_WHY_LAYER_REMOVED == 6u &&
                 KILN_MAP_SUPPLY_WHY_BAD_KEY == 7u && KILN_MAP_SUPPLY_WHY_STALE == 8u &&
                 KILN_MAP_SUPPLY_WHY_SHORT_BUFFER == 9u && KILN_MAP_SUPPLY_WHY_BUSY == 10u, "supply reason values");

KILN_TEST_ASSERT(KILN_NATIVE_IMAGE_VERSION == 1u && KILN_NIMG_MISSING == 0u && KILN_NIMG_PENDING == 1u &&
                 KILN_NIMG_READY == 2u, "kiln.ui.native_image v1");
KILN_TEST_ASSERT(sizeof(KilnNativeImageUse) == 24 && offsetof(KilnNativeImageUse, state) == 4 &&
                 offsetof(KilnNativeImageUse, ui_id) == 8 && offsetof(KilnNativeImageUse, width) == 12 &&
                 offsetof(KilnNativeImageUse, height) == 16 && offsetof(KilnNativeImageUse, epoch) == 20, "KilnNativeImageUse");
KILN_TEST_ASSERT(sizeof(KilnNativeImageStatus) == 216 && offsetof(KilnNativeImageStatus, available) == 4 &&
                 offsetof(KilnNativeImageStatus, images) == 8 && offsetof(KilnNativeImageStatus, pending) == 12 &&
                 offsetof(KilnNativeImageStatus, gpu_bytes) == 16 && offsetof(KilnNativeImageStatus, uploaded) == 24 &&
                 offsetof(KilnNativeImageStatus, evicted) == 32 &&
                 offsetof(KilnNativeImageStatus, upload_bytes_last_frame) == 40 &&
                 offsetof(KilnNativeImageStatus, reason) == 48 && offsetof(KilnNativeImageStatus, tiles) == 208 &&
                 offsetof(KilnNativeImageStatus, reserved) == 212 && KILN_NATIVE_IMAGE_STATUS_V1_SIZE == 208u,
                 "KilnNativeImageStatus");
KILN_TEST_ASSERT(sizeof(KilnNativeImageApi) == 72 && offsetof(KilnNativeImageApi, pool_create) == 8 &&
                 offsetof(KilnNativeImageApi, pool_destroy) == 16 && offsetof(KilnNativeImageApi, supply) == 24 &&
                 offsetof(KilnNativeImageApi, release) == 32 && offsetof(KilnNativeImageApi, clear) == 40 &&
                 offsetof(KilnNativeImageApi, resolve) == 48 && offsetof(KilnNativeImageApi, set_idle) == 56 &&
                 offsetof(KilnNativeImageApi, status) == 64, "KilnNativeImageApi");

/* the v4 slots' exact signatures (a changed parameter list fails here, not only in a caller) */
static KilnResult KILN_CALL t_create(KilnOwner o, const KilnMapLayerDesc* d, KilnMapLayerDrawFn f, KilnMapLayerReleaseFn r,
                                     void* u, KilnHandle* out) { (void)o, (void)d, (void)f, (void)r, (void)u, (void)out; return KILN_OK; }
static KilnResult KILN_CALL t_supply(KilnHandle l, uint64_t g, uint64_t k, uint32_t w, uint32_t h, const uint8_t* px,
                                     uint64_t n, uint32_t st, uint32_t* s, uint32_t* y) {
    (void)l, (void)g, (void)k, (void)w, (void)h, (void)px, (void)n, (void)st, (void)s, (void)y;
    return KILN_OK;
}
static void KILN_CALL t_release(void* u) { (void)u; }
void kiln_test_map_layer_slots(KilnMapApi* api);
void kiln_test_map_layer_slots(KilnMapApi* api) {
    KilnMapLayerReleaseFn r = &t_release;
    (void)r;
    api->layer_create = &t_create;
    api->layer_supply = &t_supply;
}

/* kiln.map v5's tail (dev.33, lane atlas): map canvases and pan limits. The version stays 4; callers check header.size. */
KILN_TEST_ASSERT(KILN_MAP_V5_SIZE == 216u && offsetof(KilnMapApi, pan_limit_info) == KILN_MAP_V5_SIZE, "kiln.map v5 table");
/* since 1.0: pan_limit_info after the v5 tail */
KILN_TEST_ASSERT(KILN_MAP_V6_SIZE == 224u && offsetof(KilnMapApi, hold) == KILN_MAP_V6_SIZE, "kiln.map with pan_limit_info");
/* since 1.0 (kiln#453): the held map, the selected marker, the card, looks, filters and player arrows */
KILN_TEST_ASSERT(KILN_MAP_V7_SIZE == 312u && sizeof(KilnMapApi) == KILN_MAP_V7_SIZE &&
                 offsetof(KilnMapApi, hold_remove) == 232 && offsetof(KilnMapApi, hold_info) == 240 &&
                 offsetof(KilnMapApi, selected) == 248 && offsetof(KilnMapApi, select) == 256 &&
                 offsetof(KilnMapApi, card) == 264 && offsetof(KilnMapApi, look_set) == 272 &&
                 offsetof(KilnMapApi, look_remove) == 280 && offsetof(KilnMapApi, look_info) == 288 &&
                 offsetof(KilnMapApi, filters) == 296 && offsetof(KilnMapApi, players) == 304, "KilnMapApi v7 slots");
KILN_TEST_ASSERT(sizeof(KilnMapMarker) == 40 && offsetof(KilnMapMarker, type) == 4 && offsetof(KilnMapMarker, marker) == 8 &&
                 offsetof(KilnMapMarker, name) == 12 && offsetof(KilnMapMarker, x) == 16, "KilnMapMarker");
KILN_TEST_ASSERT(sizeof(KilnMapPick) == 32 && offsetof(KilnMapPick, type) == 4 && offsetof(KilnMapPick, marker) == 8 &&
                 offsetof(KilnMapPick, radius) == 12 && offsetof(KilnMapPick, x) == 16, "KilnMapPick");
KILN_TEST_ASSERT(sizeof(KilnMapHoldInfo) == 224 && offsetof(KilnMapHoldInfo, state) == 8 &&
                 offsetof(KilnMapHoldInfo, holds) == 12 && offsetof(KilnMapHoldInfo, owner) == 16 &&
                 offsetof(KilnMapHoldInfo, frames) == 24 && offsetof(KilnMapHoldInfo, pick) == 32 &&
                 offsetof(KilnMapHoldInfo, reason) == 64, "KilnMapHoldInfo");
KILN_TEST_ASSERT(sizeof(KilnMapSelection) == 48 && offsetof(KilnMapSelection, selected) == 8, "KilnMapSelection");
KILN_TEST_ASSERT(sizeof(KilnMapCard) == 720 && offsetof(KilnMapCard, marker) == 8 && offsetof(KilnMapCard, title) == 48 &&
                 offsetof(KilnMapCard, text) == 208, "KilnMapCard");
KILN_TEST_ASSERT(sizeof(KilnMapLook) == 32 && offsetof(KilnMapLook, fog_red) == 8 && offsetof(KilnMapLook, fog_opacity) == 20 &&
                 offsetof(KilnMapLook, own_arrow) == 24 && offsetof(KilnMapLook, other_arrows) == 28, "KilnMapLook");
KILN_TEST_ASSERT(sizeof(KilnMapLookInfo) == 248 && offsetof(KilnMapLookInfo, looks) == 8 &&
                 offsetof(KilnMapLookInfo, owner) == 16 && offsetof(KilnMapLookInfo, showing) == 24 &&
                 offsetof(KilnMapLookInfo, look) == 56 && offsetof(KilnMapLookInfo, reason) == 88, "KilnMapLookInfo");
KILN_TEST_ASSERT(sizeof(KilnMapFilter) == 8 && offsetof(KilnMapFilter, category) == 4 && offsetof(KilnMapFilter, on) == 5 &&
                 sizeof(KilnMapPlayer) == 40 && offsetof(KilnMapPlayer, offset_x) == 4 && offsetof(KilnMapPlayer, x) == 16,
                 "KilnMapFilter, KilnMapPlayer");
KILN_TEST_ASSERT(sizeof(KilnMapPanLimitInfo) == 48 && offsetof(KilnMapPanLimitInfo, flags) == 4 &&
                 offsetof(KilnMapPanLimitInfo, owner) == 8 && offsetof(KilnMapPanLimitInfo, bounds) == 16, "KilnMapPanLimitInfo");
KILN_TEST_ASSERT(offsetof(KilnMapApi, canvas_create) == 160 && offsetof(KilnMapApi, canvas_update) == 168 &&
                 offsetof(KilnMapApi, canvas_destroy) == 176 && offsetof(KilnMapApi, canvas_info) == 184 &&
                 offsetof(KilnMapApi, pan_limit) == 192 && offsetof(KilnMapApi, pan_limit_remove) == 200 &&
                 offsetof(KilnMapApi, pan_info) == 208, "KilnMapApi v5 slots");
KILN_TEST_ASSERT(sizeof(KilnMapCanvasDesc) == 80 && KILN_TEST_ALIGNOF(KilnMapCanvasDesc) == 8 &&
                 offsetof(KilnMapCanvasDesc, flags) == 4 && offsetof(KilnMapCanvasDesc, display_name) == 8 &&
                 offsetof(KilnMapCanvasDesc, world) == 24 && offsetof(KilnMapCanvasDesc, clip_x) == 56 &&
                 offsetof(KilnMapCanvasDesc, clip_y) == 60 && offsetof(KilnMapCanvasDesc, clip_width) == 64 &&
                 offsetof(KilnMapCanvasDesc, clip_height) == 68 && offsetof(KilnMapCanvasDesc, rotation) == 72 &&
                 offsetof(KilnMapCanvasDesc, reserved) == 76,  /* since 1.0: rotation in the first reserved word */
                 "KilnMapCanvasDesc");
KILN_TEST_ASSERT(sizeof(KilnMapCanvasInfo) == 400 && offsetof(KilnMapCanvasInfo, why) == 8 &&
                 offsetof(KilnMapCanvasInfo, frame) == 16 && offsetof(KilnMapCanvasInfo, session) == 24 &&
                 offsetof(KilnMapCanvasInfo, draws) == 32 && offsetof(KilnMapCanvasInfo, visible) == 40 &&
                 offsetof(KilnMapCanvasInfo, clip_x) == 72 && offsetof(KilnMapCanvasInfo, units_per_metre) == 88 &&
                 offsetof(KilnMapCanvasInfo, world_width) == 92 && offsetof(KilnMapCanvasInfo, canvas_width) == 100 &&
                 offsetof(KilnMapCanvasInfo, canvases) == 108 && offsetof(KilnMapCanvasInfo, display_name) == 112 &&
                 offsetof(KilnMapCanvasInfo, reason) == 240, "KilnMapCanvasInfo");
KILN_TEST_ASSERT(sizeof(KilnMapPanInfo) == 224 && offsetof(KilnMapPanInfo, limits) == 8 &&
                 offsetof(KilnMapPanInfo, bounds) == 16 && offsetof(KilnMapPanInfo, frames) == 48 &&
                 offsetof(KilnMapPanInfo, moves) == 56 && offsetof(KilnMapPanInfo, reason) == 64, "KilnMapPanInfo");
KILN_TEST_ASSERT(KILN_MAP_CANVAS_HIDDEN == 1u && KILN_MAP_CANVAS_ALL_SCREENS == 2u && KILN_MAP_CANVAS_DRAWN == 2u &&
                 KILN_MAP_CANVAS_WHY_NOT_DRAW_PASS == 9u && KILN_MAP_CANVAS_WHY_DRAW_LIMIT == 10u &&
                 KILN_MAP_PAN_ACTIVE == 2u, "kiln.map v5 values");
