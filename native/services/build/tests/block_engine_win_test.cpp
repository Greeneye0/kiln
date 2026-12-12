// SPDX-License-Identifier: MIT
#include <windows.h>
#include "../block_runtime.h"
#include "game_functions/build.g.h"
#include "game_functions/tools.g.h"
#include "services/game_functions_core.h"
#include <cstdint>
#include <cstdio>
#include <cstring>
namespace {
uint8_t cfg[0x40]{};uintptr_t seen_registry=0;uint8_t seen_id=0;
int lookup_mode=0; // 0=ok, 1=missing, 2=fault
LONG lock_count=0;int releases=0;bool ready=true,uniform=true,found=true,decode_ok=true;
bool column_present=true,payload_present=true;uint64_t payload_bytes=16;
uint32_t column_height=3;uint8_t buffered=0;
uint8_t material=2,fill=128;uint8_t packed[16]{};bool wrapped_source=false;
bool damage_fault=false;bool resolve_base_release=false;int acq_mode=0; // 0=ok, 1=unavailable, 2=fault
template<class T>void put(uint8_t* p,int off,T v){std::memcpy(p+off,&v,sizeof v);}
struct Span {void* data;uint64_t count;};
}
int main(){
    int total=0,failed=0;auto check=[&](bool ok,const char* name){++total;if(!ok){++failed;std::printf("FAIL %s\n",name);}};
    namespace gf=kiln::gate::functions;
    kiln::gate::GameFunctionsEnv env{};
    env.side=KILN_SIDE_SERVER;
    env.resolve_symbol=[](void*,std::string_view name,uintptr_t* out)->bool{
        if(name=="build/BaseColumnRelease" && !resolve_base_release)return false;
        *out=0x1000;return true;
    };
    kiln::gate::GameFunctionsCore core(env);
    const auto* t=core.table();
    gf::bind(t);
    auto f_bld=gf::build::buildingConfigFind::set_fake(t,[](void* registry,uint8_t id)->gf::CallResult<const void*>{
        if(lookup_mode==2)return {KILN_GF_ERR_FAULTED,nullptr};
        if(lookup_mode==1)return {KILN_OK,nullptr};
        seen_registry=reinterpret_cast<uintptr_t>(registry);seen_id=id;return {KILN_OK,cfg};
    });
    auto f_ter=gf::tools::terrainConfigLookup::set_fake(t,[](void* registry,uint8_t id)->gf::CallResult<const void*>{
        if(lookup_mode==2)return {KILN_GF_ERR_FAULTED,nullptr};
        if(lookup_mode==1)return {KILN_OK,nullptr};
        seen_registry=reinterpret_cast<uintptr_t>(registry);seen_id=id;return {KILN_OK,cfg};
    });
    auto f_acq=gf::build::baseColumnAcquire::set_fake(t,[](void* hp,void*,uint32_t,uint64_t)->gf::CallResult<void*>{
        if(acq_mode==1)return {KILN_ERR_UNAVAILABLE,nullptr};
        if(acq_mode==2)return {KILN_GF_ERR_FAULTED,nullptr};
        auto* h=static_cast<uint8_t*>(hp);
        InterlockedIncrement(&lock_count);put(h,0,reinterpret_cast<uintptr_t>(&lock_count));put(h,8,uint32_t{1});
        put(h,0x10,uintptr_t{123});put(h,0x18,uint32_t{7});put(h,0x20,uintptr_t{456});h[0x90]=ready;
        if(column_present)put(h,0x30,Span{packed,column_height?1u:0u});
        put(h,0x78,column_height);
        if(payload_present)put(h,0x50,Span{wrapped_source?reinterpret_cast<uint8_t*>(UINTPTR_MAX-7):packed,payload_bytes});
        return {KILN_OK,h};
    });
    auto f_seek=gf::build::baseColumnSeekBrick::set_fake(t,[](void* sp,uint32_t)->uint8_t{
        auto* h=static_cast<uint8_t*>(sp)-0x30;h[0x80]=uniform;put(h,0x68,&material);put(h,0x70,&fill);
        put(h,0x60,found?16u:0u);put(h,0x88,uint32_t{16});h[0x48]=buffered;return found;
    });
    auto f_dec=gf::build::baseBrickDecode::set_fake(t,[](void* res,void* outp,void*)->void*{
        auto* out=static_cast<Span*>(outp);auto* p=static_cast<uint16_t*>(out->data);
        for(unsigned i=0;i<512;++i)p[i]=static_cast<uint16_t>(i);
        static_cast<uint8_t*>(res)[0]=decode_ok?0:1;return res;
    });
    auto f_rel=gf::build::baseColumnRelease::set_fake(t,[](void* loader,uint32_t id){
        if(reinterpret_cast<uintptr_t>(loader)==123 && id==7)++releases;
    });
    auto f_dget=gf::build::voxelDamageGet::set_fake(t,[](void* store,const void* cp)->uint8_t{
        const auto* c=static_cast<const uint32_t*>(cp);
        return reinterpret_cast<uintptr_t>(store)==123 && c[0]==1 && c[1]==2 && c[2]==3?127:0;
    });
    auto f_dadd=gf::build::voxelDamageAdd::set_fake(t,[](void* store,int64_t now,uint32_t tick,const void* cp,uint8_t amount)->gf::CallResult<uint8_t>{
        if(damage_fault)return {KILN_GF_ERR_FAULTED,0};
        const auto* c=static_cast<const uint32_t*>(cp);
        return {KILN_OK,static_cast<uint8_t>(reinterpret_cast<uintptr_t>(store)==123 && now==500 && tick==30 && c[0]==1 && amount==128?255:0)};
    });
    int32_t h=-1,hp=-1,health=500;cfg[0x14]=4;std::memcpy(cfg+0x1c,&health,4);
    check(kb::block_config_read(true,123,15,0x14,0x1c,&h,&hp) && h==4 && hp==500,"metadata copied at qualified offsets");
    check(seen_registry==123 && seen_id==15,"native registry then material byte order");
    lookup_mode=1;check(!kb::block_config_read(true,123,1,0x14,0x1c,&h,&hp),"missing config safe");
    lookup_mode=2;check(!kb::block_config_read(true,123,1,0x14,0x1c,&h,&hp),"engine fault contained");lookup_mode=0;
    cfg[0x14]=6;check(!kb::block_config_read(true,123,1,0x14,0x1c,&h,&hp),"invalid hardness rejected");
    cfg[0x14]=5;check(kb::block_config_read(true,123,1,0x14,0x1c,&h,&hp) && h==5,"Unbreakable is 5");
    health=-1;std::memcpy(cfg+0x1c,&health,4);check(!kb::block_config_read(true,123,1,0x14,0x1c,&h,&hp),"negative health rejected");
    check(!kb::block_config_read(true,0,1,0x14,0x1c,&h,&hp),"missing registry rejected");
    int32_t brick[3]={1,2,3};uint16_t voxels[512]{};
    check(kb::block_base_brick(123,brick,voxels)==0 && lock_count==0 && releases==0,"unresolved BaseColumnRelease refuses before acquiring lock");
    // A refresh that still cannot find it changes nothing. (A resolved address is never dropped again, so this is the
    // only point where an unresolved release can be shown.)
    core.refresh_resolution();
    check(kb::block_base_brick(123,brick,voxels)==0 && lock_count==0 && releases==0,"unresolved BaseColumnRelease refuses before acquiring lock after refresh_resolution");
    resolve_base_release=true;core.refresh_resolution();
    check(kb::block_base_brick(123,brick,voxels)==1 && voxels[0]==0x8002 && voxels[511]==0x8002,"uniform baked brick copied");
    check(lock_count==0 && releases==1,"loader reference and world lock both released");
    ready=false;check(kb::block_base_brick(123,brick,voxels)==0 && lock_count==0 && releases==2,"unready column unknown with balanced release");ready=true;
    found=false;column_present=false;
    check(kb::block_base_brick(123,brick,voxels)==0 && lock_count==0 && releases==3,"ready tile without column is unknown");
    column_present=true;payload_present=false;
    check(kb::block_base_brick(123,brick,voxels)==0 && lock_count==0 && releases==4,"truncated column controls are unknown");
    payload_present=true;payload_bytes=0;column_height=0;
    check(kb::block_base_brick(123,brick,voxels)==1 && voxels[0]==0 && lock_count==0,"above a valid empty column is air");found=true;
    column_height=3;uniform=false;payload_bytes=15;
    check(kb::block_base_brick(123,brick,voxels)==0 && lock_count==0 && releases==6,"compressed end outside the column payload refused");
    uniform=true;
    check(kb::block_base_brick(123,brick,voxels)==0 && lock_count==0 && releases==7,"uniform end outside the column payload refused");
    uniform=false;
    payload_bytes=16;
    check(kb::block_base_brick(123,brick,voxels)==1 && voxels[511]==511,"compressed baked brick decode");
    found=false;
    check(kb::block_base_brick(123,brick,voxels)==0 && lock_count==0,"failed seek inside a loaded column is unknown");
    column_height=2;
    check(kb::block_base_brick(123,brick,voxels)==1 && !voxels[511] && lock_count==0,"above the loaded column height is air");
    column_height=3;found=true;buffered=255;
    check(kb::block_base_brick(123,brick,voxels)==0 && lock_count==0,"underflow of the control bit buffer is unknown");
    buffered=0;
    decode_ok=false;check(kb::block_base_brick(123,brick,voxels)==0 && lock_count==0,"decoder failure unknown with balanced release");decode_ok=true;
    brick[1]=-1;check(kb::block_base_brick(123,brick,voxels)==1 && voxels[0]==0xff01,"negative y sentinel");brick[1]=2;
    brick[0]=-1;check(kb::block_base_brick(123,brick,voxels)==0,"negative x unknown");brick[0]=1;
    uint8_t d=0;int32_t c[3]={1,2,3};
    check(kb::block_damage_read(123,c,&d) && d==127,"native damage getter cell order");
    check(kb::block_damage_apply(123,500,30,c,128,&d) && d==255,"native damage add clock and argument order");
    c[0]=-1;check(!kb::block_damage_apply(123,500,30,c,128,&d),"negative damage cell refused before native call");
    c[0]=1;damage_fault=true;check(!kb::block_damage_apply(123,500,30,c,128,&d),"damage mutation fault contained");damage_fault=false;
    wrapped_source=true;check(kb::block_base_brick(123,brick,voxels)==0 && lock_count==0,"compressed source address overflow refused with balanced cleanup");wrapped_source=false;
    check(!kb::block_damage_apply(123,INT64_MAX-1,30,c,128,&d),"native damage expiry overflow refused before engine entry");
    check(kb::block_damage_apply(123,INT64_MAX-20000000000LL,30,c,128,&d),"native damage expiry last safe timestamp accepted");
    acq_mode=1;
    check(kb::block_base_brick(123,brick,voxels)==0 && lock_count==0,"non-fault acquire error returns unknown (0) without latching provenance fault");
    acq_mode=2;
    check(kb::block_base_brick(123,brick,voxels)==-1 && lock_count==0,"faulted acquire returns -1 to latch provenance fault");
    acq_mode=0;
    gf::bind(nullptr);
    check(kb::block_base_brick(123,brick,voxels)==0 && lock_count==0,"unbound gameFunctions refuses");
    gf::bind(core.table());
    f_bld.reset();f_ter.reset();f_acq.reset();f_seek.reset();f_dec.reset();f_rel.reset();f_dget.reset();f_dadd.reset();
    gf::bind(nullptr);
    std::printf("block engine: %d passed, %d failed\n",total-failed,failed);return failed?1:0;
}
