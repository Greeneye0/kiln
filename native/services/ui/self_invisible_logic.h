// SPDX-License-Identifier: MIT
// self_invisible.cpp's plain logic (no game, no Windows): whose an attached entity is, what the attachment stage does
// with one entity (never a player's own Hide), and the small lock-free tables the stages share.
// Tests: tests/self_invisible_test.cpp (self_invisible_test.sh).
#pragma once

#include <atomic>
#include <cstdint>

namespace kui::invisible {

// Set by the existing client Pre, also read by the optional local outline.
inline std::atomic<uint32_t> hidden_local{0};

// Player entity ids (EntityId.IsPlayer): the server's ids, and the same ids in every client world.
// kiln-game-value: kept: the game's player entity range, 1 to 1023 (docs/re/world.md: the live-player mask, ids 1..1023)
constexpr uint32_t kPlayerFirst = 1, kPlayerLast = 1023;
constexpr bool is_player(uint32_t e) { return e >= kPlayerFirst && e <= kPlayerLast; }

// ---- whose an attached entity is ----
// The player an attached entity (VisualEquipment: a weapon, shield, back or hip item, a mod's copy of one) belongs to: its
// DespawnLink parent when that is a player; else the owner noted for its parent (an entity itself linked to a player: the
// pair entity of two daggers, a mod's copy with visuals under it); else 0. One level per step: the stage notes each
// entity it finds owned, and that entity's children find the owner through the note.
constexpr uint32_t owner_of(uint32_t self, uint32_t parent, uint32_t noted_owner_of_parent) {
    if (!parent || parent == self) return 0;
    if (is_player(parent)) return parent;
    return is_player(noted_owner_of_parent) ? noted_owner_of_parent : 0;
}

// Links followed at most from an entity up to its player, as on the server (Kiln.Players InvisibleOwners.MaxDepth): a
// weapon (1), a dagger of a pair or a visual under a mod's copy (2), and room for a mod's deeper attachments.
// kiln-game-value: not a game value: Kiln's own limit, the same as Kiln.Players' InvisibleOwners.MaxDepth
constexpr uint32_t kMaxDepth = 4;
// A link note's value: the owner (a player id, below 1024) and the entity's depth under it (1: linked to the player).
constexpr uint32_t link_note(uint32_t owner, uint32_t depth) { return owner | (depth << 16); }
constexpr uint32_t note_owner(uint32_t note) { return note & 0xffffu; }
constexpr uint32_t note_depth(uint32_t note) { return note >> 16; }

// ---- what the attachment stage does with one entity ----
enum class Act {
    Keep,    // nothing to write
    Hide,    // isHidden 0 -> 1, and noted as hidden by Kiln
    Show,    // isHidden 1 -> 0 (Kiln hid it, its owner is no longer invisible), and the note goes
    Forget,  // the note goes: Kiln hid it, but something else showed it again already
};
// owner_invisible: its owner is held invisible now; hidden: its Hide.isHidden now; kiln_hid: Kiln's note that Kiln set it.
// Only what Kiln hid is shown again; what the game, the server or a mod hid is left as it is.
constexpr Act decide(bool owner_invisible, bool hidden, bool kiln_hid) {
    if (owner_invisible) return hidden ? Act::Keep : Act::Hide;
    if (!kiln_hid) return Act::Keep;
    return hidden ? Act::Show : Act::Forget;
}

// ---- a table the stages share ----
// Fixed slots of (entity, value, step), lock-free. Each entity is in exactly one slice of one program run, so two threads
// never put or erase the same entity at once; two puts of different entities may race for a free slot (compare-exchange).
// put refreshes an entity's entry or takes a free slot (false when every slot is taken: nothing is evicted, so a note
// that Kiln hid something is never lost); get gives the value of an entry put within `window` steps; purge (between
// steps, on the main thread) frees the entries not put for more than `keep` steps (their entity is gone).
// A reader of another entity's entry (a child looking up its parent's owner) sees it whole or not at all: put stores the
// step last (release) and erase clears it first, and a step of 0 is "no entry".
template <uint32_t N>
struct StepTable {
    std::atomic<uint32_t> id[N]{};
    std::atomic<uint32_t> value[N]{};
    std::atomic<uint64_t> step[N]{};
    std::atomic<uint32_t> high{0};  // every slot in use is below it
    std::atomic<uint32_t> used{0};

    int32_t find(uint32_t e) const {
        if (!e) return -1;
        const uint32_t h = high.load(std::memory_order_acquire);
        for (uint32_t i = 0; i < h && i < N; ++i)
            if (id[i].load(std::memory_order_acquire) == e) return static_cast<int32_t>(i);
        return -1;
    }

    bool put(uint32_t e, uint32_t v, uint64_t s) {
        if (!e || !s) return false;
        int32_t at = find(e);
        if (at < 0) {
            for (uint32_t i = 0; i < N && at < 0; ++i) {
                uint32_t free = 0;
                if (id[i].load(std::memory_order_relaxed) == 0 &&
                    id[i].compare_exchange_strong(free, e, std::memory_order_acq_rel)) {
                    at = static_cast<int32_t>(i);
                    used.fetch_add(1, std::memory_order_relaxed);
                    uint32_t h = high.load(std::memory_order_relaxed);
                    while (h < i + 1 && !high.compare_exchange_weak(h, i + 1, std::memory_order_acq_rel)) {
                    }
                }
            }
            if (at < 0) return false;
        }
        value[at].store(v, std::memory_order_relaxed);
        step[at].store(s, std::memory_order_release);
        return true;
    }

    bool get(uint32_t e, uint64_t now, uint64_t window, uint32_t* v = nullptr) const {
        const int32_t at = find(e);
        if (at < 0) return false;
        const uint64_t s = step[at].load(std::memory_order_acquire);
        if (!s || (s <= now ? now - s : s - now) > window) return false;
        if (v) *v = value[at].load(std::memory_order_relaxed);
        return id[at].load(std::memory_order_acquire) == e;
    }

    bool erase(uint32_t e) {
        const int32_t at = find(e);
        if (at < 0) return false;
        step[at].store(0, std::memory_order_release);
        value[at].store(0, std::memory_order_relaxed);
        id[at].store(0, std::memory_order_release);
        used.fetch_sub(1, std::memory_order_relaxed);
        return true;
    }

    // Any entry put within `window` steps of `now`.
    bool any(uint64_t now, uint64_t window) const {
        const uint32_t h = high.load(std::memory_order_acquire);
        for (uint32_t i = 0; i < h && i < N; ++i) {
            const uint64_t s = step[i].load(std::memory_order_acquire);
            if (s && id[i].load(std::memory_order_relaxed) && (s <= now ? now - s : s - now) <= window) return true;
        }
        return false;
    }

    // Main thread, between steps (no stage runs): the entries older than `keep` steps go; high comes down.
    void purge(uint64_t now, uint64_t keep) {
        uint32_t top = 0;
        const uint32_t h = high.load(std::memory_order_acquire);
        for (uint32_t i = 0; i < h && i < N; ++i) {
            const uint32_t e = id[i].load(std::memory_order_relaxed);
            if (!e) continue;
            const uint64_t s = step[i].load(std::memory_order_relaxed);
            if (s <= now && now - s > keep) {
                step[i].store(0, std::memory_order_relaxed);
                value[i].store(0, std::memory_order_relaxed);
                id[i].store(0, std::memory_order_release);
                used.fetch_sub(1, std::memory_order_relaxed);
            } else {
                top = i + 1;
            }
        }
        high.store(top, std::memory_order_release);
    }

    void clear() {
        for (uint32_t i = 0; i < N; ++i) {
            step[i].store(0, std::memory_order_relaxed);
            value[i].store(0, std::memory_order_relaxed);
            id[i].store(0, std::memory_order_relaxed);
        }
        used.store(0, std::memory_order_relaxed);
        high.store(0, std::memory_order_release);
    }

    uint32_t count() const { return used.load(std::memory_order_relaxed); }
};

// ---- the stages' shared state ----
template <uint32_t NInv, uint32_t NLink, uint32_t NHid>
struct Shared {
    StepTable<NInv> inv;    // player -> itself: seen invisible (render_equipment_models_ag2's stage)
    StepTable<NLink> link;  // entity -> link_note(its invisible owner, its depth): for the entities under it
    StepTable<NHid> hid;    // entity -> its owner: Kiln set its Hide.isHidden, to show it again when the owner is visible

    // render_equipment_models_ag2's stage, one entity: a player whose ClientActor.currentState has the Invisible bit.
    void detect(uint32_t e, uint64_t state, uint32_t bit, uint64_t step) {
        if (is_player(e) && bit < 64 && ((state >> bit) & 1)) inv.put(e, e, step);
    }

    // The Pre: whether the attachment stage has anything to do this step (anyone invisible, or something Kiln hid).
    bool attach_wanted(bool local_invisible, uint64_t step, uint64_t fresh) const {
        return local_invisible || inv.any(step, fresh) || hid.count() > 0;
    }

    // The Pre, between steps: the entries no stage put for `keep` steps go (their entity is not stepped any more).
    void purge(uint64_t step, uint64_t keep) {
        inv.purge(step, keep);
        link.purge(step, keep);
        hid.purge(step, keep);
    }

    void clear() {
        inv.clear();
        link.clear();
        hid.clear();
    }
};

// What the attachment stage did with one entity.
enum class Done { Nothing, Hid, Shown, Forgot, Full };

// The attachment stage, one entity e with DespawnLink parent `parent`; `local` is the local player while invisible (0
// otherwise); hide_byte() gives the entity's Hide.isHidden byte (nullptr: not writable here), asked only when needed.
template <uint32_t NInv, uint32_t NLink, uint32_t NHid, class HideByte>
Done attach_entity(Shared<NInv, NLink, NHid>& t, uint32_t e, uint32_t parent, uint32_t local, uint64_t step, uint64_t fresh,
                   HideByte&& hide_byte) {
    // Only VisualEquipment may be restored here. A player's Hide always belongs to the game.
    if (is_player(e)) return Done::Nothing;
    uint32_t note = 0, depth = 1;
    if (parent && !is_player(parent) && t.link.get(parent, step, fresh, &note)) depth = note_depth(note) + 1;
    const uint32_t owner = depth <= kMaxDepth ? owner_of(e, parent, note_owner(note)) : 0;
    const bool invisible = owner && (owner == local || t.inv.get(owner, step, fresh));
    // Kiln's note that it hid this entity, with the owner it had then: an id that names another player's entity by now
    // (the one Kiln hid is gone, another took its id) is not Kiln's to show. An owner not known now (0: a dagger whose
    // pair was not seen in the last steps) does not count against the note: better shown than hidden for good.
    uint32_t hid_owner = 0;
    const bool noted = t.hid.count() > 0 && t.hid.get(e, step, UINT64_MAX, &hid_owner);
    if (!invisible && !noted) return Done::Nothing;  // the common case: nothing of Kiln's
    if (noted && !invisible && owner && hid_owner != owner) {
        t.hid.erase(e);
        return Done::Forgot;
    }
    const bool kiln_hid = noted;
    if (invisible) t.link.put(e, link_note(owner, depth), step);  // the entities under this one find their owner through it
    uint8_t* hide = hide_byte();
    if (!hide) return Done::Nothing;
    switch (decide(invisible, *hide != 0, kiln_hid)) {
    case Act::Hide:
        if (!t.hid.put(e, owner, step)) return Done::Full;  // no room to note it: left shown, never hidden for good
        *hide = 1;
        return Done::Hid;
    case Act::Show:
        *hide = 0;
        t.hid.erase(e);
        return Done::Shown;
    case Act::Forget:
        t.hid.erase(e);
        return Done::Forgot;
    case Act::Keep:
        if (invisible && kiln_hid) t.hid.put(e, owner, step);  // still Kiln's: the note holds
        return Done::Nothing;
    }
    return Done::Nothing;
}

}  // namespace kui::invisible
