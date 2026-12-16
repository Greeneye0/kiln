// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.build's engine side of the terrain action: break_box, noted per mod)
#include "internal.h"
#include "block_runtime.h"
#include "block_ops.h"
#include "game_functions/build.g.h"
#include "game_functions/tools.g.h"
#include "services/kiln_caps.h"
#include <map>
#include <limits>
#include "terrain_damage.h"
#include "services/kiln_settings.h"
#include "services/kiln_items.h"
#include "drop_fields.h"

namespace kb {
namespace {
int64_t hardness_offset=-1,health_offset=-1;
bool metadata_on=false,provenance_on=false,provenance_faulted=false;
bool damage_on=false,damage_faulted=false,clock_valid=false;
int64_t now_ns=0;uint32_t clock_tick=0;uint64_t damage_session=0;
uintptr_t damage_world=0;
std::atomic<bool> g_block_tick_dirty{true};
std::atomic<bool> g_block_caps_dirty{true};
blocks::TerrainDamage terrain_damage;
const KilnSettingsApi* settings=nullptr;
DropLayouts loot_layout;
const KilnSpawnApi* loot_spawn=nullptr;
const KilnItemsApi* loot_items=nullptr;
bool drops_on=false;
std::string drops_why="drop dependencies have not been resolved";
std::map<KilnOwner,std::array<float,256>> loot_carry;
void resolve_drops() {
    if(!metadata_on){drops_on=false;drops_why="qualified per-material config lookups are missing";return;}
    if(!loot_layout.ok())loot_layout=drop_layouts(kiln::game_enum::types(g_api));
    if(!loot_spawn)loot_spawn=static_cast<const KilnSpawnApi*>(g_api->service(kstr(KILN_SPAWN_SERVICE),1));
    if(!loot_items)loot_items=static_cast<const KilnItemsApi*>(g_api->service(kstr(KILN_ITEMS_SERVICE),1));
    const bool spawn=loot_spawn && loot_spawn->header.size>=offsetof(KilnSpawnApi,spawn_item_ex)+sizeof(loot_spawn->spawn_item_ex) &&
        loot_spawn->spawn_item_ex && loot_spawn->capabilities && (loot_spawn->capabilities()&KILN_SPAWN_CAP_PICKUP_RARITY);
    const bool items=loot_items && loot_items->header.size>=offsetof(KilnItemsApi,item_info)+sizeof(loot_items->item_info) && loot_items->item_info;
    drops_on=metadata_on && loot_layout.ok() && spawn && items;
    drops_why=!metadata_on?"qualified per-material config lookups are missing":!loot_layout.ok()?loot_layout.why:
        !spawn?"kiln.spawn rarity-aware item pickups are unavailable":!items?"kiln.items catalog reads are unavailable":"";
}
struct Context {
    uintptr_t registry=0,editor=0,damage_store=0;
    KilnOwner owner=0;
    KilnStr origin_mod{};
    std::array<uint64_t,3> maximum{};
    std::map<std::array<int32_t,3>,std::pair<bool,std::array<KilnVoxel,512>>> baked;
};
int32_t provenance(void* p,const int32_t* c,KilnVoxel current) {
    auto& ctx=*static_cast<Context*>(p);
    if(provenance_faulted)return -1;
    std::array<int32_t,3> brick{};
    for(int a=0;a<3;++a)brick[a]=static_cast<int32_t>(std::floor(c[a]/8.0));
    auto it=ctx.baked.find(brick);
    if(it==ctx.baked.end()) {
        std::pair<bool,std::array<KilnVoxel,512>> copy{};
        const int rc=block_base_brick(ctx.editor,brick.data(),copy.second.data(),g_owner);
        // -1 only for a fault or a failed release/unlock; a refused call that never ran is 0 (unknown), not latched
        if(rc<0) {
            block_base_fault();
            return -1;
        }
        copy.first=rc==1;it=ctx.baked.emplace(brick,copy).first;
    }
    if(!it->second.first)return -1;
    const size_t index=static_cast<size_t>(c[0]-brick[0]*8)+8*static_cast<size_t>(c[1]-brick[1]*8)+64*static_cast<size_t>(c[2]-brick[2]*8);
    const auto base=it->second.second[index];const auto m=KILN_VOXEL_MATERIAL(current),bm=KILN_VOXEL_MATERIAL(base);
    if(m>=128)return bm==m?1:0;
    return bm>0 && bm<128 && KILN_VOXEL_FILL(base)>0?1:0;
}

uint32_t session_reason(uint64_t* id=nullptr,uintptr_t* world=nullptr) {
    if(!g_api || !g_api->session) return KILN_BUILD_BLOCK_OFFLINE;
    KilnSessionInfo s{};s.size=sizeof s;
    if(g_api->session(&s)!=KILN_OK)return KILN_BUILD_BLOCK_OFFLINE;
    if(id)*id=s.sessions[KILN_WORLD_SERVER];
    if(world)*world=s.worlds[KILN_WORLD_SERVER];
    if(s.state==KILN_SESSION_REMOTE)return KILN_BUILD_BLOCK_WRONG_SIDE;
    if(!s.worlds[KILN_WORLD_SERVER] || !s.lifecycle || !world_running())return KILN_BUILD_BLOCK_NO_SESSION;
    return KILN_BUILD_BLOCK_NONE;
}
KilnResult read(void* p,const int32_t* o,const uint32_t* d,KilnVoxel* out,size_t count) {
    const auto& ctx=*static_cast<const Context*>(p);
    // The merged reader can report loaded air outside its horizontal grid (and solid below zero).
    // Those sentinels are not usable world cells: preserve the public Build.Grid bounds explicitly.
    for(int a=0;a<3;++a)
        if(o[a]<0 || static_cast<uint64_t>(o[a])+d[a]>ctx.maximum[a])return KILN_ERR_INVALID_ARGUMENT;
    return vox_read(o,d,out,count);
}
KilnResult write(void*,const KilnBuildWrite* q,KilnBuildResult* r) {
    return vox_write(q,r,KILN_GAMEPLAY_DENY_BUILD|KILN_GAMEPLAY_DENY_TERRAFORM);
}
bool metadata(void* p,uint8_t material,int32_t* h,int32_t* hp) {
    const auto* c=static_cast<const Context*>(p);
    return c->registry && block_config_read(material>=128,c->registry,
        material>=128?static_cast<uint8_t>(material-128):material,hardness_offset,health_offset,h,hp,g_owner);
}
bool drop_info(void* p,uint8_t material,uint32_t* item,int32_t* rate) {
    const auto& c=*static_cast<const Context*>(p);uint8_t guid[16]{};
    const auto& fields=material>=128?loot_layout.building:loot_layout.terrain;
    if(!block_drop_read(material>=128,c.registry,
        material>=128?static_cast<uint8_t>(material-128):material,fields,guid,rate,g_owner))return false;
    bool nonzero=false;for(auto b:guid)nonzero|=b!=0;
    *item=nonzero?fnv1a(std::string_view(reinterpret_cast<const char*>(guid),sizeof guid)):0;
    if(!*item || !*rate)return true;
    KilnItemInfo known{};known.size=sizeof known;
    return loot_items->item_info(*item,&known)==KILN_OK;
}
uint32_t spawn_drop(void* p,uint32_t item,uint32_t count,KilnVec3 at) {
    const auto& c=*static_cast<const Context*>(p);uint32_t made=0;
    while(count) {
        const auto n=std::min(count,65535u);KilnEntity entity=0;
        const auto rc=loot_spawn->spawn_item_ex(c.owner,item,n,at,0,0,KILN_SPAWN_NO_TRACK,kstr("build-drops"),c.origin_mod,&entity);
        if(rc!=KILN_OK || !entity){KB_W("block drops: item %u x%u failed (%d); verified cells stay removed",item,n,rc);break;}
        made+=n;count-=n;
    }
    return made;
}
bool damage_get(void* p,const int32_t* c,uint8_t material,uint8_t* out) {
    if(!clock_valid || damage_faulted)return false;
    if(material<128){*out=terrain_damage.get(now_ns,{c[0],c[1],c[2]},material);return true;}
    const auto& ctx=*static_cast<Context*>(p);
    if(!ctx.damage_store || !damage_on || c[0]<0 || c[1]<0 || c[2]<0)return false;
    if(block_damage_read(ctx.damage_store,c,out,g_owner))return true;
    damage_faulted=true;F.write=false;g_block_caps_dirty.store(true,std::memory_order_release);set_detail("building damage read faulted; restart required");return false;
}
uint32_t damage_add(void* p,const int32_t* c,uint8_t material,uint8_t amount,double expiry,uint8_t* out) {
    if(!clock_valid || damage_faulted)return KILN_BUILD_BLOCK_FAULTED;
    if(material<128) {
        bool full=false;
        if(terrain_damage.add(now_ns,{c[0],c[1],c[2]},material,amount,expiry,*out,&full))return KILN_BUILD_BLOCK_NONE;
        return full?KILN_BUILD_BLOCK_DAMAGE_MAP_FULL:KILN_BUILD_BLOCK_FAULTED;
    }
    const auto& ctx=*static_cast<Context*>(p);
    if(!ctx.damage_store || !damage_on || c[0]<0 || c[1]<0 || c[2]<0)return KILN_BUILD_BLOCK_FAULTED;
    if(block_damage_apply(ctx.damage_store,now_ns,clock_tick,c,amount,out,g_owner))return KILN_BUILD_BLOCK_NONE;
    damage_faulted=true;F.write=false;g_block_caps_dirty.store(true,std::memory_order_release);set_detail("building damage mutation faulted; restart required");return KILN_BUILD_BLOCK_FAULTED;
}
KilnResult prepare(blocks::Source& src,Context& c,uint32_t& why) {
    if(!tick_thread()){why=KILN_BUILD_BLOCK_WRONG_THREAD;return KILN_ERR_WRONG_THREAD;}
    if(provenance_faulted || damage_faulted){why=KILN_BUILD_BLOCK_FAULTED;return KILN_ERR_UNAVAILABLE;}
    if((why=session_reason())!=KILN_BUILD_BLOCK_NONE)return KILN_ERR_UNAVAILABLE;
    if(!F.read){why=KILN_BUILD_BLOCK_SYMBOL_MISSING;return KILN_ERR_UNAVAILABLE;}
    const auto* v=vox();if(!v){why=KILN_BUILD_BLOCK_NO_SESSION;return KILN_ERR_UNAVAILABLE;}
    src.context=&c;src.cell_size=v->cell;std::memcpy(src.origin,v->origin,sizeof src.origin);
    c.maximum={static_cast<uint64_t>(v->tile[0])*v->tiles[0],8192,static_cast<uint64_t>(v->tile[1])*v->tiles[1]};
    std::copy(c.maximum.begin(),c.maximum.end(),src.maximum);
    src.read=&read;src.write=F.write?&write:nullptr;
    if(metadata_on) {
        c.registry=g_api->singleton(server_world(),kstr("TerraformingEfficiencyRegistry"));
        if(c.registry)src.metadata=&metadata;
    }
    if(drops_on && c.registry && c.owner){src.drop_info=&drop_info;src.drop=&spawn_drop;src.drop_carry=loot_carry[c.owner].data();}
    if(provenance_on){c.editor=v->voxels;src.provenance=&provenance;}
    if(damage_on && clock_valid) {
        c.damage_store=g_api->singleton(server_world(),kstr("ServerVoxelDamageSystem"));
        src.damage_get=&damage_get;
        src.damage_forget=[](void*,const int32_t* cell,uint8_t material){if(material<128)terrain_damage.forget({cell[0],cell[1],cell[2]});};
        if(c.damage_store && settings) {
            uint32_t index=0;KilnSettingValue value{};
            if(settings->find(kstr("miningDamageFactor"),&index)==KILN_OK && settings->get(index,&value)==KILN_OK &&
               value.kind==KILN_SETTING_FLOAT && std::isfinite(value.number) && value.number>0 && value.number<=100) {
                src.mining_factor=value.number;src.damage_add=&damage_add;
            }
        }
    }
    return KILN_OK;
}
template<class T> KilnResult refused(T* out,KilnResult rc,uint32_t why) {
    const uint32_t size=out->size;*out={};out->size=size;out->refusal=why;return rc;
}
struct CapReport {bool valid=false;uint32_t state=0,reason=0;std::string text;};
std::array<CapReport,8> cap_reports{};
const KilnCapsApi* reported_caps=nullptr;
KilnOwner reported_owner=0;
uint64_t reported_session=0;uintptr_t reported_world=0;
void report(const KilnCapsApi* caps,size_t index,const char* name,bool qualified,const char* missing,bool session,
            uint32_t session_why,bool new_session) {
    uint32_t reason=(provenance_faulted || damage_faulted)?uint32_t(KILN_CAP_REASON_FAULTED):
                    qualified?(session?session_why:0):uint32_t(KILN_BUILD_BLOCK_SYMBOL_MISSING);
    uint32_t state=reason==KILN_BUILD_BLOCK_NO_SESSION?KILN_CAP_PENDING:reason?KILN_CAP_UNAVAILABLE:KILN_CAP_AVAILABLE;
    const char* text=(provenance_faulted || damage_faulted)?"block engine state faulted; restart required; further world edits refused":!qualified?missing:reason==KILN_BUILD_BLOCK_WRONG_SIDE?"server authority only; ask the host or dedicated server":
        reason==KILN_BUILD_BLOCK_OFFLINE?"no game session provider in this process":
        reason==KILN_BUILD_BLOCK_NO_SESSION?"waiting for the running server world":"server tick only; loaded voxel cells";
    auto& old=cap_reports[index];
    if(old.valid && !(session && new_session) && old.state==state && old.reason==reason && old.text==text)return;
    // A rejected report was not delivered: retry it next tick, even if its desired state has not changed.
    old.valid=false;
    if(caps->report(g_owner,kstr(name),state,reason,kstr(text))==KILN_OK)old={true,state,reason,text};
}
}
void block_mark_tick_dirty() { g_block_tick_dirty.store(true, std::memory_order_release); }
void block_world_closed() {
    terrain_damage.clear();loot_carry.clear();damage_session=0;damage_world=0;clock_valid=false;
    g_block_tick_dirty.store(true,std::memory_order_release);
    g_block_caps_dirty.store(true,std::memory_order_release);
    // Fault latches are process-wide: another hosted world cannot prove interrupted engine locks recovered.
}
void block_tick(const KilnTickInfo* tick) {
    clock_valid=false;
    if(!tick || tick->clock_period<=0 || tick->clock==UINT32_MAX ||
       tick->clock>static_cast<uint64_t>((INT64_MAX-20000000000LL)/tick->clock_period))return;
    const uintptr_t sw=server_world();
    if(!sw) {
        if(damage_world || damage_session || !loot_carry.empty() || !terrain_damage.empty())block_world_closed();
        return;
    }
    const bool has_state=!loot_carry.empty() || !terrain_damage.empty();
    if(has_state || g_block_tick_dirty.load(std::memory_order_acquire) || sw!=damage_world || !damage_session) {
        KilnSessionInfo s{};s.size=sizeof s;
        if(!g_api->session || g_api->session(&s)!=KILN_OK || !s.worlds[KILN_WORLD_SERVER] || !s.sessions[KILN_WORLD_SERVER]) {
            block_world_closed();return;
        }
        if(damage_session!=s.sessions[KILN_WORLD_SERVER] || damage_world!=s.worlds[KILN_WORLD_SERVER]){terrain_damage.clear();loot_carry.clear();}
        damage_session=s.sessions[KILN_WORLD_SERVER];damage_world=s.worlds[KILN_WORLD_SERVER];
        if(s.lifecycle)g_block_tick_dirty.store(false,std::memory_order_release);
    }
    now_ns=tick->clock_period*static_cast<int64_t>(tick->clock);clock_tick=tick->clock;clock_valid=true;
}
void block_ready() {
    namespace gf=kiln::gate::functions;
    cap_reports={};
    auto constant=[&](const char* n,int64_t& v){return g_api->constant(kstr(n),&v)==KILN_OK;};
    metadata_on=g_api->feature(kstr("build.block_metadata")) && gf::build::buildingConfigFind::is_resolved() &&
        gf::tools::terrainConfigLookup::is_resolved() && constant("build/block_config.hardness",hardness_offset) &&
        constant("build/block_config.health",health_offset) && hardness_offset==0x14 && health_offset==0x1c;
    provenance_on=g_api->feature(kstr("build.block_provenance")) && gf::build::baseColumnAcquire::is_resolved() &&
        gf::build::baseColumnSeekBrick::is_resolved() && gf::build::baseBrickDecode::is_resolved() &&
        gf::build::baseColumnRelease::is_resolved();
    for(const auto& entry:std::initializer_list<std::pair<const char*,int64_t>>{
        {"handle_size",0xa0},{"ready",0x90},{"data",0x20},{"loader",0x10},{"id",0x18},{"lock",0},{"lock_mode",8},
        {"seek",0x30},{"uniform",0x80},{"material",0x68},{"fill",0x70},{"compressed",0x50},{"end",0x60},{"size",0x88},{"decode_count",512}}) {
        int64_t actual=-1;std::string name="build/base_column.";name+=entry.first;
        provenance_on=constant(name.c_str(),actual) && actual==entry.second && provenance_on;
    }
    damage_on=g_api->feature(kstr("build.block_damage")) && gf::build::voxelDamageGet::is_resolved() &&
        gf::build::voxelDamageAdd::is_resolved();
    resolve_drops();
    settings=static_cast<const KilnSettingsApi*>(g_api->service(kstr(KILN_SETTINGS_SERVICE),1));
    if(!settings || settings->header.size<offsetof(KilnSettingsApi,get)+sizeof(void*) || !settings->get || !settings->find)settings=nullptr;
    // Mark session rows before mods load, including when their engine prerequisites are missing.
    const auto* caps=static_cast<const KilnCapsApi*>(g_api->service(kstr(KILN_CAPS_SERVICE),1));
    if(caps && caps->header.size>=offsetof(KilnCapsApi,report)+sizeof(void*) && caps->report)
        for(const char* name:{"build.block_info","build.find_wall","build.break_building","build.break_damage"})
            caps->report(g_owner,kstr(name),KILN_CAP_PENDING,KILN_CAP_REASON_SESSION,kstr("waiting for the server world"));
    block_caps();
}
void block_caps() {
    if(!g_api || !g_api->service)return;
    resolve_drops();
    const auto* caps=static_cast<const KilnCapsApi*>(g_api->service(kstr(KILN_CAPS_SERVICE),1));
    if(caps!=reported_caps || g_owner!=reported_owner){cap_reports={};reported_caps=caps;reported_owner=g_owner;}
    if(!caps || caps->header.size<offsetof(KilnCapsApi,report)+sizeof(void*) || !caps->report)return;
    uint64_t id=0;uintptr_t world=0;const auto why=session_reason(&id,&world);
    const bool changed=id!=reported_session || world!=reported_world;
    reported_session=id;reported_world=world;
    auto row=[&](size_t index,const char* name,bool qualified,const char* missing,bool session){
        report(caps,index,name,qualified,missing,session,why,changed);
    };
    row(0,"build.block_info",F.read,"build.read is unavailable",true);
    row(1,"build.find_wall",F.read,"build.read is unavailable",true);
    row(2,"build.block_metadata",metadata_on,"qualified building/terrain material lookup or layout missing",false);
    row(3,"build.block_provenance",provenance_on,"qualified baked-world cell reader missing",false);
    row(4,"build.break_building",F.read && F.write && metadata_on,"qualified building metadata or writer missing",true);
    row(5,"build.break_damage",damage_on && settings,"qualified damage/crack-state writer or kiln.settings missing",true);
    row(6,"build.break_drops",drops_on,drops_why.c_str(),drops_on);
    row(7,"build.break_terrain",F.read && F.write && metadata_on && provenance_on,"qualified provenance, metadata or guarded writer missing",false);
}
bool block_caps_settled() {
    if(!reported_caps || !reported_world || !reported_session)return false;
    for(const auto& r:cap_reports)
        if(!r.valid || r.state==KILN_CAP_PENDING)return false;
    return true;
}
bool block_consume_caps_dirty() {
    return g_block_caps_dirty.load(std::memory_order_acquire) &&
           g_block_caps_dirty.exchange(false,std::memory_order_acq_rel);
}
KilnResult KILN_CALL block_at(KilnVec3 p,KilnBuildBlockInfo* out) {
    if(!out || out->size<sizeof *out)return KILN_ERR_INVALID_ARGUMENT;
    try {
        blocks::Source src;Context c;uint32_t why=0;auto rc=prepare(src,c,why);
        return rc==KILN_OK?blocks::block_at(src,p,out):refused(out,rc,why);
    }catch(...){return refused(out,KILN_ERR_INTERNAL,KILN_BUILD_BLOCK_FAULTED);}
}
KilnResult KILN_CALL find_wall(KilnVec3 from,KilnVec3 to,uint32_t flags,KilnBuildBlockInfo* out) {
    if(!out || out->size<sizeof *out)return KILN_ERR_INVALID_ARGUMENT;
    try {
        blocks::Source src;Context c;uint32_t why=0;auto rc=prepare(src,c,why);
        return rc==KILN_OK?blocks::find_wall(src,from,to,flags,out):refused(out,rc,why);
    }catch(...){return refused(out,KILN_ERR_INTERNAL,KILN_BUILD_BLOCK_FAULTED);}
}
KilnResult KILN_CALL break_box(const KilnBuildBreak* q,KilnBuildBreakResult* out) {
    return break_box_owned(g_owner,q,out);
}
KilnResult break_box_owned(KilnOwner owner,const KilnBuildBreak* q,KilnBuildBreakResult* out) {
    if(!out || out->size<sizeof *out)return KILN_ERR_INVALID_ARGUMENT;
    if(!tick_thread())return refused(out,KILN_ERR_WRONG_THREAD,KILN_BUILD_BLOCK_WRONG_THREAD);
    try {
        blocks::Source src;Context c;uint32_t why=0;
        c.owner=owner?owner:g_owner;
        if(q && q->size>=sizeof *q){
            c.origin_mod=q->origin_mod;
            if(q->flags&KILN_BUILD_BREAK_DROPS)resolve_drops();
        }
        auto rc=prepare(src,c,why);
        return rc==KILN_OK?blocks::break_box(src,q,out):refused(out,rc,why);
    }catch(...){
        // Allocation/readback may throw after a writer committed. Never assert that an exception rolled it back.
        auto rc=refused(out,KILN_ERR_INTERNAL,KILN_BUILD_BLOCK_FAULTED);
        out->flags=KILN_BUILD_BREAK_R_MAY_HAVE_CHANGED;return rc;
    }
}
bool block_base_available() { return provenance_on && !provenance_faulted; }
void block_base_fault() {
    provenance_faulted=true;F.write=false;
    g_block_caps_dirty.store(true,std::memory_order_release);
    set_detail("baked-world read faulted; restart required before further world edits");
}
} // namespace kb
