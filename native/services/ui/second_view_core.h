// SPDX-License-Identifier: MIT
// gate: binder localRender (second_view.cpp's pure part: Kiln's own records; the game comes through Machine only)
// The order of a second view's life after Town Portals 2.0.14, Copyright (c) 2026 GreeneyeDS.
//
// kiln.ui: the life of a second view of the world (since 1.0). Pure: the game comes through Machine; host test
// tests/second_view_test.cpp. second_view.cpp is the glue.
//
//   waiting ----> joining ----> settling ----> live <---> changing
//      ^  (made)      (joined)       (terrain)  |  (other settings, once the card is past the last drawing)
//      |                                        v
//      +------------ again ---------------- leaving ----> ended
//
// waiting: a world, a free scene, memory and pictures are needed; what came before a failure is given back in the same step.
// leaving: neither stepped nor drawn; the game's view goes once its workers and graphics card finish. When the player's
// own view goes, every second view goes before it, whatever it is doing.
// Exception: after a caught fault the renderer may still own locks. All second views stop until process exit.
//
// Threads. Mods, any thread: set, read, end, retire. They change what is wanted and nothing else. The game's: step (right
// after the player's own scene was stepped), draw (right before the player's view is drawn) and world_ends (right before the
// player's view goes); the game runs these three one after the other. No lock of this class is held over a call into Machine.
//
// A frame without a drawing costs one look at each view. Whether a view is drawn in this frame is settled in step: only then is
// its scene stepped, and draw does nothing that step has not armed.
#pragma once
#include <algorithm>
#include <array>
#include <atomic>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <memory>
#include <mutex>
#include <utility>
#include <vector>

#include "second_view_lens.h"
#include "second_view_pace.h"

namespace kui::wview {

inline constexpr uint32_t kSlots = 16;           // more than the renderer has task queues for
inline constexpr uint32_t kNoSlot = UINT32_MAX;
inline constexpr uint64_t kBreath = 250;         // between two steps of a view's making, milliseconds
inline constexpr uint64_t kAgain = 1000;         // before something that failed is tried again
inline constexpr uint32_t kDoublings = 6;        // a scene that was made and did not work: twice as long each time, to about a minute
inline constexpr uint64_t kJoinWithin = 10000;   // a free task queue has to come up in this time
inline constexpr uint64_t kIdle = 2000;          // without a drawing for this long a view may be in the way of the player's terrain
inline constexpr uint64_t kAside = 10000;        // and is made again no sooner than this
inline constexpr int64_t kLongestStep = 250'000'000;  // the most time one step of a scene is told, nanoseconds
inline constexpr double kCut = 8;                // a move this far in one drawing is a cut, metres
inline constexpr double kFar = 48;               // and this far from where the terrain was waited for: it is waited for again

enum class Phase : uint8_t { waiting, joining, settling, live, changing, leaving, ended };
enum class Did : uint8_t { yes, later, wrong };  // done; not now, ask again; never like this

struct Drawing {
    uint32_t slot = 0;
    uint64_t view = 0;     // 0: its picture goes nowhere yet
    const Shot* shot = nullptr;
    float scale = 1;
    bool cut = false;
    bool hold = false;     // the mesher waits for the terrain's tree
    // the answer
    bool drawn = false, full = false;
    KilnRenderViewContents content{};
    uint32_t used_width = 0, used_height = 0;
    float near_plane = 0, far_plane = 0;
};

struct Machine {
    // The game's thread sets this only on a caught fault. Never cleared, even on a new world.
    const char* faulted_call = nullptr;
    // The ways into the game's frame. KILN_RENDER_VIEWS_OK, or why there is no second view in this start of the game.
    virtual uint32_t links(bool in, const char** why) = 0;
    virtual uint64_t world() = 0;          // the player's view of the world now, joined; 0: none. Another one: another number
    virtual bool lost() = 0;               // the graphics card stopped answering
    // KILN_RENDER_VIEWS_OK or why not (*why: more words, or null). Each of these undoes itself when it fails.
    // A scene and memory; TEXTURE when its render texture is gone: no scene is made for a picture nobody can see.
    virtual uint32_t reserve(uint32_t slot, KilnOwner owner, const KilnRenderView& v, uint32_t w, uint32_t h, const char** why) = 0;
    virtual uint32_t pictures(uint32_t slot, KilnOwner owner, uint32_t w, uint32_t h, const char** why) = 0;
    // Even a rejected view can have workers to wait for. Set discard if it needs normal teardown.
    virtual uint32_t create(uint32_t slot, const KilnRenderView& v, uint32_t w, uint32_t h, const char** why, bool& discard) = 0;
    virtual Did join(uint32_t slot, const char** why) = 0;
    virtual Did change(uint32_t slot, const KilnRenderView& v, uint32_t w, uint32_t h) = 0;  // later: too little memory; wrong: make anew
    // Before a drawing. yes: the scene has what it needs; later: stepped, and not yet; wrong: something in it is not its own.
    virtual uint32_t may_draw(uint32_t slot, uint64_t view, const char** why) = 0;  // view: fed to its texture; 0: not yet
    virtual Did tick(uint32_t slot, const Shot& s, const KilnRenderView& v, int64_t elapsed_ns, const char** why) = 0;
    virtual void touch(uint32_t slot, const Shot& s, const KilnRenderView& v) = 0;  // its terrain stays loaded
    virtual Tree3 tree(uint32_t slot) = 0;
    virtual void draw(Drawing& d) = 0;
    virtual bool past(uint32_t slot) = 0;   // the graphics card is past the view's last drawing
    virtual bool quiet(uint32_t slot) = 0;  // all four workers have finished
    // The player's own terrain has waited too long for its meshes, and this view's worker, which does nothing, is free to go.
    virtual bool starves(uint32_t slot, uint64_t now) = 0;
    virtual bool destroy(uint32_t slot) = 0;  // false: the game may still have it; its scene and memory stay taken
    virtual void no_pictures(uint32_t slot) = 0;
    virtual void unreserve(uint32_t slot) = 0;
    virtual int64_t clock_ns() = 0;         // the processor's, only grows
    // Milliseconds; negative: not known. The view's last drawing, once each, and what the player's frame has left.
    virtual float drawing_ms(uint32_t slot, uint64_t view) = 0;
    virtual float free_ms() = 0;
    virtual bool texture(KilnOwner owner, KilnHandle texture, uint64_t view) = 0;  // still there, and still ours once fed
    // The render texture: from now on it shows this view's pictures. KILN_RENDER_VIEWS_OK, or TEXTURE and why.
    virtual uint32_t feed(KilnOwner owner, KilnHandle texture, uint64_t view, const char** why) = 0;
    virtual void unfeed(uint64_t view) = 0;
    virtual void log(int level, const char* line) = 0;
    virtual ~Machine() = default;
};

class SecondViews {
    struct Item {
        // under mu_
        KilnOwner owner = 0;
        KilnHandle handle = 0;
        KilnRenderView wish{};
        Shot shot{};
        uint32_t width = 0, height = 0;
        bool cut = true;
        std::atomic<bool> fresh{true}, closed{false};
        KilnRenderViewState state{};
        uint64_t drawn_at = 0;  // the step of the last drawing
        // the game's side only
        Phase phase = Phase::waiting;
        uint32_t slot = kNoSlot;
        KilnRenderView is{};    // what the game's view was made or changed for
        Shot seen{};            // what it draws next
        KilnRenderView want{};
        std::atomic<bool> has_view{false};  // counts() can run while the game is making it
        bool cut_next = true, anew = false, fed = false;
        bool aside = false;     // given back for the player's terrain
        bool texture_gone = false;
        uint32_t fault = KILN_RENDER_VIEWS_OK;  // why its scene has to go; stays the reason until the next one is made
        const char* fault_why = nullptr;
        uint32_t faults = 0;    // scenes that did not work since the last drawing
        float step_ms = 0;
        uint64_t since = 0, not_before = 0, due = 0, last = 0, drawings = 0, touched = 0, world = 0, busy_at = 0;
        int64_t clock = 0;
        double at[3]{}, place[3]{};  // of the last drawing; where the terrain was waited for
        Settling settling;
        Pace pace;
    };

public:
    explicit SecondViews(Machine& m) : m_(m) {}

    // ---- mods ----
    KilnResult set(KilnOwner owner, KilnHandle handle, const KilnRenderView& in, uint32_t width, uint32_t height, KilnHandle* out) {
        KilnRenderView v;
        Shot shot;
        if (!owner || !in.texture || !settle(in, width, height, &v, &shot)) return KILN_ERR_INVALID_ARGUMENT;
        std::unique_ptr<Item> made;
        if (!handle) {
            made = std::make_unique<Item>();
            made->owner = owner;
            made->wish = v;
            made->shot = shot;
            made->width = width, made->height = height;
            made->state.size = sizeof made->state;
            made->state.texture = v.texture;
            made->state.age = UINT64_MAX;
            made->state.width = width, made->state.height = height;
            made->state.drawing_ms = made->state.average_ms = -1;
            made->state.reason = KILN_RENDER_VIEWS_NO_WORLD;
            words(made->state, "waiting for a world");
        }
        {
            std::lock_guard lock(mu_);
            if (gone(owner)) return KILN_ERR_REVOKED;
            if (off_) return KILN_ERR_UNAVAILABLE;
            if (made) {
                if (*failure_) failed(*made);
                // The texture belongs to one view: two would write over each other.
                for (const auto& i : items_)
                    if (!i->closed && i->wish.texture == v.texture) return KILN_ERR_INVALID_ARGUMENT;
                *out = made->handle = ++serial_;
                items_.push_back(std::move(made));
                if (!*failure_) any_.store(true, std::memory_order_release);
            } else {
                Item* i = find(owner, handle);
                if (!i || i->state.state == KILN_RENDER_VIEW_ENDED) return KILN_ERR_NOT_FOUND;
                if (i->wish.texture != v.texture) return KILN_ERR_INVALID_ARGUMENT;
                i->cut |= (v.flags & KILN_RENDER_VIEW_CUT) != 0;
                i->wish = v;
                i->shot = shot;
                i->fresh = true;
                *out = handle;
            }
        }
        if (!handle) reconcile();
        return KILN_OK;
    }
    KilnResult read(KilnOwner owner, KilnHandle handle, KilnRenderViewState* out) {
        std::lock_guard lock(mu_);
        const Item* i = find(owner, handle);
        if (!i) return KILN_ERR_NOT_FOUND;
        *out = i->state;
        out->flags = i->wish.flags;
        out->age = i->state.drawn ? steps_ - i->drawn_at : UINT64_MAX;
        return KILN_OK;
    }
    // At once for the mod. What the game holds goes in its own frames.
    KilnResult end(KilnOwner owner, KilnHandle handle) {
        {
            std::lock_guard lock(mu_);
            Item* i = find(owner, handle);
            if (!i) return KILN_ERR_NOT_FOUND;
            i->closed = true;
            sweep();
        }
        m_.unfeed(handle);
        reconcile();
        return KILN_OK;
    }
    void retire(KilnOwner owner) {
        std::vector<KilnHandle> fed;
        {
            std::lock_guard lock(mu_);
            if (!owner) return;
            gone_.push_back(owner);
            for (auto& i : items_)
                if (i->owner == owner && !i->closed) i->closed = true, fed.push_back(i->handle);
            sweep();
        }
        for (KilnHandle h : fed) m_.unfeed(h);
        reconcile();
    }
    // The process ends: nothing more is made or drawn; the game takes its renderer down itself.
    void shutdown() {
        std::lock_guard lock(mu_);
        off_ = true;
        for (auto& i : items_) i->closed = true;
        stop_.store(true, std::memory_order_release);
    }

    // ---- the game ----
    // After the player's scene was stepped. `now`: milliseconds that only grow; `elapsed_ns`: what the player's scene was told.
    void step(uint64_t now, int64_t elapsed_ns) {
        armed_ = nullptr;
        if (!any_.load(std::memory_order_acquire) || stop_.load(std::memory_order_acquire) || !enter(1)) return;
        clock_ += std::clamp<int64_t>(elapsed_ns, 0, kLongestStep);
        const bool lost = m_.lost();
        const uint64_t world = lost ? 0 : m_.world();
        Item* turn = nullptr;
        bool moved = false;  // one change of any view's life for each frame
        for (Item* i : now_) {
            if (i->phase == Phase::ended) continue;
            take(*i);
            if (lost) {
                say(*i, KILN_RENDER_VIEWS_LOST, nullptr);  // its scene stays until the player's view goes
                if (!i->has_view && i->closed.load()) i->phase = Phase::ended;
                continue;
            }
            if (i->slot != kNoSlot && i->phase != Phase::leaving && !i->closed.load()) check_texture(*i);
            if (!moved) moved = go_on(*i, now, world);
            if (m_.faulted_call) return leave();
            // A view that is not drawn still has work of the terrain's in hand, and the game makes the player's after it.
            if ((i->phase == Phase::settling || i->phase == Phase::live) && now - i->busy_at >= kIdle && i->world == world && m_.starves(i->slot, now)) {
                i->anew = i->aside = true;
                line(1, "render: second view %llu gives its scene back: it was not drawn, and the player's own terrain waited for it", static_cast<unsigned long long>(i->handle));
            }
            if (m_.faulted_call) return leave();
            if (i->anew || hidden(*i) || (i->phase != Phase::settling && i->phase != Phase::live) || i->world != world || !same_quality(i->is, i->want)) continue;
            if (steps_ >= i->due && (!turn || i->due < turn->due || (i->due == turn->due && i->last < turn->last))) turn = i;
        }
        if (turn) prepare(*turn, now);
        if (m_.faulted_call) return leave();
        for (Item* i : now_) {
            // Its terrain is let go of when nobody asked for it in two frames; asking in every second one keeps it.
            if (lost || i->anew || hidden(*i) || i->world != world || (i->phase != Phase::settling && i->phase != Phase::live)) continue;
            if (steps_ - i->touched >= 2) m_.touch(i->slot, i->seen, i->want), i->touched = steps_;
            if (m_.faulted_call) break;
        }
        leave();
    }
    bool armed() const { return armed_ != nullptr; }
    // Before the player's view is drawn, in the same frame. Nothing when step armed nothing.
    void draw(uint64_t now) {
        Item* i = std::exchange(armed_, nullptr);
        if (!i || stop_.load(std::memory_order_acquire) || !enter()) return;
        if (!i->closed.load() && !m_.lost() && check_texture(*i)) {
            // The player must still have the last draw slot, even if a preview ran after our step.
            const char* why = nullptr;
            const auto reason = m_.may_draw(i->slot, i->fed ? i->handle : 0, &why);
            if (reason != KILN_RENDER_VIEWS_OK) skipped(*i, reason, why);
            else record(*i, now);
        }
        leave();
    }
    // The player's view of the world is about to go, on whatever thread the game does that. Everything the game made for a
    // second view goes first, in this call.
    void world_ends() {
        armed_ = nullptr;
        if (!any_.load(std::memory_order_acquire)) return;
        if (!enter()) {
            // The game never does this while it draws. Not one of its pointers can be used from here.
            m_.log(2, "render: the game's view of the world went while a second view was being worked on. The second view's scene is left as it is");
            return;
        }
        for (size_t n = now_.size(); n-- > 0;) {
            Item& i = *now_[n];
            if (i.slot == kNoSlot) continue;
            drop(i);
            if (m_.faulted_call) break;
            i.phase = i.closed.load() || i.texture_gone ? Phase::ended : Phase::waiting;
            i.not_before = 0;
            say(i, i.texture_gone ? KILN_RENDER_VIEWS_TEXTURE : KILN_RENDER_VIEWS_NO_WORLD, nullptr);
        }
        leave();
    }

    struct Counts { uint32_t views = 0, open = 0, live = 0, objects = 0, actors = 0, made = 0, stranded = 0; bool linked = false; };
    Counts counts() const {
        std::lock_guard lock(mu_);
        Counts c;
        c.views = uint32_t(items_.size());
        for (const auto& i : items_) {
            c.made += i->has_view;
            if (i->closed.load() || i->state.state == KILN_RENDER_VIEW_ENDED) continue;
            ++c.open;
            c.live += i->state.state == KILN_RENDER_VIEW_LIVE;
            if (i->state.state == KILN_RENDER_VIEW_LIVE) {
                c.objects += i->state.content.objects.shown;
                c.actors += i->state.content.actors.shown;
            }
        }
        c.stranded = stranded_;
        c.linked = linked_;
        return c;
    }

private:
    Machine& m_;
    mutable std::mutex mu_;
    std::vector<std::unique_ptr<Item>> items_;
    std::vector<KilnOwner> gone_;
    std::vector<Item*> now_;       // the game's side: the items of this call; its memory is kept
    std::array<bool, kSlots> slots_{};
    std::atomic<bool> any_{false}, stop_{false};
    bool busy_ = false, off_ = false, linked_ = false, linking_ = false;
    uint64_t serial_ = 0, steps_ = 0;
    int64_t clock_ = 0;
    std::atomic<uint32_t> stranded_{0};
    char failure_[200]{};  // under mu_, including for a later mod
    Item* armed_ = nullptr;

    // ---- under mu_ ----
    bool gone(KilnOwner owner) const { return std::find(gone_.begin(), gone_.end(), owner) != gone_.end(); }
    Item* find(KilnOwner owner, KilnHandle handle) const {
        for (const auto& i : items_)
            if (i->handle == handle && i->owner == owner && !i->closed.load()) return i.get();
        return nullptr;
    }
    // What ended and holds nothing in the game goes. Not while the game's side looks at it: leave() does it then.
    void sweep() {
        if (busy_) return;
        std::erase_if(items_, [](const auto& i) { return i->closed.load() && i->slot == kNoSlot; });
        any_.store(std::any_of(items_.begin(), items_.end(), [](const auto& i) {
            return i->state.state != KILN_RENDER_VIEW_ENDED;
        }), std::memory_order_release);
    }
    void failed(Item& i) const {
        i.state.state = KILN_RENDER_VIEW_ENDED;
        i.state.reason = KILN_RENDER_VIEWS_FAILED;
        words(i.state, failure_);
    }
    static void words(KilnRenderViewState& s, const char* text) { std::snprintf(s.detail, sizeof s.detail, "%s", text); }
    static const char* words(uint32_t reason) {
        switch (reason) {
        case KILN_RENDER_VIEWS_OK: return "";
        case KILN_RENDER_VIEWS_NEEDS_RESTART: return "no room was made for a second view when the game started. A mod's content file asks for it with limits.sceneViews";
        case KILN_RENDER_VIEWS_UNSUPPORTED: return "a part of the game this needs was not found on this build of the game";
        case KILN_RENDER_VIEWS_LAYOUT: return "the game's view of the world is not laid out as Kiln knows it on this build";
        case KILN_RENDER_VIEWS_NO_WORLD: return "waiting for a world";
        case KILN_RENDER_VIEWS_SCENES: return "waiting for another second view to end: every scene is taken";
        case KILN_RENDER_VIEWS_QUEUES: return "too few of the game's task queues are free in this world";
        case KILN_RENDER_VIEWS_LIMIT: return "the game draws no further view in this frame";
        case KILN_RENDER_VIEWS_DEVICE: return "this graphics card hung with a second view and this upscaler";
        case KILN_RENDER_VIEWS_SWITCHED_OFF: return "the player switched second views off";
        case KILN_RENDER_VIEWS_MEMORY: return "this PC has too little free memory for a second view now";
        case KILN_RENDER_VIEWS_TEXTURE: return "the render texture takes no pictures of this view";
        case KILN_RENDER_VIEWS_LOST: return "the graphics card stopped answering";
        default: return "the game could not make the view. Kiln tries again";
        }
    }

    // ---- the links ----
    // One thread at a time puts them in or takes them out, without a lock while it does.
    void reconcile() {
        std::unique_lock lock(mu_);
        if (linking_) return;
        linking_ = true;
        while (linked_ != (any_.load() && !off_) && !(refused_ && any_.load())) {
            const bool in = !linked_;
            const char* why = nullptr;
            lock.unlock();
            const uint32_t reason = m_.links(in, &why);
            lock.lock();
            linked_ = in && reason == KILN_RENDER_VIEWS_OK;
            if (in && !linked_) refused_ = reason, refused_why_ = why && *why ? why : words(reason);
        }
        if (!any_.load()) refused_ = KILN_RENDER_VIEWS_OK;
        if (refused_)
            for (auto& i : items_)
                if (i->state.state != KILN_RENDER_VIEW_ENDED) i->state.reason = refused_, words(i->state, refused_why_);
        linking_ = false;
    }
    uint32_t refused_ = KILN_RENDER_VIEWS_OK;
    const char* refused_why_ = nullptr;

    // ---- the game's side ----
    bool enter(uint32_t steps = 0) {
        std::lock_guard lock(mu_);
        if (busy_ || *failure_) return false;
        busy_ = true;
        steps_ += steps;
        now_.clear();
        for (const auto& i : items_) now_.push_back(i.get());
        return true;
    }
    void leave() {
        if (m_.faulted_call) {
            armed_ = nullptr;
            // Even a different view may need a lock the faulting call took. Do not destroy or reuse any
            // of these slots. Dropping a picture lease only queues it for release after its last GPU use.
            for (Item* i : now_) {
                if (std::exchange(i->fed, false)) m_.unfeed(i->handle);
                if (i->slot != kNoSlot) {
                    m_.no_pictures(std::exchange(i->slot, kNoSlot));
                    ++stranded_;
                }
                i->phase = Phase::ended;
                i->has_view = false;
            }
        }
        bool empty;
        {
            std::lock_guard lock(mu_);
            if (m_.faulted_call) {
                std::snprintf(failure_, sizeof failure_, "a fault in %s stopped second views until the game restarts. Their scenes and memory stay taken", m_.faulted_call);
                for (auto& i : items_) failed(*i);  // includes requests made inside the last call
            }
            busy_ = false;
            sweep();
            empty = !any_.load();
        }
        if (m_.faulted_call) line(2, "render: %s", failure_);
        if (empty) reconcile();
    }
    void take(Item& i) {
        if (!i.fresh.load(std::memory_order_acquire)) return;
        std::lock_guard lock(mu_);
        i.fresh.store(false, std::memory_order_release);
        if (i.phase == Phase::changing && !same_quality(i.want, i.wish)) i.not_before = 0;
        i.want = i.wish;
        i.seen = i.shot;
        i.cut_next |= std::exchange(i.cut, false);
        const auto& v = i.want;
        i.pace.ask(i.width, i.height, v.scale, v.every, v.budget_ms, (v.flags & KILN_RENDER_VIEW_FIXED) != 0);
    }
    static bool hidden(const Item& i) { return i.closed.load(std::memory_order_relaxed) || (i.want.flags & KILN_RENDER_VIEW_HIDDEN); }
    static double apart(const double a[3], const double b[3]) {
        const double d[3] = {a[0] - b[0], a[1] - b[1], a[2] - b[2]};
        return std::sqrt(lens::dot(d, d));
    }
    // Everything the game's view was made or changed for: from features to detail, one piece of the record.
    static bool same_quality(const KilnRenderView& a, const KilnRenderView& b) {
        constexpr size_t from = offsetof(KilnRenderView, features), to = offsetof(KilnRenderView, reserved);
        return !std::memcmp(reinterpret_cast<const char*>(&a) + from, reinterpret_cast<const char*>(&b) + from, to - from);
    }
    void line(int level, const char* format, ...) {
        char text[400];
        va_list ap;
        va_start(ap, format);
        std::vsnprintf(text, sizeof text, format, ap);
        va_end(ap);
        m_.log(level, text);
    }
    static uint32_t shown(Phase p) {
        switch (p) {
        case Phase::joining: return KILN_RENDER_VIEW_MAKING;
        case Phase::settling: return KILN_RENDER_VIEW_LOADING;
        case Phase::live:
        case Phase::changing: return KILN_RENDER_VIEW_LIVE;
        case Phase::ended: return KILN_RENDER_VIEW_ENDED;
        default: return KILN_RENDER_VIEW_WAITING;
        }
    }
    // The reason a mod reads, and a line in the log when it is another one.
    void say(Item& i, uint32_t reason, const char* why) {
        if (!why || !*why) why = words(reason);
        bool another;
        {
            std::lock_guard lock(mu_);
            another = i.state.reason != reason;
            i.state.state = shown(i.phase);
            i.state.reason = reason;
            if (another || std::strncmp(i.state.detail, why, sizeof i.state.detail - 1)) words(i.state, why);
        }
        if (another && reason != KILN_RENDER_VIEWS_OK && reason != KILN_RENDER_VIEWS_NO_WORLD && !i.closed.load())
            line(reason == KILN_RENDER_VIEWS_SCENES ? 0 : 1, "render: second view %llu: %s", static_cast<unsigned long long>(i.handle), why);
    }
    void skipped(Item& i, uint32_t reason, const char* why) {
        say(i, reason, why);
        i.due = steps_ + 1;
        std::lock_guard lock(mu_);
        ++i.state.skipped;
    }

    bool check_texture(Item& i) {
        if (m_.texture(i.owner, i.want.texture, i.fed ? i.handle : 0)) return true;
        i.texture_gone = true;
        i.phase = Phase::leaving;
        say(i, KILN_RENDER_VIEWS_TEXTURE, "its render texture ended, or shows something else now");
        return false;
    }
    // At most one step of a view's life. True: there was one.
    bool go_on(Item& i, uint64_t now, uint64_t world) {
        const bool closed = i.closed.load();
        if (i.phase == Phase::waiting) {
            if (closed) return i.phase = Phase::ended, true;
            if (!world) return say(i, KILN_RENDER_VIEWS_NO_WORLD, nullptr), false;
            if (i.aside && hidden(i)) return false;
            return now >= i.not_before && make(i, now, world);
        }
        if (i.phase == Phase::ended) return false;
        if (i.phase != Phase::leaving && (closed || i.anew || i.world != world)) {
            i.anew |= !closed;
            i.phase = Phase::leaving;
            i.since = now;
            return true;
        }
        switch (i.phase) {
        case Phase::joining: {
            if (now < i.not_before) return false;
            const char* why = nullptr;
            const Did did = m_.join(i.slot, &why);
            if (m_.faulted_call) return true;
            if (did == Did::later && now - i.since < kJoinWithin) return false;
            if (did == Did::yes) {
                i.phase = Phase::settling;
                i.busy_at = now;
                i.settling.begin(now);
                std::memcpy(i.place, i.seen.position, sizeof i.place);
                i.clock = clock_;
                i.due = steps_ + 1;
                say(i, KILN_RENDER_VIEWS_OK, "its place's terrain is loading");
                return true;
            }
            reject(i, did == Did::later ? KILN_RENDER_VIEWS_QUEUES : KILN_RENDER_VIEWS_LAYOUT, why);
            return true;
        }
        case Phase::settling:
        case Phase::live:
            if (same_quality(i.is, i.want)) return false;
            i.phase = Phase::changing;
            i.not_before = 0;
            return true;
        case Phase::changing: {
            // The game frees what the old settings had: the card has to be past it. The player's frame is never made to wait.
            if (now < i.not_before || !m_.past(i.slot)) return false;
            const auto did = m_.change(i.slot, i.want, i.width, i.height);
            if (did == Did::later) {
                i.not_before = now + kAgain;
                say(i, KILN_RENDER_VIEWS_MEMORY, "too little free memory for the new settings. Keeping the last picture and trying again in a second");
            } else if (did == Did::yes) {
                i.is = i.want;
                i.cut_next = true;
                i.phase = i.settling.ready() ? Phase::live : Phase::settling;
                say(i, KILN_RENDER_VIEWS_OK, i.phase == Phase::live ? nullptr : "its place's terrain is loading");
            } else {
                i.anew = true;  // these settings need another scene
            }
            return true;
        }
        case Phase::leaving:
            if (!m_.past(i.slot) || !m_.quiet(i.slot)) return false;
            if (i.texture_gone) back(i, now, KILN_RENDER_VIEWS_TEXTURE, "its render texture ended, or shows something else now");
            else if (const uint32_t fault = std::exchange(i.fault, KILN_RENDER_VIEWS_OK)) back(i, now + pause(i), fault, i.fault_why);
            else if (i.aside) back(i, now + kAside, KILN_RENDER_VIEWS_OK, "it made room for the player's own terrain");
            else back(i, now, KILN_RENDER_VIEWS_OK, "it is being made again");
            return true;
        default: return false;
        }
    }
    void reject(Item& i, uint32_t reason, const char* why) {
        i.phase = Phase::leaving;
        i.fault = reason;
        i.fault_why = why;
        say(i, reason, why);
    }
    bool make(Item& i, uint64_t now, uint64_t world) {
        const char* why = nullptr;
        uint32_t slot = 0, reason = KILN_RENDER_VIEWS_SCENES;
        uint64_t again = kAgain;
        while (slot != kSlots && slots_[slot]) ++slot;
        if (slot != kSlots) {
            reason = m_.reserve(slot, i.owner, i.want, i.width, i.height, &why);
            if (reason == KILN_RENDER_VIEWS_OK) {
                reason = m_.pictures(slot, i.owner, i.width, i.height, &why);
                if (reason == KILN_RENDER_VIEWS_OK) {
                    bool discard = false;
                    reason = m_.create(slot, i.want, i.width, i.height, &why, discard);
                    if (m_.faulted_call || discard) {
                        slots_[slot] = true;
                        i.slot = slot;
                        if (!m_.faulted_call) {
                            i.has_view = true;
                            reject(i, reason, why);
                        }
                        return true;
                    }
                    if (reason != KILN_RENDER_VIEWS_OK) m_.no_pictures(slot), again = pause(i);
                }
                if (reason != KILN_RENDER_VIEWS_OK) m_.unreserve(slot);
            }
        }
        if (reason != KILN_RENDER_VIEWS_OK) {
            if (reason == KILN_RENDER_VIEWS_TEXTURE) i.phase = Phase::ended;
            i.not_before = now + again;
            say(i, reason, why);
            return slot != kSlots;
        }
        slots_[slot] = true;
        i.slot = slot;
        i.has_view = true;
        i.anew = i.aside = false;
        i.fault = KILN_RENDER_VIEWS_OK;
        i.cut_next = true;
        i.is = i.want;
        i.world = world;
        i.since = now;
        i.not_before = now + kBreath;
        i.phase = Phase::joining;
        i.drawings = 0;
        i.last = 0;
        i.touched = 0;
        say(i, KILN_RENDER_VIEWS_OK, "the game is making it");
        {
            std::lock_guard lock(mu_);
            ++i.state.made;
            i.state.features = i.is.features;
        }
        line(0, "render: second view %llu made for %ux%u, features 0x%x, %ux%u shadows, one game frame in %u", static_cast<unsigned long long>(i.handle),
             i.width, i.height, i.is.features, i.is.shadow_maps, i.is.shadow_size, i.want.every);
        return true;
    }
    // Everything it holds goes back, the last first.
    void drop(Item& i) {
        if (i.slot == kNoSlot) return;
        if (std::exchange(i.fed, false)) m_.unfeed(i.handle);
        const uint32_t slot = i.slot;
        i.has_view = false;
        i.anew = false;
        const bool destroyed = m_.destroy(slot);
        if (m_.faulted_call) return;
        i.slot = kNoSlot;
        if (!destroyed) {
            ++stranded_;
            line(2, "render: the game did not take second view %llu's scene back. Its scene and memory stay taken until the game ends",
                 static_cast<unsigned long long>(i.handle));
            return;
        }
        m_.no_pictures(slot);
        m_.unreserve(slot);
        slots_[slot] = false;
    }
    void back(Item& i, uint64_t not_before, uint32_t reason, const char* why) {
        drop(i);
        if (m_.faulted_call) return;
        i.phase = i.closed.load() || i.texture_gone ? Phase::ended : Phase::waiting;
        i.not_before = not_before;
        say(i, reason, why);
    }
    // Making a scene costs the player a hitch: one that never works is tried less and less often.
    static uint64_t pause(Item& i) { return kAgain << std::min(i.faults++, kDoublings); }

    float since(int64_t begun) { return float(double(m_.clock_ns() - begun) / 1e6); }
    // This view is drawn in this frame, if nothing speaks against it: its scene is stepped now.
    void prepare(Item& i, uint64_t now) {
        const char* why = nullptr;
        const uint32_t reason = m_.may_draw(i.slot, i.fed ? i.handle : 0, &why);
        if (reason != KILN_RENDER_VIEWS_OK) return skipped(i, reason, why);
        if (i.phase == Phase::live && apart(i.place, i.seen.position) > kFar) {
            i.phase = Phase::settling;
            i.settling.begin(now);
            std::memcpy(i.place, i.seen.position, sizeof i.place);
        }
        if (!i.fed && i.settling.shows(now)) {
            const uint32_t taken = m_.feed(i.owner, i.want.texture, i.handle, &why);
            if (taken != KILN_RENDER_VIEWS_OK) {
                skipped(i, taken, why);
                i.due = steps_ + 30;  // half a second at 60 frames
                return;
            }
            i.fed = true;
        }
        const int64_t elapsed = std::min(clock_ - i.clock, kLongestStep);
        i.clock = clock_;
        m_.touch(i.slot, i.seen, i.want);
        if (m_.faulted_call) return;
        i.touched = steps_;
        const int64_t begun = m_.clock_ns();
        // The game also steps the terrain to settle it. Only synchronize the models for a publishable drawing.
        auto drawing = i.want;
        if (!i.fed || !i.settling.shows(now)) drawing.content.omit |= KILN_RENDER_VIEW_NO_OBJECTS | KILN_RENDER_VIEW_NO_ACTORS;
        const Did did = m_.tick(i.slot, i.seen, drawing, elapsed, &why);
        if (m_.faulted_call) return;
        i.step_ms = since(begun);
        if (did == Did::wrong) {
            i.anew = true;
            i.fault = KILN_RENDER_VIEWS_LAYOUT, i.fault_why = why;
            return skipped(i, KILN_RENDER_VIEWS_LAYOUT, why);
        }
        if (i.phase == Phase::settling) i.settling.tree(now, m_.tree(i.slot));
        if (did == Did::later) {
            i.due = steps_ + i.pace.every();
            std::lock_guard lock(mu_);
            ++i.state.skipped;
            return;
        }
        armed_ = &i;
    }
    void record(Item& i, uint64_t now) {
        Drawing d;
        d.slot = i.slot;
        d.view = i.fed && i.settling.shows(now) ? i.handle : 0;
        d.shot = &i.seen;
        d.scale = i.pace.scale();
        d.cut = i.cut_next || !i.drawings || apart(i.at, i.seen.position) > kCut;
        d.hold = i.phase == Phase::settling && i.settling.hold();
        const int64_t begun = m_.clock_ns();
        m_.draw(d);
        const float record_ms = since(begun);
        if (!d.drawn) return skipped(i, KILN_RENDER_VIEWS_OK, "the game drew nothing for it in this frame");
        i.cut_next = false;
        i.faults = 0;
        i.busy_at = now;
        i.last = steps_;
        i.due = steps_ + after(i.pace.every(), i.is.shadow_maps, i.drawings++);
        std::memcpy(i.at, i.seen.position, sizeof i.at);
        if (i.phase == Phase::settling) {
            i.settling.drew(now, d.full);
            if (i.settling.ready()) {
                i.phase = Phase::live;
                line(0, "render: second view %llu is live after %.1f s%s", static_cast<unsigned long long>(i.handle), double(i.settling.waited(now)) / 1000,
                     i.settling.timed_out() ? "; its terrain never stood still, so walls far from its eye may stay coarse" : "");
            }
        }
        const float took = i.phase == Phase::live ? m_.drawing_ms(i.slot, i.handle) : -1;
        if (took >= 0 && i.pace.sample(took, m_.free_ms()))
            line(0, "render: second view %llu: %.0f %% of its size, one game frame in %u", static_cast<unsigned long long>(i.handle), i.pace.scale() * 100, i.pace.every());
        const float ms = i.pace.drawing_ms();
        std::lock_guard lock(mu_);
        auto& s = i.state;
        ++s.drawn;
        i.drawn_at = steps_;
        s.state = shown(i.phase);
        s.reason = KILN_RENDER_VIEWS_OK;
        words(s, i.phase == Phase::live ? "" : "its place's terrain is loading");
        s.used_width = d.used_width, s.used_height = d.used_height;
        s.every = i.pace.every();
        s.scale = d.scale;
        std::memcpy(s.position, i.seen.position, sizeof s.position);
        std::memcpy(s.rotation, i.seen.rotation, sizeof s.rotation);
        s.fov = i.seen.fov, s.aspect = i.seen.aspect;
        s.near_plane = d.near_plane, s.far_plane = d.far_plane;
        std::memcpy(s.shift, i.seen.shift, sizeof s.shift);
        s.drawing_ms = ms;
        s.average_ms = ms < 0 ? -1 : ms / float(s.every);
        s.step_ms = i.step_ms, s.record_ms = record_ms;
        s.content = d.content;
        s.features = i.is.features;
    }
};

}  // namespace kui::wview
