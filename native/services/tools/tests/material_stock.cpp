// SPDX-License-Identifier: MIT
// material_stock.h without a game: the producer's source separation, complete-read rule and the reader's checks.
#include "../material_stock.h"
#include <atomic>
#include <thread>
#include <cstdlib>
#include <iostream>
#include <map>
#include <set>
using namespace kiln::tools;
using namespace kiln::tools::material;
static unsigned checks;
#define CHECK(x) do{++checks;if(!(x)){std::cerr<<__LINE__<<": " #x "\n";std::exit(1);}}while(false)

constexpr uint32_t tool=3205570361u,brush=3155237504u,other_tool=901,dirt=1001,stone=1002,sand=1003;
// A fake game: inventories by entity, players with their bases, list A by base, and failures to inject.
struct Game final : Sources {
    std::vector<Player> list;bool list_ok=true;
    std::map<uint32_t,Counts> inventories;std::set<uint32_t> unreadable;
    std::map<uint32_t,uint32_t> base;std::set<uint32_t> base_unknown;
    std::map<uint32_t,std::vector<uint32_t>> storage_lists;std::set<uint32_t> storage_unreadable;
    std::map<uint32_t,Held> holds;std::set<uint32_t> held_unreadable;
    std::map<uint32_t,unsigned> inventory_reads,base_reads,storage_reads;
    std::map<uint32_t,std::vector<uint32_t>> pages_of; // an entity's pages; its own id when not set
    bool players(std::vector<Player>& out) override {out=list;return list_ok;}
    bool inventory(uint32_t entity,Counts& out,std::vector<uint32_t>& pages) override {
        ++inventory_reads[entity];
        if(unreadable.contains(entity))return false;
        const auto i=inventories.find(entity);
        if(i==inventories.end())return false; // no InventorySetup: unknown, never empty
        const auto p=pages_of.find(entity);if(p==pages_of.end())pages={entity};else pages=p->second;
        out=i->second;return true;
    }
    Base base_of(uint32_t player,uint32_t& index) override {
        ++base_reads[player];
        if(base_unknown.contains(player))return Base::Unknown;
        const auto i=base.find(player);if(i==base.end())return Base::None;
        index=i->second;return Base::Found;
    }
    bool storage(uint32_t index,std::vector<uint32_t>& out) override {
        ++storage_reads[index];
        if(storage_unreadable.contains(index))return false;
        out=storage_lists[index];return true;
    }
    bool held(uint32_t player,Held& out) override {
        if(held_unreadable.contains(player))return false;
        out=holds[player];return true;
    }
};
static Family family(uint32_t root,uint32_t root_brush,std::vector<Material> materials) {
    return {root,"Own terrain tool","",std::move(materials),{{root_brush,0,0.5}}};
}
static uint64_t gen=1; // the family set's generation (the runtime derives it from the registrations)
static Now now_for(const Player& p,uint64_t session=7,uint64_t step=100) {return {session,step,gen,p};}
static const MaterialRow& row(const Snapshot& s,uint32_t item) {
    for(uint32_t i=0;i<s.count;++i)if(s.rows[i].item==item)return s.rows[i];
    std::cerr<<"no row "<<item<<"\n";std::exit(1);
}

int main() {
    Registry families;
    CHECK(families.add(1,family(tool,brush,{{dirt,8,16},{stone,9,4},{sand,10,1}})));
    CHECK(families.add(1,family(other_tool,902,{{dirt,8,16}})));
    const Player a{1,0,0x40,111,true},b{2,1,0x41,222,false},c{3,2,0x42,333,true};
    Game game;game.list={a,b,c};
    game.inventories[1]={{dirt,10},{sand,2}};game.inventories[2]={{dirt,3}};game.inventories[3]={};
    // Player a and b stand in base 4 (list A: two Magic chests), c in base 5 (one plant). An ordinary chest (77) is in no
    // list: the game never pays from it, so it is never read.
    game.base[1]=4;game.base[2]=4;game.base[3]=5;
    game.storage_lists[4]={1500,1501,1500};game.storage_lists[5]={1600};
    game.inventories[1500]={{dirt,20},{stone,7}};game.inventories[1501]={{dirt,10}};game.inventories[1600]={{sand,1}};
    game.inventories[77]={{dirt,999},{stone,999}};
    game.holds[1]={tool,stone};game.holds[2]={0x777,dirt};game.holds[3]={brush,sand};
    Producer producer;Snapshot out;

    // Contract: nothing published yet refuses (never zero); bad arguments and a non-family tool are told apart.
    CHECK(producer.read(1,tool,now_for(a),families,out)==ReadResult::Unavailable&&out.count==0&&out.session==0);
    CHECK(producer.read(0,tool,now_for(a),families,out)==ReadResult::Invalid);
    CHECK(producer.read(1,0,now_for(a),families,out)==ReadResult::Invalid);
    CHECK(producer.read(1,brush,now_for(a),families,out)==ReadResult::NotFound); // a brush is not the family's tool
    CHECK(producer.read(1,0x777,now_for(a),families,out)==ReadResult::NotFound);

    auto pass=producer.refresh(7,100,gen,game,families);
    CHECK(pass.players&&pass.published==3&&pass.unknown==0&&producer.size()==3);
    // Source separation, two players, one base: a counts both chests, b (no CanAccessInventories) counts none and the
    // base is not even looked up for b. The duplicated list entry 1500 counts once. The ordinary chest is never read.
    CHECK(producer.read(1,tool,now_for(a),families,out)==ReadResult::Ok);
    CHECK(out.session==7&&out.revision!=0&&out.actor==1&&out.tool==tool&&out.count==3);
    CHECK(out.rows[0].item==dirt&&out.rows[1].item==stone&&out.rows[2].item==sand); // the family's pool order
    CHECK(row(out,dirt).backpack==10&&row(out,dirt).magic_chests==30); // the same item in both sources stays apart
    CHECK(row(out,stone).backpack==0&&row(out,stone).magic_chests==7);
    CHECK(row(out,sand).backpack==2&&row(out,sand).magic_chests==0);
    CHECK(row(out,stone).material==9&&row(out,stone).voxels_per_item==4);
    CHECK(out.selected_item==stone&&out.selected_material==9); // a holds the family's root with stone chosen
    const auto revision_a=out.revision;
    CHECK(producer.read(2,tool,now_for(b),families,out)==ReadResult::Ok);
    CHECK(row(out,dirt).backpack==3&&row(out,dirt).magic_chests==0&&row(out,stone).magic_chests==0);
    CHECK(out.selected_item==0&&out.selected_material==0); // b holds a vanilla item: no family selection
    CHECK(!game.base_reads.contains(2)&&game.base_reads[1]==1&&game.base_reads[3]==1);
    CHECK(game.storage_reads[4]==1&&game.inventory_reads[1500]==1&&game.inventory_reads[1501]==1&&!game.inventory_reads.contains(77));
    CHECK(producer.read(3,tool,now_for(c),families,out)==ReadResult::Ok);
    CHECK(row(out,sand).backpack==0&&row(out,sand).magic_chests==1&&row(out,dirt).magic_chests==0);
    CHECK(out.selected_item==sand&&out.selected_material==10); // c holds a brush of the family: its root's selection
    CHECK(producer.read(3,other_tool,now_for(c),families,out)==ReadResult::Ok&&out.count==1&&out.selected_item==0);
    // The actor is the publication's player: another player's identity never reads it.
    CHECK(producer.read(1,tool,now_for(b),families,out)==ReadResult::Unavailable&&out.count==0);

    // Unchanged content keeps its revision; a change (an addition) takes a new one; a removal changes it again.
    producer.refresh(7,104,gen,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,104),families,out)==ReadResult::Ok&&out.revision==revision_a);
    game.inventories[1501]={{dirt,10},{stone,1}};
    producer.refresh(7,108,gen,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,108),families,out)==ReadResult::Ok&&out.revision>revision_a&&row(out,stone).magic_chests==8);
    const auto revision_added=out.revision;
    game.inventories[1]={{sand,2}};
    producer.refresh(7,112,gen,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,112),families,out)==ReadResult::Ok&&out.revision>revision_added);
    CHECK(row(out,dirt).backpack==0&&row(out,dirt).magic_chests==30);

    // Selection follows the held tool: another family's root, an empty stock and a non-pool item select nothing.
    game.holds[1]={other_tool,stone};producer.refresh(7,116,gen,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,116),families,out)==ReadResult::Ok&&out.selected_item==0);
    game.holds[1]={tool,dirt};game.inventories[1]={};game.inventories[1500]={};game.inventories[1501]={};
    producer.refresh(7,120,gen,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,120),families,out)==ReadResult::Ok&&out.selected_item==0); // nothing to place
    CHECK(row(out,dirt).backpack==0&&row(out,dirt).magic_chests==0); // zero after a complete read
    game.holds[1]={tool,0x999};game.inventories[1]={{dirt,1}};producer.refresh(7,124,gen,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,124),families,out)==ReadResult::Ok&&out.selected_item==0);
    // An unreadable selection is unknown, not "nothing selected": that player gets no publication this pass.
    game.held_unreadable.insert(1);game.holds[1]={tool,dirt};pass=producer.refresh(7,128,gen,game,families);
    CHECK(pass.unknown==1&&pass.published==2&&producer.read(1,tool,now_for(a,7,128),families,out)==ReadResult::Unavailable&&out.count==0);
    CHECK(producer.read(2,tool,now_for(b,7,128),families,out)==ReadResult::Ok);
    game.held_unreadable.clear();producer.refresh(7,132,gen,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,132),families,out)==ReadResult::Ok&&out.selected_item==dirt);

    // Unknown is never zero: a chest that cannot be read takes every player of that base out, not just its count.
    game.inventories[1500]={{dirt,20}};game.inventories[1501]={{dirt,10}};
    game.unreadable.insert(1501);pass=producer.refresh(7,136,gen,game,families);
    CHECK(pass.published==2&&pass.unknown==1); // a (base 4, access) unknown; b (no access) and c (base 5) stand
    CHECK(producer.read(1,tool,now_for(a,7,136),families,out)==ReadResult::Unavailable&&out.count==0);
    CHECK(producer.read(2,tool,now_for(b,7,136),families,out)==ReadResult::Ok);
    CHECK(producer.read(3,tool,now_for(c,7,136),families,out)==ReadResult::Ok);
    game.unreadable.clear();
    game.storage_unreadable.insert(4);producer.refresh(7,140,gen,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,140),families,out)==ReadResult::Unavailable);
    game.storage_unreadable.clear();
    game.storage_lists[4].push_back(0);producer.refresh(7,144,gen,game,families); // an empty entity id in list A
    CHECK(producer.read(1,tool,now_for(a,7,144),families,out)==ReadResult::Unavailable);
    game.storage_lists[4].pop_back();
    game.base_unknown.insert(1);producer.refresh(7,148,gen,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,148),families,out)==ReadResult::Unavailable);
    game.base_unknown.clear();
    game.unreadable.insert(1);producer.refresh(7,152,gen,game,families); // the backpack itself
    CHECK(producer.read(1,tool,now_for(a,7,152),families,out)==ReadResult::Unavailable);
    game.unreadable.clear();
    game.inventories.erase(3);producer.refresh(7,156,gen,game,families); // no inventory setup at all
    CHECK(producer.read(3,tool,now_for(c,7,156),families,out)==ReadResult::Unavailable);
    game.inventories[3]={};
    // Standing outside every base (with the right) is a known zero; so is a base whose list A is empty.
    game.base.erase(1);producer.refresh(7,160,gen,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,160),families,out)==ReadResult::Ok&&row(out,dirt).magic_chests==0&&row(out,dirt).backpack==1);
    game.base[1]=4;game.storage_lists[4]={};producer.refresh(7,164,gen,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,164),families,out)==ReadResult::Ok&&row(out,dirt).magic_chests==0);
    game.storage_lists[4]={1500,1501};
    // A chest becoming unavailable to the player: the right is gone (a new login) or the player walks out.
    game.list[0].access=false;producer.refresh(7,168,gen,game,families);
    CHECK(producer.read(1,tool,now_for(game.list[0],7,168),families,out)==ReadResult::Ok&&row(out,dirt).magic_chests==0);
    game.list[0].access=true;producer.refresh(7,172,gen,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,172),families,out)==ReadResult::Ok&&row(out,dirt).magic_chests==30);

    // Base 5 also lists base 4's chest 1500 (a mod that shares stock across bases): the game pays either base from it, so
    // both count it whole, and neither is unknown.
    CHECK(producer.read(3,tool,now_for(c,7,172),families,out)==ReadResult::Ok&&row(out,dirt).magic_chests==0);
    game.storage_lists[5]={1600,1500};pass=producer.refresh(7,172,gen,game,families);
    CHECK(pass.published==3&&pass.unknown==0);
    CHECK(producer.read(1,tool,now_for(a,7,172),families,out)==ReadResult::Ok&&row(out,dirt).magic_chests==30);
    CHECK(producer.read(3,tool,now_for(c,7,172),families,out)==ReadResult::Ok&&row(out,dirt).magic_chests==20&&row(out,sand).magic_chests==1);
    // One base failing leaves the other's count whole: its list unreadable, or another of its chests after the shared one.
    // The shared chest unreadable takes out both bases, never the player without access (b, in base 4).
    const auto stock_of=[&](const Player& p,ReadResult want){return producer.read(p.entity,tool,now_for(p,7,172),families,out)==want;};
    game.storage_unreadable.insert(4);pass=producer.refresh(7,172,gen,game,families);game.storage_unreadable.clear();
    CHECK(pass.unknown==1&&stock_of(a,ReadResult::Unavailable)&&stock_of(b,ReadResult::Ok)&&stock_of(c,ReadResult::Ok)&&row(out,dirt).magic_chests==20);
    game.unreadable.insert(1501);pass=producer.refresh(7,172,gen,game,families);game.unreadable.clear();
    CHECK(pass.unknown==1&&stock_of(a,ReadResult::Unavailable)&&stock_of(c,ReadResult::Ok)&&row(out,dirt).magic_chests==20);
    game.unreadable.insert(1500);pass=producer.refresh(7,172,gen,game,families);game.unreadable.clear();
    CHECK(pass.unknown==2&&stock_of(a,ReadResult::Unavailable)&&stock_of(b,ReadResult::Ok)&&stock_of(c,ReadResult::Unavailable));
    // Every base lists every chest: each player counts each chest once, in either base (one base pays, never the sum).
    game.storage_lists[4]={1500,1501,1600};game.storage_lists[5]={1600,1500,1501};producer.refresh(7,172,gen,game,families);
    CHECK(stock_of(a,ReadResult::Ok)&&row(out,dirt).magic_chests==30&&row(out,sand).magic_chests==1);
    CHECK(stock_of(c,ReadResult::Ok)&&row(out,dirt).magic_chests==30&&row(out,sand).magic_chests==1);
    game.base[1]=5;producer.refresh(7,172,gen,game,families);CHECK(stock_of(a,ReadResult::Ok)&&row(out,dirt).magic_chests==30);
    game.base[1]=4;game.storage_lists[4]={1500,1501};game.storage_lists[5]={1600,1500};
    // Two roots on one page stay ambiguous for every base that lists either; one answer naming a page twice, for its own.
    game.pages_of[1600]={1501};pass=producer.refresh(7,172,gen,game,families);
    CHECK(pass.published==1&&pass.unknown==2&&producer.read(2,tool,now_for(b,7,172),families,out)==ReadResult::Ok);
    game.pages_of[1600]={1600,1600};pass=producer.refresh(7,172,gen,game,families);
    CHECK(pass.unknown==1&&producer.read(1,tool,now_for(a,7,172),families,out)==ReadResult::Ok&&
          producer.read(3,tool,now_for(c,7,172),families,out)==ReadResult::Unavailable);
    game.pages_of.clear();game.storage_lists[5]={1600};producer.refresh(7,172,gen,game,families);
    // Stale player: another login on the same entity (handle or account), a player no longer in game, or one who left.
    Player relog=a;relog.handle=0x80;
    CHECK(producer.read(1,tool,now_for(relog,7,172),families,out)==ReadResult::Unavailable);
    Player reused=a;reused.joined_step=172;
    CHECK(producer.read(1,tool,now_for(reused,7,172),families,out)==ReadResult::Unavailable);
    Player other_slot=a;other_slot.slot=3;
    CHECK(producer.read(1,tool,now_for(other_slot,7,172),families,out)==ReadResult::Unavailable);
    Player other_account=a;other_account.account=999;
    CHECK(producer.read(1,tool,now_for(other_account,7,172),families,out)==ReadResult::Unavailable);
    Now gone{7,172,gen,std::nullopt};CHECK(producer.read(1,tool,gone,families,out)==ReadResult::Unavailable);
    game.list={b,c};producer.refresh(7,176,gen,game,families);
    CHECK(producer.size()==2&&producer.read(1,tool,now_for(a,7,176),families,out)==ReadResult::Unavailable);
    game.list={a,b,c};producer.refresh(7,180,gen,game,families);
    // Stale world: another session, a publication older than max_age_steps, a step that went backwards. While the
    // producer runs a reader sees at most refresh_every_steps of age; max_age_steps is one refresh late.
    static_assert(refresh_every_steps==4&&max_age_steps==2*refresh_every_steps);
    CHECK(producer.read(1,tool,now_for(a,8,180),families,out)==ReadResult::Unavailable);
    CHECK(producer.read(1,tool,now_for(a,7,180+refresh_every_steps),families,out)==ReadResult::Ok);
    CHECK(producer.read(1,tool,now_for(a,7,180+max_age_steps),families,out)==ReadResult::Ok);
    CHECK(producer.read(1,tool,now_for(a,7,181+max_age_steps),families,out)==ReadResult::Unavailable);
    CHECK(producer.read(1,tool,now_for(a,7,179),families,out)==ReadResult::Unavailable);
    CHECK(producer.read(1,tool,Now{0,180,gen,a},families,out)==ReadResult::Unavailable);
    // An unreadable player list publishes nothing at all.
    game.list_ok=false;pass=producer.refresh(7,184,gen,game,families);
    CHECK(!pass.players&&producer.size()==0&&producer.read(2,tool,now_for(b,7,184),families,out)==ReadResult::Unavailable);
    game.list_ok=true;CHECK(producer.refresh(0,188,gen,game,families).published==0&&producer.size()==0); // no session
    producer.refresh(7,192,gen,game,families);CHECK(producer.size()==3);

    // Overflow: sums saturate instead of wrapping, per source.
    game.inventories[1500]={{dirt,UINT64_MAX-5}};game.inventories[1501]={{dirt,10}};
    game.inventories[1]={{dirt,UINT64_MAX}};producer.refresh(7,196,gen,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,196),families,out)==ReadResult::Ok);
    CHECK(row(out,dirt).magic_chests==UINT64_MAX&&row(out,dirt).backpack==UINT64_MAX);
    std::map<uint32_t,uint64_t> sums;add_count(sums,dirt,UINT64_MAX);add_count(sums,dirt,1);add_count(sums,0,5);add_count(sums,stone,0);
    CHECK(sums.size()==1&&sums[dirt]==UINT64_MAX&&to_counts(sums).size()==1&&count_of(to_counts(sums),stone)==0);

    // A long list A is read whole: kiln.stations owns the plausibility bound, so 65,537 containers are counted, and one
    // unreadable container among them still leaves the player unknown.
    game.inventories[1500]={{dirt,20},{stone,7}};game.inventories[1501]={{dirt,10}};game.inventories[1]={{dirt,10}};
    std::vector<uint32_t> many{1500,1501};
    for(uint32_t i=0;i<65537;++i){many.push_back(100000+i);game.inventories[100000+i]={{sand,1}};}
    game.storage_lists[4]=many;producer.refresh(7,200,gen,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,200),families,out)==ReadResult::Ok&&row(out,sand).magic_chests==65537);
    CHECK(row(out,dirt).magic_chests==30&&row(out,stone).magic_chests==7);
    game.unreadable.insert(165536);producer.refresh(7,204,gen,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,204),families,out)==ReadResult::Unavailable);
    game.unreadable.clear();game.storage_lists[4]={1500,1501};

    // The same items defined again with other cells and rates: a new family set. A publication read against the old set
    // is not served for it; the next refresh keeps the counts and takes a new revision, with the new cells and rates.
    game.holds[1]={tool,dirt};producer.refresh(7,208,gen,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,208),families,out)==ReadResult::Ok&&out.selected_material==8);
    const auto revision_old_family=out.revision;
    CHECK(families.remove(1,tool)&&families.add(1,family(tool,brush,{{dirt,11,32},{stone,12,8},{sand,13,2}})));++gen;
    CHECK(producer.read(1,tool,now_for(a,7,208),families,out)==ReadResult::Unavailable&&out.count==0);
    producer.refresh(7,212,gen,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,212),families,out)==ReadResult::Ok&&out.revision>revision_old_family);
    CHECK(row(out,dirt).material==11&&row(out,dirt).voxels_per_item==32&&row(out,stone).material==12&&row(out,sand).voxels_per_item==2);
    CHECK(row(out,dirt).backpack==10&&row(out,dirt).magic_chests==30&&out.selected_item==dirt&&out.selected_material==11);
    // A new session: the earlier session's publication is not served, the new one is.
    producer.refresh(9,216,gen,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,216),families,out)==ReadResult::Unavailable);
    CHECK(producer.read(1,tool,now_for(a,9,216),families,out)==ReadResult::Ok&&out.session==9);

    // A family removed after publication: its tool is no longer a family; another family still reads.
    CHECK(families.remove(1,other_tool));++gen;
    CHECK(producer.read(1,other_tool,now_for(a,9,216),families,out)==ReadResult::NotFound&&out.count==0);
    producer.refresh(9,220,gen,game,families);CHECK(producer.read(1,tool,now_for(a,9,220),families,out)==ReadResult::Ok);
    // Readers retain one immutable publication across replacements and clears. Each possible pair is distinct.
    const auto retained=producer.find(1);
    std::atomic<bool> reading{},done{},torn{};
    std::thread reader([&]{
        Snapshot sample;
        do {
            const auto result=producer.read(1,tool,now_for(a,9,220),families,sample);
            if(result==ReadResult::Ok) {
                const auto& r=row(sample,dirt);
                if(!((r.backpack==10&&r.magic_chests==30)||(r.backpack==11&&r.magic_chests==31)))torn=true;
            } else if(result!=ReadResult::Unavailable||sample.count)torn=true;
            reading=true;
        } while(!done.load());
    });
    while(!reading.load())std::this_thread::yield();
    for(unsigned i=0;i<200;++i) {
        if(i%5==0)producer.clear();
        game.inventories[1]={{dirt,10+(i&1)}};game.inventories[1500]={{dirt,20+(i&1)}};
        producer.refresh(9,220,gen,game,families);
    }
    done=true;reader.join();
    CHECK(!torn&&count_of(*retained->backpack,dirt)==10&&count_of(*retained->chests,dirt)==30);
    // Unload: clear() leaves nothing to serve.
    producer.clear();CHECK(producer.size()==0&&producer.read(1,tool,now_for(a,9,220),families,out)==ReadResult::Unavailable);
    std::cout<<"material stock: "<<checks<<" checks passed\n";
    return 0;
}
