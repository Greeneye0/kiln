// SPDX-License-Identifier: MIT
// gate: binder playerState (what a removed mod's list changes leave behind)
//
// One entry (a skill node or a knowledge id) of one character that mods' list writes changed. The entry keeps what it held
// before the first of them and every change since in the game's order, each a mod's or the character's own (the game, the
// player, a mod's one-shot call). What the entry must hold without a mod is what is left when that mod's changes are left
// out: so a removal gives back what the mod took, takes what it gave, and leaves what the character got meanwhile and what
// another mod's list still holds. Pure (no game, no Gate): gate_players.cpp fills it on the tick thread.
#pragma once
#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <vector>

namespace kiln::gate_players::ledger {

constexpr uint32_t kMost = UINT32_MAX;

// One change of an entry's value. `give`: an entry that holds nothing holds this, any other stays (a list's add). Else a
// number v becomes clamp(v + add, lo, hi), and a Flags entry's bits become (v & keep) | set
struct Change {
    int64_t add = 0;
    uint32_t lo = 0, hi = kMost;
    uint32_t keep = kMost, set = 0;
    uint32_t give = 0;

    uint32_t of(uint32_t v, bool flags) const {
        if (give) return v ? v : give;
        if (flags) return (v & keep) | set;
        return static_cast<uint32_t>(std::clamp<int64_t>(static_cast<int64_t>(v) + add, lo, hi));
    }
};
inline Change give(uint32_t v) { Change c; return c.give = v, c; }
inline Change exactly(uint32_t v) { Change c; return c.lo = c.hi = c.set = v, c.keep = 0, c; }
inline Change raise(uint32_t by, uint32_t most) { Change c; return c.add = by, c.hi = most, c; }
inline Change lower(uint32_t by, uint32_t most) { Change c; return c.add = -static_cast<int64_t>(by), c.hi = most, c; }
inline Change at_least(uint32_t v, uint32_t most) { Change c; return c.lo = std::min(v, most), c.hi = most, c; }
inline Change bits(uint32_t set, uint32_t clear = 0) { Change c; return c.set = set, c.keep = ~clear, c; }
// a, then b, as one change (neither gives)
inline Change then(const Change& a, const Change& b) {
    Change c;
    const auto in = [&](uint32_t v) { return static_cast<uint32_t>(std::clamp<int64_t>(static_cast<int64_t>(v) + b.add, b.lo, b.hi)); };
    c.add = a.add + b.add, c.lo = in(a.lo), c.hi = in(a.hi);
    c.keep = a.keep & b.keep, c.set = (a.set & b.keep) | b.set;
    return c;
}

struct Entry {
    struct Op {
        uint64_t layer;  // whose: a mod's layer, 0: the character's own
        uint64_t seq;    // the game's order over every entry (a removal goes back from the last)
        Change c;
    };
    bool flags = false;      // a Flags entry (value: its bits)
    uint32_t most = kMost;   // the highest value (a Bool or a plain node: 1)
    uint32_t base = 0;       // before the first op
    uint32_t value = 0;      // what the game holds, as last read or answered
    std::vector<Op> ops;

    // what the entry must hold: every op that is left, in order
    uint32_t due() const { return fold(ops); }
    // a mod's list holds something of it, or what it must hold is not there yet (on its way back, or the game refused it): what a
    // list says of it counts then, also when nothing changes
    bool open() const { return !ops.empty() || base != value; }
    bool has(uint64_t layer) const {
        return std::any_of(ops.begin(), ops.end(), [&](const Op& o) { return o.layer == layer; });
    }
    uint64_t last_seq(uint64_t layer) const {
        uint64_t s = 0;
        for (const Op& o : ops)
            if (o.layer == layer) s = o.seq;
        return s;
    }

    // The character's own change c (the game's, the player's, a one-shot call's): no removal takes it back. One that leaves
    // the same whatever was there before (a Bool known, everything forgotten) settles the entry: no mod holds it any more
    void own(const Change& c) {
        value = c.of(value, flags);
        settle(c);
    }
    // The value read now: a difference from the last known is the character's own change. Nothing left of it: the same as
    // forgotten (the game lowers a node only by a reset, and knowledge never)
    void seen(uint32_t now) {
        if (now != value) own(difference(value, now));
    }
    // A mod's change, which the game made (or, a change of nothing: what the mod's list says of an entry others hold too).
    // The mod's earlier ones are left out, or a level taken before joins the one taken now, where that never shows, whichever
    // mods are removed later
    void by(uint64_t layer, uint64_t seq, const Change& c) {
        ops.push_back(Op{layer, seq, c});
        for (size_t i = ops.size() - 1; i-- > 0;) {
            if (ops[i].layer != layer) continue;
            std::vector<Op> less = ops;
            less.erase(less.begin() + static_cast<ptrdiff_t>(i));
            if (!same(less)) {
                if (c.give || ops[i].c.give) continue;
                less.back().c = then(ops[i].c, ops.back().c);
                if (!same(less)) continue;
            }
            ops = std::move(less);
        }
        tidy();
    }
    // without the layer's changes. The caller has the game make value what is due then
    void drop(uint64_t layer) {
        std::erase_if(ops, [&](const Op& o) { return o.layer == layer; });
        tidy();
    }

private:
    uint32_t fold(const std::vector<Op>& list) const {
        uint32_t v = base;
        for (const Op& o : list) v = o.c.of(v, flags);
        return v;
    }
    // Is `less` the same as ops, whichever mods' changes are dropped later? Asked for up to 8 mods on one entry
    bool same(const std::vector<Op>& less) const {
        std::vector<uint64_t> mods;
        for (const Op& o : ops)
            if (o.layer && std::find(mods.begin(), mods.end(), o.layer) == mods.end()) mods.push_back(o.layer);
        if (mods.size() > 8) return false;
        for (uint32_t out = 0; out < 1u << mods.size(); ++out) {
            const auto left = [&](const std::vector<Op>& list) {
                uint32_t v = base;
                for (const Op& o : list)
                    if (!o.layer || !(out >> (std::find(mods.begin(), mods.end(), o.layer) - mods.begin()) & 1)) v = o.c.of(v, flags);
                return v;
            };
            if (left(ops) != left(less)) return false;
        }
        return true;
    }
    Change difference(uint32_t from, uint32_t to) const {
        if (to == 0) return exactly(0);
        if (flags) return bits(to & ~from, from & ~to);
        return to > from ? raise(to - from, most) : lower(from - to, most);
    }
    void settle(const Change& c) {
        const uint32_t high = flags ? kMost : most;
        if (c.of(0, flags) == c.of(high, flags)) {
            base = c.of(0, flags);
            ops.clear();
            return;
        }
        ops.push_back(Op{0, 0, c});
        tidy();
    }
    // the character's own changes next to each other are one, and before every mod's they are what was there before
    void tidy() {
        std::vector<Op> out;
        out.reserve(ops.size());
        for (const Op& o : ops) {
            if (o.layer == 0 && out.empty()) base = o.c.of(base, flags);
            else if (o.layer == 0 && out.back().layer == 0) out.back().c = then(out.back().c, o.c);
            else out.push_back(o);
        }
        ops = std::move(out);
    }
};

}  // namespace kiln::gate_players::ledger
