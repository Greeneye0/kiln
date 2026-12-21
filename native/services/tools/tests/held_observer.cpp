// SPDX-License-Identifier: MIT
#include "../held_observer.h"
#include <cstdlib>
#include <iostream>
#include "component_types_fixture.h"
using namespace kiln::tools;
static unsigned checks;
#define CHECK(x) do{++checks;if(!(x)){std::cerr<<__LINE__<<": " #x "\n";std::exit(1);}}while(false)
static KilnClientState state;
static KilnClientApi client;
static KilnGateFunctionsApi gf_api;
static KilnTickFn post_callback;
static KilnWorldEventFn world_callback;
static void* post_user;static void* world_user;
static bool on_thread=true,missing=false,change_session=false,refuse_tick=false;
static unsigned client_unsubscribed,world_unsubscribed,reads;
static std::array<uint8_t,216> selection;
static void KILN_CALL get_component(HeldSlice* out,uintptr_t world,uint32_t hash,uint32_t actor) {
    ++reads;*out={};
    if(!missing&&world==123&&hash==0x34bc3e2f&&actor==1)*out={selection.data(),selection.size()};
    if(change_session)++state.generation;
}
static KilnResult KILN_CALL read_state(KilnClientState* out) {*out=state;return KILN_OK;}
static bool KILN_CALL client_thread() {return on_thread;}
static uintptr_t KILN_CALL world() {return 123;}
static KilnResult KILN_CALL subscribe_tick(KilnOwner,int32_t phase,KilnTickFn fn,void* user,KilnHandle* out) {
    CHECK(phase==KILN_TICK_POST);if(refuse_tick)return KILN_ERR_UNAVAILABLE;
    post_callback=fn;post_user=user;*out=11;return KILN_OK;
}
static KilnResult KILN_CALL subscribe_world(KilnOwner,KilnWorldEventFn fn,void* user,KilnHandle* out) {world_callback=fn;world_user=user;*out=12;return KILN_OK;}
static KilnResult KILN_CALL unsubscribe_client(KilnHandle handle) {CHECK(handle==11);++client_unsubscribed;return KILN_OK;}
static KilnResult KILN_CALL unsubscribe_world(KilnHandle handle) {CHECK(handle==12);++world_unsubscribed;return KILN_OK;}
static KilnResult KILN_CALL gf_info(uint32_t id,KilnGameFuncInfo* out) {
    if(!out)return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out,0,sizeof *out);out->size=sizeof *out;out->stable_id=id;
    if(id==kiln::gate::functions::world::getComponent::kStableId){out->state=KILN_GF_STATE_RESOLVED;out->address=0x1000;}
    else out->state=KILN_GF_STATE_UNRESOLVED;
    return KILN_OK;
}
static KilnResult KILN_CALL gf_call(KilnOwner,uint32_t id,KilnCallFrame* f) {
    if(id!=kiln::gate::functions::world::getComponent::kStableId)return KILN_ERR_UNAVAILABLE;
    auto* slice=kiln::gate::functions::detail::read_arg<HeldSlice*,0>(f);
    auto world=reinterpret_cast<uintptr_t>(kiln::gate::functions::detail::read_arg<void*,1>(f));
    auto hash=kiln::gate::functions::detail::read_arg<uint32_t,2>(f);
    auto actor=kiln::gate::functions::detail::read_arg<uint32_t,3>(f);
    get_component(slice,world,hash,actor);
    kiln::gate::functions::detail::write_ret<void*>(f,slice);
    return KILN_OK;
}
static const void* KILN_CALL service(KilnStr name,uint32_t) {
    const std::string s(name.ptr,name.len);
    if(s==KILN_CLIENT_SERVICE)return &client;
    if(s==KILN_GATE_FUNCTIONS_SERVICE)return &gf_api;
    return component_fixture::service(name);
}
int main() {
    gf_api.header={sizeof gf_api,KILN_GATE_FUNCTIONS_VERSION};gf_api.info=&gf_info;gf_api.call=&gf_call;
    KilnApi api{};api.size=sizeof api;api.service=&service;api.subscribe_world=&subscribe_world;api.unsubscribe=&unsubscribe_world;
    client.header={sizeof client,KILN_CLIENT_VERSION};client.state=&read_state;client.subscribe_tick=&subscribe_tick;client.unsubscribe=&unsubscribe_client;client.on_client_thread=&client_thread;client.client_world=&world;
    state.size=sizeof state;state.side=KILN_SIDE_CLIENT;state.session=KILN_SESSION_HOST;state.generation=2;state.client_session=1;state.local_player=1;state.flags=KILN_CLIENT_LOCAL_PLAYER|KILN_CLIENT_LIFECYCLE;state.client_steps=10;
    uint32_t item=3205570361u;std::memcpy(selection.data()+0xb0,&item,4);
    component_fixture::available=false;
    HeldObserver observer;CHECK(!observer.current());CHECK(!observer.running()&&observer.slot()==UINT32_MAX);
    CHECK(!observer.start(&api,7)); // missing named SlotSelection field
    component_fixture::available=true;
    component_fixture::missing_field="actionbarSlotSelection";CHECK(!observer.start(&api,7));component_fixture::missing_field.clear();
    component_fixture::selection_offset=216;CHECK(!observer.start(&api,7));component_fixture::selection_offset=192;
    CHECK(observer.start(&api,7));CHECK(!observer.current());CHECK(observer.running()&&observer.slot()==UINT32_MAX);
    selection[192]=5; // the selected bar slot (actionbarSlotSelection.index at the fixture's offset 192)
    post_callback(nullptr,post_user);CHECK(observer.current()==item&&reads==1&&observer.slot()==5);
    selection.fill(0);CHECK(observer.current()==item&&observer.slot()==5); // Owned scalars survive mutation of source bytes.
    ++state.client_steps;CHECK(observer.current()==item&&observer.slot()==5);++state.client_steps;CHECK(!observer.current()&&observer.slot()==UINT32_MAX);
    std::memcpy(selection.data()+0xb0,&item,4);post_callback(nullptr,post_user);CHECK(observer.current()==item&&observer.slot()==0);
    selection[192]=16;post_callback(nullptr,post_user);CHECK(observer.current()==item&&observer.slot()==UINT32_MAX);selection[192]=0; // outside the bar
    ++state.generation;CHECK(observer.slot()==UINT32_MAX);CHECK(!observer.current());post_callback(nullptr,post_user);CHECK(observer.current()==item);
    ++state.client_session;CHECK(!observer.current());post_callback(nullptr,post_user);CHECK(observer.current()==item);
    state.local_player=2;CHECK(!observer.current());state.local_player=1;
    KilnWorldEvent event{};event.kind=KILN_WORLD_CLIENT;world_callback(&event,world_user);CHECK(!observer.current()&&observer.slot()==UINT32_MAX);
    post_callback(nullptr,post_user);CHECK(observer.current()==item);
    on_thread=false;post_callback(nullptr,post_user);CHECK(!observer.current());on_thread=true;
    missing=true;post_callback(nullptr,post_user);CHECK(!observer.current()&&observer.slot()==UINT32_MAX);missing=false;
    change_session=true;post_callback(nullptr,post_user);CHECK(!observer.current());change_session=false;
    post_callback(nullptr,post_user);CHECK(observer.current()==item);
    selection[192]=7;post_callback(nullptr,post_user);CHECK(observer.slot()==7);
    observer.stop();CHECK(!observer.current()&&client_unsubscribed==1&&world_unsubscribed==1);
    CHECK(!observer.running()&&observer.slot()==UINT32_MAX);
    refuse_tick=true;CHECK(!observer.start(&api,8));CHECK(!observer.current()&&world_unsubscribed==2&&client_unsubscribed==1);
    state.side=KILN_SIDE_SERVER;CHECK(!observer.start(&api,9));
    std::cout<<"held observer: "<<checks<<" checks passed\n";
}
