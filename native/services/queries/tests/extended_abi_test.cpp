// SPDX-License-Identifier: MIT
#include <cstdio>
#include "services/kiln_queries.h"
int main() {
    int failed = 0;
    if (sizeof(KilnQueriesApi) < offsetof(KilnQueriesApi, path_poll_ex) + sizeof(KilnQueriesApi::path_poll_ex)) {
        std::puts("FAIL: native path submit_ex / poll_ex slots are absent"); ++failed;
    }
    if (offsetof(KilnQueriesApi,path_submit_ex)!=104 || offsetof(KilnQueriesApi,path_poll_ex)!=112) {
        std::puts("FAIL: extended path slots were not appended after the old table"); ++failed;
    }
    if (offsetof(KilnQueriesApi, door_bind) != 120 || offsetof(KilnQueriesApi, door_state) != 128 ||
        offsetof(KilnQueriesApi, door_set) != 136 || offsetof(KilnQueriesApi, door_lock) != 144 ||
        offsetof(KilnQueriesApi, door_release_owner) != 152) {
        std::puts("FAIL: door slots were not appended after extended paths"); ++failed;
    }
    if (offsetof(KilnQueriesApi, playable_bounds) != 160 || offsetof(KilnQueriesApi, shroud_sample) != 168 ||
        offsetof(KilnQueriesApi, placement_origins_by) != 176 || offsetof(KilnQueriesApi, placement_volume_by) != 184) {
        std::puts("FAIL: the G2/dev.33 slots (playable_bounds, shroud_sample, placement_origins_by, placement_volume_by) were not appended after the doors"); ++failed;
    }
    if (offsetof(KilnQueriesApi, coverage) != 192 || offsetof(KilnQueriesApi, ray_colliders_by) != 200 ||
        sizeof(KilnQueriesApi) != 208 || sizeof(KilnQueryCoverage) != 32 || sizeof(KilnQueryColliderRayResult) != 88) {
        std::puts("FAIL: the 33.x slots (coverage, ray_colliders_by) were not appended after placement_volume_by"); ++failed;
    }
    std::printf("extended_abi_test: 5 checks, %d failures\n", failed);
    return failed ? 1 : 0;
}
