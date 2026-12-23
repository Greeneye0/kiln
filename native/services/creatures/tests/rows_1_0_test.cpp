// SPDX-License-Identifier: MIT
// kiln.creatures' table up to the graph numbers: 1.0's three rows keep their places (rows_1_0.h) and answer
// KILN_ERR_UNAVAILABLE with their outs cleared, and every offset is 1.0's.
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
}  // namespace

int main() {
    CHECK(offsetof(KilnCreaturesApi, control_target) == 432);
    CHECK(offsetof(KilnCreaturesApi, rules_job_handler_get) == 440);
    CHECK(offsetof(KilnCreaturesApi, rules_job_handlers) == 448);
    CHECK(offsetof(KilnCreaturesApi, graph_input_hold) == 456);
    CHECK(sizeof(KilnCreaturesApi) == 536);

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

    std::printf("rows_1_0: %d checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
