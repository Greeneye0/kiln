// SPDX-License-Identifier: MIT
// gate: binder localCamera (the game client's camera as it was drawn and kiln.camera's local render transaction: the
// client-owned kind localCamera's views and its LOCAL_VISUAL leases, schema/registry/localCamera.json; DESIGN 8.1 G15)
// kiln.camera's LOCAL_VISUAL backend: render_tx.h says what it is and which thread may do what.
#include "render_tx.h"

#include <algorithm>
#include <cmath>
#include <optional>

namespace kcam {

namespace {

bool lens_ok(double radians) { return std::isfinite(radians) && radians >= 0.01 && radians <= kPi - 0.01; }

bool scale_ok(const float s[3]) {
    for (int i = 0; i < 3; ++i)
        if (!std::isfinite(s[i]) || std::fabs(s[i] - 1.0f) > 0.0001f) return false;
    return true;
}

// An interpolated transform can be unusable even when the refresh itself ran. Take at most one
// snapshot, keep its original timestamp for evaluate(), and never revive an absent or different target.
void fill_invalid_poses(SampleSet& fresh, const SampleBoard& board, uint32_t epoch) {
    std::optional<SampleSet> step;
    for (Sample& sample : fresh.s) {
        if (sample.state != kSampleNone || !sample.entity || sample.epoch != epoch) continue;
        if (!step && !board.try_read(&step.emplace())) return;
        const Sample* previous = step->find(sample.entity);
        if (previous && previous->state == kSamplePresent && previous->epoch == epoch) sample = *previous;
    }
}

// The copy a view may follow in this frame: of this world, and never older than 250 ms. Null: none.
const Sample* usable_sample(const Sample* t, uint32_t epoch, int64_t now) {
    return t && t->state == kSamplePresent && t->epoch == epoch && now >= t->ns && now - t->ns <= kSampleValidNs ? t : nullptr;
}

constexpr uint64_t kLocalBits = KILN_CAMERA_CAP_LOCAL_POSE | KILN_CAMERA_CAP_LOCAL_FOV | KILN_CAMERA_CAP_LOCAL_PROFILE | KILN_CAMERA_CAP_LOCAL_SHAKE |
                                KILN_CAMERA_CAP_LOCAL_AIM | KILN_CAMERA_CAP_LOCAL_CLOSER | KILN_CAMERA_CAP_LOCAL_MOTION | KILN_CAMERA_CAP_LOCAL_KICK |
                                KILN_CAMERA_CAP_LOCAL_TILT | KILN_CAMERA_CAP_LOCAL_CUT | KILN_CAMERA_CAP_LOCAL_DETAIL;
constexpr uint32_t kGraveyardMax = 64;

// carry() for a view and for what of it the player aims by.
void carry_both(View* view, View* aim, Hold* hold, const Sample* target) {
    Hold same = *hold;
    carry(aim, &same, target);
    carry(view, hold, target);
}

// The picture is not where the player aims by: more than the rounding of the blends between them.
bool sways(const View& view, const View& aim) {
    const Vec3 d = view.position - aim.position;
    const Quat &a = view.rotation, &b = aim.rotation;
    return length(d) > 1e-6 || std::fabs(a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w) < 1 - 1e-12;
}

bool in_world(const Vec3& p) {
    int64_t f;
    return metres_to_fixed(p.x, &f) && metres_to_fixed(p.y, &f) && metres_to_fixed(p.z, &f);
}

}  // namespace

// ---- Backend (the core's lock is held; the client world's thread) -------------------------------------------------------

uint64_t LocalBackend::caps() const {
    // a faulted write, or a faulted capture (nothing could confirm a write any more): no visual write in this world
    if (write_fault_.load(std::memory_order_acquire) || frames_->faulted()) return 0;
    uint64_t bits = serving_.load(std::memory_order_acquire) & kLocalBits;
    if (!aim_ || !aim_->available()) bits &= ~static_cast<uint64_t>(KILN_CAMERA_CAP_LOCAL_AIM);  // no input path to carry it
    const uint32_t fe = sample_fault_epoch_.load(std::memory_order_acquire);
    if (fe && fe == frames_->epoch()) bits &= ~KILN_CAMERA_CAP_LOCAL_PROFILE;
    // staying clear of rock and going by the target's movement are parts of the follow profile
    if (closer_faulted()) bits &= ~KILN_CAMERA_CAP_LOCAL_CLOSER;
    if (!(bits & KILN_CAMERA_CAP_LOCAL_PROFILE)) bits &= ~(KILN_CAMERA_CAP_LOCAL_CLOSER | KILN_CAMERA_CAP_LOCAL_MOTION | KILN_CAMERA_CAP_LOCAL_TILT);
    return bits;
}

KilnResult LocalBackend::admit(Stored& request, uint32_t* reason, const char** text) {
    if (!caps()) return KILN_ERR_UNAVAILABLE;
    const uint32_t me = world_->local_player();
    if (!me) return KILN_ERR_NOT_FOUND;  // no local player: no frame will ever show it (managed: NoCameraFrame)
    if (!request.req.player_entity) {
        request.req.player_entity = me;
    } else if (request.req.player_entity != me) {
        *reason = KILN_CAMERA_REASON_WRONG_ENDPOINT;
        *text = "a local camera is for this client's own player";
    }
    if (!*reason && (request.req.parts & (KILN_CAMERA_CUT_ABOVE | KILN_CAMERA_DETAIL_CENTRE)) &&
        (!bind_level_ || !bind_level_(request.req.parts))) return KILN_ERR_UNAVAILABLE;
    if (!*reason && request.req.input_policy == KILN_CAMERA_AIM_TOO) {
        // the input path goes in now, before anything is drawn (kiln.client's one input observation, installed once)
        const char* why = nullptr;
        if (!aim_ || !aim_->bind(&why)) {
            *reason = KILN_CAMERA_REASON_CLIENT_CAPABILITY;
            *text = why && *why ? why : "this client cannot carry the camera to the player's input";
        }
    }
    return KILN_OK;
}

bool LocalBackend::pin_photo(kphoto::Pin& pin, kphoto::Withdraw wake) {
    return core_->reserve_photo(pin, [&] {
        std::lock_guard lock(m_);
        const int64_t now = clock_->now_ns();
        if (!wake || photo_.load() || staged_ || !active_ || active_->lease != pin.lease ||
            active_->revision != pin.revision || active_->owner != pin.owner || active_->epoch != pin.session ||
            !active_->usable(frames_->epoch()) || active_->release_ns.load() || active_->expired(now) ||
            !active_->first_ns.load() || faulted()) return false;
        pin.plan = active_->gen;
        pin.after = frames_->latest_selection();
        pin.remaining_ms = uint64_t(active_->expires_at() - now + 999999) / 1000000;
        wake_photo_.store(wake);
        photo_.store(pin.id);
        return true;
    });
}

// The UI holds its texture lock at publication. Never wait for the model or
// the backend from there. A stale cancellation cannot spend the next ticket.
// Whoever changes the lease clears photo_ under the lock, so a taken lock with the ticket still there is no change yet:
// busy, and only a check with the lock can publish.
kphoto::Hold LocalBackend::valid_photo(const kphoto::Pin& pin, bool publish) {
    using kphoto::Hold;
    if (!pin.id || photo_.load() != pin.id) return Hold::gone;
    std::unique_lock lock(m_, std::try_to_lock);
    if (!lock) return Hold::busy;
    if (photo_.load() != pin.id || staged_ || !active_ || active_->gen != pin.plan ||
        active_->owner != pin.owner || active_->lease != pin.lease || active_->revision != pin.revision ||
        active_->epoch != pin.session || !active_->usable(frames_->epoch()) || active_->release_ns.load() ||
        active_->expired(clock_->now_ns()) || faulted()) return Hold::gone;
    const auto need = required_caps(active_->request.req);
    if ((caps() & need) != need) return Hold::gone;
    uint64_t id = pin.id;
    return !publish || photo_.compare_exchange_strong(id, 0) ? Hold::held : Hold::gone;
}

void LocalBackend::withdraw_photo() {
    // The resident UI wake only closes its gate and signals its timer. No
    // texture lock, link removal or author callback under the backend lock.
    if (auto id = photo_.exchange(0)) wake_photo_.load()(id);
}

bool LocalBackend::stage(const Staged& st, uint32_t* reason, const char** text) {
    if (!st.request) return *reason = KILN_CAMERA_REASON_BUSY, false;
    const int64_t now = clock_->now_ns();
    auto p = std::make_shared<Plan>();
    p->lease = st.lease;
    p->revision = st.revision;
    p->owner = st.owner;
    p->epoch = st.epoch;
    p->update = st.update;
    p->restart = !st.update || st.timing == KILN_CAMERA_RESTART_TIMELINE;
    p->staged_ns = now;
    p->request = *st.request;
    p->request.req.keys = p->request.keys.empty() ? nullptr : p->request.keys.data();
    p->alive = st.alive;
    const KilnCameraRequest& q = p->request.req;

    std::lock_guard<std::mutex> lock(m_);
    if (st.update) {
        if (!active_ || active_->lease != st.lease) return *reason = KILN_CAMERA_REASON_UNKNOWN_LEASE, false;
        if (!p->restart) {
            // Preserve: the lease's clock goes on; the new duration counts from its T0
            const int64_t t0 = active_->first_ns.load(std::memory_order_acquire);
            const int64_t remaining = (t0 ? t0 : now) + static_cast<int64_t>(q.duration_ms) * 1'000'000 - now;
            if (remaining <= 0) {
                *text = "the lease's clock goes on (Preserve) and the new duration is already over";
                return *reason = KILN_CAMERA_REASON_EXPIRED_UPDATE, false;
            }
            if (remaining < (static_cast<int64_t>(q.blend_in_ms) + q.blend_out_ms) * 1'000'000) {
                *text = "the time left (Preserve) is shorter than the new blends";
                return *reason = KILN_CAMERA_REASON_INSUFFICIENT_LIFETIME, false;
            }
            p->t0_ns = t0 ? t0 : now;
        }
    }
    p->gen = next_gen_++;
    if (staged_) {
        staged_->stop.store(true, std::memory_order_release);
        retire(staged_);
    }
    staged_ = std::move(p);
    withdraw_photo();
    publish_mail();
    return true;
}

void LocalBackend::cancel_update(KilnCameraLease lease, uint64_t revision) {
    std::lock_guard<std::mutex> lock(m_);
    if (!staged_ || staged_->lease != lease || staged_->revision != revision) return;
    staged_->stop.store(true, std::memory_order_release);
    if (aim_gen_ == staged_->gen) aim_clear();
    retire(staged_);
    publish_mail();
}

bool LocalBackend::release(KilnCameraLease lease, uint64_t) {
    std::lock_guard<std::mutex> lock(m_);
    if (!active_ || active_->lease != lease) return true;
    withdraw_photo();
    const uint32_t out = active_->request.req.blend_out_ms;
    // nothing to blend out: no blend, never drawn, writes off, or the render path has ended it already
    if (!out || !active_->first_ns.load(std::memory_order_acquire) || write_fault_.load(std::memory_order_acquire) || frames_->faulted() ||
        active_->end_reason.load(std::memory_order_acquire) || active_->refusal.load(std::memory_order_acquire)) {
        active_->stop.store(true, std::memory_order_release);  // the next frame is the game's own
        if (aim_gen_ == active_->gen) aim_clear();             // and so is the next input
        retire(active_);
        publish_mail();
        return true;
    }
    frames_->withdraw_level(active_->gen);
    active_->release_ns.store(clock_->now_ns(), std::memory_order_release);  // the render path blends out; step() reports
    return false;
}

void LocalBackend::drop(KilnCameraLease lease) {
    std::lock_guard<std::mutex> lock(m_);
    bool changed = false;
    for (std::shared_ptr<Plan>* p : {&active_, &staged_})
        if (*p && (*p)->lease == lease) {
            (*p)->stop.store(true, std::memory_order_release);  // at once: no blend that could keep dead state
            if (aim_gen_ == (*p)->gen) aim_clear();             // the input too
            retire(*p);
            changed = true;
        }
    if (changed) publish_mail();
}

void LocalBackend::owner_gone(KilnOwner owner) {
    // Synchronize with publication. The next input precedes Pre and must not take a retired owner's pose.
    std::lock_guard<std::mutex> lock(m_);
    if (active_ && active_->owner == owner) withdraw_photo();
    for (const auto* p : {&active_, &staged_})
        if (*p && (*p)->owner == owner) {
            frames_->withdraw_level((*p)->gen);
            if (aim_gen_ == (*p)->gen) aim_clear();
        }
}

uint32_t LocalBackend::kick(KilnOwner, KilnCameraLease lease, const KilnCameraKick& kick) {
    if (!(caps() & KILN_CAMERA_CAP_LOCAL_KICK)) return KILN_CAMERA_REASON_CLIENT_CAPABILITY;
    std::lock_guard<std::mutex> lock(m_);
    if (!(active_ && active_->lease == lease) && !(staged_ && staged_->lease == lease)) return KILN_CAMERA_REASON_UNKNOWN_LEASE;
    kicks_.only(active_ ? active_->lease : 0, staged_ ? staged_->lease : 0);
    if (!kicks_.add(lease, kick, clock_->now_ns())) return KILN_CAMERA_REASON_BUSY;
    publish_mail();
    return KILN_CAMERA_REASON_NONE;
}

void LocalBackend::world_stopped(uint32_t epoch) {
    (void)epoch;
    withdraw_photo();
    frames_->world_stopping();  // the render path compares a plan's epoch with this: nothing of that world is written
}

// ---- the client Pre ---------------------------------------------------------------------------------------------------------

void LocalBackend::retire(std::shared_ptr<Plan>& p) {
    if (!p) return;
    frames_->withdraw_level(p->gen);
    if (p == active_) withdraw_photo();
    graveyard_.emplace_back(mail_count_ + 1, std::move(p));  // the render path holds it until it took a later mailbox
    p.reset();
}

void LocalBackend::publish_mail() {
    ++mail_count_;
    std::lock_guard<std::mutex> lock(mail_m_);
    mail_active_ = active_;
    mail_staged_ = staged_;
    mail_kicks_ = kicks_;
    mail_gen_ = mail_count_;
}

bool LocalBackend::step() {
    std::vector<Report> reports;
    bool changed = false;
    {
        std::lock_guard<std::mutex> lock(m_);
        const int64_t now = clock_->now_ns();
        const uint32_t epoch = frames_->epoch();
        bool mail = false;
        if (epoch != epoch_) {
            // another world: the core ended the old one's leases (WorldStopped); forget their plans without a report
            for (std::shared_ptr<Plan>* p : {&active_, &staged_})
                if (*p && (*p)->epoch != epoch) {
                    (*p)->stop.store(true, std::memory_order_release);
                    retire(*p);
                    mail = true;
                }
            if (epoch) write_fault_.store(false, std::memory_order_release);
            epoch_ = epoch;
            aim_pose_ = {};  // a pose of another world is never carried (kiln.client forgot it at the world's stop too)
        }

        // what the frames showed
        Frames::Outcome o;
        while (frames_->next_outcome(&outcome_cursor_, &o)) {
            // Drain to the newest frame before publishing. A visual match alone cannot commit AimToo.
            if (o.pose && ((staged_ && o.gen == staged_->gen) || (active_ && o.gen == active_->gen)) && o.frame > aim_pose_.frame)
                aim_pose_ = o;
            if (staged_ && o.gen == staged_->gen) {
                if (staged_->aims()) {
                    if (o.pose) continue;
                    o.matched = false;  // changed or invalid capture
                }
                if (o.matched) {
                    reports.push_back({Report::Committed, staged_->lease, staged_->revision, 0, 0, 0, o.frame, ""});
                    if (active_) {
                        active_->stop.store(true, std::memory_order_release);  // superseded, or the older revision
                        retire(active_);
                    }
                    active_ = std::move(staged_);
                    staged_.reset();
                } else {
                    reports.push_back({Report::Rejected, staged_->lease, staged_->revision, KILN_CAMERA_REASON_FRAME_FAULT, 0, KILN_CAMERA_MAY_HAVE_APPLIED, o.frame,
                                       "the frame did not show the camera that was written (another writer after kiln.camera?)"});
                    staged_->stop.store(true, std::memory_order_release);
                    retire(staged_);
                }
                mail = true;
            } else if (active_ && o.gen == active_->gen && (!o.matched || (active_->aims() && !o.pose))) {
                reports.push_back({Report::Ended, active_->lease, active_->revision, KILN_CAMERA_END_SAFETY_REJECTED, KILN_CAMERA_REASON_FRAME_FAULT, 0, o.frame,
                                   "the frame did not show the camera that was written (another writer after kiln.camera?)"});
                active_->stop.store(true, std::memory_order_release);
                retire(active_);
                mail = true;
            }
        }

        // a guarded write or the capture faulted: no visual write for the rest of this world
        if (write_fault_.load(std::memory_order_acquire) || frames_->faulted()) {
            const char* why = write_fault_.load(std::memory_order_acquire) ? "writing the renderer's camera faulted" : "reading the frame's camera faulted";
            if (staged_) {
                reports.push_back({Report::Rejected, staged_->lease, staged_->revision, KILN_CAMERA_REASON_FRAME_FAULT, 0, KILN_CAMERA_MAY_HAVE_APPLIED, 0, why});
                staged_->stop.store(true, std::memory_order_release);
                retire(staged_);
                mail = true;
            }
            if (active_) {
                reports.push_back({Report::Ended, active_->lease, active_->revision, KILN_CAMERA_END_SAFETY_REJECTED, KILN_CAMERA_REASON_FRAME_FAULT, 0, 0, why});
                active_->stop.store(true, std::memory_order_release);
                retire(active_);
                mail = true;
            }
        }

        // a capability the request needs went (a sigdb row, or the sampler faulted: the follow profile): it ends at once
        const uint64_t have = caps();
        if (staged_) {
            const uint64_t need = required_caps(staged_->request.req);
            if ((have & need) != need) {
                const bool drawn = staged_->first_selection.load(std::memory_order_acquire) != 0;
                reports.push_back({Report::Rejected, staged_->lease, staged_->revision, KILN_CAMERA_REASON_CLIENT_CAPABILITY, 0,
                                   drawn ? static_cast<uint32_t>(KILN_CAMERA_MAY_HAVE_APPLIED) : 0u, 0, "a camera capability of this client went off"});
                staged_->stop.store(true, std::memory_order_release);
                retire(staged_);
                mail = true;
            }
        }
        if (active_) {
            const uint64_t need = required_caps(active_->request.req);
            if ((have & need) != need) {
                reports.push_back({Report::Ended, active_->lease, active_->revision, KILN_CAMERA_END_CAPABILITY_LOST, KILN_CAMERA_REASON_CLIENT_CAPABILITY, 0,
                                   frames_->published(), "a camera capability of this client went off"});
                active_->stop.store(true, std::memory_order_release);
                retire(active_);
                mail = true;
            }
        }

        if (staged_) {
            Plan& s = *staged_;
            const bool shown = s.first_selection.load(std::memory_order_acquire) != 0;
            uint32_t refusal = s.refusal.load(std::memory_order_acquire);
            if ((!shown || s.aims()) && !refusal && s.expired(now)) refusal = KILN_CAMERA_REASON_EXPIRED_UPDATE;
            if (s.follow() && !shown && !refusal) {
                // this Pre's sampler asked for the target and the client world does not have it: TargetUnavailable
                SampleSet set;
                const Sample* t = samples_->try_read(&set) ? set.find(s.request.req.profile.follow_entity) : nullptr;
                if (t && t->epoch == epoch && t->state == kSampleAbsent) refusal = KILN_CAMERA_REASON_TARGET_UNAVAILABLE;
            }
            const bool waiting = s.aims() && aim_gen_ == s.gen;
            if (!refusal && waiting && now - s.staged_ns > kFrameDeadlineNs && aim_->status(s.gen) == AimSink::Status::Pending)
                refusal = KILN_CAMERA_REASON_CLIENT_CAPABILITY;
            if (refusal || (!waiting && now - s.staged_ns > kFrameDeadlineNs)) {
                // refused by the render path, or no frame confirmed it in time; a frame may have shown it already
                reports.push_back({Report::Rejected, s.lease, s.revision, refusal ? refusal : static_cast<uint32_t>(KILN_CAMERA_REASON_NO_CAMERA_FRAME), 0,
                                   shown ? static_cast<uint32_t>(KILN_CAMERA_MAY_HAVE_APPLIED) : 0u, 0,
                                   refusal == KILN_CAMERA_REASON_CLIENT_CAPABILITY ? "no matching local input within 1 s" : refusal ? "" : "no camera frame confirmed it within 1 s"});
                s.stop.store(true, std::memory_order_release);
                retire(staged_);
                mail = true;
            }
        }

        if (active_) {
            Plan& a = *active_;
            const bool expired = a.expired(now);
            const uint64_t frame = frames_->published();
            bool over = true;
            if (a.released.load(std::memory_order_acquire) || (expired && a.release_ns.load(std::memory_order_acquire))) {
                reports.push_back({Report::Released, a.lease, a.revision, 0, 0, 0, frame, ""});  // End's blend out is done
            } else if (const uint32_t why = a.end_reason.load(std::memory_order_acquire)) {
                reports.push_back({Report::Ended, a.lease, a.revision, why, a.end_code.load(std::memory_order_acquire), 0, frame, ""});
            } else if (expired) {
                reports.push_back({Report::Ended, a.lease, a.revision, KILN_CAMERA_END_EXPIRED, 0, 0, frame, ""});
            } else {
                over = false;
            }
            if (over) {
                a.stop.store(true, std::memory_order_release);
                retire(active_);
                mail = true;
            }
        }

        // AimToo: the active plan's newest confirmed pose to the input, or the input back to the game
        if (aim_settle(now, reports)) mail = true;

        if (mail) publish_mail();
        // plans the render path has moved past
        const uint64_t adopted = adopted_gen_.load(std::memory_order_acquire);
        for (size_t i = graveyard_.size(); i-- > 0;)
            if (graveyard_[i].first <= adopted) graveyard_.erase(graveyard_.begin() + static_cast<std::ptrdiff_t>(i));
        // a renderer that has not taken 64 mailboxes (not drawing): the oldest go; should it still hold one, that plan is
        // freed when the render path lets go of it (the one case of a free there)
        while (graveyard_.size() > kGraveyardMax) graveyard_.erase(graveyard_.begin());

        const uint64_t c = caps();
        changed = c != reported_caps_;
        reported_caps_ = c;
    }
    flush(reports);
    return changed;
}

void LocalBackend::flush(std::vector<Report>& reports) {
    for (const Report& r : reports) {
        const char* text = r.text.empty() ? nullptr : r.text.c_str();
        switch (r.kind) {
        case Report::Committed: core_->committed(r.lease, r.revision, r.frame); break;
        case Report::Rejected: core_->rejected(r.lease, r.revision, r.code, r.flags, text); break;
        case Report::Ended: core_->ended(r.lease, r.revision, r.code, r.reason, r.frame, text); break;
        case Report::Released: core_->released(r.lease, r.frame); break;
        }
    }
}

// ---- AimToo (client side, the backend's lock held) -----------------------------------------------------------------------------

bool LocalBackend::aim_fresh(const Plan& p, int64_t now) const {
    return aim_pose_.pose && aim_pose_.gen == p.gen && aim_pose_.frame == frames_->published() &&
           now >= aim_pose_.captured_ns && now - aim_pose_.captured_ns < kSnapshotValidNs;
}

bool LocalBackend::aim_publish(const Plan& p) {
    if (!aim_ || !p.live() || p.epoch != frames_->epoch() || world_->local_player() != p.request.req.player_entity) return false;
    const int64_t until = aim_deadline(p);
    if (aim_gen_ == p.gen && aim_sent_frame_ == aim_pose_.frame && aim_sent_until_ == until) return true;
    if (!aim_->publish(p.epoch, p.gen, aim_pose_.position, aim_pose_.rotation, until)) return false;
    aim_gen_ = p.gen;
    aim_sent_frame_ = aim_pose_.frame;
    aim_sent_until_ = until;
    ++c_aim_published_;
    return true;
}

bool LocalBackend::aim_settle(int64_t now, std::vector<Report>& reports) {
    bool changed = false;
    if (staged_ && staged_->aims() && staged_->update && !active_) {
        // The holder ended while its update waited for input. Core::finish_holder cancels the update on flush.
        staged_->stop.store(true, std::memory_order_release);
        retire(staged_);
        aim_clear();
        return true;
    }
    const auto status = aim_gen_ ? aim_->status(aim_gen_) : AimSink::Status::Pending;
    const auto failed = [&](const Plan& p) {
        return (aim_gen_ == p.gen && status == AimSink::Status::Failed) || world_->local_player() != p.request.req.player_entity;
    };
    // An unconfirmed candidate may draw and feed input, but cannot displace a holder until its own writer step
    // reaches the message. Check the receipt before replacing the frame number with a newer publication.
    if (staged_ && staged_->aims() && staged_->live()) {
        Plan& s = *staged_;
        if (aim_gen_ == s.gen && status == AimSink::Status::Confirmed && !failed(s)) {
            reports.push_back({Report::Committed, s.lease, s.revision, 0, 0, 0, aim_sent_frame_, ""});
            if (active_) {
                active_->stop.store(true, std::memory_order_release);
                retire(active_);
            }
            active_ = std::move(staged_);
            changed = true;
        } else if (failed(s) || (aim_fresh(s, now) && !aim_publish(s))) {
            reports.push_back({Report::Rejected, s.lease, s.revision, KILN_CAMERA_REASON_CLIENT_CAPABILITY, 0,
                               s.first_selection.load() ? static_cast<uint32_t>(KILN_CAMERA_MAY_HAVE_APPLIED) : 0u, 0,
                               "the player's input did not take the camera that was shown"});
            s.stop.store(true, std::memory_order_release);
            retire(staged_);
            changed = true;
        } else if (aim_gen_ == s.gen) {
            if (aim_pose_.frame != frames_->published()) aim_clear();
            return false;
        }
    }

    const bool aims = active_ && active_->aims() && active_->live();
    if (aims && (failed(*active_) || (aim_fresh(*active_, now) && !aim_publish(*active_)))) {
        reports.push_back({Report::Ended, active_->lease, active_->revision, KILN_CAMERA_END_CAPABILITY_LOST, KILN_CAMERA_REASON_CLIENT_CAPABILITY, 0,
                           frames_->published(), "the local input stopped carrying the shown camera"});
        active_->stop.store(true, std::memory_order_release);
        retire(active_);
        aim_clear();
        return true;
    }
    if (!aims || aim_gen_ != active_->gen || aim_pose_.frame != frames_->published() || aim_pose_.gen != active_->gen) aim_clear();
    return changed;
}

int64_t LocalBackend::aim_deadline(const Plan& p) const {
    int64_t until = std::min(aim_pose_.captured_ns + kSnapshotValidNs, p.expires_at());
    if (&p == staged_.get()) {
        // The writer runs before Pre can reject a timed-out candidate or cancel an expired holder's update.
        until = std::min(until, p.staged_ns + kFrameDeadlineNs);
        if (p.update && active_) until = std::min(until, active_->expires_at());
    }
    return until;
}

void LocalBackend::aim_clear() {
    if (!aim_gen_) return;
    if (aim_) aim_->clear(aim_gen_);
    aim_gen_ = 0;
    aim_sent_frame_ = 0;
    aim_sent_until_ = 0;
    ++c_aim_cleared_;
}

uint32_t LocalBackend::targets(uint32_t* out, uint32_t max) const {
    std::lock_guard<std::mutex> lock(m_);
    uint32_t n = 0;
    const uint32_t epoch = frames_->epoch();
    const int64_t now = clock_->now_ns();
    for (const std::shared_ptr<Plan>* p : {&active_, &staged_}) {
        if (!*p || n >= max) continue;
        const uint32_t follow = (*p)->sample_target(epoch, now);
        if (follow && (*p)->request.req.profile.follow_entity) out[n++] = follow;
    }
    return n;
}

LocalBackend::Counters LocalBackend::counters() const {
    std::lock_guard<std::mutex> lock(m_);
    return Counters{c_frames_.load(), c_pose_.load(), c_fov_.load(), c_faults_.load(), c_aim_published_, c_aim_cleared_};
}

uint32_t LocalBackend::plans_held() const {
    std::lock_guard<std::mutex> lock(m_);
    return (active_ ? 1u : 0u) + (staged_ ? 1u : 0u) + static_cast<uint32_t>(graveyard_.size());
}

// ---- the render path ----------------------------------------------------------------------------------------------------------

// What the renderer may be given. Only guards that protect the game: a lens the projection can take (0.01 rad from 0
// and from pi: tan(fov/2) finite and not zero, the same check the snapshot makes of the game's own view), a finite
// position inside the world bound (metres_to_fixed: the engine's 32.32 metres, and grids and floats that stay sane
// within +-1,000,000 m) and a unit rotation. No distance from the player: a far camera is the mod's choice.
bool LocalBackend::safe(const Output& o) {
    if (o.fov && !lens_ok(o.view.fov)) return false;
    if (!o.pose) return true;
    Quat q = o.view.rotation;
    return finite(o.view.position) && engine_unit(&q) && in_world(o.view.position);
}

LocalBackend::Eval LocalBackend::evaluate(Plan& p, Run& run, const View& natural, bool natural_had_override, const SampleSet& samples, int64_t now,
                                          Output* out, uint32_t* code, uint32_t* end_reason) {
    const KilnCameraRequest& q = p.request.req;
    const bool shown = p.first_ns.load(std::memory_order_acquire) != 0;
    // the view of the last frame, moved on to this one with the target it was drawn for
    const auto last_view = [&](const View& drawn) {
        View v = drawn;
        Hold h = last_hold_;
        carry(&v, &h, usable_sample(h.entity ? samples.find(h.entity) : nullptr, p.epoch, now));
        return v;
    };
    Run r = run;
    const bool first = r.gen != p.gen;
    if (first) {
        // its first frame: blend in from what was on screen (the natural view on a fresh apply)
        r = Run{};
        r.gen = p.gen;
        r.lease = p.lease;
        r.follow = p.follow();
        r.mode = q.profile.rotation_mode;
        r.commit_ns = now;
        r.from = !natural_had_override ? natural : r.follow ? last_view(last_out_) : last_out_;
        r.from_aim = !natural_had_override ? natural : r.follow ? last_view(last_aim_) : last_aim_;
        r.from_held = natural_had_override ? last_held_ : 0;
        r.from_opened = natural_had_override && last_opened_;
        // a Preserve update of the same lease with the same target and rotation mode keeps the heading it had
        if (p.update && !p.restart && run_active_.lease == p.lease && run_active_.follow == r.follow && run_active_.mode == r.mode) r.heading = run_active_.heading;
    }
    int64_t t0 = p.first_ns.load(std::memory_order_acquire);
    if (!t0) t0 = p.restart || !p.t0_ns ? now : p.t0_ns;
    const double elapsed = static_cast<double>(now - t0) / 1e6;

    bool kicked = false;
    const Vec3 kick = r_kicks_.offset(p.lease, now, &kicked);
    out->kick = {};
    out->pose = p.pose() || kicked;  // a lens alone moves nothing but then
    // one that would leave the world is not shown: never the reason why a lease ends
    const auto pushed = [&](View v) {
        const Vec3 to = v.position + rotate(v.rotation, kick);
        if (kicked && in_world(to)) v.position = to, out->kick = kick;
        return v;
    };
    if (!p.pose()) {
        r.from.position = r.from_aim.position = natural.position;
        r.from.rotation = r.from_aim.rotation = natural.rotation;
    }
    // a view that opened with the speed blends back to the game's own lens too, not only its place
    const bool closes = r.from_opened && now - r.commit_ns < static_cast<int64_t>(q.blend_in_ms) * 1'000'000;
    out->opened = (p.opens() || closes) && (r_caps_ & KILN_CAMERA_CAP_LOCAL_FOV);
    out->fov = p.lens() || out->opened;
    out->hold = {};
    out->closer = {};
    out->motion = {};
    out->held = 0;
    const int64_t release = p.release_ns.load(std::memory_order_acquire);
    // an expired lease is skipped before anything else: the stock view wins and the client Pre reports it
    if (!release && elapsed >= q.duration_ms) return Eval::Nothing;
    if (release) {
        // End: the last shown view out to the fresh natural one; no new synthetic motion
        bool began = false;
        if (!r.releasing) {
            r.releasing = true;
            r.release_start_ns = now;
            r.release_from = natural_had_override ? last_view(last_out_) : natural;
            r.release_from_aim = natural_had_override ? last_view(last_aim_) : natural;
            r.release_held = natural_had_override ? last_held_ : 0;
            r.release_opened = natural_had_override && last_opened_;
            began = true;
        }
        // the lens too goes all the way with this blend, whatever is left of the one before
        if (r.release_opened && (r_caps_ & KILN_CAMERA_CAP_LOCAL_FOV)) out->opened = out->fov = true;
        if (r.follow && !p.adrift.load(std::memory_order_acquire)) {
            const Sample* t = usable_sample(samples.find(q.profile.follow_entity), p.epoch, now);
            if (t && !r.release_hold.entity) r.release_hold = hold_on(*t);
            carry_both(&r.release_from, &r.release_from_aim, &r.release_hold, t);
            if (t) {
                out->hold = r.release_hold;
                out->motion = motion_.follow(q, *t, natural_had_override, now);
                out->closer = closer_.turn(q, t->entity, sample_position(*t), nullptr, nullptr, {}, natural_had_override, now);
            } else {
                // gone: the view it leaves stays where it is, as near as rock held it in the last frame
                p.adrift.store(true, std::memory_order_release);
                if (!began) {
                    r.release_from.position = r.release_left, r.release_from_aim.position = r.release_left_aim;
                    r.release_held += r.release_left_held, r.release_moved = {};
                }
            }
        }
        const double w = q.blend_out_ms ? smoothstep(static_cast<double>(now - r.release_start_ns) / 1e6 / q.blend_out_ms) : 1.0;
        if (w >= 1.0) {
            p.released.store(true, std::memory_order_release);
            run = r;
            return Eval::Nothing;
        }
        // the view it leaves moves with its target: it stays clear of rock on the way too (the game's own does by itself)
        View left = r.release_from, left_aim = r.release_from_aim;
        if (!p.pose()) {
            const View at = pushed(natural);
            left.position = at.position, left.rotation = at.rotation;
            left_aim.position = natural.position, left_aim.rotation = natural.rotation;
        }
        // and moves with its turning point when that meets rock on the way
        if (out->closer.on && began) r.release_shift = out->closer.state.shift;
        if (out->closer.on) r.release_moved = out->closer.state.shift - r.release_shift;
        const Vec3 way = left.position;
        left.position = closer_.keep(&out->closer, way + r.release_moved, began);
        left_aim.position = left_aim.position + (left.position - way);
        r.release_left = left.position, r.release_left_aim = left_aim.position, r.release_left_held = out->closer.state.held;
        out->view = mix(left, natural, w);
        out->aim = mix(left_aim, natural, w);
        out->held = (r.release_held + out->closer.state.held) * (1 - w);
    } else {
        View a = natural;
        if (q.parts & KILN_CAMERA_PATH) {
            const PathPoint pp = path_at(p.request.keys.data(), static_cast<uint32_t>(p.request.keys.size()), elapsed);
            a.position = pp.position;
            a.rotation = pp.rotation;
            if (q.lens_source == KILN_CAMERA_LENS_KEYS) a.fov = radians(pp.fov_degrees);
        }
        View still = a;  // what the player aims by: `a` without the lean, the tremble and a push
        if (p.follow()) {
            // the target's copy from the newest client Pre or render-path refresh, never older than 250 ms (the one
            // position that depends on a sample: a stale copy would freeze the view on a target that moves on)
            const Sample* t = samples.find(q.profile.follow_entity);
            if (!usable_sample(t, p.epoch, now)) {
                if (!shown) return Eval::Nothing;  // not yet: the client Pre refuses a target that is not there
                const bool gone = t && t->state == kSampleAbsent && t->epoch == p.epoch;
                *end_reason = gone ? KILN_CAMERA_END_TARGET_LOST : KILN_CAMERA_END_SAFETY_REJECTED;
                *code = gone ? KILN_CAMERA_REASON_TARGET_UNAVAILABLE : KILN_CAMERA_REASON_NONE;
                return Eval::Ended;
            }
            const Vec3 pt = sample_position(*t);
            const Quat qt{t->rotation[0], t->rotation[1], t->rotation[2], t->rotation[3]};
            // what its movement adds: distance, and the turning point ahead of it (the lens below)
            out->motion = motion_.follow(q, *t, natural_had_override, now);
            KilnCameraProfile profile = q.profile;
            profile.distance = static_cast<float>(std::max(0.0, profile.distance + out->motion.metres));
            if (profile_view(profile, pt, qt, natural.rotation, &r.heading, &a.position, &a.rotation) != ProfileResult::Ok) {
                *code = KILN_CAMERA_REASON_TARGET_UNAVAILABLE;  // straight up or down, and no heading yet
                return Eval::Refused;
            }
            // out of rock: first the point the camera turns around, and the camera with it
            const Vec3 pivot = a.position + rotate(a.rotation, {0, 0, 1}) * static_cast<double>(profile.distance);
            out->closer = closer_.turn(q, t->entity, pt, &pivot, &a.position, out->motion.lead, natural_had_override, now);
            if (first) r.opens = q.blend_in_ms && out->closer.fresh;
            a.position = a.position + out->motion.lead + out->closer.state.shift;
            still = a;
            // it leans and trembles about where it is; where it looks stays (after the pivot above, which reads its rotation)
            a.rotation = leaned(a.rotation, &out->motion);
            a.position = a.position + rotate(a.rotation, tremble_offset(out->motion));
            if (!r.from_hold.entity) r.from_hold = hold_on(*t);
            carry_both(&r.from, &r.from_aim, &r.from_hold, t);
            out->hold = r.from_hold;
        }
        if (q.parts & KILN_CAMERA_SHAKE) {
            // after the path, the profile or the game's pose; Q stays
            const Vec3 shake = shake_offset(q.shake, elapsed, q.duration_ms);
            a.position = a.position + rotate(a.rotation, shake);
            still.position = still.position + rotate(still.rotation, shake);
        }
        a = pushed(a);
        if (q.lens_source == KILN_CAMERA_LENS_CONSTANT) a.fov = radians(q.fov_y_degrees);
        if (p.opens()) a.fov = std::clamp(a.fov + radians(out->motion.degrees), radians(1), radians(179));
        const double in_w = blend_in_weight(static_cast<double>(now - r.commit_ns) / 1e6, q.blend_in_ms);
        const double out_w = blend_out_weight(elapsed, q.duration_ms, q.blend_out_ms);
        View in = mix(r.from, a, in_w), aim = mix(r.from_aim, still, in_w);
        // then the way from there to the camera. The game's own view keeps clear by itself.
        const bool opens = r.opens && now - r.commit_ns < static_cast<int64_t>(q.closer.in_ms) * 1'000'000;
        const Vec3 way = in.position;
        in.position = closer_.keep(&out->closer, way, first && q.blend_in_ms, opens);
        aim.position = aim.position + (in.position - way);
        out->view = mix(in, natural, out_w);
        out->aim = mix(aim, natural, out_w);
        out->held = (r.from_held * (1 - in_w) + out->closer.state.held) * (1 - out_w);
    }
    if (!out->pose) {
        out->view.position = natural.position, out->view.rotation = natural.rotation;
        out->aim = out->view;
    }
    if (!out->fov) out->view.fov = natural.fov;

    if (!safe(*out)) {
        *code = KILN_CAMERA_REASON_BOUNDS;
        if (!shown) return Eval::Refused;  // a bad request leaves the previous one as it is
        *end_reason = KILN_CAMERA_END_SAFETY_REJECTED;
        return Eval::Ended;
    }
    run = r;
    return Eval::Write;
}

void LocalBackend::on_select(const Renderer& r, uint64_t selection, float* fov) {
    c_frames_.fetch_add(1, std::memory_order_relaxed);
    const uint32_t epoch = frames_->epoch();
    // There may be no stock frame between worlds. Never blend from a view drawn in another world.
    if (epoch != last_epoch_) {
        last_epoch_ = epoch;
        last_overridden_ = false;
    }
    // the mailbox, tried once: a busy one keeps last frame's plans
    if (mail_m_.try_lock()) {
        if (mail_gen_ != r_gen_) {
            std::shared_ptr<Plan> a = mail_active_, s = mail_staged_;
            r_kicks_ = mail_kicks_;
            const uint64_t g = mail_gen_;
            mail_m_.unlock();
            r_active_.swap(a);
            r_staged_.swap(s);
            a.reset();  // the client side still holds them (graveyard) until it sees adopted_gen_
            s.reset();
            r_gen_ = g;
            if (r_active_ && run_staged_.gen == r_active_->gen) run_active_ = run_staged_;  // the staged plan was confirmed
            else if (!r_active_ || run_active_.gen != r_active_->gen) run_active_ = Run{};
            if (!r_staged_ || run_staged_.gen != r_staged_->gen) run_staged_ = Run{};
            adopted_gen_.store(g, std::memory_order_release);
        } else {
            mail_m_.unlock();
        }
    }
    const RenderLayout& l = r.layout();
    uint8_t raw[kPoseBytes] = {};
    bool fault = false;
    if (!r.read(l.pose, raw, kPoseValueBytes, &fault)) {
        if (fault) write_fault_.store(true, std::memory_order_release), c_faults_.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    EnginePose np;
    std::memcpy(&np, raw, sizeof np);
    View natural;
    natural.position = {fixed_to_metres(np.position[0]), fixed_to_metres(np.position[1]), fixed_to_metres(np.position[2])};
    natural.rotation = {np.rotation[0], np.rotation[1], np.rotation[2], np.rotation[3]};
    natural.fov = *fov;
    Frames::Expected none;
    if (!lens_ok(natural.fov) || !scale_ok(np.scale) || !engine_unit(&natural.rotation)) {
        // the game's own view is one v1 does not take: the game is left alone (NO_CAMERA_FRAME by the deadline)
        frames_->expect(selection, none);
        last_overridden_ = false;
        return;
    }

    const bool can_write = !write_fault_.load(std::memory_order_acquire) && !frames_->faulted();
    uint64_t live_caps = 0;
    bool refreshed = false;
    // Refresh active/staged follow targets right before evaluating and taking `now` (so `now >= t->ns` holds on a
    // monotonic clock). Zero locks, zero ECS calls, and zero SampleBoard writes when no follow profile is live.
    if (can_write && epoch && (r_staged_ || r_active_)) {
        live_caps = caps();
        if (refresh_ && (live_caps & KILN_CAMERA_CAP_LOCAL_PROFILE)) {
            uint32_t targets[kSampleSlots];
            uint32_t n = 0;
            bool want_player = false;
            const int64_t check_now = clock_->now_ns();
            for (const std::shared_ptr<Plan>* pp : {&r_staged_, &r_active_}) {
                if (!*pp) continue;
                const Plan& p = **pp;
                const uint32_t follow = p.sample_target(epoch, check_now);
                if (!follow) continue;
                // Only zero means "whoever is local now". An explicit ID stays pinned across a local player change.
                if (!p.request.req.profile.follow_entity) {
                    want_player = true;
                } else if (n < kSampleSlots - 1) {
                    bool seen = false;
                    for (uint32_t i = 0; i < n; ++i) seen = seen || targets[i] == follow;
                    if (!seen) targets[n++] = follow;
                }
            }
            if (want_player || n > 0) {
                SampleSet fresh{};
                refreshed = refresh_(epoch, want_player, targets, n, &fresh, refresh_user_);
                if (frames_->epoch() != epoch) {
                    frames_->expect(selection, none);
                    last_out_ = natural;
                    last_overridden_ = false;
                    return;
                }
                live_caps = caps();
                if (refreshed && (live_caps & KILN_CAMERA_CAP_LOCAL_PROFILE)) {
                    fill_invalid_poses(fresh, *samples_, epoch);
                    r_samples_ = fresh;
                }
            }
        }
    }
    if (!refreshed) {
        SampleSet fresh;
        if (samples_->try_read(&fresh)) r_samples_ = fresh;
    }

    const int64_t now = clock_->now_ns();
    // If KILN_CAMERA_CAP_LOCAL_PROFILE went off (e.g. a render-path sampler fault before Pre), do not evaluate a
    // follow profile against an older SampleBoard copy or stamp a spurious SafetyRejected; leave stock view until Pre
    // ends the lease CapabilityLost. An End blend-out reads no sample and continues cleanly.
    const auto cap_ready = [&](const Plan& p) {
        return !p.follow() || p.release_ns.load(std::memory_order_acquire) != 0 || (live_caps & KILN_CAMERA_CAP_LOCAL_PROFILE) != 0;
    };
    const auto stays_clear = [&](const std::shared_ptr<Plan>& p) {
        return p && p->request.req.profile.collision_policy == KILN_CAMERA_COLLISION_CLOSER && p->usable(epoch);
    };
    closer_.begin(can_write && (live_caps & KILN_CAMERA_CAP_LOCAL_CLOSER) && (stays_clear(r_staged_) || stays_clear(r_active_)), epoch, now);
    r_caps_ = live_caps;
    Output out;
    Plan* shown = nullptr;
    if (can_write) {
        uint32_t code = 0, end = 0;
        // the staged revision first: it replaces the live one from the frame it can be shown
        if (r_staged_ && r_staged_->usable(epoch) && cap_ready(*r_staged_)) {
            switch (evaluate(*r_staged_, run_staged_, natural, last_overridden_, r_samples_, now, &out, &code, &end)) {
            case Eval::Write: shown = r_staged_.get(); break;
            case Eval::Refused:
            case Eval::Ended:
                if (r_staged_->first_ns.load(std::memory_order_acquire)) {
                    // it was drawn, and a frame may have confirmed it already: should the client Pre commit it, it ends at
                    // once with this reason (it must not hold the camera on without being drawn)
                    r_staged_->end_code.store(code, std::memory_order_release);
                    r_staged_->end_reason.store(end ? end : static_cast<uint32_t>(KILN_CAMERA_END_SAFETY_REJECTED), std::memory_order_release);
                }
                r_staged_->refusal.store(code ? code : static_cast<uint32_t>(KILN_CAMERA_REASON_NO_CAMERA_FRAME), std::memory_order_release);
                break;
            case Eval::Nothing: break;
            }
        }
        if (!shown && r_active_ && r_active_->usable(epoch) && cap_ready(*r_active_)) {
            code = end = 0;
            switch (evaluate(*r_active_, run_active_, natural, last_overridden_, r_samples_, now, &out, &code, &end)) {
            case Eval::Write: shown = r_active_.get(); break;
            case Eval::Refused:  // (a heading camera without a heading: not reached while its memory is kept)
            case Eval::Ended:
                r_active_->end_code.store(code, std::memory_order_release);
                r_active_->end_reason.store(end ? end : static_cast<uint32_t>(KILN_CAMERA_END_SAFETY_REJECTED), std::memory_order_release);
                break;
            case Eval::Nothing: break;
            }
        }
    }
    if (!shown) {
        frames_->expect(selection, none);
        last_out_ = natural;
        last_overridden_ = false;
        return;
    }
    if (before_commit_) before_commit_(before_commit_user_);
    // 4.2: the epoch (and the owner) again immediately before a write: a world stop or a retirement on another thread
    // since the plan was picked writes nothing of the dead world or the retired owner
    const auto still_live = [&] {
        return frames_->epoch() == shown->epoch && !shown->stop.load(std::memory_order_acquire) &&
               (!shown->alive || shown->alive->load(std::memory_order_acquire));
    };
    // A refusal and the first AimToo write can race. Claim it before touching the renderer.
    // If the refusal won, leave stock. If this write won, the refusal must report uncertainty.
    if (!still_live() || (shown->request.first_write && !shown->first_ns.load(std::memory_order_acquire) &&
                          shown->request.first_write->exchange(true, std::memory_order_acq_rel))) {
        frames_->expect(selection, none);
        last_out_ = natural;
        last_overridden_ = false;
        return;
    }

    Frames::Expected ex;
    ex.gen = shown->gen;
    ex.held = static_cast<float>(out.held);
    ex.target_speed = static_cast<float>(length(out.motion.velocity));
    ex.target_turn = static_cast<float>(out.motion.turn);
    ex.tilt = static_cast<float>(out.motion.tilt);
    ex.kick[0] = static_cast<float>(out.kick.x), ex.kick[1] = static_cast<float>(out.kick.y), ex.kick[2] = static_cast<float>(out.kick.z);
    if (out.pose) {
        EnginePose w = np;  // the scale and what follows the 52 value bytes stay the game's
        Quat q = out.view.rotation;
        // safe() accepted exactly these values, so none of these can fail; checked anyway rather than assumed
        if (!engine_unit(&q) || !metres_to_fixed(out.view.position.x, &w.position[0]) || !metres_to_fixed(out.view.position.y, &w.position[1]) ||
            !metres_to_fixed(out.view.position.z, &w.position[2])) {
            frames_->expect(selection, none);
            last_out_ = natural;
            last_overridden_ = false;
            return;
        }
        w.rotation[0] = static_cast<float>(q.x), w.rotation[1] = static_cast<float>(q.y), w.rotation[2] = static_cast<float>(q.z),
        w.rotation[3] = static_cast<float>(q.w);
        uint8_t bytes[kPoseBytes];
        std::memcpy(bytes, &w, sizeof w);
        if (!r.write(l.pose, bytes, kPoseValueBytes, &fault)) {
            // nothing was written, or a part of it: the next stock extraction puts the game's view back
            write_fault_.store(true, std::memory_order_release);
            c_faults_.fetch_add(1, std::memory_order_relaxed);
            frames_->expect(selection, none);
            last_overridden_ = false;
            return;
        }
        c_pose_.fetch_add(1, std::memory_order_relaxed);
        ex.wrote |= Frames::kWrotePose;
        for (int i = 0; i < 3; ++i) ex.position[i] = w.position[i];
        for (int i = 0; i < 4; ++i) ex.rotation[i] = w.rotation[i];
        Quat aim = out.aim.rotation;
        if (sways(out.view, out.aim) && engine_unit(&aim) && metres_to_fixed(out.aim.position.x, &ex.aim_position[0]) &&
            metres_to_fixed(out.aim.position.y, &ex.aim_position[1]) && metres_to_fixed(out.aim.position.z, &ex.aim_position[2])) {
            ex.sways = 1;
            ex.aim_rotation[0] = static_cast<float>(aim.x), ex.aim_rotation[1] = static_cast<float>(aim.y);
            ex.aim_rotation[2] = static_cast<float>(aim.z), ex.aim_rotation[3] = static_cast<float>(aim.w);
        }
    }
    const auto& req = shown->request.req;
    if ((req.parts & KILN_CAMERA_CLIP) && (ex.wrote || still_live())) {
        ex.clip[0] = req.near_plane;
        ex.clip[1] = req.far_plane;
        if (!r.read(l.sel_near, ex.original_clip, sizeof ex.clip, &fault) ||
            (std::memcmp(ex.clip, ex.original_clip, sizeof ex.clip) && !r.write(l.sel_near, ex.clip, sizeof ex.clip, &fault))) {
            write_fault_.store(true, std::memory_order_release);
            c_faults_.fetch_add(1, std::memory_order_relaxed);
            frames_->expect(selection, none);
            last_overridden_ = false;
            return;
        }
        ex.wrote |= Frames::kWroteClip;
    }
    if (out.fov && (ex.wrote || still_live())) {  // after a pose write the frame is committed to: the lens goes with it
        *fov = static_cast<float>(out.view.fov);  // the original instruction stores it
        c_fov_.fetch_add(1, std::memory_order_relaxed);
        ex.wrote |= Frames::kWroteFov;
        ex.fov = *fov;
    }
    if (!shown->first_ns.load(std::memory_order_acquire)) {
        shown->first_ns.store(shown->restart || !shown->t0_ns ? now : shown->t0_ns, std::memory_order_release);
        shown->first_selection.store(selection, std::memory_order_release);
    }
    if ((req.parts & (KILN_CAMERA_CUT_ABOVE | KILN_CAMERA_DETAIL_CENTRE)) && !shown->release_ns.load()) {
        ex.wrote |= Frames::kWroteLevel;
        auto& l = ex.level;
        l.lease = shown->lease;
        l.detail = (req.parts & KILN_CAMERA_DETAIL_CENTRE) != 0;
        // A level cut retains its original float reference height. On a ramp
        // use the actual floor point, or the cut's own anchor without a centre.
        const bool leaning = req.cut_rise_x || req.cut_rise_z;
        const double floor = leaning ? req.detail_centre[1] : double(float(req.detail_centre[1]));
        l.cut = {bool(req.parts & KILN_CAMERA_CUT_ABOVE), req.cut_above, l.detail ? floor : req.cut_above,
                 req.cut_point_x, req.cut_point_z, req.cut_rise_x, req.cut_rise_z,
                 l.detail ? req.detail_centre[0] : req.cut_point_x, l.detail ? req.detail_centre[2] : req.cut_point_z};
        l.radius = req.detail_radius;
        if (l.detail) {
            // The mesher's own focus can be the eye on this frame. Prefer the player's
            // existing Pre sample to recognise an eye directly over a distant room.
            const Sample* player = usable_sample(r_samples_.find(req.player_entity), epoch, now);
            if (player) l.player_distance2 = 0;
            for (int i = 0; i < 3; ++i) {
                metres_to_fixed(req.detail_centre[i], &l.centre[i]);  // validated on admission
                if (player) {
                    const double delta = req.detail_centre[i] - player->position[i];
                    l.player_distance2 += delta * delta;
                }
            }
        }
    }
    frames_->expect(selection, ex);
    if ((ex.wrote & Frames::kWroteLevel) && (!still_live() || shown->release_ns.load())) frames_->withdraw_level(shown->gen);
    last_out_ = out.view;
    last_aim_ = out.aim;
    last_hold_ = out.hold;
    last_held_ = out.held;
    last_opened_ = out.opened;
    last_overridden_ = true;
    closer_.shown(out.closer);
    motion_.shown(out.motion);
}

}  // namespace kcam
