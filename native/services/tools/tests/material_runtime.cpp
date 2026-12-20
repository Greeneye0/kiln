// SPDX-License-Identifier: MIT
// material_runtime.inl on a fake dedicated server. kiln.players, kiln.items, kiln.stations, kiln.types and GetComponent stand
// in for the game; the tools service's Pre entry, the readers' checks, the ABI copy and the tools.material_snapshot row are
// the shipped code. No game runs.
#include "../hooks/presentation.cpp"
#include <cstdlib>
#include <functional>
#include <iostream>
#include <set>
static unsigned checks;
#define CHECK(x) do{++checks;if(!(x)){std::cerr<<__LINE__<<": " #x "\n";std::exit(1);}}while(false)
bool kiln_tools_bind_programs(KilnOwner,const KilnToolFamilyDef&) noexcept {return true;}
void kiln_tools_unbind_programs(KilnOwner,uint32_t) noexcept {}

namespace fake {
constexpr uintptr_t world=0x5000;
constexpr uint32_t dirt=1257792166u,stone=1002,ordinary_chest=7001;
struct Row {KilnPlayer p{};KilnPlayerSlotRaw raw{};KilnVec3 position{};bool position_ok=true;};
std::vector<Row> players;
KilnPlayersStatus players_status{};
struct Inventory {std::vector<std::pair<uint32_t,uint32_t>> stacks;uint32_t links=1;bool initialized=true,fault=false,short_read=false;uint8_t flags{};};
std::map<uint32_t,Inventory> inventories;
std::map<uint32_t,uint32_t> alias;
bool duplicate_slot=false;
std::map<uint32_t,unsigned> item_reads;
std::map<int,uint32_t> base_at_x; // the base the game's BaseAtPosition gives for a position's x
KilnResult base_lookup=KILN_OK;
std::map<uint32_t,std::vector<KilnEntity>> list_a;
bool list_shrinks=false;
bool list_grows=false; // the list gains a container on every call (it changed between the size answer and the copy)
unsigned base_lookups;
bool stations_read=true,items_read=true,component_resolved=true;
unsigned selection_copies=0;
std::map<uint32_t,std::array<uint8_t,216>> selections;
std::map<uint32_t,std::array<uint8_t,96>> stacks;
KilnSessionInfo session{};
uint32_t side=KILN_SIDE_SERVER;
std::set<std::string> features={"world.lifecycle","players.records","players.admin","items.read","stations.read","qualified/tools.presentation"};
struct Capability {uint32_t state,reason;std::string text;};
std::map<std::string,Capability> rows;
unsigned material_reports;
std::function<void()> on_material_report;
bool session_answers=true; // false: the core turned its tick hooks off after a fault

Row* by_entity(uint32_t entity) {for(auto& r:players)if(r.p.entity==entity)return &r;return nullptr;}
KilnResult KILN_CALL p_status(KilnPlayersStatus* out) {*out=players_status;out->size=sizeof *out;return KILN_OK;}
KilnResult KILN_CALL p_list(uint32_t,KilnPlayer* out,uint32_t capacity,uint32_t* count) {
    uint32_t n=0;
    for(const auto& r:players)if(r.p.state==KILN_PLAYER_IN_GAME){if(n<capacity)out[n]=r.p;++n;}
    *count=n;return n>capacity?KILN_ERR_BUFFER_TOO_SMALL:KILN_OK;
}
KilnResult KILN_CALL p_get(KilnEntity entity,KilnPlayer* out) {auto* r=by_entity(entity);if(!r)return KILN_ERR_NOT_FOUND;*out=r->p;return KILN_OK;}
KilnResult KILN_CALL p_position(KilnEntity entity,KilnVec3* out) {
    auto* r=by_entity(entity);if(!r||!r->position_ok)return KILN_ERR_NOT_FOUND;*out=r->position;return KILN_OK;
}
KilnResult KILN_CALL p_raw(uint32_t slot,KilnPlayerSlotRaw* out) {
    for(const auto& r:players)if(r.p.slot==slot){*out=r.raw;out->size=sizeof *out;return KILN_OK;}
    return KILN_ERR_INVALID_ARGUMENT;
}
KilnResult KILN_CALL i_read(KilnEntity entity,KilnItemsInventory* info,KilnItemsSlot* slots,uint32_t capacity,uint32_t* written) {
    ++item_reads[entity];*written=0;
    const auto i=inventories.find(entity);
    if(i==inventories.end())return KILN_ERR_NOT_FOUND;
    if(i->second.fault)return KILN_ERR_INTERNAL;
    const auto size=info->size;*info={};info->size=size;info->entity=entity;info->initialized=i->second.initialized;
    info->setup_flags=i->second.flags;
    info->inventory_count=i->second.links;info->slot_total=8*i->second.links;
    for(uint32_t k=0;k<(std::min)(info->inventory_count,uint32_t(KILN_ITEMS_MAX_INVENTORIES));++k)
        info->inventories[k]=0x10000+entity*32+k;
    if(alias.contains(entity))info->inventories[0]=0x10000+alias.at(entity)*32;
    const uint32_t n=(std::min)(capacity,info->slot_total-(i->second.short_read?1u:0u));
    for(uint32_t k=0;k<n;++k) {
        slots[k]={};slots[k].slot=KILN_SLOT_ID(info->inventories[k/8],k%8);
        if(duplicate_slot&&entity==1502&&k==1)slots[k].slot=slots[0].slot;
        if(k<i->second.stacks.size()){slots[k].item=i->second.stacks[k].first;slots[k].count=i->second.stacks[k].second;}
    }
    *written=n;return capacity<info->slot_total?KILN_ERR_BUFFER_TOO_SMALL:KILN_OK;
}
KilnResult KILN_CALL i_status(KilnItemsStatus* out) {out->read=items_read;return KILN_OK;}
KilnResult KILN_CALL s_status(KilnStationsStatus* out) {const auto size=out->size;*out={};out->size=size;out->read=stations_read;return KILN_OK;}
KilnResult KILN_CALL s_base_at(const KilnVec3* p,KilnStationBase* out) {
    ++base_lookups;
    if(base_lookup!=KILN_OK)return base_lookup;
    const auto i=base_at_x.find(int(p->x));if(i==base_at_x.end())return KILN_ERR_NOT_FOUND;
    const auto size=out->size;*out={};out->size=size;out->index=i->second;return KILN_OK;
}
KilnResult KILN_CALL s_storage(uint32_t index,KilnEntity* out,uint32_t capacity,uint32_t* count) {
    const auto i=list_a.find(index);if(i==list_a.end())return KILN_ERR_NOT_FOUND;
    if(list_shrinks&&capacity>64)i->second.pop_back();
    if(list_grows)i->second.push_back(KilnEntity(900000+i->second.size()));
    *count=uint32_t(i->second.size());
    for(uint32_t k=0;k<capacity&&k<*count;++k)out[k]=i->second[k];
    return *count>capacity?KILN_ERR_BUFFER_TOO_SMALL:KILN_OK;
}
// kiln.types: SlotSelection with its action-bar index (+192) and materialSelection (+200, terrainMaterialItemId at +0).
struct Type {const char* name;uint32_t size;uint8_t kind;uint32_t fields;};
Type types[]={{"keen::ecs::SlotSelection",216,KILN_TYPE_STRUCT,2},{"keen::ActionbarSlotSelection",1,KILN_TYPE_STRUCT,1},
    {"u8",1,KILN_TYPE_U8,0},{"keen::ecs::MaterialSelection",16,KILN_TYPE_STRUCT,4},{"keen::ItemId",4,KILN_TYPE_U32,0}};
uint64_t terrain_field=0;
const KilnType* KILN_CALL t_by_name(KilnStr name) {
    for(auto& t:types)if(std::string(name.ptr,name.len)==t.name)return reinterpret_cast<const KilnType*>(&t);
    return nullptr;
}
KilnResult KILN_CALL t_info(const KilnType* type,KilnTypeInfo* out) {
    if(!type)return KILN_ERR_NOT_FOUND;
    const auto* t=reinterpret_cast<const Type*>(type);*out={};out->size=sizeof *out;out->type_size=t->size;out->kind=t->kind;
    out->field_count=t->fields;return KILN_OK;
}
KilnResult KILN_CALL t_field(const KilnType* type,uint32_t index,KilnTypeField* out) {
    const auto* t=reinterpret_cast<const Type*>(type);
    auto set=[&](const char* name,size_t target,uint64_t offset) {*out={{name,std::strlen(name)},reinterpret_cast<const KilnType*>(&types[target]),offset};return KILN_OK;};
    if(t==&types[0])return index==0?set("actionbarSlotSelection",1,192):index==1?set("materialSelection",3,200):KILN_ERR_NOT_FOUND;
    if(t==&types[1]&&index==0)return set("index",2,0);
    if(t==&types[3]&&index<4) {
        static const char* names[]={"terrainMaterialItemId","blueprintMaterialDefaultItemId","blueprintMaterialRoofItemId","overgrowthMaterialItemId"};
        return set(names[index],4,index==0?terrain_field:4*index);
    }
    return KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL t_enum(const KilnType*,uint32_t,KilnStr*,int64_t*) {return KILN_ERR_NOT_FOUND;}
KilnTypesApi types_api=[] {KilnTypesApi t{};t.header={sizeof t,KILN_TYPES_VERSION};t.type_by_name=&t_by_name;t.type_info=&t_info;
    t.type_field=&t_field;t.type_enum=&t_enum;return t;}();
// GetComponent on the server world: SlotSelection (0x34bc3e2f) and Inventory stacks (0xb19528a9).
KilnResult KILN_CALL gf_info(uint32_t id,KilnGameFuncInfo* out) {
    std::memset(out,0,sizeof *out);out->size=sizeof *out;out->stable_id=id;
    if(component_resolved&&id==gf::world::getComponent::kStableId){out->state=KILN_GF_STATE_RESOLVED;out->address=0x1000;}
    else out->state=KILN_GF_STATE_UNRESOLVED;
    return KILN_OK;
}
KilnResult KILN_CALL gf_call(KilnOwner owner,uint32_t id,KilnCallFrame* f) {
    if(id!=gf::world::getComponent::kStableId||owner!=88)return KILN_ERR_UNAVAILABLE;
    auto* slice=gf::detail::read_arg<HeldSlice*,0>(f);
    const auto w=reinterpret_cast<uintptr_t>(gf::detail::read_arg<void*,1>(f));
    const auto hash=gf::detail::read_arg<uint32_t,2>(f);const auto entity=gf::detail::read_arg<uint32_t,3>(f);
    *slice={};
    if(hash==0x34bc3e2fu&&entity==1)++selection_copies;
    if(w==world&&hash==0x34bc3e2fu&&selections.contains(entity))*slice={selections[entity].data(),216};
    if(w==world&&hash==0xb19528a9u&&stacks.contains(entity))*slice={stacks[entity].data(),96};
    gf::detail::write_ret<void*>(f,slice);return KILN_OK;
}
KilnPlayersApi players_api=[] {KilnPlayersApi t{};t.header={sizeof t,KILN_PLAYERS_VERSION};t.status=&p_status;t.list=&p_list;t.get=&p_get;
    t.position=&p_position;t.raw_slot=&p_raw;return t;}();
KilnItemsApi items_api=[] {KilnItemsApi t{};t.header={sizeof t,KILN_ITEMS_VERSION};t.read=&i_read;t.status=&i_status;return t;}();
KilnStationsApi stations_api=[] {KilnStationsApi t{};t.header={sizeof t,KILN_STATIONS_VERSION};t.status=&s_status;
    t.base_at_position=&s_base_at;t.base_storage=&s_storage;return t;}();
KilnGateFunctionsApi gf_table{};
KilnHooksApi hooks_table{};
KilnCapsApi caps_api{};
bool services_present=true;
KilnResult KILN_CALL report(KilnOwner owner,KilnStr name,uint32_t state,uint32_t reason,KilnStr text) {
    CHECK(owner==66);const std::string n(name.ptr,name.len);
    if(n=="tools.material_snapshot") {
        ++material_reports;
        if(on_material_report)std::exchange(on_material_report,nullptr)(); // another thread's work before this row lands
    }
    rows[n]={state,reason,std::string(text.ptr,text.len)};return KILN_OK;
}
const void* KILN_CALL service(KilnStr name,uint32_t) {
    const std::string s(name.ptr,name.len);
    if(s==KILN_CAPS_SERVICE)return &caps_api;
    if(s==KILN_TYPES_SERVICE)return &types_api;
    if(!services_present)return nullptr;
    if(s==KILN_PLAYERS_SERVICE)return &players_api;
    if(s==KILN_ITEMS_SERVICE)return &items_api;
    if(s==KILN_STATIONS_SERVICE)return &stations_api;
    return nullptr;
}
bool KILN_CALL feature(KilnStr name) {return features.contains(std::string(name.ptr,name.len));}
KilnResult KILN_CALL build(KilnBuildInfo* out) {*out={};out->size=sizeof *out;out->side=side;out->verified=1;out->hooks_enabled=1;return KILN_OK;}
KilnResult KILN_CALL session_info(KilnSessionInfo* out) {if(!session_answers)return KILN_ERR_UNAVAILABLE;*out=session;out->size=sizeof *out;return KILN_OK;}
KilnResult KILN_CALL tick(KilnOwner,int32_t,KilnTickFn,void*,KilnHandle* out) {*out=9;return KILN_OK;}
KilnResult KILN_CALL unsubscribe(KilnHandle) {return KILN_OK;}

void add_player(uint32_t entity,uint32_t handle,uint64_t account,bool access,double x) {
    Row r;r.p.size=sizeof r.p;r.p.entity=entity;r.p.slot=entity-1;r.p.state=KILN_PLAYER_IN_GAME;
    r.p.flags=KILN_PLAYER_FROM_RECORDS|KILN_PLAYER_HAS_PERMISSIONS|KILN_PLAYER_HAS_POSITION;r.p.handle=handle;r.p.account_id=account;
    // The record's group bits say "may access" for both: the snapshot follows BasicPlayerInfos + 0x9D, as the game's test.
    r.p.permissions=KILN_PLAYER_CAN_ACCESS_INVENTORIES;
    r.raw.state=3;r.raw.entity=entity;r.raw.handle=handle;r.raw.info_handle=handle;r.raw.account_id=account;r.raw.info_entity=entity;
    r.raw.info_admin=access?KILN_PLAYER_CAN_ACCESS_INVENTORIES:0;r.position={x,0,0};
    players.push_back(r);
}
void hold(uint32_t entity,uint32_t action_item,uint32_t terrain) {
    auto& s=selections[entity];s.fill(0);
    std::memcpy(s.data()+0xb0,&action_item,4);std::memcpy(s.data()+200+terrain_field,&terrain,4);
}
// No cached action item: the actionbar index (+192) names a slot of the actionbar inventory (+0xa0), whose Inventory
// component holds the stack {item, count} at 12 * (index & 7).
void hold_slot(uint32_t entity,uint8_t index,uint32_t inventory,uint32_t item,uint32_t count,uint32_t terrain) {
    hold(entity,0,terrain);auto& s=selections[entity];s[192]=index;std::memcpy(s.data()+0xa0+4*(index>>3),&inventory,4);
    auto& st=stacks[inventory];st.fill(0);std::memcpy(st.data()+12*(index&7),&item,4);std::memcpy(st.data()+12*(index&7)+4,&count,4);
}
// One tick of the tools service's server-world Pre, on a new step.
void step(uintptr_t w=world) {++session.steps[KILN_WORLD_SERVER];kiln_tools_material_world(w);}
} // namespace fake

static KilnToolFamilyDef definition() {
    static KilnToolPoolMaterial materials[]={{fake::dirt,8,16,0},{fake::stone,9,4,0}};
    static KilnToolBrush brushes[]={{3155237504u,0,0.5}};
    KilnToolFamilyDef value{};value.size=sizeof value;value.pool=123;
    const uint8_t guid[]={0x9f,0xeb,0x2c,0xc5,0xb0,0xb1,0x4b,0x4b,0xa8,0x01,0x52,0xbf,0x83,0x40,0xc0,1};
    std::memcpy(value.identity,guid,16);value.tool=fnv(guid,16);
    value.primary.mode=value.secondary.mode=KILN_TOOL_MODE_REMOVE;value.primary.program=101;value.secondary.program=201;
    value.primary.flags=value.secondary.flags=KILN_TOOL_TERRAIN_ONLY;value.primary.remove_cells[1]=value.secondary.remove_cells[1]=1;
    value.name={"Own terrain tool",16};value.description={"",0};value.materials=materials;value.material_count=2;
    value.brushes=brushes;value.brush_count=1;return value;
}
static KilnToolMaterialSnapshot snapshot_buffer() {
    KilnToolMaterialSnapshot s;std::memset(&s,0xcc,sizeof s);s.size=sizeof s;return s;
}
static bool cleared(const KilnToolMaterialSnapshot& s) {
    const auto* b=reinterpret_cast<const uint8_t*>(&s);
    return s.size==sizeof s&&std::all_of(b+sizeof s.size,b+sizeof s,[](uint8_t v){return v==0;});
}
static const KilnToolMaterialRow& row(const KilnToolMaterialSnapshot& s,uint32_t item) {
    for(uint32_t i=0;i<s.count;++i)if(s.rows[i].item==item)return s.rows[i];
    std::cerr<<"no row "<<item<<"\n";std::exit(1);
}
static const fake::Capability& material_row() {return fake::rows.at("tools.material_snapshot");}

int main() {
    using namespace fake;
    gf_table.header={sizeof gf_table,KILN_GATE_FUNCTIONS_VERSION};gf_table.info=&gf_info;gf_table.call=&gf_call;
    caps_api.report=&report;
    KilnApi host{};host.size=sizeof host;host.abi_version=KILN_ABI_VERSION;host.service=&service;host.feature=&feature;
    host.build_info=&build;host.session=&session_info;host.subscribe_tick=&tick;host.unsubscribe=&unsubscribe;
    api=&host;hooks=&hooks_table;gf_api=&gf_table;child=88;retiring=99;parent_owner=66;
    for(uint32_t i=0;i<KILN_TOOL_HOOK_COUNT;++i)kiln_tools_report_hook(i,1);
    players_status={};players_status.size=sizeof players_status;players_status.source=KILN_PLAYERS_SOURCE_RECORDS;players_status.records=1;players_status.admin=1;players_status.positions=1;players_status.world=world;
    session.size=sizeof session;session.side=KILN_SIDE_SERVER;session.state=KILN_SESSION_NONE;

    // Not started: the readers this needs, each named. A refused start never serves a count.
    services_present=false;kiln_tools_material_start(true);report_caps();
    CHECK(material_row().state==KILN_CAP_UNAVAILABLE&&material_row().reason==KILN_CAP_REASON_SERVICE_MISSING);
    CHECK(material_row().text.find("kiln.players")!=std::string::npos);
    services_present=true;features.erase("stations.read");kiln_tools_material_start(true);report_caps();
    CHECK(material_row().reason==KILN_CAP_REASON_SYMBOL_MISSING&&material_row().text.find("stations.read")!=std::string::npos);
    features.insert("stations.read");terrain_field=13;kiln_tools_material_start(true);report_caps(); // outside the copied field
    CHECK(material_row().reason==KILN_CAP_REASON_SYMBOL_MISSING&&material_row().text.find("terrainMaterialItemId")!=std::string::npos);
    terrain_field=0;features.erase("qualified/tools.presentation");kiln_tools_material_start(true);report_caps();
    CHECK(material_row().reason==KILN_CAP_REASON_POLICY&&material_row().text.find("not qualified for tools.presentation")!=std::string::npos);
    features.insert("qualified/tools.presentation");
    kiln_tools_material_start(false);report_caps();
    CHECK(material_row().reason==KILN_CAP_REASON_FAULTED);
    component_resolved=false;kiln_tools_material_start(true);report_caps();
    CHECK(material_row().reason==KILN_CAP_REASON_SYMBOL_MISSING&&material_row().text.find("GetComponent")!=std::string::npos);
    component_resolved=true;features.erase("items.read");kiln_tools_material_start(true);report_caps();
    CHECK(material_row().reason==KILN_CAP_REASON_SYMBOL_MISSING&&material_row().text.find("items.read")!=std::string::npos);
    features.insert("items.read");
    side=KILN_SIDE_CLIENT;kiln_tools_material_start(true);report_caps(); // a client may host: it waits for a server world
    CHECK(material_row().state==KILN_CAP_PENDING&&material_row().reason==KILN_CAP_REASON_SESSION);
    side=KILN_SIDE_SERVER;
    kiln_tools_material_start(true);report_caps();
    CHECK(material_row().state==KILN_CAP_PENDING&&material_row().reason==KILN_CAP_REASON_SESSION);

    // The world: two players in base 2 (Magic chests 1501, 1502; plant 1503), one outside. The ordinary chest is in no list.
    session.state=KILN_SESSION_DEDICATED;session.worlds[KILN_WORLD_SERVER]=world;session.sessions[KILN_WORLD_SERVER]=3;
    session.steps[KILN_WORLD_SERVER]=1000;
    add_player(1,0x40,111,true,10);add_player(2,0x41,222,false,10);add_player(3,0x42,333,true,90);
    base_at_x[10]=2;list_a[2]={1501,1502,1503};
    inventories[1]={{{dirt,10},{stone,1}},2};
    inventories[1].stacks.resize(9);inventories[1].stacks[8]={dirt,5}; // first slot of the linked page
    inventories[2]={{{dirt,3}},2};inventories[3]={{},2};
    for(auto entity:{1u,2u,3u})inventories[entity].flags=1;
    inventories[1501]={{{dirt,20}},4};inventories[1502]={{{stone,7},{dirt,1}},4};inventories[1503]={{{dirt,2}},1};
    inventories[ordinary_chest]={{{dirt,999},{stone,999}},4};
    const auto family=definition();
    hold(1,family.tool,stone);hold(2,0xbe8b0750u,dirt);hold(3,family.brushes[0].item,dirt);
    auto out=snapshot_buffer();
    step();CHECK(item_reads.empty()); // no family published: nothing is read, nothing can be asked for
    CHECK(kiln_tools_material_snapshot(1,family.tool,&out)==KILN_ERR_NOT_FOUND&&cleared(out));
    KilnHandle handle=0;CHECK(kiln_tools_define_family(7,&family,&handle)==KILN_OK&&handle);
    CHECK(kiln_tools_material_snapshot(1,family.tool,&out)==KILN_ERR_UNAVAILABLE&&cleared(out)); // not read yet: no count
    step(); // a new family: read at once
    CHECK(material_row().state==KILN_CAP_AVAILABLE&&material_row().reason==KILN_CAP_REASON_NONE);
    CHECK(material_row().text.find("left unpublished by the last refresh: 0")!=std::string::npos);

    // Player 1: backpack and Magic chests apart, in the family's pool order; the plant in list A counts as base stock.
    out=snapshot_buffer();CHECK(kiln_tools_material_snapshot(1,family.tool,&out)==KILN_OK);
    CHECK(out.size==sizeof out&&out.count==2&&out.session==3&&out.revision&&out.actor==1&&out.tool==family.tool);
    CHECK(out.rows[0].item==dirt&&out.rows[0].terrain_material==8&&out.rows[0].voxels_per_item==16&&out.rows[0].reserved==0);
    CHECK(row(out,dirt).backpack==15&&row(out,dirt).magic_chests==23);
    CHECK(row(out,stone).backpack==1&&row(out,stone).magic_chests==7);
    CHECK(selection_copies==1); // held tool and terrain from one SlotSelection
    CHECK(out.selected_item==stone&&out.selected_material==9); // holds the root, stone chosen on the server
    CHECK(std::all_of(reinterpret_cast<const uint8_t*>(&out.rows[2]),reinterpret_cast<const uint8_t*>(&out.rows[64]),[](uint8_t b){return b==0;}));
    CHECK(!item_reads.contains(ordinary_chest)); // never a source
    // Player 2 stands in the same base without CanAccessInventories (BasicPlayerInfos): no chests, base not looked up.
    out=snapshot_buffer();CHECK(kiln_tools_material_snapshot(2,family.tool,&out)==KILN_OK);
    CHECK(row(out,dirt).backpack==3&&row(out,dirt).magic_chests==0&&out.selected_item==0);
    CHECK(base_lookups==2); // players 1 and 3 only
    // Player 3 has the right but stands in no base: a known zero. Holding a brush selects through its root.
    out=snapshot_buffer();CHECK(kiln_tools_material_snapshot(3,family.tool,&out)==KILN_OK);
    CHECK(row(out,dirt).backpack==0&&row(out,dirt).magic_chests==0&&out.selected_item==0); // dirt chosen, none to place
    // Arguments: a bad buffer, actor 0, tool 0, a brush or an unknown item as the tool, an unknown player.
    CHECK(kiln_tools_material_snapshot(1,family.tool,nullptr)==KILN_ERR_INVALID_ARGUMENT);
    out=snapshot_buffer();out.size=sizeof out-1;CHECK(kiln_tools_material_snapshot(1,family.tool,&out)==KILN_ERR_INVALID_ARGUMENT);
    out=snapshot_buffer();CHECK(kiln_tools_material_snapshot(0,family.tool,&out)==KILN_ERR_INVALID_ARGUMENT&&cleared(out));
    out=snapshot_buffer();CHECK(kiln_tools_material_snapshot(1,0,&out)==KILN_ERR_INVALID_ARGUMENT&&cleared(out));
    out=snapshot_buffer();CHECK(kiln_tools_material_snapshot(1,family.brushes[0].item,&out)==KILN_ERR_NOT_FOUND&&cleared(out));
    out=snapshot_buffer();CHECK(kiln_tools_material_snapshot(9,family.tool,&out)==KILN_ERR_UNAVAILABLE&&cleared(out));

    // Cadence: three more steps read nothing new; the fourth reads everyone again.
    const auto reads=item_reads[1];
    step();step();step();CHECK(item_reads[1]==reads);
    step();CHECK(item_reads[1]==reads+1);
    const auto pass_reads=[&]{for(int i=0;i<4;++i)step();};

    // A change: a stack added in a chest takes a new revision; unchanged content keeps it.
    out=snapshot_buffer();CHECK(kiln_tools_material_snapshot(1,family.tool,&out)==KILN_OK);const auto revision=out.revision;
    pass_reads();out=snapshot_buffer();CHECK(kiln_tools_material_snapshot(1,family.tool,&out)==KILN_OK&&out.revision==revision);
    inventories[1501].stacks.push_back({stone,5});pass_reads();
    out=snapshot_buffer();CHECK(kiln_tools_material_snapshot(1,family.tool,&out)==KILN_OK&&out.revision>revision&&row(out,stone).magic_chests==12);

    // Unknown is never zero: each failing reader leaves the affected players without a snapshot, the others stand.
    auto unavailable=[&](uint32_t actor){out=snapshot_buffer();return kiln_tools_material_snapshot(actor,family.tool,&out)==KILN_ERR_UNAVAILABLE&&cleared(out);};
    auto ok=[&](uint32_t actor){out=snapshot_buffer();return kiln_tools_material_snapshot(actor,family.tool,&out)==KILN_OK;};
    // A player's page reached by another root, even a later bag: neither side has an authoritative split.
    const auto plant=inventories[1503];
    alias[1503]=2;inventories[1503].stacks=inventories[2].stacks;
    pass_reads();CHECK(unavailable(1)&&unavailable(2)&&ok(3));
    // Page identity alone decides. A changed stack between the two observations cannot hide the overlap.
    inventories[1503]=plant;pass_reads();CHECK(unavailable(1)&&unavailable(2)&&ok(3));
    inventories[2].initialized=false;pass_reads();CHECK(unavailable(1)&&unavailable(2)&&ok(3));
    inventories[2].initialized=true;
    alias.clear();inventories[1503].stacks=inventories[2].stacks;
    pass_reads();CHECK(ok(1)&&row(out,dirt).magic_chests==24&&ok(2)&&row(out,dirt).magic_chests==0);
    alias[1503]=1;inventories[1503].stacks={{dirt,10},{stone,1}};
    pass_reads();CHECK(unavailable(1)&&ok(2)&&ok(3));
    alias[1503]=1501;inventories[1503].stacks=inventories[1501].stacks;
    pass_reads();CHECK(unavailable(1)&&ok(2)&&ok(3));
    alias.clear();inventories[1503]=plant;
    alias[2]=1;pass_reads();CHECK(unavailable(1)&&unavailable(2)&&ok(3));alias.clear();
    duplicate_slot=true;pass_reads();CHECK(unavailable(1)&&ok(2));duplicate_slot=false;
    list_a[2].push_back(1501);pass_reads();CHECK(ok(1)&&row(out,dirt).magic_chests==23&&ok(2));
    list_a[2].pop_back();
    // One container listed by two bases (Cross-Base Storage rewrites the game's lists): the game pays either base from it,
    // so each base counts it whole. The same root seen twice is no overlap.
    base_at_x[90]=5;list_a[5]={1501,1503};pass_reads();
    CHECK(ok(1)&&row(out,dirt).magic_chests==23&&ok(3)&&row(out,dirt).magic_chests==22&&ok(2));
    CHECK(material_runtime::unknown_players.load()==0);
    // A listed root that does share another root's page still takes out every base listing it, whichever was read first.
    alias[1503]=2;pass_reads();CHECK(unavailable(1)&&unavailable(2)&&unavailable(3));
    alias.clear();list_a[2]={1501,1502};alias[1503]=1502;pass_reads();CHECK(unavailable(1)&&ok(2)&&unavailable(3));
    alias.clear();list_a[2]={1501,1502,1503};base_at_x.erase(90);list_a.erase(5);
    pass_reads();CHECK(ok(1)&&row(out,dirt).magic_chests==23&&ok(3)&&row(out,dirt).magic_chests==0);
    // Both logins may share the same stock. Each still needs its own player inventory and live permission.
    players[1].raw.info_admin=KILN_PLAYER_CAN_ACCESS_INVENTORIES;pass_reads();
    CHECK(ok(1)&&row(out,dirt).backpack==15&&row(out,dirt).magic_chests==23);
    CHECK(ok(2)&&row(out,dirt).backpack==3&&row(out,dirt).magic_chests==23);
    inventories[2].flags=0;pass_reads();CHECK(unavailable(2)&&ok(1)); // generic storage in a player's place
    inventories[2].flags=1;pass_reads();CHECK(ok(2)&&row(out,dirt).magic_chests==23);
    players[1].raw.info_admin=0;step();CHECK(unavailable(2)&&ok(1));
    pass_reads();CHECK(ok(2)&&row(out,dirt).backpack==3&&row(out,dirt).magic_chests==0);
    // The row says how many the last refresh left unpublished, and is reported again only when that number changes.
    inventories[1502].fault=true;pass_reads();CHECK(unavailable(1)&&ok(2)&&ok(3));
    CHECK(material_runtime::unknown_players.load()==1&&material_row().text.find("last refresh: 1")!=std::string::npos);
    const auto reports_failing=material_reports;pass_reads();pass_reads();CHECK(material_reports==reports_failing&&unavailable(1));
    inventories[1502].fault=false;pass_reads();
    CHECK(ok(1)&&material_runtime::unknown_players.load()==0&&material_row().text.find("last refresh: 0")!=std::string::npos);
    // Nobody served while players are in game: every call refuses, so the row waits instead of saying AVAILABLE.
    {
        const auto everyone=players;
        const auto waits=[&](const char* left){return material_row().state==KILN_CAP_PENDING&&material_row().reason==KILN_CAP_REASON_SESSION&&
            material_row().text.find(left)!=std::string::npos;};
        const auto available=[&]{return material_row().state==KILN_CAP_AVAILABLE&&material_row().reason==KILN_CAP_REASON_NONE;};
        players.resize(1);inventories[1502].fault=true;pass_reads();CHECK(unavailable(1)&&waits("last refresh: 1"));
        const auto reports_waiting=material_reports;pass_reads();pass_reads();CHECK(material_reports==reports_waiting);
        inventories[1502].fault=false;pass_reads();CHECK(ok(1)&&available());
        players=everyone;inventories[2].fault=inventories[3].fault=true;pass_reads();
        CHECK(ok(1)&&unavailable(2)&&unavailable(3)&&available()); // one is served: the text names the rest
        CHECK(material_row().text.find("last refresh: 2")!=std::string::npos);
        players[0].p.state=KILN_PLAYER_LEAVING;step();CHECK(unavailable(1)&&unavailable(2)&&waits("last refresh: 2")); // before a refresh
        inventories[2].fault=inventories[3].fault=false;pass_reads();CHECK(ok(2)&&ok(3)&&available());
        players.clear();pass_reads();CHECK(unavailable(1)&&available()); // nobody in game: nothing failed
        players=everyone;pass_reads();CHECK(ok(1)&&ok(2)&&ok(3)&&available());
        // Between two refreshes too: a join, and a login or right that changed, leave nobody served until the next one.
        const auto to_refresh=[&]{for(const auto n=material_runtime::passes.load();material_runtime::passes.load()==n;)step();};
        players.clear();to_refresh();CHECK(available());
        auto reports=material_reports;players.assign(1,everyone[0]);step();CHECK(unavailable(1)&&waits("last refresh: 0"));
        to_refresh();CHECK(ok(1)&&available()&&material_reports==reports+2);
        reports=material_reports;players[0].raw.info_admin=0;step();CHECK(unavailable(1)&&waits("last refresh: 0"));
        to_refresh();CHECK(ok(1)&&available());
        players[0]=everyone[0];players[0].p.joined_step=session.steps[0];step();CHECK(unavailable(1)&&waits("last refresh: 0"));
        to_refresh();CHECK(ok(1)&&available()&&material_reports==reports+4);
        for(int i=0;i<40;++i)step();
        CHECK(ok(1)&&available()&&material_reports==reports+4); // steady: no report, served or not
        inventories[1].fault=true;to_refresh();CHECK(unavailable(1)&&waits("last refresh: 1")&&material_reports==reports+5);
        for(int i=0;i<40;++i)step();
        CHECK(unavailable(1)&&waits("last refresh: 1")&&material_reports==reports+5);
        inventories[1].fault=false;to_refresh();CHECK(ok(1)&&available());
        // A hosting client's main thread reports as well (the picker trace, a client world event). What it found is never
        // the last word when the server world's thread got further before that row landed.
        on_material_report=[&]{inventories[1].fault=true;to_refresh();};report_caps();
        CHECK(unavailable(1)&&waits("last refresh: 1"));
        on_material_report=[&]{inventories[1].fault=false;to_refresh();};report_caps();CHECK(ok(1)&&available());
        players=everyone;to_refresh();CHECK(ok(1)&&ok(2)&&ok(3)&&available());
    }
    inventories[1502].initialized=false;pass_reads();CHECK(unavailable(1));inventories[1502].initialized=true;
    inventories[1502].short_read=true;pass_reads();CHECK(unavailable(1));inventories[1502].short_read=false;
    inventories[1502].links=40;pass_reads();CHECK(unavailable(1)); // more slots than any player or chest links: refused
    inventories[1502].links=4;
    list_a[2].push_back(1504);pass_reads();CHECK(unavailable(1)&&ok(2)); // a listed container without an inventory setup
    list_a[2].pop_back();
    base_lookup=KILN_ERR_INTERNAL;pass_reads();CHECK(unavailable(1)&&unavailable(3)&&ok(2));base_lookup=KILN_OK;
    players[0].position_ok=false;pass_reads();CHECK(unavailable(1)&&ok(3));players[0].position_ok=true;
    inventories[1].fault=true;pass_reads();CHECK(unavailable(1));inventories[1].fault=false;
    // A corrupt stock list may not expose another player, even when that player's inventory reads successfully.
    list_a[2].push_back(2);pass_reads();CHECK(unavailable(1)&&ok(2));list_a[2].pop_back();
    inventories[1502].flags=1;pass_reads();CHECK(unavailable(1));
    inventories[1502].flags=2;pass_reads();CHECK(unavailable(1));inventories[1502].flags=0;
    // More list-A containers than the first buffer: read in full after the size answer.
    for(uint32_t c=0;c<70;++c){list_a[2].push_back(1600+c);inventories[1600+c]={{{dirt,1}},1};}
    pass_reads();CHECK(ok(1)&&row(out,dirt).magic_chests==93);
    list_a[2].resize(3);pass_reads();CHECK(ok(1)&&row(out,dirt).magic_chests==23);

    // The live record must agree: a moved BasicPlayerInfos entry or another login waits for a later pass.
    players[0].raw.info_entity=5;pass_reads();CHECK(unavailable(1)&&ok(2));players[0].raw.info_entity=1;
    CHECK(material_runtime::unknown_players.load()==1&&material_row().text.find("last refresh: 1")!=std::string::npos);
    players[0].raw.info_handle=0x80;pass_reads();CHECK(unavailable(1)&&ok(2));players[0].raw.info_handle=0x40;
    players[0].raw.handle=0x80;pass_reads();CHECK(unavailable(1));players[0].raw.handle=0x40;
    pass_reads();CHECK(ok(1));
    // A relog between passes (the players service already shows the new handle): the old publication is not served.
    const auto previous_login=out.revision;
    players[0].p.joined_step=session.steps[0];CHECK(unavailable(1)); // same slot, account and handle, different join
    pass_reads();CHECK(ok(1)&&out.revision>previous_login);
    players[0].p.handle=players[0].raw.handle=players[0].raw.info_handle=0x80;CHECK(unavailable(1));
    pass_reads();CHECK(ok(1));
    // Changed permission: the new login has no CanAccessInventories; the next pass counts no chest for it.
    players[0].p.handle=players[0].raw.handle=players[0].raw.info_handle=0xC0;players[0].raw.info_admin=0;CHECK(unavailable(1));
    pass_reads();CHECK(ok(1)&&row(out,dirt).magic_chests==0&&row(out,dirt).backpack==15);
    players[0].raw.info_admin=KILN_PLAYER_CAN_ACCESS_INVENTORIES;pass_reads();CHECK(ok(1)&&row(out,dirt).magic_chests==23);
    // A player who left: nothing is served for them.
    players[1].p.state=KILN_PLAYER_LEAVING;CHECK(unavailable(2));pass_reads();CHECK(unavailable(2));
    players[1].p.state=KILN_PLAYER_IN_GAME;pass_reads();CHECK(ok(2));

    // Selection: switching tools changes it. An unreadable SlotSelection, or an actionbar stack whose Inventory component
    // cannot be read, is unknown: that player has no snapshot until a pass reads it (never "nothing selected").
    hold(1,0xbe8b0750u,stone);pass_reads();CHECK(ok(1)&&out.selected_item==0);
    hold(1,family.tool,dirt);pass_reads();CHECK(ok(1)&&out.selected_item==dirt&&out.selected_material==8);
    selections.erase(1);pass_reads();CHECK(unavailable(1)&&ok(2));
    hold_slot(1,3,0x7700,family.tool,1,stone);pass_reads();CHECK(ok(1)&&out.selected_item==stone); // held through the actionbar
    stacks.erase(0x7700);pass_reads();CHECK(unavailable(1)&&ok(3));
    hold_slot(1,3,0x7700,family.tool,0,stone);pass_reads();CHECK(ok(1)&&out.selected_item==0); // an empty stack: nothing held
    hold(1,family.tool,dirt);pass_reads();CHECK(ok(1)&&out.selected_item==dirt);
    // Access taken away on the same login (BasicPlayerInfos changes live): the next pass counts no chest; given back, it does.
    players[0].raw.info_admin=0;step();CHECK(unavailable(1)&&ok(2)); // revoke before the next inventory pass
    pass_reads();CHECK(ok(1)&&row(out,dirt).magic_chests==0&&row(out,dirt).backpack==15);
    players[0].raw.info_admin=KILN_PLAYER_CAN_ACCESS_INVENTORIES;pass_reads();CHECK(ok(1)&&row(out,dirt).magic_chests==23);
    // 65,537 containers in list A: kiln.stations' answer is the bound, so all are read after its size answer.
    for(uint32_t c=0;c<65537;++c){list_a[2].push_back(200000+c);inventories[200000+c]={{{dirt,1}},1};}
    pass_reads();CHECK(ok(1)&&row(out,dirt).magic_chests==23+65537&&row(out,stone).magic_chests==12); // 7 + the 5 added above
    // A list that grows between the size answer and the copy is not this step's list: unknown, never a shorter one.
    list_shrinks=true;pass_reads();CHECK(unavailable(1)&&ok(2));list_shrinks=false;
    list_grows=true;pass_reads();CHECK(unavailable(1)&&ok(2));list_grows=false;
    list_a[2].resize(3);for(uint32_t c=0;c<65537;++c)inventories.erase(200000+c);
    pass_reads();CHECK(ok(1)&&row(out,dirt).magic_chests==23);

    // Cadence against age: the core stores each new step before Pre runs, so a reader between the two sees the oldest
    // publication there is (refresh_every_steps old at most). Every such moment over ten refreshes reads, before and after.
    for(int i=0;i<40;++i) {
        ++session.steps[KILN_WORLD_SERVER];CHECK(ok(1)&&ok(2)&&ok(3)); // the step is stored, Pre has not run
        kiln_tools_material_world(world);CHECK(ok(1));
    }
    // A producer that stopped (steps go on, no Pre): served up to max_age_steps after its last pass, refused after.
    kiln_tools_material_world(0);step(); // after a world event the first Pre reads at once, on this step
    CHECK(ok(1));session.steps[KILN_WORLD_SERVER]+=material::max_age_steps;CHECK(ok(1));
    ++session.steps[KILN_WORLD_SERVER];CHECK(unavailable(1)&&unavailable(2));
    for(uint64_t i=0;i<material::refresh_every_steps;++i)step();
    CHECK(ok(1));

    // The tools service's tick handler faulted: the core removed it for good and the server world steps on. Nothing else
    // reports the row again, so the first call that notices does, once, on its own thread.
    {
        const auto row_is=[&](uint32_t state,uint32_t reason){return material_row().state==state&&material_row().reason==reason;};
        const auto lost=[&]{return row_is(KILN_CAP_UNAVAILABLE,KILN_CAP_REASON_FAULTED)&&material_row().text.find("no longer runs")!=std::string::npos;};
        const auto stepped=[&](uint64_t n){session.steps[KILN_WORLD_SERVER]+=n;}; // without Pre
        while(material_runtime::steps.load())step(); // just refreshed
        auto reports=material_reports;
        stepped(material::max_age_steps);CHECK(ok(1)&&row_is(KILN_CAP_AVAILABLE,KILN_CAP_REASON_NONE)&&material_reports==reports);
        on_material_report=[&]{CHECK(unavailable(1));}; // a caps subscriber that asks again from inside the report
        stepped(1);CHECK(unavailable(1)&&lost()&&material_reports==reports+1);
        for(int i=0;i<20;++i){stepped(1);CHECK(unavailable(1)&&unavailable(2));}
        CHECK(lost()&&material_reports==reports+1);
        kiln_tools_material_world(0);CHECK(lost()); // the world stops: the next one has no handler either
        session.sessions[KILN_WORLD_SERVER]=30;stepped(1);CHECK(unavailable(1)&&lost());
        step();CHECK(ok(1)&&row_is(KILN_CAP_AVAILABLE,KILN_CAP_REASON_NONE)); // Pre ran: it was not lost
        // Lost while the row waited, and lost before the first Pre of a world: a promise that a refresh comes is untrue.
        for(auto entity:{1u,2u,3u})inventories[entity].fault=true;
        for(int i=0;i<4;++i)step();
        CHECK(unavailable(1)&&row_is(KILN_CAP_PENDING,KILN_CAP_REASON_SESSION));
        stepped(material::max_age_steps+1);CHECK(unavailable(1)&&lost());
        for(auto entity:{1u,2u,3u})inventories[entity].fault=false;
        step();kiln_tools_material_world(0);CHECK(row_is(KILN_CAP_PENDING,KILN_CAP_REASON_SESSION));
        session.sessions[KILN_WORLD_SERVER]=31;stepped(material::max_age_steps+1);CHECK(unavailable(1)&&lost());
        step();CHECK(ok(1)&&row_is(KILN_CAP_AVAILABLE,KILN_CAP_REASON_NONE));
        // The core's own tick faulted: no world steps through Kiln any more and session() refuses.
        session_answers=false;CHECK(unavailable(1)&&lost());session_answers=true;
        step();CHECK(ok(1)&&row_is(KILN_CAP_AVAILABLE,KILN_CAP_REASON_NONE));
        session.sessions[KILN_WORLD_SERVER]=3;step();
        for(int i=0;i<4;++i)step();
        CHECK(ok(1));
    }

    // Stale world: the step counter passes max_age_steps without a pass (a stopped producer) or the session changes.
    session.steps[KILN_WORLD_SERVER]+=material::max_age_steps+1;CHECK(unavailable(1));
    step();step();step();step();CHECK(ok(1));
    session.sessions[KILN_WORLD_SERVER]=4;CHECK(unavailable(1));step();step();step();step();CHECK(ok(1)&&out.session==4);
    // A world event (0) and a step without a server world clear everything; the row waits for the session again.
    kiln_tools_material_world(0);CHECK(unavailable(1)&&unavailable(2)&&material_row().state==KILN_CAP_PENDING);
    session.worlds[KILN_WORLD_SERVER]=0;step(0);
    CHECK(material_row().state==KILN_CAP_PENDING&&material_row().reason==KILN_CAP_REASON_SESSION);
    session.worlds[KILN_WORLD_SERVER]=world;step();CHECK(ok(1)); // first step back: read at once
    CHECK(material_row().state==KILN_CAP_AVAILABLE);
    // A different world than the session's reads nothing.
    step(world+1);CHECK(unavailable(1));step();CHECK(ok(1));
    // Readers not ready yet (positions): the row waits, it is not marked available.
    players_status.world=world+1;step();CHECK(unavailable(1)&&material_row().state==KILN_CAP_PENDING);
    players_status.world=world;step();CHECK(ok(1));
    items_read=false;step();CHECK(unavailable(1)&&material_row().text.find("inventory reader")!=std::string::npos);
    items_read=true;step();CHECK(ok(1));
    stations_read=false;step();CHECK(unavailable(1)&&material_row().state==KILN_CAP_PENDING);
    stations_read=true;step();CHECK(ok(1));
    players_status.positions=0;step();CHECK(unavailable(1)&&material_row().state==KILN_CAP_PENDING);
    players_status.positions=1;step();CHECK(material_row().state==KILN_CAP_AVAILABLE);
    // A client hosting the world observes as a dedicated server does: the same server world, readers and counts.
    side=KILN_SIDE_CLIENT;session.state=KILN_SESSION_HOST;kiln_tools_material_start(true);step();
    CHECK(material_row().state==KILN_CAP_AVAILABLE&&ok(1)&&row(out,dirt).backpack==15&&row(out,dirt).magic_chests==23);
    CHECK(ok(2)&&row(out,dirt).backpack==3&&row(out,dirt).magic_chests==0);
    // Joined client: no server world of its own, so the wrong side even with everything else in place.
    session.state=KILN_SESSION_REMOTE;kiln_tools_material_client(false);CHECK(unavailable(1)&&material_row().state==KILN_CAP_UNAVAILABLE&&material_row().reason==KILN_CAP_REASON_WRONG_SIDE);
    kiln_tools_material_client(true);CHECK(material_row().state==KILN_CAP_PENDING); // STOPPING still shows REMOTE
    side=KILN_SIDE_SERVER;session.state=KILN_SESSION_DEDICATED;report_caps();CHECK(material_row().state==KILN_CAP_AVAILABLE);

    // The same tool and items defined again with other cells and rates: until the next Pre there is no snapshot for it
    // (the publication was read against the old family set); then the same counts, a new revision, the new rows.
    out=snapshot_buffer();CHECK(kiln_tools_material_snapshot(1,family.tool,&out)==KILN_OK);
    const auto revision_old=out.revision;
    CHECK(kiln_tools_remove_family(7,handle)==KILN_OK);
    auto redefined=definition();
    static KilnToolPoolMaterial other_cells[]={{fake::dirt,10,32,0},{fake::stone,11,8,0}};
    redefined.materials=other_cells;
    CHECK(kiln_tools_define_family(7,&redefined,&handle)==KILN_OK);
    CHECK(unavailable(1)&&unavailable(2));
    step();CHECK(ok(1)&&out.revision>revision_old&&row(out,dirt).terrain_material==10&&row(out,dirt).voxels_per_item==32);
    CHECK(row(out,dirt).backpack==15&&row(out,dirt).magic_chests==23&&out.selected_item==dirt&&out.selected_material==10);

    // The family goes: its tool is no longer one, and without any family nothing is read.
    CHECK(kiln_tools_remove_family(7,handle)==KILN_OK);
    out=snapshot_buffer();CHECK(kiln_tools_material_snapshot(1,family.tool,&out)==KILN_ERR_NOT_FOUND&&cleared(out));
    item_reads.clear();step();step();step();step();CHECK(item_reads.empty());
    CHECK(kiln_tools_define_family(7,&redefined,&handle)==KILN_OK);step();CHECK(ok(1));
    // Unload: stop clears every publication and the row says so; ticks after it read nothing.
    kiln_tools_material_stop();CHECK(unavailable(1));report_caps();
    CHECK(material_row().state==KILN_CAP_UNAVAILABLE&&material_row().text.find("stopped")!=std::string::npos);
    item_reads.clear();step();step();step();step();CHECK(item_reads.empty()&&unavailable(1));
    std::cout<<"material runtime: "<<checks<<" checks passed\n";
    return 0;
}
