// SPDX-License-Identifier: MIT
#pragma once
// ToolMaterials.TrySnapshot (kiln.tools material_snapshot) without engine code: host tests drive it through fake sources,
// material_runtime.inl through the game's own readers.
//
// The building operation pays a tool family's placement item from two supplies (docs/kiln/services/tool-payment.md):
// the player's own inventories first (removeItems: every slot of every linked inventory), then the crafting-stock
// containers of the base the player stands in (BaseStockForPlayer: the base's list A, only with the player's
// CanAccessInventories right). The server world's Pre copies both, per in-game player, into owned immutable values; any
// thread reads them. A read that fails or is partial publishes nothing for that player: an unknown count is never 0, and
// the two supplies are counted apart, never split from an aggregate. Observation only: payment resolves again at use.
#include "presentation.h"
#include <algorithm>
#include <cstdint>
#include <map>
#include <memory>
#include <mutex>
#include <optional>
#include <vector>

namespace kiln::tools::material {
// One item's count in a supply. A Counts list is sorted by item, one entry per item, no zero counts: an absent item
// holds none, because the list comes from a complete read.
struct Count {uint32_t item; uint64_t count;};
using Counts=std::vector<Count>;
inline uint64_t count_of(const Counts& counts,uint32_t item) {
    const auto i=std::lower_bound(counts.begin(),counts.end(),item,[](const Count& c,uint32_t v){return c.item<v;});
    return i!=counts.end()&&i->item==item?i->count:0;
}
// Sums one more stack into `into` (saturating; an item 0 or a count 0 adds nothing).
inline void add_count(std::map<uint32_t,uint64_t>& into,uint32_t item,uint64_t count) {
    if(!item||!count)return;
    auto& total=into[item];total=saturated_add(total,count);
}
inline Counts to_counts(const std::map<uint32_t,uint64_t>& sums) {
    Counts out;out.reserve(sums.size());
    for(const auto& [item,count]:sums)if(item&&count)out.push_back({item,count});
    return out;
}

// A player as the live record shows them on this step: the connection (handle, slot | generation << 6) and account
// identify one login; `access` is the game's own CanAccessInventories test (BasicPlayerInfos + 0x9D bit 0x02).
struct Player {uint32_t entity{},slot{},handle{};uint64_t account{};bool access{};};
enum class Base : uint8_t {None,Found,Unknown};
// The player's held item (the game's MainHand resolution) and the server's copy of their terrain-material choice
// (SlotSelection.materialSelection.terrainMaterialItemId).
struct Held {uint32_t item{},terrain{};};

// The game, read on the server world's tick thread only. Each call either reads its whole answer or says it could not.
class Sources {
public:
    virtual ~Sources()=default;
    // In-game players whose live record agrees with the players service. false: the player list itself is unreadable.
    // A player whose own record could not be confirmed is left out (and so gets no publication).
    virtual bool players(std::vector<Player>& out)=0;
    // Per-item counts of every slot of every inventory linked to the entity's initialized InventorySetup.
    // false: any part could not be read (no setup, not initialized, a fault, fewer slots than the setup links).
    virtual bool inventory(uint32_t entity,Counts& out)=0;
    // The base the player stands in, by the game's own lookup. None: not in a base. Unknown: the position or lookup failed.
    virtual Base base_of(uint32_t player,uint32_t& index)=0;
    // The base's crafting-stock containers (the game's list A), complete. false: unreadable.
    virtual bool storage(uint32_t base,std::vector<uint32_t>& out)=0;
    // false: the selection could not be read; the snapshot then reports no selected item (its counts stand).
    virtual bool held(uint32_t player,Held& out)=0;
};

// One player's published observation. Values only, no game pointer; shared, never changed after publication.
struct Publication {
    uint64_t session{},revision{},step{};
    Player player;
    int32_t base{-1};       // the base whose stock was counted; -1: none (no right, or not standing in a base)
    Held held;              // zero when unread
    uint32_t held_root{};   // the family root of held.item (a brush maps to its root), 0: none
    std::shared_ptr<const Counts> backpack,chests;
};
inline bool operator==(const Count& a,const Count& b) {return a.item==b.item&&a.count==b.count;}
inline bool same_content(const Publication& a,const Publication& b) {
    return a.session==b.session&&a.player.entity==b.player.entity&&a.player.slot==b.player.slot&&
        a.player.handle==b.player.handle&&a.player.account==b.player.account&&a.player.access==b.player.access&&
        a.base==b.base&&a.held.item==b.held.item&&a.held.terrain==b.held.terrain&&a.held_root==b.held_root&&
        a.backpack&&b.backpack&&a.chests&&b.chests&&*a.backpack==*b.backpack&&*a.chests==*b.chests;
}

// What a reader knows now, from any thread: the server world's session and step, and the players service's last view of
// the actor (empty unless in game from the game's records).
struct Now {uint64_t session{},step{};std::optional<Player> player;};
enum class ReadResult : uint8_t {Ok,Invalid,NotFound,Unavailable};
// A publication older than this many server steps is not served (a producer that stopped is not a current observation).
constexpr uint64_t max_age_steps=64;
// Stock lists beyond these are refused as implausible instead of being cut short.
constexpr size_t max_containers=65536;

class Producer {
    mutable std::mutex gate_;
    std::map<uint32_t,std::shared_ptr<const Publication>> published_; // by player entity
    uint64_t revision_{}; // last revision handed out (under gate_)
public:
    struct Pass {bool players{};uint32_t published{},unknown{};};
    // Tick thread. Reads every in-game player once and replaces all publications: a player who left, or whose supplies
    // could not be read in full this time, has none afterwards. Bases are read once per pass.
    Pass refresh(uint64_t session,uint64_t step,Sources& source,const Registry& families) {
        Pass pass;
        std::vector<Player> players;
        if(!session||!source.players(players)) {clear();return pass;}
        pass.players=true;
        const auto none=std::make_shared<const Counts>();
        std::map<uint32_t,std::shared_ptr<const Counts>> bases; // nullptr: unknown this pass
        std::map<uint32_t,std::shared_ptr<Publication>> staged;
        for(const auto& player:players) {
            if(!player.entity||staged.contains(player.entity)){++pass.unknown;continue;}
            Counts bag;
            if(!source.inventory(player.entity,bag)){++pass.unknown;continue;}
            std::shared_ptr<const Counts> chests=none;int32_t base=-1;
            if(player.access) {
                uint32_t index=0;
                const auto where=source.base_of(player.entity,index);
                if(where==Base::Unknown){++pass.unknown;continue;}
                if(where==Base::Found) {
                    auto cached=bases.find(index);
                    if(cached==bases.end())cached=bases.emplace(index,read_base(source,index)).first;
                    if(!cached->second){++pass.unknown;continue;}
                    chests=cached->second;base=int32_t(index);
                }
            }
            Held held;
            if(!source.held(player.entity,held))held={};
            auto value=std::make_shared<Publication>();
            value->session=session;value->step=step;value->player=player;value->base=base;value->held=held;
            value->held_root=held.item?families.root(held.item):0;
            value->backpack=std::make_shared<const Counts>(std::move(bag));value->chests=std::move(chests);
            staged.emplace(player.entity,std::move(value));
        }
        std::map<uint32_t,std::shared_ptr<const Publication>> next;
        std::lock_guard lock(gate_);
        for(auto& [entity,value]:staged) {
            // A revision names one content: unchanged counts, base, selection and login keep it; any change takes a new one.
            const auto old=published_.find(entity);
            value->revision=old!=published_.end()&&same_content(*old->second,*value)?old->second->revision:++revision_;
            next.emplace(entity,std::move(value));
            ++pass.published;
        }
        published_.swap(next);
        return pass;
    }
    void clear() {std::lock_guard lock(gate_);published_.clear();}
    size_t size() const {std::lock_guard lock(gate_);return published_.size();}
    std::shared_ptr<const Publication> find(uint32_t entity) const {
        std::lock_guard lock(gate_);
        const auto i=published_.find(entity);
        return i==published_.end()?nullptr:i->second;
    }
    // Any thread. The family's own pool order and selection rules (Registry::snapshot); the counts of one publication.
    ReadResult read(uint32_t actor,uint32_t tool,const Now& now,const Registry& families,Snapshot& out) const {
        out=Snapshot{};
        if(!actor||!tool)return ReadResult::Invalid;
        const auto family=families.family(tool);
        if(!family)return ReadResult::NotFound;
        const auto value=find(actor);
        if(!value||!value->backpack||!value->chests||!now.session||value->session!=now.session||now.step<value->step||
           now.step-value->step>max_age_steps||!now.player||now.player->entity!=actor||now.player->handle!=value->player.handle||
           now.player->account!=value->player.account)return ReadResult::Unavailable;
        std::vector<Stock> stock;stock.reserve(family->materials.size());
        for(const auto& m:family->materials)stock.push_back({m.item,count_of(*value->backpack,m.item),count_of(*value->chests,m.item)});
        const Selection selection{value->session,actor,value->held_root,value->held.terrain};
        out=families.snapshot(actor,tool,value->session,value->revision,selection,stock);
        // The family is immutable, but a remove/define between the two lookups could name another pool: refuse that.
        bool same=out.session==value->session&&out.count==family->materials.size();
        for(uint32_t i=0;same&&i<out.count;++i)same=out.rows[i].item==family->materials[i].item;
        if(!same){out=Snapshot{};return ReadResult::Unavailable;}
        return ReadResult::Ok;
    }
private:
    static std::shared_ptr<const Counts> read_base(Sources& source,uint32_t index) {
        std::vector<uint32_t> containers;
        if(!source.storage(index,containers)||containers.size()>max_containers)return nullptr;
        std::sort(containers.begin(),containers.end());
        containers.erase(std::unique(containers.begin(),containers.end()),containers.end()); // one container counts once
        std::map<uint32_t,uint64_t> sums;
        for(const auto container:containers) {
            Counts one;
            if(!container||!source.inventory(container,one))return nullptr;
            for(const auto& c:one)add_count(sums,c.item,c.count);
        }
        return std::make_shared<const Counts>(to_counts(sums));
    }
};
} // namespace kiln::tools::material
