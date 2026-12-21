// SPDX-License-Identifier: MIT
// kiln.ui.ammo v2's list (since 0.2.0-dev.33.23): the lists the game's own selection input reads, as a full build of the HUD's
// first selector state leaves them (after Kiln's rows and the tool filter), so that a mod's list[i] is the row
// GameInputPlayer.SelectAmmo(i) picks (docs/re/game-input.md "The ammunition's list"). No game code runs here.
#define main ammo_existing_fixture
#include "presentation_api.cpp"
#undef main
#include <vector>

static std::map<std::string,int64_t> measured;
static bool KILN_CALL measured_feature(KilnStr name) {
    return catalog_fixture_feature(name)||std::string(name.ptr,name.len)=="qualified/ui.ammo.list"||
           std::string(name.ptr,name.len)=="qualified/ui.ammo.pick";
}
static KilnResult KILN_CALL measured_constant(KilnStr name,int64_t* out) {
    const auto i=measured.find(std::string(name.ptr,name.len));
    if(i==measured.end())return catalog_fixture_constant(name,out);*out=i->second;return KILN_OK;
}
static uint32_t listing_generation=7,listing_player=123;static uint64_t listing_steps=55;
static KilnResult KILN_CALL listing_state(KilnClientState* out) {
    *out={};out->size=sizeof *out;out->side=KILN_SIDE_CLIENT;out->session=KILN_SESSION_HOST;
    out->client_session=9;out->generation=listing_generation;out->local_player=listing_player;out->client_steps=listing_steps;return KILN_OK;
}
static bool KILN_CALL listing_thread() {return true;}
static int nothing_held(uint32_t,uint32_t) {return 0;}

// The measured expanded layout (27054636 and later): seven groups 0xa20 apart, the active list's byte after them.
constexpr size_t stride=0xa20,selected_at=0xa00,valid_at=0xa08,active_at=0x46e0;
using Groups=std::array<uint8_t,0x46e8>;
static void put(Groups& storage,unsigned stock,SelectorRow* rows,uint64_t count,uint64_t capacity,uint64_t selected,uint8_t valid) {
    auto* g=reinterpret_cast<SelectorGroup*>(storage.data()+stock*stride);
    g->data=rows;g->count=count;g->capacity=capacity;
    std::memcpy(storage.data()+stock*stride+selected_at,&selected,sizeof selected);
    std::memcpy(storage.data()+stock*stride+valid_at,&valid,sizeof valid);
}
static SelectorRow row(uint32_t item,uint64_t count) {SelectorRow r{};r.item=item;r.count=count;return r;}

int main() {
    static_assert(KUA_LIST_HEAD_SIZE==offsetof(KilnUiAmmoList,rows));
    KilnApi host{};host.constant=&measured_constant;host.feature=&measured_feature;
    host.subscribe_tick=&tick;host.unsubscribe=&unsubscribe;api=&host;
    measured={{"ui/ammo.group_stride",int64_t(stride)},{"ui/ammo.group_selected",int64_t(selected_at)},
              {"ui/ammo.group_valid",int64_t(valid_at)},{"ui/ammo.group_active",int64_t(active_at)}};
    CHECK(ammo::setup_layout());
    // The table serves it as version 2, after v1's three functions.
    CHECK(ammo::table.header.version==2&&ammo::table.header.size==sizeof(KilnUiAmmoApi)&&ammo::table.list==&ammo::list);

    KilnUiAmmoList out{};out.size=sizeof out;
    // Malformed: no out, a head too small, a list the game does not have.
    CHECK(ammo::list(KUA_STOCK_ARROW,nullptr)==KILN_ERR_INVALID_ARGUMENT);
    out.size=KUA_LIST_HEAD_SIZE-1;CHECK(ammo::list(KUA_STOCK_ARROW,&out)==KILN_ERR_INVALID_ARGUMENT);out.size=sizeof out;
    CHECK(ammo::list(KUA_STOCK_COUNT,&out)==KILN_ERR_INVALID_ARGUMENT);
    CHECK(ammo::list(KUA_STOCK_ACTIVE-1,&out)==KILN_ERR_INVALID_ARGUMENT);
    // Not started (a server, an unqualified build): unavailable, the head says which list was asked.
    CHECK(ammo::list(KUA_STOCK_ACTIVE,&out)==KILN_ERR_UNAVAILABLE&&out.size==sizeof out&&out.stock==KUA_STOCK_ACTIVE&&out.revision==0);

    KilnClientApi client_api{};client_api.state=&listing_state;client_api.on_client_thread=&listing_thread;
    ammo::client=&client_api;ammo::load_readers();ammo::ready.store(true);ammo::backpack_probe=&nothing_held;
    alignas(SelectorGroup) Groups storage{};
    auto* groups=reinterpret_cast<SelectorGroup*>(storage.data());
    const uint32_t held=42;const uint32_t* access[16]{};access[15]=&held;
    auto* access_ptr=const_cast<void*>(static_cast<const void*>(access));
    // Before the first build of this client session: nothing to read yet.
    CHECK(ammo::list(KUA_STOCK_ACTIVE,&out)==KILN_ERR_NOT_FOUND&&out.revision==0);

    SelectorRow arrows[4]{row(101,20),row(102,5),row(103,1)};
    SelectorRow spells[4]{row(201,1),row(202,1)};
    SelectorRow bait[2]{row(601,12)};
    put(storage,KUA_STOCK_ARROW,arrows,3,4,1,1);put(storage,KUA_STOCK_SPELL,spells,2,4,0,1);put(storage,KUA_STOCK_BAIT,bait,1,2,0,0);
    storage[active_at]=KUA_STOCK_ARROW;  // a bow in hand
    selector(groups,access_ptr,0);
    // The list of the item in hand: the arrows in the game's order, the selection on the second.
    CHECK(ammo::list(KUA_STOCK_ACTIVE,&out)==KILN_OK);
    CHECK(out.size==sizeof out&&out.stock==KUA_STOCK_ARROW&&out.active==KUA_STOCK_ARROW&&out.count==3&&out.total==3);
    CHECK(out.selected==1&&out.valid==1&&out.held_item==42&&out.session==9&&out.generation==7&&out.local_player==123);
    CHECK(out.revision!=0&&out.step==55);
    CHECK(out.rows[0].item==101&&out.rows[0].count==20&&out.rows[1].item==102&&out.rows[1].count==5&&out.rows[2].item==103&&
          out.rows[3].item==0&&out.rows[0].reserved==0);
    // list[i] is the row the game's input reads at place i: the group's own memory after the build.
    for(uint32_t i=0;i<out.count;++i)CHECK(out.rows[i].item==ammo::group_at(groups,KUA_STOCK_ARROW)->data[i].item);
    // Every list of the build, by its stock type, with the item in hand's list named.
    KilnUiAmmoList other{};other.size=sizeof other;
    CHECK(ammo::list(KUA_STOCK_BAIT,&other)==KILN_OK&&other.stock==KUA_STOCK_BAIT&&other.active==KUA_STOCK_ARROW&&
          other.count==1&&other.rows[0].item==601&&other.rows[0].count==12&&other.valid==0&&other.revision==out.revision);
    CHECK(ammo::list(KUA_STOCK_ROOF,&other)==KILN_OK&&other.stock==KUA_STOCK_ROOF&&other.count==0&&other.total==0);
    // The same build again, a step later: the same revision, the new build's step. A shot arrow (a count): a new one.
    const uint64_t first=out.revision;
    listing_steps=56;selector(groups,access_ptr,0);
    CHECK(ammo::list(KUA_STOCK_ACTIVE,&out)==KILN_OK&&out.revision==first&&out.step==56&&out.count==3);
    listing_steps=55;
    arrows[0].count=19;selector(groups,access_ptr,0);
    CHECK(ammo::list(KUA_STOCK_ACTIVE,&out)==KILN_OK&&out.revision>first&&out.rows[0].count==19);
    // The head alone, a cheap poll: no row is written.
    KilnUiAmmoList head{};head.size=KUA_LIST_HEAD_SIZE;head.rows[0].item=777;
    CHECK(ammo::list(KUA_STOCK_ACTIVE,&head)==KILN_OK&&head.size==KUA_LIST_HEAD_SIZE&&head.revision==out.revision&&
          head.count==3&&head.stock==KUA_STOCK_ARROW&&head.rows[0].item==777);
    // A staff in hand: the spell list.
    storage[active_at]=KUA_STOCK_SPELL;selector(groups,access_ptr,0);
    CHECK(ammo::list(KUA_STOCK_ACTIVE,&out)==KILN_OK&&out.stock==KUA_STOCK_SPELL&&out.count==2&&out.rows[1].item==202&&out.selected==0);
    // Nothing in hand takes a list (the game's 7): OK, no rows, the stock says none.
    storage[active_at]=KUA_STOCK_NONE;selector(groups,access_ptr,0);
    CHECK(ammo::list(KUA_STOCK_ACTIVE,&out)==KILN_OK&&out.stock==KUA_STOCK_NONE&&out.active==KUA_STOCK_NONE&&out.count==0);
    CHECK(ammo::list(KUA_STOCK_ARROW,&other)==KILN_OK&&other.count==3&&other.active==KUA_STOCK_NONE);
    // A build of the active group only (the HUD's second state) is not the input's: nothing changes here.
    storage[active_at]=KUA_STOCK_ARROW;selector(groups,access_ptr,0);
    CHECK(ammo::list(KUA_STOCK_ACTIVE,&out)==KILN_OK);const uint64_t full=out.revision;
    alignas(SelectorGroup) Groups second{};SelectorRow elsewhere[2]{row(909,1)};
    put(second,KUA_STOCK_ARROW,elsewhere,1,2,0,1);second[active_at]=KUA_STOCK_ARROW;
    selector(reinterpret_cast<SelectorGroup*>(second.data()),access_ptr,1);
    CHECK(ammo::list(KUA_STOCK_ACTIVE,&out)==KILN_OK&&out.revision==full&&out.rows[0].item==101);
    // More rows than SelectAmmo reaches (0..127): the first 128, total says how many.
    std::vector<SelectorRow> many(130);for(uint32_t i=0;i<many.size();++i)many[i]=row(1000+i,1);
    put(storage,KUA_STOCK_TERRAIN,many.data(),many.size(),many.size(),0,1);selector(groups,access_ptr,0);
    CHECK(ammo::list(KUA_STOCK_TERRAIN,&other)==KILN_OK&&other.count==KUA_LIST_CAPACITY&&other.total==130&&other.rows[127].item==1127);
    // A Replace publication's rows are what the input reads: the list has them, not the game's own.
    storage[active_at]=KUA_STOCK_SPELL;
    ammo::catalog_session=9;ammo::catalog[1]={201,202,203};
    selector(groups,access_ptr,0);
    KilnUiAmmoContext context{};context.size=sizeof context;
    CHECK(ammo::context(7,KUA_KIND_SPELL,&context)==KILN_OK);
    KilnUiAmmoRow provided[]={{203,4,0,0},{201,1,0,1}};
    KilnUiAmmoPublish pub{sizeof pub,KUA_KIND_SPELL,KUA_MODE_REPLACE,2,9,0,context.game_serial,provided};
    CHECK(ammo::publish(7,&pub)==KILN_OK);
    selector(groups,access_ptr,0);
    CHECK(ammo::list(KUA_STOCK_ACTIVE,&out)==KILN_OK&&out.stock==KUA_STOCK_SPELL&&out.count==2&&out.rows[0].item==203&&
          out.rows[0].count==4&&out.rows[1].item==201);
    for(uint32_t i=0;i<out.count;++i)CHECK(out.rows[i].item==ammo::group_at(groups,KUA_STOCK_SPELL)->data[i].item);
    // Another world (a new generation) or player: what was read is not theirs.
    ++listing_generation;CHECK(ammo::list(KUA_STOCK_ACTIVE,&out)==KILN_ERR_NOT_FOUND);--listing_generation;
    ++listing_player;CHECK(ammo::list(KUA_STOCK_ACTIVE,&out)==KILN_ERR_NOT_FOUND);--listing_player;
    CHECK(ammo::list(KUA_STOCK_ACTIVE,&out)==KILN_OK);
    // A group whose rows cannot be read drops that list alone.
    put(storage,KUA_STOCK_BAIT,nullptr,3,4,0,0);selector(groups,access_ptr,0);
    CHECK(ammo::list(KUA_STOCK_BAIT,&other)==KILN_ERR_NOT_FOUND&&other.stock==KUA_STOCK_BAIT);
    CHECK(ammo::list(KUA_STOCK_ARROW,&other)==KILN_OK&&other.count==3);
    // A new client world clears them.
    KilnWorldEvent started{};started.size=sizeof started;started.kind=KILN_WORLD_CLIENT;
    ammo::lifecycle(&started,nullptr);
    CHECK(ammo::list(KUA_STOCK_ACTIVE,&out)==KILN_ERR_NOT_FOUND&&out.revision==0);
    // A faulted adapter turns the read off.
    put(storage,KUA_STOCK_BAIT,bait,1,2,0,0);selector(groups,access_ptr,0);
    CHECK(ammo::list(KUA_STOCK_ACTIVE,&out)==KILN_OK);
    ammo::faulted.store(true);CHECK(ammo::list(KUA_STOCK_ACTIVE,&out)==KILN_ERR_UNAVAILABLE);ammo::faulted.store(false);
    std::cout<<"ammo listing: "<<checks<<" checks passed\n";
}
