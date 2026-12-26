// SPDX-License-Identifier: MIT
// kiln.creatures' table rows of 1.0 that this release doesn't have: control_target, rules_job_handler_get and
// rules_job_handlers before the graph numbers; the hit shapes, noises and circle orders before where in its clip a
// creature is. This release holds their places, so that the rows after them sit at 1.0's offsets, and answers
// KILN_ERR_UNAVAILABLE to each, with its out parameters cleared. 1.0's own functions take their place.
#pragma once
#include <algorithm>
#include <cstring>

#include "services/kiln_creatures.h"

namespace kcr {

// A caller's struct after its size field, as far as this build knows it.
template <class T>
void clear_after_size(T* out) {
    if (out && out->size > sizeof(out->size))
        std::memset(reinterpret_cast<uint8_t*>(out) + sizeof(out->size), 0,
                    std::min<size_t>(out->size, sizeof(T)) - sizeof(out->size));
}

inline KilnResult KILN_CALL control_target_later(KilnEntity, KilnCreatureControlTarget* out) {
    clear_after_size(out);
    return KILN_ERR_UNAVAILABLE;
}
inline KilnResult KILN_CALL rules_job_handler_get_later(uint32_t, KilnRuleJobHandlerInfo* out) {
    clear_after_size(out);
    return KILN_ERR_UNAVAILABLE;
}
inline KilnResult KILN_CALL rules_job_handlers_later(KilnRuleJobHandlerInfo*, uint32_t, uint32_t* count) {
    if (count) *count = 0;
    return KILN_ERR_UNAVAILABLE;
}

inline KilnResult KILN_CALL hit_shapes_bind_later(KilnOwner, KilnEntity, const KilnHitShapePartDesc*, uint32_t) {
    return KILN_ERR_UNAVAILABLE;
}
inline KilnResult KILN_CALL hit_shapes_unbind_later(KilnEntity) { return KILN_ERR_UNAVAILABLE; }
inline KilnResult KILN_CALL hit_shapes_set_enabled_later(KilnEntity, KilnStr, uint8_t, uint32_t* matched) {
    if (matched) *matched = 0;
    return KILN_ERR_UNAVAILABLE;
}
inline KilnResult KILN_CALL hit_shapes_get_later(KilnEntity, KilnHitShapePartState*, uint32_t, uint32_t* count) {
    if (count) *count = 0;
    return KILN_ERR_UNAVAILABLE;
}
inline KilnResult KILN_CALL hit_shapes_status_later(KilnHitShapesStatus* out) {
    clear_after_size(out);
    return KILN_ERR_UNAVAILABLE;
}
inline KilnResult KILN_CALL make_noise_later(const KilnCreatureNoiseRequest*) { return KILN_ERR_UNAVAILABLE; }
inline KilnResult KILN_CALL last_noise_later(KilnEntity, KilnCreatureLastNoise* out) {
    clear_after_size(out);
    return KILN_ERR_UNAVAILABLE;
}
inline KilnResult KILN_CALL circle_set_later(KilnOwner, KilnEntity, const KilnCreatureCircleOrder*, KilnStr* reason) {
    if (reason) *reason = {};
    return KILN_ERR_UNAVAILABLE;
}
inline KilnResult KILN_CALL circle_stop_later(KilnOwner, KilnEntity) { return KILN_ERR_UNAVAILABLE; }
inline KilnResult KILN_CALL circle_get_later(KilnEntity, KilnCreatureCircleState* out) {
    clear_after_size(out);
    return KILN_ERR_UNAVAILABLE;
}

}  // namespace kcr
