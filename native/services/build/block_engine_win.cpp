// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.build's engine side of the terrain action: break_box)
// Qualified material lookup calls via kiln.gate.functions and SEH-guarded memory copies.
#include <windows.h>
#include <cstring>
#include "block_runtime.h"
#include "drop_fields.h"
#include "game_functions/build.g.h"
#include "game_functions/tools.g.h"
namespace kb {
namespace {
namespace gf = kiln::gate::functions;
template<class T> T field(const uint8_t* h,size_t offset) { T v{};std::memcpy(&v,h+offset,sizeof v);return v; }
struct BaseSpan {void* data;uint64_t count;};
bool seh_read_uniform(const uint8_t* h,uint8_t* material,uint8_t* fill,bool* has_material) {
    __try {
        const auto* mp=field<const uint8_t*>(h,0x68);
        const auto* fp=field<const uint8_t*>(h,0x70);
        if(!mp){*has_material=false;return true;}
        *has_material=true;
        *material=*mp;
        *fill=fp?*fp:(*material?255:0);
        return true;
    }__except(EXCEPTION_EXECUTE_HANDLER){return false;}
}
bool seh_unlock_column(const uint8_t* h) {
    __try {
        auto* lock=field<volatile LONG*>(h,0);const auto mode=field<uint8_t>(h,8);
        if(lock && mode==1)InterlockedDecrement(lock);
        else if(lock && mode==2)InterlockedExchangeAdd(lock,0x7fff0000);
        return true;
    }__except(EXCEPTION_EXECUTE_HANDLER){return false;}
}
bool seh_copy_drop(const DropFields& layout,const void* config,uint8_t guid[16],int32_t* rate) {
    __try {
        const auto base=reinterpret_cast<uintptr_t>(config);
        if(!base || base>UINTPTR_MAX-layout.bytes)return false;
        return copy_drop_fields(layout,static_cast<const uint8_t*>(config),layout.bytes,guid,rate);
    }__except(EXCEPTION_EXECUTE_HANDLER){return false;}
}
bool seh_read_config(const void* config,int64_t hardness_offset,int64_t health_offset,int32_t* hardness,int32_t* health) {
    __try {
        const auto* cfg=static_cast<const uint8_t*>(config);
        if(!cfg)return false;
        const uint8_t h=cfg[hardness_offset];int32_t hp=0;
        std::memcpy(&hp,cfg+health_offset,sizeof hp);
        if(h>5 || hp<0)return false;
        *hardness=h;*health=hp;return true;
    }__except(EXCEPTION_EXECUTE_HANDLER){return false;}
}
bool base_brick_resolved() {
    const auto* api = gf::bound();
    return api &&
           gf::build::baseColumnAcquire::is_resolved(api) &&
           gf::build::baseColumnSeekBrick::is_resolved(api) &&
           gf::build::baseBrickDecode::is_resolved(api) &&
           gf::build::baseColumnRelease::is_resolved(api);
}
}
// 1: out holds the brick. 0: unknown, not read (the caller caches it as unknown; edits continue). -1: a fault (in
// the engine's calls or the reads of its column), or a column it acquired could not be released or unlocked; the
// caller (block_runtime.cpp provenance()) latches that and world edits stop until restart. A refused call that did not
// fault (wrong thread, a capability held at runtime) is 0 since the 0.2.0-dev.32 gf-perf wave; it was -1 before, which
// stopped world edits for a call that never ran.
int block_base_brick(uintptr_t editor,const int32_t brick[3],KilnVoxel out[512],KilnOwner owner) {
    if(!editor || !brick || !out || brick[0]<0 || brick[2]<0)return 0;
    if(!base_brick_resolved())return 0;
    if(brick[1]<0){for(size_t i=0;i<512;++i)out[i]=0xff01;return 1;}
    alignas(16) uint8_t h[0xa0]{};
    const uint64_t packed_xz=static_cast<uint32_t>(brick[0]) | (static_cast<uint64_t>(static_cast<uint32_t>(brick[2]))<<32);
    const auto acq=gf::build::baseColumnAcquire::call(owner,h,reinterpret_cast<void*>(editor),6u,packed_xz);
    if(!acq.ok())return acq.status==KILN_GF_ERR_FAULTED?-1:0;  // Fault inside acquire has no proven loader unwind: do not release.
    int result=0;
    // A loaded tile can still lack this X/Z column. Require both initialized spans before
    // interpreting a failed Y seek as air. A valid zero-height column has non-null empty spans.
    const auto controls=field<BaseSpan>(h,0x30); // kiln-game-value: sigdb build/base_column.seek
    const auto payload=field<BaseSpan>(h,0x50); // kiln-game-value: sigdb build/base_column.compressed
    const auto height=field<uint32_t>(h,0x78); // kiln-game-value: sigdb build/BaseColumnSeekBrick reads build/base_column.seek + 0x48
    if(h[0x90] && field<uintptr_t>(h,0x20) && acq.value==h && // kiln-game-value: sigdb build/base_column.ready and build/base_column.data
       controls.data && payload.data && (!height || controls.count)) {
        const auto seek=gf::build::baseColumnSeekBrick::call(owner,h+0x30,static_cast<uint32_t>(brick[1]));
        const auto end=field<uint32_t>(h,0x60);
        if(!seek.ok()) {
            result=seek.status==KILN_GF_ERR_FAULTED?-1:0;
        }else if(end>payload.count || bool(seek.value)!=(static_cast<uint32_t>(brick[1])<height) ||
                 h[0x48]>32) { // kiln-game-value: sigdb build/BaseColumnSeekBrick reads build/base_column.seek + 0x18 (buffered bits)
            result=0;
        }else if(!seek.value) {
            std::memset(out,0,512*sizeof *out);result=1;
        }else if(h[0x80]) {
            uint8_t m=0,fill=0;bool has_mat=false;
            if(!seh_read_uniform(h,&m,&fill,&has_mat))result=-1;
            else if(has_mat){const auto v=KILN_VOXEL_MAKE(m,fill);for(size_t i=0;i<512;++i)out[i]=v;result=1;}
        }else {
            const auto size=field<uint32_t>(h,0x88);
            const auto address=reinterpret_cast<uintptr_t>(payload.data);
            if(size && size<=end && address<=UINTPTR_MAX-end) {
                BaseSpan dst{out,512},src{reinterpret_cast<void*>(address+end-size),size};uint8_t decoded[8]{0xff};
                const auto dec=gf::build::baseBrickDecode::call(owner,decoded,&dst,&src);
                result=!dec.ok()?(dec.status==KILN_GF_ERR_FAULTED?-1:0):(dec.value==decoded && decoded[0]==0?1:0);
            }
        }
    }
    // A returned acquire owns both a loader reference and a world lock. Release in that order, even when not ready.
    if(field<uintptr_t>(h,0x20)) {
        const auto rel=gf::build::baseColumnRelease::call(owner,reinterpret_cast<void*>(field<uintptr_t>(h,0x10)),field<uint32_t>(h,0x18));
        if(!rel.ok())result=-1;
    }
    if(!seh_unlock_column(h))result=-1;
    return result;
}
bool block_damage_read(uintptr_t store,const int32_t cell[3],uint8_t* out,KilnOwner owner) {
    if(!store || !cell || !out || cell[0]<0 || cell[1]<0 || cell[2]<0)return false;
    const uint32_t c[3]={static_cast<uint32_t>(cell[0]),static_cast<uint32_t>(cell[1]),static_cast<uint32_t>(cell[2])};
    const auto res=gf::build::voxelDamageGet::call(owner,reinterpret_cast<void*>(store),c);
    if(!res.ok())return false;
    *out=res.value;return true;
}
bool block_damage_apply(uintptr_t store,int64_t now,uint32_t tick,const int32_t cell[3],uint8_t amount,uint8_t* out,KilnOwner owner) {
    if(!store || !cell || !out || now<0 || now>INT64_MAX-20000000000LL ||
       tick==UINT32_MAX || cell[0]<0 || cell[1]<0 || cell[2]<0)return false;
    const uint32_t c[3]={static_cast<uint32_t>(cell[0]),static_cast<uint32_t>(cell[1]),static_cast<uint32_t>(cell[2])};
    const auto res=gf::build::voxelDamageAdd::call(owner,reinterpret_cast<void*>(store),now,tick,c,amount);
    if(!res.ok())return false;
    *out=res.value;return true;
}
bool block_drop_read(bool is_building,uintptr_t registry,uint8_t id,const DropFields& layout,uint8_t guid[16],int32_t* rate,KilnOwner owner) {
    if(!registry || !layout.valid)return false;
    const auto res=is_building?gf::build::buildingConfigFind::call(owner,reinterpret_cast<void*>(registry),id)
                              :gf::tools::terrainConfigLookup::call(owner,reinterpret_cast<void*>(registry),id);
    if(!res.ok() || !res.value)return false;
    return seh_copy_drop(layout,res.value,guid,rate);
}
bool block_config_read(bool is_building,uintptr_t registry,uint8_t id,int64_t hardness_offset,
                       int64_t health_offset,int32_t* hardness,int32_t* health,KilnOwner owner) {
    if(!registry || !hardness || !health || hardness_offset!=0x14 || health_offset!=0x1c)return false;
    const auto res=is_building?gf::build::buildingConfigFind::call(owner,reinterpret_cast<void*>(registry),id)
                              :gf::tools::terrainConfigLookup::call(owner,reinterpret_cast<void*>(registry),id);
    if(!res.ok() || !res.value)return false;
    return seh_read_config(res.value,hardness_offset,health_offset,hardness,health);
}
}
