// SPDX-License-Identifier: MIT
// The whole kiln.visuals service from kiln_plugin_main on, against fake core services, in the order a game starts it:
// services are made ready in file-name order, so kiln-visuals.dll's on_ready runs before kiln-world.dll's, and
// world.ecs_read comes on afterwards, reported by kiln-world on the same thread. Nothing here calls into the service
// but its plugin main, its on_ready and on_unload, what it subscribed, and the table it registered.
// One scenario per process (argv[1]): the service keeps its state for the life of the process.
// The scenarios "host" and "joined" go on into the game's drawing program: a stack frame, scene, model manager and mesh
// loader laid out with the offsets sigdb has for the newest client build (chain_offsets.inc, made by ready_test.sh).
// The "once" scenarios draw a creature as static_render_model does, a single time: the drawing program never meets it,
// and only the two programs that run over it every step do, move_model and pose_model_2.
#undef NDEBUG
#include <algorithm>
#include <array>
#include <atomic>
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
#include "services/kiln_assets.h"
#include "services/kiln_caps.h"
#include "services/kiln_client.h"
#include "services/kiln_creature_model.h"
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
std::atomic<uintptr_t> g_fault_addr{0};
bool copy_in(uintptr_t addr, void* dst, size_t n) {
    const uintptr_t bad = g_fault_addr.load(std::memory_order_acquire);
    if (bad && addr == bad) throw 1;
    std::memcpy(dst, reinterpret_cast<const void*>(addr), n);
    return true;
}
bool copy_out(uintptr_t addr, const void* src, size_t n) {
    std::memcpy(reinterpret_cast<void*>(addr), src, n);
    return true;
}
bool run_guarded(void (*fn)(void*), void* ctx, Fault*) {
    try {
        fn(ctx);
        return true;
    } catch (...) {
        return false;
    }
}
}  // namespace kvis::seh

namespace {

constexpr KilnOwner kVisuals = 7, kWorld = 8, kMod = 100;
constexpr uint32_t kCreature = 8000;
constexpr uint8_t kTemplate[16] = {0xaa, 1}, kOwnModel[16] = {0x11, 2}, kChosenModel[16] = {0x33, 3};
constexpr uintptr_t kModelChanged = 0x30cbf3;
const std::string kRow = "visuals.creature_model", kDrawRow = "visuals.attachment_draw";
const std::string kMasksRow = "visuals.body_masks";
constexpr uintptr_t kSelectModelAddr = 0xeb0d50, kSlotMaskAddr = 0xeacd00;
bool g_body_masks = false;
bool g_masks_feature = true;            // false: a game build whose sigdb feature is off
int64_t g_masks_item_slot = 0x104;      // another value: a build whose ItemInfo moved away from what sigdb read
std::atomic<std::thread::id> g_worker_tid{};
std::atomic<int> g_worker_side_effects{0};
struct RawHookRec {
    KilnHandle handle = 0;
    uintptr_t target = 0;
    void* fn = nullptr;
    void* orig = nullptr;
};
std::vector<RawHookRec>& g_raw_hooks = *new std::vector<RawHookRec>;
KilnHandle g_next_raw = 1;
int g_raw_installs = 0;
KilnHooksApi g_hooks_api{};
struct PreSub {
    KilnHandle handle = 0;
    KilnTickFn fn = nullptr;
    void* user = nullptr;
};
std::vector<PreSub>& g_client_pre_subs = *new std::vector<PreSub>;
KilnHandle g_next_pre_sub = 9001;
void* g_fake_select_orig = nullptr;
void* g_fake_mask_orig = nullptr;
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
        if (g_body_masks && std::this_thread::get_id() == g_worker_tid.load(std::memory_order_acquire))
            g_worker_side_effects.fetch_add(1, std::memory_order_relaxed);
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

// What the "once" scenarios count and break in it.
bool g_creature_here = true;  // the creature is in the client world
int g_asked = 0;              // calls into the game and entity reads: what a step costs
int g_passed = 0;             // entities the stages' iterations went over
int g_open_ms = 0;            // how long one entity read takes
KilnResult g_iterate = KILN_OK;
std::string& g_wrap_detail = *new std::string;

// Its program wraps, on the client world's two programs that run over a creature with a model after its drawing.
constexpr const char* kPrograms[] = {"dynamic_render_model", "move_model", "pose_model_2", "static_render_model"};
constexpr int32_t kMove = 1, kPose = 2, kStatic = 3;
KilnResult g_static_wrap = KILN_OK;  // what a stage on static_render_model gets
KilnResult g_move_wrap = KILN_OK;
struct Wrap {
    KilnHandle handle;
    int32_t program, stage;
    KilnWrapStageFn fn;
    void* user;
    uint64_t calls = 0;
};
std::vector<Wrap>& g_wraps = *new std::vector<Wrap>;
KilnHandle g_next_wrap = 1;
bool g_programs_up = true;  // the client world's program table is there
// One slice as a stage gets it, and what the program's iterator holds for an entity of it.
struct Slice {
    std::vector<std::array<uint32_t, 4>> ids;  // the id, then what else the engine keeps per entity (16 B)
    std::function<void*(uint32_t entity, int32_t list, int32_t i, uint32_t* size)> slot;
};
const std::vector<const char*>& declared(int32_t program, int32_t list) {
    static const std::vector<const char*> move_read = {"ModelComponent", "RenderTransform"},
                                          pose_read = {"AnimationGraphComponent2", "ModelComponent"},
                                          static_write = {"ModelComponent"}, scene = {"RenderScene"}, none = {};
    if (list == KILN_GAME_LIST_SYS_WRITE) return scene;
    if (program == kStatic) return list == KILN_GAME_LIST_WRITE ? static_write : none;
    if (list != KILN_GAME_LIST_READ) return none;
    return program == kMove ? move_read : pose_read;
}

void fake_wraps() {
    g_world.game_program_find = [](uint32_t kind, KilnStr name) -> int32_t {
        assert(kind == KILN_WORLD_CLIENT);
        for (int32_t i = 0; g_programs_up && i < 4; ++i)
            if (text_of(name) == kPrograms[i]) return i;
        return -1;
    };
    g_world.game_program_list = [](uint32_t, int32_t program, int32_t list, KilnStr* names, uint32_t capacity) -> int32_t {
        const auto& all = declared(program, list);
        for (uint32_t i = 0; i < all.size() && i < capacity; ++i) names[i] = str(all[i]);
        return static_cast<int32_t>(all.size());
    };
    g_world.game_program_wrap = [](KilnOwner owner, uint32_t kind, int32_t program, int32_t stage, int32_t,
                                   KilnWrapStageFn fn, void* user, KilnHandle* out) -> KilnResult {
        assert(owner == kVisuals && kind == KILN_WORLD_CLIENT && (program == kMove || program == kPose || program == kStatic) && fn);
        if (program == kStatic && g_static_wrap != KILN_OK) return g_static_wrap;
        if (program == kMove && g_move_wrap != KILN_OK) return g_move_wrap;
        g_wraps.push_back({g_next_wrap, program, stage, fn, user});
        *out = g_next_wrap++;
        return KILN_OK;
    };
    g_world.game_program_unwrap = [](KilnHandle handle) -> KilnResult {
        return std::erase_if(g_wraps, [&](const Wrap& w) { return w.handle == handle; }) ? KILN_OK : KILN_ERR_NOT_FOUND;
    };
    g_world.game_wrap_info = [](KilnHandle handle, KilnGameWrapInfo* out) -> KilnResult {
        out->calls = 0;
        for (const Wrap& w : g_wraps)
            if (w.handle == handle) out->calls = w.calls;
        out->state = KILN_WRAP_ACTIVE;
        out->disabled = KILN_WRAP_OK;
        std::snprintf(out->detail, sizeof out->detail, "%s", g_wrap_detail.c_str());
        return KILN_OK;
    };
    g_world.game_slice_iterate = [](KilnGameSlice* s, KilnSliceEntityFn each, void* user) -> KilnResult {
        if (g_iterate != KILN_OK) return g_iterate;
        const auto& slice = *static_cast<Slice*>(s->internal);
        for (uint32_t row = 0; row < s->count; ++row, ++g_passed) {
            uint64_t iter = row;
            if (each(&iter, row, slice.ids[row][0], user)) break;
        }
        return KILN_OK;
    };
    g_world.game_slice_slot = [](KilnGameSlice* s, const uint64_t* iter, int32_t list, int32_t i, uint32_t* size,
                                 uint8_t* writable) -> void* {
        const auto& slice = *static_cast<Slice*>(s->internal);
        *writable = 0;
        return slice.slot(slice.ids.at(*iter)[0], list, i, size);
    };
}

void fake_world() {
    g_world.header = {sizeof g_world, KILN_WORLD_VERSION};
    g_world.capabilities = [] { return g_ecs; };
    // counts every start and stop: not 0 again after a world ended
    g_world.game_world_session = [](uint32_t kind) { return kind == KILN_WORLD_CLIENT ? uint64_t{5} : uint64_t{2}; };
    g_world.entity_open = [](KilnOwner, uint64_t, uint32_t kind, uint64_t, KilnEntity e, KilnObjectRef* ref) -> KilnResult {
        if (!(g_ecs & KILN_WORLD_CAP_ECS_READ)) return KILN_ERR_UNAVAILABLE;
        if (kind == KILN_WORLD_SERVER ? !g_server_world : !g_client_world || (e == kCreature && !g_creature_here))
            return KILN_ERR_NOT_FOUND;
        ++g_asked;
        if (g_open_ms) std::this_thread::sleep_for(std::chrono::milliseconds(g_open_ms));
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
    g_world.register_program_world = [](KilnOwner, uint32_t, const KilnProgramDesc*, KilnHandle*) -> KilnResult {
        return KILN_ERR_UNAVAILABLE;
    };
    g_world.unbind_program_world = [](KilnHandle) -> KilnResult { return KILN_OK; };
    fake_wraps();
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
bool g_piece_calls = false;      // the client's component lookup
bool g_once_calls = false;       // createInstance, removeInstances and what a creature drawn once needs besides
KilnResult game_call(uint32_t id, KilnCallFrame* frame);  // the drawing scenarios' game functions
KilnGateFunctionsApi g_gate{};

void fake_gate() {
    g_gate.header = {sizeof g_gate, KILN_GATE_FUNCTIONS_VERSION};
    g_gate.state = [](uint32_t id) -> uint32_t {
        return id == gf::world::currentEntityId::kStableId || id == gf::render::outlineInstance::kStableId ||
                       (g_model_calls && (id == gf::visuals::acquireModel::kStableId ||
                                          id == gf::visuals::releaseModel::kStableId)) ||
                       (g_piece_calls && id == gf::world::getComponent::kStableId) ||
                       (g_once_calls && (id == gf::render::createInstance::kStableId ||
                                         id == gf::render::removeInstances::kStableId ||
                                         id == gf::render::outlineMarkDirty::kStableId))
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
        ++g_asked;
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
const Type kVisualEqEnum{KILN_TYPE_ENUM, 1, nullptr,
                         {{"BodyPart_Head", {0, nullptr}}, {"BodyPart_Hair", {1, nullptr}},
                          {"BodyPart_EyeBrow", {2, nullptr}}, {"BodyPart_Beard", {3, nullptr}},
                          {"BodyPart_Feet", {14, nullptr}}}};
const Type kEqData{KILN_TYPE_STRUCT, 0x500, nullptr,
                   {{"slot", {0x04, &kU8}}, {"hideMask", {0x1c, &kU32}}, {"visualModels", {0x3bc, &kU32}}}};
const Type kItemInfo{KILN_TYPE_STRUCT, 0x600, nullptr, {{"equipment", {0x100, &kEqData}}}};
const Type kBlendFlags{KILN_TYPE_ENUM, 4, nullptr,
                       {{"Female", {0, nullptr}}, {"Hat", {1, nullptr}}, {"Hood", {2, nullptr}},
                        {"Jaw01", {3, nullptr}}, {"Jaw02", {4, nullptr}}, {"Jaw03", {5, nullptr}},
                        {"Jaw04", {6, nullptr}}, {"Jaw05", {7, nullptr}}, {"Jaw06", {8, nullptr}},
                        {"Jaw07", {9, nullptr}}, {"Jaw08", {10, nullptr}}, {"Jaw09", {11, nullptr}},
                        {"Jaw10", {12, nullptr}}, {"Jaw11", {13, nullptr}}, {"Jaw12", {14, nullptr}},
                        {"Jaw13", {15, nullptr}}, {"Jaw14", {16, nullptr}}, {"Jaw15", {17, nullptr}},
                        {"Jaw16", {18, nullptr}}}};
// keen::RenderModel as far as Kiln reads a model's skeleton: its hierarchy and how many joints its skin has.
const Type kF32{KILN_TYPE_F32, 4, nullptr, {}}, kU16{KILN_TYPE_U16, 2, nullptr, {}}, kBlob{KILN_TYPE_STRUCT, 8, nullptr, {}},
    kReference{KILN_TYPE_STRUCT, 16, nullptr, {}}, kMaterial{KILN_TYPE_STRUCT, 4, nullptr, {}};
const Type kVector{KILN_TYPE_STRUCT, 12, nullptr, {{"x", {0, &kF32}}, {"y", {4, &kF32}}, {"z", {8, &kF32}}}};
const Type kBox{KILN_TYPE_STRUCT, 24, nullptr, {{"min", {0, &kVector}}, {"max", {12, &kVector}}}};
const Type kMesh{KILN_TYPE_STRUCT, 12, nullptr,
                 {{"materialIndex", {0, &kU32}}, {"vertexCount", {4, &kU32}}, {"indexCount", {8, &kU32}}}};
const Type kLod{KILN_TYPE_STRUCT, 8, nullptr, {{"meshOffset", {0, &kU32}}, {"meshCount", {4, &kU32}}}};
constexpr size_t kHierarchyAt = 0x80, kJointsAt = 0x108, kModelBytes = 0x110;
const Type kModelType{KILN_TYPE_STRUCT, kModelBytes, nullptr,
                      {{"boundingBox", {0x10, &kBox}}, {"materials", {0x5c, &kBlob}}, {"meshes", {0x6c, &kBlob}},
                       {"lods", {0x74, &kBlob}}, {"hierarchy", {kHierarchyAt, &kReference}}, {"jointCount", {kJointsAt, &kU16}}}};
const Type* type_of(const KilnType* t) { return reinterpret_cast<const Type*>(t); }
const KilnType* handle_of(const Type* t) { return reinterpret_cast<const KilnType*>(t); }
KilnTypesApi g_types{};
KilnGamedataApi g_gamedata{};
KilnClientApi g_client{};
KilnAssetsApi g_assets{};
// The chosen model's skeleton and joints; the creature's own has skeleton 1 and 4 joints.
struct Bones {
    uint8_t skeleton = 1;
    uint16_t joints = 4;
} g_chosen_bones;
bool g_models_readable = true;
Bones bones_of(const uint8_t* guid) { return std::memcmp(guid, kChosenModel, 16) ? Bones{} : g_chosen_bones; }
KilnVisualsApi const* g_visuals = nullptr;
KilnCreatureModelApi const* g_why = nullptr;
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
        if (g_body_masks) {
            if (n == "keen::VisualEquippedItems") return handle_of(&kVisualEqEnum);
            if (n == "keen::ItemInfo") return handle_of(&kItemInfo);
            if (n == "keen::BlendShapeFlags") return handle_of(&kBlendFlags);
        }
        if (n == "keen::RenderModel") return handle_of(&kModelType);
        if (n == "keen::RenderModelMaterial") return handle_of(&kMaterial);
        if (n == "keen::RenderModelMesh") return handle_of(&kMesh);
        if (n == "keen::RenderModelLod") return handle_of(&kLod);
        if (n == "keen::AxisAlignedBox") return handle_of(&kBox);
        if (n == "keen::Vector3") return handle_of(&kVector);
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
    g_assets.header = {sizeof g_assets, KILN_ASSETS_VERSION};
    g_assets.resource_data = [](const KilnAssetKey* key, const void** data, size_t* size) -> KilnResult {
        static uint8_t model[kModelBytes];
        if (!g_models_readable) return KILN_ERR_UNAVAILABLE;
        const Bones b = bones_of(key->guid);
        std::memset(model, 0, sizeof model);
        model[kHierarchyAt] = b.skeleton;
        std::memcpy(model + kJointsAt, &b.joints, sizeof b.joints);
        *data = model;
        *size = sizeof model;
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
    if (name == KILN_HOOKS_SERVICE && g_body_masks) return &g_hooks_api;
    if (name == KILN_ASSETS_SERVICE) return &g_assets;
    if (name == KILN_HOOKS_SERVICE && g_body_masks) return &g_hooks_api;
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
        if (g_body_masks && std::this_thread::get_id() == g_worker_tid.load(std::memory_order_acquire))
            g_worker_side_effects.fetch_add(1, std::memory_order_relaxed);
        std::fprintf(stderr, "  log: %.*s\n", static_cast<int>(line.len), line.ptr);
    };
    g_api.feature = [](KilnStr name) {
        const std::string n = text_of(name);
        return (n == "qualified/visuals.creature_model" && g_qualified) || n == "qualified/visuals.attachment_draw" ||
               (n == "qualified/visuals.creature_model_loading" && g_model_calls) ||
               (n == "qualified/visuals.creature_model_static" && g_once_calls) ||
               (n == "visuals.body_masks" && g_body_masks && g_masks_feature);
    };
    g_api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        static const std::map<std::string, int64_t> values = {
            {"visuals/drm.component", 0},  {"visuals/drm.scene", 0xf8}, {"visuals/inst.model", 8},
            {"visuals/model.guid", 0},     {"visuals/model.ready", 16}, {"outline/scene.renderer", 8},
            {"visuals/scene.models", 16},
        };
        if (g_body_masks) {
            static const std::map<std::string, int64_t> mask_csts = {
                {"body/slot.body_last", 14}, {"body/slot.hair", 1}, {"body/slot.beard", 3},
                {"body_masks/item.slot", 0x104}, {"body_masks/item.hide_mask", 0x11c},
                {"body_masks/item.visual_models", 0x4bc}, {"body_masks/item.visual_models_count", 0x4c0},
                {"body_masks/vm.stride", 20}, {"body_masks/vm.model_off", 4}, {"body_masks/result.ok_off", 16},
            };
            if (const auto mit = mask_csts.find(text_of(name)); mit != mask_csts.end()) {
                *out = mit->first == "body_masks/item.slot" ? g_masks_item_slot : mit->second;
                return KILN_OK;
            }
        }
        const auto& from = g_model_calls ? kOffsets : values;
        const auto it = from.find(text_of(name));
        if (it == from.end()) return KILN_ERR_NOT_FOUND;
        *out = it->second;
        return KILN_OK;
    };
    g_api.symbol = [](KilnStr name, uintptr_t* out) -> KilnResult {
        const std::string n = text_of(name);
        if (n == "visuals/ModelChanged") {
            *out = kModelChanged;
            return KILN_OK;
        }
        if (g_body_masks && n == "visuals/SelectEquipmentModel") {
            *out = kSelectModelAddr;
            return KILN_OK;
        }
        if (g_body_masks && n == "visuals/GetSlotBlendShapeMask") {
            *out = kSlotMaskAddr;
            return KILN_OK;
        }
        return KILN_ERR_NOT_FOUND;
    };
    g_api.server_world = [] { return g_server_world ? uintptr_t{0x5000} : uintptr_t{0}; };
    g_api.world = [](uint32_t kind) { return kind == KILN_WORLD_CLIENT && g_client_world ? uintptr_t{0x6000} : uintptr_t{0}; };
    g_api.on_tick_thread = &server_thread;
    g_api.on_world_thread = &world_thread;
    g_api.subscribe_world = [](KilnOwner, KilnWorldEventFn, void*, KilnHandle*) -> KilnResult { return KILN_OK; };
    g_api.subscribe_world_tick = [](KilnOwner, uint32_t kind, int32_t phase, KilnTickFn fn, void* user,
                                    KilnHandle* out) -> KilnResult {
        if (g_body_masks && kind == KILN_WORLD_CLIENT && phase == KILN_TICK_PRE && fn) {
            const KilnHandle h = g_next_pre_sub++;
            g_client_pre_subs.push_back({h, fn, user});
            if (out) *out = h;
            return KILN_OK;
        }
        return KILN_ERR_UNAVAILABLE;
    };
    g_api.unsubscribe = [](KilnHandle h) -> KilnResult {
        std::erase_if(g_client_pre_subs, [&](const PreSub& s) { return s.handle == h; });
        return KILN_OK;
    };
    g_api.post_world = [](KilnOwner owner, uint32_t kind, KilnTaskFn fn, void* user) -> KilnResult {
        assert(owner == kVisuals && kind == KILN_WORLD_CLIENT && fn);
        g_posted.push_back({fn, user});
        return KILN_OK;
    };
    g_api.register_service = [](KilnOwner, KilnStr name, const void* table) -> KilnResult {
        if (text_of(name) == KILN_VISUALS_SERVICE) g_visuals = static_cast<const KilnVisualsApi*>(table);
        if (text_of(name) == KILN_CREATURE_MODEL_SERVICE) g_why = static_cast<const KilnCreatureModelApi*>(table);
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
    assert(g_subs.empty() && !model_tap() && g_wraps.empty());  // the subscription, the tap and the stages are gone
}

// A mod's Creatures.Of(x).Model = ...
KilnResult ask() {
    KilnVisualsCreatureModel r{};
    r.entity_id = kCreature;
    std::memcpy(r.template_guid, kTemplate, 16);
    std::memcpy(r.model_guid, kChosenModel, 16);
    return g_visuals->creature_models(kMod, &r, 1, sizeof r, 0);
}
KilnResult ask_for_both() {
    KilnVisualsCreatureModel r[2]{};
    for (uint32_t i = 0; i < 2; ++i) {
        r[i].entity_id = kCreature + i;
        std::memcpy(r[i].template_guid, kTemplate, 16);
        std::memcpy(r[i].model_guid, kChosenModel, 16);
    }
    return g_visuals->creature_models(kMod, r, 2, sizeof r[0], 0);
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
    uint32_t other_ = 0;      // another creature's, without a row: no stage may look at it
    uint64_t step_ = 0;
    bool drawn_once_ = false;
    std::map<Id, std::unique_ptr<Bytes>> model_;
    std::map<uint32_t, std::unique_ptr<Bytes>> instance_;
    // The renderer's pool: a handle is a place and the place's generation (<< 24), which goes up when its body goes. The
    // place itself is free again only after the frame's upload.
    std::array<uint8_t, 8> place_generation_{};
    std::vector<uint32_t> free_ = {7, 6, 5, 4, 3, 2, 1}, leaving_;
    uint32_t take_place() {
        if (free_.empty()) return 0;
        const uint32_t at = free_.back();
        free_.pop_back();
        return at | uint32_t{place_generation_[at]} << 24;
    }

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
    // Which of the game's programs take the creature. With one of the five components the drawing program draws it every
    // step, else static_render_model once. move_model takes it unless it has StaticTransform, pose_model_2 when it is
    // animated; without an animation graph input the render programs flag its body.
    bool dynamic = true, moves = true, animated = true;
    // A placed piece: static_render_model's stage meets it once, and in the two others' slices only others walk.
    bool piece = false;
    int made = 0, removed = 0, marked = 0;  // Kiln's own create and remove calls, and the bodies it marked dirty
    bool refuse_create = false, remove_during_create = false;
    uint32_t before = 1, behind = 0;  // others in a stage's slice, in front of a creature drawn once and after it
    bool other_too = false;           // the other creature has a row as well
    bool no_scene = false, no_type = false;  // the iterator's view has no RenderScene; kiln.types has no ModelComponent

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

    // One step of the client world, on its thread: the programs that take the creature, in the game's order.
    void frame() {
        const On before = std::exchange(g_on, On::ClientStep);
        load();
        ++step_;
        if (!g_creature_here) {
        } else if (dynamic) {
            draw();
        } else if (!drawn_once_) {
            draw_once();
            if (piece) run(kStatic, KILN_WRAP_AFTER);
        }
        if (piece) run(kMove, KILN_WRAP_AFTER);
        if (moves) {
            if (component_) place(component_, step_);
            run(kMove, KILN_WRAP_AFTER);
        }
        if (animated && !piece) run(kPose, KILN_WRAP_BEFORE);
        free_.insert(free_.begin(), leaving_.begin(), leaving_.end());
        leaving_.clear();
        g_on = before;
    }
    // The entity goes from the client world: ModelComponent's remove handler (0x28a9b0) removes the body it names then.
    void leave() {
        remove(std::exchange(component_, 0));
        g_creature_here = false;
    }
    // It is made again: static_render_model, an INIT program, runs once for every entity CreateEntity makes (0x98eb20
    // puts it on the list RunInitPrograms walks, 0x9b3e00).
    void enter() {
        g_creature_here = true;
        drawn_once_ = false;
    }
    // A render transform: 56 bytes, here all from the step that wrote it.
    static std::array<uint8_t, 56> at(uint64_t step) {
        std::array<uint8_t, 56> out;
        for (size_t i = 0; i < out.size(); ++i) out[i] = static_cast<uint8_t>(step * 3 + i);
        return out;
    }
    // move_model writes where the instance is now; the frame before is left alone.
    void place(uint32_t handle, uint64_t step) {
        const auto t = at(step);
        std::memcpy(instance_.at(handle)->data() + offset("visuals/inst.transform"), t.data(), t.size());
    }
    // 0xfe9d0: an instance of a model at a place, holding its own reference; 0 for no model or no free place
    uint32_t create(const uint8_t* guid, const uint8_t* transform) {
        if (refuse_create || id_of(guid) == Id{}) return 0;
        const uint32_t handle = take_place();
        if (!handle) return 0;
        Bytes* model = acquire(guid);
        auto& body = instance_[handle] = std::make_unique<Bytes>(0x1b0);
        put(*body, offset("visuals/inst.model"), reinterpret_cast<uintptr_t>(model->data()));
        std::memcpy(body->data(), transform, 56);
        std::memcpy(body->data() + offset("visuals/inst.transform"), transform, 56);
        return handle;
    }
    // 0x111760: the instance goes and gives its reference back; a handle of a body that is gone does nothing
    void remove(uint32_t handle) {
        if (!instance_.count(handle)) return;
        release(owner_of(handle));
        instance_.erase(handle);
        const uint32_t at = handle & 0xffffff;
        ++place_generation_[at];
        leaving_.push_back(at);
    }
    // static_render_model, at the entity's first step
    void draw_once() {
        drawn_once_ = true;
        component_ = create(kOwnModel, at(0).data());
        if (!other_) other_ = create(kOwnModel, at(0).data());
        if (!animated) (*instance_.at(component_))[offset("visuals/inst.unanimated")] = 1;
        ++creates;
    }
    // The stages Kiln has on one program, over its one slice: the creature, and for a moving one another beside it.
    void run(int32_t program, int32_t stage) {
        Slice s;
        if (!dynamic)
            for (uint32_t i = 0; i < before; ++i) s.ids.push_back({kCreature + 1 + i});
        if (g_creature_here && (!piece || program == kStatic)) s.ids.push_back({kCreature});
        for (uint32_t i = 0; i < behind; ++i) s.ids.push_back({kCreature + 1 + before + i});
        if (s.ids.empty()) return;
        s.slot = [this, program](uint32_t entity, int32_t list, int32_t i, uint32_t* size) -> void* {
            const std::string name = declared(program, list).at(static_cast<size_t>(i));
            ++g_asked;
            if (name == "RenderScene") {
                if (no_scene) return nullptr;
                *size = static_cast<uint32_t>(scene_.size());
                return scene_.data();
            }
            // nothing is read of a creature without a row
            assert(name == "ModelComponent" && (entity == kCreature || (other_too && entity == kCreature + 1)));
            *size = no_type ? 0 : sizeof component_;
            return entity == kCreature ? &component_ : &other_;
        };
        for (Wrap& w : g_wraps)
            if (w.program == program) ++w.calls;
        for (const Wrap& w : std::vector<Wrap>(g_wraps)) {
            if (w.program != program) continue;
            assert(w.stage == stage);  // the body moves before the swap, and is posed after it
            KilnGameSlice slice{};
            slice.size = sizeof slice;
            slice.world_kind = KILN_WORLD_CLIENT;
            slice.count = static_cast<uint32_t>(s.ids.size());
            slice.thread_is_world = 1;
            slice.entity_ids = s.ids.front().data();
            slice.entity_stride = sizeof s.ids.front();
            slice.program_index = program;
            slice.step = step_;
            slice.stage = w.stage;
            slice.internal = &s;
            w.fn(&slice, w.user);
        }
    }
    // dynamic_render_model on the creature, up to its create.
    void draw() {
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
                remove(std::exchange(component_, 0));
                continue;
            }
            assert(regs.rip == was.rip);
            if (!component_) {  // 0xfe9d0 with rbx:rdi
                uint8_t guid[16];
                std::memcpy(guid, &regs.rbx, 8);
                std::memcpy(guid + 8, &regs.rdi, 8);
                Bytes* model = acquire(guid);
                component_ = take_place();
                auto& body = instance_[component_] = std::make_unique<Bytes>(0x1b0);
                put(*body, offset("visuals/inst.model"), reinterpret_cast<uintptr_t>(model->data()));
                ++creates;
            }
            break;
        }
    }
    // GetComponent on the client world: the creature's ModelComponent, and an animation graph when it is posed.
    void* component(uint32_t type, uint32_t entity, uint64_t* size) {
        assert(entity == kCreature);
        if (!g_creature_here) return nullptr;
        if (type == 0xb8407f03) return *size = sizeof component_, &component_;
        if (type == 0xb4c3563e && animated) return *size = 8, stack_.data();
        return nullptr;
    }
    const Bytes* owner_of(uint32_t handle) const { return by_data(get<uintptr_t>(*instance_.at(handle), offset("visuals/inst.model"))); }
    const Bytes* by_data(uintptr_t data) const {
        for (const auto& [id, m] : model_)
            if (m && reinterpret_cast<uintptr_t>(m->data()) == data) return m.get();
        assert(!"a body with a model that was freed");
        return nullptr;
    }
    // What a player sees: the body's model, nothing while its mesh isn't there. A body with a pose gets its joints only
    // on the pose's skeleton and with joints of its own (0x11b27d, 0x11b29b); without them it is never drawn (0x117c1b).
    bool wears(const uint8_t* guid) const {
        const Bones bones = bones_of(guid), pose = bones_of(kOwnModel);
        if (!component_ || (animated && (bones.skeleton != pose.skeleton || !bones.joints))) return false;
        const Bytes* m = owner_of(component_);
        return !std::memcmp(m->data() + offset("visuals/model.guid"), guid, 16) && !loading.count(id_of(guid));
    }
    uint32_t body() const { return component_; }
    bool other_wears(const uint8_t* guid) const {
        return !std::memcmp(owner_of(other_)->data() + offset("visuals/model.guid"), guid, 16);
    }
    // Is the body where move_model last put it, or where static_render_model made it.
    bool placed() const {
        const auto t = at(moves ? step_ : 0);
        return !std::memcmp(instance_.at(component_)->data() + offset("visuals/inst.transform"), t.data(), t.size());
    }
    uint8_t unanimated() const { return (*instance_.at(component_))[offset("visuals/inst.unanimated")]; }
    size_t bodies() const { return instance_.size(); }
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
    } else if (id == gf::render::createInstance::kStableId) {
        assert(g_draw_program->is(first, nullptr));
        ++g_draw_program->made;
        frame->rax = g_draw_program->create(second, reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(frame->gpr[2])));
        if (g_draw_program->remove_during_create) g_draw_program->leave();
    } else if (id == gf::render::removeInstances::kStableId) {
        assert(g_draw_program->is(first, nullptr));
        struct Handles {
            const uint32_t* data;
            uint64_t count;
        };
        const auto& handles = *reinterpret_cast<const Handles*>(second);
        for (uint64_t i = 0; i < handles.count; ++i, ++g_draw_program->removed) g_draw_program->remove(handles.data[i]);
    } else if (id == gf::world::getComponent::kStableId) {
        assert(frame->gpr[1] == 0x6000);
        struct Found {
            void* data;
            uint64_t size;
        };
        auto& out = *reinterpret_cast<Found*>(static_cast<uintptr_t>(frame->gpr[0]));
        out = {nullptr, 0};
        out.data = g_draw_program->component(static_cast<uint32_t>(frame->gpr[2]), static_cast<uint32_t>(frame->gpr[3]), &out.size);
        frame->rax = frame->gpr[0];
    } else if (id == gf::render::outlineMarkDirty::kStableId) {
        assert(g_draw_program->is(first, nullptr) && second && frame->gpr[2] == 2);
        ++g_draw_program->marked;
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
    g_model_calls = g_once_calls = true;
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
    assert(!game.made && !game.removed && g_wraps.empty());  // every swap was the drawing program's own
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

std::string why() {
    char out[1024] = {};
    assert(g_why && g_why->header.size >= sizeof *g_why);
    const KilnResult rc = g_why->why(kCreature, out, sizeof out);
    assert(rc == KILN_OK || rc == KILN_ERR_NOT_FOUND);
    return out;
}
bool says(const char* words) {
    const std::string line = why();
    if (line.find(words) != std::string::npos) return true;
    std::fprintf(stderr, "why: \"%s\" lacks \"%s\"\n", line.c_str(), words);
    return false;
}

// The boot every "once" scenario shares: the client world's entity reads are on, and the creature has been drawn.
struct Once {
    Drawing game;
    Once(bool moves, bool animated) {
        g_model_calls = g_once_calls = true;
        g_on = On::Elsewhere;
        start();
        world_ecs_read(true);
        g_draw_program = &game;
        game.dynamic = false;
        game.moves = moves;
        game.animated = animated;
        g_on = On::ServerStep;
        game.frame();
        assert(game.wears(kOwnModel) && game.creates == 1 && g_wraps.empty() && !model_tap());
    }
    void steps(int n) {
        for (int i = 0; i < n; ++i) game.frame();
    }
    KilnVisualsCreatureModelState state() {
        KilnVisualsCreatureModelState s;
        assert(state_of(&s) == KILN_OK);
        return s;
    }
    bool chosen() { return game.wears(kChosenModel) && state().state == KILN_VISUALS_MODEL_CHOSEN; }
};
// While something is only waited for, a stage looks every few steps.
constexpr int kLooks = 5;

// A creature drawn once, through the whole way: the old body stays until the new model is loaded, then Kiln makes the
// new one where the old one is and removes the old; a body the game makes again is changed again; taking the choice back
// does the same the other way, and no model reference or stage is left over.
void once_chain(bool moves, bool animated) {
    Once w(moves, animated);
    auto& game = w.game;
    game.slow(kChosenModel);
    assert(ask() == KILN_OK && model_tap() && g_wraps.size() == 2);
    KilnVisualsCreatureModelState s;
    const uint32_t old = game.body();
    w.steps(5);
    assert(game.wears(kOwnModel) && game.body() == old && !game.made && game.references(kChosenModel) == 1);
    assert(state_of(&s) == KILN_OK && s.state == KILN_VISUALS_MODEL_LOADING && !std::memcmp(s.own_model, kOwnModel, 16));
    assert(says("still loading") && says("Kiln's stage"));

    game.loaded(kChosenModel);
    w.steps(kLooks);
    assert(game.wears(kChosenModel) && game.made == 1 && game.removed == 1 && game.bodies() == 2);
    assert(game.body() != old && game.placed());
    assert(game.unanimated() == (animated ? 0 : 1) && game.marked == (animated ? 0 : 1));
    w.steps(1);
    assert(state_of(&s) == KILN_OK && s.state == KILN_VISUALS_MODEL_CHOSEN && !std::memcmp(s.drawn_model, kChosenModel, 16));
    w.steps(3);
    assert(game.made == 1 && game.references(kChosenModel) == 1 && game.references(kOwnModel) == 1);  // the other's

    assert(take_back() == KILN_OK);
    w.steps(4);
    assert(game.wears(kOwnModel) && game.made == 2 && game.removed == 2 && game.placed());
    assert(game.references(kOwnModel) == 2 && game.references(kChosenModel) == 0);
    assert(state_of(&s) == KILN_OK && s.state == KILN_VISUALS_MODEL_OWN && !model_tap() && g_wraps.empty());
    stop();
}
// A creature that walks and is animated: both stages meet it, one swap.
void once() { once_chain(true, true); }
// One that never moves (StaticTransform): only the pose stage meets it.
void once_still() { once_chain(false, true); }
// One without an animation graph: only the move stage meets it, and its body keeps the flag the render programs set.
void once_unposed() { once_chain(true, false); }

// A model that neither moves nor is animated is met by nothing after its first drawing: it stays, and the line says so.
void once_prop() {
    Once w(false, false);
    assert(ask() == KILN_OK);
    w.steps(10);
    KilnVisualsCreatureModelState s;
    assert(state_of(&s) == KILN_OK && s.state == KILN_VISUALS_MODEL_LOADING && !w.game.made && w.game.wears(kOwnModel));
    assert(says("neither the drawing program nor Kiln's stage"));
    stop();
}

// The same piece as a placed prop (PropModels): its own table, the stage on static_render_model and the look by id.
const std::string kPieceRow = "visuals.prop_model";
struct Piece {
    Drawing game;
    explicit Piece(bool posed = false) {
        g_model_calls = g_once_calls = g_piece_calls = true;
        g_on = On::Elsewhere;
        start();
        world_ecs_read(true);
        assert(on(kRow) && on(kPieceRow));
        g_draw_program = &game;
        game.dynamic = game.moves = false;
        game.piece = true;
        game.animated = posed;
        g_on = On::ServerStep;
        game.frame();
        assert(game.wears(kOwnModel) && game.creates == 1 && g_wraps.empty() && !model_tap());
    }
    static KilnResult ask(uint32_t flags = 0) {
        KilnVisualsCreatureModel r{};
        r.entity_id = kCreature;
        std::memcpy(r.template_guid, kTemplate, 16);
        std::memcpy(r.model_guid, kChosenModel, 16);
        return g_visuals->creature_models(kMod, &r, 1, sizeof r, KILN_VISUALS_CREATURE_MODELS_FIXED | flags);
    }
    static KilnResult take_back() {
        return g_visuals->creature_models(kMod, nullptr, 0, sizeof(KilnVisualsCreatureModel),
                                          KILN_VISUALS_CREATURE_MODELS_FIXED | KILN_VISUALS_CREATURE_MODELS_REPLACE);
    }
    void steps(int n) {
        for (int i = 0; i < n; ++i) game.frame();
    }
    KilnVisualsCreatureModelState state() {
        KilnVisualsCreatureModelState s;
        assert(state_of(&s) == KILN_OK);
        return s;
    }
};

// One that stands: its own body until the model is loaded, then the swap where it stands; then no step asks the game
// anything. It goes and comes with the chosen model in the very step it is drawn. Back leaves nothing behind.
void piece() {
    Piece w;
    auto& game = w.game;
    game.slow(kChosenModel);
    assert(Piece::ask() == KILN_OK && model_tap() && g_wraps.size() == 3);
    w.steps(8);
    assert(game.wears(kOwnModel) && !game.made && w.state().state == KILN_VISUALS_MODEL_LOADING && says("still loading"));
    game.loaded(kChosenModel);
    w.steps(kLooks + 1);
    assert(game.wears(kChosenModel) && game.made == 1 && game.removed == 1 && game.placed() && game.unanimated() == 1);
    auto s = w.state();
    assert(s.state == KILN_VISUALS_MODEL_CHOSEN && !std::memcmp(s.drawn_model, kChosenModel, 16) &&
           !std::memcmp(s.own_model, kOwnModel, 16));
    w.steps(2);
    g_asked = g_passed = 0;
    w.steps(100);
    assert(!g_asked && !g_passed && game.references(kChosenModel) == 1);

    game.leave();
    w.steps(5);
    game.enter();
    w.steps(1);
    assert(game.wears(kChosenModel) && game.made == 2 && game.placed());
    w.steps(5);
    assert(w.state().state == KILN_VISUALS_MODEL_CHOSEN && game.bodies() == 2);

    // a creature's rows are another table: neither call touches the other's
    assert(take_back() == KILN_OK);
    w.steps(3);
    assert(game.wears(kChosenModel) && w.state().state == KILN_VISUALS_MODEL_CHOSEN);

    game.dynamic = true;  // highlighted: the drawing program has it for a while
    w.steps(5);
    assert(game.wears(kChosenModel) && !game.jumps);
    game.dynamic = false;

    assert(Piece::take_back() == KILN_OK);
    w.steps(4);
    assert(game.wears(kOwnModel) && game.made == 3 && game.removed == 3 && game.placed() && !game.references(kChosenModel));
    assert(w.state().state == KILN_VISUALS_MODEL_OWN && !model_tap() && g_wraps.empty());
    stop();
}

// A highlighted piece can stay entirely on dynamic_render_model. Its tap starts with the real program counter,
// and the game's remove-first branch cannot be used: the pool can be full until the frame has been uploaded.
void piece_dynamic() {
    Piece w;
    auto& game = w.game;
    game.dynamic = game.refuse_create = true;
    const auto old = game.body();
    assert(Piece::ask() == KILN_OK);
    w.steps(1);
    assert(game.made == 1 && game.body() == old && !game.removed && !game.jumps && game.wears(kOwnModel));
    game.refuse_create = false;
    w.steps(80);
    assert(game.wears(kChosenModel) && game.removed == 1 && !game.jumps && game.bodies() == 2);
    assert(w.state().state == KILN_VISUALS_MODEL_CHOSEN);
    assert(Piece::take_back() == KILN_OK);
    w.steps(3);
    assert(game.wears(kOwnModel) && game.removed == 2 && !game.jumps && !game.references(kChosenModel));
    assert(w.state().state == KILN_VISUALS_MODEL_OWN && !model_tap());
    stop();
}

void piece_removed() {
    Piece w;
    auto& game = w.game;
    game.remove_during_create = true;
    assert(Piece::ask() == KILN_OK);
    w.steps(3);
    assert(!game.body() && game.bodies() == 1 && !game.references(kChosenModel));
    assert(Piece::take_back() == KILN_OK);
    w.steps(3);
    assert(!game.body() && game.bodies() == 1);
    stop();
}

// The row is there before the piece is, as for a player who joins.
void piece_before() {
    Piece w;
    w.game.leave();
    assert(Piece::ask() == KILN_OK);
    w.steps(5);
    w.game.enter();
    w.steps(1);
    assert(w.game.wears(kChosenModel) && w.game.made == 1);
    w.steps(4);
    assert(w.state().state == KILN_VISUALS_MODEL_CHOSEN);
    stop();
}

// Another skeleton: fine on a piece the game doesn't pose, refused on one it does.
void piece_unposed() {
    Piece w;
    g_chosen_bones = {2, 0};
    assert(Piece::ask() == KILN_OK);
    w.steps(5);
    assert(w.game.made == 1 && w.state().state == KILN_VISUALS_MODEL_CHOSEN);
    stop();
}
void piece_posed() {
    Piece w(true);
    g_chosen_bones.skeleton = 2;
    assert(Piece::ask() == KILN_OK);
    w.steps(8);
    const auto s = w.state();
    assert(s.state == KILN_VISUALS_MODEL_REFUSED && s.reason == KILN_VISUALS_MODEL_REASON_SKELETON && !w.game.made &&
           w.game.wears(kOwnModel) && !w.game.references(kChosenModel) && says("another skeleton"));
    assert(Piece::take_back() == KILN_OK);
    w.steps(5);
    g_chosen_bones.skeleton = 1;
    assert(Piece::ask() == KILN_OK);
    w.steps(5);
    assert(w.game.wears(kChosenModel) && w.state().state == KILN_VISUALS_MODEL_CHOSEN);
    stop();
}

// Without the stage on static_render_model, or without the component lookup, pieces are off and say so; creatures stay.
void piece_off() {
    Piece w;
    g_static_wrap = KILN_ERR_UNAVAILABLE;
    assert(Piece::ask() == KILN_ERR_UNAVAILABLE);
    assert(is(kPieceRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED) && on(kRow));
    assert(Piece::ask() == KILN_ERR_UNAVAILABLE && g_wraps.empty() && !model_tap());
    w.steps(5);
    assert(w.game.wears(kOwnModel) && !w.game.made && ask() == KILN_OK);
    stop();
}
void piece_no_move() {
    Piece w;
    g_move_wrap = KILN_ERR_UNAVAILABLE;
    assert(Piece::ask() == KILN_ERR_UNAVAILABLE);
    assert(is(kPieceRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED) && on(kRow));
    assert(g_wraps.empty() && !model_tap());
    assert(ask() == KILN_OK && model_tap());  // a dynamic creature still works
    stop();
}
void piece_blind() {
    g_model_calls = g_once_calls = true;
    g_on = On::Elsewhere;
    start();
    world_ecs_read(true);
    assert(on(kRow) && is(kPieceRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING));
    g_on = On::ServerStep;
    assert(Piece::ask() == KILN_ERR_UNAVAILABLE);
    stop();
}

// The game makes no new body: the old one stays, and after a few tries the row is refused.
void once_refused() {
    Once w(true, true);
    w.game.refuse_create = true;
    assert(ask() == KILN_OK);
    w.steps(10);
    assert(w.state().state == KILN_VISUALS_MODEL_LOADING && w.game.made == 1 && w.game.wears(kOwnModel));
    assert(says("the game made no new body 1"));
    w.steps(1000);
    const auto s = w.state();
    assert(s.state == KILN_VISUALS_MODEL_REFUSED && s.reason == KILN_VISUALS_MODEL_REASON_NOT_SWAPPED);
    assert(w.game.made > 1 && w.game.made < 10 && !w.game.removed && w.game.wears(kOwnModel) &&
           w.game.references(kChosenModel) == 0);
    stop();
}

// No free place for one more body in this moment (a herd that changes in one step): it is tried again.
void once_full() {
    Once w(true, true);
    w.game.refuse_create = true;
    assert(ask() == KILN_OK);
    w.steps(10);
    assert(w.game.made == 1 && w.game.wears(kOwnModel));
    w.game.refuse_create = false;
    w.steps(100);
    assert(w.chosen() && w.game.made == 2 && w.game.removed == 1 && w.game.references(kChosenModel) == 1);
    stop();
}

// The creature goes out of the client world in the step after its swap, or later, and comes back with a body the game
// made for it: it is changed again every time, and nothing is left behind.
void once_returns() {
    Once w(true, true);
    auto& game = w.game;
    assert(ask() == KILN_OK);
    while (!game.made) game.frame();
    game.leave();
    w.steps(3);
    assert(game.bodies() == 1);  // the other's
    game.enter();
    w.steps(10);
    assert(w.chosen() && game.made == 2);
    game.leave();
    w.steps(100);
    game.enter();
    w.steps(10);
    assert(w.chosen() && game.made == 3 && game.removed == 3 && game.bodies() == 2 && game.references(kChosenModel) == 1);
    // the entity made anew without a step between
    game.leave();
    game.enter();
    w.steps(10);
    assert(w.chosen() && game.made == 4 && game.bodies() == 2);
    // the row goes while the creature is away: it comes back as the game makes it
    game.leave();
    assert(take_back() == KILN_OK);
    w.steps(3);
    game.enter();
    w.steps(10);
    assert(game.wears(kOwnModel) && game.made == 4 && !game.references(kChosenModel));
    stop();
}

// A body without the pose's skeleton or without joints is never drawn: the creature keeps its own, and the row says so,
// also when the models could not be read yet when the row was set, or never can.
void once_bones() {
    Once w(true, true);
    const auto refused = [&] {
        w.steps(20);
        const auto s = w.state();
        return s.state == KILN_VISUALS_MODEL_REFUSED && s.reason == KILN_VISUALS_MODEL_REASON_SKELETON && !w.game.made &&
               w.game.wears(kOwnModel) && !w.game.references(kChosenModel);
    };
    const auto again = [&] {
        assert(take_back() == KILN_OK);
        w.steps(20);
        g_models_readable = true;
        g_chosen_bones = {};
    };
    g_chosen_bones.joints = 0;
    assert(ask() == KILN_OK && refused());
    again();
    g_models_readable = false;
    assert(ask() == KILN_OK && w.state().state == KILN_VISUALS_MODEL_LOADING);
    g_models_readable = true;
    g_chosen_bones.skeleton = 2;
    assert(refused() && says("another skeleton"));
    again();
    g_models_readable = false;
    assert(ask() == KILN_OK && refused() && says("a skeleton couldn't be read"));
    again();
    assert(ask() == KILN_OK);
    w.steps(20);
    assert(w.chosen() && w.game.made == 1);
    stop();
}

// What a step costs: nothing beyond the last creature with a row, and no question to the game about one that already
// looks as chosen.
void once_crowd() {
    Once w(true, true);
    w.game.behind = 300;
    w.game.slow(kChosenModel);
    assert(ask() == KILN_OK);
    w.steps(3);
    g_passed = 0;
    w.steps(1);
    assert(g_passed <= 2 * 2);
    g_asked = 0;
    w.steps(40);
    assert(g_asked < 40 * 6);  // waiting: not the whole look in every step
    w.game.loaded(kChosenModel);
    w.steps(10);
    assert(w.chosen() && w.game.made == 1);
    g_asked = g_passed = 0;
    w.steps(100);
    assert(g_asked <= 100 * 4 && g_passed <= 100 * 4);  // the scene and the component in each of the two stages
    stop();
}

// Kiln's stage is off for good when it is too slow ten times in a row: it stops in time, and the rest waits for its turn.
void once_slow() {
    Once w(true, false);  // one stage meets them
    w.game.other_too = true;
    assert(ask_for_both() == KILN_OK);
    w.steps(1);
    g_open_ms = 3;
    w.steps(1);
    assert(!w.game.wears(kChosenModel) && w.game.other_wears(kChosenModel));  // the one in front had its turn
    assert(says("out of time"));
    w.steps(5);
    g_open_ms = 0;
    w.steps(10);
    assert(w.chosen() && w.game.other_wears(kChosenModel) && w.game.made == 2);
    stop();
}

// Every way a stage can do nothing at all is in the line.
void once_blind() {
    Once w(true, true);
    assert(ask() == KILN_OK && says("Kiln's stage on move_model hasn't run"));
    w.game.no_scene = true;
    w.steps(3);
    assert(!w.game.made && says("Kiln's stage on move_model ran 3 times") && says("without the RenderScene 3"));
    w.game.no_scene = false;
    w.game.no_type = true;
    w.steps(3);
    assert(!w.game.made && says("without the ModelComponent 3"));
    w.game.no_type = false;
    g_iterate = KILN_ERR_UNAVAILABLE;
    w.steps(3);
    assert(!w.game.made && says("couldn't go through its creatures 3 (code "));
    g_iterate = KILN_OK;
    g_wrap_detail = "no slot view: a test";
    assert(says("Kiln's stage on pose_model_2 ran 9 times (no slot view: a test)"));
    w.steps(5);
    assert(w.chosen() && says("Kiln's stage changed its body 1"));
    stop();
}

// A build where the create or remove function is not found: the drawn-once creature stays as it is and the line says why;
// the drawing program's creatures change as before.
void once_off() {
    g_model_calls = true;
    g_on = On::Elsewhere;
    start();
    world_ecs_read(true);
    Drawing game;
    g_draw_program = &game;
    game.dynamic = false;
    g_on = On::ServerStep;
    game.frame();
    assert(ask() == KILN_OK && model_tap() && g_wraps.empty());
    for (int i = 0; i < 5; ++i) game.frame();
    assert(game.wears(kOwnModel) && !game.made);
    assert(says("can't be changed on this game build"));
    game.dynamic = true;  // one of the five comes to it
    for (int i = 0; i < 5; ++i) game.frame();
    assert(game.wears(kChosenModel) && !game.made);
    stop();
}

// Neither the hook nor the client world's programs are there when the choice is made (a game thread in the bytes, a
// world still starting): no stage goes in without the hook, which tells the drawing program's creatures from the others.
void once_early() {
    Once w(true, true);
    g_programs_up = false;
    g_tap_refusals = 1;
    assert(ask() == KILN_OK && !model_tap() && g_wraps.empty() && g_posted.size() == 1);
    assert(says("the drawing hook isn't in (refused 1 times"));
    std::this_thread::sleep_for(std::chrono::milliseconds(300));
    g_programs_up = true;
    g_tap_refusals = 1;
    client_step();
    assert(!model_tap() && g_wraps.empty() && g_posted.size() == 1);
    std::this_thread::sleep_for(std::chrono::milliseconds(300));
    g_programs_up = false;
    client_step();
    assert(model_tap() && g_wraps.empty() && g_posted.size() == 1);
    assert(says("the client world's programs aren't there yet"));
    g_programs_up = true;
    client_step();
    assert(g_wraps.size() == 2 && g_posted.empty());
    w.steps(3);
    assert(w.game.wears(kChosenModel) && w.game.made == 1);
    stop();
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

// Body-slot head-shape masks (visuals.body_masks): hooks stay off without a custom hair/body-part override, arm when one
// arrives, leave vanilla items untouched, disarm when cleared, re-arm cleanly, and never log or report caps on a worker thread.
void* fake_select_equipment_model(void* out, const void*, uint32_t, uint8_t) {
    auto* b = static_cast<uint8_t*>(out);
    std::memset(b, 0xaa, 16);
    b[16] = 1;
    return out;
}
uint32_t* fake_get_slot_blend_shape_mask(uint32_t* out, uint8_t slot, uint32_t) {
    *out = (slot == 1) ? 0x7u : (slot == 3) ? 0x7fff9u : (slot == 16) ? 0x700001u : 0x1u;
    return out;
}
const RawHookRec* raw_hook_for(uintptr_t target) {
    for (const RawHookRec& r : g_raw_hooks)
        if (r.target == target) return &r;
    return nullptr;
}
void body_masks() {
    g_body_masks = true;
    g_fake_select_orig = reinterpret_cast<void*>(&fake_select_equipment_model);
    g_fake_mask_orig = reinterpret_cast<void*>(&fake_get_slot_blend_shape_mask);
    g_hooks_api.header = {sizeof g_hooks_api, KILN_HOOKS_VERSION};
    g_hooks_api.raw_detour = [](KilnOwner, uintptr_t target, const KilnHookOrder*, void* fn, void** original,
                                KilnHandle* out) -> KilnResult {
        ++g_raw_installs;
        void* orig = target == kSelectModelAddr ? g_fake_select_orig : g_fake_mask_orig;
        if (original) *original = orig;
        const KilnHandle h = g_next_raw++;
        g_raw_hooks.push_back({h, target, fn, orig});
        if (out) *out = h;
        return KILN_OK;
    };
    g_hooks_api.revoke = [](KilnHandle h) -> KilnResult {
        return std::erase_if(g_raw_hooks, [&](const RawHookRec& r) { return r.handle == h; }) ? KILN_OK : KILN_ERR_NOT_FOUND;
    };
    g_hooks_api.subscribe_owner_retiring = [](KilnOwner, KilnOwnerRetiringFn, void*, KilnHandle*) -> KilnResult {
        return KILN_ERR_UNAVAILABLE;
    };

    // A build Kiln doesn't know (the feature off), or one whose items lie elsewhere: a reason in the row, and no hook, worn or not.
    for (const bool known : {false, true}) {
        g_masks_feature = known;
        g_masks_item_slot = known ? 0x108 : 0x104;
        start();
        assert(is(kMasksRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING));
        KilnVisualOverride brow{};
        brow.size = sizeof brow;
        brow.entity_id = 42;
        brow.slot = KILN_VISUAL_BODY_EYEBROW;
        brow.mode = KILN_VISUAL_ITEM;
        brow.item_id = 2001;
        assert(g_visuals->set(kMod, &brow) == KILN_OK);
        assert(g_raw_installs == 0 && g_raw_hooks.empty());
        assert(g_visuals->clear_owner(kMod) == KILN_OK);
        stop();
    }
    g_masks_item_slot = 0x104;

    start();
    // Ready on this build, but ZERO hooks installed until a custom hair or body-part item override exists!
    assert(on(kMasksRow));
    assert(g_raw_hooks.empty());

    auto set_ov = [](uint32_t slot, uint32_t mode, uint32_t item_id, uint32_t flags = 0) {
        KilnVisualOverride ov{};
        ov.size = sizeof ov;
        ov.entity_id = 42;
        ov.slot = slot;
        ov.mode = mode;
        ov.item_id = item_id;
        ov.flags = flags;
        return g_visuals->set(kMod, &ov);
    };

    // Armour, glider, beard, and body-part HIDE must NOT arm body_masks hooks.
    assert(set_ov(KILN_VISUAL_HEAD, KILN_VISUAL_ITEM, 1001) == KILN_OK);
    assert(set_ov(KILN_VISUAL_GLIDER, KILN_VISUAL_ITEM, 1002) == KILN_OK);
    assert(set_ov(KILN_VISUAL_BEARD, KILN_VISUAL_ITEM, 1003) == KILN_OK);
    assert(set_ov(KILN_VISUAL_BODY_EYEBROW, KILN_VISUAL_HIDE, 0) == KILN_OK);
    assert(g_raw_hooks.empty());

    // A custom EyeBrow item arms both hooks!
    assert(set_ov(KILN_VISUAL_BODY_EYEBROW, KILN_VISUAL_ITEM, 2001, KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY) == KILN_OK);
    assert(g_raw_hooks.size() == 2 && raw_hook_for(kSelectModelAddr) && raw_hook_for(kSlotMaskAddr));

    using SelectFn = void* (*)(void*, const void*, uint32_t, uint8_t);
    using MaskFn = uint32_t* (*)(uint32_t*, uint8_t, uint32_t);
    auto call_select = [&](void* out, const void* item, uint32_t mask, uint8_t slot) {
        return reinterpret_cast<SelectFn>(raw_hook_for(kSelectModelAddr)->fn)(out, item, mask, slot);
    };
    auto call_mask = [&](uint32_t* out, uint8_t slot) {
        return reinterpret_cast<MaskFn>(raw_hook_for(kSlotMaskAddr)->fn)(out, slot, 0);
    };

    // Mask hook expands EyeBrow (2) and Hair (1) with Jaw01..16, leaves Beard (3) and Armour UpperBody (16) unchanged.
    uint32_t m = 0;
    call_mask(&m, 2);
    assert(m == (0x1u | 0x7fff8u));
    call_mask(&m, 1);
    assert(m == (0x7u | 0x7fff8u));
    call_mask(&m, 3);
    assert(m == 0x7fff9u);
    call_mask(&m, 16);
    assert(m == 0x700001u);

    // SelectEquipmentModel hook: vanilla item (only Female variant, no Jaw) stays untouched; mod EyeBrow with Jaw03 picks it.
    std::vector<uint8_t> vanilla_item(0x4c4 + 20, 0);
    const int32_t rel = 8;
    const uint32_t one = 1, fem = 1;
    std::memcpy(vanilla_item.data() + 0x4bc, &rel, 4);
    std::memcpy(vanilla_item.data() + 0x4c0, &one, 4);
    std::memcpy(vanilla_item.data() + 0x4c4, &fem, 4);
    std::memset(vanilla_item.data() + 0x4c8, 0xbb, 16);
    uint8_t out_res[20]{};
    call_select(out_res, vanilla_item.data(), 1u | (1u << 5), 2);
    assert(out_res[0] == 0xaa && out_res[16] == 1);

    std::vector<uint8_t> mod_brow(0x4c4 + 20, 0);
    const uint32_t jaw03 = 1u << 5;
    std::memcpy(mod_brow.data() + 0x4bc, &rel, 4);
    std::memcpy(mod_brow.data() + 0x4c0, &one, 4);
    std::memcpy(mod_brow.data() + 0x4c4, &jaw03, 4);
    std::memset(mod_brow.data() + 0x4c8, 0xcc, 16);
    call_select(out_res, mod_brow.data(), jaw03, 2);
    assert(out_res[0] == 0xcc && out_res[16] == 1);

    // Clearing the owner disarms both hooks back to zero cost.
    assert(g_visuals->clear_owner(kMod) == KILN_OK);
    assert(g_raw_hooks.empty());

    // Re-arming via custom Hair re-installs both hooks cleanly and still works.
    assert(set_ov(KILN_VISUAL_HAIR, KILN_VISUAL_ITEM, 2002) == KILN_OK);
    assert(g_raw_hooks.size() == 2);
    call_select(out_res, mod_brow.data(), jaw03, 1);
    assert(out_res[0] == 0xcc);

    // A fault on an equipment worker thread must NOT call caps->report or api->log from the worker thread;
    // the control thread (client Pre or sync) revokes both hooks and reports FAULTED.
    kvis::seh::g_fault_addr.store(reinterpret_cast<uintptr_t>(mod_brow.data() + 0x4bc), std::memory_order_release);
    std::thread worker([&] {
        g_worker_tid.store(std::this_thread::get_id(), std::memory_order_release);
        call_select(out_res, mod_brow.data(), jaw03, 1);
    });
    worker.join();
    kvis::seh::g_fault_addr.store(0, std::memory_order_release);
    assert(g_worker_side_effects.load(std::memory_order_relaxed) == 0);
    // Drive control-thread fault reporting via subscribed client Pre ticks.
    assert(!g_client_pre_subs.empty());
    KilnTickInfo ti{};
    for (const PreSub s : std::vector<PreSub>(g_client_pre_subs)) s.fn(&ti, s.user);
    assert(g_raw_hooks.empty());
    assert(is(kMasksRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED));
    // Once faulted, further overrides never re-arm the hooks for this session.
    assert(set_ov(KILN_VISUAL_BODY_EYEBROW, KILN_VISUAL_ITEM, 2001, KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY) == KILN_OK);
    assert(g_raw_hooks.empty());
    stop();
}

}  // namespace

int main(int argc, char** argv) {
    const std::map<std::string, void (*)()> scenarios = {{"late", &late},       {"early", &early},     {"fault", &fault},
                                                         {"held", &held},       {"symbols", &symbols}, {"reorder", &reorder},
                                                         {"midway", &midway},   {"server", &server},   {"host", &host},
                                                         {"joined", &joined},   {"rejoined", &rejoined}, {"busy", &busy},
                                                         {"unasked", &unasked}, {"broken", &broken},   {"body_masks", &body_masks},
                                                         {"once", &once},         {"once_still", &once_still},
                                                         {"once_unposed", &once_unposed}, {"once_prop", &once_prop},
                                                         {"once_refused", &once_refused}, {"once_off", &once_off},
                                                         {"once_early", &once_early}, {"once_full", &once_full},
                                                         {"once_returns", &once_returns}, {"once_bones", &once_bones},
                                                         {"once_crowd", &once_crowd}, {"once_slow", &once_slow},
                                                         {"once_blind", &once_blind}, {"piece", &piece},
                                                         {"piece_before", &piece_before}, {"piece_unposed", &piece_unposed},
                                                         {"piece_posed", &piece_posed}, {"piece_off", &piece_off},
                                                         {"piece_blind", &piece_blind}, {"piece_dynamic", &piece_dynamic},
                                                         {"piece_removed", &piece_removed}, {"piece_no_move", &piece_no_move}};
    assert(argc == 2 && scenarios.count(argv[1]));
    scenarios.at(argv[1])();
    std::printf("visuals-ready %s: PASS\n", argv[1]);
}
