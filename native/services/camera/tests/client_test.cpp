// SPDX-License-Identifier: MIT
// kiln.camera's client side through the real entry point (camera.cpp + local.cpp) on a host: a fake core with
// kiln.gate.functions (real GameFunctionsCore recording tap hooks), kiln.caps (records the rows), kiln.client,
// kiln.types and a fake GetComponent.
// One scenario per process (the service keeps globals): run.sh runs each by name.
//   ok             both hooks, every local row, a lens through the hooks: only xmm6's low float changes, get_visual
//   no-constants   the renderer's layout constants are missing: no hook, the rows say why
//   no-capture     the capture place is not resolved: no write row, no snapshot
//   no-mid2        kiln.gate.functions is unavailable (older core)
//   no-client, short-client, no-state  writes need a usable client state callback, snapshots do not
//   bad-reflection RenderTransform is not the checked type: no follow profile (the only part that reads a position)
//   pose-row-off   the sigdb row camera.local_pose is off: that row only
//   sampler-fault  GetComponent answers another size in a world: the follow profile off until the next world
//   follow-refresh mid_select refreshes follow targets post-SimStep on ticked == 0 and ticked == 1 frames
//   follow-transitions FOLLOW_HEADING turning, renewal update, late-join target arrival, blend-out teardown & world 2
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <memory>
#include <set>
#include <string>
#include <thread>
#include <vector>

#include "services/kiln_camera.h"
#include "../photo_link.h"
#include "../level_view.h"
#include "game_functions/render.g.h"
#include "services/kiln_caps.h"
#include "services/kiln_client.h"
#include "services/kiln_hooks.h"
#include "services/kiln_types.h"
#include "services/game_functions_core.h"
#include "services/client_aim.h"
#include "services/client_input.h"
#include "../seh.h"
#include "../../world/flight_lead_view.h"

extern "C" KilnResult KILN_CALL kiln_plugin_main(const KilnApi*, KilnOwner, KilnPluginInfo*);
namespace kcam {
bool seh_done(KilnCameraDone fn, const KilnCameraResult* r, void* u) { fn(r, u); return true; }
bool seh_changed(KilnCameraChanged fn, const KilnCameraChange* r, void* u) { fn(r, u); return true; }
}  // namespace kcam

// Real input selection and aim, host memory and no building request.
namespace kiln::building_input {
void observe(const Observation&, const Memory&) {}
}
namespace kiln::guard {
bool copy(void* dst, uintptr_t src, size_t n) {
    std::memcpy(dst, reinterpret_cast<const void*>(src), n);
    return true;
}
}

static int checks;
#define CHECK(x)                                                         \
    do {                                                                 \
        ++checks;                                                        \
        if (!(x)) {                                                      \
            std::fprintf(stderr, "FAIL client:%d: %s\n", __LINE__, #x);  \
            std::exit(1);                                                \
        }                                                                \
    } while (0)

namespace {

constexpr KilnOwner kService = 10, kAuthor = 20;
constexpr uintptr_t kSelectAt = 0x1000, kCaptureAt = 0x2000;
constexpr uint32_t kAnyReason = UINT32_MAX;
constexpr float kNaturalFov = 1.13446f;

std::string scenario;
std::string str(KilnStr s) { return std::string(s.ptr ? s.ptr : "", s.len); }

const std::map<std::string, int64_t> kConstants = {
    {"stages/client.scene", 160}, {"stages/scene.view", 24}, {"stages/view.features", 16},
    {"camera/render.client_world", 464},     {"camera/render.pose_start", 4616872},   {"camera/render.pose_block1", 4616888},
    {"camera/render.pose_block2", 4616904},  {"camera/render.pose_tail", 4616920},    {"camera/render.near", 4616928},
    {"camera/render.far", 4616932},          {"camera/render.selected_fov", 4616936}, {"camera/render.proj_aspect", 4625336},
    {"camera/render.proj_near", 4625340},    {"camera/render.proj_far", 4625344},     {"camera/render.proj_fov", 4625348},
    // the client world's cells (voxel_source.cpp), small numbers of this test's own
    {"build/grid.interface", 0x40},          {"build/wrapper.world", 0x08},           {"build/voxel.level", 6},
    {"build/world.initialized", 0x10},       {"build/world.store", 0x18},             {"build/store.unavailable", 0x20},
    {"build/world.origin", 0x30},            {"build/world.levels", 0x80},            {"build/level.stride", 0x40},
};

// ---- kiln.hooks (owner observer) + kiln.gate.functions (real GameFunctionsCore) ----
struct Hook {
    uintptr_t at;
    KilnMidFn fn;
    void* user;
    int32_t priority;
    std::string label;
};
std::vector<Hook> hooks;
KilnHooksApi hooks_table{};
std::unique_ptr<kiln::gate::GameFunctionsCore> gf_core;
KilnGateFunctionsApi gf_table{};
KilnResult (KILN_CALL* orig_subscribe_tap)(KilnOwner, const KilnGameFuncTapDesc*, KilnGameTapFn, void*, KilnHandle*) = nullptr;
int32_t pending_priority = 0;
std::string pending_label;

KilnResult KILN_CALL wrap_subscribe_tap(KilnOwner owner, const KilnGameFuncTapDesc* desc, KilnGameTapFn fn, void* user,
                                        KilnHandle* out) {
    CHECK(owner == kService && desc);
    pending_priority = desc->priority;
    pending_label = str(desc->label);
    return orig_subscribe_tap(owner, desc, fn, user, out);
}

KilnOwnerRetiringFn retire{};
void* retire_user{};
KilnResult KILN_CALL subscribe_owner(KilnOwner, KilnOwnerRetiringFn fn, void* user, KilnHandle* h) {
    retire = fn;
    retire_user = user;
    *h = 99;
    return KILN_OK;
}
const Hook* hook_at(uintptr_t at) {
    for (const Hook& h : hooks)
        if (h.at == at) return &h;
    return nullptr;
}

// ---- kiln.caps: the newest report of each row ----
struct Row {
    uint32_t state = 99, reason = 0;
    std::string text;
};
std::map<std::string, Row> rows;
KilnCapsApi caps_table{};
KilnResult KILN_CALL report(KilnOwner owner, KilnStr name, uint32_t state, uint32_t reason, KilnStr text) {
    CHECK(owner == kService);
    CHECK((state == KILN_CAP_AVAILABLE) == (reason == KILN_CAP_REASON_NONE));
    rows[str(name)] = Row{state, reason, str(text)};
    return KILN_OK;
}
void available(const char* name) {
    const Row& r = rows[name];
    if (r.state != KILN_CAP_AVAILABLE) std::fprintf(stderr, "  row %s: state %u reason %u '%s'\n", name, r.state, r.reason, r.text.c_str());
    CHECK(r.state == KILN_CAP_AVAILABLE);
}
void unavailable(const char* name, uint32_t reason, const char* words = nullptr) {
    const Row& r = rows[name];
    if (r.state != KILN_CAP_UNAVAILABLE || (reason != kAnyReason && r.reason != reason))
        std::fprintf(stderr, "  row %s: state %u reason %u '%s'\n", name, r.state, r.reason, r.text.c_str());
    CHECK(r.state == KILN_CAP_UNAVAILABLE);
    CHECK(reason == kAnyReason || r.reason == reason);
    CHECK(!words || r.text.find(words) != std::string::npos);
    CHECK(r.text.find("does not have it yet") == std::string::npos);  // a reason, never "not built"
}

// ---- kiln.client: the local player ----
KilnClientApi client_table{};
KilnResult KILN_CALL client_state(KilnClientState* out) {
    out->side = KILN_SIDE_CLIENT;
    out->local_player = 1;
    out->flags = KILN_CLIENT_LOCAL_PLAYER | KILN_CLIENT_LIFECYCLE;
    return KILN_OK;
}

// ---- kiln.types: RenderTransform's reflection ----
struct FakeField {
    const char* name;
    const struct FakeType* type;
    uint64_t offset;
};
struct FakeType {
    const char* name;
    const char* qualified;
    uint32_t size;
    uint8_t kind;
    uint32_t hash;
    std::vector<FakeField> fields;
};
FakeType t_pos{"WorldPosition", "keen::WorldPosition", 24, KILN_TYPE_STRUCT, 1, {}};
FakeType t_quat{"Quaternion", "keen::Quaternion", 16, KILN_TYPE_STRUCT, 2, {}};
FakeType t_scale{"float3", "keen::float3", 12, KILN_TYPE_STRUCT, 3, {}};
FakeType t_wt{"WorldTransform", "keen::WorldTransform", 56, KILN_TYPE_STRUCT, 4, {{"position", &t_pos, 0}, {"orientation", &t_quat, 24}, {"scale", &t_scale, 40}}};
FakeType t_rt{"RenderTransform", "keen::ecs::RenderTransform", 176, KILN_TYPE_STRUCT, 0x3b8476dd, {{"transform", &t_wt, 0}}};
KilnTypesApi types_table{};
const KilnType* KILN_CALL type_by_hash(uint32_t hash) { return hash == t_rt.hash ? reinterpret_cast<const KilnType*>(&t_rt) : nullptr; }
KilnResult KILN_CALL type_info(const KilnType* type, KilnTypeInfo* out) {
    const auto* t = reinterpret_cast<const FakeType*>(type);
    out->name = KilnStr{t->name, std::strlen(t->name)};
    out->qualified_name = KilnStr{t->qualified, std::strlen(t->qualified)};
    out->type_size = t->size;
    out->kind = t->kind;
    out->hash = t->hash;
    out->field_count = static_cast<uint32_t>(t->fields.size());
    out->inner = nullptr;
    return KILN_OK;
}
KilnResult KILN_CALL type_field(const KilnType* type, uint32_t i, KilnTypeField* out) {
    const auto* t = reinterpret_cast<const FakeType*>(type);
    if (i >= t->fields.size()) return KILN_ERR_NOT_FOUND;
    out->name = KilnStr{t->fields[i].name, std::strlen(t->fields[i].name)};
    out->type = reinterpret_cast<const KilnType*>(t->fields[i].type);
    out->offset = t->fields[i].offset;
    return KILN_OK;
}

// ---- GetComponent of the client world: the local player (1) and a mount/horse (5) ----
struct Slice {
    const void* data;
    uint64_t size;
};
uint8_t render_transform[176];
uint8_t horse_transform[176];
bool horse_present = true;
uint64_t component_size = 176;
uint64_t player_reads = 0, horse_reads = 0;
const uintptr_t kWorld = 0x7ff612340000ull;
void set_transform(uint8_t dst[176], double x, double y, double z, float qx = 0, float qy = 0, float qz = 0, float qw = 1) {
    std::memset(dst, 0, 176);
    int64_t pos[3] = {static_cast<int64_t>(std::llround(x * 4294967296.0)),
                      static_cast<int64_t>(std::llround(y * 4294967296.0)),
                      static_cast<int64_t>(std::llround(z * 4294967296.0))};
    std::memcpy(dst, pos, sizeof pos);
    const float rot[4] = {qx, qy, qz, qw}, scale[3] = {1, 1, 1};
    std::memcpy(dst + 24, rot, sizeof rot);
    std::memcpy(dst + 40, scale, sizeof scale);
}
void fake_get_component(Slice* out, uintptr_t world, uint32_t hash, uint32_t entity) {
    CHECK(world == kWorld && hash == 0x3b8476dd);
    if (entity == 1) {
        ++player_reads;
        *out = Slice{render_transform, component_size};
    } else if (entity == 5) {
        ++horse_reads;
        *out = horse_present ? Slice{horse_transform, component_size} : Slice{nullptr, 0};
    } else {
        *out = Slice{nullptr, 0};
    }
}

// ---- ecs::VoxelGrid of the client world: 128 m each way round the origin, half-metre cells, two tiles along x and z ----
constexpr int32_t kTile = 128;
constexpr float kBaseSize = 32.0f;     // of level 0: 32 / 2^6 = 0.5 m
uint8_t grid_mem[0x100], wrapper_mem[0x40], voxels_mem[0x400], store_mem[0x40];
int32_t wall_from_z = INT32_MIN, wall_to_z = INT32_MIN;  // world cells: a wall across all x and y between them
bool cells_ready = true, cells_there = true;
uint32_t cell_reads = 0, cells_asked = 0;
struct CellRequest {
    uint16_t* data;
    uint64_t count;
    uint32_t dims[3], level;
    int32_t origin[3];
    uint32_t pad;
};
bool fake_cells_ready(void* wrapper, const float* at) {
    CHECK(wrapper == wrapper_mem && (reinterpret_cast<uintptr_t>(at) & 15) == 0);
    CHECK(at[0] >= -64 && at[0] < 64 && at[2] >= -64 && at[2] < 64);
    ++cells_asked;
    return cells_ready;
}
bool fake_cells_read(const CellRequest* r, void* wrapper) {
    CHECK(wrapper == wrapper_mem && cells_ready && r->count == 512 && r->level == 6 && r->dims[0] == 8 && r->dims[1] == 8 && r->dims[2] == 8);
    for (int a = 0; a < 3; ++a) CHECK(r->origin[a] >= 0 && r->origin[a] % 8 == 0);
    CHECK(r->origin[0] < 2 * kTile && r->origin[2] < 2 * kTile);
    ++cell_reads;
    for (uint32_t i = 0; i < 512; ++i) {
        const int32_t z = r->origin[2] + static_cast<int32_t>(i / 64);
        r->data[i] = z >= wall_from_z && z < wall_to_z ? 0xff05 : 0;  // full of the terrain's material 5
    }
    return true;
}
template <class T> void poke(uint8_t* at, T v) { std::memcpy(at, &v, sizeof v); }
void make_grid() {
    poke(grid_mem + 0x40, reinterpret_cast<uintptr_t>(wrapper_mem));
    poke(grid_mem + 0x48, reinterpret_cast<uintptr_t>(&fake_cells_read));
    poke(grid_mem + 0x58, reinterpret_cast<uintptr_t>(&fake_cells_ready));
    poke(wrapper_mem + 0x08, reinterpret_cast<uintptr_t>(voxels_mem));
    poke(voxels_mem + 0x10, uint32_t(1));
    poke(voxels_mem + 0x18, reinterpret_cast<uintptr_t>(store_mem));
    const float origin[3] = {-64, 0, -64};
    std::memcpy(voxels_mem + 0x30, origin, sizeof origin);
    const uint32_t level[4] = {kTile, kTile, 2, 2};
    std::memcpy(voxels_mem + 0x80 + 6 * 0x40, level, sizeof level);
}
uintptr_t KILN_CALL singleton(uintptr_t w, KilnStr name) {
    CHECK(w == kWorld && str(name) == "ecs::VoxelGrid");
    return cells_there ? reinterpret_cast<uintptr_t>(grid_mem) : 0;
}

// ---- the core ----
const KilnCameraApi* camera = nullptr;
std::vector<std::pair<KilnWorldEventFn, void*>> world_subs;
KilnTickFn client_pre = nullptr, server_pre = nullptr;
void* client_pre_user = nullptr;
bool live = false;

namespace ca = kiln::client_aim;
namespace ci = kiln::client_input;
constexpr ca::Layout input_layout{32, 56};
int64_t now_ns() {
    return std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now().time_since_epoch()).count();
}
bool input_ready = true;
KilnClientAimInternalApi aim_table{
    {sizeof(KilnClientAimInternalApi), KILN_CLIENT_AIM_INTERNAL_VERSION},
    +[](const char**) -> uint32_t { return input_ready; },
    +[](const char**) -> KilnResult {
        ci::set_aim_consumer(+[](uintptr_t record, uintptr_t, uintptr_t, KilnEntity entity, uint32_t session, uint32_t version) {
            ca::visit({record, entity, session, version}, now_ns(), input_layout, ci::guarded_memory());
        });
        return KILN_OK;
    },
    +[](const KilnClientAimPose* p) -> KilnResult { return ca::publish(*p, true, ci::selection().entity); },
    &ca::clear, &ca::stats,
};

// kiln-world's lean of a ridden mount (services/world/flight_lead_view.h): how far the horse on the screen is beside the
// server's one, in metres. 0: it leads nothing.
double led_metres = 0;
uint32_t KILN_CALL without_lead(uint32_t entity, kw::flight_lead::Pose* pose) {
    if (entity != 5 || led_metres == 0) return 0;
    pose->at[0] -= static_cast<int64_t>(led_metres * kw::flight_lead::kMetre);
    return 1;
}
const kw::flight_lead::Table lead_table{{sizeof(kw::flight_lead::Table), 1}, nullptr, nullptr, &without_lead};

const void* KILN_CALL service(KilnStr name, uint32_t) {
    const std::string n = str(name);
    if (n == KILN_CLIENT_AIM_INTERNAL_SERVICE && (scenario == "aim" || scenario == "aim-incomplete")) return &aim_table;
    if (n == KILN_HOOKS_SERVICE) return &hooks_table;
    if (n == KILN_GATE_FUNCTIONS_SERVICE) return scenario == "no-mid2" ? nullptr : &gf_table;
    if (n == KILN_CAPS_SERVICE) return &caps_table;
    if (n == KILN_CLIENT_SERVICE) return scenario == "no-client" ? nullptr : &client_table;
    if (n == KILN_TYPES_SERVICE) return &types_table;
    if (n == kw::flight_lead::kService) return &lead_table;
    return nullptr;  // no kiln.world, no kiln.players: no server Mode here
}
const kphoto::Api* photos{};
KilnResult KILN_CALL publish(KilnOwner, KilnStr name, const void* t) {
    if (str(name) == kphoto::service) {
        const auto& p = *static_cast<const kphoto::Api*>(t);
        photos = &p;
        CHECK(p.header.size == sizeof p && p.reserve && p.valid && p.release && p.selected && p.captured);
        return KILN_OK;
    }
    CHECK(str(name) == "kiln.camera");
    camera = static_cast<const KilnCameraApi*>(t);
    return KILN_OK;
}
bool KILN_CALL feature(KilnStr name) {
    const std::string n = str(name);
    return !(scenario == "pose-row-off" && n == "camera.local_pose") && !(scenario == "no-cells" && n == "build.read");
}
unsigned distance_warnings{}, radius_warnings{}, slope_warnings{}, shading_warnings{};
void KILN_CALL log(KilnOwner, int32_t type, KilnStr message) {
    if (type != KILN_LOG_WARN) return;
    if (str(message).find("over 400 m") != std::string::npos) ++distance_warnings;
    if (str(message).find("over 120 m") != std::string::npos) ++radius_warnings;
    if (str(message).find("cut slope") != std::string::npos) ++slope_warnings;
    if (str(message).find("Voxel shading") != std::string::npos) ++shading_warnings;
}
uint32_t KILN_CALL side() { return KILN_SIDE_CLIENT; }
bool KILN_CALL on_thread(uint32_t kind) { return kind == KILN_WORLD_CLIENT || kind == KILN_WORLD_SERVER; }
uintptr_t KILN_CALL world(uint32_t kind) { return kind == KILN_WORLD_CLIENT && live ? kWorld : 0; }
KilnResult KILN_CALL sub_world(KilnOwner, KilnWorldEventFn fn, void* user, KilnHandle* h) {
    world_subs.push_back({fn, user});
    *h = world_subs.size();
    return KILN_OK;
}
KilnResult KILN_CALL sub_tick(KilnOwner, uint32_t kind, int32_t phase, KilnTickFn fn, void* user, KilnHandle* h) {
    CHECK(phase == KILN_TICK_PRE);
    if (kind == KILN_WORLD_CLIENT) client_pre = fn, client_pre_user = user;
    else server_pre = fn;
    *h = 5;
    return KILN_OK;
}
KilnResult KILN_CALL symbol(KilnStr name, uintptr_t* out) {
    const std::string n = str(name);
    if (n == "camera/RenderFovSelected") return *out = kSelectAt, KILN_OK;
    if (n == "camera/VisualFrameReady" && scenario != "no-capture") return *out = kCaptureAt, KILN_OK;
    if (n == "GetComponent") return *out = reinterpret_cast<uintptr_t>(&fake_get_component), KILN_OK;
    if (n == "build/VoxelGridRead") return *out = reinterpret_cast<uintptr_t>(&fake_cells_read), KILN_OK;
    if (n == "build/VoxelGridReady") return *out = reinterpret_cast<uintptr_t>(&fake_cells_ready), KILN_OK;
    if (n == "build/voxel.base_size") return *out = reinterpret_cast<uintptr_t>(&kBaseSize), KILN_OK;
    return KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL constant(KilnStr name, int64_t* out) {
    if (scenario == "no-constants") return KILN_ERR_NOT_FOUND;
    const auto it = kConstants.find(str(name));
    if (it == kConstants.end()) return KILN_ERR_NOT_FOUND;
    *out = it->second;
    return KILN_OK;
}

void world_event(uint32_t what, uint32_t epoch) {
    live = what == KILN_WORLD_STARTED;
    KilnWorldEvent e{};
    e.size = sizeof e;
    e.event = what;
    e.kind = KILN_WORLD_CLIENT;
    e.session = epoch;
    e.world = kWorld;
    for (auto& [fn, user] : world_subs) fn(&e, user);
}
uint64_t step = 0;
void pre() {
    KilnTickInfo t{};
    t.size = sizeof t;
    t.world_kind = KILN_WORLD_CLIENT;
    t.step = ++step;
    client_pre(&t, client_pre_user);
}

// ---- a renderer the hooks read ----
std::vector<uint8_t> renderer(0x469400);
template <class T> void put(uint64_t off, T v) { std::memcpy(&renderer[off], &v, sizeof v); }
// Route the real camera wrappers around a primary draw and a nested view.
// Both draws use the same scene, lens and input values.
namespace draw {
namespace gr = kiln::gate::functions::render;
struct Input { uint8_t ignored[56]; kphoto::View eye; };
using View = void* (*)(void*, void*, void*, void*, void*);
View primary{}, view{};
void (*project)(void*, const void*){};
void* (*mesh)(void*, const void*, void*, uint64_t){};
void* (*brick)(void*, void*, void*){};
unsigned links{}, seen{};
const void* portal{};
struct State { uint32_t pad[4]{}; uint32_t features{0x5aa5}; } state, second;
struct Scene { uint64_t pad[3]{}; State* view{&state}; } scene, other_scene{{},&second};
int target{}, context{};
uint32_t original{};
bool interrupt{}, unwind{}, replaced{}, near_plane{}, after_projection{}, leaning{};
bool nested{};
enum class Parts { both, cut, terrain };
Parts parts{};
double x{};
bool expect_cut() { return x != 0 && !nested && !near_plane && parts != Parts::terrain; }
bool expect_focus() { return x != 0 && !nested && parts != Parts::cut; }
float radius{};
kphoto::Pin pin{};
kphoto::Draw photo{};
kcam::level::Parameters stock{{32,128,256}, {0x1b,0x67}};
struct Focus { int64_t pos[3]; uint8_t rest[72]; } feet{{0,0,0}, {0x42,0x55}};
void check_focus(const void* f) {
    int64_t centre[] = {int64_t(x * 4294967296.), 9LL << 32, -(3LL << 31)};
    if (std::memcmp(f, expect_focus() ? centre : feet.pos, sizeof centre)) {
        int64_t got[3];
        std::memcpy(got,f,sizeof got);
        std::fprintf(stderr,"step %llu, nested %d, expected x %f, got %f,%f,%f\n",
                     static_cast<unsigned long long>(step),nested,x,got[0]/4294967296.,got[1]/4294967296.,got[2]/4294967296.);
        CHECK(false);
    }
}
void* terrain(void* o, const void* focus, void* arg, uint64_t n) {
    CHECK(n == 95);
    check_focus(focus);
    auto want = stock;
    if (expect_focus() && radius) {
        want.radii[0] = radius;
        want.radii[1] = float(radius * 2.6);
        want.radii[2] = float(radius * 3.2);
    }
    CHECK(!std::memcmp(arg, &want, sizeof want));
    ++seen;
    return o;
}
void* bricks(void* o, void*, void* f) {
    check_focus(f);
    CHECK(!std::memcmp(static_cast<uint8_t*>(f)+24, feet.rest, sizeof feet.rest));
    ++seen;
    return o;
}
void projection(void* output, const void* arg) {
    uint32_t kind{};
    std::memcpy(&kind, arg, 4);
    if (portal) {
        CHECK(arg == portal && !kind);
        return;
    }
    CHECK(kind == (expect_cut() ? 4u : 0u));
    if (kind) {
        auto* m = static_cast<float*>(output);
        std::memcpy(m, static_cast<const uint8_t*>(arg)+4, 64);
        for (int c = 0; c < 16; c += 4) m[c+2] = m[c+3] - m[c+2];
    }
    ++seen;
}
void* execute(void* r, void* s, void* c, void* input, void* t) {
    CHECK(state.features == original && second.features == 0x5aa5);
    if (after_projection) return r;
    if (!nested) {
        nested = true;
        int other{};
        CHECK(view(r,s,c,input,&other) == r);
        nested = false;
    }
    auto& v = static_cast<Input*>(input)->eye;
    kcam::level::Perspective lens{0,16.f/9,v.near_plane,v.far_plane,v.fov,{},0,1};
    const auto before = lens;
    auto params = stock;
    auto focus = feet;
    CHECK(mesh(t,focus.pos,&params,95) == t);
    float matrix[16]{};
    if (expect_cut()) {
        auto other = lens;
        other.near_plane = 6;
        const auto copy = other;
        portal = &other;
        project(matrix,portal);
        portal = nullptr;
        CHECK(!std::memcmp(&copy,&other,sizeof other) && v.near_plane == before.near_plane);
    }
    project(matrix,&lens);
    CHECK(state.features == (expect_cut() ? original & ~1u : original));
    if (expect_cut()) {
        // Suspend the change even when an inner view reuses the very same scene.
        after_projection = true;
        CHECK(view(r,&other_scene,c,input,t) == r);
        CHECK(view(r,s,c,input,t) == r);
        after_projection = false;
        CHECK(state.features == (original & ~1u) && second.features == 0x5aa5);
        if (interrupt) return nullptr;
        if (unwind) throw 77;
        if (replaced) state.features = 0x42;
    }
    CHECK(!std::memcmp(&lens,&before,sizeof lens));
    if (expect_cut()) {
        CHECK(v.near_plane >= (leaning ? 20 : 30) && v.near_plane < 32);
        CHECK((matrix[2] != 0) == leaning);
    }
    else CHECK(v.near_plane == before.near_plane);
    CHECK(brick(t,s,&focus) == t);
    CHECK(!std::memcmp(&focus,&feet,sizeof feet) && !std::memcmp(&params,&stock,sizeof stock));
    return r;
}
void* dispatch(void* r, void* s, void* c, void* i, void* t) { return view(r,s,c,i,t); }
void install() {
    gf_table.wrap = [](KilnOwner owner, uint32_t id, const KilnHookOrder*, void* fn, void** next, KilnHandle* h) -> KilnResult {
        CHECK(owner == kService);
        if (id == gr::view::kStableId) { view = reinterpret_cast<View>(fn); *next = reinterpret_cast<void*>(execute); }
        else if (id == gr::brickFocus::kStableId) { brick = reinterpret_cast<decltype(brick)>(fn); *next = reinterpret_cast<void*>(bricks); }
        else if (id == gr::sceneMesher::kStableId) { mesh = reinterpret_cast<decltype(mesh)>(fn); *next = reinterpret_cast<void*>(terrain); }
        else return KILN_ERR_UNAVAILABLE;
        *h = ++links;
        return KILN_OK;
    };
    gf_table.wrap_call = [](KilnOwner owner, KilnStr name, const KilnHookOrder*, void* fn, void** next, KilnHandle* h) -> KilnResult {
        CHECK(owner == kService);
        if (str(name) == "render.primaryFrame#primaryView") { primary = reinterpret_cast<View>(fn); *next = reinterpret_cast<void*>(dispatch); }
        else if (str(name) == "render.sceneDraw#sceneProjection") { project = reinterpret_cast<decltype(project)>(fn); *next = reinterpret_cast<void*>(projection); }
        else return KILN_ERR_UNAVAILABLE;
        *h = ++links;
        return KILN_OK;
    };
}
void run() {
    CHECK(links == 5);
    std::memcpy(&renderer[4625340], &renderer[4616928], 8);
    Input in{};
    std::memcpy(&in.eye.position, &renderer[4616872], 68);
    const Input before = in;
    if (pin.id) {
        photo.view = in.eye;
        photo.aspect = 16.f/9;
        CHECK(photos->selected(pin,reinterpret_cast<uintptr_t>(renderer.data()),photo));
        CHECK(photo.cut.enabled && photo.cut.height == 12 && photo.view.near_plane == 2);
        CHECK((photo.cut.rise_x != 0) == leaning);
        if (leaning) CHECK(photo.cut.point_x == 4.25 && photo.cut.point_z == -1.5 && photo.cut.rise_z == .4f);
    }
    int result{};
    seen = 0;
    original = state.features;
    try {
        CHECK(primary(&result,&scene,&context,&in,&target) == (interrupt ? nullptr : &result));
        CHECK(!unwind);
    } catch (int value) {
        CHECK(unwind && value == 77);
    }
    CHECK(state.features == (replaced ? 0x42 : original) && second.features == 0x5aa5);
    CHECK(seen == (interrupt || unwind ? 5u : 6u) && !std::memcmp(&in,&before,sizeof in));
}
} // namespace draw

void stock_frame() {
    put<uint64_t>(464, kWorld);
    int64_t pos[3] = {0, static_cast<int64_t>(1.7 * 4294967296.0), 0};
    std::memcpy(&renderer[4616872], pos, sizeof pos);
    const float rot[4] = {0, 0, 0, 1}, scale[3] = {1, 1, 1};
    std::memcpy(&renderer[4616872 + 24], rot, sizeof rot);
    std::memcpy(&renderer[4616872 + 40], scale, sizeof scale);
    const float lens[4] = {16.f / 9.f, 0.1f, 1000.f, kNaturalFov};
    std::memcpy(&renderer[4625336], lens, sizeof lens);
    if (scenario == "level") {
        put(160, &draw::scene);
        put(4616872+8, 42LL << 32);
        put(4616872+24, .70710677f);
        put(4616872+36, .70710677f);
        put(4616928, .1f);
        put(4616932, 1000.f);
    }
}
// One frame through the two hooks; returns the select hook's xmm6 low float.
float frame() {
    stock_frame();
    KilnRegisters regs;
    std::memset(&regs, 0xab, sizeof regs);
    regs.r13 = reinterpret_cast<uintptr_t>(renderer.data());
    std::memcpy(regs.xmm6.bytes, &kNaturalFov, 4);
    KilnRegisters before = regs;
    const Hook* sel = hook_at(kSelectAt);
    CHECK(sel);
    sel->fn(&regs, sel->user);
    // only xmm6's low float may differ
    CHECK(std::memcmp(regs.xmm6.bytes + 4, before.xmm6.bytes + 4, 12) == 0);
    std::memcpy(before.xmm6.bytes, regs.xmm6.bytes, 4);
    CHECK(std::memcmp(&regs, &before, sizeof regs) == 0);
    float fov = 0;
    std::memcpy(&fov, regs.xmm6.bytes, 4);
    put<float>(4616936, fov);  // the original store
    put<float>(4625348, fov);  // frame preparation's copy
    if (draw::links) draw::run();
    if (const Hook* cap = hook_at(kCaptureAt)) {
        KilnRegisters c;
        std::memset(&c, 0, sizeof c);
        c.rsi = reinterpret_cast<uintptr_t>(renderer.data());
        cap->fn(&c, cap->user);
    }
    if (draw::pin.id) {
        CHECK(photos->captured(draw::pin,reinterpret_cast<uintptr_t>(renderer.data()),draw::photo));
        auto wrong = draw::photo;
        wrong.cut.rise_z += .01f;
        CHECK(!photos->captured(draw::pin,reinterpret_cast<uintptr_t>(renderer.data()),wrong));
    }
    return fov;
}

struct Done {
    bool seen = false;
    KilnCameraResult r{};
};
void KILN_CALL on_done(const KilnCameraResult* r, void* user) {
    auto* d = static_cast<Done*>(user);
    d->seen = true;
    d->r = *r;
}

KilnCameraRequest lens(float degrees) {
    KilnCameraRequest q{};
    q.size = sizeof q;
    q.endpoint = KILN_CAMERA_LOCAL_VISUAL;
    q.parts = KILN_CAMERA_LENS;
    q.lens_source = KILN_CAMERA_LENS_CONSTANT;
    q.fov_y_degrees = degrees;
    q.duration_ms = 10000;
    q.profile.rotation[3] = 1;
    return q;
}

uint64_t local_bits() {
    uint64_t m = 0;
    CHECK(camera->capabilities(KILN_CAMERA_LOCAL_VISUAL, 0, &m) == KILN_OK);
    return m;
}

// what goes with the follow profile: without its target's position there is nothing to keep clear of rock, and no speed
constexpr uint64_t kFollow = KILN_CAMERA_CAP_LOCAL_PROFILE | KILN_CAMERA_CAP_LOCAL_CLOSER | KILN_CAMERA_CAP_LOCAL_MOTION | KILN_CAMERA_CAP_LOCAL_TILT;
constexpr uint64_t kWrites = KILN_CAMERA_CAP_LOCAL_FOV | KILN_CAMERA_CAP_LOCAL_POSE | KILN_CAMERA_CAP_LOCAL_SHAKE | KILN_CAMERA_CAP_LOCAL_KICK | kFollow;

}  // namespace

int main(int argc, char** argv) {
    scenario = argc > 1 ? argv[1] : "ok";
    hooks_table.header = {static_cast<uint32_t>(sizeof hooks_table), KILN_HOOKS_VERSION};
    hooks_table.subscribe_owner_retiring = &subscribe_owner;
    caps_table.header = {sizeof caps_table, KILN_CAPS_VERSION};
    caps_table.report = &report;
    client_table.header = {sizeof client_table, KILN_CLIENT_VERSION};
    client_table.state = scenario == "no-state" ? nullptr : &client_state;
    if (scenario == "short-client") client_table.header.size = offsetof(KilnClientApi, state);
    types_table.header = {sizeof types_table, KILN_TYPES_VERSION};
    types_table.type_by_hash = &type_by_hash;
    types_table.type_info = &type_info;
    types_table.type_field = &type_field;
    if (scenario == "aim-incomplete") aim_table.stats = nullptr;
    if (scenario == "bad-reflection") t_rt.size = 160;
    set_transform(render_transform, 0, 1, 0);
    set_transform(horse_transform, 10, 0, 0);
    make_grid();

    kiln::gate::GameFunctionsEnv env{};
    env.side = KILN_SIDE_CLIENT;
    env.resolve_symbol = [](void*, std::string_view name, uintptr_t* out) -> bool {
        return symbol(KilnStr{name.data(), name.size()}, out) == KILN_OK;
    };
    env.feature_on = [](void*, std::string_view name) -> bool {
        return feature(KilnStr{name.data(), name.size()});
    };
    env.on_thread = [](void*, uint32_t) -> bool { return true; };
    env.owner_alive = [](void*, KilnOwner) -> bool { return true; };
    env.install_tap_hook = [](void*, uint32_t, uint32_t, uintptr_t target, bool, KilnMidFn trampoline,
                              void* trampoline_user, KilnHandle* out) -> KilnResult {
        hooks.push_back({target, trampoline, trampoline_user, pending_priority, pending_label});
        *out = hooks.size();
        return KILN_OK;
    };
    env.call_with_frame = [](void*, uintptr_t target, KilnCallFrame* frame, uint32_t) -> bool {
        if (target == reinterpret_cast<uintptr_t>(&fake_get_component)) {
            auto* out_slice = reinterpret_cast<Slice*>(static_cast<uintptr_t>(frame->gpr[0]));
            fake_get_component(out_slice, static_cast<uintptr_t>(frame->gpr[1]),
                               static_cast<uint32_t>(frame->gpr[2]), static_cast<uint32_t>(frame->gpr[3]));
            frame->rax = reinterpret_cast<uint64_t>(out_slice);
            return true;
        }
        return false;
    };
    gf_core = std::make_unique<kiln::gate::GameFunctionsCore>(env);
    gf_table = *gf_core->table();
    if (scenario.starts_with("level")) {
        draw::install();
        gf_table.find_call = [](KilnStr, KilnGameCallPointInfo* info) -> KilnResult { info->available = 1; return KILN_OK; };
        gf_table.state = [](uint32_t id) -> uint32_t {
            namespace gr = kiln::gate::functions::render;
            if (id == gr::view::kStableId || id == gr::projectionMatrix::kStableId) return KILN_GF_STATE_RESOLVED;
            if (id == gr::sceneMesher::kStableId) return scenario == "level-no-mesh" ? 0 : KILN_GF_STATE_RESOLVED;
            if (id == gr::brickFocus::kStableId) return scenario == "level-no-brick" ? 0 : KILN_GF_STATE_RESOLVED;
            return gf_core->table()->state(id);
        };
    }
    orig_subscribe_tap = gf_table.subscribe_tap;
    gf_table.subscribe_tap = &wrap_subscribe_tap;

    KilnApi api{};
    api.size = sizeof api;
    api.abi_version = KILN_ABI_VERSION;
    api.service = &service;
    api.register_service = &publish;
    api.feature = &feature;
    api.log = &log;
    api.side = &side;
    api.on_world_thread = &on_thread;
    api.world = &world;
    api.subscribe_world = &sub_world;
    api.subscribe_world_tick = &sub_tick;
    api.symbol = &symbol;
    api.constant = &constant;
    api.singleton = &singleton;
    KilnPluginInfo info{};
    CHECK(kiln_plugin_main(&api, kService, &info) == KILN_OK);
    CHECK(camera && client_pre && info.on_ready);
    info.on_ready(nullptr);
    available("camera.service");

    KilnCameraVisual v{};
    uint32_t why = 0;
    if (scenario == "no-constants" || scenario == "no-mid2") {
        CHECK(hooks.empty());
        CHECK(local_bits() == 0);
        const uint32_t reason = scenario == "no-mid2" ? KILN_CAP_REASON_SERVICE_OLDER : KILN_CAP_REASON_SYMBOL_MISSING;
        for (const char* r : {"camera.local_fov", "camera.local_pose", "camera.local_profile", "camera.local_shake", "camera.local_closer", "camera.local_motion", "camera.local_tilt", "camera.local_kick", "camera.rendered_snapshot"}) unavailable(r, reason);
        v.size = sizeof v;
        CHECK(camera->get_visual(&v, &why) == KILN_ERR_UNAVAILABLE);
        std::printf("camera client %s: PASS (%d checks)\n", scenario.c_str(), checks);
        return 0;
    }
    if (scenario == "no-capture") {
        CHECK(hooks.size() == 1 && hooks[0].at == kSelectAt);
        CHECK(local_bits() == 0);
        for (const char* r : {"camera.local_fov", "camera.local_pose", "camera.local_profile", "camera.local_shake", "camera.local_closer", "camera.local_motion", "camera.local_tilt", "camera.local_kick", "camera.rendered_snapshot"})
            unavailable(r, KILN_CAP_REASON_SYMBOL_MISSING, "camera/VisualFrameReady");
        std::printf("camera client %s: PASS (%d checks)\n", scenario.c_str(), checks);
        return 0;
    }
    // both hooks, after the other links on their place
    CHECK(hooks.size() == 2 && hooks[0].at == kSelectAt && hooks[1].at == kCaptureAt);
    CHECK(hooks[0].priority == -100 && hooks[1].priority == -100 && hooks[0].label == "camera/RenderFovSelected" && hooks[1].label == "camera/VisualFrameReady");
    available("camera.rendered_snapshot");
    if (scenario == "no-client" || scenario == "short-client" || scenario == "no-state") {
        world_event(KILN_WORLD_STARTED, 1);
        pre();
        Done d;
        KilnCameraRequest q = lens(40);
        KilnCameraLease lease = 0;
        CHECK(camera->apply(kAuthor, &q, &lease, &on_done, &d) == KILN_ERR_UNAVAILABLE && !lease);
        CHECK(local_bits() == KILN_CAMERA_CAP_RENDERED_SNAPSHOT);
        for (const char* r : {"camera.local_fov", "camera.local_pose", "camera.local_profile", "camera.local_shake", "camera.local_closer", "camera.local_motion", "camera.local_tilt", "camera.local_kick"})
            unavailable(r, scenario == "no-client" ? KILN_CAP_REASON_SERVICE_MISSING : KILN_CAP_REASON_SERVICE_OLDER, "kiln.client");
        std::printf("camera client %s: PASS (%d checks)\n", scenario.c_str(), checks);
        return 0;
    }
    available("camera.local_fov");
    if (scenario.starts_with("level")) {
        world_event(KILN_WORLD_STARTED, 1);
        pre();
        frame();
        CHECK(local_bits() & KILN_CAMERA_CAP_LOCAL_CUT);
        CHECK(bool(local_bits() & KILN_CAMERA_CAP_LOCAL_DETAIL) == (scenario == "level"));
        auto q = lens(55);
        q.parts |= KILN_CAMERA_DETAIL_CENTRE;
        KilnCameraLease id{};
        Done d;
        CHECK(!draw::links);
        CHECK(draw::state.features == 0x5aa5);
        if (scenario != "level") {
            CHECK(camera->apply(kAuthor, &q, &id, &on_done, &d) == KILN_ERR_UNAVAILABLE && !id && !draw::links);
        } else {
            q.parts |= KILN_CAMERA_CLIP | KILN_CAMERA_CUT_ABOVE;
            q.near_plane = 2;
            q.far_plane = 500;
            q.cut_above = 12;
            q.detail_centre[0] = draw::x = 170.25;
            q.detail_centre[1] = 9;
            q.detail_centre[2] = -1.5;
            draw::radius = 80;
            draw::feet.pos[0] = 170LL << 32;  // the game can use the distant eye as its own focus
            auto start = [&] {
                d = {};
                CHECK(camera->apply(kAuthor, &q, &id, &on_done, &d) == KILN_OK && id);
                pre(); frame(); pre();
                CHECK(d.seen && d.r.ok);
            };
            available("camera.local_cut");
            CHECK(!shading_warnings && rows["camera.local_cut"].text.find("Voxel shading") != std::string::npos);
            start();
            CHECK(shading_warnings == 1 && photos && photos->brick_status);
            photos->brick_status(true);
            available("camera.local_cut");
            CHECK(rows["camera.local_cut"].text.empty());
            photos->brick_status(false);
            available("camera.local_cut");
            CHECK(rows["camera.local_cut"].text.find("Voxel shading") != std::string::npos);
            v.size = sizeof v;
            CHECK(camera->get_visual(&v,&why) == KILN_OK && v.valid && v.near_plane == 2 && v.far_plane == 500);
            KilnCameraLeaseInfo info{};
            info.size = KILN_CAMERA_LEASE_INFO_CLIP_BYTES;
            info.request.cut_above = -123;
            CHECK(camera->lease_info(id,&info,nullptr,0) == KILN_OK && info.request.cut_above == -123);
            CHECK(info.request.near_plane == 2 && info.request.size == 448 && info.revision == 1);
            draw::pin = {123,kAuthor,id,1,1,1};
            CHECK(photos && photos->reserve(draw::pin,+[](uint64_t) {}));
            frame();
            photos->release(draw::pin.id);
            draw::pin = {};
            pre();
            draw::state.features &= ~1u;
            frame(); pre(); // already off
            draw::state.features |= 1u;
            draw::replaced = true;
            frame(); pre(); // another writer changed the word
            draw::replaced = false;
            draw::state.features = 0x5aa5;
            draw::interrupt = true;
            frame(); pre(); // no result from the underlying draw
            draw::interrupt = false;
            // An unmatched capture ends the lease. Confirm a clean stock
            // draw and take a fresh lease before testing a thrown exception.
            auto after_break = [&] {
                info.size = sizeof info;
                CHECK(camera->lease_info(id,&info,nullptr,0) == KILN_ERR_NOT_FOUND);
                draw::x = draw::radius = 0;
                frame(); pre();
                draw::x = q.detail_centre[0];
                draw::radius = 80;
                start();
            };
            after_break();
            draw::unwind = true;
            frame(); pre();
            draw::unwind = false;
            after_break();
            auto update = [&](const KilnCameraRequest& request) {
                Done updated;
                CHECK(camera->update(kAuthor,id,KILN_CAMERA_PRESERVE_TIMELINE,&request,&on_done,&updated) == KILN_OK);
                pre(); frame(); pre();
                CHECK(updated.seen && updated.r.ok);
            };
            draw::feet.pos[0] = 0;
            q.detail_centre[0] = draw::x = 72; // pan back through the threshold
            update(q);
            q.detail_centre[0] = draw::x = 4.25;
            draw::radius = 0;
            update(q);
            q.parts |= KILN_CAMERA_DETAIL_RADIUS;
            q.detail_radius = draw::radius = 120;
            update(q);
            info.size = sizeof info;
            CHECK(camera->lease_info(id,&info,nullptr,0) == KILN_OK && info.revision == 4);
            CHECK(info.request.detail_centre[0] == draw::x && info.request.detail_radius == 120);
            CHECK(!distance_warnings && !radius_warnings);
            auto ramp = q;
            ramp.parts |= KILN_CAMERA_CUT_SLOPE;
            ramp.cut_point_x = 4.25;
            ramp.cut_point_z = -1.5;
            ramp.cut_rise_x = ramp.cut_rise_z = .4f;
            draw::leaning = true;
            update(ramp);
            CHECK(camera->lease_info(id,&info,nullptr,0) == KILN_OK && info.revision == 5);
            CHECK(info.request.cut_point_x == 4.25 && info.request.cut_rise_x == .4f);
            draw::pin = {124,kAuthor,id,5,1,1};
            CHECK(photos->reserve(draw::pin,+[](uint64_t) {}));
            frame();
            photos->release(draw::pin.id);
            draw::pin = {};
            pre();
            ramp.cut_above = 42; // 1.1 m vertically from the eye, less than 1 m normally
            draw::near_plane = true;
            update(ramp);
            ramp.cut_above = 50; // under the ramp
            update(ramp);
            CHECK(slope_warnings == 1 && shading_warnings == 1);
            draw::near_plane = draw::leaning = false;
            auto only = q;
            only.parts &= ~(KILN_CAMERA_CLIP | KILN_CAMERA_LENS);
            only.lens_source = KILN_CAMERA_LENS_NONE;
            only.fov_y_degrees = 0;
            only.detail_centre[0] = draw::x = 410;
            only.detail_radius = draw::radius = 140;
            update(only);
            frame(); pre();
            CHECK(distance_warnings == 1 && radius_warnings == 1);
            CHECK(camera->get_visual(&v,&why) == KILN_OK && v.valid && v.near_plane == .1f && v.far_plane == 1000);
            only.parts = KILN_CAMERA_DETAIL_CENTRE | KILN_CAMERA_DETAIL_RADIUS;
            draw::parts = draw::Parts::terrain;
            update(only);
            only.parts = KILN_CAMERA_CUT_ABOVE;
            draw::parts = draw::Parts::cut;
            update(only);
            CHECK(distance_warnings == 1 && radius_warnings == 1);
            draw::parts = draw::Parts::both;
            draw::x = draw::radius = 0;
            update(lens(55));
            draw::x = q.detail_centre[0];
            draw::radius = 120;
            update(q);
            auto end = [&](KilnOwner owner) {
                Done ended;
                CHECK(camera->end(owner,id,&on_done,&ended) == KILN_OK);
                draw::x = draw::radius = 0;
                pre(); frame(); pre();
                CHECK(ended.seen && ended.r.ok);
            };
            end(kAuthor);
            draw::x = q.detail_centre[0];
            draw::radius = 120;
            start();
            auto replacement = lens(70);
            replacement.priority = q.priority + 1;
            Done won;
            CHECK(camera->apply(kAuthor+1,&replacement,&id,&on_done,&won) == KILN_OK);
            draw::x = draw::radius = 0;
            pre(); frame(); pre();
            CHECK(won.seen && won.r.ok);
            end(kAuthor+1);
            draw::x = q.detail_centre[0];
            draw::radius = 120;
            start();
            world_event(KILN_WORLD_STOPPING,1);
            draw::x = draw::radius = 0;
            frame();
            world_event(KILN_WORLD_STARTED,2);
            pre(); frame();
            draw::x = q.detail_centre[0];
            draw::radius = 120;
            start();
            retire(kAuthor,retire_user);
            draw::x = draw::radius = 0;
            pre(); frame();
        }
        std::printf("camera client %s: PASS (%d checks)\n", scenario.c_str(), checks);
        return 0;
    }
    if (scenario == "aim") {
        available("camera.local_aim");
        world_event(KILN_WORLD_STARTED, 7);
        ci::publish(1, 7);
        pre();
        KilnCameraKey key{};
        key.pose.position[0] = 8.25;
        key.pose.rotation[1] = key.pose.rotation[3] = 0.70710677f;
        auto q = lens(0);
        q.parts = KILN_CAMERA_PATH;
        q.lens_source = KILN_CAMERA_LENS_NONE;
        q.input_policy = KILN_CAMERA_AIM_TOO;
        q.keys = &key;
        q.key_count = 1;
        Done d;
        KilnCameraLease lease = 0;
        CHECK(camera->apply(kAuthor, &q, &lease, &on_done, &d) == KILN_OK && lease);
        frame();
        pre();
        CHECK(!d.seen);
        uint32_t world_step = 123;
        const uintptr_t wp = reinterpret_cast<uintptr_t>(&world_step);
        const uintptr_t input = reinterpret_cast<uintptr_t>(&wp);
        uint8_t record[96]{};
        const uintptr_t address = reinterpret_cast<uintptr_t>(record);
        record[72] = 0x55;
        ci::visit(input, address, 2, {0, 0});
        CHECK(!record[36]);
        ci::set_consumer(+[](uintptr_t, uintptr_t, uintptr_t, KilnEntity, uint32_t, uint32_t) { ci::publish(2, 7); });
        ci::visit(input, address, 1, {0, 0});
        CHECK(!record[36]);  // a preceding callback changed the selection
        ci::set_consumer(nullptr);
        ci::publish(1, 7);
        ci::visit(input, address, 1, {0, 0});
        CHECK(!std::memcmp(record + 32, &renderer[4616872], 40) && record[72] == 0x55);
        ca::message({address, 1, 7, world_step}, now_ns(), input_layout, ci::guarded_memory());
        pre();
        CHECK(d.seen && d.r.ok && d.r.frame == 1);
        // Block the next writer. Only the message guard runs before the game copies the same record again.
        ca::message({address, 1, 7, ++world_step}, now_ns(), input_layout, ci::guarded_memory());
        const uint8_t original[40]{};
        CHECK(!std::memcmp(record + 32, original, 40) && record[72] == 0x55);
        input_ready = false;
        pre();
        unavailable("camera.local_aim", KILN_CAP_REASON_FAULTED);
        CHECK((local_bits() & KILN_CAMERA_CAP_LOCAL_AIM) == 0);
        ci::visit(input, address, 1, {0, 0});
        CHECK(!std::memcmp(record + 32, original, 40));
        std::printf("camera client aim: PASS (%d checks)\n", checks);
        return 0;
    }
    if (scenario == "aim-incomplete") unavailable("camera.local_aim", KILN_CAP_REASON_SERVICE_OLDER);
    if (scenario == "bad-reflection" || scenario == "pose-row-off") {
        if (scenario == "bad-reflection") {
            // a path and a shake read no position: only the follow profile needs the sampler
            CHECK(local_bits() == ((kWrites & ~kFollow) | KILN_CAMERA_CAP_RENDERED_SNAPSHOT));
            for (const char* r : {"camera.local_profile", "camera.local_closer", "camera.local_motion", "camera.local_tilt"}) unavailable(r, KILN_CAP_REASON_SYMBOL_MISSING, "RenderTransform");
            for (const char* r : {"camera.local_pose", "camera.local_shake"}) available(r);
        } else {
            // no place of the camera to write: no push either
            CHECK(local_bits() == (kWrites & ~(KILN_CAMERA_CAP_LOCAL_POSE | KILN_CAMERA_CAP_LOCAL_KICK)) + KILN_CAMERA_CAP_RENDERED_SNAPSHOT);
            for (const char* r : {"camera.local_pose", "camera.local_kick"}) unavailable(r, KILN_CAP_REASON_SYMBOL_MISSING, "camera.local_pose");
            available("camera.local_profile");
        }
        std::printf("camera client %s: PASS (%d checks)\n", scenario.c_str(), checks);
        return 0;
    }
    for (const char* r : {"camera.local_pose", "camera.local_profile", "camera.local_shake", "camera.local_motion", "camera.local_tilt", "camera.local_kick"}) available(r);
    if (scenario == "no-cells") {
        // terrain cannot be read on this build: only staying clear of it is off, and a profile that asks for it still works
        CHECK(local_bits() == ((kWrites & ~KILN_CAMERA_CAP_LOCAL_CLOSER) | KILN_CAMERA_CAP_RENDERED_SNAPSHOT));
        unavailable("camera.local_closer", KILN_CAP_REASON_SYMBOL_MISSING, "build.read");
    } else {
        available("camera.local_closer");
        CHECK(local_bits() == (kWrites | KILN_CAMERA_CAP_RENDERED_SNAPSHOT));
    }

    world_event(KILN_WORLD_STARTED, 1);
    if (scenario == "closer" || scenario == "no-cells") {
        // The camera is asked 8 m behind the horse at z 0, 2 m up: z -8. A wall fills the cells from z -6 to -4 (its near
        // face at -4): the camera stops with its 0.3 m ball touching it.
        wall_from_z = 116, wall_to_z = 120;  // (-6 + 64) / 0.5 and (-4 + 64) / 0.5
        KilnCameraRequest fq{};
        fq.size = sizeof fq;
        fq.endpoint = KILN_CAMERA_LOCAL_VISUAL;
        fq.parts = KILN_CAMERA_PROFILE;
        fq.duration_ms = 60000;
        fq.profile.size = sizeof fq.profile;
        fq.profile.follow_entity = 5;
        fq.profile.distance = 8.0f;
        fq.profile.offset_world_y = 2.0f;
        fq.profile.rotation_mode = KILN_CAMERA_FREE_ORBIT;
        fq.profile.rotation[3] = 1.0f;
        fq.profile.collision_policy = KILN_CAMERA_COLLISION_NONE;
        Done none, closer;
        KilnCameraLease held = 0;
        CHECK(camera->apply(kAuthor, &fq, &held, &on_done, &none) == KILN_OK && held);
        pre();
        frame();
        v.size = sizeof v;
        CHECK(camera->get_visual(&v, &why) == KILN_OK && v.valid == 1);
        CHECK(std::fabs(v.pose.position[2] + 8.0) < 1e-6 && v.held_closer_metres == 0);
        CHECK(!cells_asked && !cell_reads);  // nobody asked to stay clear of anything: the cells are not looked at
        fq.profile.collision_policy = KILN_CAMERA_COLLISION_CLOSER;
        fq.closer = KilnCameraCloser{0.3f, 1.5f, 0, 0};
        pre();  // the first one's answer: an update of a lease that is still waiting for its frame would replace it
        CHECK(camera->update(kAuthor, held, KILN_CAMERA_PRESERVE_TIMELINE, &fq, &on_done, &closer) == KILN_OK);
        pre();
        frame();
        pre();
        CHECK(none.seen && none.r.ok && closer.seen && closer.r.ok);
        CHECK(camera->get_visual(&v, &why) == KILN_OK && v.valid == 1);
        if (scenario == "no-cells") {
            CHECK(std::fabs(v.pose.position[2] + 8.0) < 1e-6 && v.held_closer_metres == 0 && !cell_reads);
            std::printf("camera client %s: PASS (%d checks)\n", scenario.c_str(), checks);
            return 0;
        }
        // the cells' fill is read between their centres: the face lies at -4 within half a cell
        CHECK(v.pose.position[2] > -4.0 && v.pose.position[2] < -3.0 && std::fabs(v.pose.position[1] - 2.0) < 1e-6);
        CHECK(std::fabs(v.held_closer_metres - (v.pose.position[2] + 8.0)) < 1e-4);
        CHECK(cell_reads > 0 && cell_reads < 32 && cells_asked == cell_reads);
        std::printf("  a wall at -4 m: the camera stands at %.3f m, held %.3f m, %u blocks read\n", v.pose.position[2], v.held_closer_metres, cell_reads);
        // the next frame knows the blocks
        const uint32_t before = cell_reads;
        frame();
        CHECK(cell_reads == before);

        // a caller of the released size gets its 96 bytes and nothing after them
        KilnCameraVisual old;
        std::memset(&old, 0x5a, sizeof old);
        old.size = KILN_CAMERA_VISUAL_V1_BYTES;
        CHECK(camera->get_visual(&old, &why) == KILN_OK && old.valid == 1 && old.size == KILN_CAMERA_VISUAL_V1_BYTES);
        CHECK(std::fabs(old.pose.position[2] - v.pose.position[2]) < 1e-3);
        uint8_t rest[sizeof old - KILN_CAMERA_VISUAL_V1_BYTES];
        std::memcpy(rest, reinterpret_cast<const uint8_t*>(&old) + KILN_CAMERA_VISUAL_V1_BYTES, sizeof rest);
        for (const uint8_t b : rest) CHECK(b == 0x5a);

        // the next world has no grid yet (it is still loading), then one whose tiles are not there yet, then all of it
        Done over;
        CHECK(camera->end(kAuthor, held, &on_done, &over) == KILN_OK);
        world_event(KILN_WORLD_STOPPING, 1);
        world_event(KILN_WORLD_STARTED, 2);
        cells_there = false;
        Done again;
        CHECK(camera->apply(kAuthor, &fq, &held, &on_done, &again) == KILN_OK && held);
        pre();
        frame();
        CHECK(camera->get_visual(&v, &why) == KILN_OK && std::fabs(v.pose.position[2] + 8.0) < 1e-6 && cell_reads == before);
        cells_there = true, cells_ready = false;
        frame();
        CHECK(camera->get_visual(&v, &why) == KILN_OK && std::fabs(v.pose.position[2] + 8.0) < 1e-6 && cell_reads == before);
        available("camera.local_closer");
        std::printf("camera client %s: PASS (%d checks)\n", scenario.c_str(), checks);
        return 0;
    }
    if (scenario == "sampler-fault") {
        component_size = 160;  // the component is not the checked size any more
        pre();
        CHECK(local_bits() == ((kWrites & ~kFollow) | KILN_CAMERA_CAP_RENDERED_SNAPSHOT));
        for (const char* r : {"camera.local_fov", "camera.local_pose", "camera.local_shake"}) available(r);
        for (const char* r : {"camera.local_profile", "camera.local_closer", "camera.local_motion", "camera.local_tilt"}) unavailable(r, KILN_CAP_REASON_FAULTED, "next world");
        // the next world starts healthy
        component_size = 176;
        world_event(KILN_WORLD_STOPPING, 1);
        world_event(KILN_WORLD_STARTED, 2);
        pre();
        CHECK(local_bits() == (kWrites | KILN_CAMERA_CAP_RENDERED_SNAPSHOT));
        available("camera.local_pose");
        std::printf("camera client %s: PASS (%d checks)\n", scenario.c_str(), checks);
        return 0;
    }

    if (scenario == "follow-refresh") {
        // No follow camera active: mid_select must perform zero GetComponent calls.
        pre();
        const uint64_t p0 = player_reads, h0 = horse_reads;
        frame();
        frame();
        CHECK(player_reads == p0 && horse_reads == h0);

        // Apply a FREE_ORBIT follow camera on horse entity 5 (offset_world_y = 2, distance = 4).
        KilnCameraRequest fq{};
        fq.size = sizeof fq;
        fq.endpoint = KILN_CAMERA_LOCAL_VISUAL;
        fq.parts = KILN_CAMERA_PROFILE;
        fq.lens_source = KILN_CAMERA_LENS_NONE;
        fq.duration_ms = 10000;
        fq.profile.size = sizeof fq.profile;
        fq.profile.follow_entity = 5;
        fq.profile.distance = 4.0f;
        fq.profile.offset_world_y = 2.0f;
        fq.profile.rotation_mode = KILN_CAMERA_FREE_ORBIT;
        fq.profile.rotation[3] = 1.0f;
        Done fd;
        KilnCameraLease flease = 0;
        CHECK(camera->apply(kAuthor, &fq, &flease, &on_done, &fd) == KILN_OK && flease);
        pre();  // local_pre samples horse at x = 10.0

        // Simulate SimStep moving horse to x = 10.25 BEFORE mid_select on the same tick (zero 1-frame staleness).
        set_transform(horse_transform, 10.25, 0, 0);
        const uint64_t p1 = player_reads, h1 = horse_reads;
        frame();
        CHECK(player_reads == p1 && horse_reads == h1 + 1);  // only the followed horse is read
        v.size = sizeof v;
        CHECK(camera->get_visual(&v, &why) == KILN_OK && v.valid == 1);
        CHECK(std::fabs(v.pose.position[0] - 10.25) < 1e-6 && std::fabs(v.pose.position[1] - 2.0) < 1e-6 && std::fabs(v.pose.position[2] - (-4.0)) < 1e-6);
        pre();
        CHECK(fd.seen && fd.r.ok);

        // Simulate 3 intermediate ticked == 0 render frames (no pre() calls): smooth pivots every frame.
        const double xs[] = {10.50, 10.75, 11.00};
        for (int i = 0; i < 3; ++i) {
            set_transform(horse_transform, xs[i], 0, 0);
            const uint64_t pb = player_reads, hb = horse_reads;
            frame();
            CHECK(player_reads == pb && horse_reads == hb + 1);
            CHECK(camera->get_visual(&v, &why) == KILN_OK && v.valid == 1);
            CHECK(std::fabs(v.pose.position[0] - xs[i]) < 1e-6 && std::fabs(v.pose.position[1] - 2.0) < 1e-6 && std::fabs(v.pose.position[2] - (-4.0)) < 1e-6);
        }

        // A horse that leans ahead of the server on this screen: the camera goes by the server's one.
        led_metres = 0.5;
        set_transform(horse_transform, 11.5, 0, 0);
        frame();
        CHECK(camera->get_visual(&v, &why) == KILN_OK && v.valid == 1);
        CHECK(std::fabs(v.pose.position[0] - 11.0) < 1e-6 && std::fabs(v.pose.position[2] - (-4.0)) < 1e-6);
        led_metres = 0;

        // What the horse's own movement adds comes from those same reads: at 60 m/s (on the real clock) the camera falls 2 m
        // back and turns around a point 3 m ahead.
        fq.motion.speed_row_count = 2;
        fq.motion.speed_rows[0] = {0, 0, 0, 0}, fq.motion.speed_rows[1] = {40, 2, 0, 0};
        fq.motion.lead_seconds = 0.1f, fq.motion.lead_most_metres = 3;
        Done fm;
        CHECK(camera->update(kAuthor, flease, KILN_CAMERA_PRESERVE_TIMELINE, &fq, &on_done, &fm) == KILN_OK);
        pre();
        const auto start = std::chrono::steady_clock::now();
        bool there = false;
        for (int i = 0; i < 2000 && !there; ++i) {
            std::this_thread::sleep_for(std::chrono::milliseconds(3));
            const double horse_x = 11 + 60 * std::chrono::duration<double>(std::chrono::steady_clock::now() - start).count();
            set_transform(horse_transform, horse_x, 0, 0);
            if (i % 2) pre();
            frame();
            CHECK(camera->get_visual(&v, &why) == KILN_OK && v.valid == 1);
            there = v.target_speed > 45 && v.target_speed < 80 && std::fabs(v.pose.position[0] - horse_x - 3) < 1e-3 && std::fabs(v.pose.position[2] + 6.0) < 1e-3;
        }
        CHECK(fm.seen && fm.r.ok && there);

        // Dismount / clear_follow (camera->end): stops render-path GetComponent calls immediately.
        Done fend;
        CHECK(camera->end(kAuthor, flease, &on_done, &fend) == KILN_OK);
        const uint64_t pe = player_reads, he = horse_reads;
        frame();
        CHECK(player_reads == pe && horse_reads == he);
        CHECK(camera->get_visual(&v, &why) == KILN_OK && v.valid == 1);
        CHECK(std::fabs(v.pose.position[0] - 0.0) < 1e-6 && std::fabs(v.pose.position[1] - 1.7) < 1e-6);
        pre();
        CHECK(fend.seen && fend.r.ok);

        // Re-apply follow, then despawn horse on a ticked == 0 render frame: stock pose immediately and no further reads.
        Done fd2;
        KilnCameraLease flease2 = 0;
        CHECK(camera->apply(kAuthor, &fq, &flease2, &on_done, &fd2) == KILN_OK && flease2);
        pre();
        frame();
        pre();
        CHECK(fd2.seen && fd2.r.ok);
        horse_present = false;
        const uint64_t hd = horse_reads;
        frame();
        CHECK(horse_reads == hd + 1);
        CHECK(camera->get_visual(&v, &why) == KILN_OK && v.valid == 1);
        CHECK(std::fabs(v.pose.position[0] - 0.0) < 1e-6 && std::fabs(v.pose.position[1] - 1.7) < 1e-6);
        frame();  // already ended TargetLost: no further GetComponent call before Pre
        CHECK(horse_reads == hd + 1);
        pre();
        horse_present = true;

        // Re-apply follow and trigger a GetComponent fault on a ticked == 0 render frame: disables camera.local_profile
        // and leaves stock pose on that frame and all later frames before Pre.
        Done fd3;
        KilnCameraLease flease3 = 0;
        CHECK(camera->apply(kAuthor, &fq, &flease3, &on_done, &fd3) == KILN_OK && flease3);
        pre();
        frame();
        pre();
        CHECK(fd3.seen && fd3.r.ok);
        component_size = 160;
        set_transform(horse_transform, 12.0, 0, 0);
        frame();
        CHECK(local_bits() == ((kWrites & ~kFollow) | KILN_CAMERA_CAP_RENDERED_SNAPSHOT));
        CHECK(camera->get_visual(&v, &why) == KILN_OK && v.valid == 1);
        CHECK(std::fabs(v.pose.position[0] - 0.0) < 1e-6 && std::fabs(v.pose.position[1] - 1.7) < 1e-6);  // stock pose
        const uint64_t hf = horse_reads;
        frame();  // faulted sampler is not called again
        CHECK(horse_reads == hf);
        pre();
        unavailable("camera.local_profile", KILN_CAP_REASON_FAULTED, "next world");

        // Next world restores healthy sampling; stopping the world halts render-path reads.
        component_size = 176;
        world_event(KILN_WORLD_STOPPING, 1);
        world_event(KILN_WORLD_STARTED, 2);
        pre();
        available("camera.local_profile");
        world_event(KILN_WORLD_STOPPING, 2);
        const uint64_t ps = player_reads, hs = horse_reads;
        frame();
        CHECK(player_reads == ps && horse_reads == hs);
        std::printf("camera client %s: PASS (%d checks)\n", scenario.c_str(), checks);
        return 0;
    }

    if (scenario == "follow-transitions") {
        // 1. Late join: horse entity 5 has not replicated yet -> TargetUnavailable on Pre.
        horse_present = false;
        KilnCameraRequest fq{};
        fq.size = sizeof fq;
        fq.endpoint = KILN_CAMERA_LOCAL_VISUAL;
        fq.parts = KILN_CAMERA_PROFILE;
        fq.lens_source = KILN_CAMERA_LENS_NONE;
        fq.duration_ms = 10000;
        fq.blend_out_ms = 5000;
        fq.profile.size = sizeof fq.profile;
        fq.profile.follow_entity = 5;
        fq.profile.distance = 4.0f;
        fq.profile.offset_world_y = 2.0f;
        fq.profile.rotation_mode = KILN_CAMERA_FOLLOW_HEADING;
        fq.profile.rotation[3] = 1.0f;
        Done d_absent;
        KilnCameraLease l_absent = 0;
        CHECK(camera->apply(kAuthor, &fq, &l_absent, &on_done, &d_absent) == KILN_OK && l_absent);
        pre();
        CHECK(d_absent.seen && !d_absent.r.ok && d_absent.r.reason_code == KILN_CAMERA_REASON_TARGET_UNAVAILABLE);

        // 2. Late join target arrives during SimStep after Pre: apply + frame() renders immediately on that frame.
        Done d_mount;
        KilnCameraLease lease = 0;
        CHECK(camera->apply(kAuthor, &fq, &lease, &on_done, &d_mount) == KILN_OK && lease);
        horse_present = true;
        set_transform(horse_transform, 10.0, 0.0, 0.0, 0, 0, 0, 1);
        frame();
        v.size = sizeof v;
        CHECK(camera->get_visual(&v, &why) == KILN_OK && v.valid == 1);
        CHECK(std::fabs(v.pose.position[0] - 10.0) < 1e-6 && std::fabs(v.pose.position[1] - 2.0) < 1e-6 &&
              std::fabs(v.pose.position[2] - (-4.0)) < 1e-6);
        pre();
        CHECK(d_mount.seen && d_mount.r.ok);

        // 3. Horse turns +90 deg about +Y on a ticked == 0 render frame: FOLLOW_HEADING rotates camera immediately.
        const float h = std::sqrt(0.5f);
        set_transform(horse_transform, 10.0, 0.0, 0.0, 0, h, 0, h);
        frame();
        CHECK(camera->get_visual(&v, &why) == KILN_OK && v.valid == 1);
        CHECK(std::fabs(v.pose.position[0] - 6.0) < 1e-5 && std::fabs(v.pose.position[1] - 2.0) < 1e-5 &&
              std::fabs(v.pose.position[2] - 0.0) < 1e-5);
        CHECK(std::fabs(v.pose.rotation[1] - h) < 1e-5 && std::fabs(v.pose.rotation[3] - h) < 1e-5);

        // 4. Renewal via update(RESTART_TIMELINE) changing distance 4 -> 6 tracks immediately on ticked == 0 frame.
        KilnCameraRequest fq2 = fq;
        fq2.profile.distance = 6.0f;
        Done d_upd;
        CHECK(camera->update(kAuthor, lease, KILN_CAMERA_RESTART_TIMELINE, &fq2, &on_done, &d_upd) == KILN_OK);
        frame();
        CHECK(camera->get_visual(&v, &why) == KILN_OK && v.valid == 1);
        CHECK(std::fabs(v.pose.position[0] - 4.0) < 1e-5 && std::fabs(v.pose.position[1] - 2.0) < 1e-5 &&
              std::fabs(v.pose.position[2] - 0.0) < 1e-5);
        pre();
        CHECK(d_upd.seen && d_upd.r.ok && d_upd.r.revision == 2);

        // 5. End with blend_out_ms > 0 while horse despawns mid-blend-out: one GetComponent call that finds it gone (the view
        //    moves along with a horse that is there), then none; stays off stock pose.
        Done d_end;
        CHECK(camera->end(kAuthor, lease, &on_done, &d_end) == KILN_OK);
        horse_present = false;
        const uint64_t hr = horse_reads, pr = player_reads;
        frame();
        CHECK(horse_reads == hr + 1 && player_reads == pr);
        CHECK(camera->get_visual(&v, &why) == KILN_OK && v.valid == 1);
        CHECK(v.pose.position[0] > 3.5);  // still near (4, 2, 0) at start of blend-out, not snapped to stock (0, 1.7, 0)

        pre();
        CHECK(horse_reads == hr + 1);  // Pre must also stop sampling the target that is gone.

        // 6. World teardown clears mid-blend-out camera cleanly, and World 2 starts healthy.
        world_event(KILN_WORLD_STOPPING, 1);
        frame();
        CHECK(camera->get_visual(&v, &why) == KILN_OK && v.valid == 0);
        world_event(KILN_WORLD_STARTED, 2);
        horse_present = true;
        set_transform(horse_transform, 20.0, 0.0, 0.0, 0, 0, 0, 1);
        pre();
        available("camera.local_profile");
        Done d_w2;
        KilnCameraLease lease2 = 0;
        CHECK(camera->apply(kAuthor, &fq, &lease2, &on_done, &d_w2) == KILN_OK && lease2);
        frame();
        CHECK(camera->get_visual(&v, &why) == KILN_OK && v.valid == 1);
        CHECK(std::fabs(v.pose.position[0] - 20.0) < 1e-6 && std::fabs(v.pose.position[2] - (-4.0)) < 1e-6);
        pre();
        CHECK(d_w2.seen && d_w2.r.ok);
        std::printf("camera client %s: PASS (%d checks)\n", scenario.c_str(), checks);
        return 0;
    }

    // get_visual: arguments, then no frame yet
    pre();
    v.size = KILN_CAMERA_VISUAL_V1_BYTES - 1;
    CHECK(camera->get_visual(&v, &why) == KILN_ERR_INVALID_ARGUMENT);
    v.size = sizeof v;
    CHECK(camera->get_visual(&v, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(camera->get_visual(nullptr, &why) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(camera->get_visual(&v, &why) == KILN_OK && v.valid == 0 && why == KILN_CAMERA_REASON_NO_CAMERA_FRAME);

    // a lens through the real hooks: Applied after the frame that showed it
    Done d;
    KilnCameraRequest q = lens(40);
    KilnCameraLease lease = 0;
    CHECK(camera->apply(kAuthor, &q, &lease, &on_done, &d) == KILN_OK && lease);
    pre();
    CHECK(!d.seen);
    const float fov = frame();
    CHECK(std::fabs(fov - 40.0 * 3.14159265358979323846 / 180.0) < 1e-6);
    pre();
    CHECK(d.seen && d.r.ok && d.r.commit_scope == KILN_CAMERA_COMMIT_CLIENT_FRAME && d.r.frame == 1 && d.r.player_entity == 1);
    CHECK(camera->get_visual(&v, &why) == KILN_OK && v.valid == 1 && std::fabs(v.fov_y_radians - fov) < 1e-7 && v.local_generation == 1);
    // the world stops: nothing of it is drawn any more
    world_event(KILN_WORLD_STOPPING, 1);
    CHECK(frame() == kNaturalFov);
    CHECK(camera->get_visual(&v, &why) == KILN_OK && v.valid == 0);
    std::printf("camera client %s: PASS (%d checks)\n", scenario.c_str(), checks);
    return 0;
}
