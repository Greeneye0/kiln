// SPDX-License-Identifier: MIT
// kiln.items: what a container can be upgraded to (ContainerBlock.Upgrade, ContainerBlock.StockUpgrade), the part that needs no
// game memory, so a host test runs it (container_upgrade_test.cpp). container_upgrade.cpp reads the game; this decides.
//
// The game's storage window offers a chest two upgrades, each a recipe and the template the chest becomes: the first makes it
// bigger, the second makes it crafting stock. The game takes the player's request at its word: it does not look whether the
// container has that offer. So for every container that is listed here, the request has to be one of its own offers.
#pragma once
#include <algorithm>
#include <cstdint>
#include <cstring>
#include <map>
#include <vector>

#include "containers_logic.h"  // Guid16

namespace kitems::upgrades {

using containers::Guid16;

constexpr uint32_t kMaxKinds = 65536;
constexpr size_t kMaxRows = 256;           // stop accepting refusals this far behind the tick thread
constexpr size_t kOfferSize = 0x20;  // kiln-game-value: kept: a recipe GUID and a target template GUID (docs/re/items.md 33)
constexpr size_t kPartSize = 2 * kOfferSize;  // kiln-game-value: kept: UpgradeStorage is two offers, bigger and crafting stock (docs/re/items.md 33)
constexpr uint32_t kLinks = 16;            // an inventory's pages

struct Offer {
    Guid16 recipe;    // what the window shows and the player pays
    Guid16 target;    // the template the request names
    uint32_t id = 0;  // the recipe's id; 0: not offered
    bool on() const { return id != 0; }
    bool operator==(const Offer& o) const { return recipe == o.recipe && target == o.target && id == o.id; }
};
struct Kind {
    Offer bigger;  // becomes another container
    Offer stock;   // stays, and is its base's crafting stock from then on
};
enum class Ask : uint8_t { None, Bigger, Stock };

inline Ask asked(const Kind& k, uint32_t recipe, const Guid16& target) {
    if (k.bigger.on() && k.bigger.id == recipe && k.bigger.target == target) return Ask::Bigger;
    if (k.stock.on() && k.stock.id == recipe && k.stock.target == target) return Ask::Stock;
    return Ask::None;
}

// Why a request is refused (KILN_UPGRADE_* of containers_internal.h).
enum class Refuse : uint32_t { No = 0, NotOffered = 1, NoBase = 2, AlreadyStock = 3, StockOff = 4, OwnPage = 5, Busy = 6 };

struct Facts {
    int32_t base = -1;       // a base covers it: 1 yes, 0 no, -1 not known now
    bool stock_now = false;  // it is crafting stock already
    bool stock_ok = true;    // one container can be made crafting stock here
    bool own_page = false;   // an unsafe self-link after the first page, or unreadable links
};
inline Refuse refuse(Ask ask, const Facts& f) {
    if (ask == Ask::None) return Refuse::NotOffered;
    if (ask == Ask::Bigger) return f.own_page ? Refuse::OwnPage : Refuse::No;
    if (!f.stock_ok || f.base < 0) return Refuse::StockOff;
    if (f.stock_now) return Refuse::AlreadyStock;
    return f.base == 0 ? Refuse::NoBase : Refuse::No;
}
inline bool own_page(const uint32_t (&links)[kLinks], uint32_t entity) {
    // The engine explicitly copies its own first page to the new entity (server 0x1aa9e8). No later page gets a copy.
    return entity && std::find(links + 1, links + kLinks, entity) != links + kLinks;
}

// What the storage window reads: the game's part, with an offer that does not count now left empty (no button).
inline void fill(const Kind& k, bool stock_now, uint8_t (&out)[kPartSize]) {
    std::memset(out, 0, sizeof out);
    const auto put = [&](size_t at, const Offer& o) {
        if (!o.on()) return;
        std::memcpy(out + at, o.recipe.b, 16);
        std::memcpy(out + at + 16, o.target.b, 16);
    };
    put(0, k.bigger);
    if (!stock_now) put(kOfferSize, k.stock);
}

// What happened, for the tick thread.
enum class What : uint32_t { Bigger = 0, Stock = 1, Refused = 2 };
struct Row {
    uint32_t container = 0, player = 0;
    What what = What::Refused;
    Refuse why = Refuse::No;
    double at[3] = {};  // where the container stands
    Guid16 target;      // resulting template, unchanged for stock
    uint32_t step = 0, incarnation = 0;
};
static_assert(sizeof(Row) == 64);  // kiln-game-value: not a game value: Kiln's own row (KilnContainerUpgrade)

using Table = std::map<Guid16, Kind>;

}  // namespace kitems::upgrades
