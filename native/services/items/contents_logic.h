// SPDX-License-Identifier: MIT
// kiln.items.received's listen_contents (kiln_items_received.h v4, 1.0.0): the pure part, host-tested
// (tests/contents_test.cpp): what came into and went out of the holders that are not players, put together per holder
// over the transactions of one sim step. received.cpp reads each transaction (its op list, each slot's holder) inside the
// game's commit and hands it here; nothing here touches game memory.
//
// The rule (docs/kiln/services/items.md "A container's contents changed"): plain stacks count as a net per item over the
// whole step. A piece of gear is followed by its item entity: one that left and came back, in one transaction or two, is
// nothing; another piece of the same item in its place is came 1 and went 1. A holder whose net is empty is no change.
#pragma once
#include <cstdint>
#include <unordered_map>
#include <vector>

#include "received_logic.h"

namespace kitems::contents {

using received::Op;
using received::OpKind;

constexpr uint32_t kMaxChanges = 4096;  // holders per step (more: dropped and counted)
constexpr uint32_t kMaxLines = 512;     // items and pieces kept per holder and step (more: INCOMPLETE)

constexpr bool in(OpKind k) { return k == OpKind::PutNew || k == OpKind::PutMoved; }
constexpr bool out(OpKind k) { return k == OpKind::Take || k == OpKind::TakeMoved || k == OpKind::Destroy; }

// Whether this op changes the contents of something that is no player.
constexpr bool counts(const Op& o) {
    return o.holder != 0 && !o.player && o.item != 0 && (in(o.kind) || out(o.kind)) && (o.amount != 0 || o.kind == OpKind::Destroy);
}

// Who did it, as far as the transaction says: the player on the other side, else its operator when that is a player.
struct Who {
    uint32_t player = 0;
    bool many = false;
};
inline Who who(const Op* ops, uint32_t n, uint32_t operator_player) {
    Who w;
    for (uint32_t i = 0; i < n; ++i) {
        const Op& o = ops[i];
        if (!o.player || !o.holder || !(in(o.kind) || out(o.kind))) continue;
        if (w.player && w.player != o.holder) return {0, true};
        w.player = o.holder;
    }
    if (!w.player) w.player = operator_player;
    return w;
}

struct Line {
    uint32_t item = 0;
    uint32_t pide = 0;  // 0: plain stacks (net counts them); else one piece of gear (net is -1, 0 or 1)
    int64_t net = 0;
};

struct Change {
    uint32_t container = 0;
    uint32_t player = 0;
    bool many_players = false;
    bool kiln = true;         // every transaction so far was a kiln.items request of `owner`
    KilnOwner owner = 0;
    bool incomplete = false;
    uint64_t step = 0;
    std::vector<Line> lines;  // in the order the items were first touched
};

// The transactions of one step, one Change per holder, in the order the holders were first touched.
class Step {
public:
    // One committed transaction. `cut`: its op list was longer than what was read. Returns the holders dropped.
    uint32_t add(const Op* ops, uint32_t n, const received::Tx& tx, uint32_t operator_player, bool cut) {
        const Who w = who(ops, n, operator_player);
        uint32_t dropped = 0;
        ++serial_;
        for (uint32_t i = 0; i < n; ++i) {
            const Op& o = ops[i];
            if (!counts(o)) continue;
            Change* c = change(o.holder, tx, w, &dropped);
            if (!c) continue;
            if (cut) c->incomplete = true;
            line(c, o);
        }
        return dropped;
    }

    bool empty() const { return changes_.empty(); }
    void clear() {
        changes_.clear();
        touched_.clear();
        index_.clear();
    }

    // The rows of the step: per holder one row per item with something left of it. Clears the step.
    void take(std::vector<KilnItemsContents>* rows) {
        for (const Change& c : changes_) {
            const size_t first = rows->size();
            for (const Line& l : c.lines) {
                // A cut list or an unknown destroy count can hide a change even when the visible part nets
                // to zero. Keep one row so the listener knows to read this inventory again.
                if (l.net == 0 && !(c.incomplete && rows->size() == first && &l == &c.lines.back())) continue;
                KilnItemsContents* r = nullptr;
                for (size_t k = first; k < rows->size() && !r; ++k)
                    if ((*rows)[k].item == l.item) r = &(*rows)[k];
                if (!r) {
                    KilnItemsContents v{};
                    v.container = c.container;
                    v.item = l.item;
                    v.player = c.many_players ? 0 : c.player;
                    if (c.kiln) v.flags |= KILN_CONTENTS_BY_KILN;
                    if (c.many_players) v.flags |= KILN_CONTENTS_MANY_PLAYERS;
                    if (c.incomplete) v.flags |= KILN_CONTENTS_INCOMPLETE;
                    v.owner = c.kiln ? c.owner : 0;
                    v.step = c.step;
                    rows->push_back(v);
                    r = &rows->back();
                }
                // plain stacks and pieces of one item: both sides add up, never cancel (another piece is another thing)
                if (l.net > 0) r->came = sum(r->came, l.net);
                else r->went = sum(r->went, -l.net);
            }
        }
        clear();
    }

private:
    static uint32_t sum(uint32_t a, int64_t b) {
        const int64_t v = static_cast<int64_t>(a) + b;
        return v > 0xFFFFFFFFll ? 0xFFFFFFFFu : static_cast<uint32_t>(v);
    }

    Change* change(uint32_t holder, const received::Tx& tx, const Who& w, uint32_t* dropped) {
        const Key key{tx.step, holder};
        const auto it = index_.find(key);
        if (it == index_.end()) {
            if (changes_.size() >= kMaxChanges) {
                ++*dropped;
                return nullptr;
            }
            index_.emplace(key, static_cast<uint32_t>(changes_.size()));
            Change c;
            c.container = holder;
            c.player = w.player;
            c.many_players = w.many;
            c.kiln = tx.kiln;
            c.owner = tx.kiln ? tx.owner : 0;
            c.step = tx.step;
            changes_.push_back(std::move(c));
            touched_.push_back(serial_);
            return &changes_.back();
        }
        Change* c = &changes_[it->second];
        if (touched_[it->second] != serial_) {  // another transaction of the step on the same holder
            touched_[it->second] = serial_;
            if (w.many || (w.player && c->player && w.player != c->player)) c->many_players = true;
            if (!c->player) c->player = w.player;
            if (!tx.kiln || tx.owner != c->owner) c->kiln = false;
        }
        return c;
    }

    static void line(Change* c, const Op& o) {
        // a thrown-away stack whose count was not read: the change is reported, its number is not known
        const uint32_t pide = o.pide == 0xFFFFFFFFu ? 0 : o.pide;
        if (o.kind == OpKind::Destroy && o.amount == 0 && !pide) c->incomplete = true;
        const int64_t amount = pide ? 1 : o.amount ? o.amount : 1;
        const int64_t net = in(o.kind) ? amount : -amount;
        for (Line& l : c->lines)
            if (l.item == o.item && l.pide == pide) {
                l.net += net;
                return;
            }
        if (c->lines.size() >= kMaxLines) {
            c->incomplete = true;
            return;
        }
        c->lines.push_back(Line{o.item, pide, net});
    }

    std::vector<Change> changes_;
    std::vector<uint64_t> touched_;  // per change: the transaction that touched it last
    struct Key {
        uint64_t step;
        uint32_t holder;
        bool operator==(const Key&) const = default;
    };
    struct Hash {
        size_t operator()(Key k) const { return std::hash<uint64_t>{}(k.step) ^ std::hash<uint32_t>{}(k.holder); }
    };
    std::unordered_map<Key, uint32_t, Hash> index_;
    uint64_t serial_ = 0;
};

}  // namespace kitems::contents
