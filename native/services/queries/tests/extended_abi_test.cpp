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
    if (offsetof(KilnQueriesApi, coverage) != 192 ||
        offsetof(KilnQueriesApi, water_lakes) != 200 || offsetof(KilnQueriesApi, water_lake_set) != 208 ||
        sizeof(KilnQueryCoverage) != 32 ||
        sizeof(KilnQueryWaterLake) != 88 || sizeof(KilnQueryWaterLakesResult) != 40 ||
        sizeof(KilnQueryWaterLakeSetRequest) != 24 || sizeof(KilnQueryWaterLakeSetResult) != 120) {
        std::puts("FAIL: the 33.x slots (coverage, water_lakes, water_lake_set) were not appended after placement_volume_by"); ++failed;
    }
    if (offsetof(KilnQueriesApi, ray_usage) != 216 || offsetof(KilnQueriesApi, colliders_by) != 224 ||
        offsetof(KilnQueriesApi, entities_with_by) != 232 || offsetof(KilnQueriesApi, shroud_patches) != 240 || sizeof(KilnQueriesApi) != 248 ||
        sizeof(KilnQueryRayUse) != 32 || sizeof(KilnQueryRayUsage) != 64) {
        std::puts("FAIL: the 1.0 slots (ray_usage, colliders_by, entities_with_by) were not appended after water_lake_set"); ++failed;
    }
    std::printf("extended_abi_test: 6 checks, %d failures\n", failed);
    return failed ? 1 : 0;
}
