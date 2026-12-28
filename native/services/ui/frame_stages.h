// SPDX-License-Identifier: MIT
// Frame placements derived from Town Portals 2.0.14, Copyright (c) 2026 GreeneyeDS,
// and The Worst Map Mod 1.4.7, Copyright (c) 2026 Greeneye0.
// gate: binder localRender (frame_stages.cpp owns the guarded client reads and named links)
#pragma once
#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstdio>
#include <mutex>
#include <vector>
#include "services/kiln_render.h"

namespace kui::stages {
constexpr uint32_t early = KILN_RENDER_BEFORE_WATER | KILN_RENDER_BEFORE_EFFECTS |
                           KILN_RENDER_BEFORE_GLOW | KILN_RENDER_BEFORE_AA;
constexpr uint32_t all = early | KILN_RENDER_AFTER_SCENE;
enum class Place : unsigned { view, water, effects1, effects2, effects3, glow, record, witness, count };
constexpr uint32_t masks[] = {all, KILN_RENDER_BEFORE_WATER, KILN_RENDER_BEFORE_EFFECTS,
    KILN_RENDER_BEFORE_EFFECTS, KILN_RENDER_BEFORE_EFFECTS, KILN_RENDER_BEFORE_GLOW,
    KILN_RENDER_BEFORE_AA | KILN_RENDER_AFTER_SCENE, KILN_RENDER_AFTER_SCENE};
enum class Kind { unknown, primary, preview, photo, secondary };

// Addresses exist only on the render thread's stack. A nested view always shadows its parent.
struct Image {
    uintptr_t graph{};
    uint64_t id{};
    bool operator==(const Image&) const = default;
};
struct Frame {
    Kind kind{};
    void *scene{}, *context{}, *input{}, *target{};
    uintptr_t state{}, graph{}, device{}, client{};
    uint64_t epoch{}, number{}, completed{}, through{}, photo{};
    uint32_t session{}, wanted{}, seen{}, failed{}, reason{}, photo_passes{};
    bool visiting{}, water_returned{}, area_ready{};
    // A secondary call only: the second view whose owner checked this call and filled state, graph, device, session and
    // number. Its pictures may then be taken. 0: nothing of this call reaches a texture, a face or a mod.
    uint64_t view{};
};
struct Stage {
    uint32_t bit{};
    Place place{};
    void *scope{}, *object{}, *description{};
    Image colour{};
};
inline thread_local Frame* current{};
// Only the matching, completed pass can hand this view to the pre-HUD tap.
struct PhotoPass {
    Frame* frame{};
    void *scope{}, *state{}, *input{};
    Image colour{};
};
bool photo_complete(Frame&, void* result);
inline thread_local PhotoPass photo_pass{};
struct Scope {
    Frame* saved = current;
    explicit Scope(Frame* frame) { current = frame; }
    ~Scope() { current = saved; }
    Scope(const Scope&) = delete;
};
// The picture a checked secondary call leaves: the colour its smoothing or upscaling wrote, else the one it read. False:
// the pass is not that view's own.
bool secondary_colour(const Frame&, const void* state, const void* input, Image& colour);
// For the owner of a second view, inside the game's call for the player's own view, with that call's scene, context, input
// and target in the frame: the checks a stage gets. True: it is the player's, and state, graph, device, client, session and
// the numbers are this frame's.
bool identify(Frame&);
// After a checked secondary call returned: its pictures get the matrices it was drawn with.
void pose(const Frame&);
inline Kind view_kind() { return current ? current->kind : Kind::unknown; }

// A service that borrows the primary for a clean photo, or calls the original for a
// secondary, must shadow the entire call, including links bypassed by calling next.
struct Borrow {
    Frame frame{};
    Scope scope{&frame};
    explicit Borrow(Kind kind) {
        if (kind == Kind::photo || kind == Kind::secondary || kind == Kind::preview) frame.kind = kind;
    }
};

// Owned by one packet for one frame. Only successful emission consumes it.
struct Consumption {
    uint32_t colour{};
    bool accepts(uint32_t requested, uint32_t stage) const {
        return !colour && (requested ? requested == stage : (early & stage) != 0);
    }
};

struct Backend {
    virtual bool attach(Place) = 0;
    virtual void detach(Place) = 0;
    virtual bool gone(KilnOwner) = 0;
    virtual bool identify(Frame&) = 0;
    virtual bool image(Frame&, Stage&) = 0;
    virtual void visit(Frame&, const Stage&) = 0;
    virtual void warn(uint32_t, const char*) {}
    virtual bool complete(Frame&, void*) { return true; }
    virtual ~Backend() = default;
};

class Router {
    struct Entry {
        KilnOwner owner;
        KilnHandle handle;
        KilnRenderStages info;
    };
    Backend& host;
    std::mutex mu;
    std::vector<Entry> watches;
    uint64_t serial{}, epoch{1}, last_frame{};
    uint32_t last_session{}, supported{}, wanted{}, warned{};
    bool reconciling{}, closed{};
    bool linked[unsigned(Place::count)]{}; // only the thread doing reconcile() touches these

    static void status(KilnRenderStages& s, uint32_t available, uint32_t why) {
        s.available = s.supported & available;
        if (s.supported != s.requested) why = KILN_RENDER_STAGES_UNSUPPORTED;
        s.reason = why;
        const char* text = "";
        switch (why) {
        case KILN_RENDER_STAGES_UNSUPPORTED: text = "A requested rendering stage has no verified link on this build."; break;
        case KILN_RENDER_STAGES_NO_FRAME: text = "Waiting for the player's next world frame."; break;
        case KILN_RENDER_STAGES_MISSING: text = "The game skipped a requested stage in this frame."; break;
        case KILN_RENDER_STAGES_DEVICE: text = "The graphics device has no current frame."; break;
        case KILN_RENDER_STAGES_LAYOUT: text = "The view or its colour attachment did not match this frame."; break;
        }
        std::snprintf(s.detail, sizeof s.detail, "%s", text);
    }

    bool change_locked() {
        uint32_t mask = 0;
        for (const auto& w : watches) mask |= w.info.requested;
        if (wanted == mask) return false;
        wanted = mask;
        if (!mask) {
            ++epoch;
            last_frame = 0;
            last_session = warned = 0;
        }
        if (reconciling) return false;
        return reconciling = true;
    }

    // One writer, no Kiln lock across GF. A concurrent revoke takes effect under mu immediately.
    // It never waits for removal, including when called inside a link.
    void reconcile() {
        for (;;) {
            uint32_t mask;
            { std::lock_guard lock(mu); mask = wanted; }
            uint32_t ok = mask;
            for (unsigned i = 0; i < unsigned(Place::count); ++i) {
                if ((ok & masks[i]) && !linked[i]) linked[i] = host.attach(Place(i));
                if (!linked[i]) ok &= ~masks[i];
            }
            for (unsigned i = unsigned(Place::count); i-- > 0;) {
                if (linked[i] && !(ok & masks[i])) {
                    host.detach(Place(i));
                    linked[i] = false;
                }
            }
            bool warn = false;
            {
                std::lock_guard lock(mu);
                if (wanted != mask) continue;
                supported = ok;
                for (auto& w : watches) {
                    auto& s = w.info;
                    if (s.supported == (s.requested & ok) && s.frame) continue;
                    s.supported = s.requested & ok;
                    s.frame = s.session = 0;
                    status(s, 0, KILN_RENDER_STAGES_NO_FRAME);
                }
                reconciling = false;
                warn = mask != ok && !(warned & KILN_RENDER_STAGES_UNSUPPORTED);
                if (warn) warned |= KILN_RENDER_STAGES_UNSUPPORTED;
            }
            if (warn) host.warn(mask & ~ok, "missing frame link or layout");
            return;
        }
    }

public:
    explicit Router(Backend& b) : host(b) {}
    KilnResult watch(KilnOwner owner, uint32_t mask, KilnHandle* out) {
        if (!out) return KILN_ERR_INVALID_ARGUMENT;
        *out = 0;
        if (!owner || !mask || (mask & ~all)) return KILN_ERR_INVALID_ARGUMENT;
        bool update;
        {
            std::lock_guard lock(mu);
            if (closed || host.gone(owner)) return KILN_ERR_REVOKED;
            KilnRenderStages s{};
            s.size = sizeof s;
            s.requested = mask;
            s.supported = mask & supported;
            status(s, 0, KILN_RENDER_STAGES_NO_FRAME);
            if (serial == UINT64_MAX) return KILN_ERR_INTERNAL;
            try { watches.push_back({owner, ++serial, s}); }
            catch (...) { return KILN_ERR_INTERNAL; }
            *out = serial;
            update = change_locked();
        }
        if (update) reconcile();
        return KILN_OK;
    }
    KilnResult read(KilnOwner owner, KilnHandle handle, KilnRenderStages* out) {
        if (out && out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
        bool update;
        {
            std::lock_guard lock(mu);
            const auto it = std::find_if(watches.begin(), watches.end(), [&](const Entry& w) {
                return w.owner == owner && w.handle == handle;
            });
            if (it == watches.end()) return KILN_ERR_NOT_FOUND;
            if (out) { *out = it->info; return KILN_OK; }
            watches.erase(it);
            update = change_locked();
        }
        if (update) reconcile();
        return KILN_OK;
    }
    void retire(KilnOwner owner) {
        bool update;
        {
            std::lock_guard lock(mu);
            if (!owner) closed = true;
            std::erase_if(watches, [&](const Entry& w) { return !owner || w.owner == owner; });
            update = change_locked();
        }
        if (update) reconcile();
    }
    void invalidate(uint32_t why) {
        std::lock_guard lock(mu);
        ++epoch;
        last_frame = last_session = 0;
        for (auto& w : watches) {
            w.info.frame = w.info.session = 0;
            status(w.info, 0, why);
        }
    }
    bool live(const Frame& f, uint32_t bit = all) {
        std::lock_guard lock(mu);
        return f.epoch == epoch && (f.wanted & wanted & supported & bit);
    }
    void begin(Frame& f) {
        {
            std::lock_guard lock(mu);
            f.wanted = wanted & supported;
            if (!f.wanted) return;
            f.epoch = epoch;
            f.through = serial;
        }
        if (!host.identify(f) || f.kind != Kind::primary) return;
        std::lock_guard lock(mu);
        if (f.epoch != epoch || (last_session == f.session && last_frame == f.number)) {
            f.kind = Kind::unknown;
            return;
        }
        last_session = f.session;
        last_frame = f.number;
    }
    void stage(Stage s) {
        Frame* f = current;
        if (!f || f->kind != Kind::primary || f->visiting || !live(*f, s.bit)) return;
        if (!host.image(*f, s)) { f->failed |= s.bit; return; }
        if (!live(*f, s.bit)) return;
        f->seen |= s.bit;
        f->visiting = true;
        host.visit(*f, s);
        f->visiting = false;
    }
    void finish(Frame& f, void* result) {
        if (!live(f) || (f.kind != Kind::primary && !f.reason)) return;
        if (!f.reason && !host.complete(f, result)) f.reason = KILN_RENDER_STAGES_NO_FRAME;
        uint32_t warning{};
        {
            std::lock_guard lock(mu);
            if (f.epoch != epoch) return;
            for (auto& w : watches) {
                if (w.handle > f.through) continue;
                auto& s = w.info;
                const uint32_t missing = s.supported & ~f.seen;
                s.frame = f.reason ? 0 : f.number;
                s.session = f.reason ? 0 : f.session;
                status(s, f.reason ? 0 : f.seen, f.reason ? f.reason :
                       (missing & f.failed) ? KILN_RENDER_STAGES_LAYOUT :
                       missing ? KILN_RENDER_STAGES_MISSING : KILN_RENDER_STAGES_READY);
                if (s.reason == KILN_RENDER_STAGES_LAYOUT) warning |= missing;
            }
            warning &= ~(warned >> 8);
            warned |= warning << 8;
        }
        if (warning) host.warn(warning, "wrong frame attachment");
    }
};

KilnResult KILN_CALL watch(KilnOwner, uint32_t, KilnHandle*);
KilnResult KILN_CALL read(KilnOwner, KilnHandle, KilnRenderStages*);
void retire(KilnOwner);
void invalidate(uint32_t reason);
void ready(bool cleanup);
void shutdown();
} // namespace kui::stages
