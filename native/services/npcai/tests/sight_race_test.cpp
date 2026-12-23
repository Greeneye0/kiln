// SPDX-License-Identifier: MIT
// npcai's sight table (sight.h) under ThreadSanitizer: job threads read and destroy while the tick publishes. A reader gets
// an entity's own factor, of this step or an earlier one, or 1; never another entity's, never a half-written one.
#include <iostream>
#include <thread>

#include "../sight.h"

int main() {
    npcai_sight::Published seen;
    std::atomic<bool> stop{false}, wrong{false};
    std::vector<std::thread> jobs;
    for (uint32_t job = 0; job < 3; ++job)
        jobs.emplace_back([&, job] {
            for (uint32_t i = 0; !stop.load(std::memory_order_relaxed); ++i) {
                const uint32_t entity = 1 + i % 200;
                const float factor = seen.factor(entity);
                if (factor != 1.0f && factor != static_cast<float>(entity) && factor != static_cast<float>(entity) + 0.5f) wrong = true;
                if (job == 0 && i % 97 == 0) seen.forget(entity);
            }
        });
    std::vector<std::pair<uint32_t, float>> list;
    for (uint32_t step = 0; step < 4000; ++step) {
        list.clear();
        for (uint32_t e = 2; e <= 2 + step % 190; ++e) list.emplace_back(e, static_cast<float>(e) + (step & 1 ? 0.5f : 0.0f));
        if (step % 50 == 0) list.clear();
        seen.publish(list);
    }
    stop = true;
    for (auto& job : jobs) job.join();
    if (wrong) return std::cerr << "FAILED: a reader got a factor that isn't the entity's\n", 1;
    std::cout << "npcai sight race test passed\n";
}
