// SPDX-License-Identifier: MIT
// kc::registry::ReportWriter: the thread that makes a live registry report's JSON and writes state/registry.json (the stage
// runner's Env.post_report), so the world tick that publishes a report never does either (owner 11-26, registry-followups
// review Q1: a late rebuild's JSON and file took 87 ms at 10,000 bound fields and 370 ms at 40,000 on the tick).
// Header-only, without windows.h (host test: tests/registry_stage_review_test.cpp).
#pragma once
#include <algorithm>
#include <chrono>
#include <condition_variable>
#include <deque>
#include <exception>
#include <functional>
#include <memory>
#include <mutex>
#include <thread>
#include <utility>

namespace kc::registry {

class ReportWriter {
public:
    enum class Job { Stage, Plan, Assets, Gate, Base, Views, LiveReport };
    using Fail = std::function<void(const char* what)>;
    explicit ReportWriter(Fail fail = {}) : d_(std::make_shared<State>(std::move(fail))) {}
    ReportWriter(const ReportWriter&) = delete;
    ReportWriter& operator=(const ReportWriter&) = delete;
    // Runs what is pending and ends the thread. The service never destroys its writer (as the runner: a DLL detach at
    // process exit never waits for a thread); its exit step flushes it instead (flush). Tests do.
    ~ReportWriter() {
        {
            std::lock_guard lock(d_->mu);
            d_->stopping = true;
            d_->cv.notify_all();
        }
        if (thread_.joinable()) thread_.join();
    }
    // Coalesce jobs of the same kind in arrival order, so a busy stage cannot starve plans or refreshes.
    // Replaced job closures are destroyed outside d_->mu so d_->mu remains a strict leaf lock.
    void post(std::function<void()> fn, Job job = Job::Stage) {
        std::function<void()> replaced;
        {
            std::lock_guard lock(d_->mu);
            if (d_->stopping) return;
            const auto queued = std::find_if(d_->pending.begin(), d_->pending.end(), [job](const auto& item) { return item.kind == job; });
            if (queued == d_->pending.end()) d_->pending.push_back({job, std::move(fn)});
            else replaced = std::exchange(queued->fn, std::move(fn));
            if (!thread_.joinable()) {
                auto state = d_;
                thread_ = std::thread([state = std::move(state)] { run(state); });
            }
            d_->cv.notify_all();
        }
    }
    // Drop queued (not yet started) jobs; any job already running finishes normally. Closures destroyed outside d_->mu.
    void clear_pending() {
        std::deque<Pending> dropped;
        {
            std::lock_guard lock(d_->mu);
            dropped.swap(d_->pending);
            if (!d_->running) d_->idle_cv.notify_all();
        }
    }
    // Waits until nothing is pending or running (tests).
    void wait_idle() {
        std::unique_lock lock(d_->mu);
        if (d_->worker_id == std::this_thread::get_id()) return;
        d_->idle_cv.wait(lock, [this] { return d_->pending.empty() && !d_->running; });
    }
    // The same for at most `max`; false: something is still pending or running (kiln.content's exit step, which has 3 s).
    bool flush(std::chrono::milliseconds max) {
        std::unique_lock lock(d_->mu);
        if (d_->worker_id == std::this_thread::get_id()) return d_->pending.empty() && !d_->running;
        return d_->idle_cv.wait_for(lock, max, [this] { return d_->pending.empty() && !d_->running; });
    }
    size_t runs() const {
        std::lock_guard lock(d_->mu);
        return d_->runs;
    }

private:
    struct Pending {
        Job kind;
        std::function<void()> fn;
    };
    struct State {
        explicit State(Fail f) : fail(std::move(f)) {}
        Fail fail;
        mutable std::mutex mu;
        std::condition_variable cv, idle_cv;
        std::deque<Pending> pending;
        std::thread::id worker_id{};
        bool running = false, stopping = false;
        size_t runs = 0;
    };
    static void run(const std::shared_ptr<State>& d) {
        std::unique_lock lock(d->mu);
        d->worker_id = std::this_thread::get_id();
        for (;;) {
            d->cv.wait(lock, [&] { return !d->pending.empty() || d->stopping; });
            if (d->pending.empty()) {
                d->worker_id = {};
                return;  // stopping, nothing pending
            }
            auto fn = std::move(d->pending.front().fn);
            d->pending.pop_front();
            d->running = true;
            lock.unlock();
            try {
                fn();
            } catch (const std::exception& e) {
                if (d->fail) d->fail(e.what());
            } catch (...) {
                if (d->fail) d->fail("unknown exception");
            }
            // Destroy captured state BEFORE re-acquiring d->mu so d->mu never nests over destructors.
            fn = {};
            lock.lock();
            d->running = false;
            ++d->runs;
            if (d->pending.empty()) d->idle_cv.notify_all();
        }
    }
    std::shared_ptr<State> d_;
    std::thread thread_;
};

}  // namespace kc::registry
