// SPDX-License-Identifier: MIT
// The stage that draws parts in mods' places and hides body regions (body_places.cpp, body_regions.cpp), from the calls C#
// makes to the calls the game gets. The game here keeps what the real one keeps (client 27410447): its worker resolves the
// masks, makes the slots' instances anew when a pose or a model changes and sets their blend lists every step; a pose holds
// its instances in an intrusive list that its teardown does not take apart; handles have a generation; a renderer dies with
// its world; and nothing of it may be called outside the program.
// Run: body_places_stage_test <data directory> <scratch directory>.
#include <unistd.h>

#include <algorithm>
#include <array>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <functional>
#include <iterator>
#include <map>
#include <memory>
#include <string>
#include <vector>

#include "../../assets/kiln_assets_internal.h"
#include "body_places.h"
#include "body_places_core.h"
#include "body_regions.h"
#include "body_regions_core.h"
#include "game_functions/content.g.h"
#include "own_pose.h"
#include "preview_parts.h"
#include "services/kiln_assets.h"
#include "services/kiln_caps.h"
#include "services/kiln_types.h"
#include "services/kiln_world.h"

namespace fs = std::filesystem;
using kpl::Guid;

static int failures = 0;
#define CHECK(c)                                                    \
    do {                                                            \
        if (!(c)) {                                                 \
            std::printf("FAIL %s:%d %s\n", __FILE__, __LINE__, #c); \
            ++failures;                                             \
        }                                                           \
    } while (0)

namespace kpp {
static bool preview_failed = false;
void parts_fault(const char* why) { preview_failed = why && std::strstr(why, "AcquireModel"); }
}  // namespace kpp

namespace kvis::seh {
bool copy_in(uintptr_t addr, void* dst, size_t n) {
    std::memcpy(dst, reinterpret_cast<const void*>(addr), n);
    return true;
}
bool run_guarded(void (*fn)(void*), void* ctx, Fault* fault) {
    try {
        fn(ctx);
        return true;
    } catch (uintptr_t at) {
        if (fault) *fault = {0xc0000005u, at};
        return false;
    }
}
}  // namespace kvis::seh
static std::map<std::pair<uint32_t, uint32_t>, uint32_t> g_own_poses;  // (character, bone set)
namespace kbl {
bool joint_matrix(const void* scene, uint32_t pose, uint32_t joint, float* m) {
    if (!scene || !pose || joint != 15) return false;
    m[0] = m[5] = m[10] = m[15] = 1;
    return true;
}
}
namespace kop {
uint32_t pose_for(uint32_t entity, uint32_t set) {
    const auto i = g_own_poses.find({entity, set});
    return i == g_own_poses.end() ? 0 : i->second;
}
}  // namespace kop

using Bytes = std::vector<uint8_t>;
static Bytes file(const fs::path& path) {
    std::ifstream in(path, std::ios::binary);
    return Bytes((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
}
static void write(const fs::path& path, const void* data, size_t n) {
    std::ofstream out(path, std::ios::binary | std::ios::trunc);
    out.write(static_cast<const char*>(data), static_cast<std::streamsize>(n));
}
static KilnStr ks(const char* s) { return {s, std::strlen(s)}; }
static std::string_view sv(KilnStr s) { return {s.ptr, s.len}; }

// ---- the game's drawing side ----

constexpr uint32_t kHead = 0, kHair = 2, kWaist = 6, kSlotsUsed = 3, kEntries = 0x14c, kCount = 0x19c;
struct Pose {
    uint32_t head = 0, tail = 0, count = 0;
};
struct Instance {
    alignas(8) uint8_t bytes[0x1b0]{};
    Guid model;
    uint32_t pose = 0, next = 0, prev = 0;
    bool visible = true, placed = false, jumped = false;
    uint32_t color[3]{};
};
struct Model {
    Guid guid;
    int refs = 0;
    uint8_t ready = 1;
    uint32_t mesh = 0;
};
struct Mesh {
    uint8_t generation = 1, loads = 0, error = 0;
};
struct Loader {
    Mesh* entries;
    uint64_t count;
    uint64_t* waiting;
    uint64_t bits;
};
static Loader* g_meshes = nullptr;
static std::map<std::pair<uint64_t, uint64_t>, std::unique_ptr<Model>> g_models;  // the model manager lives with the game
static Model& model_of(const Guid& g) {
    auto& m = g_models[{g.lo, g.hi}];
    if (!m) m = std::make_unique<Model>(Model{g, 0});
    return *m;
}
static bool g_in_program = false, g_scene_full = false, g_no_models = false;
static int g_acquired = 0;
static int g_calls = 0;
// Every call Kiln makes of the game starts here. The one named in g_fault_in dies 16 bytes behind its start.
static std::string_view g_fault_in;
static int g_asked = 0, g_asked_at_fault = 0;
template <class F>
static void enter(const char* name, F* self) {
    ++g_asked;
    if (g_fault_in != name) return;
    g_asked_at_fault = g_asked;
    throw reinterpret_cast<uintptr_t>(self) + 16;
}

struct Renderer {
    void* pad[2]{};
    void* models = &g_meshes;  // at visuals/scene.models (16)
    std::map<uint32_t, Instance> instances;
    std::map<uint32_t, Pose> poses;  // a released handle never comes back
    uint32_t next = 1, next_pose = 1;

    Instance& at(uint32_t h) {
        const auto i = instances.find(h);
        CHECK(i != instances.end());
        static Instance none;
        return i == instances.end() ? none : i->second;
    }
    uint32_t create(const Guid& g) {
        ++model_of(g).refs;
        const uint32_t h = next++;
        instances[h].model = g;
        return h;
    }
    void unlink(uint32_t h) {
        Instance& i = at(h);
        const auto p = poses.find(i.pose);
        if (p == poses.end()) return;
        (i.prev ? at(i.prev).next : p->second.head) = i.next;
        (i.next ? at(i.next).prev : p->second.tail) = i.prev;
        --p->second.count;
        i.next = i.prev = 0;
    }
    void bind(uint32_t h, uint32_t pose) {
        CHECK(poses.count(pose));
        unlink(h);
        Pose& p = poses[pose];
        if (p.tail) {
            at(p.tail).next = h;
            at(h).prev = p.tail;
        } else {
            p.head = h;
        }
        p.tail = h;
        ++p.count;
        at(h).pose = pose;
    }
    void remove(uint32_t h) {
        unlink(h);
        --model_of(at(h).model).refs;
        CHECK(model_of(at(h).model).refs >= 0);
        CHECK(instances.erase(h) == 1);
    }
    uint32_t make_pose() {
        poses[next_pose] = {};
        return next_pose++;
    }
    // what the render code does each frame
    void walk() {
        for (const auto& [handle, p] : poses) {
            uint32_t met = 0;
            for (uint32_t h = p.head; h && met <= p.count; ++met) {
                CHECK(instances.count(h));
                h = instances.count(h) ? instances.at(h).next : 0;
            }
            CHECK(met == p.count);
        }
    }
};
static std::unique_ptr<Renderer> g_renderer;
static Renderer& r_of(void* renderer) {
    ++g_calls;
    CHECK(g_in_program);
    CHECK(renderer == g_renderer.get());  // never one of a world that went
    return *g_renderer;
}
struct Span {
    const void* data;
    uint64_t count;
};
static uint32_t one(const Span* s) {
    CHECK(s->count == 1);
    return *static_cast<const uint32_t*>(s->data);
}
static uint32_t game_create(void* r, const uint8_t* guid, const void*) {
    enter("CreateInstance", &game_create);
    return g_scene_full ? (r_of(r), 0u) : r_of(r).create(Guid::of(guid));
}
static void game_remove(void* r, const Span* h) {
    enter("RemoveInstances", &game_remove);
    r_of(r).remove(one(h));
}
static void game_bind(void* r, const Span* h, uint32_t pose) {
    enter("InstanceBindPose", &game_bind);
    r_of(r).bind(one(h), pose);
}
static kpl::Transform last_placement;
static void game_place(void* r, const Span* h, const Span* transforms) {
    enter("InstanceSetTransforms", &game_place);
    std::memcpy(&last_placement, transforms->data, sizeof last_placement);
    r_of(r).at(one(h)).placed = true;
}
static void game_teleport(void* r, const Span* h, const Span*) {
    enter("InstanceTeleport", &game_teleport);
    r_of(r).at(one(h)).jumped = true;
}
static void game_color(void* r, uint32_t h, uint8_t i, uint32_t v) {
    enter("InstanceSetColor", &game_color);
    r_of(r).at(h).color[i] = v;
}
static void game_gradient(void* r, uint32_t h, uint32_t) { (void)r_of(r).at(h); }
static void game_visible(void* r, const Span* h, uint32_t views, bool on) {
    enter("InstanceSetVisibility", &game_visible);
    CHECK(views == 0xffffffffu);
    r_of(r).at(one(h)).visible = on;
}
static void* game_acquire(void* models, const uint8_t* guid) {
    enter("AcquireModel", &game_acquire);
    CHECK(g_in_program && models == &g_meshes);
    ++g_acquired;
    if (g_no_models) return nullptr;
    Model& m = model_of(Guid::of(guid));
    ++m.refs;
    return &m;
}
static void game_release(void* models, void* model) {
    enter("ReleaseModel", &game_release);
    CHECK(g_in_program && models == &g_meshes);
    CHECK(--static_cast<Model*>(model)->refs >= 0);
}
static void* game_lookup(void* r, uint32_t h) {
    enter("InstanceLookup", &game_lookup);
    Renderer& renderer = r_of(r);
    const auto i = renderer.instances.find(h);
    return i == renderer.instances.end() ? nullptr : i->second.bytes;
}
static void set_blend(Instance& i, const std::vector<kbr::Blend>& list) {
    i.bytes[kCount] = static_cast<uint8_t>(list.size());
    if (!list.empty()) std::memcpy(i.bytes + kEntries, list.data(), list.size() * sizeof(kbr::Blend));
}
static void game_blend(void* r, uint32_t h, const void* span) {
    enter("InstanceSetBlendShapes", &game_blend);
    const auto* s = static_cast<const Span*>(span);
    CHECK(s->count <= 4);
    const auto* first = static_cast<const kbr::Blend*>(s->data);
    set_blend(r_of(r).at(h), std::vector<kbr::Blend>(first, first + s->count));
}
static std::vector<Guid> raised(uint32_t h) {
    const Instance& i = g_renderer->at(h);
    std::vector<kbr::Blend> list(i.bytes[kCount]);
    if (!list.empty()) std::memcpy(list.data(), i.bytes + kEntries, list.size() * sizeof(kbr::Blend));
    std::vector<Guid> out;
    for (const kbr::Blend& b : list) out.push_back(Guid::of(b.shape));
    return out;
}

// ---- the client world: characters, and the program over them ----

struct Equipment {  // keen::ecs::RenderEquipment
    uint32_t handles[24]{};
    uint8_t last_models[24][16]{};
    uint32_t colors[24][3]{};
    uint32_t hide = 0, worn = 0, other = 0, blend = 0, pose = 0;
};
static_assert(offsetof(Equipment, last_models) == 0x60 && offsetof(Equipment, colors) == 0x1e0 &&
              offsetof(Equipment, hide) == 0x300 && offsetof(Equipment, pose) == 0x310);
struct Character {
    uint32_t entity = 0;
    Equipment equipment;
    alignas(8) uint8_t transform[56]{};
    uint8_t teleport[8]{};
    alignas(8) uint8_t setup[64]{};
    // what the game knows of it
    std::array<Guid, kSlotsUsed> models{};  // by slot
    std::array<Guid, kSlotsUsed> drawn{};
    std::vector<Guid> shapes;  // the game's own, raised on every slot
    uint32_t hides = 0, fits = 0;
    uint32_t pose = 0, bound = 0;
    bool invisible = false, first_person = false;
};
static std::map<uint32_t, Character> g_characters;
static uint64_t g_session = 5, g_step = 100;
static size_t g_slice = 16;  // characters in a slice
static std::function<void()> g_before_stage;  // runs between the game's worker and Kiln's stage

// ResolveEquipmentVisuals with Kiln's hook on it (visuals.cpp, visuals_core.cpp's two halves), called from kWorker or kDoll.
constexpr uintptr_t kWorker = 0x38e61e, kDoll = 0x38db9e;
static void resolve(const Character& c, uintptr_t return_address, uint32_t& hide, uint32_t& fits) {
    uint32_t h = 0, f = 0;
    hide = c.hides;
    fits = c.fits;
    kpl::places_caller(return_address);
    if (!kpl::places_masks_wanted() || !kpl::places_masks(c.entity, &h, &f, nullptr)) return;
    if (h) kpl::places_added(c.entity, h & ~hide, nullptr);
    hide |= h;
    fits |= f;
}

// The game's equipment worker for one row.
static void worker(Character& c) {
    uint32_t hide = 0, fits = 0;
    resolve(c, kWorker, hide, fits);
    Equipment& e = c.equipment;
    Renderer& r = *g_renderer;
    for (uint32_t s = 0; s < kSlotsUsed; ++s) {
        if (e.handles[s] && (c.bound != c.pose || c.drawn[s] != c.models[s])) {
            r.remove(e.handles[s]);
            e.handles[s] = 0;
        }
        if (!e.handles[s] && !c.models[s].zero()) {
            e.handles[s] = r.create(c.models[s]);
            c.models[s].put(e.last_models[s]);
            if (c.pose) r.bind(e.handles[s], c.pose);
        }
        c.drawn[s] = c.models[s];
        if (!e.handles[s]) continue;
        std::vector<kbr::Blend> list(c.shapes.size());
        for (size_t i = 0; i < list.size(); ++i) {
            c.shapes[i].put(list[i].shape);
            list[i].weight = 1;
        }
        set_blend(r.at(e.handles[s]), list);
        r.at(e.handles[s]).visible = !c.invisible && !(hide >> s & 1);
    }
    c.bound = c.pose;
    e.worn = hide;
    e.hide = c.invisible ? 0xffffffffu : hide;
    e.blend = fits;
    e.pose = c.pose;
}

struct Sub {
    KilnTickFn fn;
    void* user;
};
struct Wrap {
    KilnWrapStageFn fn;
    void* user;
};
static std::map<KilnHandle, Sub> g_pre;
static std::map<KilnHandle, Wrap> g_wraps;
static std::vector<std::pair<KilnTaskFn, void*>> g_posted;
static KilnHandle g_next_handle = 1;
static std::string g_log;
static uint32_t g_places_state = 99, g_regions_state = 99;
static bool g_on_world_thread = false;
struct Scene {
    void* pad = nullptr;
    void* renderer = nullptr;  // at body/render.instances (8)
} g_scene;

static void pre() {
    g_on_world_thread = true;
    for (const auto& [fn, user] : std::exchange(g_posted, {})) fn(user);
    KilnTickInfo tick{};
    for (const auto& [handle, s] : std::map(g_pre)) s.fn(&tick, s.user);
    g_on_world_thread = false;
}

// One step of the client world.
static void step() {
    ++g_step;
    pre();
    g_scene.renderer = g_renderer.get();
    std::vector<uint32_t> ids;
    for (const auto& [entity, c] : g_characters) ids.push_back(entity);
    g_in_program = true;
    for (size_t at = 0; at < ids.size(); at += g_slice) {
        const size_t n = std::min(g_slice, ids.size() - at);
        for (size_t i = 0; i < n; ++i) worker(g_characters.at(ids[at + i]));
        if (g_before_stage) g_before_stage();
        std::vector<std::array<uint32_t, 4>> rows(n);
        for (size_t i = 0; i < n; ++i) rows[i] = {ids[at + i], 1, 2, 3};
        for (const auto& [handle, w] : std::map(g_wraps)) {
            KilnGameSlice slice{};
            slice.size = sizeof slice;
            slice.world_kind = KILN_WORLD_CLIENT;
            slice.count = static_cast<uint32_t>(n);
            slice.thread_is_world = 1;
            slice.entity_ids = rows[0].data();
            slice.entity_stride = sizeof rows[0];
            slice.step = g_step;
            slice.stage = KILN_WRAP_AFTER;
            slice.internal = &rows;
            w.fn(&slice, w.user);
        }
    }
    g_in_program = false;
    g_renderer->walk();
}
static void steps(int n) {
    while (n--) step();
}
static void despawn(uint32_t entity) {
    for (const uint32_t h : g_characters.at(entity).equipment.handles)
        if (h) g_renderer->remove(h);
    g_renderer->poses.erase(g_characters.at(entity).pose);
    g_characters.erase(entity);
}
// The world goes, and what is in its scene with it; the next one has a renderer of its own.
static void new_world() {
    g_characters.clear();
    for (const auto& [h, i] : g_renderer->instances) --model_of(i.model).refs;
    g_renderer = std::make_unique<Renderer>();
    ++g_session;
}
static uint32_t slot_instances() {
    uint32_t n = 0;
    for (const auto& [entity, c] : g_characters)
        n += static_cast<uint32_t>(std::count_if(std::begin(c.equipment.handles), std::end(c.equipment.handles), [](uint32_t h) { return h; }));
    return n;
}
static size_t parts_up() { return g_renderer->instances.size() - slot_instances(); }
static const Instance* part_of(const Guid& model) {
    for (const auto& [h, i] : g_renderer->instances)
        if (i.model == model) return &i;
    return nullptr;
}

// The item is absent at first. Through the hook even then it names a model, the stand-in copy's.
namespace gf = kiln::gate::functions;
static Guid g_item_model, g_copy_model;
static bool g_item_here = false;
static KilnResult item_lookup(uint32_t id, KilnCallFrame* frame, bool hooked) {
    if (id != gf::content::itemRegistryFind::kStableId) return KILN_ERR_NOT_FOUND;
    CHECK(frame->gpr[0] == 102 && frame->gpr[1] == reinterpret_cast<uintptr_t>(&g_item_model));
    frame->rax = reinterpret_cast<uintptr_t>(g_item_here ? &g_item_model : hooked ? &g_copy_model : nullptr);
    return KILN_OK;
}
static void* game_select(void* result, const void* item, uint32_t, uint8_t slot) {
    auto* bytes = static_cast<uint8_t*>(result);
    if (slot == kHead) {
        static_cast<const Guid*>(item)->put(bytes);
        bytes[16] = 1;
    }
    return result;
}
static void items_setup() {
    static KilnGateFunctionsApi gate{};
    gate.header = {sizeof gate, KILN_GATE_FUNCTIONS_VERSION};
    gate.state = [](uint32_t id) -> uint32_t { return id == gf::content::itemRegistryFind::kStableId ? KILN_GF_STATE_HOOKED : 0; };
    gate.call = [](KilnOwner, uint32_t id, KilnCallFrame* f) { return item_lookup(id, f, true); };
    gate.call_ex = [](KilnOwner, uint32_t id, KilnCallFrame* f, int32_t below, uint32_t flags) {
        CHECK(flags == KILN_GF_CALL_EX_DOWNSTREAM && below == 0);
        return item_lookup(id, f, below > 0);
    };
    gf::bind(&gate);
}

static KilnWorldApi g_world{};
static const std::vector<const char*>& declared(int32_t list) {
    static const std::vector<const char*> write{"RenderEquipment"}, read{"RenderTransform", "RenderTeleportCount", "CharacterSetup", "ModelComponent"},
        scene{"g38::RenderScene", "g38::ItemRegistry"}, none;
    return list == KILN_GAME_LIST_WRITE ? write : list == KILN_GAME_LIST_READ ? read : list == KILN_GAME_LIST_SYS_WRITE ? scene : none;
}
static void world_setup() {
    g_world.header = {sizeof g_world, KILN_WORLD_VERSION};
    g_world.game_world_session = [](uint32_t kind) { return kind == KILN_WORLD_CLIENT ? g_session : uint64_t{1}; };
    g_world.game_program_find = [](uint32_t, KilnStr name) -> int32_t {
        return sv(name) == "render_equipment_models_ag2" ? 4 : sv(name) == "move_model" ? 5 : -1;
    };
    g_world.game_program_list = [](uint32_t, int32_t program, int32_t list, KilnStr* names, uint32_t n) -> int32_t {
        CHECK(program == 4 || program == 5);
        const auto& all = declared(list);
        for (uint32_t i = 0; i < all.size() && i < n; ++i) names[i] = ks(all[i]);
        return static_cast<int32_t>(all.size());
    };
    g_world.game_program_wrap = [](KilnOwner owner, uint32_t kind, int32_t program, int32_t stage, int32_t, KilnWrapStageFn fn,
                                   void* user, KilnHandle* out) -> KilnResult {
        CHECK(owner == 7 && kind == KILN_WORLD_CLIENT && (program == 4 || program == 5) && stage == KILN_WRAP_AFTER && !g_in_program);
        *out = g_next_handle++;
        g_wraps[*out] = {fn, user};
        return KILN_OK;
    };
    g_world.game_program_unwrap = [](KilnHandle h) -> KilnResult { return g_wraps.erase(h) ? KILN_OK : KILN_ERR_NOT_FOUND; };
    g_world.game_wrap_info = [](KilnHandle h, KilnGameWrapInfo* out) -> KilnResult {
        CHECK(g_wraps.count(h));
        out->state = KILN_WRAP_ACTIVE;
        out->disabled = KILN_WRAP_OK;
        return KILN_OK;
    };
    g_world.game_slice_iterate = [](KilnGameSlice* s, KilnSliceEntityFn each, void* user) -> KilnResult {
        const auto& rows = *static_cast<std::vector<std::array<uint32_t, 4>>*>(s->internal);
        for (uint32_t row = 0; row < rows.size(); ++row) {
            const uint64_t iter = row;
            uint64_t at = iter;
            if (each(&at, row, rows[row][0], user)) break;
        }
        return KILN_OK;
    };
    g_world.game_slice_slot = [](KilnGameSlice* s, const uint64_t* iter, int32_t list, int32_t i, uint32_t* size,
                                 uint8_t* writable) -> void* {
        const auto& rows = *static_cast<std::vector<std::array<uint32_t, 4>>*>(s->internal);
        Character& c = g_characters.at(rows.at(*iter)[0]);
        *writable = 1;
        const std::string_view name = declared(list).at(static_cast<size_t>(i));
        const auto give = [&](void* p, size_t n) {
            *size = static_cast<uint32_t>(n);
            return p;
        };
        if (name == "RenderEquipment") return give(&c.equipment, sizeof c.equipment);
        if (name == "RenderTransform") return give(c.transform, sizeof c.transform);
        if (name == "ModelComponent") return give(c.equipment.handles, sizeof(uint32_t));
        if (name == "RenderTeleportCount") return give(c.teleport, sizeof c.teleport);
        if (name == "CharacterSetup") return give(c.setup, sizeof c.setup);
        if (name == "g38::ItemRegistry") return give(&g_item_model, sizeof g_item_model);
        return give(&g_scene, sizeof g_scene);
    };
    g_world.entity_open = [](KilnOwner, uint64_t, uint32_t, uint64_t, KilnEntity e, KilnObjectRef* ref) -> KilnResult {
        if (!g_characters.count(static_cast<uint32_t>(e))) return KILN_ERR_NOT_FOUND;
        ref->entity = e;
        ref->generation = e == 8001 ? 1 : 2;
        return KILN_OK;
    };
    g_world.ecs_template_uuid = [](KilnOwner, const KilnObjectRef*, uint8_t guid[16]) -> KilnResult {
        Guid{73, 0}.put(guid);
        return KILN_OK;
    };
    // PlayerInput: only the player's own character (entity 1) has it on a client
    g_world.ecs_snapshot = [](KilnOwner, const KilnObjectRef* ref, uint32_t, void* out, uint32_t cap, uint32_t* n) -> KilnResult {
        if (ref->entity != 1 || cap < 64) return KILN_ERR_NOT_FOUND;
        std::memset(out, 0, 64);
        const uint16_t mask = g_characters.at(1).first_person ? 1u << 3 : 0;
        std::memcpy(static_cast<uint8_t*>(out) + 12, &mask, sizeof mask);
        *n = 64;
        return KILN_OK;
    };
}

// ---- kiln.types, kiln.assets and the core ----

struct FakeField {
    const char* name;
    uint32_t offset, size;
};
struct FakeType {
    const char* name;
    uint8_t kind;
    uint32_t size;
    std::vector<FakeField> fields;
    std::vector<std::pair<const char*, int64_t>> values;
};
static const std::vector<FakeType> kTypes = {
    {"keen::ecs::RenderEquipment", KILN_TYPE_STRUCT, sizeof(Equipment),
     {{"modelHandles", 0, 96}, {"lastModels", 0x60, 384}, {"colors", 0x1e0, 288}, {"hideMask", 0x300, 4}, {"uiHideMask", 0x304, 4},
      {"blendShapeMask", 0x30c, 4}, {"renderPoseHandle", 0x310, 4}}, {}},
    {"keen::ecs::RenderTransform", KILN_TYPE_STRUCT, 56, {{"transform", 0, 56}}, {}},
    {"keen::ecs::RenderTeleportCount", KILN_TYPE_STRUCT, 8, {{"wasTeleported", 4, 1}}, {}},
    {"keen::ecs::CharacterSetup", KILN_TYPE_STRUCT, 64, {{"hairColorId", 8, 4}, {"beardColorId", 12, 4}}, {}},
    {"keen::VisualEquippedItems", KILN_TYPE_ENUM, 1, {}, {{"BodyPart_Head", 0}, {"BodyPart_Feet", 14}}},
    {"keen::ecs::ClientPlayerFlags", KILN_TYPE_ENUM, 2, {}, {{"IsInFirstPerson", 3}}},
    {"keen::ecs::PlayerInput", KILN_TYPE_STRUCT, 64, {{"fromClient", 8, 32}}, {}},
    {"keen::ecs::ClientPlayerInputData", KILN_TYPE_STRUCT, 32, {{"mask", 4, 2}}, {}},
    {"keen::RenderModel", KILN_TYPE_STRUCT, 352,
     {{"meshes", 108, 8}, {"lods", 116, 8}, {"blendShapes", 144, 8}, {"blendShapeMask", 152, 4}, {"renderData", 272, 32},
      {"indexData", 304, 8}, {"meshletData", 312, 8}, {"vertexData", 320, 8}, {"skinningData", 328, 8}, {"blendShapeData", 336, 8}}, {}},
    {"keen::ResourceContentReference", KILN_TYPE_STRUCT, 32, {{"hash", 0, 16}}, {}},
    {"keen::RenderModelMesh", KILN_TYPE_STRUCT, 56,
     {{"vertexCount", 20, 4}, {"indexOffset", 24, 4}, {"indexCount", 28, 4}, {"vertexDataByteOffset", 40, 4},
      {"blendShapeByteOffset", 44, 4}, {"skinVertexOffset", 48, 4}, {"vertexFormat", 52, 1}, {"vertexStride", 53, 1},
      {"clothMeshIndex", 54, 1}, {"positionQuantization", 55, 1}}, {}},
    {"keen::RenderModelLod", KILN_TYPE_STRUCT, 12, {{"meshOffset", 0, 4}, {"meshCount", 4, 4}}, {}},
    {"keen::RenderVertexFormat", KILN_TYPE_ENUM, 1, {}, {{"P", 0}, {"PNTCT", 4}}},
    {"keen::VertexPositionQuantization", KILN_TYPE_ENUM, 1, {}, {{"none", 0}, {"x21y21z21_unorm", 1}}},
};
static char g_leaf[512];  // a field's type is told by its size alone
static KilnTypesApi g_types{};
static void types_setup() {
    g_types.header = {sizeof g_types, KILN_TYPES_VERSION};
    g_types.type_by_name = [](KilnStr name) -> const KilnType* {
        for (const FakeType& t : kTypes)
            if (t.name == sv(name)) return reinterpret_cast<const KilnType*>(&t);
        return nullptr;
    };
    g_types.type_info = [](const KilnType* type, KilnTypeInfo* out) -> KilnResult {
        const char* p = reinterpret_cast<const char*>(type);
        if (p >= g_leaf && p < g_leaf + sizeof g_leaf) {
            out->kind = KILN_TYPE_U32;
            out->type_size = static_cast<uint32_t>(p - g_leaf);
            return KILN_OK;
        }
        const auto* t = reinterpret_cast<const FakeType*>(type);
        out->kind = t->kind;
        out->type_size = t->size;
        out->field_count = static_cast<uint32_t>(t->kind == KILN_TYPE_ENUM ? t->values.size() : t->fields.size());
        return KILN_OK;
    };
    g_types.type_field = [](const KilnType* type, uint32_t i, KilnTypeField* out) -> KilnResult {
        const auto* t = reinterpret_cast<const FakeType*>(type);
        if (i >= t->fields.size()) return KILN_ERR_NOT_FOUND;
        out->name = ks(t->fields[i].name);
        out->offset = t->fields[i].offset;
        out->type = reinterpret_cast<const KilnType*>(g_leaf + t->fields[i].size);
        return KILN_OK;
    };
    g_types.type_enum = [](const KilnType* type, uint32_t i, KilnStr* name, int64_t* value) -> KilnResult {
        const auto* t = reinterpret_cast<const FakeType*>(type);
        if (i >= t->values.size()) return KILN_ERR_NOT_FOUND;
        *name = ks(t->values[i].first);
        *value = t->values[i].second;
        return KILN_OK;
    };
}

static Bytes g_model, g_blob;
static uint8_t g_head[16];  // the head model of data/
static KilnAssetsApi g_assets{};
static KilnResult copy_out(const Bytes& from, void* to, size_t cap, size_t* len) {
    *len = from.size();
    if (cap < from.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(to, from.data(), from.size());
    return KILN_OK;
}
static void assets_setup() {
    g_assets.header = {sizeof g_assets, KILN_ASSETS_VERSION};
    g_assets.resource_read = [](const KilnAssetKey* k, void* b, size_t c, size_t* n) -> KilnResult {
        return std::memcmp(k->guid, g_head, 16) ? KILN_ERR_NOT_FOUND : copy_out(g_model, b, c, n);
    };
    g_assets.resource_put = [](KilnOwner, const KilnAssetKey*, const void*, size_t, uint32_t) -> KilnResult { return KILN_OK; };
    g_assets.blob_read = [](const KilnContentHash*, void* b, size_t c, size_t* n) -> KilnResult { return copy_out(g_blob, b, c, n); };
    g_assets.blob_add = [](KilnOwner, const void*, size_t n, KilnContentHash* out) -> KilnResult {
        *out = {static_cast<uint32_t>(n), 1, 2, 3};
        return KILN_OK;
    };
    g_assets.when_resources_ready = [](void(KILN_CALL * fn)(void*), void* user) -> KilnResult {
        fn(user);
        return KILN_OK;
    };
}

static std::string g_state_dir;
static KilnCapsApi g_caps{};
static KilnApi g_api{};
static void api_setup() {
    g_caps.header = {sizeof g_caps, KILN_CAPS_VERSION};
    g_caps.report = [](KilnOwner, KilnStr name, uint32_t state, uint32_t, KilnStr) -> KilnResult {
        if (sv(name) == "visuals.body_places") g_places_state = state;
        if (sv(name) == "visuals.body_regions") g_regions_state = state;
        return KILN_OK;
    };
    g_api.size = sizeof g_api;
    g_api.log = [](KilnOwner, int32_t, KilnStr t) { g_log.append(t.ptr, t.len).push_back('\n'); };
    g_api.side = []() -> uint32_t { return KILN_SIDE_CLIENT; };
    g_api.feature = [](KilnStr) { return true; };
    g_api.symbol = [](KilnStr name, uintptr_t* out) -> KilnResult {
        static const std::map<std::string_view, uintptr_t> all{
            {"visuals/SelectEquipmentModel", reinterpret_cast<uintptr_t>(&game_select)},
            {"visuals/CreateInstance", reinterpret_cast<uintptr_t>(&game_create)},
            {"visuals/RemoveInstances", reinterpret_cast<uintptr_t>(&game_remove)},
            {"visuals/AcquireModel", reinterpret_cast<uintptr_t>(&game_acquire)},
            {"visuals/ReleaseModel", reinterpret_cast<uintptr_t>(&game_release)},
            {"body/InstanceBindPose", reinterpret_cast<uintptr_t>(&game_bind)},
            {"body/InstanceSetTransforms", reinterpret_cast<uintptr_t>(&game_place)},
            {"body/InstanceTeleport", reinterpret_cast<uintptr_t>(&game_teleport)},
            {"body/InstanceSetColor", reinterpret_cast<uintptr_t>(&game_color)},
            {"body/InstanceSetGradient", reinterpret_cast<uintptr_t>(&game_gradient)},
            {"body/InstanceSetVisibility", reinterpret_cast<uintptr_t>(&game_visible)},
            {"body/InstanceLookup", reinterpret_cast<uintptr_t>(&game_lookup)},
            {"preview/SubjectResolveReturn", kWorker},
            {"body/InstanceSetBlendShapes", reinterpret_cast<uintptr_t>(&game_blend)}};
        const auto i = all.find(sv(name));
        if (i == all.end()) return KILN_ERR_NOT_FOUND;
        *out = i->second;
        return KILN_OK;
    };
    g_api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        static const std::map<std::string_view, int64_t> all{{"body/render.instances", 8},
                                                             {"visuals/scene.models", 16},
                                                             {"body_masks/result.ok_off", 16},
                                                             {"visuals/model.ready", offsetof(Model, ready)},
                                                             {"visuals/model.mesh", offsetof(Model, mesh)},
                                                             {"visuals/models.meshes", 0},
                                                             {"visuals/meshes.stride", sizeof(Mesh)},
                                                             {"visuals/meshes.entries", offsetof(Loader, entries)},
                                                             {"visuals/meshes.generation", offsetof(Mesh, generation)},
                                                             {"visuals/meshes.loads", offsetof(Mesh, loads)},
                                                             {"visuals/meshes.waiting", offsetof(Loader, waiting)},
                                                             {"visuals/meshes.error", offsetof(Mesh, error)},
                                                             {"body/instance.blend_count", kCount},
                                                             {"body/instance.blend_entries", kEntries}};
        const auto i = all.find(sv(name));
        if (i == all.end()) return KILN_ERR_NOT_FOUND;
        *out = i->second;
        return KILN_OK;
    };
    g_api.path = [](int32_t kind, char* b, size_t c, size_t* n) -> KilnResult {
        if (kind != KILN_PATH_STATE) return KILN_ERR_NOT_FOUND;
        *n = g_state_dir.size();
        if (c <= g_state_dir.size()) return KILN_ERR_BUFFER_TOO_SMALL;
        std::memcpy(b, g_state_dir.c_str(), g_state_dir.size() + 1);
        return KILN_OK;
    };
    g_api.service = [](KilnStr name, uint32_t) -> const void* {
        if (sv(name) == KILN_ASSETS_SERVICE) return &g_assets;
        if (sv(name) == KILN_TYPES_SERVICE) return &g_types;
        return nullptr;
    };
    g_api.subscribe_world_tick = [](KilnOwner, uint32_t kind, int32_t phase, KilnTickFn fn, void* user, KilnHandle* out) -> KilnResult {
        CHECK(kind == KILN_WORLD_CLIENT && phase == KILN_TICK_PRE && g_on_world_thread);
        *out = g_next_handle++;
        g_pre[*out] = {fn, user};
        return KILN_OK;
    };
    g_api.unsubscribe = [](KilnHandle h) -> KilnResult { return g_pre.erase(h) ? KILN_OK : KILN_ERR_NOT_FOUND; };
    g_api.post_world = [](KilnOwner, uint32_t kind, KilnTaskFn fn, void* user) -> KilnResult {
        CHECK(kind == KILN_WORLD_CLIENT);
        g_posted.emplace_back(fn, user);
        return KILN_OK;
    };
}

// ---- what C# hands over ----

// The header's rows, field by field; Kiln.Visuals' tests have the same numbers of its own structs (BodyPartSyncTests).
template <class T, size_t N>
constexpr bool stands(const size_t (&at)[N], const size_t (&want)[N], size_t size) {
    for (size_t i = 0; i < N; ++i)
        if (at[i] != want[i]) return false;
    return sizeof(T) == size;
}
#define AT(f) offsetof(R, f)
template <class R>
constexpr bool model_row() {
    return stands<R>({AT(fits), AT(model), AT(bone_set)}, {0, 4, 20}, 24);
}
template <class R>
constexpr bool def_row() {
    return stands<R>({AT(item_id), AT(place_id), AT(hidden_with), AT(hidden_by), AT(hidden_for), AT(flags), AT(hides), AT(adds_fits),
                      AT(models), AT(model_count), AT(region_count), AT(regions)},
                     {0, 4, 8, 12, 16, 20, 24, 28, 32, 40, 44, 48}, 56);
}
template <class R>
constexpr bool part_row() {
    return stands<R>({AT(place_id), AT(item_id), AT(flags), AT(color0), AT(color1), AT(color2)}, {0, 4, 8, 12, 16, 20}, 24);
}
template <class R>
constexpr bool state_row() {
    return stands<R>({AT(place_id), AT(item_id), AT(state), AT(bone_set), AT(model)}, {0, 4, 8, 12, 16}, 32);
}
#undef AT
static_assert(model_row<KilnVisualsPlacedModel>() && def_row<KilnVisualsPlacedPartDef>() && part_row<KilnVisualsPlacedPart>() &&
              state_row<KilnVisualsPlacedPartState>());

constexpr KilnOwner kMods = 21;
constexpr uint32_t kPlaceA = 500, kPlaceB = 501;
static const Guid kPartA{0xa1, 1}, kPartB{0xb2, 2}, kBody{0xc3, 3}, kOtherHead{0xd4, 4};
static Guid g_sides, g_top;
struct Def {
    uint32_t item, place;
    Guid model;
    uint32_t hides = 0, hidden_with = 0, flags = 0;
    std::vector<Guid> regions{};
};
static void set_defs(const std::vector<Def>& defs) {
    std::vector<KilnVisualsPlacedModel> models(defs.size());
    std::vector<std::vector<uint8_t>> regions(defs.size());
    std::vector<KilnVisualsPlacedPartDef> rows(defs.size());
    for (size_t i = 0; i < defs.size(); ++i) {
        const Def& d = defs[i];
        d.model.put(models[i].model);
        regions[i].resize(d.regions.size() * 16);
        for (size_t g = 0; g < d.regions.size(); ++g) d.regions[g].put(regions[i].data() + g * 16);
        KilnVisualsPlacedPartDef& r = rows[i];
        r.item_id = d.item;
        r.place_id = d.place;
        r.hides = d.hides;
        r.hidden_with = d.hidden_with;
        r.flags = d.flags;
        r.models = &models[i];
        r.model_count = 1;
        r.regions = regions[i].data();
        r.region_count = static_cast<uint32_t>(d.regions.size());
    }
    CHECK(kpl::placed_part_defs(kMods, rows.data(), static_cast<uint32_t>(rows.size()), sizeof(KilnVisualsPlacedPartDef)) == KILN_OK);
}
static void set_list(uint32_t entity, const std::vector<std::pair<uint32_t, uint32_t>>& place_item, const std::vector<Guid>& regions = {}) {
    std::vector<KilnVisualsPlacedPart> rows(place_item.size());
    for (size_t i = 0; i < rows.size(); ++i) {
        rows[i].place_id = place_item[i].first;
        rows[i].item_id = place_item[i].second;
    }
    std::vector<uint8_t> bytes(regions.size() * 16);
    for (size_t i = 0; i < regions.size(); ++i) regions[i].put(bytes.data() + i * 16);
    CHECK(kpl::placed_parts(kMods, entity, rows.data(), static_cast<uint32_t>(rows.size()), sizeof(KilnVisualsPlacedPart),
                            bytes.data(), static_cast<uint32_t>(regions.size())) == KILN_OK);
}
static uint32_t state_of(uint32_t entity, uint32_t place) {
    KilnVisualsPlacedPartState rows[8];
    uint32_t n = 0;
    CHECK(kpl::placed_part_state(entity, rows, 8, &n) == KILN_OK);
    for (uint32_t i = 0; i < n; ++i)
        if (rows[i].place_id == place) return rows[i].state;
    return 99;
}
static Character& spawn(uint32_t entity) {
    Character& c = g_characters[entity];
    c.entity = entity;
    c.models = {Guid::of(g_head), kBody, {}};
    c.pose = g_renderer->make_pose();
    for (auto& slot : c.equipment.colors)
        for (uint32_t& color : slot) color = 0xff000000u | entity;
    return c;
}
static uint32_t head_of(uint32_t entity) { return g_characters.at(entity).equipment.handles[kHead]; }
static bool head_shown(uint32_t entity) { return g_renderer->at(head_of(entity)).visible; }
static bool quiet() { return g_pre.empty() && g_wraps.empty() && g_posted.empty() && parts_up() == 0; }
static size_t times(const char* text) {
    size_t n = 0;
    for (size_t at = g_log.find(text); at != std::string::npos; at = g_log.find(text, at + 1)) ++n;
    return n;
}
// The last list goes: a step takes the parts off, and after the next nothing of Kiln runs any more.
static void all_off() {
    for (const auto& [entity, c] : g_characters) set_list(entity, {});
    steps(3);
    CHECK(quiet());
    for (const auto& [id, m] : g_models) CHECK(m->refs == static_cast<int>(std::count_if(g_renderer->instances.begin(), g_renderer->instances.end(),
                                                                                       [&](const auto& i) { return i.second.model == m->guid; })));
}

// ---- the scenarios ----

// Mods with parts installed and nobody wearing one: nothing runs, nothing is read, no line.
static void nobody() {
    spawn(1);
    set_defs({{100, kPlaceA, kPartA}, {101, kPlaceB, kPartB}});
    g_log.clear();
    steps(40);
    CHECK(quiet() && g_calls == 0 && g_log.empty());
    CHECK(!kpl::places_masks_wanted());
}

static void rigid_row() {
    KilnVisualsRigidPart row{};
    row.base.place_id = kPlaceA;
    row.base.item_id = 777;
    row.base.flags = KILN_VISUALS_PLACED_RIGID;
    row.joint = 15;
    row.rotation[3] = 1;
    row.scale = 0.75f;
    kPartA.put(row.model);
    CHECK(kpl::placed_parts(kMods, 1, &row.base, 1, sizeof row.base, nullptr, 0) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(kpl::placed_parts(kMods, 1, &row.base, 1, sizeof row, nullptr, 0) == KILN_OK);
    kpl::Transform at{};
    std::memcpy(g_characters.at(1).transform, &at, sizeof at);
    steps(2);
    const auto* part = part_of(kPartA);
    CHECK(part && part->visible && !part->pose && part->jumped && last_placement.scale.x == 0.75f);
    all_off();
}

static void wing_stage() {
    auto& child = spawn(8001);
    kpl::Transform at{};
    std::memcpy(child.transform, &at, sizeof at);
    spawn(8002);
    std::memcpy(g_characters.at(8002).transform, &at, sizeof at);
    KilnVisualsWing row{};
    row.player = 1;
    row.template_guid[0] = 73;
    CHECK(kpl::wings(77, &row, 1) == KILN_ERR_INVALID_ARGUMENT);
    row.rotation[2] = 1;
    CHECK(kpl::wings(77, &row, 1) == KILN_OK);
    step();
    CHECK(g_wraps.size() == 1 && last_placement.turn.z == -1);
    CHECK(!std::memcmp(child.transform, &at, sizeof at));
    CHECK(g_renderer->at(head_of(8001)).placed && !g_renderer->at(head_of(8002)).placed);
    row.template_guid[0] = 74;
    CHECK(kpl::wings(78, &row, 1) == KILN_OK);
    g_renderer->at(head_of(8001)).placed = false;
    step();
    CHECK(!g_renderer->at(head_of(8001)).placed);
    kpl::places_retire(78);
    step();
    CHECK(g_renderer->at(head_of(8001)).placed);
    kpl::places_retire(77);
    steps(3);
    CHECK(quiet());
    despawn(8001);
    despawn(8002);
}

static void one_part() {
    set_list(1, {{kPlaceA, 100}});
    CHECK(g_pre.empty() && g_wraps.empty());  // not before the world's thread comes by
    step();
    CHECK(g_pre.size() == 1 && g_wraps.size() == 1 && parts_up() == 1 && state_of(1, kPlaceA) == KILN_VISUALS_PLACED_DRAWN);
    const Instance* p = part_of(kPartA);
    CHECK(p && p->pose == g_characters.at(1).pose && p->placed && p->visible && p->color[0] == 0xff000001u);
    const int before = g_calls;
    step();
    CHECK(g_calls - before == 1);  // the transform and nothing else
    g_characters.at(1).teleport[4] = 1;
    step();
    CHECK(part_of(kPartA)->jumped);
    g_characters.at(1).teleport[4] = 0;
    // invisible: gone and back
    g_characters.at(1).invisible = true;
    step();
    CHECK(!part_of(kPartA)->visible && state_of(1, kPlaceA) == KILN_VISUALS_PLACED_HIDDEN);
    g_characters.at(1).invisible = false;
    step();
    CHECK(part_of(kPartA)->visible);
    all_off();
}

// A part that takes its model from an item: neither draw nor cache the copy. No new list arrives with the real item.
static void late_item() {
    g_item_model = kPartA;
    g_copy_model = kPartB;
    set_defs({{102, kPlaceA, {}, 1u << kHead}});
    set_list(1, {{kPlaceA, 102}});
    uint8_t model[16]{};
    CHECK(!kpl::preview_model(&g_item_model, 102, 0, model));
    steps(2);
    CHECK(parts_up() == 0 && head_shown(1) && state_of(1, kPlaceA) == KILN_VISUALS_PLACED_UNAVAILABLE);
    g_item_here = true;
    CHECK(kpl::preview_model(&g_item_model, 102, 0, model) && Guid::of(model) == kPartA);
    steps(2);
    CHECK(parts_up() == 1 && part_of(kPartA) && !head_shown(1));
    all_off();
    set_defs({{100, kPlaceA, kPartA}, {101, kPlaceB, kPartB}});
}

// Another skeleton: the game tears the pose down and makes its own instances anew. Two parts, listed in another order.
static void pose_replaced() {
    set_list(1, {{kPlaceA, 100}, {kPlaceB, 101}});
    steps(2);
    CHECK(parts_up() == 2);
    Character& c = g_characters.at(1);
    for (int i = 0; i < 3; ++i) {
        g_renderer->poses.erase(c.pose);
        c.pose = g_renderer->make_pose();
        if (i % 2) set_list(1, {{kPlaceA, 100}, {kPlaceB, 101}});
        else set_list(1, {{kPlaceB, 101}, {kPlaceA, 100}});
        step();  // Renderer::walk
        CHECK(parts_up() == 2 && part_of(kPartA)->pose == c.pose && part_of(kPartB)->pose == c.pose);
    }
    all_off();
}

// Two characters, each in a slice of its own; one goes and comes back as something else.
static void two_characters() {
    g_slice = 1;
    spawn(2);
    set_list(1, {{kPlaceA, 100}});
    set_list(2, {{kPlaceA, 100}, {kPlaceB, 101}}, {g_top});
    steps(2);
    CHECK(parts_up() == 3 && raised(head_of(2)) == std::vector<Guid>{g_top} && raised(head_of(1)).empty());
    despawn(2);
    steps(2);
    CHECK(parts_up() == 1);
    // the entity's slot is used again, by one without a head of data/'s
    spawn(2).models[kHead] = kOtherHead;
    steps(2);
    CHECK(parts_up() == 3 && raised(head_of(2)).empty());
    despawn(2);
    set_list(2, {});
    g_slice = 16;
    all_off();
}

// A region hidden on a character that then goes: the stage must not stay in for it until the world ends.
static void raised_then_gone() {
    spawn(3);
    set_list(3, {}, {g_top});
    steps(2);
    CHECK(raised(head_of(3)) == std::vector<Guid>{g_top});
    despawn(3);
    set_list(3, {});
    steps(4);
    CHECK(quiet());
}

// Regions: the game sets the slot's own list every step, the look and the item set change, the part that hides them goes.
static void regions() {
    set_defs({{100, kPlaceA, kPartA, 0, 0, 0, {g_sides}}, {101, kPlaceB, kPartB, 0, 1u << kWaist}});
    Character& c = g_characters.at(1);
    const Guid female{0xfe, 1};
    c.shapes = {female};
    set_list(1, {{kPlaceA, 100}}, {g_top});
    for (int i = 0; i < 3; ++i) {
        step();
        CHECK((raised(head_of(1)) == std::vector<Guid>{female, g_top, g_sides}));
        CHECK(raised(c.equipment.handles[1]) == std::vector<Guid>{female});  // the body has no such shape
    }
    // under a hood the part isn't drawn, and what it hides is there again; what code hides stays hidden
    set_defs({{100, kPlaceA, kPartA, 0, 1u << kHair, 0, {g_sides}}});
    c.hides = 1u << kHair;
    step();
    CHECK(state_of(1, kPlaceA) == KILN_VISUALS_PLACED_HIDDEN && (raised(head_of(1)) == std::vector<Guid>{female, g_top}));
    c.hides = 0;
    step();
    CHECK(raised(head_of(1)).size() == 3);
    // another head, without the shapes, and back
    c.models[kHead] = kOtherHead;
    step();
    CHECK(raised(head_of(1)) == std::vector<Guid>{female});
    c.models[kHead] = Guid::of(g_head);
    step();
    CHECK(raised(head_of(1)).size() == 3);
    // four of the game's own: no room, and one line that says whose region stays visible
    c.shapes = {female, {1, 1}, {2, 1}, {3, 1}};
    steps(3);
    CHECK(raised(head_of(1)) == c.shapes && times("a hidden region of mod-one") == 1 && times("a hidden region of mod-two") == 1);
    c.shapes = {female};
    set_list(1, {{kPlaceA, 100}});
    step();
    CHECK((raised(head_of(1)) == std::vector<Guid>{female, g_sides}));
    set_list(1, {});
    step();
    CHECK(raised(head_of(1)) == std::vector<Guid>{female});
    c.shapes.clear();
    all_off();
}

// A part that takes the head's place. There is a head at every moment: the game's until the part is there, and again when
// the part can't be made.
static void hides_the_head() {
    set_defs({{100, kPlaceA, kPartA, 1u << kHead, 1u << kHead}});
    set_list(1, {{kPlaceA, 100}});
    CHECK(kpl::places_masks_wanted());
    Character& c = g_characters.at(1);
    const auto whole = [&] {
        const Instance* p = part_of(kPartA);
        return head_shown(1) || (p && p->visible);
    };
    g_scene_full = true;
    steps(3);
    CHECK(head_shown(1) && state_of(1, kPlaceA) == KILN_VISUALS_PLACED_SCENE_FULL);
    CHECK(times("the game has no room") == 1 && times("item 100 in place 500") == 1);
    g_scene_full = false;
    for (int i = 0; i < 70; ++i) {
        step();
        CHECK(whole());
    }
    // it stays, though it is hidden with the slot it hides itself
    for (int i = 0; i < 4; ++i) {
        step();
        CHECK(!head_shown(1) && part_of(kPartA)->visible && state_of(1, kPlaceA) == KILN_VISUALS_PLACED_DRAWN);
    }
    // The inventory's doll draws no part, so it keeps the head and the fits the game gave it. It is resolved between the
    // worker and Kiln's stage, or at any other time, and what the worker was told stands: the part is not hidden with the head.
    for (int i = 0; i < 4; ++i) {
        uint32_t hide = 0, fits = 0;
        g_before_stage = [&] { resolve(c, kDoll, hide, fits); };
        step();
        g_before_stage = nullptr;
        CHECK(hide == c.hides && fits == c.fits);
        CHECK(!head_shown(1) && part_of(kPartA)->visible && state_of(1, kPlaceA) == KILN_VISUALS_PLACED_DRAWN);
    }
    // a hood that hides the head hides both, for as long as it is worn
    c.hides = 1u << kHead;
    for (int i = 0; i < 4; ++i) {
        step();
        CHECK(!head_shown(1) && !part_of(kPartA)->visible);
    }
    c.hides = 0;
    steps(2);
    CHECK(!head_shown(1) && part_of(kPartA)->visible);
    // no pose of the mod's bones, a list that is emptied: the head is back
    set_list(1, {});
    step();
    CHECK(head_shown(1) && !part_of(kPartA));
    all_off();
}

static void first_person() {
    set_defs({{100, kPlaceA, kPartA, 1u << kHead, 0, KILN_VISUALS_PLACED_NOT_IN_FIRST_PERSON}, {101, kPlaceB, kPartB}});
    spawn(2);
    set_list(1, {{kPlaceA, 100}, {kPlaceB, 101}});
    set_list(2, {{kPlaceA, 100}});
    steps(2);
    CHECK(parts_up() == 3);
    g_characters.at(1).first_person = g_characters.at(2).first_person = true;  // the second isn't this player's own
    steps(2);
    CHECK(state_of(1, kPlaceA) == KILN_VISUALS_PLACED_HIDDEN && state_of(1, kPlaceB) == KILN_VISUALS_PLACED_DRAWN);
    CHECK(state_of(2, kPlaceA) == KILN_VISUALS_PLACED_DRAWN);
    CHECK(!head_shown(1));  // the camera does not look at the head the part replaces
    g_characters.at(1).first_person = false;
    steps(2);
    CHECK(state_of(1, kPlaceA) == KILN_VISUALS_PLACED_DRAWN);
    despawn(2);
    set_list(2, {});
    all_off();
}

// The world ends with parts on, a region raised and the list still there: nothing of the old scene is touched, and the next
// world draws them.
static void world_end() {
    set_defs({{100, kPlaceA, kPartA}});
    set_list(1, {{kPlaceA, 100}}, {g_top});
    steps(2);
    CHECK(parts_up() == 1);
    new_world();
    spawn(1);
    step();
    CHECK(parts_up() == 1 && raised(head_of(1)) == std::vector<Guid>{g_top});
    // and one in which nobody has a list any more while a model reference was still held (scene full / loading)
    set_list(1, {});
    step();
    CHECK(parts_up() == 0 && model_of(kPartA).refs == 0);
    g_scene_full = true;
    set_list(1, {{kPlaceA, 100}});
    step();
    CHECK(state_of(1, kPlaceA) == KILN_VISUALS_PLACED_SCENE_FULL && model_of(kPartA).refs == 1);
    g_scene_full = false;
    set_list(1, {});
    new_world();
    spawn(1);
    steps(3);
    CHECK(quiet() && model_of(kPartA).refs == 0 && raised(head_of(1)).empty());
    all_off();
}

// Eight characters at once: creation spreads across two steps (kMakesPerStep == 4) with no lost parts or leaked refs.
static void eight_characters() {
    set_defs({{100, kPlaceA, kPartA}});
    for (uint32_t e = 10; e < 18; ++e) {
        spawn(e);
        set_list(e, {{kPlaceA, 100}});
    }
    // A preview between world slices must not reset the world's per-step count.
    kpp::Loads loads;
    g_slice = 4;
    g_before_stage = [&] {
        kpl::PreviewFigure f;
        f.scene = &g_scene;
        kpl::PreviewMasks masks;
        CHECK(kpl::preview_step(f, loads, &masks));
        CHECK(kpl::preview_drop(f.scene, loads));
    };
    step();
    g_before_stage = {};
    g_slice = 16;
    CHECK(parts_up() == 4);
    step();
    CHECK(parts_up() == 8);
    for (uint32_t e = 10; e < 18; ++e) CHECK(state_of(e, kPlaceA) == KILN_VISUALS_PLACED_DRAWN);
    for (uint32_t e = 10; e < 18; ++e) {
        despawn(e);
        set_list(e, {});
    }
    steps(3);
    CHECK(quiet());
}

// A model that isn't there when the character comes back: said once, tried again without the mod doing anything, and said
// once that the part is drawn after all.
static void late_model() {
    set_defs({{100, kPlaceA, kPartA}});
    spawn(1);
    spawn(2);  // somebody else, or the program has nobody to run for while the first is away
    set_list(1, {{kPlaceA, 100}});
    steps(2);
    CHECK(state_of(1, kPlaceA) == KILN_VISUALS_PLACED_DRAWN);
    const size_t missing = times("is not drawn now: its model"), back = times("is drawn on character 1 now");
    for (int i = 0; i < 2; ++i) {
        despawn(1);
        steps(2);
        CHECK(parts_up() == 0);
        g_no_models = true;
        spawn(1);
        steps(10);
        CHECK(state_of(1, kPlaceA) == KILN_VISUALS_PLACED_NOT_LOADED && head_shown(1));
        g_no_models = false;
        steps(60);
        CHECK(state_of(1, kPlaceA) == KILN_VISUALS_PLACED_DRAWN && parts_up() == 1);
        CHECK(times("is not drawn now: its model") == missing + 1 && times("is drawn on character 1 now") == back + 1);
    }
    despawn(2);
    all_off();
}

static void many_late_models() {
    set_defs({{199, kPlaceB, kPartB}});
    for (uint32_t e = 10; e < 26; ++e) {
        spawn(e);
        set_list(e, {{kPlaceB, 199}});
    }
    g_no_models = true;
    steps(2);
    set_list(25, {});
    despawn(24);
    // One other character gets the same part right away. This isn't the recovery of the first one.
    g_no_models = false;
    spawn(26);
    set_list(26, {{kPlaceB, 199}});
    const auto before = times("is drawn on character 26 now");
    steps(2);
    CHECK(state_of(26, kPlaceB) == KILN_VISUALS_PLACED_DRAWN && times("is drawn on character 26 now") == before);
    int peak = 0;
    for (int i = 0; i < 70; ++i) {
        g_acquired = 0;
        step();
        peak = std::max(peak, g_acquired);
    }
    CHECK(peak > 0 && peak <= 4);
    CHECK(parts_up() == 15);
    for (uint32_t e = 10; e < 27; ++e) {
        if (e != 24) despawn(e);
        set_list(e, {});
    }
    steps(3);
    CHECK(quiet());
}

// Off-thread slices must not call the lock-free renderer and must warn once.
static void off_thread_slice() {
    set_defs({{100, kPlaceA, kPartA}});
    set_list(1, {{kPlaceA, 100}});
    step();
    CHECK(parts_up() == 1);
    const int before = g_calls;
    const size_t warns_before = times("off the client world's thread");
    std::vector<std::array<uint32_t, 4>> rows = {{1, 1, 2, 3}};
    g_in_program = true;
    for (int i = 0; i < 2; ++i) {
        for (const auto& [handle, w] : std::map(g_wraps)) {
            KilnGameSlice slice{};
            slice.size = sizeof slice;
            slice.world_kind = KILN_WORLD_CLIENT;
            slice.count = 1;
            slice.thread_is_world = 0;
            slice.entity_ids = rows[0].data();
            slice.entity_stride = sizeof rows[0];
            slice.step = ++g_step;
            slice.stage = KILN_WRAP_AFTER;
            slice.internal = &rows;
            w.fn(&slice, w.user);
        }
    }
    g_in_program = false;
    CHECK(g_calls == before);
    CHECK(times("off the client world's thread") - warns_before == 1);
    all_off();
}

// The mod goes: its defs and lists with it.
static void owner_gone() {
    set_defs({{100, kPlaceA, kPartA, 1u << kHead}});
    set_list(1, {{kPlaceA, 100}}, {g_top});
    steps(3);
    CHECK(parts_up() == 1 && !head_shown(1));
    kpl::places_retire(kMods);
    step();
    CHECK(head_shown(1) && raised(head_of(1)).empty());
    steps(2);
    CHECK(quiet());
}

static void preview_cleanup() {
    set_defs({{100, kPlaceA, kPartA}, {101, kPlaceB, kPartB}});
    set_list(12, {{kPlaceA, 100}});
    g_scene.renderer = g_renderer.get();
    g_in_program = true;
    alignas(16) kpl::Transform transform{};
    kpl::PreviewFigure f;
    f.scene = &g_scene;
    f.pose = g_renderer->make_pose();
    f.transform = &transform;
    f.list = 12;
    f.sequence = kpl::preview_sequence(f.list);
    kpl::PreviewMasks masks;
    kpp::Loads loads;
    CHECK(!loads.want(kPartB));
    g_scene_full = true;
    CHECK(kpl::preview_step(f, loads, &masks));
    CHECK(kpl::preview_step(f, loads, &masks));
    CHECK(model_of(kPartA).refs == 1 && model_of(kPartB).refs == 1);
    g_scene_full = false;
    // Device reset between Update and emptying the page. No live scene until the next update.
    kpl::preview_drop(nullptr, loads);
    kpl::preview_drop(&g_scene, loads);
    CHECK(!loads.any() && !kpl::preview_has());
    CHECK(model_of(kPartA).refs == 0 && model_of(kPartB).refs == 0);
    CHECK(kpl::preview_step(f, loads, &masks));
    CHECK(kpl::preview_step(f, loads, &masks));
    CHECK(part_of(kPartA) && part_of(kPartA)->pose == f.pose);
    // Managed fills the same list for another creator slot, then names the new
    // figure. An Update already in flight still belongs to the old slot.
    set_list(12, {{kPlaceB, 101}});
    CHECK(kpl::preview_step(f, loads, &masks));
    CHECK(!part_of(kPartB) && !model_of(kPartB).refs);
    f.sequence = kpl::preview_sequence(f.list);
    CHECK(kpl::preview_step(f, loads, &masks));
    CHECK(part_of(kPartB) && model_of(kPartB).refs == 1);
    kpl::preview_drop(&g_scene, loads);
    CHECK(!part_of(kPartB) && !model_of(kPartB).refs);
    CHECK(!part_of(kPartA) && !model_of(kPartA).refs);
    g_in_program = false;
    set_list(12, {});
}

static void preview_mesh_bounds() {
    // A stale handle with the right generation in the guard entry. Each span has its own limit.
    Mesh entries[65]{};
    uint64_t waiting[2]{};
    Loader loader{entries, 64, waiting, 65};
    g_meshes = &loader;
    model_of(kPartA).mesh = (1u << 16) | 64;
    g_scene.renderer = g_renderer.get();
    g_in_program = true;
    kpl::PreviewFigure f;
    f.scene = &g_scene;
    kpl::PreviewMasks masks;
    const auto loaded = [&] {
        kpp::Loads loads;
        CHECK(!loads.want(kPartA));
        CHECK(kpl::preview_step(f, loads, &masks));
        const bool ready = loads.want(kPartA);
        kpl::preview_drop(&g_scene, loads);
        CHECK(!model_of(kPartA).refs);
        return ready;
    };
    CHECK(!loaded());
    loader.count = 65;
    loader.bits = 64;
    CHECK(!loaded());
    loader.bits = 65;
    CHECK(loaded());
    model_of(kPartA).mesh = 0;
    g_meshes = nullptr;
    g_in_program = false;
}

static void preview_fault() {
    g_scene.renderer = g_renderer.get();
    g_in_program = true;
    kpl::PreviewFigure f;
    f.scene = &g_scene;
    kpl::PreviewMasks masks;
    kpp::Loads loads;
    CHECK(!loads.want(kPartA));
    g_fault_in = "AcquireModel";
    CHECK(!kpl::preview_step(f, loads, &masks));
    g_fault_in = {};
    kpl::preview_drop(&g_scene, loads);
    g_in_program = false;
    CHECK(kpp::preview_failed);
    CHECK(kpl::places_drawn() && kbr::regions_active());
}

static void ready() {
    kpl::places_ready(&g_caps, &g_world);
    kbr::regions_ready(&g_caps, kpl::places_drawn());
    CHECK(g_places_state == KILN_CAP_AVAILABLE && g_regions_state == KILN_CAP_AVAILABLE && kbr::regions_active());
}

// One of the game's calls faults: no other is made after it, for this character, for the next one or in a later step. Both
// features say they are off and which call it was, the stage and the Pre go (the Pre takes the stage's lock), and the head
// a part had replaced is there again.
static void faults(const char* call, bool parts_first) {
    set_defs({{100, kPlaceA, kPartA, 1u << kHead}});
    spawn(1);
    spawn(2);
    const auto wear = [] {
        for (uint32_t e = 1; e < 3; ++e) set_list(e, {{kPlaceA, 100}}, {g_top});
    };
    if (parts_first) {  // it faults on parts that are there
        wear();
        steps(3);
        CHECK(parts_up() == 2 && !head_shown(1));
        g_characters.at(1).teleport[4] = 1;
        if (std::string_view(call) == "RemoveInstances")
            for (uint32_t e = 1; e < 3; ++e) set_list(e, {});
    } else {
        wear();
    }
    g_log.clear();
    g_fault_in = call;
    g_asked = g_asked_at_fault = 0;
    step();
    CHECK(g_places_state == KILN_CAP_UNAVAILABLE && g_regions_state == KILN_CAP_UNAVAILABLE && !kbr::regions_active());
    const std::string what = "the game's " + std::string(call) + " faulted (0xc0000005, +0x10 from its start)";
    CHECK(times(("are not drawn here: " + what).c_str()) == 1 && times(("body regions are off here: " + what).c_str()) == 1);
    g_fault_in = {};
    steps(3);
    CHECK(g_asked_at_fault && g_asked == g_asked_at_fault && g_pre.empty() && g_wraps.empty() && head_shown(1) && raised(head_of(1)).empty());
    new_world();
    ready();
    for (uint32_t e = 1; e < 3; ++e) set_list(e, {});
}

int main(int argc, char** argv) {
    if (argc < 3) return 2;
    const fs::path data = argv[1], scratch = fs::absolute(argv[2]);
    g_model = file(data / "body_regions_head.model");
    g_blob = file(data / "body_regions_head.blob");
    const Bytes sides = file(data / "body_regions_head_sides.region"), top = file(data / "body_regions_head_top.region");
    if (g_model.empty() || g_blob.empty() || sides.empty() || top.empty()) return 2;
    std::memcpy(g_head, sides.data() + 8, 16);
    g_sides = Guid::of(sides.data() + 24);
    g_top = Guid::of(top.data() + 24);
    const fs::path one = scratch / "mod-one", two = scratch / "mod-two", state = scratch / "state";
    fs::create_directories(one / "assets" / "cooked");
    fs::create_directories(two / "assets" / "cooked");
    fs::create_directories(state);
    write(one / "assets" / "cooked" / "a.region", sides.data(), sides.size());
    write(two / "assets" / "cooked" / "b.region", top.data(), top.size());
    g_state_dir = state.string();
    const std::string index = "{\"format\":1,\"pid\":" + std::to_string(getpid()) + ",\"mods\":[{\"directory\":\"" + one.string() +
                              "\",\"source\":\"" + one.string() + "\"},{\"directory\":\"" + two.string() + "\",\"source\":\"" +
                              two.string() + "\"}]}";
    write(state / ("mod-files-" + std::to_string(getpid()) + ".json"), index.data(), index.size());

    api_setup();
    types_setup();
    assets_setup();
    world_setup();
    items_setup();
    g_renderer = std::make_unique<Renderer>();
    kpl::places_init(&g_api, 7);
    kbr::regions_init(&g_api, 7);
    ready();

    nobody();
    wing_stage();
    rigid_row();
    one_part();
    late_item();
    pose_replaced();
    two_characters();
    raised_then_gone();
    regions();
    hides_the_head();
    first_person();
    world_end();
    eight_characters();
    late_model();
    many_late_models();
    off_thread_slice();
    owner_gone();
    preview_cleanup();
    preview_mesh_bounds();
    preview_fault();

    new_world();
    for (const char* call : {"AcquireModel", "ReleaseModel", "CreateInstance", "InstanceBindPose", "InstanceSetTransforms",
                             "InstanceSetColor", "InstanceSetVisibility", "InstanceLookup", "InstanceSetBlendShapes"})
        faults(call, false);
    for (const char* call : {"RemoveInstances", "InstanceTeleport", "InstanceLookup", "InstanceSetBlendShapes"}) faults(call, true);

    // the service goes in the middle of a world: nothing of the game is called, and what is up goes with its world
    spawn(1);
    set_defs({{100, kPlaceA, kPartA}});
    set_list(1, {{kPlaceA, 100}});
    steps(2);
    const int before = g_calls;
    kbr::regions_unload();
    kpl::places_unload();
    CHECK(g_pre.empty() && g_wraps.empty());
    steps(3);
    CHECK(g_calls == before && parts_up() == 1);

    if (failures) std::printf("body_places_stage_test: %d failure(s)\n%s", failures, g_log.c_str());
    else std::printf("body_places_stage_test: ok\n");
    return failures ? 1 : 0;
}
