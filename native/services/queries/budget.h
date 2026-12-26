// SPDX-License-Identifier: MIT
// The shared ray budget and the "is there a world to ask" rule (chapter 01 section 2.6). One bucket per server session
// and published step: Pre, Post and the tasks drained before the next step is published share it, because the core
// drains posted tasks before it publishes the new step. The count is hard; the time is checked before a call, so the
// bucket can run over by one call's time. Pure: the caller gives the session, the step and the time a call took.
#ifndef KILN_QUERIES_BUDGET_H
#define KILN_QUERIES_BUDGET_H
#include <cstdint>
#include <vector>

namespace kq {

struct Limits {
    uint32_t max_rays = 64;
    uint32_t max_microseconds = 500;
};

inline constexpr uint32_t kMinRays = 1, kMaxRays = 4096, kMinMicroseconds = 1, kMaxMicroseconds = 10000;

enum class Admit { Ok, WorldNotReady, BudgetExceeded };

// What one owner got from a step's bucket. Owner 0: rays asked without an owner (ray_voxels: Kiln's own native callers).
struct Use {
    uint64_t owner = 0;
    uint32_t rays = 0;     // admitted (cast)
    uint32_t refused = 0;  // refused BudgetExceeded
    uint64_t ns = 0;       // the time its admitted rays took
};

// A finished step's bucket: its totals and each owner's part, in the order they first asked. A step no ray asked in has
// its number and nothing else.
struct Usage {
    uint64_t step = 0;  // 0: no finished step of this world yet
    uint32_t rays = 0, refused = 0;
    uint64_t ns = 0;
    std::vector<Use> owners;
};

class Budget {
public:
    void set_limits(Limits l) { limits_ = l; }
    Limits limits() const { return limits_; }

    // The server world of `session` started; `step` is the step published before its first Pre.
    void world_started(uint32_t session, uint64_t step) {
        session_ = session;
        started_step_ = step;
        live_ = true;
        calls_ = 0;
        elapsed_ns_ = 0;
        bucket_step_ = step;
        refused_ = 0;
        owners_.clear();
        charged_ = kNone;
        last_ = Usage{};
    }

    // The server world is going: nothing is admitted until the next one's first published step.
    void world_stopping() { live_ = false; }

    // There is a server world whose first Pre was published.
    bool ready(uint32_t session, uint64_t step) const { return live_ && session != 0 && session == session_ && step > started_step_; }

    // What admit would answer now, counting nothing (a ray the asking mod's frame budget may still refuse asks first)
    Admit check(uint32_t session, uint64_t step) const {
        if (!ready(session, step)) return Admit::WorldNotReady;
        if (step != bucket_step_) return Admit::Ok;  // a new bucket
        if (calls_ >= limits_.max_rays || elapsed_ns_ >= static_cast<uint64_t>(limits_.max_microseconds) * 1000u) return Admit::BudgetExceeded;
        return Admit::Ok;
    }

    // One ray of `owner` wants in. Ok counts it, for the bucket and for the owner.
    Admit admit(uint32_t session, uint64_t step, uint64_t owner = 0) {
        const Admit a = check(session, step);
        if (a != Admit::Ok) return a;
        if (step != bucket_step_) roll(step);
        ++calls_;
        charged_ = use_of(owner);
        ++owners_[charged_].rays;
        return Admit::Ok;
    }

    // A ray of `owner` was refused BudgetExceeded (check's answer or admit's) in `step`'s bucket: counted for the read.
    void refuse(uint64_t step, uint64_t owner) {
        if (step != bucket_step_) return;  // BudgetExceeded is always the open bucket's
        ++refused_;
        ++owners_[use_of(owner)].refused;
    }

    // The time the admitted call took, whatever it answered: the bucket's, and the owner's of that call.
    void charge(uint64_t nanoseconds) {
        elapsed_ns_ += nanoseconds;
        if (charged_ < owners_.size()) owners_[charged_].ns += nanoseconds;
    }

    // The last finished step at `step` (the step published now): the one before it, whether or not a ray asked in it. Empty
    // (step 0) with no ready world, and in the world's first step, which has no finished one of its own.
    Usage usage(uint32_t session, uint64_t step) const {
        Usage u;
        if (!ready(session, step) || step - 1 <= started_step_) return u;
        u.step = step - 1;
        if (bucket_step_ == u.step) {  // no ray yet in this step: the open bucket is the finished one
            u.rays = calls_;
            u.refused = refused_;
            u.ns = elapsed_ns_;
            u.owners = owners_;
        } else if (bucket_step_ == step && last_.step == u.step) {
            u = last_;
        }
        return u;
    }

    uint32_t calls() const { return calls_; }
    uint64_t elapsed_ns() const { return elapsed_ns_; }

private:
    static constexpr size_t kNone = static_cast<size_t>(-1);

    // The bucket of `step` opens; the open one is kept as the last finished (its owners' list is reused, not freed).
    void roll(uint64_t step) {
        last_.step = bucket_step_;
        last_.rays = calls_;
        last_.refused = refused_;
        last_.ns = elapsed_ns_;
        last_.owners.swap(owners_);
        owners_.clear();
        bucket_step_ = step;
        calls_ = 0;
        refused_ = 0;
        elapsed_ns_ = 0;
        charged_ = kNone;
    }

    // The owner's place in the open bucket, added in the order owners first ask (a step has few)
    size_t use_of(uint64_t owner) {
        for (size_t i = 0; i < owners_.size(); ++i)
            if (owners_[i].owner == owner) return i;
        owners_.push_back(Use{owner});
        return owners_.size() - 1;
    }

    Limits limits_{};
    uint32_t session_ = 0;
    uint64_t started_step_ = 0, bucket_step_ = 0;
    bool live_ = false;
    uint32_t calls_ = 0, refused_ = 0;
    uint64_t elapsed_ns_ = 0;
    std::vector<Use> owners_;  // the open bucket's
    size_t charged_ = kNone;   // the owner of the last admitted call, in owners_ (charge)
    Usage last_;               // the bucket before the open one
};

}  // namespace kq
#endif
