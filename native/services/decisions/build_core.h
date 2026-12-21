// SPDX-License-Identifier: MIT
// kiln.decisions, the build-piece producer (kind 32): what the hook at a building program's event loop does with a
// player's placement events, and how an answer is carried out, with nothing of the game or of Windows in it. The game
// binding gives it the game (the "ports"); tests/build_test.cpp runs it on the host.
//
// Where. The game's two placement programs (player_building_blueprints for blocks, player_building_place_prop for
// props) collect, per player row, the events this step's window of the player's action sequence fired into a local
// array of event pointers, then loop over it: a placement event there is the attempt (cursor checks, the undo entry,
// the cost and its payment, the placement with its zone and object checks, the build-finish feedback). The hook sits
// at the head of that loop, after the collection and before the first event is looked at: the player, the piece, the
// material and the cursor transform are known, and nothing of the attempt has run (no payment, no undo entry, no
// world change). It runs inside the simulation, on the world thread or a worker, reads only its own registers, the
// program's locals and the published metadata table, and never calls managed code (chapter 07 §1, §2).
//
// What it does. There is no earlier point that sees the attempt: the step's input is applied, the sequence fires
// and the program consumes the event within one step, so a Pre handler never sees a pending placement (docs/re/
// player-state.md). An attempt is therefore held in the step and handed back once:
//   hold       a placement event of a player some mod listens for is taken out of the array (the program does not
//              see it this step) and a kind-32 request is filed for it; the event pointer and the attempt's facts are
//              kept in the player's queue for this program;
//   answer     Pre, the broker's answer (the finisher below): Prevented (cancel) or Allowed (released to the game);
//              no answer by the deadline, the consumer gone, a fault: the broker's own release statuses;
//   hand back  at the player's next visit of the same loop head: a released attempt whose player is still the same
//              life and whose piece, material and cursor transform are unchanged is put back into the array, in the
//              order it was captured, exactly once; the stock loop then does everything the game does for a
//              placement (cursor checks, undo, cost and item counts, zones, protected objects, the placement and its
//              feedback). A canceled attempt, or a released one whose facts changed, is dropped: nothing ran, nothing
//              was paid. The transform is compared field by field, never written back.
// Order. Each (program, player) queue is FIFO. While it is not empty, every later placement event of that player is
// queued behind it (with a request of its own when it can be filed, else as a pass-through that no one is asked
// about), so attempts never overtake each other. An empty queue and nobody listening: the event stays where it is.
// Fail open. Not the server world, nobody listening, metadata missing, no consumer, the queue full, the lock busy, the
// attempt's facts unreadable: the event stays in the array and the game runs it in this step, as without Kiln.
// Bounds. A released attempt the loop does not come back to within kHandBackSteps windows (the player put the piece
// away, the row stopped running) is dropped. A queue holds at most kQueueLimit attempts; more pass, counted.
#pragma once
#include "bounded_mutex.h"
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <deque>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

#include "kiln_game_enum.hpp"
#include "metadata.h"
#include "queue.h"

namespace kiln::decisions::build {

// KilnBuildRequestV1.edit_kind: which program captured the attempt (the values of Kiln.Gameplay's BuildKind).
inline constexpr uint32_t kEditBlock = 1;  // player_building_blueprints: a block or blueprint piece (BuildKind.PlaceBlock)
inline constexpr uint32_t kEditProp = 2;   // player_building_place_prop: a prop (BuildKind.PlaceProp)
// kiln-game-value: kiln.types keen::WorldTransform (its size: layout_of checks it on the running build)
inline constexpr uint32_t kTransformBytes = 0x38;  // the program's cursor transform, a keen::WorldTransform
// kiln-game-value: kiln.types keen::WorldTransform.scale (where it ends: layout_of checks it on the running build)
inline constexpr uint32_t kTransformFields = 0x34;  // its position, orientation and scale; the 4 bytes after are padding
inline constexpr uint64_t kHandBackSteps = 2;      // windows a released attempt waits for its loop to come back
inline constexpr size_t kQueueLimit = 32;          // attempts per (program, player) queue

// One attempt as the loop head sees it: the piece, its material, the cursor transform the program will use. known is
// false when the binding could not read them (the transform call refused): such an attempt is never held, and a held
// one is never handed back against them. The transform's padding is no fact: the game copies it along and never sets it.
struct Facts {
    uint32_t edit_kind = 0, item = 0, material = 0;
    uint8_t transform[kTransformBytes] = {};
    bool known = true;
    bool same(const Facts& o) const {
        return known && o.known && edit_kind == o.edit_kind && item == o.item && material == o.material &&
               std::memcmp(transform, o.transform, kTransformFields) == 0;
    }
};

// The constants of feature events.build.pieces as sigdb resolved them (sigdb/symbols/server.d/decisions-build.json):
// a d8 is the instruction's byte (sign-extended by layout_of), -1 where one did not resolve.
struct Captures {
    int64_t block_data = -1, block_count = -1, block_capacity = -1, block_event = -1;
    int64_t block_cursor = -1, block_actor = -1, block_input = -1;
    int64_t prop_data = -1, prop_count = -1, prop_capacity = -1, prop_event = -1;
    int64_t prop_cursor = -1, prop_actor = -1, prop_input = -1, prop_place_mode = -1;
    int64_t cursor_item = -1, mode_field = -1, mode_at = -1;
};

// One loop's locals as offsets from its frame base (RBP at the head) and its placement event.
struct Program {
    int32_t data = 0, count = 0, capacity = 0;  // the event array: its data pointer, count and capacity (a small vector)
    int32_t cursor = 0, actor = 0, input = 0;   // the row's ServerCursor; the cursor transform selector's actor and input
    uint32_t event = 0;                         // the placement event's type (its first u32)
    uint8_t place_mode = 0;                     // the mode byte of an attempt
};

struct Layout {
    Program block, prop;
    uint32_t cursor_item = 0;              // ServerCursor.currentBuildingItemInstance.itemId (u32)
    uint32_t material_item = 0;            // ItemInfo.itemId (u32): the block program's material (RSI) is an ItemInfo
    uint32_t mode_field = 0, mode_at = 0;  // an event's mode byte: event + *(i32*)(event + mode_field) + mode_at
    const Program& of(uint32_t program) const { return program == kEditProp ? prop : block; }
};

// Checks the captures against what the hook relies on and against the build's reflection (kiln.types): the array is
// the collect's {data, count, capacity} triple, the slots are the row iterator's (below the frame base, 8-aligned),
// the cursor's item id is where ServerCursor and ItemInstanceInfo put it, the material's where ItemInfo does, and the
// cursor transform's three fields are where position_of, rotation_of and Facts::same read them. False with the reason
// otherwise.
inline bool layout_of(const KilnTypesApi* t, const Captures& c, Layout* out, std::string* why) {
    auto no = [&](const char* w) {
        if (why) *why = w;
        return false;
    };
    const int64_t all[] = {c.block_data, c.block_count, c.block_capacity, c.block_event, c.block_cursor, c.block_actor, c.block_input,
                           c.prop_data,  c.prop_count,  c.prop_capacity,  c.prop_event,  c.prop_cursor,  c.prop_actor,  c.prop_input,
                           c.prop_place_mode, c.cursor_item, c.mode_field, c.mode_at};
    for (int64_t v : all)
        if (v < 0 || v > 0xffffffffll) return no("a constant of the placement loops did not resolve (events/build.*)");
    auto s8 = [](int64_t v) { return static_cast<int32_t>(static_cast<int8_t>(static_cast<uint8_t>(v))); };
    for (int64_t v : {c.block_cursor, c.block_actor, c.block_input, c.prop_cursor, c.prop_actor, c.prop_input, c.cursor_item, c.mode_field,
                      c.mode_at, c.prop_place_mode})
        if (v > 0xff) return no("a one-byte constant of the placement loops is out of range (events/build.*)");
    Layout L;
    auto program = [&](Program& p, int64_t data, int64_t count, int64_t capacity, int64_t event, int64_t cursor, int64_t actor,
                       int64_t input) {
        if (data <= 0 || data >= 0x10000 || (data & 7) || count != data + 8 || capacity != count + 8) return false;
        p.data = static_cast<int32_t>(data);
        p.count = static_cast<int32_t>(count);
        p.capacity = static_cast<int32_t>(capacity);
        p.cursor = s8(cursor);
        p.actor = s8(actor);
        p.input = s8(input);
        for (int32_t slot : {p.cursor, p.actor, p.input})
            if (slot >= 0 || (slot & 7)) return false;
        p.event = static_cast<uint32_t>(event);
        return p.event != 0;
    };
    if (!program(L.block, c.block_data, c.block_count, c.block_capacity, c.block_event, c.block_cursor, c.block_actor, c.block_input) ||
        !program(L.prop, c.prop_data, c.prop_count, c.prop_capacity, c.prop_event, c.prop_cursor, c.prop_actor, c.prop_input))
        return no("the placement loops' locals are not the event array and row slots the hook expects (events/build.*)");
    L.block.place_mode = 0;  // the block loop's own test: mode 0 places, any other goes to the build-finish refusal
    if (c.prop_place_mode == 0) return no("the prop loop's place mode is 0, the mode it skips (events/build.prop.place_mode)");
    L.prop.place_mode = static_cast<uint8_t>(c.prop_place_mode);
    const int32_t field = s8(c.mode_field), at = s8(c.mode_at);
    if (field < 0 || (field & 3) || at <= 0) return no("the placement event's mode is not where the hook expects it (events/build.mode_*)");
    L.mode_field = static_cast<uint32_t>(field);
    L.mode_at = static_cast<uint32_t>(at);
    if (!t) return no("kiln.types is not here: the cursor's item id could not be checked against this build's reflection");
    uint64_t inst = 0, id = 0;
    uint32_t inst_n = 0, id_n = 0;
    // kiln-game-value: kiln.types keen::ecs::ServerCursor.currentBuildingItemInstance, keen::ItemInstanceInfo.itemId (the u32 Kiln reads)
    if (!kiln::game_enum::field(t, "keen::ecs::ServerCursor", "currentBuildingItemInstance", &inst, &inst_n) ||
        !kiln::game_enum::field(t, "keen::ItemInstanceInfo", "itemId", &id, &id_n) || id_n != 4 ||
        static_cast<int64_t>(inst + id) != c.cursor_item)
        return no("the item id the placement loops read from the cursor is not ServerCursor.currentBuildingItemInstance.itemId on "
                  "this build's reflection (events/build.cursor_item)");
    L.cursor_item = static_cast<uint32_t>(c.cursor_item);
    uint64_t mat = 0;
    uint32_t mat_n = 0;
    // kiln-game-value: kiln.types keen::ItemInfo.itemId (the u32 Kiln reads)
    if (!kiln::game_enum::field(t, "keen::ItemInfo", "itemId", &mat, &mat_n) || mat_n != 4 || mat > 0x1000)
        return no("keen::ItemInfo has no u32 itemId on this build's reflection: the block material could not be read");
    L.material_item = static_cast<uint32_t>(mat);
    auto at_is = [t](const char* name, uint64_t offset, uint32_t size) {
        uint64_t o = 0;
        uint32_t n = 0;
        return kiln::game_enum::field(t, "keen::WorldTransform", name, &o, &n) && o == offset && n == size;
    };
    // kiln-game-value: kiln.types keen::WorldTransform.position, .orientation, .scale (where position_of, rotation_of and Facts::same read)
    if (kiln::game_enum::type_size(t, "keen::WorldTransform") != kTransformBytes || !at_is("position", 0, 24) ||
        !at_is("orientation", 0x18, 16) || !at_is("scale", 0x28, kTransformFields - 0x28))
        return no("keen::WorldTransform is not position, orientation and scale where the hook reads the cursor transform on this "
                  "build's reflection");
    *out = L;
    return true;
}

// The loop's own test for an attempt, nothing wider (`ev` is the event, read only): the program's placement event type,
// and its mode byte as the loop reads it. A block attempt has mode 0 (any other mode goes to the build-finish refusal);
// a prop attempt has place_mode (modes 0 and 4 are skipped, the others get the undo entry and the game's failure
// feedback, never a placement). A relative mode offset of 0 is not an attempt here: the event stays where it is.
inline bool is_attempt(const Layout& L, uint32_t program, const uint8_t* ev) {
    if (!ev) return false;
    const Program& p = L.of(program);
    uint32_t type = 0;
    std::memcpy(&type, ev, sizeof type);
    if (type != p.event) return false;
    int32_t rel = 0;
    std::memcpy(&rel, ev + L.mode_field, sizeof rel);
    if (rel == 0) return false;
    return ev[static_cast<std::ptrdiff_t>(rel) + static_cast<std::ptrdiff_t>(L.mode_at)] == p.place_mode;
}

// The transform's position: three signed 32.32 fixed-point world coordinates at +0, +8, +0x10 (the program scales
// them by 2^-32 into its placement record); the rotation is the quaternion at +0x18.
inline void position_of(const Facts& f, double out[3]) {
    for (int i = 0; i < 3; ++i) {
        int64_t v;
        std::memcpy(&v, f.transform + 8 * i, sizeof v);
        out[i] = static_cast<double>(v) * (1.0 / 4294967296.0);
    }
}
// kiln-game-value: kiln.types keen::WorldTransform.orientation (layout_of checks it is at 0x18 on the running build)
inline void rotation_of(const Facts& f, float out[4]) { std::memcpy(out, f.transform + 0x18, 4 * sizeof(float)); }

// The loop's event array (the program's locals): `count` pointers at `data`, room for `capacity`.
struct Window {
    uintptr_t* data = nullptr;
    uint64_t* count = nullptr;
    uint64_t capacity = 0;
};

struct Stats {
    std::atomic<uint64_t> lock_bypasses{0};
    std::atomic<uint64_t> foreign{0};      // visits of another world (client, prediction) or with no server world
    std::atomic<uint64_t> filed{0};        // attempts held with a request
    std::atomic<uint64_t> queued{0};       // attempts held behind another without a request (pass-through)
    std::atomic<uint64_t> handed{0};       // attempts put back into the array
    std::atomic<uint64_t> prevented{0};    // attempts dropped by a cancel
    std::atomic<uint64_t> ended{0};        // attempts dropped because their request ended otherwise (stale, world)
    std::atomic<uint64_t> changed{0};      // released attempts dropped: the piece, material or transform changed (or is unread)
    std::atomic<uint64_t> stale{0};        // released attempts dropped: the player is another life
    std::atomic<uint64_t> expired{0};      // released attempts the loop did not come back to in time
    std::atomic<uint64_t> full{0};         // hand-backs that waited because the array had no room
    std::atomic<uint64_t> overflow{0};     // attempts that passed because their queue was full
    std::atomic<uint64_t> unread{0};       // attempts that passed because their facts could not be read
    std::atomic<uint64_t> misses{0}, dropped{0};  // no metadata row; the decision queue full
};

// One held attempt.
struct Held {
    uint64_t request_id = 0;  // 0: queued behind another attempt, asked about by no one
    uint64_t epoch = 0, capture_step = 0;
    uint64_t ready_seen = 0;  // the window at which housekeeping first saw it ready to hand back
    KilnEventEntityKey player{};
    Facts facts;
    uintptr_t event = 0;
};

// A released status: the attempt goes back to the game. Every other terminal status drops it.
inline bool released(uint32_t status) {
    return status == KILN_DECISION_ALLOWED || status == KILN_DECISION_TIMEOUT_RELEASED || status == KILN_DECISION_CAPABILITY_RELEASED ||
           status == KILN_DECISION_QUEUE_DROPPED;
}

class Holds {
public:
    // One visit of a placement loop head. P (the ports) gives, lazily and in this order of need:
    //   bool armed(); bool server_world(); bool any_interest(); uint32_t player(); Window window();
    //   uint64_t epoch(); uint64_t step(); bool is_place(uintptr_t event); Facts facts();
    //   bool same_life(const KilnEventEntityKey& key); bool interested(uint32_t player); bool holding();
    //   bool row(uint32_t player, uint64_t epoch, Row* out);
    // is_place(event) is the loop's own test for an attempt, nothing wider (is_attempt): the program's placement event
    // type with the event's mode as the loop tests it (a block event whose mode sends it to the build-finish refusal, a
    // prop event in a mode other than the place mode, is not an attempt and stays where it is). The cursor check after
    // it is the game's: an attempt it refuses is refused at the hand-back, with the game's own feedback. facts() with
    // known false: nothing is held this visit, and nothing is handed back against them (dropped as changed).
    // `program` names the loop (kEditBlock, kEditProp): each has its own queues. Returns the attempts held this visit.
    // The ports' locks are bounded (LockUnavailable): one that is busy after this producer's own lock was taken never
    // loses an attempt; the visit goes on failing open (the events stay in the array, a held attempt waits).
    template <class P>
    uint32_t visit(P& p, Broker& broker, uint32_t program) {
        try { return visit_locked(p, broker, program); }
        catch (const LockUnavailable&) {
            stats.lock_bypasses.fetch_add(1, std::memory_order_relaxed);
            return 0;  // only this producer's own lock throws out of here, before anything changed
        }
    }

    template <class P>
    uint32_t visit_locked(P& p, Broker& broker, uint32_t program) {
        if (!p.armed()) return 0;
        if (!p.server_world()) {
            stats.foreign.fetch_add(1, std::memory_order_relaxed);
            return 0;
        }
        // the zero-interest exit: nobody listens and nothing is held (no lock)
        if (queued_.load(std::memory_order_acquire) == 0 && !p.any_interest()) return 0;
        const uint32_t e = p.player();
        if (e == 0) return 0;
        const Window w = p.window();
        if (!w.data || !w.count || *w.count > w.capacity) return 0;
        const uint64_t n = *w.count;
        const uint64_t epoch = p.epoch(), step = p.step();
        std::lock_guard lock(m_);
        const uint64_t key = key_of(program, e);
        auto it = queues_.find(key);
        Queue* q = it == queues_.end() ? nullptr : &it->second;
        scratch_.clear();
        for (uint64_t i = 0; i < n; ++i) scratch_.push_back(w.data[i]);
        bool any_place = false;
        places_.assign(n, 0);
        for (uint64_t i = 0; i < n; ++i)
            if (p.is_place(scratch_[i])) places_[i] = 1, any_place = true;
        if (!q && !any_place) return 0;

        bool broker_ok = true;  // a busy broker lock stops further broker calls this visit (nothing half-done)
        Facts now{};
        bool have_now = false;
        auto facts_now = [&]() -> const Facts& {
            if (!have_now) now = p.facts(), have_now = true;
            return now;
        };

        // 1. hand back what is released, in capture order, into the room the window leaves
        handed_.clear();
        if (q) {
            const uint64_t room = w.capacity - n;
            KilnEventEntityKey checked{};
            bool checked_ok = false, have_checked = false;
            while (!q->fifo.empty()) {
                Held& h = q->fifo.front();
                if (h.epoch != epoch) {
                    pop(*q);
                    stats.ended.fetch_add(1, std::memory_order_relaxed);
                    continue;
                }
                uint32_t st = KILN_DECISION_ALLOWED;  // a pass-through: released once everything ahead is
                if (h.request_id) {
                    if (!broker_ok) break;
                    try { st = broker.status_of(h.request_id); }
                    catch (const LockUnavailable&) {
                        broker_ok = false;
                        stats.lock_bypasses.fetch_add(1, std::memory_order_relaxed);
                        break;
                    }
                }
                if (st == 0) break;  // still pending: everything behind it waits
                if (!released(st)) {
                    (st == KILN_DECISION_PREVENTED ? stats.prevented : stats.ended).fetch_add(1, std::memory_order_relaxed);
                    pop(*q);
                    continue;
                }
                if (!have_checked || std::memcmp(&checked, &h.player, sizeof checked) != 0) {
                    try { checked_ok = p.same_life(h.player); }
                    catch (const LockUnavailable&) {
                        stats.lock_bypasses.fetch_add(1, std::memory_order_relaxed);
                        break;  // the table is busy: this attempt waits for the next visit; what was taken is put back below
                    }
                    checked = h.player;
                    have_checked = true;
                }
                if (!checked_ok) {
                    stats.stale.fetch_add(1, std::memory_order_relaxed);
                    pop(*q);
                    continue;
                }
                if (!facts_now().same(h.facts)) {
                    stats.changed.fetch_add(1, std::memory_order_relaxed);
                    pop(*q);
                    continue;
                }
                if (handed_.size() >= room) {
                    stats.full.fetch_add(1, std::memory_order_relaxed);
                    break;
                }
                handed_.push_back(h.event);
                pop(*q);
                stats.handed.fetch_add(1, std::memory_order_relaxed);
            }
        }

        // 2. this window's placement events: held behind a non-empty queue, held with a request when someone listens
        //    for this player, else left where they are
        uint32_t held = 0;
        kept_.clear();
        bool asked = false, interested = false, row_ok = false;
        Row row{};
        for (uint64_t i = 0; i < n; ++i) {
            const uintptr_t ev = scratch_[i];
            if (!places_[i]) {
                kept_.push_back(ev);
                continue;
            }
            const bool behind = q && !q->fifo.empty();
            if (!asked) {
                asked = true;
                // the interest, broker and table locks are bounded: busy, this window's attempts run now (fail open) and
                // what step 1 took out still goes back into the array
                try {
                    interested = p.interested(e) && p.holding();
                    row_ok = interested && p.row(e, epoch, &row);
                } catch (const LockUnavailable&) {
                    stats.lock_bypasses.fetch_add(1, std::memory_order_relaxed);
                    interested = row_ok = false;
                }
                if (interested) {
                    if (!row_ok) {
                        stats.misses.fetch_add(1, std::memory_order_relaxed);
                        if (broker_ok) {
                            try { broker.count_metadata_miss(); }
                            catch (const LockUnavailable&) { broker_ok = false; }
                        }
                    }
                }
            }
            if (!behind && !(interested && row_ok && broker_ok)) {
                kept_.push_back(ev);  // fail open, or nobody listens: the game runs it now
                continue;
            }
            if (q && q->fifo.size() >= kQueueLimit) {
                stats.overflow.fetch_add(1, std::memory_order_relaxed);
                kept_.push_back(ev);
                continue;
            }
            if (!facts_now().known) {
                stats.unread.fetch_add(1, std::memory_order_relaxed);
                kept_.push_back(ev);  // what the attempt is could not be read: the game runs it now, as without Kiln
                continue;
            }
            if (facts_now().item == 0) {
                kept_.push_back(ev);  // an empty cursor: the prop loop's item lookup fails and it skips the event in silence
                continue;
            }
            Held h;
            h.epoch = epoch;
            h.capture_step = step;
            h.facts = facts_now();
            h.event = ev;
            h.player = row_ok ? row.key : (behind ? q->fifo.back().player : KilnEventEntityKey{});
            if (interested && row_ok && broker_ok) {
                uint64_t id = 0;
                KilnResult rc = KILN_ERR_UNAVAILABLE;
                try { rc = broker.file(request_of(h, row), epoch, step, &id); }
                catch (const LockUnavailable&) {
                    broker_ok = false;
                    stats.lock_bypasses.fetch_add(1, std::memory_order_relaxed);
                }
                if (rc == KILN_OK) {
                    h.request_id = id;
                    stats.filed.fetch_add(1, std::memory_order_relaxed);
                } else if (rc == KILN_ERR_BUFFER_TOO_SMALL) {
                    stats.dropped.fetch_add(1, std::memory_order_relaxed);
                }
            }
            if (!h.request_id && !behind) {
                kept_.push_back(ev);  // could not be asked and nothing is ahead of it: the game runs it now
                continue;
            }
            if (!h.request_id) stats.queued.fetch_add(1, std::memory_order_relaxed);
            if (!q) q = &queues_[key];
            q->fifo.push_back(h);
            queued_.fetch_add(1, std::memory_order_release);
            ++held;
        }

        // 3. the array: what was handed back first (it was captured earlier), then what this window keeps
        uint64_t m = 0;
        for (uintptr_t ev : handed_) w.data[m++] = ev;
        for (uintptr_t ev : kept_) w.data[m++] = ev;
        *w.count = m;
        if (q && q->fifo.empty()) queues_.erase(key);
        return held;
    }

    // window_begin (world thread, no world job live), after the broker's own window_begin (its deadlines). C gives:
    //   bool covers(uint32_t player)                 someone still listens for this player's pieces
    //   bool same_life(const KilnEventEntityKey& k)  the player is there and is still that life
    // A pending attempt nobody listens for any more is released (CAPABILITY_RELEASED); one whose player left is ended
    // (STALE_ENTITY) with its queue; attempts of another world go; a released attempt the loop has not taken back for
    // kHandBackSteps windows (the piece was put away, the row stopped running) is dropped.
    template <class C>
    void housekeeping(uint64_t epoch, uint64_t step, Broker& broker, C& c) {
        std::lock_guard lock(m_);
        for (auto it = queues_.begin(); it != queues_.end();) {
            Queue& q = it->second;
            bool ahead_ready = true;
            for (auto h = q.fifo.begin(); h != q.fifo.end();) {
                bool drop = false;
                if (h->epoch != epoch) {
                    if (h->request_id) broker.complete(h->request_id, KILN_DECISION_WORLD_ENDED, "the request belongs to a world that ended", step);
                    stats.ended.fetch_add(1, std::memory_order_relaxed);
                    drop = true;
                } else {
                    uint32_t st = h->request_id ? broker.status_of(h->request_id) : KILN_DECISION_ALLOWED;
                    if (st == 0 && !c.same_life(h->player)) {
                        broker.complete(h->request_id, KILN_DECISION_STALE_ENTITY, "the player left or is another life; the piece was not placed",
                                        step);
                        st = KILN_DECISION_STALE_ENTITY;
                    } else if (st == 0 && !c.covers(h->player.entity)) {
                        broker.complete(h->request_id, KILN_DECISION_CAPABILITY_RELEASED,
                                        "nobody listens for this player's pieces any more; the piece was released", step);
                        st = KILN_DECISION_CAPABILITY_RELEASED;
                    }
                    if (st != 0 && !released(st) && st != UINT32_MAX) {
                        // canceled or ended: it is dropped at the next visit anyway; drop it now so nothing waits on it
                        (st == KILN_DECISION_PREVENTED ? stats.prevented : stats.ended).fetch_add(1, std::memory_order_relaxed);
                        drop = true;
                    } else if (st == UINT32_MAX) {
                        stats.ended.fetch_add(1, std::memory_order_relaxed);  // the broker forgot it: never hand it back
                        drop = true;
                    } else if (st != 0 && ahead_ready) {
                        if (h->ready_seen == 0) h->ready_seen = step;
                        if (step >= h->ready_seen + kHandBackSteps) {
                            stats.expired.fetch_add(1, std::memory_order_relaxed);
                            drop = true;
                        }
                    }
                    if (!drop && st == 0) ahead_ready = false;
                }
                if (drop) {
                    h = q.fifo.erase(h);
                    queued_.fetch_sub(1, std::memory_order_release);
                } else {
                    ++h;
                }
            }
            if (q.fifo.empty()) it = queues_.erase(it);
            else ++it;
        }
    }

    void clear() {
        std::lock_guard lock(m_);
        clear_locked();
    }
    // The shutdown after a fault: clears unless a fault left the lock held (false then).
    bool try_clear() {
        std::unique_lock lock(m_, std::try_to_lock);
        if (!lock.owns_lock()) return false;
        clear_locked();
        return true;
    }
    size_t size() const { return static_cast<size_t>(queued_.load(std::memory_order_acquire)); }
    // A copy of one queue (tests, diagnostics).
    std::vector<Held> queue_of(uint32_t program, uint32_t player) const {
        std::lock_guard lock(m_);
        auto it = queues_.find(key_of(program, player));
        return it == queues_.end() ? std::vector<Held>{} : std::vector<Held>(it->second.fifo.begin(), it->second.fifo.end());
    }

    std::unique_lock<BoundedMutex> lock_for_tests() { return std::unique_lock(m_); }
    Stats stats;

private:
    struct Queue {
        std::deque<Held> fifo;
    };
    static uint64_t key_of(uint32_t program, uint32_t player) { return (static_cast<uint64_t>(program) << 32) | player; }

    void pop(Queue& q) {
        q.fifo.pop_front();
        queued_.fetch_sub(1, std::memory_order_release);
    }
    void clear_locked() {
        queues_.clear();
        queued_.store(0, std::memory_order_release);
    }

    static KilnDecisionRequestV1 request_of(const Held& h, const Row& row) {
        KilnDecisionRequestV1 r{};
        r.size = sizeof r;
        r.version = 1;
        r.kind = KILN_DECISION_BUILD_PIECE;
        r.payload_bytes = sizeof(KilnBuildRequestV1);
        r.subject = row.key;
        r.actor = row.key;
        r.flags |= KILN_DECISION_FLAG_HAS_POSITION;  // the piece's position (payload), not the player's
        KilnBuildRequestV1& b = r.payload.build;
        b.edit_kind = h.facts.edit_kind;
        b.item_id = h.facts.item;
        b.material_item_id = h.facts.material;
        b.placement_flag = 0;  // decided by the program after the hold (its placement record's flag): not known here
        position_of(h.facts, b.position);
        rotation_of(h.facts, b.rotation);
        b.lookup_key = 0;
        b.target_entity = 0;
        b.payload_bytes = 0;
        return r;
    }

    mutable BoundedMutex m_;
    std::unordered_map<uint64_t, Queue> queues_;
    std::atomic<uint64_t> queued_{0};
    std::vector<uintptr_t> scratch_, handed_, kept_;  // per visit, under m_
    std::vector<uint8_t> places_;
};

// Carries out an answer for kind 32 (the broker's finisher, Pre). P gives:
//   bool same_life(const KilnEventEntityKey& key)   the player is there and is still the life that was held
// Allowed releases the attempt to the game's own checks at the loop's next visit (it is not a placement: the
// program's own result follows as BuildEvent); Prevented drops it before anything was paid or written.
template <class P>
uint32_t finish(Finish& f, P& p) {
    const KilnDecisionRequestV1& r = *f.request;
    if (!p.same_life(r.subject)) {
        std::snprintf(f.reason, sizeof f.reason, "player %u left or is another life; the piece was not placed", r.subject.entity);
        return KILN_DECISION_STALE_ENTITY;
    }
    if (f.answer->allow) {
        std::snprintf(f.reason, sizeof f.reason, "%s", "released to the game's own placement checks");
        return KILN_DECISION_ALLOWED;
    }
    std::snprintf(f.reason, sizeof f.reason, "%s", "canceled before the game paid for or placed the piece");
    return KILN_DECISION_PREVENTED;
}

}  // namespace kiln::decisions::build
