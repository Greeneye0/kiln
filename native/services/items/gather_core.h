// SPDX-License-Identifier: MIT
// gate: binder inventoryState (kiln.gather portable core: the reward's lines through the listeners, the game's own weighted pick, stacks)
// Without Windows or game headers; host test: tests/gather_core_test.cpp (ASan/UBSan and TSan).
#pragma once

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <memory>
#include <mutex>
#include <vector>

#include "gather_mark.h"
#include "services/kiln_gather.h"

namespace kitems::gather {

using Line = KilnGatherLine;

// ---- the game's pick of one drop (docs/re/gathering.md 2) ----
struct Random {  // the program's state, two words
    uint32_t a = 0, b = 0;
};
// kiln-game-value: not a game value: the two multipliers of the well known multiply-with-carry generator
constexpr uint32_t kCarryA = 18000, kCarryB = 36969;

inline float random_between(Random* r, float lo, float hi) {
    if (!(lo < hi)) return lo;
    r->b = (r->b & 0xFFFFu) * kCarryB + (r->b >> 16);
    r->a = (r->a & 0xFFFFu) * kCarryA + (r->a >> 16);
    const uint32_t n = r->a + (r->b << 16);
    return static_cast<float>(static_cast<int64_t>(n)) * 0x1p-32f * (hi - lo) + lo;
}

// The index of the entry the game would take, or -1. weight_of(i) for i < n.
template <typename W>
int32_t pick(uint32_t n, Random* r, W weight_of, float total) {
    float at = random_between(r, 0.0f, total);
    for (uint32_t i = 0; i < n; ++i) {
        const float w = weight_of(i);
        if (w >= at) return static_cast<int32_t>(i);
        at -= w;
    }
    return -1;
}

template <typename W>
int32_t pick(uint32_t n, Random* r, W weight_of) {
    float total = 0;
    for (uint32_t i = 0; i < n; ++i) total += weight_of(i);
    return pick(n, r, weight_of, total);
}

// ---- stacks ----
// Hands out `amount` as pieces of one stack each. More than `room` pieces: they get bigger, up to `biggest`. Returns what does
// not fit even then (0 nearly always).
template <typename F>
uint64_t split(uint32_t amount, uint32_t stack, uint32_t biggest, uint32_t room, F out) {
    if (!amount) return 0;
    if (!room) return amount;
    uint64_t piece = std::max<uint32_t>(1, std::min(stack, biggest));
    if ((amount + piece - 1) / piece > room) piece = std::min<uint64_t>(biggest, (static_cast<uint64_t>(amount) + room - 1) / room);
    uint64_t left = amount;
    for (uint32_t i = 0; left && i < room; ++i) {
        const auto now = static_cast<uint32_t>(std::min(left, piece));
        out(now);
        left -= now;
    }
    return left;
}

constexpr uint32_t kPieces = 256;  // stack growth threshold, not a limit on reward lines

struct Piece {
    int32_t origin = -1;  // the game's line, -1: added
    uint32_t change = KILN_GATHER_KEEP;
    uint32_t item = 0, amount = 0;
    uint8_t pickup_level = 0, pickup_rarity = 0;
};
struct Plan {
    std::vector<Piece> pieces;
    uint64_t left_out = 0;    // a loose reward that cannot fit in the mark table, even with full pieces
    uint32_t unknown = 0;     // an item id this server does not know, 0: none
    bool grown = false;       // pieces bigger than one stack
};
// The lines as the pieces the game delivers one by one. stack_of(item): its stack size, 0 when the item is not known.
// `biggest`: the most one piece can carry at this place.
template <typename S>
void make_plan(const std::vector<Line>& lines, const std::vector<Line>& game, uint32_t biggest, S stack_of, Plan* out) {
    out->pieces.clear();
    out->left_out = 0;
    out->unknown = 0;
    out->grown = false;
    // Leave the later lines room for their entire count, including the second piece of a 65,536-item line.
    // Kept lines always need a slot, even a template without an item number.
    // One of the game's own that is more than a piece can carry here (a broken object rolls a u16, its loose item holds a byte)
    // is split like any other.
    const auto whole = [biggest](const Line& l) { return l.change == KILN_GATHER_KEEP && !(l.item && l.amount > biggest); };
    const auto needed = [&](const Line& l) -> uint64_t {
        return whole(l) ? 1 : (static_cast<uint64_t>(l.amount) + biggest - 1) / biggest;
    };
    uint64_t after = 0;
    for (const auto& l : lines) after += needed(l);
    const bool loose = biggest <= UINT16_MAX;
    for (size_t i = 0; i < lines.size(); ++i) {
        Line l = lines[i];
        const uint64_t minimum = needed(l);
        after -= minimum;
        uint32_t stack = 0;
        if (l.change == KILN_GATHER_KEEP && !whole(l)) l.change = KILN_GATHER_AMOUNT;
        if (l.change != KILN_GATHER_KEEP) {
            stack = stack_of(l.item);
            if (!stack) {
                out->unknown = l.item;
                if (l.origin < 0 || static_cast<size_t>(l.origin) >= game.size()) continue;
                l = game[static_cast<size_t>(l.origin)];
            }
        }
        const size_t used = out->pieces.size();
        if (loose && used >= Ground::kRoom) {
            out->left_out += l.amount;
            continue;
        }
        if (l.change == KILN_GATHER_KEEP) {
            out->pieces.push_back({l.origin, l.change, l.item, l.amount});
            continue;
        }
        // More than 256 pieces can be necessary even with full counts, e.g. 65,535 / 255.
        // A single reward must not evict its own pickup marks or expand into millions of entities.
        const uint64_t target = used + after < kPieces ? kPieces - used - after : 1;
        const uint64_t room = std::min<uint64_t>(std::max(minimum, target), loose ? Ground::kRoom - used : UINT32_MAX);
        out->left_out += split(l.amount, stack, biggest, static_cast<uint32_t>(room), [&](uint32_t n) {
            out->grown = out->grown || n > stack;
            out->pieces.push_back({l.origin, l.change, l.item, n, l.pickup_level, l.pickup_rarity});
        });
    }
}

// ---- listeners ----
struct Listener {
    KilnHandle handle = 0;
    KilnOwner owner = 0;
    int32_t priority = 0;
    KilnGatherFn fn = nullptr;
    void* user = nullptr;
    std::atomic<bool> ended{false};
};
using ListenerList = std::vector<std::shared_ptr<Listener>>;

class Listeners {
public:
    bool empty() const { return count_.load(std::memory_order_acquire) == 0; }
    uint32_t count() const { return count_.load(std::memory_order_acquire); }
    std::shared_ptr<const ListenerList> read() {
        std::lock_guard lock(mu_);
        return list_;
    }
    // `check` under the lock: a revoke that races is refused or its remove_owner finds the entry.
    template <typename C>
    KilnResult listen(KilnOwner owner, int32_t priority, KilnGatherFn fn, void* user, KilnHandle* out, C check) {
        auto l = std::make_shared<Listener>();
        l->owner = owner, l->priority = priority, l->fn = fn, l->user = user;
        std::lock_guard lock(mu_);
        if (const KilnResult rc = check(owner); rc != KILN_OK) return rc;
        l->handle = ++next_;
        auto now = list_ ? std::make_shared<ListenerList>(*list_) : std::make_shared<ListenerList>();
        const auto at = std::find_if(now->begin(), now->end(), [&](const auto& o) { return o->priority < priority; });
        now->insert(at, l);
        publish(std::move(now));
        *out = l->handle;
        return KILN_OK;
    }
    KilnResult unlisten(KilnHandle handle) {
        return remove([&](const Listener& l) { return l.handle == handle; }) ? KILN_OK : KILN_ERR_NOT_FOUND;
    }
    void remove_owner(KilnOwner owner) {
        remove([&](const Listener& l) { return l.owner == owner; });
    }

private:
    template <typename M>
    bool remove(M match) {
        std::lock_guard lock(mu_);
        if (!list_ || list_->empty()) return false;
        auto now = std::make_shared<ListenerList>();
        for (const auto& l : *list_) {
            if (match(*l)) l->ended.store(true, std::memory_order_release);
            else now->push_back(l);
        }
        if (now->size() == list_->size()) return false;
        publish(std::move(now));
        return true;
    }
    void publish(std::shared_ptr<const ListenerList> now) {
        list_ = std::move(now);
        count_.store(static_cast<uint32_t>(list_->size()), std::memory_order_release);
    }
    std::mutex mu_;
    std::shared_ptr<const ListenerList> list_;  // first allocated by listen(), valid even after the last unlisten
    std::atomic<uint32_t> count_{0};
    KilnHandle next_ = 0;
};

// ---- one reward on its way through the listeners ----
struct Call {
    KilnGatherReward view{};  // first: set() gets the reward back as a Call
    std::vector<Line> lines;
    const std::vector<Line>* game = nullptr;
    bool open = false;
    void show() {
        view.lines = lines.data();
        view.count = static_cast<uint32_t>(lines.size());
    }
};

inline KilnResult KILN_CALL set_lines(KilnGatherReward* reward, const KilnGatherLine* lines, uint32_t count) {
    auto* call = reinterpret_cast<Call*>(reward);
    if (!call || !call->open || !call->game || (count && !lines)) return KILN_ERR_INVALID_ARGUMENT;
    std::vector<Line> next;
    next.reserve(count);
    for (uint32_t i = 0; i < count; ++i) {
        Line l = lines[i];
        l.reserved = 0;
        const bool ours = l.origin >= 0 && static_cast<size_t>(l.origin) < call->game->size();
        if (l.change > KILN_GATHER_ITEM || (l.change != KILN_GATHER_ITEM && !ours)) return KILN_ERR_INVALID_ARGUMENT;
        if (l.change == KILN_GATHER_KEEP) {
            next.push_back((*call->game)[static_cast<size_t>(l.origin)]);
            continue;
        }
        if (!l.amount) continue;
        if (!ours) l.origin = -1;
        if (l.change == KILN_GATHER_AMOUNT) {
            const Line& was = (*call->game)[static_cast<size_t>(l.origin)];
            if (was.item) l.item = was.item;
            if (was.item && was.amount == l.amount) l = was;  // back to the game's own
        }
        if (!l.item) return KILN_ERR_INVALID_ARGUMENT;
        next.push_back(l);
    }
    call->lines = std::move(next);
    call->show();
    return KILN_OK;
}

inline bool same(const std::vector<Line>& a, const std::vector<Line>& b) {
    if (a.size() != b.size()) return false;
    for (size_t i = 0; i < a.size(); ++i)
        if (a[i].change != KILN_GATHER_KEEP || a[i].origin != b[i].origin) return false;
    return true;
}

// `head`: who, where and what, without lines. `guarded(listener, view)`: calls it, false when it faulted. Returns whether the
// lines changed; `out` holds them. `faults` counts.
template <typename G>
bool run(const KilnGatherReward& head, const std::vector<Line>& game, const ListenerList& listeners, G guarded, std::vector<Line>* out,
         std::atomic<uint64_t>* faults) {
    Call call;
    call.lines = game;
    call.game = &game;
    std::vector<Line> before;
    for (const auto& l : listeners) {
        if (l->ended.load(std::memory_order_acquire)) continue;
        before = call.lines;
        call.view = head;  // what a listener wrote into its copy reaches nobody
        call.view.set = &set_lines;
        call.view.game = game.data();
        call.view.game_count = static_cast<uint32_t>(game.size());
        call.show();
        call.open = true;
        const bool fine = guarded(*l, &call.view);
        call.open = false;
        if (!fine) {
            faults->fetch_add(1, std::memory_order_relaxed);
            call.lines = std::move(before);
        }
    }
    *out = std::move(call.lines);
    return !same(*out, game);
}

}  // namespace kitems::gather
