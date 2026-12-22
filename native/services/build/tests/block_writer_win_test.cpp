// SPDX-License-Identifier: MIT
// Run the existing exact writer and shape entry point over a small, readable fake world.
#include "../internal.h"
#include "../voxel_tasks.h"
#include "../block_runtime.h"
#include "game_functions/build.g.h"
#include "services/game_functions_core.h"
#include "services/kiln_caps.h"
#include <map>
#include <cstdio>
#include <cstdarg>
namespace {
KilnVoxel cells[16*16*16]{};
uint64_t grid_data[7]{},wrapper[2]{},base_list[2]{};
uint8_t editor[1024]{};
bool readable_bases=true,on_tick=true,ready_ok=true,deny_later_zone=false;int commits=0,fail_commit=0,unavailable_after_commit=-1,unavailable_x=-1;KilnEntity seen_actor=0;
uint32_t session_state=KILN_SESSION_HOST;bool session_live=true;
uint64_t session_id=1;
int cap_lookups=0,cap_reports=0;bool fail_report=false;
std::map<std::string,std::pair<uint32_t,uint32_t>> cap_rows;
KilnResult KILN_CALL cap_report(KilnOwner,KilnStr name,uint32_t state,uint32_t reason,KilnStr){
    ++cap_reports;if(fail_report){fail_report=false;return KILN_ERR_UNAVAILABLE;}
    cap_rows[std::string(kb::sv(name))]={state,reason};return KILN_OK;
}
const void* KILN_CALL service(KilnStr name,uint32_t){
    ++cap_lookups;static KilnCapsApi caps{};caps.header.size=sizeof caps;caps.report=&cap_report;
    return kb::sv(name)==KILN_CAPS_SERVICE?&caps:nullptr;
}
size_t at(int x,int y,int z){return static_cast<size_t>((z*16+y)*16+x);}
uintptr_t KILN_CALL singleton(uintptr_t,KilnStr name){
    return kb::sv(name)=="ecs::VoxelGrid"?reinterpret_cast<uintptr_t>(grid_data):reinterpret_cast<uintptr_t>(base_list);
}
KilnResult KILN_CALL session(KilnSessionInfo* s){s->state=session_state;s->lifecycle=session_live?1:0;s->worlds[KILN_WORLD_SERVER]=123;s->sessions[KILN_WORLD_SERVER]=session_id;return KILN_OK;}
bool KILN_CALL zone_check(KilnEntity actor,KilnVec3 p,uint32_t,uint32_t* zone){
    seen_actor=actor;
    if(!deny_later_zone || p.x<4) return false;
    *zone=17;return true;
}
// one box protection zone, answered as kiln.gameplay does: a point, and a sphere ("denied anywhere in it")
KilnVec3 box_lo{},box_hi{};
double box_distance2(KilnVec3 p){
    const auto out=[](double v,double lo,double hi){return v<lo?lo-v:v>hi?v-hi:0.0;};
    const double x=out(p.x,box_lo.x,box_hi.x),y=out(p.y,box_lo.y,box_hi.y),z=out(p.z,box_lo.z,box_hi.z);
    return x*x+y*y+z*z;
}
bool KILN_CALL box_point(KilnEntity,KilnVec3 p,uint32_t,uint32_t* zone){if(box_distance2(p)>0)return false;*zone=23;return true;}
bool KILN_CALL box_sphere(KilnEntity,KilnVec3 c,double r,uint32_t,uint32_t* zone){if(box_distance2(c)>r*r)return false;*zone=23;return true;}
void native_write(uintptr_t,void* p,const uint32_t* d,const int32_t* o){
    ++commits;const auto* span=static_cast<kb::CellSpan*>(p);size_t j=0;
    for(uint32_t z=0;z<d[2];++z)for(uint32_t y=0;y<d[1];++y)for(uint32_t x=0;x<d[0];++x)
        cells[at(o[0]+x,o[1]+y,o[2]+z)]=span->data[j++];
}
}
namespace kb {
const KilnApi* g_api=nullptr;const KilnGameplayApi* g_gameplay=nullptr;
Features F;Layout L;Fns fn;Stats S;std::string detail;KilnOwner g_owner=1;
uintptr_t server_world(){return 123;}
bool tick_thread(){return on_tick;}
bool world_running(){return true;}
void logf(int,const char*,...){}
uint32_t fnv1a(std::string_view s,uint32_t h){for(unsigned char c:s)h=(h^c)*0x01000193u;return h;}
void set_detail(const char* format,...){char b[256];va_list args;va_start(args,format);std::vsnprintf(b,sizeof b,format,args);va_end(args);detail=b;}
void detail_copy(char* out,size_t n){std::snprintf(out,n,"%s",detail.c_str());}
bool seh_copy(void* dst,const void* src,size_t n){if(src==base_list && !readable_bases)return false;std::memcpy(dst,src,n);return true;}
bool regions_lifecycle_safe(){return true;}
int keeps=0,kept_before=0;
void regions_keep(const int32_t*,const uint32_t*){++keeps;}
KilnResult transient_kept_before(const int32_t*,const uint32_t*,const uint8_t*){++kept_before;return KILN_OK;}
KilnResult transient_note_before(const int32_t*,const uint32_t*,const KilnVoxel*,const KilnVoxel*,const uint8_t*){return KILN_OK;}
int kept_failed_blocks=-1;
void transient_write_failed(const std::vector<std::array<int32_t,3>>& rest){kept_failed_blocks=static_cast<int>(rest.size());}
// write_blocks (since 0.2.0-dev.32.18): its once-a-call forms
int note_blocks=0,kept_blocks_calls=0,block_keeps=0;size_t block_keep_count=0;
KilnResult transient_note_before_blocks(const std::vector<std::array<int32_t,3>>&,const KilnVoxel*,const KilnVoxel*,const uint8_t*){++note_blocks;return KILN_OK;}
KilnResult transient_kept_before_blocks(const std::vector<std::array<int32_t,3>>&,const uint8_t*){++kept_blocks_calls;return KILN_OK;}
void regions_keep_blocks(const std::vector<std::array<int32_t,3>>& origins,uint32_t){++block_keeps;block_keep_count+=origins.size();}
namespace tasks {Grid& grid(){static Grid instance;return instance;}void Grid::clear(){}}
}
int main(){
    int total=0,failed=0;auto check=[&](bool ok,const char* name){++total;if(!ok){++failed;std::printf("FAIL %s\n",name);}};
    KilnApi api{};api.singleton=&singleton;api.session=&session;kb::g_api=&api;
    KilnGameplayApi gameplay{};gameplay.header.size=sizeof gameplay;gameplay.zone_denies=&zone_check;kb::g_gameplay=&gameplay;
    kb::F.read=kb::F.write=kb::F.persist=kb::F.zones=true;
    kb::L.grid_iface=0;kb::L.wrapper_world=8;kb::L.world_init=0x14;kb::L.world_origin=0x30;
    kb::L.world_levels=0x40;kb::L.world_store=0x220;kb::L.level=6;kb::L.base_size=32;kb::L.bzs_bases=0;
    uint32_t initialized=1,level[4]={256,256,1,1};uintptr_t store=123;
    std::memcpy(editor+0x14,&initialized,4);std::memcpy(editor+0x40+6*40,level,sizeof level);std::memcpy(editor+0x220,&store,sizeof store);
    wrapper[1]=reinterpret_cast<uintptr_t>(editor);grid_data[0]=reinterpret_cast<uintptr_t>(wrapper);
    grid_data[1]=kb::fn.grid_read=123;grid_data[3]=kb::fn.grid_ready=456;
    namespace gf=kiln::gate::functions;
    kiln::gate::GameFunctionsEnv env{};
    env.side=KILN_SIDE_SERVER;
    env.resolve_symbol=[](void*,std::string_view,uintptr_t* out)->bool{*out=0x1000;return true;};
    kiln::gate::GameFunctionsCore gf_core(env);
    const auto* gft=gf_core.table();
    gf::bind(gft);
    auto f_read=gf::build::voxelGridRead::set_fake(gft,[](void* reqp,void*)->bool{
        auto* r=static_cast<kb::ReadRequest*>(reqp);size_t j=0;
        for(uint32_t z=0;z<r->dims[2];++z)for(uint32_t y=0;y<r->dims[1];++y)for(uint32_t x=0;x<r->dims[0];++x)
            r->data[j++]=r->origin[0]<0 || r->origin[1]<0 || r->origin[2]<0 ||
                r->origin[0]+x>=16 || r->origin[1]+y>=16 || r->origin[2]+z>=16?0:
                cells[at(r->origin[0]+x,r->origin[1]+y,r->origin[2]+z)];
        return ready_ok && commits!=unavailable_after_commit && r->origin[0]!=unavailable_x;
    });
    auto f_ready=gf::build::voxelGridReady::set_fake(gft,[](void*,void*)->bool{return ready_ok;});
    auto f_write=gf::build::voxelWrite::set_fake(gft,[](void* w,void* s,const void* d,const void* o)->KilnResult{
        if(fail_commit>0 && --fail_commit==0)return KILN_GF_ERR_FAULTED;
        native_write(reinterpret_cast<uintptr_t>(w),s,static_cast<const uint32_t*>(d),static_cast<const int32_t*>(o));
        return KILN_OK;
    });
    KilnBuildWrite w{};w.size=sizeof w;w.origin[0]=w.origin[1]=w.origin[2]=4;w.dims[0]=w.dims[1]=w.dims[2]=1;
    KilnVoxel value=KILN_VOXEL_MAKE(2,255);w.cells=&value;w.actor=42;w.flags=KILN_BUILD_F_RESPECT_ZONES;
    KilnBuildResult r{};r.size=sizeof r;
    check(kb::vox_write(&w,&r,KILN_GAMEPLAY_DENY_BUILD)==KILN_OK && r.cells_changed==1 && (r.flags&KILN_BUILD_R_VERIFIED),"existing Write succeeds with readable protection data");
    check(seen_actor==42,"existing writer forwards the requested actor to zone protection");
    KilnBuildShape shape{};shape.size=sizeof shape;shape.flags=KILN_BUILD_F_RESPECT_ZONES;shape.actor=42;
    shape.op=KILN_BUILD_OP_DIG;shape.shape=KILN_BUILD_SHAPE_SPHERE;shape.center={2.25,2.25,2.25};shape.half={.5,.5,.5};
    check(kb::shape_run(&shape,&r)==KILN_OK && cells[at(4,4,4)]==0 && r.cells_changed>0,"existing Dig succeeds with readable protection data");
    shape.op=KILN_BUILD_OP_ADD;shape.shape=KILN_BUILD_SHAPE_BOX;shape.material=2;
    check(kb::shape_run(&shape,&r)==KILN_OK && cells[at(4,4,4)]!=0 && r.cells_changed>0,"existing box shape succeeds with readable protection data");
    readable_bases=false;value=KILN_VOXEL_MAKE(3,255);const int before=commits;
    check(kb::vox_write(&w,&r,KILN_GAMEPLAY_DENY_BUILD)==KILN_ERR_REVOKED && (r.flags&KILN_BUILD_R_BASE) && commits==before && kb::detail.find("base mapping")!=std::string::npos,"unreadable base data refuses before an existing writer commits with a distinct diagnostic");
    w.flags=KILN_BUILD_F_IN_BASES;kb::g_gameplay=nullptr;
    check(kb::vox_write(&w,&r,KILN_GAMEPLAY_DENY_BUILD)==KILN_OK && cells[at(4,4,4)]==value,"explicit IN_BASES and RespectZones=false still bypass those optional protections");
    value=KILN_VOXEL_MAKE(4,255);w.flags|=KILN_BUILD_F_RESPECT_ZONES;
    check(kb::vox_write(&w,&r,KILN_GAMEPLAY_DENY_BUILD)==KILN_ERR_REVOKED && (r.flags&KILN_BUILD_R_ZONE) && kb::detail.find("zone checks unavailable")!=std::string::npos,"missing requested zone check refuses with a distinct diagnostic");
    // KILN_BUILD_F_GAME_SAVE: the game's own rule (saved inside base build zones only), as ShroudForge's writes are: no Kiln
    // save region, and so no need of the save-region hook; journaled transient cells it sets are still taken out
    w.flags=KILN_BUILD_F_IN_BASES|KILN_BUILD_F_GAME_SAVE;value=KILN_VOXEL_MAKE(5,255);kb::keeps=kb::kept_before=0;
    check(kb::vox_write(&w,&r,KILN_GAMEPLAY_DENY_BUILD)==KILN_OK && cells[at(4,4,4)]==value && (r.flags&KILN_BUILD_R_CHANGED) &&
          !(r.flags&KILN_BUILD_R_KEPT) && kb::keeps==0 && kb::kept_before==1,"GAME_SAVE writes without a Kiln save region");
    kb::F.persist=false;value=KILN_VOXEL_MAKE(6,255);
    check(kb::vox_write(&w,&r,KILN_GAMEPLAY_DENY_BUILD)==KILN_OK && cells[at(4,4,4)]==value && kb::keeps==0,"GAME_SAVE needs no save-region hook");
    w.flags=KILN_BUILD_F_IN_BASES;value=KILN_VOXEL_MAKE(7,255);
    check(kb::vox_write(&w,&r,KILN_GAMEPLAY_DENY_BUILD)==KILN_ERR_UNAVAILABLE && cells[at(4,4,4)]==KILN_VOXEL_MAKE(6,255),"a kept write still needs the save-region hook");
    kb::F.persist=true;w.flags=KILN_BUILD_F_IN_BASES|KILN_BUILD_F_GAME_SAVE|KILN_BUILD_F_TRANSIENT;
    check(kb::vox_write(&w,&r,KILN_GAMEPLAY_DENY_BUILD)==KILN_ERR_INVALID_ARGUMENT && cells[at(4,4,4)]==KILN_VOXEL_MAKE(6,255),"GAME_SAVE with TRANSIENT is refused");
    w.flags=KILN_BUILD_F_IN_BASES;value=KILN_VOXEL_MAKE(8,255);kb::keeps=0;
    check(kb::vox_write(&w,&r,KILN_GAMEPLAY_DENY_BUILD)==KILN_OK && (r.flags&KILN_BUILD_R_KEPT) && kb::keeps==1,"without GAME_SAVE the write is kept as before");
    // write_blocks (since 0.2.0-dev.32.18): prepared whole blocks in one call. Three blocks: 0 at (0,8,8), 1 at (8,8,8),
    // 2 at (0,8,0); nothing above y 8 was written before.
    {
        readable_bases=true;
        constexpr size_t B=512;
        std::vector<int32_t> org{0,8,8, 8,8,8, 0,8,0};
        std::vector<KilnVoxel> nv(3*B,0),ex(3*B,0),bef(3*B,0xFFFF),aft(3*B,0xFFFF);
        std::vector<uint8_t> md(3*B,KILN_BUILD_CELL_LEAVE);
        const KilnVoxel a=KILN_VOXEL_MAKE(9,255),b=KILN_VOXEL_MAKE(10,255),c=KILN_VOXEL_MAKE(11,255);
        cells[at(8,8,8)]=c;                                // since "read": the world holds c where the caller expects 0
        md[0]=KILN_BUILD_CELL_WRITE;nv[0]=a;               // block 0 (0,0,0) = world (0,8,8)
        md[B]=KILN_BUILD_CELL_EXPECT;nv[B]=b;              // block 1 (0,0,0) = world (8,8,8): holds c, not 0: kept
        md[B+1]=KILN_BUILD_CELL_EXPECT;nv[B+1]=b;          // block 1 (1,0,0) = world (9,8,8): holds the expected 0: written
        cells[at(10,8,8)]=b;                              // mismatch, but already the requested value
        md[B+2]=KILN_BUILD_CELL_EXPECT;nv[B+2]=b;
        md[2*B+5]=KILN_BUILD_CELL_WRITE;nv[2*B+5]=0;       // block 2 (5,0,0) = world (5,8,0): already 0
        KilnBuildBlockWrite bw{};bw.size=sizeof bw;bw.flags=KILN_BUILD_F_IN_BASES;bw.edge=8;bw.count=3;bw.origins=org.data();
        bw.cells=nv.data();bw.modes=md.data();bw.expected=ex.data();bw.before=bef.data();bw.after=aft.data();
        KilnBuildBlockResult br{};br.size=sizeof br;
        const int c0=commits;
        check(kb::vox_write_blocks(&bw,&br,KILN_GAMEPLAY_DENY_BUILD)==KILN_OK && br.done==3 && br.at==3 && br.blocks_written==2 &&
              commits==c0+2 && br.cells_changed==2 && br.cells_kept==1 && (br.flags&KILN_BUILD_R_VERIFIED) &&
              (br.flags&KILN_BUILD_R_CHANGED) && (br.flags&KILN_BUILD_R_KEPT),
              "write_blocks commits each changed block once and leaves a cell that changed since it was read");
        check(cells[at(0,8,8)]==a && cells[at(9,8,8)]==b && cells[at(8,8,8)]==c,"write_blocks sets the cells and keeps the later change");
        check(kb::block_keeps==1 && kb::block_keep_count==2 && kb::kept_blocks_calls==1 && kb::note_blocks==0,
              "write_blocks keeps save regions and tells the transient journal once for the call");
        check(bef[0]==0 && aft[0]==a && bef[B]==c && aft[B]==c && bef[B+1]==0 && aft[B+1]==b && bef[2*B+5]==0 && aft[2*B+5]==0,
              "write_blocks reports every done block as read before and read back after");
        bw.flags=KILN_BUILD_F_IN_BASES|KILN_BUILD_F_GAME_SAVE;nv[0]=b;
        check(kb::vox_write_blocks(&bw,&br,KILN_GAMEPLAY_DENY_BUILD)==KILN_OK && cells[at(0,8,8)]==b && !(br.flags&KILN_BUILD_R_KEPT) &&
              kb::block_keeps==1,"write_blocks with GAME_SAVE keeps no save region");
        bw.flags=KILN_BUILD_F_IN_BASES|KILN_BUILD_F_TRANSIENT;nv[0]=a;
        check(kb::vox_write_blocks(&bw,&br,KILN_GAMEPLAY_DENY_BUILD)==KILN_OK && cells[at(0,8,8)]==a && kb::note_blocks==1 &&
              !(br.flags&KILN_BUILD_R_KEPT),"write_blocks with TRANSIENT notes its blocks in the transient journal first");
        bw.flags=KILN_BUILD_F_IN_BASES;
        auto invalid=[&](const char* name){check(kb::vox_write_blocks(&bw,&br,KILN_GAMEPLAY_DENY_BUILD)==KILN_ERR_INVALID_ARGUMENT,name);};
        bw.edge=4;invalid("write_blocks refuses an edge that is not the grid's block");bw.edge=8;
        org[0]=4;invalid("write_blocks refuses an origin off the block grid");
        org[0]=8;invalid("write_blocks refuses a block given twice");org[0]=0;
        md[7]=3;invalid("write_blocks refuses an unknown cell mode");md[7]=KILN_BUILD_CELL_LEAVE;
        bw.expected=nullptr;invalid("write_blocks needs the expected values of EXPECT cells");bw.expected=ex.data();
        bw.flags|=KILN_BUILD_F_DRY_RUN;invalid("write_blocks takes no dry run");bw.flags=KILN_BUILD_F_IN_BASES;
        bw.flags|=KILN_BUILD_F_TRANSIENT|KILN_BUILD_F_UNLOADED;invalid("write_blocks refuses TRANSIENT with UNLOADED");bw.flags=KILN_BUILD_F_IN_BASES;
        // policy refuses the whole call before any commit
        nv[0]=c;const int c1=commits;readable_bases=false;bw.flags=0;
        check(kb::vox_write_blocks(&bw,&br,KILN_GAMEPLAY_DENY_BUILD)==KILN_ERR_REVOKED && (br.flags&KILN_BUILD_R_BASE) && br.at==0 &&
              br.done==0 && br.cells_changed==0 && commits==c1 && cells[at(0,8,8)]==a,
              "an unreadable base list refuses every block of the call");
        readable_bases=true;bw.flags=KILN_BUILD_F_IN_BASES|KILN_BUILD_F_RESPECT_ZONES;  // g_gameplay is gone (above)
        check(kb::vox_write_blocks(&bw,&br,KILN_GAMEPLAY_DENY_BUILD)==KILN_ERR_REVOKED && (br.flags&KILN_BUILD_R_ZONE) && br.at==0 &&
              commits==c1,"missing zone checks refuse every block of a RESPECT_ZONES call");
        kb::g_gameplay=&gameplay;deny_later_zone=true;
        md[B+2]=KILN_BUILD_CELL_WRITE;nv[B+2]=a;
        check(kb::vox_write_blocks(&bw,&br,KILN_GAMEPLAY_DENY_BUILD)==KILN_ERR_REVOKED && (br.flags&KILN_BUILD_R_ZONE) &&
              br.at==1 && br.zone==17 && br.done==0 && commits==c1 && cells[at(0,8,8)]==a,
              "a zone in the later block refuses the entire batch before the earlier commit");
        deny_later_zone=false;kb::g_gameplay=nullptr;
        bw.flags=KILN_BUILD_F_IN_BASES;
        // tiles not loaded: nothing done, asked for, not an error
        ready_ok=false;
        check(kb::vox_write_blocks(&bw,&br,KILN_GAMEPLAY_DENY_BUILD)==KILN_OK && br.done==0 && (br.flags&KILN_BUILD_R_NOT_LOADED) &&
              commits==c1 && cells[at(0,8,8)]==a,"write_blocks stops at a block whose tiles are not loaded");
        ready_ok=true;
        bw.flags|=KILN_BUILD_F_UNLOADED;
        unavailable_x=8;
        check(kb::vox_write_blocks(&bw,&br,KILN_GAMEPLAY_DENY_BUILD)==KILN_OK && br.done==1 && br.at==1 &&
              (br.flags&KILN_BUILD_R_NOT_LOADED) && cells[at(10,8,8)]==b,
              "an unloaded compare waits without touching the block; its predecessor goes through");
        unavailable_x=-1;
        bw.flags=KILN_BUILD_F_IN_BASES;
        nv[0]=b;
        unavailable_after_commit=commits+2;
        check(kb::vox_write_blocks(&bw,&br,KILN_GAMEPLAY_DENY_BUILD)==KILN_OK && br.done==3 &&
              !(br.flags&KILN_BUILD_R_VERIFIED) && aft[0]==b && aft[B+2]==a,
              "a read-back with missing tiles stays unverified even when the returned cells match");
        unavailable_after_commit=-1;
        // the writer faults at the second changed block
        nv[0]=c;nv[B+2]=b;fail_commit=2;
        check(kb::vox_write_blocks(&bw,&br,KILN_GAMEPLAY_DENY_BUILD)==KILN_ERR_INTERNAL && br.done==1 && br.at==1 &&
              br.blocks_written==1 && cells[at(0,8,8)]==c && cells[at(10,8,8)]==a && kb::kept_failed_blocks==2 && !kb::F.write &&
              aft[0]==c && bef[B+2]==a,"a writer fault reports the blocks before it as done and gives the rest their records back");
        kb::F.write=true;fail_commit=0;
        readable_bases=false;  // as the checks above left it
    }
    // RespectZones through every voxel caller (since 0.2.0-dev.33.26): touching a zone is not inside it, and a zone
    // between the old grid's points is found
    {
        KilnGameplayApi zones{};zones.header.size=sizeof zones;zones.zone_denies=&box_point;zones.zone_denies_sphere=&box_sphere;
        kb::g_gameplay=&zones;
        const auto zone=[](double x0,double y0,double z0,double x1,double y1,double z1){box_lo={x0,y0,z0};box_hi={x1,y1,z1};};
        KilnBuildWrite one{};one.size=sizeof one;one.origin[0]=one.origin[1]=one.origin[2]=4;one.dims[0]=one.dims[1]=one.dims[2]=1;
        KilnVoxel v=KILN_VOXEL_MAKE(20,255);one.cells=&v;one.actor=42;one.flags=KILN_BUILD_F_RESPECT_ZONES|KILN_BUILD_F_IN_BASES;
        KilnBuildResult res{};res.size=sizeof res;  // the cell is 2..2.5 m on each axis
        const auto write=[&]{return kb::vox_write(&one,&res,KILN_GAMEPLAY_DENY_BUILD|KILN_GAMEPLAY_DENY_TERRAFORM);};
        zone(2.5,0,0,4,8,8);
        check(write()==KILN_OK && cells[at(4,4,4)]==v,"a write flush against a zone's face is allowed");
        zone(2.4,0,0,4,8,8);v=KILN_VOXEL_MAKE(21,255);
        check(write()==KILN_ERR_REVOKED && (res.flags&KILN_BUILD_R_ZONE) && res.zone==23 && cells[at(4,4,4)]!=v,
              "a write reaching into a zone is refused and names it");
        zone(2.1,2.1,2.1,2.2,2.2,2.2);
        check(write()==KILN_ERR_REVOKED && res.zone==23 && cells[at(4,4,4)]!=v,"a zone smaller than the written cell refuses it");
        one.flags|=KILN_BUILD_F_DRY_RUN;const int c2=commits;
        check(write()==KILN_ERR_REVOKED && (res.flags&KILN_BUILD_R_ZONE),"a dry run answers the small zone's refusal");
        zone(2.5,0,0,4,8,8);
        check(write()==KILN_OK && (res.flags&KILN_BUILD_R_DRY_RUN) && commits==c2,"a dry run beside a zone answers allowed");
        KilnBuildShape dig{};dig.size=sizeof dig;dig.flags=KILN_BUILD_F_RESPECT_ZONES|KILN_BUILD_F_IN_BASES;dig.actor=42;
        dig.op=KILN_BUILD_OP_DIG;dig.shape=KILN_BUILD_SHAPE_BOX;dig.center={2.25,2.25,2.25};dig.half={.25,.25,.25};
        cells[at(4,4,4)]=KILN_VOXEL_MAKE(2,255);zone(2.5,0,0,4,8,8);
        check(kb::shape_run(&dig,&res)==KILN_OK && cells[at(4,4,4)]==0,"a dig flush against a zone is allowed");
        // the write's box may reach into a zone where it changes nothing: masked cells, or a shape's margin
        {
            KilnBuildWrite row=one;row.dims[0]=2;row.flags=KILN_BUILD_F_RESPECT_ZONES|KILN_BUILD_F_IN_BASES;
            KilnVoxel two[2]={KILN_VOXEL_MAKE(25,255),KILN_VOXEL_MAKE(26,255)};uint8_t mask[2]={1,0};row.cells=two;row.mask=mask;
            zone(2.5,0,0,4,8,8);
            check(kb::vox_write(&row,&res,KILN_GAMEPLAY_DENY_BUILD)==KILN_OK && res.cells_changed==1,
                  "a masked cell inside a zone does not refuse the cells beside it");
            mask[1]=1;two[0]=KILN_VOXEL_MAKE(27,255);
            check(kb::vox_write(&row,&res,KILN_GAMEPLAY_DENY_BUILD)==KILN_ERR_REVOKED && res.zone==23,
                  "a changed cell inside the zone refuses the whole write");
        }
        // ADD also gives its material to the air cells just beyond its surface: those in the zone would change
        {
            KilnBuildShape add=dig;add.op=KILN_BUILD_OP_ADD;add.material=3;
            for(uint32_t z=3;z<6;++z)for(uint32_t y=3;y<6;++y)for(uint32_t x=3;x<6;++x)cells[at(x,y,z)]=0;
            zone(2.5,0,0,4,8,8);
            check(kb::shape_run(&add,&res)==KILN_ERR_REVOKED && cells[at(4,4,4)]==0,
                  "an ADD flush against a zone's air is refused: its material would go into the zone's cells");
            zone(3,0,0,4,8,8);
            check(kb::shape_run(&add,&res)==KILN_OK && cells[at(4,4,4)]!=0,"an ADD a cell away from the zone is allowed");
        }
        cells[at(4,4,4)]=KILN_VOXEL_MAKE(2,255);zone(2.1,2.1,2.1,2.2,2.2,2.2);
        check(kb::shape_run(&dig,&res)==KILN_ERR_REVOKED && cells[at(4,4,4)]!=0,"a dig over a small zone is refused");
        dig.op=KILN_BUILD_OP_PAINT;dig.material=3;
        check(kb::shape_run(&dig,&res)==KILN_ERR_REVOKED,"painting over a small zone is refused");
        zone(2.5,0,0,4,8,8);
        check(kb::shape_run(&dig,&res)==KILN_OK,"painting beside a zone is allowed");
        // write_blocks: one cell of block (0,8,8) at x 0.5..1 m and one of block (8,8,8) at x 4.5..5 m
        readable_bases=true;
        constexpr size_t B=512;
        std::vector<int32_t> org{0,8,8, 8,8,8};
        std::vector<KilnVoxel> nv(2*B,0),bef(2*B,0),aft(2*B,0);
        std::vector<uint8_t> md(2*B,KILN_BUILD_CELL_LEAVE);
        md[1+8+64]=md[B+1+8+64]=KILN_BUILD_CELL_WRITE;  // cell (1,1,1) of each block: y and z 4.5..5 m
        KilnBuildBlockWrite bw{};bw.size=sizeof bw;bw.flags=KILN_BUILD_F_IN_BASES|KILN_BUILD_F_RESPECT_ZONES;bw.actor=42;
        bw.edge=8;bw.count=2;bw.origins=org.data();bw.cells=nv.data();bw.modes=md.data();bw.before=bef.data();bw.after=aft.data();
        KilnBuildBlockResult br{};br.size=sizeof br;
        const auto blocks=[&](uint16_t value){
            nv[1+8+64]=nv[B+1+8+64]=KILN_VOXEL_MAKE(value,255);
            return kb::vox_write_blocks(&bw,&br,KILN_GAMEPLAY_DENY_BUILD|KILN_GAMEPLAY_DENY_TERRAFORM);
        };
        zone(2,0,0,3,16,16);  // between the two cells: inside the box round both, inside neither
        check(blocks(22)==KILN_OK && br.blocks_written==2,"write_blocks passes a zone that is between its changed cells");
        zone(1,0,0,4.5,16,16);
        check(blocks(23)==KILN_OK && br.blocks_written==2,"write_blocks flush against a zone on both sides is allowed");
        zone(4.6,4.6,4.6,4.7,4.7,4.7);const int c3=commits;
        check(blocks(24)==KILN_ERR_REVOKED && (br.flags&KILN_BUILD_R_ZONE) && br.zone==23 && br.at==1 && commits==c3,
              "write_blocks refuses a small zone in the second block's cell before any commit");
        kb::g_gameplay=nullptr;readable_bases=false;
    }
    KilnBuildBlockInfo info{};info.size=sizeof info;
    check(kb::block_at({-.1,2,2},&info)==KILN_ERR_INVALID_ARGUMENT && info.refusal==KILN_BUILD_BLOCK_INVALID,"block query rejects below-grid coordinates instead of trusting native outside-air");
    check(kb::block_at({128,2,2},&info)==KILN_ERR_INVALID_ARGUMENT && info.refusal==KILN_BUILD_BLOCK_INVALID,"block query rejects the exclusive horizontal grid boundary");
    check(kb::find_wall({.1,2,2},{-.1,2,2},0,&info)==KILN_ERR_INVALID_ARGUMENT && info.refusal==KILN_BUILD_BLOCK_INVALID,"wall search crossing outside the grid refuses instead of reporting a clear line");
    on_tick=false;
    check(kb::block_at({2,2,2},&info)==KILN_ERR_WRONG_THREAD && info.refusal==KILN_BUILD_BLOCK_WRONG_THREAD,"block runtime enforces the tick thread");on_tick=true;
    session_state=KILN_SESSION_REMOTE;
    check(kb::block_at({2,2,2},&info)==KILN_ERR_UNAVAILABLE && info.refusal==KILN_BUILD_BLOCK_WRONG_SIDE,"block runtime refuses a remotely joined client");session_state=KILN_SESSION_HOST;
    api.session=nullptr;
    check(kb::block_at({2,2,2},&info)==KILN_ERR_UNAVAILABLE && info.refusal==KILN_BUILD_BLOCK_OFFLINE,"block runtime reports a missing game provider as Offline");api.session=&session;
    session_live=false;
    check(kb::block_at({2,2,2},&info)==KILN_ERR_UNAVAILABLE && info.refusal==KILN_BUILD_BLOCK_NO_SESSION,"block runtime refuses unavailable world lifecycle");session_live=true;
    api.service=&service;
    kb::block_caps();
    check(cap_reports==8 && cap_rows["build.block_info"].first==KILN_CAP_AVAILABLE,"block caps initially reports all rows");
    int reports=cap_reports,lookups=cap_lookups;
    kb::block_caps();
    check(cap_reports==reports && cap_lookups==lookups+1,"unchanged block caps avoids reports and performs only one service lookup");
    kb::F.read=false;kb::block_caps();
    check(cap_reports==reports+2 && cap_rows["build.block_info"].second==KILN_BUILD_BLOCK_SYMBOL_MISSING,"read hook uninstall updates only affected rows");
    reports=cap_reports;kb::F.read=true;kb::block_caps();
    check(cap_reports==reports+2 && cap_rows["build.find_wall"].first==KILN_CAP_AVAILABLE,"read hook install restores query capabilities mid-session");
    reports=cap_reports;session_live=false;kb::block_caps();
    check(cap_rows["build.block_info"].first==KILN_CAP_PENDING && cap_rows["build.block_info"].second==KILN_BUILD_BLOCK_NO_SESSION,"stopping session changes query rows to pending");
    session_live=true;kb::block_caps();reports=cap_reports;++session_id;kb::block_caps();
    check(cap_reports==reports+4,"replacement session re-reports all four session rows even with equal states");
    reports=cap_reports;kb::block_caps();check(cap_reports==reports,"replacement session settles without per-tick reports");
    kb::F.read=false;fail_report=true;kb::block_caps();reports=cap_reports;kb::block_caps();
    check(cap_reports==reports+1 && cap_rows["build.block_info"].second==KILN_BUILD_BLOCK_SYMBOL_MISSING,"failed capability report is retried, not cached as delivered");
    f_read.reset();f_ready.reset();f_write.reset();gf::bind(nullptr);
    std::printf("block writer: %d passed, %d failed\n",total-failed,failed);return failed?1:0;
}
