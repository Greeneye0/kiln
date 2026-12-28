// SPDX-License-Identifier: MIT
// kiln.items.received (kiln_items_received.h): the pure part, host-tested (tests/received_test.cpp): which items of one
// committed inventory transaction players received, and from where. received.cpp reads the transaction (its op list,
// each slot's holder, the pickup bit, operator and source) inside the game's commit and hands it here; nothing here
// touches game memory.
//
// The rule (docs/kiln/services/items.md "Items received"): per player and item, what arrived in the player's
// inventories (the game's own arrivals: a created stack, or the put half of a move) minus what left that same player in
// the same transaction (a take, or the take half of a move). Gear first pairs by item entity: an item entity that left
// and arrived in one player moved inside. Only a positive net is received; a piece of gear arriving with an item entity
// that did not leave the player is received on its own, whatever else left.
//
// The replaced item (since 0.2.0-dev.32.11): when kiln.items declared a replacement for the transaction (Tx::replace,
// KILN_ITEMS_REPLACE_LINKED) and the op list holds exactly one take (kind 1) of the declared item entity, item and slot,
// in a slot of that same player, that take is paired off (it nets against nothing) and the created arrivals of the new item
// in that player name it (Row::replaces, KILN_RECEIVED_REPLACES). Anything else: no link, classified as without one.
//
// The source's origin (since 0.2.0-dev.32.12): received.cpp asks kiln.spawn's origin() about the source of the WORLD rows
// inside the commit (the loose entity is still there); origin_from() turns the answer into the rows' origin: MOD only for
// a checked Kiln spawn (SPAWNED), else UNKNOWN; apply_origin() puts it on the WORLD rows of that source only. Never GAME.
#pragma once
#include <cstddef>
#include <cstdint>
#include <cstring>

#include "../../core/abi/services/kiln_items_received.h"
#include "../../core/abi/services/kiln_spawn.h"

namespace kitems::received {

enum class OpKind : uint8_t {
    Other = 0,   // water, equipment selection, destroy: nothing that arrives or is taken for this purpose
    PutNew,      // a created stack (addItems / putStack): may be gear whose item entity the commit creates
    PutMoved,    // the put half of a move (putItems): the stack keeps its item entity
    Take,        // removeItems' take
    TakeMoved,   // the take half of a move (takeItems)
    Destroy,     // a whole stack thrown away (destroyItemStack): only contents_logic.h counts it; the game's own received
                 // arrivals net against takes alone, as before
};

// One op of the transaction, with what the hook found about its slot's holder.
struct Op {
    uint64_t slot = 0;
    uint32_t item = 0;
    uint32_t amount = 0;
    uint32_t pide = 0;    // the op's item entity (0 for a plain stack, and for created gear before the commit)
    OpKind kind = OpKind::Other;
    uint32_t holder = 0;  // the holder of the slot's inventory (0: not found)
    bool player = false;  // that holder is a player
};

// A replacement kiln.items declared for this transaction (KILN_ITEMS_REPLACE_LINKED, since 0.2.0-dev.32.11), as kiln.items
// checked it before the transaction: the item entity it takes out of `slot` of `holder` (the request's entity), its
// stamp and item, and the new item. Only a hint of what to look for: the link is made from the op list alone (classify).
struct Replace {
    uint32_t holder = 0;  // 0: none declared
    uint32_t pide = 0;
    uint32_t stamp = 0;
    uint32_t item = 0;
    uint64_t slot = 0;
    uint32_t new_item = 0;
};

// The item a row replaced (KilnItemsReceivedV2's replaces fields); pide 0: none.
struct Link {
    uint32_t pide = 0;
    uint32_t stamp = 0;
    uint32_t item = 0;
    uint64_t slot = 0;
    bool operator==(const Link&) const = default;
};

// The transaction around the ops.
struct Tx {
    uint32_t operator_entity = 0;  // tx operator (the PickupEvent's receiver)
    uint32_t source = 0;           // tx source (the PickupEvent's source)
    bool pickup = false;           // the pickup bit: the game sends its pickup notice for arrivals in the operator
    bool kiln = false;             // a kiln.items request committed it
    KilnOwner owner = 0;           // kiln: its owner (0: Kiln's own, or not known)
    uint64_t ticket = 0;           // kiln: its ticket (0: not known)
    uint64_t step = 0;
    Replace replace;               // kiln: a declared replacement (holder 0: none)
};

// Who made a WORLD row's source (KilnItemsReceivedV3's source fields, since 0.2.0-dev.32.12). code UNKNOWN: the rest is 0.
struct Origin {
    uint32_t code = KILN_RECEIVED_ORIGIN_UNKNOWN;
    KilnOwner owner = 0;
    uint64_t stamp = 0;
    char mod[64] = {};
    bool operator==(const Origin& o) const {
        return code == o.code && owner == o.owner && stamp == o.stamp && std::strncmp(mod, o.mod, sizeof mod) == 0;
    }
};

// One row, and the arrival op it came from: for a created stack the hook reads the slot after the commit (a piece of gear
// has its item entity then).
struct Row {
    KilnItemsReceived r{};
    uint32_t op = 0;
    bool read_after = false;
    Link replaces;  // the item it replaced (r.flags has KILN_RECEIVED_REPLACES); pide 0: none
    Origin origin;  // WORLD rows: who made the source (apply_origin); UNKNOWN otherwise
    uint64_t reward = 0;         // the fresh reward (apply_reward); 0: none
    uint32_t reward_source = 0;  // KILN_GATHER_*
    uint32_t reward_flags = 0;
};

struct Result {
    uint32_t rows = 0;
    bool truncated = false;  // more rows than the capacity: the rest was dropped
};

namespace detail {
constexpr bool arrival(OpKind k) { return k == OpKind::PutNew || k == OpKind::PutMoved; }
constexpr bool take(OpKind k) { return k == OpKind::Take || k == OpKind::TakeMoved; }

// The op of a declared replacement's removal (KILN_ITEMS_REPLACE_LINKED): exactly one take (kind 1: removed, never a
// take-for-move) of one item, the declared item entity and item, out of the declared slot, whose slot's holder (the hook's
// own walk) is a player and the declared holder. -1: none, or more than one (not exact): then nothing is linked.
inline int64_t replaced_take(const Op* ops, uint32_t n, const Replace& d) {
    if (d.holder == 0 || d.pide == 0 || d.item == 0 || d.slot == 0 || d.new_item == 0) return -1;
    int64_t found = -1;
    for (uint32_t j = 0; j < n; ++j) {
        const Op& t = ops[j];
        if (t.kind != OpKind::Take || t.pide != d.pide) continue;
        if (found >= 0 || t.slot != d.slot || t.item != d.item || t.amount != 1 || !t.player || t.holder != d.holder) return -1;
        found = j;
    }
    return found;
}
}  // namespace detail

// The rows of one transaction: ops[0..n) in the transaction's order, `used` a scratch of n flags (any content). Rows are
// written in the order of their arrival ops, at most `cap`. Call finish() after the hook filled in what it reads after the
// commit.
inline Result classify(const Op* ops, uint32_t n, const Tx& tx, Row* rows, uint32_t cap, bool* used) {
    using namespace detail;
    Result out;
    for (uint32_t i = 0; i < n; ++i) used[i] = false;
    // a declared replacement whose removal the op list shows exactly: that take is the new item's link and drops out of
    // the net (a levelled copy of the same item is a row then); the created arrivals of the new item in that player carry
    // the link (items-replaces, 0.2.0-dev.32.11)
    const int64_t replaced = replaced_take(ops, n, tx.replace);
    Link link;
    if (replaced >= 0) {
        used[replaced] = true;
        link = Link{tx.replace.pide, tx.replace.stamp, tx.replace.item, tx.replace.slot};
    }
    // an item entity that left and arrived in the same player moved inside: both sides drop out first
    for (uint32_t i = 0; i < n; ++i) {
        const Op& a = ops[i];
        if (!arrival(a.kind) || !a.player || a.pide == 0 || used[i]) continue;
        for (uint32_t j = 0; j < n; ++j) {
            const Op& t = ops[j];
            if (used[j] || !take(t.kind) || t.pide != a.pide || t.item != a.item || t.holder != a.holder) continue;
            used[i] = used[j] = true;
            break;
        }
    }
    for (uint32_t i = 0; i < n; ++i) {
        const Op& first = ops[i];
        if (used[i] || !arrival(first.kind) || !first.player || first.amount == 0 || first.holder == 0) continue;
        // the first arrival of this (player, item) not yet handled: handle all of them now (an arrival the pass above
        // found moved inside is no first one: review-items-received, GiveEquip over a worn piece of the same item)
        bool seen = false;
        for (uint32_t k = 0; k < i && !seen; ++k)
            seen = !used[k] && arrival(ops[k].kind) && ops[k].player && ops[k].holder == first.holder &&
                   ops[k].item == first.item && ops[k].amount != 0;
        if (seen) continue;
        const uint32_t player = first.holder, item = first.item;
        // A piece of gear that arrives with its item entity did not leave this player (the pass above): it is received
        // whatever else left (a same-item swap with a chest). What left the player nets against the other arrivals:
        // stacks, and created gear (an item entity taken and one made in its place is a re-creation, no row).
        uint64_t in = 0, out_of = 0;
        for (uint32_t k = 0; k < n; ++k) {
            const Op& o = ops[k];
            if (used[k] || o.item != item || o.holder != player) continue;
            if (arrival(o.kind) && o.player) in += o.pide ? 0 : o.amount;
            else if (take(o.kind)) out_of += o.amount;
        }
        uint64_t left = in > out_of ? in - out_of : 0;
        for (uint32_t k = i; k < n; ++k) {
            const Op& a = ops[k];
            if (used[k] || !arrival(a.kind) || !a.player || a.holder != player || a.item != item || a.amount == 0) continue;
            if (!a.pide && !left) continue;
            const uint32_t count = a.pide ? a.amount : static_cast<uint32_t>(a.amount < left ? a.amount : left);
            if (!a.pide) left -= count;
            // where it came from: a take of the same item (the same item entity for gear) from another holder
            uint32_t from = 0;
            for (uint32_t j = 0; j < n && !from; ++j) {
                const Op& t = ops[j];
                if (!take(t.kind) || t.item != item || t.holder == player || t.holder == 0) continue;
                if (a.pide != 0 && t.pide != a.pide) continue;
                from = t.holder;
            }
            // a moved stack (no item entity, nothing to read after the commit) from the same holder as an earlier row of
            // this player and item joins that row, so a loot-all of many stacks is one row, not cap rows and truncated
            if (a.kind == OpKind::PutMoved && !a.pide) {
                const uint32_t kind = from ? KILN_RECEIVED_INVENTORY : KILN_RECEIVED_UNKNOWN;
                const uint32_t source = from ? from : tx.source;
                bool joined = false;
                for (uint32_t w = 0; w < out.rows && !joined; ++w) {
                    KilnItemsReceived& m = rows[w].r;
                    if (rows[w].read_after || m.pide || m.player != player || m.item != item || m.kind != kind || m.source != source)
                        continue;
                    m.count += count;
                    joined = true;
                }
                if (joined) continue;
            }
            if (out.rows >= cap) {
                out.truncated = true;
                return out;
            }
            Row& row = rows[out.rows++];
            row = Row{};
            row.op = k;
            row.read_after = a.kind == OpKind::PutNew;
            KilnItemsReceived& r = row.r;
            r.player = player;
            r.item = item;
            r.count = count;
            r.slot = a.slot;
            r.pide = a.pide;
            r.rarity = 0xFF;
            if (from) {
                r.kind = KILN_RECEIVED_INVENTORY;
                r.source = from;
            } else if (a.kind == OpKind::PutNew) {
                r.kind = tx.source ? KILN_RECEIVED_WORLD : KILN_RECEIVED_CREATED;
                r.source = tx.source;
            } else {
                r.kind = KILN_RECEIVED_UNKNOWN;
                r.source = tx.source;
            }
            if (link.pide && a.kind == OpKind::PutNew && player == tx.replace.holder && item == tx.replace.new_item) {
                r.flags |= KILN_RECEIVED_REPLACES;
                row.replaces = link;
            }
            if (tx.pickup && tx.operator_entity == player) r.flags |= KILN_RECEIVED_PICKUP;
            if (tx.kiln) {
                r.flags |= KILN_RECEIVED_BY_KILN;
                r.owner = tx.owner;
                r.ticket = tx.ticket;
            }
            r.step = tx.step;
        }
    }
    return out;
}

// The entity whose origin the rows need: the source of the WORLD rows (each names the transaction's source); 0: no WORLD
// row (nothing to ask).
inline uint32_t world_source(const Row* rows, uint32_t n) {
    for (uint32_t i = 0; i < n; ++i)
        if (rows[i].r.kind == KILN_RECEIVED_WORLD && rows[i].r.source) return rows[i].r.source;
    return 0;
}

// kiln.spawn's origin() answer as the rows' origin: MOD with the owner, stamp and mod only for KILN_OK with state SPAWNED
// (checked: the entity under the id was the one Kiln made); NONE, GONE, UNCHECKED, an error: UNKNOWN. Never GAME.
inline Origin origin_from(KilnResult rc, const KilnSpawnOrigin& o) {
    Origin out;
    if (rc != KILN_OK || o.state != KILN_SPAWN_ORIGIN_SPAWNED) return out;
    out.code = KILN_RECEIVED_ORIGIN_MOD;
    out.owner = o.owner;
    out.stamp = o.stamp;
    size_t n = 0;
    while (n < sizeof out.mod - 1 && n < sizeof o.mod && o.mod[n]) ++n;
    std::memcpy(out.mod, o.mod, n);
    out.mod[n] = 0;
    return out;
}

// Puts `o` on the WORLD rows whose source is `source`; every other row keeps UNKNOWN (an INVENTORY row's source is a holder,
// a CREATED row has none).
inline void apply_origin(Row* rows, uint32_t n, uint32_t source, const Origin& o) {
    if (!source) return;
    for (uint32_t i = 0; i < n; ++i)
        if (rows[i].r.kind == KILN_RECEIVED_WORLD && rows[i].r.source == source) rows[i].origin = o;
}

// The record queued for a row (received.cpp queue): the v2 row (the replaced item only with its flag), then its origin.
inline KilnItemsReceivedV3 to_v3(const Row& row) {
    KilnItemsReceivedV3 v{};
    v.v2.row = row.r;
    const Link& l = row.replaces;
    if (l.pide && (v.v2.row.flags & KILN_RECEIVED_REPLACES)) {
        v.v2.replaces = l.pide;
        v.v2.replaces_stamp = l.stamp;
        v.v2.replaces_item = l.item;
        v.v2.replaces_slot = l.slot;
    } else {
        v.v2.row.flags &= ~static_cast<uint32_t>(KILN_RECEIVED_REPLACES);
    }
    if (row.r.kind == KILN_RECEIVED_WORLD && row.origin.code != KILN_RECEIVED_ORIGIN_UNKNOWN) {
        v.source_origin = row.origin.code;
        v.source_owner = row.origin.owner;
        v.source_stamp = row.origin.stamp;
        std::memcpy(v.source_mod, row.origin.mod, sizeof v.source_mod);
        v.source_mod[sizeof v.source_mod - 1] = 0;
    }
    return v;
}

// The fresh reward a commit delivers (v5): straight from the source every arrival that is made new, from the ground the rows
// of the loose item. What another inventory held is no reward.
inline void apply_reward(Row* rows, uint32_t n, uint64_t reward, uint32_t source, bool ground) {
    if (!reward) return;
    for (uint32_t i = 0; i < n; ++i) {
        const uint32_t kind = rows[i].r.kind;
        if (ground ? kind != KILN_RECEIVED_WORLD : kind != KILN_RECEIVED_WORLD && kind != KILN_RECEIVED_CREATED) continue;
        rows[i].reward = reward;
        rows[i].reward_source = source;
        rows[i].reward_flags = ground ? static_cast<uint32_t>(KILN_RECEIVED_REWARD_GROUND) : 0u;
    }
}
inline KilnItemsReceivedV5 to_v5(const Row& row) {
    KilnItemsReceivedV5 v{};
    v.v3 = to_v3(row);
    v.reward = row.reward;
    v.reward_source = row.reward_source;
    v.reward_flags = row.reward_flags;
    return v;
}

// After the hook read the item entities a commit created (rows with read_after: pide set when the slot now holds gear of
// that item): gear rows get the GEAR flag, and plain rows of one player, item, kind, source, flags, link and origin merge
// into the first of them (its slot), counts added. Returns the rows left; order kept.
inline uint32_t finish(Row* rows, uint32_t n) {
    uint32_t w = 0;
    for (uint32_t i = 0; i < n; ++i) {
        KilnItemsReceived& r = rows[i].r;
        if (r.pide) {
            r.flags |= KILN_RECEIVED_GEAR;
            rows[w++] = rows[i];
            continue;
        }
        bool merged = false;
        for (uint32_t j = 0; j < w && !merged; ++j) {
            KilnItemsReceived& m = rows[j].r;
            if (m.pide || m.player != r.player || m.item != r.item || m.kind != r.kind || m.source != r.source ||
                m.flags != r.flags || !(rows[j].replaces == rows[i].replaces) || !(rows[j].origin == rows[i].origin))
                continue;
            m.count += r.count;
            merged = true;
        }
        if (!merged) rows[w++] = rows[i];
    }
    return w;
}

}  // namespace kitems::received
