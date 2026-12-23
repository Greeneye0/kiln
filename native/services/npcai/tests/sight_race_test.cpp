// SPDX-License-Identifier: MIT
// npcai's sight table (sight.h) under ThreadSanitizer: job threads read and destroy while the tick publishes.
// 1. A reader gets an entity's own factor, of this step or an earlier one, or 1; never another entity's, never a half-written one.
// 2. An entity destroyed while the tick makes the table has no factor left once both are done: its id may go to a new one.
#include <iostream>
#include <memory>
#include <thread>

#include "../sight.h"

namespace {
bool readers_get_their_own() {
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
    return !wrong;
}

struct Life {
    std::atomic<bool> alive{true};
};

// The destroying thread does what on_destroy_entity does: the token first, then forget.
int left_after_destroy() {
    constexpr uint32_t kEntity = 7, kRounds = 20000;
    npcai_sight::Published seen;
    npcai_sight::Settings<std::shared_ptr<Life>> settings;
    std::atomic<uint32_t> go{0}, done{0};
    Life* dying = nullptr;  // written before `go`
    std::thread job([&] {
        for (uint32_t round = 1; round <= kRounds; ++round) {
            while (go.load(std::memory_order_acquire) != round) std::this_thread::yield();
            for (uint32_t i = 0; i < round % 64; ++i) (void)go.load(std::memory_order_relaxed);
            dying->alive.store(false, std::memory_order_seq_cst);
            seen.forget(kEntity);
            done.store(round, std::memory_order_release);
        }
    });
    int left = 0;
    for (uint32_t round = 1; round <= kRounds; ++round) {
        auto life = std::make_shared<Life>();
        dying = life.get();
        settings.set(kEntity, 1, {0.5f, 0, life});
        go.store(round, std::memory_order_release);
        settings.step(1, [](uint32_t) { return true; }, seen);
        while (done.load(std::memory_order_acquire) != round) std::this_thread::yield();
        left += seen.factor(kEntity) != 1.0f;
        settings.clear();
        seen.publish({});
    }
    job.join();
    return left;
}
}  // namespace

int main() {
    if (!readers_get_their_own()) return std::cerr << "FAILED: a reader got a factor that isn't the entity's\n", 1;
    if (const int left = left_after_destroy()) return std::cerr << "FAILED: " << left << " destroyed entities kept their factor\n", 1;
    std::cout << "npcai sight race test passed\n";
}
