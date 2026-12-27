// SPDX-License-Identifier: MIT
// kiln.camera's LOCAL_VISUAL backend (chapter 03, 4.1-4.4): the camera of this client's own player.
//
// VisualOnly. Everything this policy changes is written in the renderer's camera selection
// (camera/RenderFovSelected, snapshot.h): the selected pose's 52 value bytes and/or the low float of xmm6 (the field of
// view the game is about to store), nothing else. The player's input camera, the game's camera object, the local
// player's camera transform and every component stay as they are, so aim and input never move (VisualOnly).
//
// AimToo (KILN_CAMERA_AIM_TOO): the same render write, and the pose a frame confirmed showing goes on to the local
// player's input camera through AimSink (production: kiln.internal.client.aim, kiln.client's one local input
// observation). The render path never touches the input: step() offers the newest pose of the staged or active
// AimToo plan while it is fresh (kSnapshotValidNs after its capture), and clears it when that plan stops being drawn
// (end, expiry, the release done, a supersede, an update to VisualOnly, a fault, a capability lost, a world change).
// A pose requires matching input bytes at that writer step's message copy point before APPLIED or UPDATED.
// This leaves the server's checks and reach alone.
//
// A request is a Plan: an immutable copy of one revision (the request, its keys, its timing) plus a few atomics that
// the render path sets for the client Pre to report (its first frame, a refusal, an end, the release done). The client
// Pre (step()) owns the plans and hands the render path the live one and the staged one through a mailbox that the
// render path try-locks once per frame: a busy mailbox keeps last frame's plans; a stop (end, owner gone, world gone)
// is an atomic on the plan and needs no mailbox. Plans the render path may still hold are freed only after it has taken
// a newer mailbox, so nothing is freed on the render path (unless it took none of the last 64: see step()).
//
// For the visual part the selection writes the plan's values and tells the capture what it wrote
// (Frames::expect); the capture compares the final frame with that (position exact in 32.32, rotation and field of view
// within 1e-5) and the next client Pre takes that frame as confirmation, or reports FRAME_FAULT and
// MAY_HAVE_APPLIED when something after us changed it. No frame within 1 s: NO_CAMERA_FRAME.
//
// Timeline (4.3): T0 is the first committed frame (a Preserve update keeps it, a Restart restarts it), the clock is
// QueryPerformanceCounter (integer nanoseconds subtracted first), the lease expires at T0 + duration and then nothing
// is written. Blend in from the view shown before (the natural one on a fresh apply), blend out over the duration's
// last part toward the fresh natural view, End blends the last shown view out to the natural one. With a follow profile
// the view a blend starts from moves along with the target (follow_hold.h); it stays where it is once End's target is gone.
//
// Threads. Backend methods run under the core lock on the client world thread except owner_gone and world_stopped.
// step() runs at client Pre, outside the core's lock, and reports to the core after letting its own lock go.
// on_select(): the render path; atomics, the mailbox's try-lock, the renderer borrow, and an optional synchronous
// follow-target sample refresh (no author code, no blocking lock).
#ifndef KILN_CAMERA_RENDER_TX_H
#define KILN_CAMERA_RENDER_TX_H

#include <atomic>
#include <cstdint>
#include <memory>
#include <mutex>
#include <string>
#include <vector>

#include "closer.h"
#include "follow_hold.h"
#include "kick.h"
#include "motion.h"
#include "profile.h"
#include "sampler.h"
#include "shake.h"
#include "snapshot.h"
#include "state.h"
#include "timeline.h"

namespace kcam {

// No distance bound from the local player (owner, 0.2.0-dev.31.25): a key or a derived position may be anywhere inside
// the world bound (cam_math.h, kMaxWorldMetres). A path and a shake depend on no sample at all; only a follow profile
// reads one, its target's, and stops when that copy is stale.
constexpr int64_t kSampleValidNs = 250'000'000;  // a follow target's copy older than this is stale: the view would freeze or jump
constexpr int64_t kFrameDeadlineNs = 1'000'000'000; // no confirming frame within this: NO_CAMERA_FRAME

// What the backend needs of the client (production: kiln.client; the host tests: a fake).
class LocalWorld {
public:
    virtual ~LocalWorld() = default;
    virtual uint32_t local_player() = 0;  // 0: none. Any thread
};

// Where AimToo's confirmed pose goes (production: kiln.internal.client.aim; the host tests: a fake that plays the input).
// Called with the backend's own lock held, never on the render path.
class AimSink {
public:
    virtual ~AimSink() = default;
    enum class Status { Pending, Confirmed, Failed };
    virtual Status status(uint64_t gen) = 0;  // the same step's input message saw this generation's bytes
    virtual bool available() const = 0;
    // The input path is in (installs it at the first call). False with *why (a static string) when it cannot be.
    virtual bool bind(const char** why) = 0;
    // Offer the pose until valid_until_ns. False means refusal. Only status() can confirm the writer's step.
    virtual bool publish(uint32_t session, uint64_t gen, const int64_t position[3], const float rotation[4], int64_t valid_until_ns) = 0;
    // That generation's pose ends (the input is the game's own again).
    virtual void clear(uint64_t gen) = 0;
};

// One revision of one lease, as the render path sees it.
struct Plan {
    uint64_t gen = 0;  // unique in the process, rising
    KilnCameraLease lease = 0;
    uint64_t revision = 0;
    KilnOwner owner = 0;
    uint32_t epoch = 0;
    bool update = false;
    bool restart = false;   // a Restart update (or an apply): T0 is this revision's first frame
    int64_t t0_ns = 0;      // a Preserve update: the lease's T0
    int64_t staged_ns = 0;  // when it was staged (the 1 s frame deadline)
    Stored request;
    std::shared_ptr<std::atomic<bool>> alive;  // the core's: false once the lease or its owner is gone

    bool pose() const { return (request.req.parts & (KILN_CAMERA_PATH | KILN_CAMERA_PROFILE | KILN_CAMERA_SHAKE)) != 0; }
    // AimToo with a pose to carry (a lens alone moves no aim: the game's own pose is what is shown)
    bool aims() const { return request.req.input_policy == KILN_CAMERA_AIM_TOO && pose(); }
    bool lens() const { return (request.req.parts & KILN_CAMERA_LENS) != 0; }
    // Its view opens or narrows with the target's speed (over the lens, or over the game's own field of view).
    bool opens() const {
        const KilnCameraMotion& m = request.req.motion;
        for (uint32_t i = 0; i < m.speed_row_count; ++i)
            if (m.speed_rows[i].degrees != 0) return true;
        return false;
    }
    // A profile's target: its follow entity, or the local player for 0. 0 when the plan has no profile.
    uint32_t follow() const {
        if (!(request.req.parts & KILN_CAMERA_PROFILE)) return 0;
        return request.req.profile.follow_entity ? request.req.profile.follow_entity : request.req.player_entity;
    }

    // ---- set by the render path, read by the client Pre ----
    std::atomic<int64_t> first_ns{0};          // T0 actually used (set with the first frame written)
    std::atomic<uint64_t> first_selection{0};  // the selection of that frame
    std::atomic<uint32_t> refusal{0};          // before it was shown: why it cannot be (KILN_CAMERA_REASON_*)
    std::atomic<uint32_t> end_reason{0};       // after it was shown: why it ended (KILN_CAMERA_END_*)
    std::atomic<uint32_t> end_code{0};         //   and the reason code with it
    std::atomic<bool> released{false};         // End's blend out has reached the natural view
    std::atomic<bool> adrift{false};           // End: the target is gone, the view it leaves stays put (nothing reads it again)
    // ---- set by the client Pre, read by the render path ----
    std::atomic<bool> stop{false};             // write nothing for it from now on (bypasses the mailbox)
    std::atomic<int64_t> release_ns{0};        // End: blend out from this time

    // The lease and its owner are still there (owner_retiring clears alive at once; the lease goes at the next Pre).
    bool live() const { return !alive || alive->load(std::memory_order_acquire); }
    bool usable(uint32_t live_epoch) const {
        return live_epoch && epoch == live_epoch && !stop.load(std::memory_order_acquire) &&
               (!alive || alive->load(std::memory_order_acquire)) && !refusal.load(std::memory_order_acquire) &&
               !end_reason.load(std::memory_order_acquire) && !released.load(std::memory_order_acquire);
    }
    int64_t expires_at() const {
        // A Preserve update already has a running clock before its first frame.
        const int64_t first = first_ns.load(std::memory_order_acquire);
        const int64_t start = first ? first : t0_ns;
        return start ? start + static_cast<int64_t>(request.req.duration_ms) * 1'000'000 : 0;
    }
    bool expired(int64_t now) const {
        const int64_t end = expires_at();
        return end && now >= end;
    }
    // The target to copy now. End's blend out reads it too (the view it leaves moves along), until the target is gone.
    uint32_t sample_target(uint32_t live_epoch, int64_t now) const {
        return usable(live_epoch) && !adrift.load(std::memory_order_acquire) && !expired(now) ? follow() : 0;
    }
};

class LocalBackend final : public Backend {
public:
    LocalBackend(Core* core, Frames* frames, SampleBoard* samples, const Clock* clock, LocalWorld* world)
        : core_(core), frames_(frames), samples_(samples), clock_(clock), world_(world) {}

    // The capability bits the hooks and the sampler make possible (KILN_CAMERA_CAP_LOCAL_*). Setup, or a new world.
    void set_serving(uint64_t bits) {
        sample_fault_epoch_.store(0, std::memory_order_release);
        serving_.store(bits, std::memory_order_release);
    }
    // The sampler faulted in `epoch`: turns KILN_CAMERA_CAP_LOCAL_PROFILE off for that world only (never poisons a
    // newer world if a stop/start raced). Any thread.
    void note_sample_fault(uint32_t epoch) {
        uint32_t seen = sample_fault_epoch_.load(std::memory_order_acquire);
        while (epoch && seen != epoch && frames_->epoch() == epoch) {
            // A newer world may have reported its own fault since the epoch check.
            if (sample_fault_epoch_.compare_exchange_strong(seen, epoch, std::memory_order_acq_rel)) return;
        }
    }
    // Reading the client world's cells faulted in `epoch`: KILN_CAMERA_CAP_LOCAL_CLOSER is off for that world. Any thread.
    void note_closer_fault(uint32_t epoch) { closer_fault_epoch_.store(epoch, std::memory_order_release); }
    bool closer_faulted() const { return epoch_is(closer_fault_epoch_); }
    // A write or the capture faulted in this client world: no visual write until the next one. Any thread.
    bool faulted() const { return write_fault_.load(std::memory_order_acquire) || frames_->faulted(); }

    // ---- Backend ----
    uint64_t caps() const override;
    KilnResult admit(Stored& request, uint32_t* reason, const char** text) override;
    bool stage(const Staged& staged, uint32_t* reason, const char** text) override;
    void cancel_update(KilnCameraLease lease, uint64_t revision) override;
    bool release(KilnCameraLease lease, uint64_t revision) override;
    void drop(KilnCameraLease lease) override;
    uint32_t kick(KilnOwner owner, KilnCameraLease lease, const KilnCameraKick& kick) override;
    void world_stopped(uint32_t epoch) override;
    void owner_gone(KilnOwner owner) override;

    // The client Pre, after the sampler and before Core::pre(kClient). True: caps() changed (a fault, a new world).
    bool step();
    // The entities the next Pre's sampler should copy besides the local player (follow targets). Client thread.
    uint32_t targets(uint32_t* out, uint32_t max) const;

    // camera/RenderFovSelected, after Frames::select() gave `selection`. fov: xmm6's low float.
    void on_select(const Renderer& r, uint64_t selection, float* fov);
    // Attach the requested draw links once, on the admitting client thread.
    using BindLevel = bool (*)(uint32_t);
    void set_level_binder(BindLevel bind) { bind_level_ = bind; }
    bool pin_photo(kphoto::Pin& pin, kphoto::Withdraw wake);
    kphoto::Hold valid_photo(const kphoto::Pin& pin, bool publish);
    void release_photo(uint64_t id) { photo_.compare_exchange_strong(id, 0); }

    // Optional render-path sample refresh, called inside on_select() after adopting the mailbox and before evaluating
    // plans and taking `now`, only when an active or staged follow profile needs a fresh sample in the live client
    // world (`epoch` != 0). `want_player` requests the current local player (follow_entity zero).
    // `targets[0..n_targets)` holds distinct explicit entity IDs. Returns true when `*out` was populated
    // directly (leaving SampleBoard strictly single-writer for client Pre); false falls back to SampleBoard. Setup
    // only (before hooks run).
    using RefreshFn = bool (*)(uint32_t epoch, bool want_player, const uint32_t* targets, uint32_t n_targets, SampleSet* out, void* user);
    void set_refresh(RefreshFn fn, void* user) {
        refresh_ = fn;
        refresh_user_ = user;
    }
    // AimToo's input path (nullptr: none; then KILN_CAMERA_CAP_LOCAL_AIM is never served). Setup only.
    void set_aim(AimSink* sink) { aim_ = sink; }

    // Where the terrain and the buildings round the camera are read (COLLISION_CLOSER). Setup only (before hooks run).
    void set_voxels(VoxelSource* source) { closer_.set_source(source); }

    // ---- tests and the log ----
    const VoxelField* voxels() const { return closer_.field(); }  // render path only
    struct Counters {
        uint64_t frames = 0, wrote_pose = 0, wrote_fov = 0, faults = 0;
        uint64_t aim_published = 0, aim_cleared = 0;  // AimToo poses handed to the input path, and their ends
    };
    Counters counters() const;
    uint32_t plans_held() const;  // plans the client side still keeps (live, staged, waiting to be freed)
    // Tests: called on the render path after the plan to draw was picked, right before the world and owner are checked
    // again and the renderer is written (another thread ending them in between).
    void set_before_commit_for_test(void (*fn)(void*), void* user) {
        before_commit_ = fn;
        before_commit_user_ = user;
    }

private:
    // the render path's own state for one plan
    struct Run {
        uint64_t gen = 0;
        KilnCameraLease lease = 0;
        uint32_t follow = 0, mode = 0;  // the profile's target and rotation mode (the heading's memory goes with them)
        HeadingMemory heading;
        int64_t commit_ns = 0;  // its first frame
        View from, from_aim;    // blend-in origin, and what of it the player aims by (Output)
        Hold from_hold;         //   and the target it moves along with
        double from_held = 0;   //   and how much nearer than asked rock held it (metres)
        bool opens = false;     //   nothing had kept it clear of rock for this target (COLLISION_CLOSER)
        bool from_opened = false;  //   and it was opened by the speed
        bool releasing = false;
        int64_t release_start_ns = 0;
        View release_from, release_from_aim;
        Hold release_hold;
        double release_held = 0;
        bool release_opened = false;   //   its lens was opened by the target's speed, or on the way back from that
        Vec3 release_left, release_left_aim;  // where the last frame stood on that side of the blend
        double release_left_held = 0;  //   and how much nearer rock held it there
        Vec3 release_shift, release_moved;  // COLLISION_CLOSER: its turning point's shift then, and how far that has gone since
    };
    struct Output {
        View view;
        View aim;                        // the same without the lean, the tremble and what kicks add: AimToo's input goes by it
        bool pose = false, fov = false;  // which channels are written
        bool opened = false;             //   the lens for the target's speed (or on the way back from it)
        Hold hold;                       // the target of this frame's view
        CloserCamera::Frame closer;      // what COLLISION_CLOSER did with it
        double held = 0;                 //   and how much nearer than asked it is drawn (metres)
        MotionState motion;              // what the target's own movement did with it
        Vec3 kick;                       // what kicks add to it (the camera's axes)
    };
    struct Report {
        enum Kind { Committed, Rejected, Ended, Released } kind = Committed;
        KilnCameraLease lease = 0;
        uint64_t revision = 0;
        uint32_t code = 0, reason = 0, flags = 0;
        uint64_t frame = 0;
        std::string text;
    };

    // render path
    enum class Eval { Write, Nothing, Refused, Ended };
    Eval evaluate(Plan& p, Run& run, const View& natural, bool natural_had_override, const SampleSet& samples, int64_t now, Output* out,
                  uint32_t* code, uint32_t* end_reason);
    static bool safe(const Output& o);
    bool epoch_is(const std::atomic<uint32_t>& fault) const {
        const uint32_t e = fault.load(std::memory_order_acquire);
        return e && e == frames_->epoch();
    }

    // client side (lock held)
    void publish_mail();
    void retire(std::shared_ptr<Plan>& p);
    void flush(std::vector<Report>& reports);
    bool aim_fresh(const Plan& p, int64_t now) const;  // the newest confirmed pose is p's and within its window
    int64_t aim_deadline(const Plan& p) const;
    bool aim_publish(const Plan& p);                    // hands it to the sink; true: taken
    bool aim_settle(int64_t now, std::vector<Report>& reports);  // the active plan's pose to the input, or its end; true: ended it
    void aim_clear();

    Core* core_;
    Frames* frames_;
    SampleBoard* samples_;
    const Clock* clock_;
    LocalWorld* world_;
    std::atomic<uint64_t> serving_{0};
    std::atomic<uint32_t> sample_fault_epoch_{0};  // world epoch where sampling faulted (LOCAL_PROFILE off for it)
    std::atomic<uint32_t> closer_fault_epoch_{0};  // the same for the world's cells (LOCAL_CLOSER off for it)
    std::atomic<bool> write_fault_{false};  // a guarded write faulted: no visual write for the rest of this world

    // client side
    mutable std::mutex m_;
    BindLevel bind_level_{};
    std::atomic<uint64_t> photo_{};
    std::atomic<kphoto::Withdraw> wake_photo_{};
    void withdraw_photo();
    std::shared_ptr<Plan> active_, staged_;
    std::vector<std::pair<uint64_t, std::shared_ptr<Plan>>> graveyard_;  // (mailbox generation it left, plan)
    uint64_t next_gen_ = 1;
    uint64_t mail_count_ = 0;  // mailboxes published (the render path's adopted_gen_ counts the same)
    uint64_t outcome_cursor_ = 0;
    uint64_t reported_caps_ = 0;
    uint32_t epoch_ = 0;
    // AimToo (client side): the newest pose a frame confirmed for a plan, and the generation the sink carries (0: none)
    AimSink* aim_ = nullptr;
    Frames::Outcome aim_pose_{};
    uint64_t aim_sent_frame_ = 0;  // the frame of the pose last handed over
    int64_t aim_sent_until_ = 0;  // the same frame can gain time once its update commits
    uint64_t aim_gen_ = 0;
    uint64_t c_aim_published_ = 0, c_aim_cleared_ = 0;
    Kicks kicks_;

    // the mailbox
    std::mutex mail_m_;
    uint64_t mail_gen_ = 0;
    std::shared_ptr<Plan> mail_active_, mail_staged_;
    Kicks mail_kicks_;
    std::atomic<uint64_t> adopted_gen_{0};

    // the render path
    std::shared_ptr<Plan> r_active_, r_staged_;
    Kicks r_kicks_;
    uint64_t r_gen_ = 0;
    Run run_active_, run_staged_;
    uint32_t last_epoch_ = 0;
    View last_out_, last_aim_;      // the last frame's Output.view and .aim
    Hold last_hold_;                // the target last_out_ was drawn for, and where it was then
    double last_held_ = 0;          // how much nearer than asked rock held it
    bool last_opened_ = false;      // its lens was opened by the target's speed
    bool last_overridden_ = false;  // last frame's view was ours
    CloserCamera closer_;
    MotionCamera motion_;
    uint64_t r_caps_ = 0;  // this frame's capability bits
    SampleSet r_samples_{};
    std::atomic<uint64_t> c_frames_{0}, c_pose_{0}, c_fov_{0}, c_faults_{0};
    RefreshFn refresh_ = nullptr;
    void* refresh_user_ = nullptr;
    void (*before_commit_)(void*) = nullptr;
    void* before_commit_user_ = nullptr;
};

}  // namespace kcam
#endif
