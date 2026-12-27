// SPDX-License-Identifier: MIT
// kiln.ui.gamehud's HUD parts without the game (abi/services/kiln_ui_gamehud.h "HUD parts"; ui_native_gamehud.cpp gives them
// the game): the part table and the lookup of a scope by its name hash, the edits and their validation, the immutable
// snapshot the detours read, the per-thread tracker of the scopes opened and not yet closed, the position write once per
// reset by the game, and the scale: a transform pushed on the part's drawing context after its scope opens and popped after
// it closes. Plain C++, no game memory but through the Mem it is given (the guarded copies in production, a fake in
// native/core/tests/ui_gamehud_parts_test.cpp), no clock of its own. Every layout number comes in from sigdb (ui/scope.*,
// ui/node.*, ui/owner.*, ui/ctx.*, ui/xform.*, ui/dl.*: Layout).
// The method is EMF's HUD editor (MIT, EMF contributors; src/core/hud_editor and docs/engine_parts/re_ui_scopes.md): a part
// is the outermost named UI scope of one HUD piece, moved by adding to its node's position just before the scope closes
// (the game takes the position at the close), hidden by moving it 20000 units away, scaled by a transform on the layer.
// A part is the play HUD's piece. Where the game's menu screens open the same scope (the hotbar in the inventory and in a
// chest's screen), the part has a home: the play HUD's own scope around it. Kiln edits and reads it only inside its home, so
// a menu screen draws it where the game lays it out, and the game's clicks on it land where it is drawn.
#pragma once

#include <array>
#include <atomic>
#include <bit>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <string_view>
#include <utility>
#include <vector>

#include "ui_gamehud_core.h"

namespace kiln::uivalues::gamehud::parts {

// ---- the parts ----

// The game's hash of a scope name: FNV-1a 64 (the names are ASCII, so signed and unsigned bytes agree).
constexpr uint64_t fnv1a64(std::string_view s) {
    uint64_t h = 0xcbf29ce484222325ull;
    for (char c : s) {
        h ^= static_cast<uint64_t>(static_cast<unsigned char>(c));
        h *= 0x100000001b3ull;
    }
    return h;
}

// The homes: the play HUD's own scopes around a part whose scope the game's menu screens open too. The game draws its hotbar,
// and the oxygen and glider meter inside it, with one function. The play HUD calls it inside doActionbarHudLayer(); the
// inventory's Backpack calls it inside backpackRoot and a chest's screen inside actionbarContainer, laid out for those
// screens, and the game hit-tests the slots there by its own layout. The other parts are only opened by the play HUD.
// ui_game_hud_parts_sigdb_test.py checks both on every client build at hand.
struct HomeDef {
    const char* scope;
    uint64_t hash;
};
// kiln-game-value: kept: the game's UI scope name around the play HUD's hotbar (docs/kiln/services/game-hud.md "Menu screens"); the game passes its hash
inline constexpr std::array<HomeDef, 1> kHomes = {{{"doActionbarHudLayer()", fnv1a64("doActionbarHudLayer()")}}};
inline constexpr int kNoHome = -1, kActionbarHome = 0;

struct PartDef {
    const char* id;     // Kiln's short name (KilnUiGameHudPart::name)
    const char* scope;  // the game's UI scope name
    uint64_t hash;      // fnv1a64(scope): the game passes it with every open
    int home;           // the kHomes entry the part is edited and read inside; kNoHome: everywhere (the play HUD's alone)
};

constexpr PartDef make(const char* id, const char* scope, int home = kNoHome) { return PartDef{id, scope, fnv1a64(scope), home}; }

// In the order of KILN_UI_GAMEHUD_PART_*. Each scope is the outermost one that holds all the part's visuals (EMF's findings:
// moving or scaling an inner scope left panels behind).
// kiln-game-value: kept: the game's UI scope names (docs/kiln/services/game-hud.md, EMF re_ui_scopes.md); the game passes their hash
inline constexpr std::array<PartDef, KILN_UI_GAMEHUD_PART_COUNT> kParts = {{
    make("vitals", "playerStatusParent"),
    make("buffs", "buffRow"),
    make("hotbar", "doActionbar", kActionbarHome),
    make("compass", "compassSurvivalMeterParent"),
    make("shroud", "meterParent"),
    make("quests", "journalInfo"),
    make("oxygen", "headDiveAndGliderParent", kActionbarHome),
    make("loot", "lootLogRoot"),
    make("boss", "bossRoot"),
    make("crosshair", "crosshairAligner"),
    make("chat", "chatParent"),
    make("notifications", "notificationParent"),
    make("multitool", "multiToolRoot"),
    make("stamina_ring", "floatingResourceWidgetRoot"),
}};
static_assert(kParts.size() == KILN_UI_GAMEHUD_PART_COUNT);

// The UI space: the rectangle of this scope is the size of the HUD's canvas in UI units (default 1920x1080 until measured).
// kiln-game-value: kept: the game's UI scope name of the play HUD's space (the rectangle of this scope is the HUD's canvas)
inline constexpr const char* kUiSpaceScope = "doPlayStateUi()";
inline constexpr uint64_t kUiSpaceHash = fnv1a64(kUiSpaceScope);
inline constexpr int kNoPart = -1, kUiSpace = -2;
// find_scope's answer for home i (kHomes): kFirstHome - i
inline constexpr int kFirstHome = -3;
constexpr int home_scope(int home) { return kFirstHome - home; }
inline constexpr float kDefaultSpaceW = 1920.0f, kDefaultSpaceH = 1080.0f;  // the unit's own screen (kiln_ui_gamehud.h)
static_assert(kParts.size() + 1 + kHomes.size() < 32, "the lookup table below (32 slots) keeps a free slot");

namespace detail {
// 32 slots, linear probing on hash & 31; a slot holds a part index, kUiSpace, a home (home_scope) or kNoPart.
inline constexpr size_t kSlots = 32;
constexpr std::array<int8_t, kSlots> build_table() {
    std::array<int8_t, kSlots> t{};
    for (auto& v : t) v = static_cast<int8_t>(kNoPart);
    auto put = [&t](uint64_t h, int idx) {
        size_t s = static_cast<size_t>(h & (kSlots - 1));
        while (t[s] != static_cast<int8_t>(kNoPart)) s = (s + 1) & (kSlots - 1);
        t[s] = static_cast<int8_t>(idx);
    };
    for (size_t i = 0; i < kParts.size(); ++i) put(kParts[i].hash, static_cast<int>(i));
    put(kUiSpaceHash, kUiSpace);
    for (size_t i = 0; i < kHomes.size(); ++i) put(kHomes[i].hash, home_scope(static_cast<int>(i)));
    return t;
}
inline constexpr std::array<int8_t, kSlots> kTable = build_table();
}  // namespace detail

// The part with this scope-name hash, kUiSpace for the UI space, home_scope(i) for home i, else kNoPart. No locks, no
// allocation.
inline int find_scope(uint64_t hash) {
    if (hash == 0) return kNoPart;
    size_t s = static_cast<size_t>(hash & (detail::kSlots - 1));
    for (size_t n = 0; n < detail::kSlots; ++n, s = (s + 1) & (detail::kSlots - 1)) {
        const int v = detail::kTable[s];
        if (v == kNoPart) return kNoPart;
        if (v == kUiSpace) {
            if (hash == kUiSpaceHash) return kUiSpace;
        } else if (v <= kFirstHome) {
            if (kHomes[static_cast<size_t>(kFirstHome - v)].hash == hash) return v;
        } else if (kParts[static_cast<size_t>(v)].hash == hash) {
            return v;
        }
    }
    return kNoPart;
}

// ---- the edits ----

inline constexpr float kScaleMin = 0.5f, kScaleMax = 2.0f;
inline constexpr float kHideShift = 20000.0f;  // a hidden part's node moves this far up and left
inline constexpr float kMoveMax = static_cast<float>(KILN_UI_GAMEHUD_PART_MOVE_MAX);

struct Edit {
    float dx = 0, dy = 0, scale = 1;  // UI units, scale as it is applied (1 where scale is not ready)
    bool hidden = false;
    bool outline = false;  // the game's own debug outline
    bool set = false;      // the edit list names this part
    // moved, hidden or scaled: what KILN_UI_GAMEHUD_PART_EDITED says (the outline alone is not an edit of the part)
    bool edited() const { return set && (dx != 0 || dy != 0 || hidden || scale != 1); }
};

struct EditSnapshot {
    bool active = false;  // false: the hooks change nothing
    std::array<Edit, KILN_UI_GAMEHUD_PART_COUNT> edits{};
    uint64_t serial = 0;
};

// The edit list as the detours' snapshot, or why not: INVALID_ARGUMENT for a NULL list with a count, a count above the
// parts, an unknown id, an id twice, a number that is not finite, a move beyond +-KILN_UI_GAMEHUD_PART_MOVE_MAX units, a
// scale outside 0.5..2, a reserved field that is not 0 or an unknown flag. Nothing is kept on a refusal. `scale_ready` false:
// a scale in range is accepted and applied as 1.
inline KilnResult validate_edits(const KilnUiGameHudPartEdit* edits, uint32_t count, bool scale_ready, EditSnapshot* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    if (count && !edits) return KILN_ERR_INVALID_ARGUMENT;
    if (count > KILN_UI_GAMEHUD_PART_COUNT) return KILN_ERR_INVALID_ARGUMENT;
    EditSnapshot snap;
    for (uint32_t i = 0; i < count; ++i) {
        const KilnUiGameHudPartEdit& e = edits[i];
        if (e.id >= KILN_UI_GAMEHUD_PART_COUNT || snap.edits[e.id].set) return KILN_ERR_INVALID_ARGUMENT;
        if (e.reserved || (e.flags & ~(KILN_UI_GAMEHUD_PART_HIDDEN | KILN_UI_GAMEHUD_PART_OUTLINE))) return KILN_ERR_INVALID_ARGUMENT;
        if (!std::isfinite(e.dx) || !std::isfinite(e.dy) || !std::isfinite(e.scale)) return KILN_ERR_INVALID_ARGUMENT;
        if (std::fabs(e.dx) > kMoveMax || std::fabs(e.dy) > kMoveMax) return KILN_ERR_INVALID_ARGUMENT;
        if (!(e.scale >= kScaleMin && e.scale <= kScaleMax)) return KILN_ERR_INVALID_ARGUMENT;
        Edit& d = snap.edits[e.id];
        d.dx = e.dx;
        d.dy = e.dy;
        d.scale = scale_ready ? e.scale : 1.0f;
        d.hidden = (e.flags & KILN_UI_GAMEHUD_PART_HIDDEN) != 0;
        d.outline = (e.flags & KILN_UI_GAMEHUD_PART_OUTLINE) != 0;
        d.set = true;
    }
    snap.active = count != 0;
    *out = snap;
    return KILN_OK;
}

// What the game's UI hooks read: an immutable snapshot of the edits, published by set_part_edits. The detours take no lock
// and allocate nothing: they load one pointer. A writer frees an old snapshot only kGraceMs after it retired, far longer
// than a detour holds a pointer (microseconds). (EMF's SnapshotBox.)
template <class T>
class SnapshotBox {
public:
    static constexpr uint64_t kGraceMs = 2000;

    explicit SnapshotBox(T first = T{}) : current_(new T(std::move(first))) {}
    SnapshotBox(const SnapshotBox&) = delete;
    SnapshotBox& operator=(const SnapshotBox&) = delete;
    ~SnapshotBox() {
        delete current_.load(std::memory_order_relaxed);
        for (auto& r : retired_) delete r.first;
    }

    // Any thread; never null.
    const T* current() const noexcept { return current_.load(std::memory_order_acquire); }

    // Writers only, serialised by the caller. The old snapshot retires at now_ms.
    void publish(T next, uint64_t now_ms) {
        const T* fresh = new T(std::move(next));
        const T* old = current_.exchange(fresh, std::memory_order_acq_rel);
        retired_.emplace_back(old, now_ms);
        collect(now_ms);
    }

    // Frees what retired at least kGraceMs before now_ms; returns how many are still retired.
    size_t collect(uint64_t now_ms) {
        size_t keep = 0;
        for (size_t i = 0; i < retired_.size(); ++i) {
            if (now_ms >= retired_[i].second && now_ms - retired_[i].second >= kGraceMs) {
                delete retired_[i].first;
            } else {
                retired_[keep++] = retired_[i];
            }
        }
        retired_.resize(keep);
        return keep;
    }

    size_t retired() const { return retired_.size(); }

private:
    std::atomic<const T*> current_;
    std::vector<std::pair<const T*, uint64_t>> retired_;
};

// ---- the game's memory, and the layout of what Kiln touches in it ----

// The guarded copies of the host (env().read and env().write in production): false = the address is not readable (or not
// writable) now. Nothing here dereferences a game pointer itself.
struct Mem {
    bool (*read)(void* dst, uintptr_t src, size_t n) = nullptr;
    bool (*write)(uintptr_t dst, const void* src, size_t n) = nullptr;
    explicit operator bool() const { return read && write; }
};
template <class T>
bool rd(const Mem& m, uintptr_t at, T* out) {
    return at != 0 && m.read(out, at, sizeof(T));
}
template <class T>
bool wr(const Mem& m, uintptr_t at, const T& v) {
    return at != 0 && m.write(at, &v, sizeof(T));
}

// Every number from sigdb (ui/scope.node, ui/scope.outline, ui/node.pos, ui/node.rect; for scale also ui/node.owner,
// ui/owner.ctx, ui/ctx.*, ui/xform.entry_size, ui/dl.*).
struct Layout {
    int64_t scope_node = 0, scope_outline = 0;                // in the scope: the layout node (pointer), the debug outline byte
    int64_t node_pos = 0, node_rect = 0;                      // in the node: the position {x, y}, the laid-out rectangle {x, y, w, h}
    int64_t node_owner = 0, owner_ctx = 0;                    // node -> owner -> drawing context
    int64_t ctx_kind = 0, ctx_kind_draw = 0;                  // a dword in the context, and its value for a drawing context
    int64_t ctx_draw_list = 0, ctx_clip = 0;                  // the draw list (pointer), the clip area {x, y, w, h}
    int64_t ctx_xforms = 0, ctx_xform_index = 0, ctx_xform_count = 0;  // entries (pointer), u16 index stack (pointer), count (u64)
    int64_t xform_entry = 0;                                  // bytes of one transform entry
    int64_t dl_xform_index = 0, dl_xform_flag = 0;            // in the draw list: the current transform index (u16), a flag byte
};

namespace detail {
struct Span {
    int64_t at, len;
};
// Every span is inside a plausible block and none of them overlaps another.
template <size_t N>
bool disjoint(const std::array<Span, N>& s, int64_t limit) {
    for (size_t i = 0; i < N; ++i) {
        if (s[i].at <= 0 || s[i].at + s[i].len > limit) return false;
        for (size_t j = i + 1; j < N; ++j)
            if (s[i].at < s[j].at + s[j].len && s[j].at < s[i].at + s[i].len) return false;
    }
    return true;
}
// kiln-game-value: not a game value: Kiln's bound on a plausible offset into any one game struct (a layout guard, not a layout)
inline constexpr int64_t kBlock = 0x100000;
}  // namespace detail

// The move and hide numbers fit: inside the scope (a pointer and a byte apart) and inside the node (the position and the
// rectangle apart).
inline bool fits_move(const Layout& l) {
    if (!detail::disjoint<2>({{{l.scope_node, 8}, {l.scope_outline, 1}}}, 0x1000)) return false;
    return detail::disjoint<2>({{{l.node_pos, 8}, {l.node_rect, 16}}}, detail::kBlock);
}

// The scale numbers fit too: nothing in the node, the owner or the drawing context overlaps another, a drawing context's
// kind is a small number, an entry holds the three floats and its stride is a whole number of them, and the draw list's
// index (a word) and flag (a byte) are apart.
inline bool fits_scale(const Layout& l) {
    if (!fits_move(l)) return false;
    if (!detail::disjoint<3>({{{l.node_pos, 8}, {l.node_rect, 16}, {l.node_owner, 8}}}, detail::kBlock)) return false;
    if (l.owner_ctx <= 0 || l.owner_ctx + 8 > 0x1000) return false;
    if (!detail::disjoint<6>({{{l.ctx_kind, 4},
                               {l.ctx_draw_list, 8},
                               {l.ctx_clip, 16},
                               {l.ctx_xforms, 8},
                               {l.ctx_xform_index, 8},
                               {l.ctx_xform_count, 8}}},
                             detail::kBlock))
        return false;
    if (l.ctx_kind_draw <= 0 || l.ctx_kind_draw > 0xFF) return false;
    if (l.xform_entry < 12 || l.xform_entry > 64 || l.xform_entry % 4) return false;
    return detail::disjoint<2>({{{l.dl_xform_index, 2}, {l.dl_xform_flag, 1}}}, detail::kBlock);
}

// ---- the scale maths (EMF's scale.cpp) ----

struct Xform {
    float scale = 1, tx = 0, ty = 0;  // screen = scale * p + t
};
struct Anchor {
    float ax = 0.5f, ay = 0.5f;  // 0 = left/top edge, 0.5 = centre, 1 = right/bottom edge
};

inline bool all_finite(const float* v, int n) {
    for (int i = 0; i < n; ++i)
        if (!std::isfinite(v[i])) return false;
    return true;
}

// The screen edge (or centre) the rectangle's centre is nearest, by thirds of the layer's clip area; the centre when the
// area is not usable. rect and area are {x, y, w, h}.
inline Anchor auto_anchor(const float rect[4], const float area[4]) {
    Anchor a;
    if (!all_finite(rect, 4) || !all_finite(area, 4) || !(area[2] > 1.0f) || !(area[3] > 1.0f)) return a;
    const float fx = (rect[0] + rect[2] * 0.5f - area[0]) / area[2];
    const float fy = (rect[1] + rect[3] * 0.5f - area[1]) / area[3];
    a.ax = fx < 1.0f / 3 ? 0.0f : fx > 2.0f / 3 ? 1.0f : 0.5f;
    a.ay = fy < 1.0f / 3 ? 0.0f : fy > 2.0f / 3 ? 1.0f : 0.5f;
    return a;
}
// The point on the rectangle: ox = x + w*ax, oy = y + h*ay.
inline void anchor_point(const float rect[4], Anchor a, float* ox, float* oy) {
    *ox = rect[0] + rect[2] * a.ax;
    *oy = rect[1] + rect[3] * a.ay;
}
// {S*s, tx + S*ox*(1-s), ty + S*oy*(1-s)} for the stack's top {S, tx, ty}.
inline Xform scaled_about(const Xform& top, float s, float ox, float oy) {
    return Xform{top.scale * s, top.tx + top.scale * ox * (1 - s), top.ty + top.scale * oy * (1 - s)};
}
// The scale is above 0 and every field is finite.
inline bool usable_top(const Xform& t) { return t.scale > 0 && std::isfinite(t.scale) && std::isfinite(t.tx) && std::isfinite(t.ty); }
enum class PopCheck { Pop, Mismatch };
// Pop only when the count now is exactly one above the depth at the push.
inline PopCheck check_pop(uint64_t count_now, uint64_t depth_at_push) {
    return count_now == depth_at_push + 1 ? PopCheck::Pop : PopCheck::Mismatch;
}

struct ScalePush {
    uintptr_t layer = 0;
    uint64_t depth = 0;
    bool pushed = false;
};

// ---- the tracker ----

struct OpenScope {
    uintptr_t scope = 0;
    uintptr_t node = 0;
    int part = kNoPart;
    ScalePush push;
};

// The scopes opened and not yet closed that Kiln tracks; one per thread (thread_local in the engine).
class ScopeTracker {
public:
    static constexpr int kDepth = 32;
    bool has_room() const { return depth_ < kDepth; }
    void opened(const OpenScope& s) {  // ignored when full (the caller checks has_room before it pushes a transform)
        if (depth_ >= kDepth) return;
        stack_[depth_++] = s;
    }
    struct Closed {
        bool found = false;
        OpenScope scope;
        OpenScope dropped[16];
        int dropped_count = 0;
    };
    // An entry with this scope among the ones closed() looks at: the close of any other scope needs nothing of the game.
    bool holds(uintptr_t scope) const {
        for (int i = depth_ - 1; i >= 0 && i >= depth_ - 16; --i)
            if (stack_[i].scope == scope) return true;
        return false;
    }
    // An open entry of this part (or home_scope) anywhere in the tracker.
    bool inside(int part) const {
        for (int i = 0; i < depth_; ++i)
            if (stack_[i].part == part) return true;
        return false;
    }
    // The innermost entry with this scope and node (any node when match_node is false: the node could not be read), removed
    // with the entries above it (opens that never closed; looked for at most 16 deep). found = false when the scope is not
    // tracked.
    Closed closed(uintptr_t scope, uintptr_t node, bool match_node = true) {
        Closed c;
        for (int i = depth_ - 1; i >= 0 && i >= depth_ - 16; --i) {
            if (stack_[i].scope == scope && (!match_node || stack_[i].node == node)) {
                c.found = true;
                c.scope = stack_[i];
                for (int j = i + 1; j < depth_ && c.dropped_count < 16; ++j) c.dropped[c.dropped_count++] = stack_[j];
                depth_ = i;
                return c;
            }
        }
        return c;
    }
    int depth() const { return depth_; }
    const OpenScope& at(int i) const { return stack_[i]; }  // 0 <= i < depth(): the outermost first
    void clear() { depth_ = 0; }

private:
    OpenScope stack_[kDepth];
    int depth_ = 0;
};

// What this node's position was after the last write: the game resets it on the first touch of a frame.
struct WroteGuard {
    uintptr_t node = 0;
    float x = 0, y = 0;
    bool valid = false;
};

enum class Pos { Unchanged, Wrote, Fault };

// Adds the offset (units) to the node's position, once per reset by the game; hidden also subtracts kHideShift. A default
// edit writes nothing. Wrote: it wrote. Fault: the position could not be read or written.
inline Pos apply_position(const Mem& m, uintptr_t node, int64_t pos_off, float dx, float dy, bool hidden, WroteGuard& guard) {
    if (dx == 0 && dy == 0 && !hidden) {
        guard.valid = false;
        return Pos::Unchanged;
    }
    const uintptr_t at = node + static_cast<uintptr_t>(pos_off);
    float pos[2];
    if (!m.read(pos, at, sizeof pos)) return Pos::Fault;
    if (guard.valid && guard.node == node && std::memcmp(&pos[0], &guard.x, sizeof(float)) == 0 &&
        std::memcmp(&pos[1], &guard.y, sizeof(float)) == 0)
        return Pos::Unchanged;  // the game has not reset the inputs since the last write
    pos[0] += dx;
    pos[1] += dy;
    if (hidden) {
        pos[0] -= kHideShift;
        pos[1] -= kHideShift;
    }
    if (!m.write(at, pos, sizeof pos)) return Pos::Fault;
    guard.node = node;
    guard.x = pos[0];
    guard.y = pos[1];
    guard.valid = true;
    return Pos::Wrote;
}

// ---- readers' view ----

struct PartLive {
    bool seen = false;
    bool drawn = false;  // closed in the last completed UI frame
    float rect[4] = {};  // UI units, as the game laid it out last, without Kiln's edit
};

// ---- the engine ----

// One per game build in use: the detours' bodies and what the readers see. A body that cannot read or write the game's memory
// turns the engine off (fault()); the transforms it pushed are still popped.
class Engine {
public:
    using PushFn = bool (*)(uintptr_t layer, const float* xform);  // true: the game's push ran
    using PopFn = bool (*)(uintptr_t layer);                       // true: the game's pop ran

    Engine() = default;
    Engine(const Engine&) = delete;
    Engine& operator=(const Engine&) = delete;

    // The layout and the game's memory; scale needs fits_scale and both transform functions. False (nothing on): the move
    // numbers do not fit or there is no memory.
    bool configure(const Layout& l, bool scale, const Mem& mem, PushFn push, PopFn pop) {
        on_.store(false, std::memory_order_relaxed);
        scale_on_.store(false, std::memory_order_relaxed);
        if (!mem || !fits_move(l)) return false;
        l_ = l;
        mem_ = mem;
        push_ = push;
        pop_ = pop;
        const bool sc = scale && push && pop && fits_scale(l);
        fault_.store(0, std::memory_order_relaxed);
        scale_off_.store(false, std::memory_order_relaxed);
        scale_ok_ = sc;
        scale_on_.store(sc, std::memory_order_release);
        on_.store(true, std::memory_order_release);
        return true;
    }

    bool on() const { return on_.load(std::memory_order_acquire) && fault_.load(std::memory_order_relaxed) == 0; }
    // Scale is configured and has not turned itself off (a pop that did not match, a push that was lost).
    bool scale_on() const {
        return on() && scale_on_.load(std::memory_order_acquire) && !scale_off_.load(std::memory_order_relaxed);
    }
    bool scale_configured() const { return scale_ok_; }
    uint32_t fault_code() const { return fault_.load(std::memory_order_relaxed); }

    // Why the engine went off, once: 1 a game read or write failed, 2 a transform stack did not match (scale off). 0: nothing
    // new. For the service's cold paths to log (the detours never do).
    uint32_t take_notice() {
        if (fault_.load(std::memory_order_relaxed) && !noticed_fault_.exchange(true)) return 1;
        if (scale_off_.load(std::memory_order_relaxed) && !noticed_scale_.exchange(true)) return 2;
        return 0;
    }

    // ---- the edits ----
    KilnResult set_edits(const KilnUiGameHudPartEdit* edits, uint32_t count, uint64_t now_ms) {
        EditSnapshot snap;
        // scale as it is now: off where it was never configured and where it turned itself off (prepare no longer reports it)
        const KilnResult r = validate_edits(edits, count, scale_on(), &snap);
        if (r != KILN_OK) return r;
        std::lock_guard lk(set_mu_);
        snap.serial = ++serial_;
        box_.publish(snap, now_ms);
        return KILN_OK;
    }
    const EditSnapshot* snapshot() const { return box_.current(); }

    // ---- what the readers see ----
    PartLive live(size_t part) const {
        PartLive out;
        if (part >= KILN_UI_GAMEHUD_PART_COUNT) return out;
        const Live& v = live_[part];
        out.seen = v.seen.load(std::memory_order_relaxed);
        const uint64_t done = frames_.load(std::memory_order_relaxed);
        out.drawn = done != 0 && (v.drawn_last.load(std::memory_order_relaxed) == done ||
                                  v.drawn_prev.load(std::memory_order_relaxed) == done);
        const auto a = unpack2(v.rect_a.load(std::memory_order_relaxed)), b = unpack2(v.rect_b.load(std::memory_order_relaxed));
        out.rect[0] = a[0];
        out.rect[1] = a[1];
        out.rect[2] = b[0];
        out.rect[3] = b[1];
        return out;
    }
    // The UI space {w, h}: the default until the space scope's rectangle was read.
    std::array<float, 2> space() const {
        const uint64_t v = space_.load(std::memory_order_relaxed);
        return v ? unpack2(v) : std::array<float, 2>{kDefaultSpaceW, kDefaultSpaceH};
    }
    bool space_measured() const { return space_.load(std::memory_order_relaxed) != 0; }
    uint64_t frames() const { return frames_.load(std::memory_order_relaxed); }

    // A game UI frame is over (the service calls it from the frame's end, on the UI thread). Every scope the game opened in
    // the frame has closed by then, so a part still in this thread's tracker was opened while its close went unseen (the taps
    // came in between, or the game ended the scope another way). It is dropped: otherwise it would stay at the bottom of the
    // tracker for the session, an outer part of every part after it (its move taken out of their rectangles) and looked for
    // at every close. A transform pushed for it can no longer be matched: scale turns off.
    void frame_end() {
        ScopeTracker& tr = tracker();
        for (int i = 0; i < tr.depth(); ++i) scale_lost(tr.at(i).push);
        tr.clear();
        PendingPops& pp = pending();
        for (int i = 0; i < pp.n; ++i) scale_lost(pp.at[i].push);
        pp.n = 0;
        frames_.fetch_add(1, std::memory_order_relaxed);
    }

    // ---- the detours' bodies ----

    // After the game's open: the scope is filled in. name_info = the game's {utf8, len, fnv1a64}.
    void after_open(uintptr_t scope, uintptr_t name_info, const EditSnapshot* snap) {
        if (!on() || !scope || !name_info) return;
        TextView name{};
        if (!rd(mem_, name_info, &name)) return fail();
        const int part = find_scope(name.fnv);
        if (part == kNoPart) return;
        uintptr_t node = 0;
        if (!rd(mem_, scope + static_cast<uintptr_t>(l_.scope_node), &node)) return fail();
        if (!node) return;
        if (part == kUiSpace) {
            float r[4];
            if (!read_rect(node, r)) return fail();
            if (std::isfinite(r[2]) && std::isfinite(r[3]) && r[2] > 0 && r[3] > 0) space_.store(pack2(r[2], r[3]), std::memory_order_relaxed);
            return;
        }
        ScopeTracker& tr = tracker();
        if (part <= kFirstHome) {  // a home: tracked until its close, edits nothing itself
            tr.opened(OpenScope{scope, node, part, {}});
            return;
        }
        // A part with a home outside it is a menu screen's copy (the hotbar in the inventory or a chest's screen): nothing
        // is written, pushed or read, so the game draws it where it lays it out and its clicks land where it is drawn. Also
        // when the home's open was not tracked (the taps came in between, the tracker was full): the game's place.
        const int home = kParts[static_cast<size_t>(part)].home;
        if (home != kNoHome && !tr.inside(home_scope(home))) return;
        live_[part].seen.store(true, std::memory_order_relaxed);
        if (!tr.has_room()) return;
        OpenScope os;
        os.scope = scope;
        os.node = node;
        os.part = part;
        if (snap && snap->active) {
            const Edit& ed = snap->edits[static_cast<size_t>(part)];
            if (ed.set) {
                if (!ed.hidden && ed.scale != 1.0f) os.push = scale_open(node, ed.scale);  // popped after its close
                if (ed.outline && !wr(mem_, scope + static_cast<uintptr_t>(l_.scope_outline), uint8_t{1})) fail();
            }
        }
        tr.opened(os);
    }

    // Just before the game's close: the part's rectangle is read, then its position edit is written (the game takes the
    // position at the close). A transform pushed for a part is remembered for after_close, also while off: a pushed transform
    // is still popped. The close of a scope that is not a tracked part (most closes, the ones inside a part too) reads nothing.
    void before_close(uintptr_t scope, const EditSnapshot* snap) {
        ScopeTracker& tr = tracker();
        if (!mem_ || !scope || !tr.holds(scope)) return;
        uintptr_t node = 0;
        const bool node_read = rd(mem_, scope + static_cast<uintptr_t>(l_.scope_node), &node);
        if (!node_read) fail();  // off; what was pushed for this scope is still popped (the scope alone tells it then)
        ScopeTracker::Closed c = tr.closed(scope, node, node_read);
        for (int i = 0; i < c.dropped_count; ++i) scale_lost(c.dropped[i].push);
        if (!c.found) return;
        const int part = c.scope.part;
        if (c.scope.push.pushed) {
            PendingPops& pp = pending();
            if (pp.n < PendingPops::kMax) pp.at[pp.n++] = {scope, c.scope.push};
            else scale_lost(c.scope.push);
        }
        if (part < 0 || static_cast<size_t>(part) >= KILN_UI_GAMEHUD_PART_COUNT || !node || !on()) return;
        float r[4];
        if (!read_rect(node, r)) return fail();
        Live& v = live_[part];
        // The rectangle is the last layout's: it holds what was written at the last close. Without Kiln's edit:
        // A part inside other parts is laid out inside them: their offsets, written at their own closes (after this one) in the
        // last frame, are in this rectangle too. An outer part's scale is a transform, not a layout number: nothing to take out.
        auto w = wrote_[static_cast<size_t>(part)];
        for (int i = 0; i < tr.depth(); ++i) {
            const int outer = tr.at(i).part;
            if (outer < 0 || static_cast<size_t>(outer) >= KILN_UI_GAMEHUD_PART_COUNT) continue;
            w[0] += wrote_[static_cast<size_t>(outer)][0];
            w[1] += wrote_[static_cast<size_t>(outer)][1];
        }
        r[0] -= w[0];
        r[1] -= w[1];
        if (all_finite(r, 4)) {
            v.rect_a.store(pack2(r[0], r[1]), std::memory_order_relaxed);
            v.rect_b.store(pack2(r[2], r[3]), std::memory_order_relaxed);
        }
        const uint64_t cur = frames_.load(std::memory_order_relaxed) + 1;  // the frame in progress
        const uint64_t last = v.drawn_last.load(std::memory_order_relaxed);
        if (last != cur) {
            v.drawn_prev.store(last, std::memory_order_relaxed);
            v.drawn_last.store(cur, std::memory_order_relaxed);
        }
        float dx = 0, dy = 0;
        bool hidden = false;
        if (snap && snap->active) {
            const Edit& ed = snap->edits[static_cast<size_t>(part)];
            if (ed.set) dx = ed.dx, dy = ed.dy, hidden = ed.hidden;
        }
        switch (apply_position(mem_, node, l_.node_pos, dx, dy, hidden, guard_[static_cast<size_t>(part)])) {
            case Pos::Wrote: {
                // what the layout holds next frame: the move, and the hide's shift up and left
                const float shift = hidden ? -kHideShift : 0.0f;
                wrote_[static_cast<size_t>(part)] = {dx + shift, dy + shift};
                break;
            }
            case Pos::Unchanged:
                if (dx == 0 && dy == 0 && !hidden) wrote_[static_cast<size_t>(part)] = {0, 0};
                break;
            case Pos::Fault:
                fail();
                break;
        }
    }

    // Right after the game's close: pops what before_close found pushed. `unwinding`: the close did not return.
    void after_close(uintptr_t scope, bool unwinding) {
        PendingPops& pp = pending();
        for (int i = pp.n - 1; i >= 0; --i) {
            if (pp.at[i].scope != scope) continue;
            const ScalePush p = pp.at[i].push;
            for (int j = i; j + 1 < pp.n; ++j) pp.at[j] = pp.at[j + 1];
            --pp.n;
            if (unwinding) scale_lost(p);
            else scale_close(p);
            return;
        }
    }

    // ---- the scale (EMF's scale.cpp) ----

    // The drawing context of a node, 0 when it has none: [[node + node_owner] + owner_ctx], of the drawing kind and with a
    // draw list.
    uintptr_t layer_of(uintptr_t node) {
        if (!node) return 0;
        uintptr_t owner = 0, layer = 0, dl = 0;
        int32_t kind = 0;
        if (!rd(mem_, node + static_cast<uintptr_t>(l_.node_owner), &owner)) return fail(), 0;
        if (!owner) return 0;
        if (!rd(mem_, owner + static_cast<uintptr_t>(l_.owner_ctx), &layer)) return fail(), 0;
        if (!layer) return 0;
        if (!rd(mem_, layer + static_cast<uintptr_t>(l_.ctx_kind), &kind)) return fail(), 0;
        if (kind != static_cast<int32_t>(l_.ctx_kind_draw)) return 0;
        if (!rd(mem_, layer + static_cast<uintptr_t>(l_.ctx_draw_list), &dl)) return fail(), 0;
        return dl ? layer : 0;
    }

    // The stack's top (identity when empty) and its depth; false when it cannot be read or the top is not usable.
    bool read_top(uintptr_t layer, Xform* top, uint64_t* depth) {
        uint64_t count = 0;
        if (!rd(mem_, layer + static_cast<uintptr_t>(l_.ctx_xform_count), &count)) return fail(), false;
        *depth = count;
        *top = Xform{};
        if (count == 0) return true;
        if (count > 0xFFFF) return false;  // the index stack holds u16 entries
        uintptr_t index = 0, entries = 0;
        if (!rd(mem_, layer + static_cast<uintptr_t>(l_.ctx_xform_index), &index) ||
            !rd(mem_, layer + static_cast<uintptr_t>(l_.ctx_xforms), &entries))
            return fail(), false;
        if (!index || !entries) return false;
        uint16_t idx = 0;
        if (!rd(mem_, index + (count - 1) * sizeof(uint16_t), &idx)) return fail(), false;
        float e[3];
        if (!mem_.read(e, entries + static_cast<uintptr_t>(idx) * static_cast<uintptr_t>(l_.xform_entry), sizeof e)) return fail(), false;
        const Xform t{e[0], e[1], e[2]};
        if (!usable_top(t)) return false;
        *top = t;
        return true;
    }

    // After the pop that emptied the stack: the draw list's transform index and flag back to 0.
    void clear_emptied_index(uintptr_t layer) {
        uintptr_t dl = 0;
        if (!rd(mem_, layer + static_cast<uintptr_t>(l_.ctx_draw_list), &dl) || !dl) return fail();
        if (!wr(mem_, dl + static_cast<uintptr_t>(l_.dl_xform_index), uint16_t{0}) ||
            !wr(mem_, dl + static_cast<uintptr_t>(l_.dl_xform_flag), uint8_t{0}))
            fail();
    }

    // After the game's open: pushes the scaled transform, or returns {} (scale 1 or out of range, scale off, no UI layer, a
    // rectangle or top that is not usable).
    ScalePush scale_open(uintptr_t node, float s) {
        if (s == 1.0f || !(s >= kScaleMin && s <= kScaleMax)) return {};
        if (!scale_usable()) return {};
        const uintptr_t layer = layer_of(node);
        if (!layer) return {};
        float rect[4], area[4];
        if (!read_rect(node, rect)) return fail(), ScalePush{};  // last frame's layout: stable from frame to frame
        if (!all_finite(rect, 4)) return {};
        Xform top;
        uint64_t depth = 0;
        if (!read_top(layer, &top, &depth)) return {};
        if (!mem_.read(area, layer + static_cast<uintptr_t>(l_.ctx_clip), sizeof area)) return fail(), ScalePush{};
        float ox = 0, oy = 0;
        anchor_point(rect, auto_anchor(rect, area), &ox, &oy);
        const Xform x = scaled_about(top, s, ox, oy);
        const float xf[3] = {x.scale, x.tx, x.ty};
        if (!push_(layer, xf)) return fail(), ScalePush{};
        pushes_.fetch_add(1, std::memory_order_relaxed);
        return ScalePush{layer, depth, true};
    }

    // After the game's close: pops what scale_open pushed, only when the stack stands exactly one above where it was.
    // Otherwise scale turns off for the session. Pops while the engine is off, too.
    void scale_close(const ScalePush& p) {
        if (!p.pushed || !p.layer) return;
        uint64_t count = 0;
        if (!pop_ || !rd(mem_, p.layer + static_cast<uintptr_t>(l_.ctx_xform_count), &count) ||
            check_pop(count, p.depth) == PopCheck::Mismatch) {
            scale_off_.store(true, std::memory_order_relaxed);
            mismatches_.fetch_add(1, std::memory_order_relaxed);
            return;
        }
        if (!pop_(p.layer)) return fail();
        pops_.fetch_add(1, std::memory_order_relaxed);
        if (p.depth == 0) clear_emptied_index(p.layer);
    }

    // A scope with a push was dropped without its close: scale turns off.
    void scale_lost(const ScalePush& p) {
        if (!p.pushed) return;
        scale_off_.store(true, std::memory_order_relaxed);
        mismatches_.fetch_add(1, std::memory_order_relaxed);
    }

    uint64_t pushes() const { return pushes_.load(std::memory_order_relaxed); }
    uint64_t pops() const { return pops_.load(std::memory_order_relaxed); }
    uint64_t mismatches() const { return mismatches_.load(std::memory_order_relaxed); }
    bool scale_turned_off() const { return scale_off_.load(std::memory_order_relaxed); }

    // This thread's tracker and the transforms it still has to pop (public for the tests).
    static ScopeTracker& tracker() {
        static thread_local ScopeTracker t;
        return t;
    }

    // Live info, guards, the tracker, the fault and the scale's counters (the edits stay).
    void reset_for_tests() {
        for (auto& v : live_) {
            v.seen = false;
            v.drawn_last = 0;
            v.drawn_prev = 0;
            v.rect_a = 0;
            v.rect_b = 0;
        }
        space_ = 0;
        frames_ = 0;
        for (auto& g : guard_) g = WroteGuard{};
        for (auto& w : wrote_) w = {0, 0};
        tracker().clear();
        pending().n = 0;
        fault_ = 0;
        scale_off_ = false;
        noticed_fault_ = noticed_scale_ = false;
        pushes_ = pops_ = mismatches_ = 0;
    }

private:
    struct Live {
        std::atomic<bool> seen{false};
        std::atomic<uint64_t> drawn_last{0}, drawn_prev{0};  // the UI frame (in progress when set) that closed the part
        std::atomic<uint64_t> rect_a{0}, rect_b{0};          // x,y and w,h as float pairs
    };
    struct PendingPop {
        uintptr_t scope;
        ScalePush push;
    };
    // The pushes whose scope closed (before_close) and is not back yet (after_close): one list per thread.
    struct PendingPops {
        static constexpr int kMax = ScopeTracker::kDepth;
        PendingPop at[kMax];
        int n = 0;
    };
    static PendingPops& pending() {
        static thread_local PendingPops p;
        return p;
    }

    static uint64_t pack2(float a, float b) { return std::bit_cast<uint64_t>(std::array<float, 2>{a, b}); }
    static std::array<float, 2> unpack2(uint64_t v) { return std::bit_cast<std::array<float, 2>>(v); }

    bool scale_usable() const { return scale_ok_ && scale_on_.load(std::memory_order_acquire) && !scale_off_.load(std::memory_order_relaxed); }
    bool read_rect(uintptr_t node, float out[4]) { return mem_.read(out, node + static_cast<uintptr_t>(l_.node_rect), 4 * sizeof(float)); }
    void fail() {
        fault_.store(1, std::memory_order_relaxed);
        on_.store(false, std::memory_order_relaxed);
    }

    Layout l_{};
    Mem mem_{};
    PushFn push_ = nullptr;
    PopFn pop_ = nullptr;
    bool scale_ok_ = false;
    std::atomic<bool> on_{false}, scale_on_{false}, scale_off_{false};
    std::atomic<uint32_t> fault_{0};
    std::atomic<bool> noticed_fault_{false}, noticed_scale_{false};
    Live live_[KILN_UI_GAMEHUD_PART_COUNT];
    std::atomic<uint64_t> space_{0};  // w, h as a float pair; 0 = not measured
    std::atomic<uint64_t> frames_{0};
    WroteGuard guard_[KILN_UI_GAMEHUD_PART_COUNT];  // only the UI thread writes
    std::array<float, 2> wrote_[KILN_UI_GAMEHUD_PART_COUNT]{};  // the offset the last close wrote (layout units)
    std::atomic<uint64_t> pushes_{0}, pops_{0}, mismatches_{0};
    std::mutex set_mu_;
    uint64_t serial_ = 0;
    SnapshotBox<EditSnapshot> box_;
};

// The map edge is visible to readers but never indexes the play scope table, live state or edit mask.
static_assert(KILN_UI_GAMEHUD_PART_COUNT == KILN_UI_GAMEHUD_PART_MAP_EDGE);
inline KilnResult copy_rows(const Engine& engine, KilnUiGameHudPart* out, uint32_t cap, uint32_t* count, bool edge_hidden,
                            const uint32_t* message_flags = nullptr) {
    const EditSnapshot* snap = engine.snapshot();
    const uint32_t n = cap < KILN_UI_GAMEHUD_PART_COUNT ? cap : KILN_UI_GAMEHUD_PART_COUNT;
    for (uint32_t i = 0; i < n; ++i) {
        const PartLive v = engine.live(i);
        KilnUiGameHudPart& p = out[i];
        p = KilnUiGameHudPart{};
        p.size = sizeof(KilnUiGameHudPart);
        p.id = i;
        p.flags = (v.seen ? KILN_UI_GAMEHUD_PART_SEEN : 0u) | (v.drawn ? KILN_UI_GAMEHUD_PART_DRAWN : 0u) |
                  (snap->edits[i].edited() ? KILN_UI_GAMEHUD_PART_EDITED : 0u);
        p.x = v.rect[0];
        p.y = v.rect[1];
        p.w = v.rect[2];
        p.h = v.rect[3];
        p.name = KilnStr{kParts[i].id, std::strlen(kParts[i].id)};
    }
    *count = n;
    if (cap > KILN_UI_GAMEHUD_PART_MAP_EDGE) {
        auto& p = out[(*count)++];
        p = {};
        p.size = sizeof p;
        p.id = KILN_UI_GAMEHUD_PART_MAP_EDGE;
        p.name = KilnStr{"mapEdge", 7};
        if (edge_hidden) p.flags = KILN_UI_GAMEHUD_PART_EDITED;
    }
    if (message_flags && cap > KILN_UI_GAMEHUD_PART_SHROUD_MESSAGE) {
        auto& p = out[(*count)++];
        p = {};
        p.size = sizeof p;
        p.id = KILN_UI_GAMEHUD_PART_SHROUD_MESSAGE;
        p.name = KilnStr{"shroudMessage", 13};
        p.flags = *message_flags;
    }
    return cap < KILN_UI_GAMEHUD_PART_STAMINA_RING ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;  // 33.x reads 13
}

// ---- whole play-display opacity hold (ui.game_hud_play_hide, since mod API 0.2.80 (0.2.0-dev.33.37)) ----

struct PlayHideLayout {
    uintptr_t ui_app = 0;
    int64_t ui_data = -1;
    int64_t state_ui_state = -1;
    int64_t state_play = -1;
    int64_t play_hud_screen = -1;
    uint8_t ui_state_play = 7;  // KILN_UI_STATE_PLAY
    uint8_t hud_ingame = 1;     // keen::HudScreenType::InGame
};

inline bool fits_play_hide(const PlayHideLayout& l) {
    return l.ui_app != 0 && l.ui_data >= 0 && l.ui_data < detail::kBlock && l.state_ui_state >= 0 &&
           l.state_ui_state < detail::kBlock && l.state_play >= 0 && l.state_play < detail::kBlock &&
           l.play_hud_screen >= 0 && l.play_hud_screen < detail::kBlock;
}

// Pure host-testable rule behind the PlayStateUi outer opacity tap:
//  - When hide_game is false (the common case): returns false immediately with ZERO memory reads.
//  - When hide_game is true: reads UiApp -> ui.data -> *data -> state.ui_state / state.play -> play.hud_screen through
//    the guarded Mem. Only when ui_state == ui_state_play AND hud_screen == hud_ingame does it zero *opacity.
//    Menus, dialogs, pause menu, chat and death screen (drawn outside PlayStateUi) stay visible.
//  - Any guarded read failure turns play-hide off for the session and surfaces one notice for kiln.log.
class PlayHideEngine {
public:
    bool configure(const PlayHideLayout& l, const Mem& mem) {
        on_.store(false, std::memory_order_relaxed);
        if (!mem.read || !fits_play_hide(l)) return false;
        l_ = l;
        mem_ = mem;
        faulted_.store(false, std::memory_order_relaxed);
        noticed_fault_.store(false, std::memory_order_relaxed);
        hide_game_.store(false, std::memory_order_relaxed);
        hide_kiln_.store(false, std::memory_order_relaxed);
        on_.store(true, std::memory_order_release);
        return true;
    }

    bool on() const noexcept { return on_.load(std::memory_order_acquire) && !faulted_.load(std::memory_order_relaxed); }

    void set_hidden(bool hide_game, bool hide_kiln_overlay) noexcept {
        hide_game_.store(hide_game, std::memory_order_release);
        hide_kiln_.store(hide_kiln_overlay, std::memory_order_release);
    }

    bool hide_game() const noexcept { return on() && hide_game_.load(std::memory_order_acquire); }
    bool hide_kiln_overlay() const noexcept { return on() && hide_kiln_.load(std::memory_order_acquire); }

    bool take_fault_notice() noexcept {
        return faulted_.load(std::memory_order_relaxed) && !noticed_fault_.exchange(true, std::memory_order_relaxed);
    }

    // Returns true iff *opacity was overwritten with 0.0f.
    bool apply(float* opacity) noexcept {
        if (!opacity || !hide_game_.load(std::memory_order_acquire) || !on()) return false;
        uintptr_t app = 0, data = 0, state = 0, play = 0;
        uint8_t ui_state = 0, hud = 0;
        if (!rd(mem_, l_.ui_app, &app)) return fail(), false;
        if (!app) return false;
        if (!rd(mem_, app + static_cast<uintptr_t>(l_.ui_data), &data)) return fail(), false;
        if (!data) return false;
        if (!rd(mem_, data, &state)) return fail(), false;
        if (!state) return false;
        if (!rd(mem_, state + static_cast<uintptr_t>(l_.state_ui_state), &ui_state)) return fail(), false;
        if (ui_state != l_.ui_state_play) return false;
        if (!rd(mem_, state + static_cast<uintptr_t>(l_.state_play), &play)) return fail(), false;
        if (!play) return false;
        if (!rd(mem_, play + static_cast<uintptr_t>(l_.play_hud_screen), &hud)) return fail(), false;
        if (hud != l_.hud_ingame) return false;
        *opacity = 0.0f;
        return true;
    }

private:
    void fail() noexcept {
        faulted_.store(true, std::memory_order_relaxed);
        on_.store(false, std::memory_order_release);
    }

    PlayHideLayout l_{};
    Mem mem_{};
    std::atomic<bool> on_{false};
    std::atomic<bool> faulted_{false};
    std::atomic<bool> noticed_fault_{false};
    std::atomic<bool> hide_game_{false};
    std::atomic<bool> hide_kiln_{false};
};

}  // namespace kiln::uivalues::gamehud::parts
