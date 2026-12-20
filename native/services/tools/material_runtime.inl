// SPDX-License-Identifier: MIT
// gate: binder tools (kiln.tools material_snapshot: per-player supplies read through kiln.players, kiln.items, kiln.stations and the shipped GetComponent; no hook, no write)
// Included once, at the end of hooks/presentation.cpp: it shares that file's family registry, api, gate-functions table,
// child owner and capability owner. The engine half of material_stock.h:
//  - the tools service's server-world Pre (tools.cpp pre) calls kiln_tools_material_world with the server world, wherever
//    it runs (a dedicated server, or a client hosting the world); every fourth step, and at once after a family is
//    published or removed, the producer reads every in-game player;
//  - kiln_tools_material_snapshot (any thread) serves one player's publication through Registry::snapshot.
// Sources, as the game pays a tool's placement item (docs/kiln/services/tool-payment.md, docs/re/stations.md 3.1):
//  - backpack: kiln.items read of the player: every slot of every inventory the player's InventorySetup links (removeItems
//    takes from all of them);
//  - Magic chests: only with the game's CanAccessInventories test (BasicPlayerInfos + 0x9D bit 0x02 and its entity id, read
//    live through kiln.players raw_slot), the base the player stands in (kiln.players position, live on the tick thread,
//    then kiln.stations base_at_position: the game's BaseAtPosition), its crafting-stock list A (kiln.stations
//    base_storage) and a kiln.items read of each container. List A includes opted-in crafting stock. No separate
//    water list, station outputs or mod-linked sources are added;
//  - selection: the server's SlotSelection (GetComponent): the held item by the game's MainHand rule (held_state.h) and
//    materialSelection.terrainMaterialItemId, which the server's player_material_selection program copies from the player.
// Every read checks its whole answer; any failure leaves that player without a publication (KILN_ERR_UNAVAILABLE), never 0.
#include "material_stock.h"
#include "services/kiln_items.h"
#include "services/kiln_players.h"
#include "services/kiln_stations.h"
#include <atomic>
#include <cstddef>
#include <cstring>
#include <string>
#include <type_traits>
#include <vector>

namespace {
namespace material_runtime {
material::Producer producer;
std::atomic<bool> started{},client_stopping{};
enum class Readiness : uint8_t { NoWorld, Players, Items, Bases, Ready };
std::atomic<Readiness> readiness{Readiness::NoWorld};
const KilnPlayersApi* players_api{};
const KilnItemsApi* items_api{};
const KilnStationsApi* stations_api{};
size_t actionbar_offset{},terrain_offset{};
// The family set's generation: every define takes a new handle (next_handle only grows) and every remove shrinks the
// registrations (at most 4096), so the pair never repeats once it changed. Under the presentation gate.
uint64_t families_generation(uint64_t seen,uint32_t count) {return seen*8192+count;}
uint64_t families_generation() {std::lock_guard lock(gate);return families_generation(next_handle,uint32_t(registrations.size()));}
// Why start() refused, while !started (the report reads them from any thread; the texts are literals).
std::atomic<uint32_t> start_reason{KILN_CAP_REASON_SYMBOL_MISSING};
std::atomic<const char*> start_why{"per-player material observation has not started"};
// The pass cadence and the family set last seen (the server world's thread; a world event may reset them).
std::atomic<uint64_t> steps{},families_seen{};std::atomic<uint32_t> families_count{};std::atomic<bool> families_known{};
std::atomic<uint64_t> passes{};
std::atomic<uint64_t> unknown_players{}; // players the last refresh could not read in full (a gauge: the row's text)
std::atomic<uint64_t> reported{~uint64_t(0)}; // the row's inputs at its last report (report_if_changed)
std::atomic<uint64_t> pre_step{}; // the server step of the last Pre (at start: of the start)
std::atomic<bool> pre_lost{};     // a call found that the server world steps without Pre (pre_stopped)

template<class T> bool has(const T* table,size_t end) {return table&&table->header.size>=end;}
#define KILN_TOOLS_MATERIAL_HAS(table,member) has(table,offsetof(std::remove_pointer_t<decltype(table)>,member)+sizeof(table->member))&&table->member

// SlotSelection.materialSelection.terrainMaterialItemId, inside the copied 216 bytes (reflection, like held_actionbar_offset).
bool terrain_selection_offset(const KilnApi* a,size_t bytes,size_t& out) {
    const auto* types=kiln::game_enum::types(a);
    uint64_t selection=0,item=0;uint32_t selection_size=0,item_size=0;
    if(kiln::game_enum::type_size(types,"keen::ecs::SlotSelection")!=bytes||
       !kiln::game_enum::field(types,"keen::ecs::SlotSelection","materialSelection",&selection,&selection_size)||
       !kiln::game_enum::field(types,"keen::ecs::MaterialSelection","terrainMaterialItemId",&item,&item_size)||
       item_size!=sizeof(uint32_t)||item>selection_size||item_size>selection_size-item||
       selection>bytes||selection_size>bytes-selection)return false;
    out=size_t(selection+item);return true;
}
bool feature_on(const char* name) {return api&&api->feature&&api->feature({name,std::strlen(name)});}

// The game on the server world's tick thread (Pre): each answer whole, or false/Unknown.
struct GameSources final : material::Sources {
    uintptr_t world;
    std::vector<KilnItemsSlot> slots;
    std::vector<KilnPlayer> list=std::vector<KilnPlayer>(KILN_PLAYERS_MAX_SLOTS);
    explicit GameSources(uintptr_t w):world(w) {}
    bool players(std::vector<material::Player>& out) override {
        out.clear();
        uint32_t count=0;
        if(players_api->list(KILN_PLAYERS_LIST_IN_GAME,list.data(),uint32_t(list.size()),&count)!=KILN_OK||count>list.size())return false;
        for(uint32_t i=0;i<count;++i) {
            const auto& p=list[i];
            auto& login=out.emplace_back(); // unconfirmed entries count as unpublished
            if(p.state!=KILN_PLAYER_IN_GAME||!(p.flags&KILN_PLAYER_FROM_RECORDS)||!p.entity||!p.handle||
               p.slot>=KILN_PLAYERS_MAX_SLOTS||p.entity!=p.slot+1)continue;
            KilnPlayerSlotRaw raw{};raw.size=sizeof raw;
            // The live record (this step): the same login in game, and the BasicPlayerInfos entry the game's permission
            // test reads names this player. A record that moved since the players service's scan waits for the next pass.
            if(players_api->raw_slot(p.slot,&raw)!=KILN_OK||raw.state!=3||raw.entity!=p.entity||raw.handle!=p.handle||
               raw.account_id!=p.account_id||raw.info_entity!=p.entity||raw.info_handle!=p.handle)continue;
            login={p.entity,p.slot,p.handle,p.account_id,(raw.info_admin&KILN_PLAYER_CAN_ACCESS_INVENTORIES)!=0,p.joined_step};
        }
        return true;
    }
    bool inventory(uint32_t entity,material::Counts& out,std::vector<uint32_t>& pages) override {
        out.clear();
        KilnItemsInventory info{};info.size=sizeof info;uint32_t written=0;
        slots.resize(8*KILN_ITEMS_MAX_INVENTORIES);
        const auto capacity=uint32_t(slots.size());
        if(items_api->read(entity,&info,slots.data(),capacity,&written)!=KILN_OK||
           info.entity!=entity||info.inventory_count>KILN_ITEMS_MAX_INVENTORIES)return false;
        // An uninitialized root still identifies its pages. They cannot supply another reader's stock.
        pages.assign(info.inventories,info.inventories+info.inventory_count);
        if(!info.initialized||info.slot_total!=8*info.inventory_count||written!=info.slot_total)return false;
        // InventorySetup.inventoryFlags (kiln_items.h): a player's or NPC's inventory is never shared base stock.
        if((info.setup_flags&3u)!=(entity<=kiln::entitystamp::kMaxPlayerId?1u:0u))return false;
        std::map<uint32_t,uint64_t> sums;
        for(uint32_t i=0;i<written;++i) {
            if(!pages[i/8]||slots[i].slot!=KILN_SLOT_ID(pages[i/8],i%8))return false;
            material::add_count(sums,slots[i].item,slots[i].count);
        }
        out=material::to_counts(sums);return true;
    }
    material::Base base_of(uint32_t player,uint32_t& index) override {
        KilnVec3 position{};
        if(players_api->position(player,&position)!=KILN_OK)return material::Base::Unknown;
        KilnStationBase base{};base.size=sizeof base;
        const auto r=stations_api->base_at_position(&position,&base);
        if(r==KILN_ERR_NOT_FOUND)return material::Base::None;
        if(r!=KILN_OK||base.index>=KILN_STATIONS_MAX_BASES)return material::Base::Unknown;
        index=base.index;return material::Base::Found;
    }
    bool storage(uint32_t base,std::vector<uint32_t>& out) override {
        // kiln.stations copies list A only when its length is plausible (stations.cpp kImplausibleList) and answers
        // BUFFER_TOO_SMALL with the whole length: that length is the bound, read in full. A list that grew between the
        // two calls (another BUFFER_TOO_SMALL) or shrank cannot be established as the same list.
        uint32_t count=0;
        try {
            out.assign(64,0);
            auto r=stations_api->base_storage(base,out.data(),uint32_t(out.size()),&count);
            if(r==KILN_ERR_BUFFER_TOO_SMALL&&count>out.size()) {
                out.assign(count,0);r=stations_api->base_storage(base,out.data(),uint32_t(out.size()),&count);
                if(count!=out.size())return false;
            }
            if(r!=KILN_OK||count>out.size())return false;
            out.resize(count);return true;
        } catch(...) {out.clear();return false;} // no memory for that many: unknown, not a shorter list
    }
    bool held(uint32_t player,material::Held& out) override {
        out={};
        HeldSelection selection{};
        struct Source final:HeldComponents {
            uintptr_t world;
            explicit Source(uintptr_t w):world(w) {}
            bool snapshot(uint32_t entity,uint32_t hash,void* bytes,size_t size) override {
                return gf_api&&copy_held_component(gf_api,child,world,entity,hash,bytes,size);
            }
        } source(world);
        if(!read_held_item_checked(source,player,actionbar_offset,out.item,selection))return false;
        out.terrain=held_u32(selection.data(),terrain_offset);
        return true;
    }
};
// The server world's session number and step now; 0 without a server world (or, given `world`, another one).
uint64_t server_session(uint64_t* step,uintptr_t world=0) {
    KilnSessionInfo s{};s.size=sizeof s;
    if(!api||!api->session||api->session(&s)!=KILN_OK||
       (s.state!=KILN_SESSION_DEDICATED&&s.state!=KILN_SESSION_HOST)||!s.worlds[KILN_WORLD_SERVER]||(world&&s.worlds[KILN_WORLD_SERVER]!=world))return 0;
    if(step)*step=s.steps[KILN_WORLD_SERVER];
    return s.sessions[KILN_WORLD_SERVER];
}

Readiness readers(uintptr_t world) {
    KilnPlayersStatus ps{};ps.size=sizeof ps;
    if(players_api->status(&ps)!=KILN_OK||ps.world!=world||ps.source!=KILN_PLAYERS_SOURCE_RECORDS||
       !ps.records||!ps.admin||!ps.positions)return Readiness::Players;
    KilnItemsStatus is{};is.size=sizeof is;
    if(items_api->status(&is)!=KILN_OK||!is.read)return Readiness::Items;
    KilnStationsStatus ss{};ss.size=sizeof ss;
    if(stations_api->status(&ss)!=KILN_OK||!ss.read)return Readiness::Bases;
    return Readiness::Ready;
}
void reset_cadence() {steps.store(0,std::memory_order_relaxed);families_known.store(false,std::memory_order_relaxed);}
// The core runs Pre on every server step, until that handler faults and is removed for good; after a fault of its own
// tick it runs none, and session() refuses. A step counter that went on without Pre proves it, from any thread: the step
// is read before pre_step, so a running Pre is never more than the current step behind.
bool pre_stopped() {
    KilnSessionInfo s{};s.size=sizeof s;
    if(!api||!api->session)return false;
    if(api->session(&s)!=KILN_OK)return true;
    const uint64_t step=s.steps[KILN_WORLD_SERVER];
    return step>pre_step.load(std::memory_order_acquire)+material::max_age_steps;
}
// presentation's report_caps runs at install and on hook events; this row also follows the session: report it again when
// what it says changes (the server world, the readers' readiness, the count of reads left unpublished, anyone served, Pre).
uint64_t row_key() {
    static_assert(uint64_t(Readiness::Ready)<8);
    return uint64_t(readiness.load())|uint64_t(producer.nobody_served())<<3|uint64_t(pre_lost.load())<<4|
        (unknown_players.load(std::memory_order_relaxed)<<5);
}
void report_if_changed() {if(reported.load()!=row_key())report_caps();}
} // namespace material_runtime
} // namespace

// After the presentation adapter's install (its child owner and gate-functions table exist): the readers this needs.
void kiln_tools_material_start(bool lifecycle) {
    using namespace material_runtime;
    started.store(false,std::memory_order_release);producer.clear();reset_cadence();
    reported.store(~uint64_t(0));readiness.store(Readiness::NoWorld);unknown_players.store(0);client_stopping.store(false);
    {KilnSessionInfo s{};s.size=sizeof s;pre_step.store(api->session&&api->session(&s)==KILN_OK?s.steps[KILN_WORLD_SERVER]:0);pre_lost.store(false);}
    const char* missing=nullptr;uint32_t reason=KILN_CAP_REASON_SERVICE_MISSING;
    // The family registry this observes is published only where the build record qualifies tools.presentation (an
    // unqualified client still installs the ammo half of this adapter, so this is checked here too).
    const bool qualified=feature_on("qualified/tools.presentation");
    players_api=static_cast<const KilnPlayersApi*>(api->service({KILN_PLAYERS_SERVICE,sizeof(KILN_PLAYERS_SERVICE)-1},KILN_PLAYERS_VERSION));
    items_api=static_cast<const KilnItemsApi*>(api->service({KILN_ITEMS_SERVICE,sizeof(KILN_ITEMS_SERVICE)-1},1));
    stations_api=static_cast<const KilnStationsApi*>(api->service({KILN_STATIONS_SERVICE,sizeof(KILN_STATIONS_SERVICE)-1},KILN_STATIONS_VERSION));
    if(!qualified) {
        reason=KILN_CAP_REASON_POLICY;missing="this game build is not qualified for tools.presentation: no tool family is published here";
    }
    else if(!(KILN_TOOLS_MATERIAL_HAS(players_api,status)&&KILN_TOOLS_MATERIAL_HAS(players_api,list)&&KILN_TOOLS_MATERIAL_HAS(players_api,get)&&
         KILN_TOOLS_MATERIAL_HAS(players_api,position)&&KILN_TOOLS_MATERIAL_HAS(players_api,raw_slot)))
        missing="kiln.players (status, list, get, position, raw_slot) is not here";
    else if(!(KILN_TOOLS_MATERIAL_HAS(items_api,read)&&KILN_TOOLS_MATERIAL_HAS(items_api,status)))missing="kiln.items read or status is not here";
    else if(!(KILN_TOOLS_MATERIAL_HAS(stations_api,status)&&KILN_TOOLS_MATERIAL_HAS(stations_api,base_at_position)&&
              KILN_TOOLS_MATERIAL_HAS(stations_api,base_storage)))missing="kiln.stations (status, base_at_position, base_storage) is not here";
    else {
        reason=KILN_CAP_REASON_SYMBOL_MISSING;
        if(!feature_on("world.lifecycle"))missing="world.lifecycle is off: the tools service's server-world Pre does not run";
        else if(!lifecycle){reason=KILN_CAP_REASON_FAULTED;missing="the server-world tick or world subscription failed";}
        else if(!feature_on("players.records")||!feature_on("players.admin"))
            missing="the game's player records or BasicPlayerInfos (players.records, players.admin) do not resolve on this build";
        else if(!feature_on("items.read"))missing="the inventory reader (items.read) does not resolve on this build";
        else if(!feature_on("stations.read"))missing="the game's bases (stations.read) do not resolve on this build";
        else if(!gf_api||!kiln::gate::functions::world::getComponent::is_resolved(gf_api))missing="GetComponent is not resolved";
        else if(!held_actionbar_offset(api,sizeof(HeldSelection),actionbar_offset)||!terrain_selection_offset(api,sizeof(HeldSelection),terrain_offset))
            missing="SlotSelection.actionbarSlotSelection.index or .materialSelection.terrainMaterialItemId is not inside the copied 216 bytes on this build";
    }
    if(missing){start_reason.store(reason);start_why.store(missing);return;}
    start_reason.store(KILN_CAP_REASON_NONE);start_why.store("");
    started.store(true,std::memory_order_release);
}
// Before the presentation adapter's teardown: no publication outlives it.
void kiln_tools_material_stop() {
    using namespace material_runtime;
    started.store(false,std::memory_order_release);producer.clear();
    start_reason.store(KILN_CAP_REASON_SYMBOL_MISSING);start_why.store("per-player material observation has stopped");
}
// Client-only world changes have no server Pre to refresh the row. STOPPING is sent before the pointer is cleared.
void kiln_tools_material_client(bool stopping) {
    material_runtime::client_stopping.store(stopping);
    report_caps();
}
// tools.cpp: the server world's Pre (world), and a server world event (0). Tick thread.
void kiln_tools_material_world(uintptr_t world) {
    using namespace material_runtime;
    if(!started.load(std::memory_order_acquire))return;
    if(KilnSessionInfo s{};world&&api->session) { // Pre (a world event passes 0)
        s.size=sizeof s;
        if(api->session(&s)==KILN_OK){pre_step.store(s.steps[KILN_WORLD_SERVER],std::memory_order_release);pre_lost.store(false);}
    }
    try {
        uint64_t step=0;const uint64_t session=world?server_session(&step,world):0;
        uint32_t count=0;uint64_t seen=0;
        if(session){std::lock_guard lock(gate);count=uint32_t(registrations.size());seen=next_handle;}
        const auto ready=session?readers(world):Readiness::NoWorld;
        readiness.store(ready);
        if(ready!=Readiness::Ready||!count) {
            // No server world (or a world event): nothing is current. No family: nothing anyone can ask for.
            producer.clear();reset_cadence();unknown_players.store(0,std::memory_order_relaxed);
        } else {
            const bool changed=!families_known.load(std::memory_order_relaxed)||count!=families_count.load(std::memory_order_relaxed)||
                seen!=families_seen.load(std::memory_order_relaxed);
            families_known.store(true,std::memory_order_relaxed);families_count.store(count,std::memory_order_relaxed);
            families_seen.store(seen,std::memory_order_relaxed);
            GameSources source(world);
            if(changed||steps.fetch_add(1,std::memory_order_relaxed)+1>=material::refresh_every_steps) {
                steps.store(0,std::memory_order_relaxed);
                const auto pass=producer.refresh(session,step,families_generation(seen,count),source,families);
                passes.fetch_add(1,std::memory_order_relaxed);
                unknown_players.store(pass.unknown,std::memory_order_relaxed);
                if(!pass.players){readiness.store(Readiness::Players);reset_cadence();}
            } else if(!producer.revalidate(source)) {
                readiness.store(Readiness::Players);reset_cadence();
            }
        }
    } catch(...) {producer.clear();reset_cadence();unknown_players.store(0);readiness.store(Readiness::NoWorld);}
    report_if_changed();
}
KilnResult kiln_tools_material_read(KilnEntity actor,uint32_t tool,KilnToolMaterialSnapshot* out) {
    using namespace material_runtime;
    if(!actor||!tool)return KILN_ERR_INVALID_ARGUMENT;
    if(!started.load(std::memory_order_acquire))return KILN_ERR_UNAVAILABLE;
    try {
        // Without Pre nothing else reports the row again: the first call that notices does, on its own thread.
        if(pre_stopped()) {if(!pre_lost.exchange(true))report_caps();return KILN_ERR_UNAVAILABLE;}
        if(readiness.load()!=Readiness::Ready)return KILN_ERR_UNAVAILABLE;
        material::Now now;
        now.session=server_session(&now.step);now.families=families_generation();
        if(!now.session)return KILN_ERR_UNAVAILABLE;
        KilnPlayer p{};p.size=sizeof p;
        if(players_api->get(actor,&p)==KILN_OK&&p.state==KILN_PLAYER_IN_GAME&&(p.flags&KILN_PLAYER_FROM_RECORDS))
            now.player=material::Player{p.entity,p.slot,p.handle,p.account_id,false,p.joined_step};
        Snapshot value;
        auto result=producer.read(actor,tool,now,families,value);
        // A define or remove during the read: the rows may not be the family the publication was read against.
        if(result==material::ReadResult::Ok&&(!started.load()||readiness.load()!=Readiness::Ready||
           families_generation()!=now.families||server_session(nullptr)!=now.session))result=material::ReadResult::Unavailable;
        switch(result) {
        case material::ReadResult::Ok: break;
        case material::ReadResult::Invalid: return KILN_ERR_INVALID_ARGUMENT;
        case material::ReadResult::NotFound: return KILN_ERR_NOT_FOUND;
        default: return KILN_ERR_UNAVAILABLE;
        }
        static_assert(sizeof(value.rows)/sizeof(value.rows[0])==sizeof(out->rows)/sizeof(out->rows[0]));
        static_assert(sizeof(KilnToolMaterialSnapshot)==sizeof(Snapshot)&&sizeof(KilnToolMaterialRow)==sizeof(MaterialRow));
        if(value.count>material_capacity)return KILN_ERR_UNAVAILABLE;
        out->count=value.count;out->session=value.session;out->revision=value.revision;out->actor=value.actor;out->tool=value.tool;
        out->selected_item=value.selected_item;out->selected_material=value.selected_material;
        for(uint32_t i=0;i<value.count;++i) {
            const auto& from=value.rows[i];auto& to=out->rows[i];
            to.item=from.item;to.terrain_material=from.material;to.voxels_per_item=from.voxels_per_item;to.reserved=0;
            to.backpack=from.backpack;to.magic_chests=from.magic_chests;
        }
        return KILN_OK;
    } catch(...) {
        const auto size=out->size;*out={};out->size=size;return KILN_ERR_UNAVAILABLE;
    }
}
static void report_material_row(const KilnCapsApi* caps,KilnOwner owner,bool online,bool enabled,bool pres_qualified) {
    using namespace material_runtime;
    KilnSessionInfo s{};s.size=sizeof s;
    const bool session_ok=api&&api->session&&api->session(&s)==KILN_OK;
    uint32_t state=KILN_CAP_UNAVAILABLE,reason=KILN_CAP_REASON_NONE;std::string why;
    if(!online){reason=KILN_CAP_REASON_OFFLINE;why="no game in this process";}
    else if(!enabled){reason=KILN_CAP_REASON_POLICY;why="hooks are disabled by the build policy";}
    else if(session_ok&&s.state==KILN_SESSION_REMOTE&&!client_stopping.load()) {
        // A joined client has no server world. A hosting client runs one and observes like a dedicated server: the player
        // records, BasicPlayerInfos and bases are shared server.d definitions its build records resolve too.
        reason=KILN_CAP_REASON_WRONG_SIDE;why="joined to another machine's world: its host or dedicated server observes each player's supplies";
    }
    else if(!pres_qualified){reason=KILN_CAP_REASON_POLICY;why="this game build is not qualified for tools.presentation: no tool family is published here";}
    else if(!started.load(std::memory_order_acquire)) {
        reason=start_reason.load();if(reason==KILN_CAP_REASON_NONE)reason=KILN_CAP_REASON_SYMBOL_MISSING;
        const char* text=start_why.load();why=text?text:"";
    }
    else if(pre_lost.load()) {
        reason=KILN_CAP_REASON_FAULTED;
        why="the server world's tick handler that reads each player's supplies no longer runs (kiln.log names the fault); "
            "nothing is observed until the game or server starts again";
    }
    else if(!session_ok||!s.worlds[KILN_WORLD_SERVER]||(s.state!=KILN_SESSION_DEDICATED&&s.state!=KILN_SESSION_HOST)){state=KILN_CAP_PENDING;reason=KILN_CAP_REASON_SESSION;why="no server world yet";}
    else {
        const auto ready=readiness.load();
        if(ready!=Readiness::Ready) {
            state=KILN_CAP_PENDING;reason=KILN_CAP_REASON_SESSION;
            why=ready==Readiness::Players?"waiting for the server world's player records, BasicPlayerInfos and positions":
                ready==Readiness::Items?"waiting for the server world's inventory reader":
                ready==Readiness::Bases?"waiting for the server world's bases":"waiting for the server world's Pre";
        } else if(producer.nobody_served()) {
            // The readers work, but no in-game player has an observation (no full read, or none yet since the login or access
            // changed): AVAILABLE would promise a count that no call returns. The next refresh tries again.
            state=KILN_CAP_PENDING;reason=KILN_CAP_REASON_SESSION;
            try {
                why="waiting for a full read of any in-game player's supplies; players left unpublished by the last refresh: "+
                    std::to_string(unknown_players.load(std::memory_order_relaxed));
            } catch(...) {why.clear();}
        } else {
            state=KILN_CAP_AVAILABLE;
            try {
                // A player whose backpack, base, base list or a container could not be read in full on the last pass
                // (that player's snapshot refuses until a later pass reads everything).
                why="backpack and the Magic chests of the player's base, each read in full on the server world's Pre; "
                    "players left unpublished by the last refresh: "+std::to_string(unknown_players.load(std::memory_order_relaxed));
            } catch(...) {why.clear();}
        }
    }
    caps->report(owner,{"tools.material_snapshot",23},state,reason,{why.data(),why.size()});
}
// presentation's report_caps: the tools.material_snapshot row (any thread). A hosting client's main thread reports too:
// what changed while this report was on its way is reported after it, so an older answer is never the last one.
void kiln_tools_material_report(const KilnCapsApi* caps,KilnOwner owner,bool online,bool enabled,bool pres_qualified) {
    using namespace material_runtime;
    if(!caps||!caps->report)return;
    for(uint64_t key=row_key();;) {
        report_material_row(caps,owner,online,enabled,pres_qualified);
        reported.store(key);
        const uint64_t now=row_key();
        if(now==key)return;
        key=now;
    }
}
#undef KILN_TOOLS_MATERIAL_HAS
