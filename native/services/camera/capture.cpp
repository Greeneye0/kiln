// SPDX-License-Identifier: MIT
// gate: binder localCamera (the game client's camera as it was drawn and kiln.camera's local render transaction: the
// client-owned kind localCamera's views and its LOCAL_VISUAL leases, schema/registry/localCamera.json; DESIGN 8.1 G15)
// kiln.camera's final camera snapshot: snapshot.h says what it is and which thread may do what.
#include "snapshot.h"

#include <cmath>

#include "cam_math.h"

namespace kcam {

namespace {

constexpr int64_t kMaxOffset = int64_t(1) << 26;  // the renderer's fields are a few MiB in; anything past 64 MiB is wrong

bool inside(uint64_t offset, size_t n, uint64_t start, uint64_t len) {
    return offset >= start && n <= len && offset - start <= len - n;
}

// The lens and the planes v1 accepts of a stock frame (chapter 03, 4.4).
bool lens_ok(float fov, float aspect, float near_plane, float far_plane) {
    return std::isfinite(fov) && std::isfinite(aspect) && std::isfinite(near_plane) && std::isfinite(far_plane) && fov >= 0.01f &&
           fov <= static_cast<float>(3.14159265358979323846 - 0.01) && aspect >= 0.05f && aspect <= 20.0f && near_plane > 0.0f && far_plane > near_plane;
}

bool scale_ok(const float s[3]) {
    for (int i = 0; i < 3; ++i)
        if (!std::isfinite(s[i]) || std::fabs(s[i] - 1.0f) > 0.0001f) return false;
    return true;
}

}  // namespace

// ---- the layout ---------------------------------------------------------------------------------------------------------

bool RenderLayout::make(const std::function<bool(const char*, int64_t*)>& constant, RenderLayout* out, std::string* why) {
    struct Want {
        const char* name;
        int64_t value;
    } w[] = {{"camera/render.client_world", 0}, {"camera/render.pose_start", 0}, {"camera/render.pose_block1", 0}, {"camera/render.pose_block2", 0},
             {"camera/render.pose_tail", 0},    {"camera/render.near", 0},       {"camera/render.far", 0},         {"camera/render.selected_fov", 0},
             {"camera/render.proj_aspect", 0},  {"camera/render.proj_near", 0},  {"camera/render.proj_far", 0},    {"camera/render.proj_fov", 0}};
    for (Want& x : w) {
        if (!constant(x.name, &x.value)) return *why = std::string(x.name) + " is not resolved", false;
        if (x.value <= 0 || x.value >= kMaxOffset) return *why = std::string(x.name) + " is out of range", false;
    }
    const int64_t pose = w[1].value, near_plane = w[5].value, aspect = w[8].value;
    // the selected pose's three 16-byte stores and its tail, then near, far and field of view; the projection
    // descriptor's aspect, near, far and field of view in a row (2.10a)
    const bool pose_ok = w[2].value == pose + 16 && w[3].value == pose + 32 && w[4].value == pose + 48;
    const bool lens = near_plane == pose + kPoseBytes && w[6].value == near_plane + 4 && w[7].value == near_plane + 8;
    const bool proj = w[9].value == aspect + 4 && w[10].value == aspect + 8 && w[11].value == aspect + 12;
    if (!pose_ok) return *why = "the selected pose's stores are not 16 bytes apart", false;
    if (!lens) return *why = "the selected near, far and field of view do not follow the pose", false;
    if (!proj) return *why = "the projection descriptor's fields are not in a row", false;
    if (w[0].value + 8 > pose || pose + kPoseBytes + 12 > aspect - 4)
        return *why = "the client-world field, the selected pose and the projection descriptor overlap", false;
    out->client_world = static_cast<uint32_t>(w[0].value);
    out->pose = static_cast<uint32_t>(pose);
    out->sel_near = static_cast<uint32_t>(near_plane);
    out->proj_aspect = static_cast<uint32_t>(aspect);
    return true;
}

bool RenderLayout::readable(uint64_t offset, size_t n) const {
    if (!pose || !n) return false;
    return inside(offset, n, client_world, 8) || inside(offset, n, pose, kPoseBytes) || inside(offset, n, sel_near, 12) ||
           inside(offset, n, proj_aspect - 4u, 20);
}

bool RenderLayout::writable(uint64_t offset, size_t n) const {
    return pose && n && (inside(offset, n, pose, kPoseValueBytes) || (offset == sel_near && n == 8));
}

bool Renderer::read(uint32_t offset, void* dst, size_t n, bool* fault) const {
    if (!layout_.readable(offset, n)) return false;
    if (mem_.copy_in(base_ + offset, dst, n)) return true;
    *fault = true;
    return false;
}

bool Renderer::write(uint32_t offset, const void* src, size_t n, bool* fault) const {
    if (!layout_.writable(offset, n)) return false;
    if (mem_.copy_out(base_ + offset, src, n)) return true;
    *fault = true;
    return false;
}

// ---- the store --------------------------------------------------------------------------------------------------------

void SnapshotStore::publish(const Snapshot& s) {
    uint64_t w[kWords];
    std::memcpy(w, &s, sizeof w);
    seq_.fetch_add(1, std::memory_order_acq_rel);  // odd: a reader from here on is told "busy"
    for (size_t i = 0; i < kWords; ++i) words_[i].store(w[i], std::memory_order_relaxed);
    seq_.fetch_add(1, std::memory_order_release);
}

bool SnapshotStore::try_read(Snapshot* out) const {
    const uint64_t before = seq_.load(std::memory_order_acquire);
    if (before & 1) return false;
    uint64_t w[kWords];
    for (size_t i = 0; i < kWords; ++i) w[i] = words_[i].load(std::memory_order_relaxed);
    std::atomic_thread_fence(std::memory_order_acquire);
    if (seq_.load(std::memory_order_relaxed) != before) return false;
    std::memcpy(out, w, sizeof w);
    return true;
}

// ---- lifecycle ----------------------------------------------------------------------------------------------------------

void Frames::world_started(uint32_t epoch, uint64_t world_id) {
    world_id_.store(world_id, std::memory_order_release);
    faulted_.store(false, std::memory_order_release);
    epoch_.store(epoch, std::memory_order_release);
}

void Frames::world_stopping() {
    epoch_.store(0, std::memory_order_release);  // first: no hook takes the world for live after this
    level_gen_.store(0);
    world_id_.store(0, std::memory_order_release);
}

// ---- the hooks ----------------------------------------------------------------------------------------------------------

void Frames::put_pending(const Pending& p) {
    uint64_t w[sizeof(Pending) / 8];
    const size_t bytes = (p.expected.wrote & kWroteLevel) ? sizeof p : kPrefix;
    std::memcpy(w, &p, bytes);
    pend_seq_.fetch_add(1, std::memory_order_acq_rel);
    for (size_t i = 0; i < bytes / 8; ++i) pend_words_[i].store(w[i], std::memory_order_relaxed);
    pend_seq_.fetch_add(1, std::memory_order_release);
}

bool Frames::get_pending(Pending* out) const {
    const uint64_t before = pend_seq_.load(std::memory_order_acquire);
    if (before & 1) return false;
    uint64_t w[sizeof(Pending) / 8];
    for (size_t i = 0; i < kPrefix / 8; ++i) w[i] = pend_words_[i].load(std::memory_order_relaxed);
    std::memcpy(static_cast<void*>(out), w, kPrefix);
    if (out->expected.wrote & kWroteLevel) {
        for (size_t i = kPrefix / 8; i < sizeof w / 8; ++i) w[i] = pend_words_[i].load(std::memory_order_relaxed);
        std::memcpy(static_cast<void*>(&out->expected.level), w + kPrefix / 8, sizeof(Level));
    }
    std::atomic_thread_fence(std::memory_order_acquire);
    if (pend_seq_.load(std::memory_order_relaxed) != before) return false;
    return true;
}

bool Frames::ours(const Renderer& r, uint32_t* epoch) {
    *epoch = epoch_.load(std::memory_order_acquire);
    const uint64_t live = world_id_.load(std::memory_order_acquire);
    if (!*epoch || !live || !layout_.pose) return false;
    uint64_t world = 0;
    bool fault = false;
    if (!r.read(layout_.client_world, &world, sizeof world, &fault)) {
        if (fault) faulted_.store(true, std::memory_order_release);
        return false;
    }
    return world == live;
}

uint64_t Frames::select(const Renderer& r) {
    uint32_t epoch = 0;
    if (!ours(r, &epoch)) return 0;
    Pending p;
    p.selection = selection_.fetch_add(1, std::memory_order_acq_rel) + 1;
    p.renderer = r.base();
    p.sample_step = sample_step_.load(std::memory_order_acquire);
    p.epoch = epoch;
    sel_pending_ = p;
    put_pending(p);
    return p.selection;
}

void Frames::expect(uint64_t selection, const Expected& e) {
    if (!selection || sel_pending_.selection != selection) return;
    sel_pending_.expected = e;
    put_pending(sel_pending_);
    if (e.wrote & kWroteLevel) level_gen_.store(e.gen, std::memory_order_release);
}

bool Frames::uncaptured(uintptr_t renderer, uint32_t epoch, Pending* p) const {
    return get_pending(p) && p->selection > captured_selection_.load(std::memory_order_acquire) &&
           p->renderer == renderer && p->epoch == epoch;
}

uint64_t Frames::selection_for_draw(uintptr_t renderer, uint32_t epoch, uint64_t plan, uint64_t after, Expected* out) const {
    Pending p;
    if (!selection_hooked_ || !renderer || !epoch || !plan || !uncaptured(renderer, epoch, &p) ||
        p.selection <= after || p.expected.gen != plan || !p.expected.wrote || p.selection != latest_selection() ||
        faulted() || epoch != this->epoch()) return 0;
    if (out) *out = p.expected;
    return p.selection;
}

bool Frames::level_for_draw(uint64_t gen, uintptr_t& renderer, kphoto::Pin& pin, Level& level) const {
    Pending p;
    if (!gen || !get_pending(&p) || p.expected.gen != gen || !(p.expected.wrote & kWroteLevel) ||
        p.epoch != epoch() || !p.epoch || p.selection != latest_selection() ||
        p.selection <= captured_selection_.load() || level_gen() != gen) return false;
    renderer = p.renderer;
    pin.plan = gen;
    pin.session = p.epoch;
    level = p.expected.level;
    return true;
}

bool Frames::selected_photo(const Renderer& r, const kphoto::Pin& pin, kphoto::Draw& d) const {
    Expected e{};
    d.selection = selection_for_draw(r.base(), pin.session, pin.plan, pin.after, &e);
    if (!d.selection) return false;
    d.frame = published() + 1;
    d.cut = e.wrote & kWroteLevel ? e.level.cut : kphoto::Cut{};
    const auto& v = d.view;
    EnginePose pose{};
    float lens[3]{};
    bool fault{};
    if (v.kind || !lens_ok(v.fov, 1, v.near_plane, v.far_plane) || !scale_ok(v.scale) ||
        !r.read(layout_.pose, &pose, kPoseValueBytes, &fault) ||
        !r.read(layout_.sel_near, lens, sizeof lens, &fault) ||
        std::memcmp(&pose, &v, kPoseValueBytes) || lens[0] != v.near_plane || lens[1] != v.far_plane || lens[2] != v.fov)
        return false;
    if (e.wrote & kWrotePose) {
        if (std::memcmp(e.position, v.position, sizeof e.position)) return false;
        for (int i = 0; i < 4; ++i)
            if (!(std::fabs(v.rotation[i] - e.rotation[i]) <= 1e-5f)) return false;
    }
    if ((e.wrote & kWroteFov) && !(std::fabs(v.fov - e.fov) <= 1e-5f)) return false;
    if ((e.wrote & kWroteClip) && (v.near_plane != e.clip[0] || v.far_plane != e.clip[1])) return false;
    return selection_for_draw(r.base(), pin.session, pin.plan, pin.after) == d.selection;
}

// Called only by a photo's FrameReady observer, after the regular capture.
// The verdict can match a lens-only plan even if the full camera is invalid.
bool Frames::captured_photo(const Renderer& r, const kphoto::Pin& pin, const kphoto::Draw& d) const {
    Pending p;
    Snapshot s{};
    Outcome o{};
    uint64_t cursor = outcome_count_.load(std::memory_order_acquire);
    if (!cursor || !d.selection || d.selection <= pin.after || !get_pending(&p) || p.renderer != r.base() ||
        p.selection != d.selection || p.epoch != pin.session || p.expected.gen != pin.plan ||
        captured_selection_.load(std::memory_order_acquire) != d.selection || !store_.try_read(&s) ||
        s.reason || s.epoch != pin.session || s.frame != d.frame) return false;
    if (d.cut != (p.expected.wrote & kWroteLevel ? p.expected.level.cut : kphoto::Cut{})) return false;
    --cursor;
    if (!next_outcome(&cursor, &o) || !o.matched || o.gen != pin.plan || o.frame != d.frame) return false;
    const auto& v = d.view;
    EnginePose pose{};
    bool fault{};
    if (!r.read(layout_.pose, &pose, kPoseValueBytes, &fault) || std::memcmp(&pose, &v, kPoseValueBytes) ||
        s.aspect != d.aspect || s.near_plane != v.near_plane || s.far_plane != v.far_plane ||
        !(std::fabs(s.fov - v.fov) <= 1e-5f)) return false;
    for (int i = 0; i < 3; ++i) if (s.position[i] != fixed_to_metres(v.position[i])) return false;
    for (int i = 0; i < 4; ++i) if (!(std::fabs(s.rotation[i] - v.rotation[i]) <= 1e-5f)) return false;
    return latest_selection() == d.selection && published() == d.frame && epoch() == pin.session && !faulted();
}

void Frames::push_outcome(const Outcome& o) {
    const uint64_t n = outcome_count_.load(std::memory_order_relaxed);
    OutcomeSlot& s = outcomes_[n % kOutcomes];
    s.seq.store(2 * n + 1, std::memory_order_relaxed);  // being written
    std::atomic_thread_fence(std::memory_order_release);
    s.gen.store(o.gen, std::memory_order_relaxed);
    s.frame.store(o.frame, std::memory_order_relaxed);
    s.matched.store((o.matched ? 1u : 0u) | (o.pose ? 2u : 0u), std::memory_order_relaxed);
    for (int i = 0; i < 3; ++i) s.position[i].store(static_cast<uint64_t>(o.position[i]), std::memory_order_relaxed);
    for (int i = 0; i < 2; ++i) {
        uint64_t w = 0;
        std::memcpy(&w, &o.rotation[2 * i], sizeof w);
        s.rotation[i].store(w, std::memory_order_relaxed);
    }
    s.captured.store(static_cast<uint64_t>(o.captured_ns), std::memory_order_relaxed);
    s.seq.store(2 * n + 2, std::memory_order_release);
    outcome_count_.store(n + 1, std::memory_order_release);
}

bool Frames::next_outcome(uint64_t* cursor, Outcome* out) const {
    const uint64_t count = outcome_count_.load(std::memory_order_acquire);
    if (count - *cursor > kOutcomes) *cursor = count - kOutcomes;
    while (*cursor < count) {
        const uint64_t n = (*cursor)++;
        const OutcomeSlot& s = outcomes_[n % kOutcomes];
        const uint64_t seq = s.seq.load(std::memory_order_acquire);
        if (seq != 2 * n + 2) continue;  // overwritten already
        Outcome o;
        o.gen = s.gen.load(std::memory_order_relaxed);
        o.frame = s.frame.load(std::memory_order_relaxed);
        const uint64_t flags = s.matched.load(std::memory_order_relaxed);
        o.matched = (flags & 1) != 0;
        o.pose = (flags & 2) != 0;
        for (int i = 0; i < 3; ++i) o.position[i] = static_cast<int64_t>(s.position[i].load(std::memory_order_relaxed));
        for (int i = 0; i < 2; ++i) {
            const uint64_t w = s.rotation[i].load(std::memory_order_relaxed);
            std::memcpy(&o.rotation[2 * i], &w, sizeof w);
        }
        o.captured_ns = static_cast<int64_t>(s.captured.load(std::memory_order_relaxed));
        std::atomic_thread_fence(std::memory_order_acquire);
        if (s.seq.load(std::memory_order_relaxed) != seq) continue;
        *out = o;
        return true;
    }
    return false;
}

void Frames::publish_invalid(uint32_t epoch, uint64_t step, uint32_t reason, uint64_t frame) {
    Snapshot s;
    s.frame = frame;
    s.sample_step = step;
    s.captured_ns = clock_->now_ns();
    s.epoch = epoch;
    s.reason = reason;
    store_.publish(s);
}

void Frames::capture(const Renderer& r) {
    uint32_t epoch = 0;
    if (faulted_.load(std::memory_order_acquire) || !ours(r, &epoch)) return;
    uint64_t step = sample_step_.load(std::memory_order_acquire);
    Pending p;
    if (selection_hooked_) {
        // the selection of this frame, of this renderer, of this world, not taken yet; otherwise this is not a new frame
        if (!uncaptured(r.base(), epoch, &p)) return;
        captured_selection_.store(p.selection, std::memory_order_release);
        step = p.sample_step;
    }
    const RenderLayout& l = layout_;
    uint8_t raw[kPoseBytes] = {};
    float lens[4] = {};  // aspect, near, far, field of view
    bool fault = false;
    const bool read = r.read(l.pose, raw, kPoseValueBytes, &fault) && r.read(l.proj_aspect, lens, sizeof lens, &fault);
    EnginePose pose;
    std::memcpy(&pose, raw, sizeof pose);
    const uint64_t frame = frames_.fetch_add(1, std::memory_order_acq_rel) + 1;
    Quat q{pose.rotation[0], pose.rotation[1], pose.rotation[2], pose.rotation[3]};
    const bool valid = read && lens_ok(lens[3], lens[0], lens[1], lens[2]) && scale_ok(pose.scale) && engine_unit(&q);
    const Expected& e = p.expected;
    Expected drawn;  // what the snapshot says of it, when the frame shows it
    if (e.gen) {
        // what the selection wrote is what this frame shows, or something after us changed it
        bool same = read && (!(e.wrote & kWroteLevel) || level_seen_.load(std::memory_order_acquire) == p.selection);
        if (same && (e.wrote & kWrotePose)) {
            for (int i = 0; i < 3; ++i) same = same && pose.position[i] == e.position[i];
            for (int i = 0; i < 4; ++i) same = same && std::fabs(pose.rotation[i] - e.rotation[i]) <= 1e-5f;
        }
        if (same && (e.wrote & kWroteFov)) same = std::fabs(lens[3] - e.fov) <= 1e-5f;
        if (e.wrote & kWroteClip) {
            // Projection has copied the selected pair. Give the game's source back even when
            // a different projection won. A later writer's source always takes precedence.
            same = same && lens[1] == e.clip[0] && lens[2] == e.clip[1];
            float now[2]{};
            if (r.read(l.sel_near, now, sizeof now, &fault) && !std::memcmp(now, e.clip, sizeof now) &&
                std::memcmp(now, e.original_clip, sizeof now))
                r.write(l.sel_near, e.original_clip, sizeof now, &fault);
            if (fault) same = false;
        }
        Outcome o;
        o.gen = e.gen;
        o.frame = frame;
        o.matched = same;
        o.pose = valid && same && (e.wrote & kWrotePose);
        if (o.pose) {  // the pose this frame showed, as the frame holds it; where it sways, the still one
            for (int i = 0; i < 3; ++i) o.position[i] = e.sways ? e.aim_position[i] : pose.position[i];
            for (int i = 0; i < 4; ++i) o.rotation[i] = e.sways ? e.aim_rotation[i] : pose.rotation[i];
            o.captured_ns = clock_->now_ns();
        }
        push_outcome(o);
        if (same) drawn = e;
    }
    if (!read) {
        if (fault) faulted_.store(true, std::memory_order_release);  // and no snapshot of this world any more
        publish_invalid(epoch, step, KILN_CAMERA_REASON_NO_CAMERA_FRAME, frame);
        return;
    }
    if (!valid) {
        // the game's own view is one v1 does not describe: say "no frame" rather than keep an older one valid
        publish_invalid(epoch, step, KILN_CAMERA_REASON_NO_CAMERA_FRAME, frame);
        return;
    }
    Snapshot s;
    s.frame = frame;
    s.sample_step = step;
    s.captured_ns = clock_->now_ns();
    s.epoch = epoch;
    for (int i = 0; i < 3; ++i) s.position[i] = fixed_to_metres(pose.position[i]);
    s.rotation[0] = static_cast<float>(q.x);
    s.rotation[1] = static_cast<float>(q.y);
    s.rotation[2] = static_cast<float>(q.z);
    s.rotation[3] = static_cast<float>(q.w);
    s.aspect = lens[0];
    s.near_plane = lens[1];
    s.far_plane = lens[2];
    s.fov = lens[3];
    s.held = drawn.held;
    s.target_speed = drawn.target_speed;
    s.target_turn = drawn.target_turn;
    s.tilt = drawn.tilt;
    std::memcpy(s.kick, drawn.kick, sizeof s.kick);
    // an old frame that was in flight when the world stopped cannot publish as live
    if (epoch_.load(std::memory_order_acquire) != epoch) return;
    store_.publish(s);
}

// ---- the read -----------------------------------------------------------------------------------------------------------

uint32_t Frames::get_visual(KilnCameraVisual* out) const {
    // a caller older than a field has no room for it: nothing is written past its size
    const uint32_t size = out->size;
    const bool has_held = size >= offsetof(KilnCameraVisual, held_closer_metres) + sizeof out->held_closer_metres;
    const bool has_speed = size >= offsetof(KilnCameraVisual, target_speed) + sizeof out->target_speed;
    const bool has_kick = size >= sizeof *out;  // and the turn and the tilt before it: they came together
    std::memset(out, 0, size < sizeof *out ? size : sizeof *out);
    out->size = size;
    Snapshot s;
    if (!store_.try_read(&s)) return KILN_CAMERA_REASON_SNAPSHOT_BUSY;
    const uint32_t live = epoch_.load(std::memory_order_acquire);
    // a fault ends this world's snapshots (the hooks stop reading): the last one is not handed out either
    if (!s.frame || !live || s.epoch != live || faulted_.load(std::memory_order_acquire)) return KILN_CAMERA_REASON_NO_CAMERA_FRAME;
    if (s.reason) return s.reason;
    const int64_t age = clock_->now_ns() - s.captured_ns;
    if (age > kSnapshotValidNs) return KILN_CAMERA_REASON_SNAPSHOT_STALE;
    // the world may have stopped while we copied: then nothing is given
    if (epoch_.load(std::memory_order_acquire) != s.epoch) return KILN_CAMERA_REASON_NO_CAMERA_FRAME;
    out->valid = 1;
    out->local_generation = s.epoch;
    out->frame = s.frame;
    out->target_sample_step = s.sample_step;
    out->captured_monotonic_ns = static_cast<uint64_t>(s.captured_ns);
    for (int i = 0; i < 3; ++i) out->pose.position[i] = s.position[i];
    for (int i = 0; i < 4; ++i) out->pose.rotation[i] = s.rotation[i];
    out->fov_y_radians = s.fov;
    out->aspect = s.aspect;
    out->near_plane = s.near_plane;
    out->far_plane = s.far_plane;
    if (has_held) out->held_closer_metres = s.held;
    if (has_speed) out->target_speed = s.target_speed;
    if (has_kick) {
        out->target_turn_rate = s.target_turn;
        out->tilt_degrees = s.tilt;
        std::memcpy(out->kick_metres, s.kick, sizeof out->kick_metres);
    }
    return 0;
}

}  // namespace kcam
