// SPDX-License-Identifier: MIT
// gate: binder tools (kiln.tools: tool strokes counted per family owner as the Gate's event:ToolAction, lock-free; families reach it through one path, G13's kiln:toolFamilies feeds it)
#pragma once
#include "held_state.h"
#include "component_layout.h"
#include "game_functions/world.g.h"
#include "kiln_api.h"
#include "services/kiln_client.h"
#include <atomic>
#include <memory>
#ifdef _WIN32
#include <windows.h>
#endif
namespace kiln::tools {
// Shipped GetComponent ABI via kiln.gate.functions (world.getComponent). Used by the client Post and server Pre readers.
struct HeldSlice {const void* pointer;uint64_t size;};
inline bool copy_held_component(const KilnGateFunctionsApi* gf_api,KilnOwner owner,uintptr_t world,uint32_t entity,uint32_t hash,void* out,size_t expected) {
    HeldSlice slice{};
    if(!kiln::gate::functions::world::getComponent::call(gf_api,owner,&slice,reinterpret_cast<void*>(world),hash,entity).ok())return false;
#ifdef _WIN32
    __try {
#endif
        if(!slice.pointer||slice.size!=expected)return false;
        std::memcpy(out,slice.pointer,expected);return true;
#ifdef _WIN32
    } __except(EXCEPTION_EXECUTE_HANDLER) {return false;}
#endif
}
class HeldObserver final {
    struct Sample {KilnOwner owner;uint32_t generation,session,actor,item;uint64_t step;uint8_t slot;};  // slot 0xff: none
    std::atomic<KilnOwner> owner_{};
    std::atomic<std::shared_ptr<const Sample>> sample_;
    const KilnApi* api_{};const KilnClientApi* client_{};const KilnGateFunctionsApi* gf_api_{};
    KilnHandle tick_{},world_{};size_t actionbar_offset_{};
    static bool live(const KilnClientState& state) {
        return state.side==KILN_SIDE_CLIENT&&state.session!=KILN_SESSION_NONE&&state.local_player&&state.client_session&&
            (state.flags&KILN_CLIENT_LOCAL_PLAYER)&&(state.flags&KILN_CLIENT_LIFECYCLE);
    }
    static bool same(const KilnClientState& a,const KilnClientState& b) {
        return live(a)&&live(b)&&a.generation==b.generation&&a.client_session==b.client_session&&a.local_player==b.local_player;
    }
    static void KILN_CALL post(const KilnTickInfo*,void* user) {static_cast<HeldObserver*>(user)->observe();}
    static void KILN_CALL lifecycle(const KilnWorldEvent* event,void* user) {
        if(event&&event->kind==KILN_WORLD_CLIENT)static_cast<HeldObserver*>(user)->sample_.store({},std::memory_order_release);
    }
    void observe() noexcept {
        const auto owner=owner_.load(std::memory_order_acquire);if(!owner)return;
        try {
            KilnClientState before{};before.size=sizeof before;
            if(!client_->on_client_thread()||client_->state(&before)!=KILN_OK||!live(before)){sample_.store({});return;}
            const uintptr_t world=client_->client_world();if(!world){sample_.store({});return;}
            struct Source final:HeldComponents {
                const KilnGateFunctionsApi* gf_api;KilnOwner owner;uintptr_t world;
                Source(const KilnGateFunctionsApi* g,KilnOwner o,uintptr_t value):gf_api(g),owner(o),world(value){}
                bool snapshot(uint32_t entity,uint32_t hash,void* out,size_t size) override {return copy_held_component(gf_api,owner,world,entity,hash,out,size);}
            } source(gf_api_,owner,world);
            uint8_t slot=0xff;
            const auto item=read_held_item(source,before.local_player,actionbar_offset_,&slot);
            KilnClientState after{};after.size=sizeof after;
            if(client_->state(&after)!=KILN_OK||!same(before,after)||client_->client_world()!=world||owner_.load(std::memory_order_acquire)!=owner){sample_.store({});return;}
            sample_.store(std::make_shared<const Sample>(Sample{owner,after.generation,after.client_session,after.local_player,item,after.client_steps,slot}),std::memory_order_release);
        } catch(...) {sample_.store({},std::memory_order_release);}
    }
public:
    bool start(const KilnApi* api,KilnOwner owner) {
        if(!api||!owner||!api->service||!api->subscribe_world||!api->unsubscribe)return false;
        const auto* client=static_cast<const KilnClientApi*>(api->service({KILN_CLIENT_SERVICE,sizeof(KILN_CLIENT_SERVICE)-1},KILN_CLIENT_VERSION));
        if(!client||client->header.size<offsetof(KilnClientApi,client_world)+sizeof(client->client_world)||!client->state||!client->subscribe_tick||!client->unsubscribe||!client->on_client_thread||!client->client_world)return false;
        const auto* gf_api=static_cast<const KilnGateFunctionsApi*>(api->service({KILN_GATE_FUNCTIONS_SERVICE,sizeof(KILN_GATE_FUNCTIONS_SERVICE)-1},KILN_GATE_FUNCTIONS_VERSION));
        if(!gf_api||!kiln::gate::functions::world::getComponent::is_resolved(gf_api))return false;
        KilnClientState state{};state.size=sizeof state;
        if(client->state(&state)!=KILN_OK||state.side!=KILN_SIDE_CLIENT||!(state.flags&KILN_CLIENT_LIFECYCLE))return false;
        // The layout check runs after the function and side checks, so its reason never hides theirs.
        if(!held_actionbar_offset(api,sizeof(HeldSelection),actionbar_offset_)) {
            if(api->log) {
                constexpr char reason[]="tools: held-item observer unavailable: SlotSelection.actionbarSlotSelection/index layout is missing or outside the copied component";
                api->log(owner,KILN_LOG_WARN,{reason,sizeof reason-1});
            }
            return false;
        }
        api_=api;client_=client;gf_api_=gf_api;owner_.store(owner,std::memory_order_release);
        if(api->subscribe_world(owner,&lifecycle,this,&world_)!=KILN_OK||client->subscribe_tick(owner,KILN_TICK_POST,&post,this,&tick_)!=KILN_OK){stop();return false;}
        return true;
    }
    // The last read while it is fresh (this owner, world and player, within one client step), else null. Any thread.
    std::shared_ptr<const Sample> fresh() const noexcept {
        const auto owner=owner_.load(std::memory_order_acquire);if(!owner)return {};
        auto sample=sample_.load(std::memory_order_acquire);if(!sample||sample->owner!=owner)return {};
        KilnClientState state{};state.size=sizeof state;
        if(client_->state(&state)!=KILN_OK||!live(state)||state.generation!=sample->generation||state.client_session!=sample->session||state.local_player!=sample->actor||
            state.client_steps<sample->step||state.client_steps-sample->step>1)return {};
        return sample;
    }
    uint32_t current() const noexcept {const auto sample=fresh();return sample?sample->item:0;}
    // The selected bar slot (0..15) of a fresh read, else UINT32_MAX (kiln.tools' hotbar_slot). Any thread.
    uint32_t slot() const noexcept {const auto sample=fresh();return sample&&sample->slot<16?sample->slot:UINT32_MAX;}
    bool running() const noexcept {return owner_.load(std::memory_order_acquire)!=0;}
    void stop() {
        owner_.store(0,std::memory_order_release);sample_.store({},std::memory_order_release);
        if(tick_&&client_&&client_->unsubscribe)client_->unsubscribe(tick_);
        if(world_&&api_&&api_->unsubscribe)api_->unsubscribe(world_);tick_=world_=0;
        gf_api_=nullptr;
    }
};
} // namespace kiln::tools
