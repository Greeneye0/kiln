// SPDX-License-Identifier: MIT
// Host test of the overlay's marking of model instances (overlay.cpp) over a fake client world, a fake renderer and a
// fake GPU: which instances get a character's reference, when, and what is left after a world change, a retired owner or
// a fault. fog_host/windows.h stands in for Windows calls.
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <string>
#include <vector>

#include "../overlay.cpp"

namespace {
int g_checks = 0;
#define CHECK(cond)                                                              \
    do {                                                                         \
        ++g_checks;                                                              \
        if (!(cond)) {                                                           \
            std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            std::exit(1);                                                        \
        }                                                                        \
    } while (0)

using namespace kui;

// ---- the GPU store's game: every frame completes at once ----
struct Gpu final : ovstore::Engine {
    uint64_t next = 10, serial = 0;
    std::map<uint64_t, std::vector<uint8_t>> memory;
    bool clock(uint64_t* n, uint64_t* c) override { return *n = next, *c = next - 1, true; }
    bool decode(const void*, size_t, std::vector<uint8_t>* rgba, uint32_t* w, uint32_t* h) override {
        rgba->assign(4, 255);
        return *w = *h = 1, true;
    }
    knimg::Call allocate(uintptr_t, uint32_t w, uint32_t h, uint32_t, uint32_t, knimg::ImageRef* out) override {
        memory[out->lo = ++serial].resize(size_t{w} * h * 16);
        return knimg::Call::ok;
    }
    knimg::Call upload(uintptr_t, const knimg::ImageRef& ref, knimg::Mapped* out) override {
        out->data = memory[ref.lo].data();
        out->bytes = memory[ref.lo].size();
        out->pitch = 0;
        return knimg::Call::ok;
    }
    knimg::Call release(uintptr_t, knimg::ImageRef*) override { return knimg::Call::ok; }
    knimg::Call range(uintptr_t, uint32_t count, uint32_t* base, uint32_t* got) override {
        return *base = 26632, *got = count, knimg::Call::ok;
    }
    knimg::Call bind(uintptr_t, uint32_t, const knimg::ImageRef&) override { return knimg::Call::ok; }
} g_gpu;
ovstore::Core g_store(g_gpu);

// ---- the shaders, as mesh_glow_shader.cpp would answer ----
bool g_shader_on = true, g_shader_linked = true;

// ---- the renderer: instances by handle ----
struct Renderer {
    std::map<uint32_t, uint32_t> alive;  // handle -> times marked for upload
};
Renderer g_first, g_second;

// ---- the client world ----
struct Scene {
    uint64_t pad = 0;
    Renderer* renderer = nullptr;
};
struct Equipment {
    uint32_t handles[24];
};
struct World {
    uint64_t session = 1, step = 1;
    Scene scene{0, &g_first};
    std::map<uint32_t, Equipment> characters;                // render_equipment_models_ag2
    std::map<uint32_t, uint32_t> models;                     // dynamic_render_model: entity -> model handle
    std::map<uint32_t, uint32_t> links;                      // local_visual_equipment_hide: entity -> parent
    std::map<std::string, KilnWrapStageFn> stages;
} W;
KilnTickFn g_pre = nullptr;
const char* const kPrograms[] = {"render_equipment_models_ag2", "local_visual_equipment_hide", "slot_attachment",
                                 "dynamic_render_model"};
uint32_t g_at = 0;   // the entity it is at

std::string text(KilnStr s) { return std::string(s.ptr, s.len); }

KilnResult KILN_CALL gf_call(KilnOwner, uint32_t id, KilnCallFrame* f) {
    namespace r = kiln::gate::functions::render;
    auto* renderer = reinterpret_cast<Renderer*>(f->gpr[0]);
    CHECK(renderer == W.scene.renderer);  // never the renderer of a world that is gone
    if (id == r::outlineInstance::kStableId) {
        const auto it = renderer->alive.find(uint32_t(f->gpr[1]));
        f->rax = it == renderer->alive.end() ? 0 : reinterpret_cast<uint64_t>(&it->second);
        return KILN_OK;
    }
    CHECK(id == r::outlineMarkDirty::kStableId);
    ++*reinterpret_cast<uint32_t*>(f->gpr[1]);
    return KILN_OK;
}

const KilnGateFunctionsApi& functions() {
    static const KilnGateFunctionsApi t = [] {
        KilnGateFunctionsApi a{};
        a.header = {uint32_t(offsetof(KilnGateFunctionsApi, report_json) + sizeof(void*)), KILN_GATE_FUNCTIONS_VERSION};
        a.call = &gf_call;
        return a;
    }();
    return t;
}

// kiln.types: the three components, each with one field at offset 0
struct FakeType {
    const char* name;
    const char* field;
    uint32_t size;
};
const FakeType kTypes[] = {{"keen::ecs::RenderEquipment", "modelHandles", 96},
                           {"keen::ecs::DespawnLink", "parentEntityId", 4},
                           {"keen::ecs::ModelComponent", "modelHandle", 4}};
const KilnTypesApi& types() {
    static const KilnTypesApi t = [] {
        KilnTypesApi a{};
        a.header = {sizeof a, KILN_TYPES_VERSION};
        a.type_by_name = [](KilnStr n) -> const KilnType* {
            for (const FakeType& f : kTypes)
                if (text(n) == f.name) return reinterpret_cast<const KilnType*>(&f);
            return nullptr;
        };
        a.type_info = [](const KilnType* ty, KilnTypeInfo* out) -> KilnResult {
            out->kind = KILN_TYPE_STRUCT;
            out->field_count = 1;
            out->type_size = reinterpret_cast<const FakeType*>(ty)->size;
            return KILN_OK;
        };
        a.type_field = [](const KilnType* ty, uint32_t, KilnTypeField* out) -> KilnResult {
            const auto* f = reinterpret_cast<const FakeType*>(ty);
            *out = {KilnStr{f->field, std::strlen(f->field)}, ty, 0};
            return KILN_OK;
        };
        a.type_enum = [](const KilnType*, uint32_t, KilnStr*, int64_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
        return a;
    }();
    return t;
}

const KilnWorldApi& world_api() {
    static const KilnWorldApi t = [] {
        KilnWorldApi a{};
        a.header = {sizeof a, 4};
        a.game_world_session = [](uint32_t) -> uint64_t { return W.session; };
        a.component_hash = [](KilnStr) -> uint32_t { return 7; };
        a.game_program_find = [](uint32_t, KilnStr n) -> int32_t {
            for (int32_t i = 0; i < 4; ++i)
                if (text(n) == kPrograms[i]) return i;
            return -1;
        };
        // every list: the names the overlay asks for, the scene last
        a.game_program_list = [](uint32_t, int32_t, int32_t, KilnStr* names, uint32_t) -> int32_t {
            static const char* const all[] = {"RenderEquipment", "DespawnLink", "SlotAttachment", "ModelComponent", "RenderScene"};
            for (int i = 0; i < 5; ++i) names[i] = {all[i], std::strlen(all[i])};
            return 5;
        };
        a.game_program_wrap = [](KilnOwner, uint32_t, int32_t p, int32_t, int32_t, KilnWrapStageFn fn, void*, KilnHandle* out) -> KilnResult {
            W.stages[kPrograms[p]] = fn;
            *out = KilnHandle(p + 1);
            return KILN_OK;
        };
        a.game_program_unwrap = [](KilnHandle h) -> KilnResult {
            W.stages.erase(kPrograms[h - 1]);
            return KILN_OK;
        };
        a.game_wrap_info = [](KilnHandle, KilnGameWrapInfo* out) -> KilnResult {
            out->state = KILN_WRAP_ACTIVE;
            out->disabled = KILN_WRAP_OK;
            return KILN_OK;
        };
        a.game_slice_iterate = [](KilnGameSlice* s, KilnSliceEntityFn each, void* user) -> KilnResult {
            uint64_t iter = 0;
            for (uint32_t row = 0; row < s->count; ++row) {
                g_at = s->entity_ids[row];
                if (each(&iter, row, g_at, user)) break;
            }
            return KILN_OK;
        };
        a.game_slice_slot = [](KilnGameSlice*, const uint64_t*, int32_t, int32_t i, uint32_t* size, uint8_t* writable) -> void* {
            *writable = 1;
            if (i == 4) return *size = sizeof W.scene, &W.scene;
            if (i == 0) return *size = sizeof(Equipment), &W.characters.at(g_at);
            *size = 4;
            return i == 1 ? &W.links.at(g_at) : i == 3 ? &W.models.at(g_at) : nullptr;
        };
        a.entity_open = [](KilnOwner, uint64_t, uint32_t, uint64_t, KilnEntity e, KilnObjectRef* out) -> KilnResult {
            if (!W.models.count(e)) return KILN_ERR_NOT_FOUND;
            out->entity = e;
            return KILN_OK;
        };
        a.ecs_snapshot = [](KilnOwner, const KilnObjectRef* ref, uint32_t, void* out, uint32_t, uint32_t* need) -> KilnResult {
            std::memcpy(out, &W.models.at(uint32_t(ref->entity)), *need = 4);
            return KILN_OK;
        };
        return a;
    }();
    return t;
}

const KilnApi& core_api() {
    static const KilnApi t = [] {
        KilnApi a{};
        a.size = sizeof a;
        a.side = []() -> uint32_t { return KILN_SIDE_CLIENT; };
        a.constant = [](KilnStr, int64_t* out) -> KilnResult { return *out = offsetof(Scene, renderer), KILN_OK; };
        a.subscribe_world_tick = [](KilnOwner, uint32_t, int32_t, KilnTickFn fn, void*, KilnHandle* out) -> KilnResult {
            g_pre = fn;
            return *out = 1, KILN_OK;
        };
        a.service = [](KilnStr n, uint32_t) -> const void* {
            const std::string s = text(n);
            if (s == KILN_WORLD_SERVICE) return &world_api();
            if (s == KILN_TYPES_SERVICE) return &types();
            return nullptr;
        };
        return a;
    }();
    return t;
}

void run(const char* program, const std::vector<uint32_t>& ids) {
    const auto it = W.stages.find(program);
    if (it == W.stages.end() || ids.empty()) return;
    KilnGameSlice s{};
    s.size = sizeof s;
    s.world_kind = KILN_WORLD_CLIENT;
    s.count = uint32_t(ids.size());
    s.thread_is_world = 1;
    s.entity_ids = ids.data();
    s.entity_stride = 4;
    s.step = W.step;
    it->second(&s, nullptr);
}

template <typename M>
std::vector<uint32_t> keys(const M& m) {
    std::vector<uint32_t> out;
    for (const auto& [k, _] : m) out.push_back(k);
    return out;
}

void stages() {
    run(kPrograms[1], keys(W.links));
    run(kPrograms[2], keys(W.links));
    run(kPrograms[0], keys(W.characters));
    run(kPrograms[3], keys(W.models));
}

void gpu_frame() {
    g_store.pump({0x1000, 0x2000, 0, W.step * 50});
    g_store.ui_frame();
    ++g_gpu.next;
}

void step(int n = 1) {
    for (; n; --n) {
        ++W.step;
        KilnTickInfo t{};
        t.size = sizeof t;
        t.step = W.step;
        g_pre(&t, nullptr);
        stages();
        gpu_frame();
    }
}

uint32_t ref_at(const Renderer& r, uint32_t handle) { return overlay::instance_ref(reinterpret_cast<uintptr_t>(&r), handle & 0xFFFFFF); }

KilnRenderOverlayLayer plain_layer(float strength) {
    KilnRenderOverlayLayer l{};
    l.size = sizeof l;
    l.rgb = 0x800000;
    l.opacity = l.cover = l.tile = 1;
    l.roughness = -1;
    l.from = l.to = strength;
    return l;
}
KilnResult put(KilnOwner owner, KilnEntity e, float strength = 1) {
    const KilnRenderOverlayLayer l = plain_layer(strength);
    return overlay::set(owner, e, &l, 1);
}

constexpr uint32_t kPlayer = 100, kOther = 101, kSword = 200, kDeer = 300;
constexpr uint32_t kBody = 0x01000010, kHelm = 0x01000011, kBlade = 0x01000012, kOtherBody = 0x01000013, kDeerModel = 0x01000014;

void fill_world() {
    W.characters.clear();
    W.models.clear();
    W.links.clear();
    W.characters[kPlayer].handles[0] = kBody;
    W.characters[kPlayer].handles[3] = kHelm;
    W.characters[kOther].handles[0] = kOtherBody;
    W.models[kSword] = kBlade;
    W.links[kSword] = kPlayer;
    W.models[kDeer] = kDeerModel;
    for (uint32_t h : {kBody, kHelm, kBlade, kOtherBody, kDeerModel}) W.scene.renderer->alive.emplace(h, 0);
}

// Nothing is hooked and nothing marked until a mod sets a layer; then every piece of that character carries one
// reference, once, and no other character does.
void marks_one_character() {
    fill_world();
    step(3);
    CHECK(W.stages.empty() && overlay::instances_empty());
    CHECK(put(1, kPlayer) == KILN_OK);
    step(8);
    CHECK(W.stages.size() == 4);
    const uint32_t ref = ref_at(g_first, kBody);
    CHECK(ref && ref_at(g_first, kHelm) == ref && ref_at(g_first, kBlade) == ref);
    CHECK(!ref_at(g_first, kOtherBody) && !ref_at(g_first, kDeerModel));
    CHECK(g_first.alive.at(kBody) == 1 && g_first.alive.at(kHelm) == 1 && g_first.alive.at(kBlade) == 1);
    step(20);
    CHECK(put(1, kPlayer, 0.5f) == KILN_OK);  // another strength: the table changes, not the instances
    step(8);
    CHECK(ref_at(g_first, kBody) == ref && g_first.alive.at(kBody) == 1 && g_first.alive.at(kOtherBody) == 0);
    // a creature
    CHECK(put(1, kDeer) == KILN_OK);
    step(8);
    CHECK(ref_at(g_first, kDeerModel) && ref_at(g_first, kDeerModel) != ref && g_first.alive.at(kDeerModel) == 1);
    // taken off: unmarked, once
    CHECK(overlay::set(1, kDeer, nullptr, 0) == KILN_OK);
    step(3);
    CHECK(!ref_at(g_first, kDeerModel) && g_first.alive.at(kDeerModel) == 2);
}

// The game's shaders may be made after the first character is drawn: an instance uploaded before that carries no
// reference (the tap waits for the shader), so it must not count as marked.
void waits_for_the_shader() {
    CHECK(overlay::clear_owner(1) == KILN_OK);
    step(3);
    CHECK(overlay::instances_empty());
    g_shader_linked = false;
    CHECK(put(1, kOther) == KILN_OK);
    const uint32_t before = g_first.alive.at(kOtherBody);
    step(8);
    CHECK(!ref_at(g_first, kOtherBody) && g_first.alive.at(kOtherBody) == before);
    g_shader_linked = true;
    step(2);
    CHECK(ref_at(g_first, kOtherBody) && g_first.alive.at(kOtherBody) == before + 1);
}

// Another client world: its entity and instance numbers may be the old world's. What was set for the old one marks
// nothing in it, even when a stage of the new world runs before its first Pre.
void another_world() {
    CHECK(ref_at(g_first, kOtherBody));
    ++W.session;
    W.step = 1;
    W.scene.renderer = &g_second;
    fill_world();
    stages();
    for (const auto& [handle, marked] : g_second.alive) CHECK(!ref_at(g_second, handle) && marked == 0);
    step(5);
    for (const auto& [handle, marked] : g_second.alive) CHECK(!ref_at(g_second, handle) && marked == 0);
    CHECK(overlay::instances_empty());
    CHECK(put(1, kOther) == KILN_OK);
    step(5);
    CHECK(ref_at(g_second, kOtherBody) && g_second.alive.at(kOtherBody) == 1);
}

void retired_owner_and_dead_instance() {
    CHECK(put(2, kPlayer) == KILN_OK);
    step(5);
    CHECK(ref_at(g_second, kBody));
    g_second.alive.erase(kHelm);  // the game dropped that instance: forgotten, and its number may be used again
    W.characters[kPlayer].handles[3] = ~0u;
    step(2);
    CHECK(!ref_at(g_second, kHelm) && ref_at(g_second, kBody));
    CHECK(overlay::clear_owner(2) == KILN_OK);
    step(3);
    CHECK(!ref_at(g_second, kBody) && !ref_at(g_second, kBlade) && ref_at(g_second, kOtherBody));
}

// A shader refused in the middle of a session: every instance is unmarked, and the mod is told.
void turned_off() {
    g_shader_on = false;
    step(3);
    CHECK(!ref_at(g_second, kOtherBody) && overlay::instances_empty());
    CHECK(put(1, kPlayer) == KILN_ERR_UNAVAILABLE);
    KilnRenderOverlayStatus s{};
    s.size = sizeof s;
    CHECK(overlay::status(&s) == KILN_OK && !s.available && std::strstr(s.detail, "refused"));
}
}  // namespace

// ---- what overlay.cpp takes from the rest of kiln.ui ----
namespace kui {
const KilnApi* g_api = &core_api();
KilnOwner g_owner = 1;
void logf(int, const char*, ...) {}
void overlay_shader_demand() {}
bool overlay_shader_on(std::string* why, bool* choice) {
    if (choice) *choice = false;
    if (why) *why = g_shader_on ? "" : "the graphics driver refused the shader";
    return g_shader_on;
}
bool overlay_shader_offsets(uint32_t* a, uint32_t* b) {
    if (!g_shader_on || !g_shader_linked) return false;
    if (a) *a = 40;
    if (b) *b = 44;
    return true;
}
namespace overlay_store {
ovstore::Core& core() { return g_store; }
}  // namespace overlay_store
namespace mglow {
bool ensure_upload_tap(std::string* why) { return why->clear(), true; }
bool upload_tap_installed() { return true; }
}  // namespace mglow
}  // namespace kui

int main() {
    kiln::gate::functions::bind(&functions());
    g_store.set_available(true, "");
    CHECK(overlay::init() && g_pre);
    marks_one_character();
    waits_for_the_shader();
    another_world();
    retired_owner_and_dead_instance();
    turned_off();
    std::printf("overlay_marking_test: %d checks passed\n", g_checks);
    return 0;
}
