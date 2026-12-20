// SPDX-License-Identifier: MIT
// material_stock.h without a game: the producer's source separation, complete-read rule and the reader's checks.
#include "../material_stock.h"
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
    bool players(std::vector<Player>& out) override {out=list;return list_ok;}
    bool inventory(uint32_t entity,Counts& out) override {
        ++inventory_reads[entity];
        if(unreadable.contains(entity))return false;
        const auto i=inventories.find(entity);
        if(i==inventories.end())return false; // no InventorySetup: unknown, never empty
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
static Now now_for(const Player& p,uint64_t session=7,uint64_t step=100) {return {session,step,p};}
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
    game.storage_lists[4]={500,501,500};game.storage_lists[5]={600};
    game.inventories[500]={{dirt,20},{stone,7}};game.inventories[501]={{dirt,10}};game.inventories[600]={{sand,1}};
    game.inventories[77]={{dirt,999},{stone,999}};
    game.holds[1]={tool,stone};game.holds[2]={0x777,dirt};game.holds[3]={brush,sand};
    Producer producer;Snapshot out;

    // Contract: nothing published yet refuses (never zero); bad arguments and a non-family tool are told apart.
    CHECK(producer.read(1,tool,now_for(a),families,out)==ReadResult::Unavailable&&out.count==0&&out.session==0);
    CHECK(producer.read(0,tool,now_for(a),families,out)==ReadResult::Invalid);
    CHECK(producer.read(1,0,now_for(a),families,out)==ReadResult::Invalid);
    CHECK(producer.read(1,brush,now_for(a),families,out)==ReadResult::NotFound); // a brush is not the family's tool
    CHECK(producer.read(1,0x777,now_for(a),families,out)==ReadResult::NotFound);

    auto pass=producer.refresh(7,100,game,families);
    CHECK(pass.players&&pass.published==3&&pass.unknown==0&&producer.size()==3);
    // Source separation, two players, one base: a counts both chests, b (no CanAccessInventories) counts none and the
    // base is not even looked up for b. The duplicated list entry 500 counts once. The ordinary chest is never read.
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
    CHECK(game.storage_reads[4]==1&&game.inventory_reads[500]==1&&game.inventory_reads[501]==1&&!game.inventory_reads.contains(77));
    CHECK(producer.read(3,tool,now_for(c),families,out)==ReadResult::Ok);
    CHECK(row(out,sand).backpack==0&&row(out,sand).magic_chests==1&&row(out,dirt).magic_chests==0);
    CHECK(out.selected_item==sand&&out.selected_material==10); // c holds a brush of the family: its root's selection
    CHECK(producer.read(3,other_tool,now_for(c),families,out)==ReadResult::Ok&&out.count==1&&out.selected_item==0);
    // The actor is the publication's player: another player's identity never reads it.
    CHECK(producer.read(1,tool,now_for(b),families,out)==ReadResult::Unavailable&&out.count==0);

    // Unchanged content keeps its revision; a change (an addition) takes a new one; a removal changes it again.
    producer.refresh(7,104,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,104),families,out)==ReadResult::Ok&&out.revision==revision_a);
    game.inventories[501]={{dirt,10},{stone,1}};
    producer.refresh(7,108,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,108),families,out)==ReadResult::Ok&&out.revision>revision_a&&row(out,stone).magic_chests==8);
    const auto revision_added=out.revision;
    game.inventories[1]={{sand,2}};
    producer.refresh(7,112,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,112),families,out)==ReadResult::Ok&&out.revision>revision_added);
    CHECK(row(out,dirt).backpack==0&&row(out,dirt).magic_chests==30);

    // Selection follows the held tool: another family's root, an empty stock and a non-pool item select nothing.
    game.holds[1]={other_tool,stone};producer.refresh(7,116,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,116),families,out)==ReadResult::Ok&&out.selected_item==0);
    game.holds[1]={tool,dirt};game.inventories[1]={};game.inventories[500]={};game.inventories[501]={};
    producer.refresh(7,120,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,120),families,out)==ReadResult::Ok&&out.selected_item==0); // nothing to place
    CHECK(row(out,dirt).backpack==0&&row(out,dirt).magic_chests==0); // zero after a complete read
    game.holds[1]={tool,0x999};game.inventories[1]={{dirt,1}};producer.refresh(7,124,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,124),families,out)==ReadResult::Ok&&out.selected_item==0);
    game.held_unreadable.insert(1);game.holds[1]={tool,dirt};producer.refresh(7,128,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,128),families,out)==ReadResult::Ok&&out.selected_item==0&&row(out,dirt).backpack==1);
    game.held_unreadable.clear();producer.refresh(7,132,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,132),families,out)==ReadResult::Ok&&out.selected_item==dirt);

    // Unknown is never zero: a chest that cannot be read takes every player of that base out, not just its count.
    game.inventories[500]={{dirt,20}};game.inventories[501]={{dirt,10}};
    game.unreadable.insert(501);pass=producer.refresh(7,136,game,families);
    CHECK(pass.published==2&&pass.unknown==1); // a (base 4, access) unknown; b (no access) and c (base 5) stand
    CHECK(producer.read(1,tool,now_for(a,7,136),families,out)==ReadResult::Unavailable&&out.count==0);
    CHECK(producer.read(2,tool,now_for(b,7,136),families,out)==ReadResult::Ok);
    CHECK(producer.read(3,tool,now_for(c,7,136),families,out)==ReadResult::Ok);
    game.unreadable.clear();
    game.storage_unreadable.insert(4);producer.refresh(7,140,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,140),families,out)==ReadResult::Unavailable);
    game.storage_unreadable.clear();
    game.storage_lists[4].push_back(0);producer.refresh(7,144,game,families); // an empty entity id in list A
    CHECK(producer.read(1,tool,now_for(a,7,144),families,out)==ReadResult::Unavailable);
    game.storage_lists[4].pop_back();
    game.base_unknown.insert(1);producer.refresh(7,148,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,148),families,out)==ReadResult::Unavailable);
    game.base_unknown.clear();
    game.unreadable.insert(1);producer.refresh(7,152,game,families); // the backpack itself
    CHECK(producer.read(1,tool,now_for(a,7,152),families,out)==ReadResult::Unavailable);
    game.unreadable.clear();
    game.inventories.erase(3);producer.refresh(7,156,game,families); // no inventory setup at all
    CHECK(producer.read(3,tool,now_for(c,7,156),families,out)==ReadResult::Unavailable);
    game.inventories[3]={};
    // Standing outside every base (with the right) is a known zero; so is a base whose list A is empty.
    game.base.erase(1);producer.refresh(7,160,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,160),families,out)==ReadResult::Ok&&row(out,dirt).magic_chests==0&&row(out,dirt).backpack==1);
    game.base[1]=4;game.storage_lists[4]={};producer.refresh(7,164,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,164),families,out)==ReadResult::Ok&&row(out,dirt).magic_chests==0);
    game.storage_lists[4]={500,501};
    // A chest becoming unavailable to the player: the right is gone (a new login) or the player walks out.
    game.list[0].access=false;producer.refresh(7,168,game,families);
    CHECK(producer.read(1,tool,now_for(game.list[0],7,168),families,out)==ReadResult::Ok&&row(out,dirt).magic_chests==0);
    game.list[0].access=true;producer.refresh(7,172,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,172),families,out)==ReadResult::Ok&&row(out,dirt).magic_chests==30);

    // Stale player: another login on the same entity (handle or account), a player no longer in game, or one who left.
    Player relog=a;relog.handle=0x80;
    CHECK(producer.read(1,tool,now_for(relog,7,172),families,out)==ReadResult::Unavailable);
    Player other_account=a;other_account.account=999;
    CHECK(producer.read(1,tool,now_for(other_account,7,172),families,out)==ReadResult::Unavailable);
    Now gone{7,172,std::nullopt};CHECK(producer.read(1,tool,gone,families,out)==ReadResult::Unavailable);
    game.list={b,c};producer.refresh(7,176,game,families);
    CHECK(producer.size()==2&&producer.read(1,tool,now_for(a,7,176),families,out)==ReadResult::Unavailable);
    game.list={a,b,c};producer.refresh(7,180,game,families);
    // Stale world: another session, a publication older than max_age_steps, a step that went backwards.
    CHECK(producer.read(1,tool,now_for(a,8,180),families,out)==ReadResult::Unavailable);
    CHECK(producer.read(1,tool,now_for(a,7,180+max_age_steps),families,out)==ReadResult::Ok);
    CHECK(producer.read(1,tool,now_for(a,7,181+max_age_steps),families,out)==ReadResult::Unavailable);
    CHECK(producer.read(1,tool,now_for(a,7,179),families,out)==ReadResult::Unavailable);
    CHECK(producer.read(1,tool,Now{0,180,a},families,out)==ReadResult::Unavailable);
    // An unreadable player list publishes nothing at all.
    game.list_ok=false;pass=producer.refresh(7,184,game,families);
    CHECK(!pass.players&&producer.size()==0&&producer.read(2,tool,now_for(b,7,184),families,out)==ReadResult::Unavailable);
    game.list_ok=true;CHECK(producer.refresh(0,188,game,families).published==0&&producer.size()==0); // no session
    producer.refresh(7,192,game,families);CHECK(producer.size()==3);

    // Overflow: sums saturate instead of wrapping, per source.
    game.inventories[500]={{dirt,UINT64_MAX-5}};game.inventories[501]={{dirt,10}};
    game.inventories[1]={{dirt,UINT64_MAX}};producer.refresh(7,196,game,families);
    CHECK(producer.read(1,tool,now_for(a,7,196),families,out)==ReadResult::Ok);
    CHECK(row(out,dirt).magic_chests==UINT64_MAX&&row(out,dirt).backpack==UINT64_MAX);
    std::map<uint32_t,uint64_t> sums;add_count(sums,dirt,UINT64_MAX);add_count(sums,dirt,1);add_count(sums,0,5);add_count(sums,stone,0);
    CHECK(sums.size()==1&&sums[dirt]==UINT64_MAX&&to_counts(sums).size()==1&&count_of(to_counts(sums),stone)==0);

    // A family removed after publication: its tool is no longer a family; another family still reads.
    CHECK(families.remove(1,other_tool));
    CHECK(producer.read(1,other_tool,now_for(a,7,196),families,out)==ReadResult::NotFound&&out.count==0);
    // Unload: clear() leaves nothing to serve.
    producer.clear();CHECK(producer.size()==0&&producer.read(1,tool,now_for(a,7,196),families,out)==ReadResult::Unavailable);
    std::cout<<"material stock: "<<checks<<" checks passed\n";
    return 0;
}
