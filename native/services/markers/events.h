// SPDX-License-Identifier: MIT
// kiln.markers' subscriptions and the delivery of queued notifications (chapter 04 §4.6). Pure: the glue decides when a
// batch is delivered (a world's Post, a world's stop) and the store decides what is in it.
//
// Rules: a callback never runs under a lock that an API call takes (the store's lock, the subscription list's lock); only
// one batch is delivered at a time (deliveries are serialized among themselves, never against API calls); a callback that
// faults is unsubscribed; unsubscribe from inside a callback returns at once, from another thread it waits for that
// subscription's running callback. close_owner (the owner-retiring observer) never waits: it only closes admission.
#ifndef KILN_MARKERS_EVENTS_H
#define KILN_MARKERS_EVENTS_H
#include <atomic>
#include <chrono>
#include <cstdint>
#include <functional>
#include <memory>
#include <mutex>
#include <unordered_set>
#include <vector>

#include "services/kiln_markers.h"

namespace kmk {

// One queued notification: an immutable copy, delivered to every subscription that has a callback for its kind.
struct Note {
    enum Kind : uint8_t { Change, Visibility, Catalog } kind = Change;
    uint32_t role = 1;                 // 0 server, 1 client: whose dispatch delivers it
    bool counted = false;              // took a pending slot (released when the batch is taken)
    uint64_t publisher_generation = 0; // whose pending slot
    KilnMarkerChange change{};
    KilnMarkerVisibility visibility{};
    KilnMarkerCatalogChange catalog{};
};

// Runs fn(ctx); false when it faulted (a structured exception on Windows; the host build only calls it).
bool guarded_call(void (*fn)(void*), void* ctx);

class Subscribers {
public:
    using LogFn = void (*)(int level, const char* text);
    // patience: how long a delivery on another thread may take before a step stops waiting for it (try_dispatch).
    explicit Subscribers(LogFn log = nullptr, std::chrono::milliseconds patience = std::chrono::milliseconds(100))
        : log_(log), patience_(patience) {}

    // KILN_ERR_INVALID_ARGUMENT: owner 0, no callback at all, or out NULL. KILN_ERR_REVOKED: the owner was closed
    // (close_owner), checked under the list's lock.
    KilnResult subscribe(KilnOwner owner, KilnMarkerChangedFn changed, KilnMarkerVisibilityFn visibility, KilnMarkerCatalogFn catalog,
                         void* user, KilnHandle* out);
    // KILN_ERR_NOT_FOUND: no such subscription (or it was removed already).
    KilnResult unsubscribe(KilnHandle handle);
    // Every subscription of `owner` (release_owner), those close_owner closed included: waits for their running callbacks
    // (unless this thread is inside one).
    void remove_owner(KilnOwner owner);
    // bugs-1206 (owner-retire-p1): the core revoked `owner` (the owner-retiring observer: any thread, also inside one of
    // its callbacks). Under the list's lock its subscriptions leave the list and take no new call (a delivery that holds
    // a copy of the list skips them), and its later subscribe answers KILN_ERR_REVOKED. Never waits: a callback of it
    // already running finishes by itself; remove_owner still waits for it.
    void close_owner(KilnOwner owner);

    // A world's step: takes a batch with `take` and delivers it in order. Deliveries are serialized among themselves (a
    // batch taken first is delivered first). False: nothing was taken, the notes stay queued for the next step:
    // - on a thread that is delivering already (a change a callback makes arrives in the next batch);
    // - when a delivery on another thread (the other world's step) has run for `patience`: a callback there hangs. Until
    //   then this one waits for it, so two steps that only meet deliver both batches, as they always did, and a hanging
    //   callback holds up the other world's steps for `patience` once, not at each step.
    bool try_dispatch(const std::function<std::vector<Note>()>& take);
    // Like try_dispatch, waiting up to `timeout` for a delivery on another thread to finish (world stop). If it does
    // not finish in time, logs a warning and returns false without taking notes.
    bool dispatch_for(const std::function<std::vector<Note>()>& take, std::chrono::milliseconds timeout);
    void dispatch(const std::function<std::vector<Note>()>& take) { (void)try_dispatch(take); }

    size_t count() const;

private:
    struct Sub {
        KilnHandle id = 0;
        KilnOwner owner = 0;
        KilnMarkerChangedFn changed = nullptr;
        KilnMarkerVisibilityFn visibility = nullptr;
        KilnMarkerCatalogFn catalog = nullptr;
        void* user = nullptr;
        std::atomic<bool> retired{false};
        std::atomic<int> active{0};
    };
    void take_and_deliver(const std::function<std::vector<Note>()>& take);  // under deliver_mu_
    void deliver(const std::vector<Note>& batch);                           // under deliver_mu_
    void retire(const std::shared_ptr<Sub>& s);  // waits unless this thread is inside s's callback
    bool call(const std::shared_ptr<Sub>& s, const Note& n);

    LogFn log_;
    const std::chrono::milliseconds patience_;
    mutable std::mutex mu_;  // the list
    std::vector<std::shared_ptr<Sub>> subs_;
    std::vector<std::shared_ptr<Sub>> closing_;  // closed by close_owner, a callback maybe still running (mu_)
    std::unordered_set<KilnOwner> closed_;       // owners close_owner closed (mu_; owners are never reused)
    KilnHandle next_ = 0;
    std::timed_mutex deliver_mu_;  // serializes deliveries only; never taken by an API call
    std::atomic<std::chrono::steady_clock::rep> delivering_since_{0};  // when the running delivery began; 0: none runs
};

}  // namespace kmk
#endif
