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
#include "../../core/src/entity_stamp.h"
#include <algorithm>
#include <cstdint>
#include <map>
#include <memory>
#include <mutex>
#include <optional>
#include <unordered_map>
#include <unordered_set>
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
// plus the players service join step identify one login even on handle reuse; `access` is the game's own CanAccessInventories test (BasicPlayerInfos + 0x9D bit 0x02).
struct Player {uint32_t entity{},slot{},handle{};uint64_t account{};bool access{};uint64_t joined_step{};};
inline bool same_login(const Player& a,const Player& b) {
    return a.entity==b.entity&&a.slot==b.slot&&a.handle==b.handle&&a.account==b.account&&a.joined_step==b.joined_step;
}
enum class Base : uint8_t {None,Found,Unknown};
// The player's held item (the game's MainHand resolution) and the server's copy of their terrain-material choice
// (SlotSelection.materialSelection.terrainMaterialItemId).
struct Held {uint32_t item{},terrain{};};

// The game, read on the server world's tick thread only. Each call either reads its whole answer or says it could not.
class Sources {
public:
    virtual ~Sources()=default;
    // In-game players whose live record agrees with the players service. false: the player list itself is unreadable.
    // An unconfirmed record contributes an empty Player to the count of unpublished players.
    virtual bool players(std::vector<Player>& out)=0;
    // Per-item counts of every slot of every inventory linked to the entity's initialized InventorySetup.
    // false: any part could not be read (no setup, not initialized, a fault, fewer slots than the setup links).
    // Return known page ids even if the counts are unusable. Distinct roots can share slots in a damaged tree.
    virtual bool inventory(uint32_t entity,Counts& out,std::vector<uint32_t>& pages)=0;
    // The base the player stands in, by the game's own lookup. None: not in a base. Unknown: the position or lookup failed.
    virtual Base base_of(uint32_t player,uint32_t& index)=0;
    // The base's crafting-stock containers (the game's list A), complete, however long: the reader that copies it from
    // the game (kiln.stations) owns the plausibility bound, so there is no second limit here. false: unreadable.
    virtual bool storage(uint32_t base,std::vector<uint32_t>& out)=0;
    // false: the selection could not be read (a held item of 0 is a read that found nothing held). The player then gets
    // no publication: a snapshot never reports "nothing selected" for a selection it did not see.
    virtual bool held(uint32_t player,Held& out)=0;
};

// One player's published observation. Values only, no game pointer; shared, never changed after publication.
struct Publication {
    uint64_t session{},revision{},step{};
    uint64_t families{};    // the family set it was read against (Producer::refresh's generation)
    Player player;
    int32_t base{-1};       // the base whose stock was counted; -1: none (no right, or not standing in a base)
    Held held;              // an unread selection has no publication
    uint32_t held_root{};   // the family root of held.item (a brush maps to its root), 0: none
    std::shared_ptr<const Counts> backpack,chests;
};
inline bool operator==(const Count& a,const Count& b) {return a.item==b.item&&a.count==b.count;}
inline bool same_content(const Publication& a,const Publication& b) {
    return a.session==b.session&&a.families==b.families&&same_login(a.player,b.player)&&a.player.access==b.player.access&&
        a.base==b.base&&a.held.item==b.held.item&&a.held.terrain==b.held.terrain&&a.held_root==b.held_root&&
        a.backpack&&b.backpack&&a.chests&&b.chests&&*a.backpack==*b.backpack&&*a.chests==*b.chests;
}

// What a reader knows now, from any thread: the server world's session and step, and the players service's last view of
// the actor (empty unless in game from the game's records).
struct Now {uint64_t session{},step{},families{};std::optional<Player> player;};
enum class ReadResult : uint8_t {Ok,Invalid,NotFound,Unavailable};
// The server world's Pre refreshes every player on every refresh_every_steps-th step (and at once when the family set
// changes). Pre runs on every server step (the core removes a faulted subscriber for good), so while the producer runs no
// publication a reader can see is older than refresh_every_steps: the core stores the new step before it runs Pre. A
// publication older than max_age_steps means the producer stopped; it is not served. Twice the cadence: one refresh late.
constexpr uint64_t refresh_every_steps=4;
constexpr uint64_t max_age_steps=2*refresh_every_steps;

class Producer {
    mutable std::mutex gate_;
    std::map<uint32_t,std::shared_ptr<const Publication>> published_; // by player entity
    uint64_t revision_{}; // last revision handed out (under gate_)
    size_t in_game_{};    // players the last step listed, unconfirmed records included (under gate_)
public:
    struct Pass {bool players{};uint32_t published{},unknown{};};
    // On intervening Pre steps, revoke changed logins or access before the next inventory scan.
    bool revalidate(Sources& source) {
        std::vector<Player> players;
        if(!source.players(players)){clear();return false;}
        revoke_changed(players);
        return true;
    }
    // Tick thread. Reads every in-game player once and replaces all publications: a player who left, or whose supplies
    // could not be read in full this time, has none afterwards. Bases are read once per pass. `generation` names the
    // family set (any define or remove changes it): a publication serves only reads against that same set, and a new set
    // gives every player a new revision (a family's rows, cells and rates are part of what a snapshot says).
    Pass refresh(uint64_t session,uint64_t step,uint64_t generation,Sources& source,const Registry& families) {
        Pass pass;
        std::vector<Player> players;
        if(!session||!source.players(players)) {clear();return pass;}
        revoke_changed(players); // retire lost access before a potentially long base scan
        pass.players=true;
        Coverage coverage;
        const auto none=std::make_shared<const Counts>();
        std::map<uint32_t,BaseStock> bases;
        std::map<uint32_t,std::shared_ptr<Publication>> staged;
        for(const auto& player:players) {
            if(!player.entity||staged.contains(player.entity)){++pass.unknown;continue;}
            Counts bag;
            if(!coverage.read(source,player.entity,bag)){++pass.unknown;continue;}
            std::shared_ptr<const Counts> chests=none;int32_t base=-1;
            if(player.access) {
                uint32_t index=0;
                const auto where=source.base_of(player.entity,index);
                if(where==Base::Unknown){++pass.unknown;continue;}
                if(where==Base::Found) {
                    auto cached=bases.find(index);
                    if(cached==bases.end())cached=bases.emplace(index,read_base(source,index,coverage)).first;
                    if(!cached->second.counts){++pass.unknown;continue;}
                    chests=cached->second.counts;base=int32_t(index);
                }
            }
            Held held;
            if(!source.held(player.entity,held)){++pass.unknown;continue;}
            auto value=std::make_shared<Publication>();
            value->session=session;value->step=step;value->families=generation;value->player=player;value->base=base;value->held=held;
            value->held_root=held.item?families.root(held.item):0;
            value->backpack=std::make_shared<const Counts>(std::move(bag));value->chests=std::move(chests);
            staged.emplace(player.entity,std::move(value));
        }
        // A later root may link a page seen under an earlier one. Check every bag and base before publishing any.
        if(!coverage.bad.empty()) {
            const auto bad=[&](uint32_t root){return coverage.bad.contains(root);};
            std::unordered_set<int32_t> bad_bases;
            for(const auto& [index,stock]:bases)
                if(std::any_of(stock.containers.begin(),stock.containers.end(),bad))bad_bases.insert(int32_t(index));
            pass.unknown+=uint32_t(std::erase_if(staged,[&](const auto& entry) {
                return bad(entry.first)||bad_bases.contains(entry.second->base);
            }));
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
    void clear() {std::lock_guard lock(gate_);published_.clear();in_game_=0;}
    // Players are in game and none has a publication: every read refuses, whoever it asks about.
    bool nobody_served() const {std::lock_guard lock(gate_);return in_game_&&published_.empty();}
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
        if(!value||!value->backpack||!value->chests||!now.session||value->session!=now.session||value->families!=now.families||now.step<value->step||
           now.step-value->step>max_age_steps||!now.player||now.player->entity!=actor||!same_login(*now.player,value->player))return ReadResult::Unavailable;
        std::vector<Stock> stock;stock.reserve(family->materials.size());
        for(const auto& m:family->materials)stock.push_back({m.item,count_of(*value->backpack,m.item),count_of(*value->chests,m.item)});
        const Selection selection{value->session,actor,value->held_root,value->held.terrain};
        out=families.snapshot(actor,tool,value->session,value->revision,selection,stock);
        // The family is immutable, but a remove/define between the two lookups could name another pool, or the same items
        // with other cells or rates: refuse that (the caller also compares the family set's generation around the read).
        bool same=out.session==value->session&&out.count==family->materials.size();
        for(uint32_t i=0;same&&i<out.count;++i) {
            const auto& m=family->materials[i];const auto& r=out.rows[i];
            same=r.item==m.item&&r.material==m.material&&r.voxels_per_item==m.voxels_per_item;
        }
        if(!same){out=Snapshot{};return ReadResult::Unavailable;}
        return ReadResult::Ok;
    }
private:
    void revoke_changed(const std::vector<Player>& players) {
        std::lock_guard lock(gate_);
        in_game_=players.size();
        std::erase_if(published_,[&](const auto& pair) {
            const auto& old=pair.second->player;
            return std::none_of(players.begin(),players.end(),[&](const Player& p) {
                return same_login(old,p)&&old.access==p.access;
            });
        });
    }
    // Local to one refresh. Items already expands Virtual links and deduplicates leaves within each root.
    // A page under two different roots (two bags, two containers, a bag and a container) makes both supplies ambiguous:
    // never split it or count it twice. One container listed by several bases is the same root read again, not an
    // overlap: the game pays each of those bases from it (Cross-Base Storage lists every base's chests in each base).
    struct Coverage {
        struct Origin {uint32_t root;uint64_t read;};
        std::unordered_map<uint32_t,Origin> seen; // by page
        std::unordered_set<uint32_t> bad;         // roots: a player's entity or a container's (always above kMaxPlayerId)
        std::vector<uint32_t> pages;
        uint64_t reads{};
        bool read(Sources& source,uint32_t root,Counts& out) {
            pages.clear();++reads;
            const bool complete=source.inventory(root,out,pages);
            for(const auto page:pages) {
                const auto [it,unique]=seen.emplace(page,Origin{root,reads});
                if(!unique&&(it->second.root!=root||it->second.read==reads)){bad.insert(it->second.root);bad.insert(root);}
            }
            return complete;
        }
    };
    struct BaseStock {std::shared_ptr<const Counts> counts;std::vector<uint32_t> containers;}; // null counts: unknown this pass
    static BaseStock read_base(Sources& source,uint32_t index,Coverage& coverage) {
        BaseStock base;auto& containers=base.containers;
        if(!source.storage(index,containers))return base;
        std::sort(containers.begin(),containers.end());
        containers.erase(std::unique(containers.begin(),containers.end()),containers.end()); // one container counts once
        std::map<uint32_t,uint64_t> sums;
        for(const auto container:containers) {
            Counts one;
            if(container<=kiln::entitystamp::kMaxPlayerId||!coverage.read(source,container,one))return base;
            for(const auto& c:one)add_count(sums,c.item,c.count);
        }
        base.counts=std::make_shared<const Counts>(to_counts(sums));
        return base;
    }
};
} // namespace kiln::tools::material
