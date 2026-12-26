// SPDX-License-Identifier: MIT
// The game's store for received, not yet read messages: how big Kiln makes it, what it says about it, and the one warning when
// the game runs it full. The game gives a client 1 MiB (a dedicated server 50 MiB) and reads it only on its main thread: while
// a join keeps that thread for a few seconds the server's first messages fill it and the game refuses the rest
// (docs/re/network.md "The store for received messages").
//
// Arithmetic, wording and the watch over the main thread's receive steps only, no game access: receive_store_hook.cpp puts the
// size into the game, net.cpp calls the watch. Host test: tests/receive_store_test.cpp.
#pragma once
#include <atomic>
#include <cstdint>
#include <cstdio>
#include <string>
#include <string_view>

namespace knet::rstore {

inline constexpr uint64_t kMiB = uint64_t{1} << 20;
inline constexpr uint64_t kGameSize = kMiB;          // the game's own size for a client: only this one is changed
inline constexpr uint64_t kWanted = 8 * kMiB;
// Of the parent heap, after the session's three message heaps. The session is one of the last things made in it: 169 to 172 of
// its 210 MiB are in use by then (117 players' logs, 95 of this build), about 0.1 MiB more afterwards, so 6 to 9 MiB stay free
// with the larger store. What no longer fits goes to the engine's fallback heap (512 MiB): this keeps the raise from being
// what fills the heap, no more.
inline constexpr uint64_t kLeftAtLeast = 4 * kMiB;
inline constexpr char kParentHeap[] = "Game_ClientPermanent";

// The parent heap the three message heaps are made in, as it is when the session is made (known: false when not readable).
struct Heap {
    bool known = false;
    uint64_t used = 0, capacity = 0;
    uint64_t free() const { return capacity > used ? capacity - used : 0; }
};
// The config's sizes (send and meta: 0 when the build does not say where they are).
struct Sizes {
    uint64_t send = 0, receive = 0, meta = 0;
};
enum class Choice : uint8_t { grow, other_size, no_room };
struct Plan {
    Choice choice = Choice::other_size;
    uint64_t have = 0, size = 0;  // what the game would make, what it is made with
    uint64_t left = 0;            // of a known heap, after the session's three message heaps at the new size
    Heap heap;
};

// Only the game's own 1 MiB is raised: anything else was set by somebody, and stays. A heap that cannot be read does not stop
// it: that heap spills into the engine's fallback heap when it is full, it does not fail.
inline Plan plan(const Sizes& s, const Heap& heap) {
    Plan p;
    p.have = p.size = s.receive;
    p.heap = heap;
    if (s.receive != kGameSize) return p;
    if (heap.known) {
        const uint64_t taken = s.send + kWanted + s.meta;
        p.left = heap.free() > taken ? heap.free() - taken : 0;
        if (p.left < kLeftAtLeast) {
            p.choice = Choice::no_room;
            return p;
        }
    }
    p.choice = Choice::grow;
    p.size = kWanted;
    return p;
}

// "8 MiB", "512 KiB": the store's sizes in the lines.
inline std::string size_text(uint64_t bytes) {
    char b[32];
    if (bytes >= kMiB && bytes % kMiB == 0) std::snprintf(b, sizeof b, "%llu MiB", static_cast<unsigned long long>(bytes / kMiB));
    else std::snprintf(b, sizeof b, "%llu KiB", static_cast<unsigned long long>(bytes / 1024));
    return b;
}
// "210 MiB" of a heap, rounded down.
inline std::string heap_mib(uint64_t bytes) { return std::to_string(bytes / kMiB); }

// The one line when the game makes its session.
inline std::string made_line(const Plan& p) {
    const std::string fill = p.heap.known ? std::string("its heap ") + kParentHeap + " had " + heap_mib(p.heap.used) + " of " +
                                                heap_mib(p.heap.capacity) + " MiB in use"
                                          : std::string("how full its heap is could not be read");
    switch (p.choice) {
        case Choice::grow:
            return "net: the game's store for messages from the server: " + size_text(p.have) + " raised to " + size_text(p.size) + " (" +
                   fill + ")";
        case Choice::no_room:
            return "net: the game's store for messages from the server stays " + size_text(p.have) + ": " + fill + ", and with " +
                   size_text(kWanted) + " less than " + size_text(kLeftAtLeast) + " of it would be left";
        default:
            return "net: the game's store for messages from the server is " + size_text(p.have) + ", not the game's own " +
                   size_text(kGameSize) + ": something else changed it, and Kiln leaves it (" + fill + ")";
    }
}

// The game's own lines when a received message, or a part of a large one, finds no room. Every line of a client's game log comes
// by here (Kiln's log thread, no game thread waits): one search for most of them.
inline bool is_drop_line(std::string_view line) {
    constexpr std::string_view from = "[session] ";
    const size_t at = line.find(from);
    if (at == std::string_view::npos) return false;
    line.remove_prefix(at + from.size());
    return line.starts_with("Drop received message! Out of Memory") ||
           line.starts_with("Failed to allocate target message for oversize mess");
}

// Kiln's warning: what happened, not whose fault it is. size: what the store was made with (0: not known). held_ms: how long the
// game's main thread stood still around then (0: no long wait was seen); part/part_ms: the longest Kiln step in that wait
// (empty/0: none of 50 ms or more), and said to be the smaller part of the wait when it is.
inline std::string drop_warning(uint64_t size, uint64_t held_ms, std::string_view part, double part_ms) {
    std::string s = "net: the game refused messages: its store for received messages";
    if (size) s += " (" + size_text(size) + ")";
    s += " was full. ";
    char b[256];
    if (!held_ms) {
        s += "The game's main thread was not seen to wait then";
    } else {
        std::snprintf(b, sizeof b, "The game's main thread stood still for %.1f s then", held_ms / 1000.0);
        s += b;
        if (part.empty())
            s += "; no Kiln step of 50 ms or more ran on it in that time";
        else {
            std::snprintf(b, sizeof b, "; the longest Kiln step in that time: \"%.*s\" (%.0f ms%s)", static_cast<int>(part.size()),
                          part.data(), part_ms, part_ms * 2 < static_cast<double>(held_ms) ? ", less than half of it" : "");
            s += b;
        }
    }
    s += ". Messages that must arrive are sent again; dropped world updates can show as one jump. (Said once per world.)";
    return s;
}

// The watch over the receive step (the game's main thread, every frame while connected): how long the thread went without it
// around the time the game refused a message. dropped() is the game's line (Kiln's log thread, maybe a little late).
class DropWatch {
public:
    static constexpr uint64_t kStallMs = 500;     // a wait between two receive steps that counts as the thread being held
    static constexpr uint64_t kRecentMs = 10000;  // a wait that ended this long ago still explains a late line

    void dropped() noexcept { pending_.store(true, std::memory_order_release); }
    // The client world stops: the next one gets its own warning.
    void world_stopped() noexcept {
        warned_.store(false, std::memory_order_relaxed);
        pending_.store(false, std::memory_order_relaxed);
    }

    // A receive step at `now` of the client object `gc` (a new one starts over). True when the warning is due: once per world,
    // at the first step after the game's line. held: the wait it is about (0: none), since: when that wait began.
    bool step(uint64_t now, uintptr_t gc, uint64_t* held, uint64_t* since) noexcept {
        const uint64_t gap = gc == gc_ && last_ && now > last_ ? now - last_ : 0;
        gc_ = gc;
        last_ = now;
        if (gap >= kStallMs) {
            gap_ms_ = gap;
            gap_end_ = now;
        }
        if (!pending_.load(std::memory_order_acquire)) return false;
        pending_.store(false, std::memory_order_relaxed);
        if (warned_.exchange(true, std::memory_order_relaxed)) return false;
        const bool recent = gap_ms_ && now - gap_end_ <= kRecentMs;
        *held = recent ? gap_ms_ : 0;
        *since = recent ? gap_end_ - gap_ms_ : 0;
        return true;
    }

private:
    std::atomic<bool> pending_{false}, warned_{false};
    uintptr_t gc_ = 0;  // the main thread's only
    uint64_t last_ = 0, gap_ms_ = 0, gap_end_ = 0;
};

}  // namespace knet::rstore
