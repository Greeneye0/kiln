// SPDX-License-Identifier: MIT
// kiln.creatures' table up to where in its clip a creature is: the rows of 1.0 that this release doesn't have keep their
// places (rows_1_0.h) and answer KILN_ERR_UNAVAILABLE with their outs cleared, and every offset is 1.0's.
#include <cstddef>
#include <cstdio>
#include <cstring>

#include "../rows_1_0.h"

namespace {
int failures = 0, checks = 0;
#define CHECK(c)                                                     \
    do {                                                             \
        ++checks;                                                    \
        if (!(c)) {                                                  \
            ++failures;                                              \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c); \
        }                                                            \
    } while (0)

// Filled with 0xEE and told its size, `out` reads all zero after its size field once `ask` answered "not available".
template <class T, class Ask>
bool cleared(Ask ask) {
    T out;
    std::memset(&out, 0xEE, sizeof out);
    out.size = sizeof out;
    if (ask(&out) != KILN_ERR_UNAVAILABLE || out.size != sizeof out) return false;
    unsigned char bytes[sizeof out];
    std::memcpy(bytes, &out, sizeof out);
    for (size_t i = sizeof out.size; i < sizeof out; ++i)
        if (bytes[i]) return false;
    // a short struct is cleared only as far as it goes, and none at all is fine
    std::memset(&out, 0xEE, sizeof out);
    out.size = 8;
    if (ask(&out) != KILN_ERR_UNAVAILABLE) return false;
    std::memcpy(bytes, &out, sizeof out);
    for (size_t i = sizeof out.size; i < sizeof out; ++i)
        if (bytes[i] != (i < 8 ? 0 : 0xEE)) return false;
    return ask(nullptr) == KILN_ERR_UNAVAILABLE;
}
}  // namespace

int main() {
    CHECK(offsetof(KilnCreaturesApi, control_target) == 432);
    CHECK(offsetof(KilnCreaturesApi, rules_job_handler_get) == 440);
    CHECK(offsetof(KilnCreaturesApi, rules_job_handlers) == 448);
    CHECK(offsetof(KilnCreaturesApi, graph_input_hold) == 456);
    CHECK(offsetof(KilnCreaturesApi, hit_shapes_bind) == 536);
    CHECK(offsetof(KilnCreaturesApi, hit_shapes_unbind) == 544);
    CHECK(offsetof(KilnCreaturesApi, hit_shapes_set_enabled) == 552);
    CHECK(offsetof(KilnCreaturesApi, hit_shapes_get) == 560);
    CHECK(offsetof(KilnCreaturesApi, hit_shapes_status) == 568);
    CHECK(offsetof(KilnCreaturesApi, make_noise) == 576);
    CHECK(offsetof(KilnCreaturesApi, last_noise) == 584);
    CHECK(offsetof(KilnCreaturesApi, circle_set) == 592);
    CHECK(offsetof(KilnCreaturesApi, circle_stop) == 600);
    CHECK(offsetof(KilnCreaturesApi, circle_get) == 608);
    CHECK(offsetof(KilnCreaturesApi, graph_time_get) == 616);
    CHECK(offsetof(KilnCreaturesApi, graph_screen_time_get) == 624);
    CHECK(sizeof(KilnCreaturesApi) == 632);

    KilnCreatureControlTarget target;
    std::memset(&target, 0xEE, sizeof target);
    target.size = sizeof target;
    CHECK(kcr::control_target_later(7, &target) == KILN_ERR_UNAVAILABLE);
    CHECK(target.size == sizeof target && target.target == 0 && target.flags == 0 && target.reserved == 0);
    CHECK(kcr::control_target_later(7, nullptr) == KILN_ERR_UNAVAILABLE);

    KilnRuleJobHandlerInfo info;
    std::memset(&info, 0xEE, sizeof info);
    info.size = sizeof info;
    CHECK(kcr::rules_job_handler_get_later(3, &info) == KILN_ERR_UNAVAILABLE);
    CHECK(info.size == sizeof info && info.id == 0 && info.owner == 0);
    // a short struct is cleared only as far as it goes, and one without even its size is left alone
    std::memset(&info, 0xEE, sizeof info);
    info.size = 8;
    CHECK(kcr::rules_job_handler_get_later(3, &info) == KILN_ERR_UNAVAILABLE);
    CHECK(info.id == 0 && info.owner == 0xEEEEEEEEEEEEEEEEull);
    CHECK(kcr::rules_job_handler_get_later(3, nullptr) == KILN_ERR_UNAVAILABLE);

    uint32_t count = 9;
    CHECK(kcr::rules_job_handlers_later(&info, 1, &count) == KILN_ERR_UNAVAILABLE && count == 0);
    CHECK(kcr::rules_job_handlers_later(nullptr, 0, nullptr) == KILN_ERR_UNAVAILABLE);

    // the hit shapes, noises and circle orders: nothing is bound, made or ordered, and every out is cleared
    KilnHitShapePartDesc part{};
    part.size = sizeof part;
    CHECK(kcr::hit_shapes_bind_later(1, 7, &part, 1) == KILN_ERR_UNAVAILABLE);
    CHECK(kcr::hit_shapes_bind_later(1, 7, nullptr, 0) == KILN_ERR_UNAVAILABLE);
    CHECK(kcr::hit_shapes_unbind_later(7) == KILN_ERR_UNAVAILABLE);
    count = 9;
    CHECK(kcr::hit_shapes_set_enabled_later(7, {}, 1, &count) == KILN_ERR_UNAVAILABLE && count == 0);
    CHECK(kcr::hit_shapes_set_enabled_later(7, {}, 1, nullptr) == KILN_ERR_UNAVAILABLE);
    count = 9;
    KilnHitShapePartState state{};
    CHECK(kcr::hit_shapes_get_later(7, &state, 1, &count) == KILN_ERR_UNAVAILABLE && count == 0);
    CHECK(kcr::hit_shapes_get_later(7, nullptr, 0, nullptr) == KILN_ERR_UNAVAILABLE);
    CHECK(cleared<KilnHitShapesStatus>([](KilnHitShapesStatus* out) { return kcr::hit_shapes_status_later(out); }));
    KilnCreatureNoiseRequest noise{};
    noise.size = sizeof noise;
    CHECK(kcr::make_noise_later(&noise) == KILN_ERR_UNAVAILABLE && kcr::make_noise_later(nullptr) == KILN_ERR_UNAVAILABLE);
    CHECK(cleared<KilnCreatureLastNoise>([](KilnCreatureLastNoise* out) { return kcr::last_noise_later(7, out); }));
    KilnCreatureCircleOrder order{};
    order.size = sizeof order;
    KilnStr reason{"left", 4};
    CHECK(kcr::circle_set_later(1, 7, &order, &reason) == KILN_ERR_UNAVAILABLE && !reason.ptr && !reason.len);
    CHECK(kcr::circle_set_later(1, 7, nullptr, nullptr) == KILN_ERR_UNAVAILABLE);
    CHECK(kcr::circle_stop_later(1, 7) == KILN_ERR_UNAVAILABLE);
    CHECK(cleared<KilnCreatureCircleState>([](KilnCreatureCircleState* out) { return kcr::circle_get_later(7, out); }));

    std::printf("rows_1_0: %d checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
