// SPDX-License-Identifier: MIT
// The whole kiln.visuals service from kiln_plugin_main on, against fake core services, in the order a game starts it:
// services are made ready in file-name order, so kiln-visuals.dll's on_ready runs before kiln-world.dll's, and
// world.ecs_read comes on afterwards, reported by kiln-world on the same thread. Nothing here calls into the service
// but its plugin main, its on_ready and on_unload, what it subscribed, and the table it registered.
// One scenario per process (argv[1]): the service keeps its state for the life of the process.
// The scenarios "host" and "joined" go on into the game's drawing program: a stack frame, scene, model manager and mesh
// loader laid out with the offsets sigdb has for the newest client build (chain_offsets.inc, made by ready_test.sh).
#undef NDEBUG
#include <algorithm>
#include <array>
#include <cassert>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <functional>
#include <map>
#include <memory>
#include <set>
#include <string>
#include <string_view>
#include <utility>
#include <thread>
#include <vector>

#include "game_functions/render.g.h"
#include "game_functions/visuals.g.h"
#include "game_functions/world.g.h"
#include "kiln_api.h"
#include "services/kiln_caps.h"
#include "services/kiln_client.h"
#include "services/kiln_gamedata.h"
#include "services/kiln_gate_functions.h"
#include "services/kiln_hooks.h"
#include "services/kiln_types.h"
#include "services/kiln_visuals.h"
#include "services/kiln_world.h"

#include "../seh.h"

namespace gf = kiln::gate::functions;
using ModelTap = gf::visuals::dynamicRenderModel::tap_creatureModel;
using HideTap = gf::visuals::dynamicRenderModel::tap_attachmentHide;

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info);

namespace kvis::seh {
bool copy_in(uintptr_t addr, void* dst, size_t n) {
    std::memcpy(dst, reinterpret_cast<const void*>(addr), n);
    return true;
}
bool copy_out(uintptr_t addr, const void* src, size_t n) {
    std::memcpy(reinterpret_cast<void*>(addr), src, n);
    return true;
}
}  // namespace kvis::seh

namespace {

constexpr KilnOwner kVisuals = 7, kWorld = 8, kMod = 100;
constexpr uint32_t kCreature = 8000;
constexpr uint8_t kTemplate[16] = {0xaa, 1}, kOwnModel[16] = {0x11, 2}, kChosenModel[16] = {0x33, 3};
constexpr uintptr_t kModelChanged = 0x30cbf3;
const std::string kRow = "visuals.creature_model", kDrawRow = "visuals.attachment_draw";
const std::map<std::string, int64_t> kOffsets = {
#include "chain_offsets.inc"
};
size_t offset(const char* name) { return static_cast<size_t>(kOffsets.at(name)); }

KilnStr str(const char* s) { return KilnStr{s, std::strlen(s)}; }
std::string text_of(KilnStr s) { return s.ptr ? std::string(s.ptr, s.len) : std::string(); }

// ---- kiln.caps: rows, and subscribers told on the reporting thread after a change readers can see ----
struct Row {
    uint32_t state = 0, reason = 0;
    std::string text;
    bool operator==(const Row&) const = default;
};
struct Sub {
    KilnHandle handle;
    KilnCapsChangedFn fn;
    void* user;
};
std::map<std::string, Row>& g_rows = *new std::map<std::string, Row>;
std::set<std::string>& g_held = *new std::set<std::string>;  // held by the client gate: its row wins over any report
std::vector<Sub>& g_subs = *new std::vector<Sub>;
std::function<void(const std::string&, uint32_t)>& g_before_row = *new std::function<void(const std::string&, uint32_t)>;
KilnHandle g_next_sub = 1;
KilnCapsApi g_caps{};

void fake_caps() {
    g_caps.header = {sizeof g_caps, KILN_CAPS_VERSION};
    g_caps.report = [](KilnOwner, KilnStr name, uint32_t state, uint32_t reason, KilnStr text) -> KilnResult {
        const std::string n = text_of(name);
        if (g_held.count(n)) return KILN_OK;
        if (g_before_row) g_before_row(n, state);
        const Row row{state, reason, text_of(text)};
        if (const auto it = g_rows.find(n); it != g_rows.end() && it->second == row) return KILN_OK;
        g_rows[n] = row;
        KilnCapRow r{};
        r.size = sizeof r;
        r.state = state;
        r.reason = reason;
        r.name = name;
        r.text = text;
        const auto subs = g_subs;
        for (const Sub& s : subs) s.fn(&r, KILN_CAP_CHANGE_SET, s.user);
        return KILN_OK;
    };
    g_caps.find = [](KilnStr name, KilnCapRow* out) -> KilnResult {
        static const std::string gate = std::string(KILN_CAP_GATE_TEXT) + "a check";
        const std::string n = text_of(name);
        if (g_held.count(n)) {
            out->state = KILN_CAP_UNAVAILABLE;
            out->reason = KILN_CAP_REASON_POLICY;
            out->text = KilnStr{gate.data(), gate.size()};
            return KILN_OK;
        }
        const auto it = g_rows.find(n);
        if (it == g_rows.end()) return KILN_ERR_NOT_FOUND;
        out->state = it->second.state;
        out->reason = it->second.reason;
        out->text = KilnStr{it->second.text.data(), it->second.text.size()};
        return KILN_OK;
    };
    g_caps.subscribe = [](KilnOwner owner, KilnCapsChangedFn fn, void* user, KilnHandle* out) -> KilnResult {
        assert(owner == kVisuals && fn);
        g_subs.push_back({g_next_sub, fn, user});
        if (out) *out = g_next_sub;
        ++g_next_sub;
        return KILN_OK;
    };
    g_caps.unsubscribe = [](KilnHandle handle) -> KilnResult {
        return std::erase_if(g_subs, [&](const Sub& s) { return s.handle == handle; }) ? KILN_OK : KILN_ERR_NOT_FOUND;
    };
}

Row row(const std::string& name) {
    assert(g_rows.count(name));
    return g_rows.at(name);
}
bool is(const std::string& name, uint32_t state, uint32_t reason) {
    const Row r = row(name);
    if (r.state == state && r.reason == reason) return true;
    std::fprintf(stderr, "row %s: state %u reason %u (%s), wanted %u %u\n", name.c_str(), r.state, r.reason,
                 r.text.c_str(), state, reason);
    return false;
}
bool on(const std::string& name) { return is(name, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE); }
bool waits(const std::string& name) { return is(name, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING); }

// ---- which worlds run, and which thread this is ----
enum class On { ServerStep, ClientStep, Elsewhere };
On g_on = On::ServerStep;
bool g_server_world = true, g_client_world = true;  // a host has both; a joined player only the client's
bool g_one_thread = false;  // this game hosted before, and the last server world's thread steps the client world now
bool server_thread() { return g_on == On::ServerStep || (g_one_thread && g_on == On::ClientStep); }
bool world_thread(uint32_t kind) {
    return kind == KILN_WORLD_SERVER ? server_thread() : kind == KILN_WORLD_CLIENT && g_on == On::ClientStep;
}

// ---- kiln.world ----
uint32_t g_ecs = 0;  // what capabilities() answers
KilnWorldApi g_world{};

void fake_world() {
    g_world.header = {sizeof g_world, KILN_WORLD_VERSION};
    g_world.capabilities = [] { return g_ecs; };
    // counts every start and stop: not 0 again after a world ended
    g_world.game_world_session = [](uint32_t kind) { return kind == KILN_WORLD_CLIENT ? uint64_t{5} : uint64_t{2}; };
    g_world.entity_open = [](KilnOwner, uint64_t, uint32_t kind, uint64_t, KilnEntity e, KilnObjectRef* ref) -> KilnResult {
        if (!(g_ecs & KILN_WORLD_CAP_ECS_READ)) return KILN_ERR_UNAVAILABLE;
        if (kind == KILN_WORLD_SERVER ? !g_server_world : !g_client_world) return KILN_ERR_NOT_FOUND;
        ref->entity = e;
        return KILN_OK;
    };
    g_world.ecs_template_uuid = [](KilnOwner, const KilnObjectRef*, uint8_t* guid) -> KilnResult {
        std::memcpy(guid, kTemplate, 16);
        return KILN_OK;
    };
    g_world.ecs_snapshot = [](KilnOwner, const KilnObjectRef*, uint32_t, void*, uint32_t, uint32_t*) -> KilnResult {
        return KILN_ERR_NOT_FOUND;
    };
}
// kiln-world's own on_ready (ecs_prod_ready): the bits first, then the row, on the boot thread.
void world_ecs_read(bool available) {
    g_ecs = available ? KILN_WORLD_CAP_ECS_READ : 0;
    g_caps.report(kWorld, str("world.ecs_read"), available ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                  available ? KILN_CAP_REASON_NONE : KILN_CAP_REASON_SYMBOL_MISSING,
                  str(available ? "entity and component reads from any thread" : "entity reads report unavailable"));
}

// ---- kiln.gate.functions: what this test's parts of the service use is resolved, everything else is not ----
struct Tap {
    KilnHandle handle;
    uint32_t func, tap;
    KilnGameTapFn fn;
    void* user;
    KilnGameFuncDestroyFn destroy;
    KilnGameFuncDisabledFn disabled;
};
std::vector<Tap>& g_taps = *new std::vector<Tap>;
KilnHandle g_next_tap = 1;
uint32_t g_drawing = kCreature;  // the creature the fake program is on
int g_tap_refusals = 0;          // this many installs find a game thread that cannot be checked
int g_tap_tries = 0;
KilnResult g_tap_fault = KILN_OK;  // what an install that is not refused comes back with
bool g_model_calls = false;      // acquireModel and releaseModel are resolved (the scenarios that draw)
KilnResult game_call(uint32_t id, KilnCallFrame* frame);  // the drawing scenarios' game functions
KilnGateFunctionsApi g_gate{};

void fake_gate() {
    g_gate.header = {sizeof g_gate, KILN_GATE_FUNCTIONS_VERSION};
    g_gate.state = [](uint32_t id) -> uint32_t {
        return id == gf::world::currentEntityId::kStableId || id == gf::render::outlineInstance::kStableId ||
                       (g_model_calls && (id == gf::visuals::acquireModel::kStableId ||
                                          id == gf::visuals::releaseModel::kStableId))
                   ? KILN_GF_STATE_RESOLVED : 0u;
    };
    g_gate.tap_state = [](uint32_t id, uint32_t tap) -> uint32_t {
        return id == gf::visuals::dynamicRenderModel::kStableId &&
                       (tap == ModelTap::kTapIndex || tap == HideTap::kTapIndex)
                   ? KILN_GF_STATE_RESOLVED : 0u;
    };
    g_gate.subscribe_tap = [](KilnOwner, const KilnGameFuncTapDesc* d, KilnGameTapFn fn, void* user,
                              KilnHandle* out) -> KilnResult {
        ++g_tap_tries;
        if (g_tap_refusals > 0) {
            --g_tap_refusals;
            return static_cast<KilnResult>(KILN_HOOKS_ERR_UNCHECKED);
        }
        if (g_tap_fault != KILN_OK) return g_tap_fault;
        g_taps.push_back({g_next_tap, d->func_id, d->tap_index, fn, user, d->destroy_user, d->on_disabled});
        *out = g_next_tap++;
        return KILN_OK;
    };
    g_gate.unsubscribe = [](KilnHandle handle) -> KilnResult {
        for (auto it = g_taps.begin(); it != g_taps.end(); ++it)
            if (it->handle == handle) {
                if (it->destroy) it->destroy(it->user);
                g_taps.erase(it);
                return KILN_OK;
            }
        return KILN_ERR_NOT_FOUND;
    };
    g_gate.call = [](KilnOwner, uint32_t id, KilnCallFrame* frame) -> KilnResult {
        if (id != gf::world::currentEntityId::kStableId) return game_call(id, frame);
        *reinterpret_cast<uint32_t*>(static_cast<uintptr_t>(frame->gpr[1])) = g_drawing;
        frame->rax = frame->gpr[1];
        return KILN_OK;
    };
}
const Tap* model_tap() {
    for (const Tap& t : g_taps)
        if (t.func == gf::visuals::dynamicRenderModel::kStableId && t.tap == ModelTap::kTapIndex) return &t;
    return nullptr;
}

// ---- kiln.types (the slot attachment layout attachment_draw needs), kiln.gamedata, kiln.client ----
struct Type {
    uint8_t kind;
    uint32_t size;
    const Type* base;
    std::vector<std::pair<const char*, std::pair<uint64_t, const Type*>>> fields;
};
const Type kU8{KILN_TYPE_U8, 1, nullptr, {}}, kU32{KILN_TYPE_U32, 4, nullptr, {}};
const Type kBase{KILN_TYPE_STRUCT, 8, nullptr, {{"attachedToEntityId", {0, &kU32}}, {"attachmentSlot", {4, &kU8}}}};
const Type kServerSlot{KILN_TYPE_STRUCT, 8, &kBase, {}}, kClientSlot{KILN_TYPE_STRUCT, 8, &kBase, {}};
const Type kSlots{KILN_TYPE_ENUM, 1, nullptr, {{"HandR", {1, nullptr}}}};
const Type* type_of(const KilnType* t) { return reinterpret_cast<const Type*>(t); }
const KilnType* handle_of(const Type* t) { return reinterpret_cast<const KilnType*>(t); }
KilnTypesApi g_types{};
KilnGamedataApi g_gamedata{};
KilnClientApi g_client{};
KilnVisualsApi const* g_visuals = nullptr;
// run once in the middle of the next template lookup, which a change request makes before it stores its rows
std::function<void()>& g_during_lookup = *new std::function<void()>;

void fake_data() {
    g_types.header = {sizeof g_types, KILN_TYPES_VERSION};
    g_types.type_by_name = [](KilnStr name) -> const KilnType* {
        const std::string n = text_of(name);
        if (n == "keen::ecs::SlotAttachmentBase") return handle_of(&kBase);
        if (n == "keen::ecs::ServerSlotAttachment") return handle_of(&kServerSlot);
        if (n == "keen::ecs::SlotAttachment") return handle_of(&kClientSlot);
        if (n == "keen::AttachmentSlot") return handle_of(&kSlots);
        return nullptr;
    };
    g_types.type_info = [](const KilnType* t, KilnTypeInfo* out) -> KilnResult {
        if (!t) return KILN_ERR_NOT_FOUND;
        out->kind = type_of(t)->kind;
        out->type_size = type_of(t)->size;
        out->inner = type_of(t)->base ? handle_of(type_of(t)->base) : nullptr;
        out->field_count = static_cast<uint32_t>(type_of(t)->fields.size());
        return KILN_OK;
    };
    g_types.type_field = [](const KilnType* t, uint32_t i, KilnTypeField* out) -> KilnResult {
        const auto& f = type_of(t)->fields.at(i);
        out->name = str(f.first);
        out->offset = f.second.first;
        out->type = handle_of(f.second.second);
        return KILN_OK;
    };
    g_types.type_enum = [](const KilnType* t, uint32_t i, KilnStr* name, int64_t* value) -> KilnResult {
        const auto& f = type_of(t)->fields.at(i);
        *name = str(f.first);
        *value = static_cast<int64_t>(f.second.first);
        return KILN_OK;
    };
    g_gamedata.header = {sizeof g_gamedata, KILN_GAMEDATA_VERSION};
    g_gamedata.find = [](uint32_t, KilnStr, KilnGdEntry* out) -> KilnResult {
        std::memcpy(out->guid, kTemplate, 16);
        out->id = 1;
        return KILN_OK;
    };
    g_gamedata.get = [](uint32_t, uint32_t, KilnStr, KilnContentValue* out, KilnContentValue*) -> KilnResult {
        if (const auto meanwhile = std::exchange(g_during_lookup, nullptr)) meanwhile();
        // the game data belongs to the world that drives the mods: the server's on a host, else the client's
        if (!world_thread(g_server_world ? KILN_WORLD_SERVER : KILN_WORLD_CLIENT)) return KILN_ERR_WRONG_THREAD;
        out->type = KILN_CV_GUID;
        std::memcpy(out->guid, kOwnModel, 16);
        return KILN_OK;
    };
    g_client.header = {sizeof g_client, KILN_CLIENT_VERSION};
    g_client.state = [](KilnClientState* s) -> KilnResult {
        s->side = KILN_SIDE_CLIENT;
        s->session = g_server_world ? KILN_SESSION_HOST : KILN_SESSION_REMOTE;
        s->client_session = 3;
        return KILN_OK;
    };
}

// ---- the plugin ----
uint32_t g_side = KILN_SIDE_CLIENT;
bool g_qualified = true;  // qualified/visuals.creature_model
KilnApi g_api{};
KilnPluginInfo g_info{};
std::vector<std::pair<KilnTaskFn, void*>>& g_posted = *new std::vector<std::pair<KilnTaskFn, void*>>;  // to the client world

const void* service(KilnStr key, uint32_t) {
    const std::string name = text_of(key);
    if (name == KILN_CAPS_SERVICE) return &g_caps;
    if (name == KILN_WORLD_SERVICE) return &g_world;
    if (name == KILN_GATE_FUNCTIONS_SERVICE) return &g_gate;
    if (name == KILN_TYPES_SERVICE) return &g_types;
    if (name == KILN_GAMEDATA_SERVICE) return &g_gamedata;
    if (name == KILN_CLIENT_SERVICE) return &g_client;
    return nullptr;
}

// kiln_plugin_main, then on_ready: what has happened to kiln-visuals when kiln-world's on_ready is still to come.
void start() {
    fake_caps();
    fake_world();
    fake_gate();
    fake_data();
    g_api.abi_version = KILN_ABI_VERSION;
    g_api.size = sizeof g_api;
    g_api.service = &service;
    g_api.side = [] { return g_side; };
    g_api.log = [](KilnOwner, int32_t, KilnStr line) {
        std::fprintf(stderr, "  log: %.*s\n", static_cast<int>(line.len), line.ptr);
    };
    g_api.feature = [](KilnStr name) {
        const std::string n = text_of(name);
        return (n == "qualified/visuals.creature_model" && g_qualified) || n == "qualified/visuals.attachment_draw" ||
               (n == "qualified/visuals.creature_model_loading" && g_model_calls);
    };
    g_api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        static const std::map<std::string, int64_t> values = {
            {"visuals/drm.component", 0},  {"visuals/drm.scene", 0xf8}, {"visuals/inst.model", 8},
            {"visuals/model.guid", 0},     {"visuals/model.ready", 16}, {"outline/scene.renderer", 8},
            {"visuals/scene.models", 16},
        };
        const auto& from = g_model_calls ? kOffsets : values;
        const auto it = from.find(text_of(name));
        if (it == from.end()) return KILN_ERR_NOT_FOUND;
        *out = it->second;
        return KILN_OK;
    };
    g_api.symbol = [](KilnStr name, uintptr_t* out) -> KilnResult {
        if (text_of(name) != "visuals/ModelChanged") return KILN_ERR_NOT_FOUND;
        *out = kModelChanged;
        return KILN_OK;
    };
    g_api.server_world = [] { return g_server_world ? uintptr_t{0x5000} : uintptr_t{0}; };
    g_api.on_tick_thread = &server_thread;
    g_api.on_world_thread = &world_thread;
    g_api.subscribe_world = [](KilnOwner, KilnWorldEventFn, void*, KilnHandle*) -> KilnResult { return KILN_OK; };
    g_api.subscribe_world_tick = [](KilnOwner, uint32_t, int32_t, KilnTickFn, void*, KilnHandle*) -> KilnResult {
        return KILN_ERR_UNAVAILABLE;
    };
    g_api.post_world = [](KilnOwner owner, uint32_t kind, KilnTaskFn fn, void* user) -> KilnResult {
        assert(owner == kVisuals && kind == KILN_WORLD_CLIENT && fn);
        g_posted.push_back({fn, user});
        return KILN_OK;
    };
    g_api.register_service = [](KilnOwner, KilnStr name, const void* table) -> KilnResult {
        if (text_of(name) == KILN_VISUALS_SERVICE) g_visuals = static_cast<const KilnVisualsApi*>(table);
        return KILN_OK;
    };
    g_info.size = sizeof g_info;
    assert(kiln_plugin_main(&g_api, kVisuals, &g_info) == KILN_OK && g_visuals && g_info.on_ready && g_info.on_unload);
    g_info.on_ready(g_info.user);
}
// The client world's next step runs what was posted to it; what that posts waits for the step after.
void client_step() {
    const On before = std::exchange(g_on, On::ClientStep);
    for (const auto& [fn, user] : std::exchange(g_posted, {})) fn(user);
    g_on = before;
}
void stop() {
    g_info.on_unload(g_info.user);
    assert(g_subs.empty() && !model_tap());  // the capability subscription and the draw tap are gone
}

// A mod's Creatures.Of(x).Model = ...
KilnResult ask() {
    KilnVisualsCreatureModel r{};
    r.entity_id = kCreature;
    std::memcpy(r.template_guid, kTemplate, 16);
    std::memcpy(r.model_guid, kChosenModel, 16);
    return g_visuals->creature_models(kMod, &r, 1, sizeof r, 0);
}
// Creatures.Of(x).ResetModel(), as Kiln.Visuals sends it: the whole table, now without the creature.
KilnResult take_back() { return g_visuals->creature_models(kMod, nullptr, 0, sizeof(KilnVisualsCreatureModel),
                                                           KILN_VISUALS_CREATURE_MODELS_REPLACE); }
KilnResult state_of(KilnVisualsCreatureModelState* out) {
    *out = {};
    out->size = sizeof *out;
    return g_visuals->creature_model_state(kCreature, out);
}

// The draw program makes the creature's body: true when the linked tap put the chosen model into its two registers.
bool drawn_with_the_chosen_model() {
    const Tap* tap = model_tap();
    assert(tap);
    static uint32_t handle = 0;  // no body yet
    static uint32_t* component = &handle;
    static uintptr_t models_object = 0;
    static uintptr_t renderer[3] = {0, 0, reinterpret_cast<uintptr_t>(&models_object)};  // +16: the model manager
    static uintptr_t scene[2] = {0, reinterpret_cast<uintptr_t>(renderer)};              // +8: the renderer
    static uintptr_t frame[2] = {reinterpret_cast<uintptr_t>(scene), 0};                 // rbp - 8: the RenderScene
    uint64_t lo = 0, hi = 0, chosen_lo = 0, chosen_hi = 0;
    std::memcpy(&lo, kOwnModel, 8);
    std::memcpy(&hi, kOwnModel + 8, 8);
    std::memcpy(&chosen_lo, kChosenModel, 8);
    std::memcpy(&chosen_hi, kChosenModel + 8, 8);
    KilnRegisters regs{};
    regs.r14 = reinterpret_cast<uintptr_t>(&models_object);  // the program's context: any live address
    regs.rsp = reinterpret_cast<uintptr_t>(&component);
    regs.rbp = reinterpret_cast<uintptr_t>(&frame[1]);
    regs.rbx = lo;
    regs.rdi = hi;
    tap->fn(&regs, 0, tap->user);
    return regs.rbx == chosen_lo && regs.rdi == chosen_hi;
}

// ---- the game's drawing program and what it reads, in the game's own layout ----
class Drawing {
    using Bytes = std::vector<uint8_t>;
    using Id = std::array<uint8_t, 16>;
    static constexpr uint32_t kGeneration = 7;

    Bytes stack_ = Bytes(0x400), locals_ = Bytes(0x400), scene_ = Bytes(0x200), renderer_ = Bytes(0x200),
          models_ = Bytes(offset("visuals/models.meshes") + 0x20), loader_ = Bytes(0x400), entries_ = Bytes(0xd0 * 16);
    uint64_t waiting_[1] = {0};
    uint32_t component_ = 0;  // the creature's ModelComponent: the render instance's handle comes first
    std::map<Id, std::unique_ptr<Bytes>> model_;
    std::map<uint32_t, std::unique_ptr<Bytes>> instance_;
    uint32_t next_handle_ = 1;

    template <class T>
    static void put(Bytes& at, size_t offset, T value) {
        assert(offset + sizeof value <= at.size());
        std::memcpy(at.data() + offset, &value, sizeof value);
    }
    template <class T>
    static T get(const Bytes& at, size_t offset) {
        T value;
        std::memcpy(&value, at.data() + offset, sizeof value);
        return value;
    }
    static uintptr_t address(Bytes& b) { return reinterpret_cast<uintptr_t>(b.data()); }
    static Id id_of(const uint8_t* bytes) {
        Id id;
        std::copy_n(bytes, 16, id.begin());
        return id;
    }
    uint8_t* entry(uint32_t index) { return entries_.data() + index * offset("visuals/meshes.stride"); }

public:
    std::set<Id> loading;  // models whose mesh is still being read
    int jumps = 0, creates = 0;

    Drawing() {
        // [rsp + drm.component] -> the component; [rbp + (int8) drm.scene] -> scene -> renderer -> models -> mesh loader
        put(stack_, offset("visuals/drm.component"), reinterpret_cast<uintptr_t>(&component_));
        put(locals_, 0x200 + static_cast<int8_t>(offset("visuals/drm.scene")), address(scene_));
        put(scene_, offset("outline/scene.renderer"), address(renderer_));
        put(renderer_, offset("visuals/scene.models"), address(models_));
        put(models_, offset("visuals/models.meshes"), address(loader_));
        put(loader_, offset("visuals/meshes.entries"), address(entries_));
        put(loader_, offset("visuals/meshes.waiting"), reinterpret_cast<uintptr_t>(&waiting_[0]));
    }

    // 0x103320: the model of a GUID, set up and read when it is asked for the first time; one reference more
    Bytes* acquire(const uint8_t* guid) {
        auto& at = model_[id_of(guid)];
        if (!at) {
            at = std::make_unique<Bytes>(0x100);
            std::memcpy(at->data() + offset("visuals/model.guid"), guid, 16);
            const uint32_t index = static_cast<uint32_t>(model_.size());
            put(*at, offset("visuals/model.mesh"), index | kGeneration << 16);
            entry(index)[offset("visuals/meshes.generation")] = kGeneration;
        }
        put(*at, offset("visuals/model.refs"), get<uint32_t>(*at, offset("visuals/model.refs")) + 1);
        load();
        return at.get();
    }
    // 0x109980: one reference less; the last one frees the model
    void release(const Bytes* model) {
        for (auto it = model_.begin(); it != model_.end(); ++it)
            if (it->second && it->second.get() == model) {
                const uint32_t refs = get<uint32_t>(*it->second, offset("visuals/model.refs"));
                assert(refs > 0);
                put(*it->second, offset("visuals/model.refs"), refs - 1);
                if (refs == 1) it->second = nullptr;
                return;
            }
        assert(!"a model the manager doesn't have");
    }
    uint32_t references(const uint8_t* guid) const {
        const auto it = model_.find(id_of(guid));
        return it == model_.end() || !it->second ? 0 : get<uint32_t>(*it->second, offset("visuals/model.refs"));
    }
    // The model and mesh loaders' own step: everything not listed as loading is done.
    void load() {
        for (auto& [id, m] : model_) {
            if (!m) continue;
            const bool done = !loading.count(id);
            const uint32_t index = get<uint32_t>(*m, offset("visuals/model.mesh")) & 0xffff;
            put(*m, offset("visuals/model.ready"), uint8_t{1});
            entry(index)[offset("visuals/meshes.loads")] = done ? 0 : 1;
            waiting_[0] = done ? waiting_[0] & ~(uint64_t{1} << index) : waiting_[0] | uint64_t{1} << index;
        }
    }
    uint8_t* instance(uint32_t handle) const {
        const auto it = instance_.find(handle);
        return it == instance_.end() ? nullptr : it->second->data();
    }
    bool is(const void* renderer, const void* models) const {
        return (!renderer || renderer == renderer_.data()) && (!models || models == models_.data());
    }

    // dynamic_render_model on the creature, once a frame on the client world's thread, up to its create.
    void frame() {
        const On before = std::exchange(g_on, On::ClientStep);
        load();
        for (int pass = 0;; ++pass) {
            assert(pass < 2 && "a second jump in one pass would never end");
            KilnRegisters regs{};
            regs.r14 = reinterpret_cast<uintptr_t>(this);
            regs.rsp = address(stack_);
            regs.rbp = address(locals_) + 0x200;
            std::memcpy(&regs.rbx, kOwnModel, 8);
            std::memcpy(&regs.rdi, kOwnModel + 8, 8);
            regs.rip = 0x30cca4;
            const KilnRegisters was = regs;
            if (const Tap* tap = model_tap()) tap->fn(&regs, 0, tap->user);
            assert(regs.r14 == was.r14 && regs.rsp == was.rsp && regs.rbp == was.rbp);
            if (regs.rip == kModelChanged) {  // 0x30cbf3: the body goes, and the program comes by the tap again
                ++jumps;
                assert(component_);
                release(reinterpret_cast<const Bytes*>(owner_of(component_)));
                instance_.erase(std::exchange(component_, 0));
                continue;
            }
            assert(regs.rip == was.rip);
            if (!component_) {  // 0xfe9d0 with rbx:rdi
                uint8_t guid[16];
                std::memcpy(guid, &regs.rbx, 8);
                std::memcpy(guid + 8, &regs.rdi, 8);
                Bytes* model = acquire(guid);
                component_ = next_handle_++;
                auto& body = instance_[component_] = std::make_unique<Bytes>(0x1b0);
                put(*body, offset("visuals/inst.model"), reinterpret_cast<uintptr_t>(model->data()));
                ++creates;
            }
            break;
        }
        g_on = before;
    }
    const Bytes* owner_of(uint32_t handle) const { return by_data(get<uintptr_t>(*instance_.at(handle), offset("visuals/inst.model"))); }
    const Bytes* by_data(uintptr_t data) const {
        for (const auto& [id, m] : model_)
            if (m && reinterpret_cast<uintptr_t>(m->data()) == data) return m.get();
        assert(!"a body with a model that was freed");
        return nullptr;
    }
    // What a player sees: the body's model, nothing while its mesh isn't there.
    bool wears(const uint8_t* guid) const {
        if (!component_) return false;
        const Bytes* m = owner_of(component_);
        return !std::memcmp(m->data() + offset("visuals/model.guid"), guid, 16) && !loading.count(id_of(guid));
    }
    void slow(const uint8_t* guid) { loading.insert(id_of(guid)); }
    void loaded(const uint8_t* guid) { loading.erase(id_of(guid)); }
};
Drawing* g_draw_program = nullptr;

KilnResult game_call(uint32_t id, KilnCallFrame* frame) {
    if (!g_draw_program) return KILN_ERR_UNAVAILABLE;
    if (g_on != On::ClientStep) return KILN_ERR_WRONG_THREAD;  // all three belong to the game's main thread
    const auto* first = reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(frame->gpr[0]));
    const auto* second = reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(frame->gpr[1]));
    if (id == gf::render::outlineInstance::kStableId) {
        assert(g_draw_program->is(first, nullptr));
        frame->rax = reinterpret_cast<uintptr_t>(g_draw_program->instance(static_cast<uint32_t>(frame->gpr[1])));
    } else if (id == gf::visuals::acquireModel::kStableId) {
        assert(g_draw_program->is(nullptr, first));
        frame->rax = reinterpret_cast<uintptr_t>(g_draw_program->acquire(second)->data());
    } else if (id == gf::visuals::releaseModel::kStableId) {
        assert(g_draw_program->is(nullptr, first));
        g_draw_program->release(g_draw_program->by_data(reinterpret_cast<uintptr_t>(second)));
    } else {
        return KILN_ERR_UNAVAILABLE;
    }
    return KILN_OK;
}

// ---- scenarios ----

// The players' order: kiln-visuals ready, then kiln-world. Then off and on again.
void late() {
    start();
    assert(waits(kRow) && waits(kDrawRow));
    assert(ask() == KILN_ERR_UNAVAILABLE && !model_tap());
    assert(!g_subs.empty());

    world_ecs_read(true);
    assert(on(kRow) && on(kDrawRow));
    assert(ask() == KILN_OK && model_tap());
    KilnVisualsCreatureModelState s;
    assert(state_of(&s) == KILN_OK && s.state == KILN_VISUALS_MODEL_LOADING);
    assert(drawn_with_the_chosen_model());

    // other rows change nothing here
    g_caps.report(kWorld, str("world.ecs_write"), KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, str("off"));
    assert(on(kRow) && model_tap());

    // off: as with a lost hook, every row goes and the hook with them
    world_ecs_read(false);
    assert(waits(kRow) && waits(kDrawRow));
    assert(!model_tap() && ask() == KILN_ERR_UNAVAILABLE && state_of(&s) == KILN_ERR_UNAVAILABLE);

    // on again: nothing of the old rows is left, and a new one is taken
    world_ecs_read(true);
    assert(on(kRow) && on(kDrawRow) && !model_tap());
    assert(state_of(&s) == KILN_OK && s.state == KILN_VISUALS_MODEL_OWN);
    assert(ask() == KILN_OK && drawn_with_the_chosen_model());
    stop();
}

// kiln.world already reads when on_ready runs: available at once, as before.
void early() {
    g_ecs = KILN_WORLD_CAP_ECS_READ;
    start();
    assert(on(kRow) && on(kDrawRow) && ask() == KILN_OK && drawn_with_the_chosen_model());
    stop();
}

// A fault is for the session: no later capability change clears it.
void fault() {
    start();
    world_ecs_read(true);
    assert(ask() == KILN_OK && model_tap() && model_tap()->disabled);
    const Tap tap = *model_tap();
    tap.disabled(tap.handle, tap.user);  // kiln.gate.functions took the tap out after a fault
    assert(is(kRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED) && ask() == KILN_ERR_UNAVAILABLE);
    world_ecs_read(false);
    assert(is(kRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED));
    world_ecs_read(true);
    assert(is(kRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED) && ask() == KILN_ERR_UNAVAILABLE);
    stop();
}

// The entity reads go while a mod's change is on its way in: nothing of it stays behind.
void midway() {
    start();
    world_ecs_read(true);
    g_during_lookup = [] { world_ecs_read(false); };
    assert(ask() == KILN_ERR_UNAVAILABLE && !model_tap() && !g_during_lookup);
    world_ecs_read(true);
    KilnVisualsCreatureModelState s;
    assert(state_of(&s) == KILN_OK && s.state == KILN_VISUALS_MODEL_OWN);
    stop();
}

// Held by the client gate: stays held.
void held() {
    g_held.insert(kRow);
    start();
    world_ecs_read(true);
    KilnCapRow r{};
    r.size = sizeof r;
    assert(g_caps.find(str(kRow.c_str()), &r) == KILN_OK && r.reason == KILN_CAP_REASON_POLICY);
    assert(!g_rows.count(kRow) && ask() == KILN_ERR_UNAVAILABLE && !model_tap());
    assert(on(kDrawRow));  // the other one is its own decision
    stop();
}

// A build without the verified symbols: stays off for that reason.
void symbols() {
    g_qualified = false;
    start();
    world_ecs_read(true);
    assert(is(kRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING) && ask() == KILN_ERR_UNAVAILABLE);
    assert(on(kDrawRow));  // the subscription doesn't hang on the creature model either
    stop();
}

// Two changes close together may reach the registry in either order: here kiln.world goes off while "available" is on
// its way there. The row must end as what is true.
void reorder() {
    start();
    g_before_row = [](const std::string& name, uint32_t state) {
        if (name != kRow || state != KILN_CAP_AVAILABLE) return;
        g_before_row = nullptr;
        world_ecs_read(false);
    };
    world_ecs_read(true);
    assert(!g_before_row && g_ecs == 0);
    assert(waits(kRow) && ask() == KILN_ERR_UNAVAILABLE);
    stop();
}

// The whole way in a player's game, `mods` being the thread its mods tick on: a choice before the entity reads are on is
// refused and the same one after it is taken; the old body stays until the new model is loaded, then it is swapped in
// one frame; taking the choice back does the same the other way, and no model reference is left over.
void chain(On mods) {
    g_model_calls = true;
    g_on = On::Elsewhere;  // the boot thread
    start();
    g_on = mods;
    assert(ask() == KILN_ERR_UNAVAILABLE);
    g_on = On::Elsewhere;
    world_ecs_read(true);
    assert(on(kRow));

    Drawing game;
    g_draw_program = &game;
    game.frame();
    assert(game.wears(kOwnModel) && game.creates == 1 && !model_tap());

    assert(ask() == KILN_ERR_WRONG_THREAD);  // no other thread may
    g_on = mods;
    game.slow(kChosenModel);
    assert(ask() == KILN_OK && model_tap());
    KilnVisualsCreatureModelState s;
    for (int i = 0; i < 5; ++i) {
        game.frame();
        assert(game.wears(kOwnModel) && !game.jumps && game.references(kChosenModel) == 1);
        assert(state_of(&s) == KILN_OK && s.state == KILN_VISUALS_MODEL_LOADING);
        assert(!std::memcmp(s.own_model, kOwnModel, 16));
    }
    game.loaded(kChosenModel);
    game.frame();
    assert(game.wears(kChosenModel) && game.jumps == 1 && game.creates == 2);
    game.frame();
    assert(state_of(&s) == KILN_OK && s.state == KILN_VISUALS_MODEL_CHOSEN && !std::memcmp(s.drawn_model, kChosenModel, 16));
    for (int i = 0; i < 3; ++i) game.frame();
    assert(game.jumps == 1 && game.creates == 2);
    assert(game.references(kChosenModel) == 1 && game.references(kOwnModel) == 0);  // the body's own

    uint8_t guid[16];  // this fake game data has no props: only that the thread is the right one
    KilnVisualsModelBox box{};
    assert(g_visuals->model_guid(0, str("a_prop"), guid) != KILN_ERR_WRONG_THREAD);
    assert(g_visuals->model_bounds(0, str("a_prop"), &box) != KILN_ERR_WRONG_THREAD);

    assert(take_back() == KILN_OK && model_tap());
    for (int i = 0; i < 4; ++i) game.frame();
    assert(game.wears(kOwnModel) && game.jumps == 2 && game.creates == 3);
    assert(game.references(kOwnModel) == 1 && game.references(kChosenModel) == 0);
    assert(state_of(&s) == KILN_OK && s.state == KILN_VISUALS_MODEL_OWN && !model_tap());
    stop();
}

// A hosted game: the mods tick with the server world, the program draws on the client's thread.
void host() { chain(On::ServerStep); }

// A player who joined a server: there is no server world, and the mods tick with the client's.
void joined() {
    g_server_world = false;
    chain(On::ClientStep);
}

// The same after hosting a world before: the core still knows the last server world's thread, which steps the client now.
void rejoined() {
    g_server_world = false;
    g_one_thread = true;
    chain(On::ClientStep);
}

// A game thread stood in the bytes when the hook went in: the choice waits and the next question tries again. Nothing is
// switched off, neither here nor for hidden attachments.
void busy() {
    start();
    world_ecs_read(true);
    g_tap_refusals = 2;
    assert(ask() == KILN_OK && !model_tap() && g_tap_tries == 1);
    KilnVisualsCreatureModelState s;
    assert(state_of(&s) == KILN_OK && s.state == KILN_VISUALS_MODEL_LOADING && g_tap_tries == 1);  // not in every step
    for (int i = 0; i < 100 && !model_tap(); ++i) {
        std::this_thread::sleep_for(std::chrono::milliseconds(20));
        assert(state_of(&s) == KILN_OK && on(kRow));
    }
    assert(model_tap() && g_tap_tries == 3 && drawn_with_the_chosen_model());

    KilnVisualsAttachmentHide h{};
    h.remaining_ms = 1000;
    KilnVisualsAttachment& a = h.attachment;
    a.size = sizeof a;
    a.parent = kCreature;
    a.child = kCreature + 1;
    a.incarnation = a.parent_incarnation = 1;
    a.session = 1;
    a.slot = 1;
    a.flags = KILN_VISUALS_ATTACH_RIGID;
    std::memcpy(a.template_guid, kTemplate, 16);
    std::memcpy(a.model_guid, kChosenModel, 16);
    g_tap_refusals = 1;
    assert(g_visuals->hide_attachments(kMod, 3, &h, 1) == KILN_ERR_UNAVAILABLE && on(kDrawRow));
    assert(g_visuals->hide_attachments(kMod, 3, &h, 1) == KILN_OK && on(kDrawRow));  // the list is sent again anyway
    stop();
}

// As busy, but nobody asks for the creature's state (a native mod needn't): the client world's steps try again.
void unasked() {
    start();
    world_ecs_read(true);
    g_tap_refusals = 2;
    assert(ask() == KILN_OK && !model_tap() && g_posted.size() == 1);
    client_step();
    assert(!model_tap() && g_tap_tries == 1 && g_posted.size() == 1);  // too early: it waits on
    for (int i = 0; i < 100 && !model_tap(); ++i) {
        std::this_thread::sleep_for(std::chrono::milliseconds(20));
        client_step();
    }
    assert(model_tap() && g_tap_tries == 3 && g_posted.empty() && drawn_with_the_chosen_model());
    stop();
}

// Not now at the first try, a real fault at the second one: off for the session as with a fault at the first, and no
// further try stops the game's threads.
void broken() {
    start();
    world_ecs_read(true);
    g_tap_refusals = 1;
    g_tap_fault = KILN_ERR_INTERNAL;
    assert(ask() == KILN_OK && on(kRow) && g_tap_tries == 1);
    std::this_thread::sleep_for(std::chrono::milliseconds(300));
    KilnVisualsCreatureModelState s;
    assert(state_of(&s) == KILN_ERR_UNAVAILABLE && g_tap_tries == 2);
    assert(is(kRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED) && ask() == KILN_ERR_UNAVAILABLE);
    client_step();
    assert(state_of(&s) == KILN_ERR_UNAVAILABLE && g_tap_tries == 2 && g_posted.empty());
    stop();
}

// A dedicated server says what to draw and reads no client ECS: nothing to wait for, nothing a change takes away.
void server() {
    g_side = KILN_SIDE_SERVER;
    start();
    assert(on(kRow) && ask() == KILN_OK && !model_tap());
    world_ecs_read(true);
    world_ecs_read(false);
    assert(on(kRow) && ask() == KILN_OK);
    assert(is(kDrawRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE));
    stop();
}

}  // namespace

int main(int argc, char** argv) {
    const std::map<std::string, void (*)()> scenarios = {{"late", &late},       {"early", &early},     {"fault", &fault},
                                                         {"held", &held},       {"symbols", &symbols}, {"reorder", &reorder},
                                                         {"midway", &midway},   {"server", &server},   {"host", &host},
                                                         {"joined", &joined},   {"rejoined", &rejoined}, {"busy", &busy},
                                                         {"unasked", &unasked}, {"broken", &broken}};
    assert(argc == 2 && scenarios.count(argv[1]));
    scenarios.at(argv[1])();
    std::printf("visuals-ready %s: PASS\n", argv[1]);
}
