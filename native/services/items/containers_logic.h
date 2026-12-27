// SPDX-License-Identifier: MIT
// kiln.items: a container that takes only some items (ContainerBlock.Accepts, Containers.SetAccepts), the part that needs no
// game memory, so a host test runs it (containers_logic_test.cpp): whose filter counts, what one slot transfer or a whole
// quick stack may do, and how refusals are put together for the player. containers.cpp reads the game; this decides.
//
// A filter is a sorted list of item ids: Kiln.Items works out an ItemSelector once, because the check runs inside the game's
// inventory transaction, where no mod code may run. It says what may go IN. Nothing here ever stops an item from leaving, and
// nothing is taken out of a container when a filter comes or changes.
#pragma once
#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <map>
#include <memory>
#include <unordered_map>
#include <vector>

#include "moves.h"

namespace kitems::containers {

struct Guid16 {
    uint8_t b[16] = {};
    bool operator<(const Guid16& o) const { return std::memcmp(b, o.b, 16) < 0; }
    bool operator==(const Guid16& o) const { return std::memcmp(b, o.b, 16) == 0; }
    bool zero() const { return *this == Guid16{}; }
};

constexpr uint32_t kMaxItems = 65536;     // items one filter lists
constexpr uint32_t kMaxFilters = 65536;   // filters of either kind
constexpr size_t kMaxRefusals = 256;      // rows waiting for the tick thread

struct Filter {
    uint32_t incarnation = 0;  // placed filters only
    std::vector<uint32_t> items;  // sorted, no duplicates, no 0
    bool takes(uint32_t item) const { return std::binary_search(items.begin(), items.end(), item); }
};
using FilterRef = std::shared_ptr<const Filter>;

inline FilterRef make_filter(const uint32_t* items, uint32_t n, uint32_t incarnation = 0) {
    auto f = std::make_shared<Filter>();
    f->incarnation = incarnation;
    if (n) f->items.assign(items, items + n);
    std::sort(f->items.begin(), f->items.end());
    f->items.erase(std::unique(f->items.begin(), f->items.end()), f->items.end());
    f->items.erase(std::remove(f->items.begin(), f->items.end(), 0u), f->items.end());
    return f;
}

// The filters: of a kind of container (its template) and of one placed container, whose own filter counts instead of its
// kind's. A snapshot is never changed after it is published.
struct Table {
    std::map<Guid16, FilterRef> templates;
    std::unordered_map<uint32_t, FilterRef> entities;
    bool empty() const { return templates.empty() && entities.empty(); }
    const Filter* placed(uint32_t entity) const {
        const auto it = entities.find(entity);
        return it == entities.end() ? nullptr : it->second.get();
    }
    const Filter* kind(const Guid16& t) const {
        const auto it = templates.find(t);
        return it == templates.end() ? nullptr : it->second.get();
    }
};

// One slot transfer: `src` goes to `dst`; with `swap` (the game's whole-stack transfer onto another item) `dst` goes back to
// where `src` was. from / to: the two containers' filters (null: none). Returns the item that may not go in, and in *into_from
// whether it is the one coming back. 0: the transfer may run. Inside one container nothing is checked: nothing goes in.
inline uint32_t refused_item(const Stack& src, const Stack& dst, bool swap, const Filter* from, const Filter* to, bool same_owner,
                             bool* into_from) {
    *into_from = false;
    if (same_owner || is_empty(src)) return 0;
    if (to && !to->takes(src.item)) return src.item;
    // The game's stack key includes the item entity (server 0x1b78aa). Equal kinds of equipment can still swap.
    if (swap && from && !is_empty(dst) && (dst.item != src.item || dst.pide != src.pide) && !from->takes(dst.item)) {
        *into_from = true;
        return dst.item;
    }
    return 0;
}

// A whole-inventory transfer into a container with a filter: the stacks it does not take are kept where they are, the rest
// moves as always. `mine[i]`: page i is one the game takes from (not a player's worn things or action bar): only those count
// as a try. `known`: for a quick stack, whether the container already holds the item (the game moves nothing else).
// Returns the first refused item of the try, 0 when there is none; *kinds is how many different items were refused.
template <class Mine, class Known>
uint32_t keep_refused(const Filter& to, const Page* pages, size_t n, Mine&& mine, Known&& known, Verdict* v, uint32_t* kinds) {
    uint32_t first = 0;
    std::vector<uint32_t> seen;
    for (size_t p = 0; p < n; ++p)
        for (const Stack& s : pages[p].s) {
            if (is_empty(s) || to.takes(s.item)) continue;
            bool already = false;
            for (uint32_t i = 0; i < v->keep_count && !already; ++i) already = v->keep[i] == s.slot;
            if (already) continue;  // a transfer rule or a handler kept it: that is why it stays
            keep_slot(v, s.slot);
            if (!mine(p) || !known(s.item)) continue;
            if (!first) first = s.item;
            if (std::find(seen.begin(), seen.end(), s.item) == seen.end()) seen.push_back(s.item);
        }
    *kinds = static_cast<uint32_t>(seen.size());
    return first;
}

// What a player is told: one row for one try.
struct Refusal {
    uint32_t container = 0, player = 0, item = 0, kinds = 0;  // item: the first one refused; kinds: how many different ones
    uint64_t step = 0;
};
static_assert(sizeof(Refusal) == 24);  // kiln-game-value: not a game value: Kiln's own row

// The same player at the same container in the same step is one try (an action that runs several transfers).
inline void add_refusal(std::vector<Refusal>& rows, const Refusal& r) {
    for (Refusal& x : rows)
        if (x.step == r.step && x.player == r.player && x.container == r.container) {
            if (x.item != r.item) x.kinds += r.kinds;
            return;
        }
    if (rows.size() < kMaxRefusals) rows.push_back(r);
}

}  // namespace kitems::containers
