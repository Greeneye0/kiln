// SPDX-License-Identifier: MIT
// The colour service itself (model_colors.cpp) against a stand-in game: the client world's programs with their wraps run
// in kiln.world's order, the renderer's instances, and the upload that packs a marked one. A creature drawn once is met
// by move_model and pose_model_2 and never by dynamic_render_model (docs/re/models.md section 10).
// One scenario per process (argv[1]): the service keeps its state for the life of the process.
#undef NDEBUG
#include <windows.h>  // stubs/windows.h

#include <algorithm>
#include <array>
#include <cassert>
#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

uint64_t g_ms = 1000;  // the clock the service reads
#define GetTickCount64() (g_ms + 0)
#include "../model_colors.cpp"

namespace {

constexpr KilnEntity kCreature = 7, kOther = 8;
constexpr KilnOwner kMod = 100;
constexpr uint32_t kRendererAt = 8, kTintAt = 8, kGlowAt = 12;
constexpr uint32_t kRedTint = 0xFF0000FFu, kWhiteTint = 0xFFFFFFFFu;

struct Entity {
    bool dynamic = false;  // has one of the five components dynamic_render_model asks for
    bool moves = true, posed = true;
    uint32_t handle = 0;
    bool here = true;  // streamed to this client
};
std::map<KilnEntity, Entity>& g_entities = *new std::map<KilnEntity, Entity>;

struct Instance {
    uint8_t generation = 1;
    bool live = false, dirty = false;
    std::array<uint8_t, 128> record{}, shown{};
};
std::map<uint32_t, Instance>& g_instances = *new std::map<uint32_t, Instance>;
uint32_t g_next_index = 10;
uint64_t g_renderer_object[4];
uint8_t g_scene[64];

uint32_t create() {
    const uint32_t index = g_next_index++;
    Instance& i = g_instances[index];
    i.live = i.dirty = true;
    const uint32_t tint = kWhiteTint, glow = 0xFFFFFF00u;
    std::memcpy(i.record.data() + kTintAt, &tint, 4);
    std::memcpy(i.record.data() + kGlowAt, &glow, 4);
    return index | (uint32_t{i.generation} << 24);
}
Instance* instance(uint32_t handle) {
    const auto it = g_instances.find(handle & 0x00FFFFFFu);
    return it != g_instances.end() && it->second.live && it->second.generation == (handle >> 24) ? &it->second : nullptr;
}
void destroy(uint32_t handle) {
    Instance* i = instance(handle);
    assert(i);
    i->live = false;
    ++i->generation;
}
uint32_t tint_shown(uint32_t handle) {
    const Instance* i = instance(handle);
    assert(i);
    uint32_t tint = 0;
    std::memcpy(&tint, i->shown.data() + kTintAt, 4);
    return tint;
}

// ---- kiln.world ----
constexpr const char* kPrograms[] = {"dynamic_render_model", "move_model", "pose_model_2"};
constexpr int32_t kDynamic = 0, kMove = 1, kPose = 2, kAll = 3;
struct Wrap {
    KilnHandle handle;
    int32_t program, when, priority;
    KilnWrapStageFn fn;
    void* user;
    uint64_t calls;
};
std::vector<Wrap>& g_wraps = *new std::vector<Wrap>;
KilnHandle g_next_wrap = 1;
int32_t g_refused = -1;  // the program whose wrap is refused
bool g_on_thread = true, g_upload_reaches = true, g_tap_ready = true;
bool g_reads_off = false;   // kiln.world reads no entities on this build
bool g_slow_rows = false;   // a slice is walked slowly
uint32_t g_rows = 0;        // rows the last walk came to
uint64_t g_step_no = 0;
KilnTickFn g_pre = nullptr;
std::vector<std::string>& g_lines = *new std::vector<std::string>;

struct Slice {
    int32_t program;
    std::vector<std::array<uint32_t, 4>> ids;
};

const std::vector<const char*>& declared(int32_t program, int32_t list) {
    static const std::vector<const char*> scene = {"RenderScene"}, none = {}, dyn_write = {"ModelComponent"},
                                          dyn_read = {"RenderTransform"}, move_read = {"ModelComponent", "RenderTransform"},
                                          pose_read = {"AnimationGraphComponent2", "ModelComponent"};
    if (list == KILN_GAME_LIST_SYS_WRITE) return scene;
    if (list == KILN_GAME_LIST_WRITE) return program == kDynamic ? dyn_write : none;
    if (list == KILN_GAME_LIST_READ) return program == kDynamic ? dyn_read : program == kMove ? move_read : pose_read;
    return none;
}

void KILN_CALL swapper(KilnGameSlice* slice, void*);
KilnWorldApi g_world{};
void fake_world() {
    g_world.header = {sizeof g_world, KILN_WORLD_VERSION};
    g_world.game_world_session = [](uint32_t) { return uint64_t{5}; };
    g_world.entity_open = [](KilnOwner, uint64_t, uint32_t kind, uint64_t, KilnEntity e, KilnObjectRef* ref) -> KilnResult {
        assert(kind == KILN_WORLD_CLIENT);
        if (g_reads_off) return KILN_ERR_UNAVAILABLE;
        const auto it = g_entities.find(e);
        if (it == g_entities.end() || !it->second.here) return KILN_ERR_NOT_FOUND;
        ref->entity = e;
        return KILN_OK;
    };
    g_world.game_program_find = [](uint32_t, KilnStr name) -> int32_t {
        for (int32_t i = 0; i < 3; ++i)
            if (std::string_view(name.ptr, name.len) == kPrograms[i]) return i;
        return -1;
    };
    g_world.game_program_list = [](uint32_t, int32_t program, int32_t list, KilnStr* names, uint32_t capacity) -> int32_t {
        const auto& all = declared(program, list);
        for (uint32_t i = 0; i < all.size() && i < capacity; ++i) names[i] = KilnStr{all[i], std::strlen(all[i])};
        return static_cast<int32_t>(all.size());
    };
    g_world.game_program_wrap = [](KilnOwner, uint32_t kind, int32_t program, int32_t when, int32_t priority,
                                   KilnWrapStageFn fn, void* user, KilnHandle* out) -> KilnResult {
        assert(kind == KILN_WORLD_CLIENT && program >= 0 && program < 3 && fn);
        if (program == g_refused || (g_refused == kAll && fn != &swapper)) return KILN_ERR_NOT_FOUND;
        g_wraps.push_back({g_next_wrap, program, when, priority, fn, user, 0});
        *out = g_next_wrap++;
        return KILN_OK;
    };
    g_world.game_program_unwrap = [](KilnHandle handle) -> KilnResult {
        return std::erase_if(g_wraps, [&](const Wrap& w) { return w.handle == handle; }) ? KILN_OK : KILN_ERR_NOT_FOUND;
    };
    g_world.game_wrap_info = [](KilnHandle handle, KilnGameWrapInfo* out) -> KilnResult {
        for (const Wrap& w : g_wraps)
            if (w.handle == handle) out->calls = w.calls;
        out->state = KILN_WRAP_ACTIVE;
        out->disabled = KILN_WRAP_OK;
        out->detail[0] = 0;
        return KILN_OK;
    };
    g_world.game_slice_iterate = [](KilnGameSlice* s, KilnSliceEntityFn each, void* user) -> KilnResult {
        const auto& slice = *static_cast<Slice*>(s->internal);
        g_rows = 0;
        for (uint32_t row = 0; row < s->count; ++row) {
            uint64_t iter = row;
            ++g_rows;
            if (g_slow_rows) std::this_thread::sleep_for(std::chrono::microseconds(10));
            if (each(&iter, row, slice.ids[row][0], user)) break;
        }
        return KILN_OK;
    };
    g_world.game_slice_slot = [](KilnGameSlice* s, const uint64_t* iter, int32_t list, int32_t i, uint32_t* size,
                                 uint8_t* writable) -> void* {
        const auto& slice = *static_cast<Slice*>(s->internal);
        const auto& names = declared(slice.program, list);
        *writable = 0;
        *size = 0;
        if (i < 0 || static_cast<size_t>(i) >= names.size()) return nullptr;
        if (std::string_view(names[i]) == "RenderScene") {
            *size = sizeof g_scene;
            return g_scene;
        }
        if (std::string_view(names[i]) != "ModelComponent") return nullptr;
        *size = 4;
        return &g_entities.at(slice.ids.at(*iter)[0]).handle;
    };
}

// ---- kiln.caps, kiln.gate.functions, kiln.types ----
KilnCapsApi g_caps{};
KilnGateFunctionsApi g_gate{};
KilnTypesApi g_types{};
struct Type {
    uint8_t kind;
    uint32_t size;
};
const Type kU32{KILN_TYPE_U32, 4}, kModelComponent{KILN_TYPE_STRUCT, 4};

void fake_services() {
    g_caps.header = {sizeof g_caps, 1};
    g_caps.report = [](KilnOwner, KilnStr, uint32_t, uint32_t, KilnStr) -> KilnResult { return KILN_OK; };
    g_gate.header = {sizeof g_gate, KILN_GATE_FUNCTIONS_VERSION};
    g_gate.state = [](uint32_t id) -> uint32_t {
        return id == kiln::gate::functions::render::outlineInstance::kStableId ||
                       id == kiln::gate::functions::render::outlineMarkDirty::kStableId
                   ? KILN_GF_STATE_RESOLVED : 0u;
    };
    g_gate.call = [](KilnOwner, uint32_t id, KilnCallFrame* frame) -> KilnResult {
        assert(frame->gpr[0] == reinterpret_cast<uintptr_t>(g_renderer_object));
        if (id == kiln::gate::functions::render::outlineInstance::kStableId) {
            frame->rax = reinterpret_cast<uintptr_t>(instance(static_cast<uint32_t>(frame->gpr[1])));
        } else {
            assert(id == kiln::gate::functions::render::outlineMarkDirty::kStableId && frame->gpr[2] == 2);
            reinterpret_cast<Instance*>(static_cast<uintptr_t>(frame->gpr[1]))->dirty = true;
        }
        return KILN_OK;
    };
    g_types.header = {sizeof g_types, KILN_TYPES_VERSION};
    g_types.type_by_name = [](KilnStr name) -> const KilnType* {
        return std::string_view(name.ptr, name.len) == "keen::ecs::ModelComponent"
                   ? reinterpret_cast<const KilnType*>(&kModelComponent) : nullptr;
    };
    g_types.type_info = [](const KilnType* type, KilnTypeInfo* out) -> KilnResult {
        const Type& t = *reinterpret_cast<const Type*>(type);
        out->kind = t.kind;
        out->type_size = t.size;
        out->field_count = t.kind == KILN_TYPE_STRUCT ? 1 : 0;
        return KILN_OK;
    };
    g_types.type_field = [](const KilnType*, uint32_t, KilnTypeField* out) -> KilnResult {
        *out = {KilnStr{"modelHandle", 11}, reinterpret_cast<const KilnType*>(&kU32), 0};
        return KILN_OK;
    };
    g_types.type_enum = [](const KilnType*, uint32_t, KilnStr*, int64_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
}

const void* service(KilnStr key, uint32_t) {
    const std::string_view name(key.ptr, key.len);
    if (name == KILN_CAPS_SERVICE) return &g_caps;
    if (name == KILN_WORLD_SERVICE) return &g_world;
    if (name == KILN_GATE_FUNCTIONS_SERVICE) return &g_gate;
    if (name == KILN_TYPES_SERVICE) return &g_types;
    return nullptr;
}

KilnApi g_core{};

// ---- what creature models do: a priority-0 stage swaps the creature's body, the new one first ----
struct Swap {
    bool armed = false;
    uint32_t old = 0, now = 0;
} g_swap;
void KILN_CALL swapper(KilnGameSlice* slice, void*) {
    if (!g_swap.armed) return;
    for (const auto& id : static_cast<Slice*>(slice->internal)->ids) {
        if (id[0] != kCreature) continue;
        Entity& e = g_entities.at(kCreature);
        g_swap.old = e.handle;
        g_swap.now = create();
        destroy(g_swap.old);
        e.handle = g_swap.now;
        g_swap.armed = false;
    }
}

// creature models' two stages, at priority 0: in before the colour stages, or (they come with another DLL) after them
void swapper_in() {
    std::erase_if(g_wraps, [](const Wrap& w) { return w.fn == &swapper; });
    KilnHandle h = 0;
    g_world.game_program_wrap(1, KILN_WORLD_CLIENT, kMove, KILN_WRAP_AFTER, 0, &swapper, nullptr, &h);
    g_world.game_program_wrap(1, KILN_WORLD_CLIENT, kPose, KILN_WRAP_BEFORE, 0, &swapper, nullptr, &h);
}

void start() {
    fake_world();
    fake_services();
    g_core.abi_version = KILN_ABI_VERSION;
    g_core.size = sizeof g_core;
    g_core.service = &service;
    g_core.side = [] { return static_cast<uint32_t>(KILN_SIDE_CLIENT); };
    g_core.log = [](KilnOwner, int32_t, KilnStr) {};
    g_core.feature = [](KilnStr name) { return std::string_view(name.ptr, name.len) == "ui.model_colors"; };
    g_core.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        static const std::map<std::string_view, int64_t> values = {{"outline/scene.renderer", kRendererAt},
            {"outline/data.sp", 0x40}, {"outline/data.tint_sp", 0x40 + kTintAt}, {"outline/data.glow_sp", 0x40 + kGlowAt}};
        const auto it = values.find(std::string_view(name.ptr, name.len));
        if (it == values.end()) return KILN_ERR_NOT_FOUND;
        *out = it->second;
        return KILN_OK;
    };
    g_core.subscribe_world_tick = [](KilnOwner, uint32_t kind, int32_t phase, KilnTickFn fn, void*, KilnHandle*) -> KilnResult {
        assert(kind == KILN_WORLD_CLIENT && phase == KILN_TICK_PRE);
        g_pre = fn;
        return KILN_OK;
    };
    kui::g_api = &g_core;
    kiln::gate::functions::bind_from(&g_core);
    const uintptr_t renderer = reinterpret_cast<uintptr_t>(g_renderer_object);
    std::memcpy(g_scene + kRendererAt, &renderer, sizeof renderer);
    assert(kui::mcolor::init() && g_pre);
    swapper_in();
}

void run_program(int32_t program) {
    Slice slice{program, {}};
    for (const auto& [id, e] : g_entities)
        if (e.here && (program == kDynamic ? e.dynamic : program == kMove ? e.moves : e.posed))
            slice.ids.push_back({static_cast<uint32_t>(id), 0, 0, 0});
    if (slice.ids.empty()) return;
    KilnGameSlice s{};
    s.size = sizeof s;
    s.world_kind = KILN_WORLD_CLIENT;
    s.count = static_cast<uint32_t>(slice.ids.size());
    s.thread_is_world = g_on_thread ? 1 : 0;
    s.entity_ids = slice.ids[0].data();
    s.entity_stride = 16;
    s.program_index = program;
    s.step = g_step_no;
    s.internal = &slice;
    // kiln.world's order: befores by priority from high, then as they came; afters the exact reverse
    const auto first = [](const Wrap* a, const Wrap* b) {
        return a->priority != b->priority ? a->priority > b->priority : a->handle < b->handle;
    };
    for (const int32_t when : {static_cast<int32_t>(KILN_WRAP_BEFORE), static_cast<int32_t>(KILN_WRAP_AFTER)}) {
        std::vector<Wrap*> chain;
        for (Wrap& w : g_wraps)
            if (w.program == program && w.when == when) chain.push_back(&w);
        std::sort(chain.begin(), chain.end(), first);
        if (when == KILN_WRAP_AFTER) std::reverse(chain.begin(), chain.end());
        for (Wrap* w : chain) {
            s.stage = when;
            ++w->calls;
            w->fn(&s, w->user);
        }
    }
}

void step(int times = 1) {
    while (times--) {
        g_ms += 16;
        KilnTickInfo tick{};
        tick.size = sizeof tick;
        tick.world_kind = KILN_WORLD_CLIENT;
        tick.step = ++g_step_no;
        g_pre(&tick, nullptr);
        for (int32_t p = 0; p < 3; ++p) run_program(p);
        for (auto& [index, i] : g_instances) {  // the game packs what is marked
            if (!i.live || !i.dirty) continue;
            i.dirty = false;
            std::array<uint8_t, 128> data = i.record;
            if (g_upload_reaches && !kui::mcolor::instances_empty())
                kui::mcolor::on_upload(reinterpret_cast<uintptr_t>(g_renderer_object), index, data.data());
            i.shown = data;
        }
    }
}

void red(KilnEntity e) {
    KilnRenderModelColors c{};
    c.size = sizeof c;
    c.entity = e;
    for (int i = 0; i < 3; ++i) c.glow[i] = 1.f;
    c.tint[0] = 1.f;
    assert(kui::mcolor::set(kMod, &c) == KILN_OK);
}

uint32_t handle_of(KilnEntity e) { return g_entities.at(e).handle; }

// The lines that say a colour doesn't show.
std::vector<std::string> waiting_lines() {
    std::vector<std::string> out;
    for (const std::string& l : g_lines)
        if (l.find("hasn't shown") != std::string::npos) out.push_back(l);
    return out;
}
bool has(const std::string& line, const char* what) { return line.find(what) != std::string::npos; }

// Five seconds in the client world say nothing before, one line after, and never a second one.
void one_line(const char* why) {
    step(250);  // 4 s
    assert(waiting_lines().empty());
    step(150);
    const auto lines = waiting_lines();
    assert(lines.size() == 1);
    if (!has(lines[0], why) || !has(lines[0], "entity 7")) {
        std::fprintf(stderr, "the line: %s\n", lines[0].c_str());
        assert(false);
    }
    step(600);
    assert(waiting_lines().size() == 1);
}

}  // namespace

namespace kui {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 9;
void logf(int, const char* fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    std::fprintf(stderr, "  log: %s\n", buf);
    g_lines.emplace_back(buf);
}
}  // namespace kui

namespace kui::mglow {
bool ensure_upload_tap(std::string*) { return g_tap_ready; }
bool upload_tap_installed() { return g_tap_ready; }
}  // namespace kui::mglow

int main(int argc, char** argv) {
    const std::string_view what = argc > 1 ? argv[1] : "";
    start();
    g_entities[kCreature] = {};
    g_entities[kOther] = {};
    g_entities[kCreature].handle = create();
    g_entities[kOther].handle = create();
    Entity& creature = g_entities[kCreature];

    if (what == "once" || what == "still" || what == "unposed" || what == "dynamic") {
        if (what == "still") creature.moves = false;
        if (what == "unposed") creature.posed = false;
        if (what == "dynamic") creature.dynamic = true;
        step(2);  // drawn, once
        red(kCreature);
        step(2);
        assert(tint_shown(handle_of(kCreature)) == kRedTint);
        assert(tint_shown(handle_of(kOther)) == kWhiteTint);
        if (what == "dynamic") {
            auto* drawn = instance(handle_of(kCreature));
            auto* other = instance(handle_of(kOther));
            const auto start = kui::overlay_patch::kTintOffset;
            for (size_t i = 0; i < 3; ++i) drawn->record[start + 4*i + 3] = 0xa0 + i;
            auto original = drawn->record;
            KilnRenderModelDyes e{};
            e.colors.size = sizeof e;
            e.colors.entity = kCreature;
            e.colors.flags = 1;
            for (int i = 0; i < 3; ++i) {
                e.colors.tint[i] = e.colors.glow[i] = 1;
                e.dyes[i] = 0x123456u + i;
            }
            assert(kui::mcolor::set(kMod, &e.colors) == KILN_OK);
            step(2);
            for (size_t i = 0; i < 3; ++i) {
                assert(drawn->shown[start + 4*i] == 0x56 + i && drawn->shown[start + 4*i + 3] == 0xa0 + i);
            }
            assert(drawn->record == original && other->record == other->shown);
            assert(kui::mcolor::clear_owner(kMod) == KILN_OK);
            step(2);
            assert(drawn->shown == original);
        }
        step(400);
        assert(waiting_lines().empty());
        assert(kui::mcolor::clear(kMod, kCreature, 0) == KILN_OK);
        step(2);
        assert(tint_shown(handle_of(kCreature)) == kWhiteTint);
    } else if (what == "swap" || what == "swap_still" || what == "swap_unposed" || what == "swap_late") {
        if (what == "swap_still" || what == "swap_late") creature.moves = false;
        if (what == "swap_unposed") creature.posed = false;  // only move_model's order can save the step
        red(kCreature);
        step();
        if (what == "swap_late") swapper_in();  // only pose_model_2's priority can save the step
        step(2);
        assert(tint_shown(handle_of(kCreature)) == kRedTint);
        g_swap.armed = true;
        step();  // the new body is drawn coloured in the step it is made in
        assert(!g_swap.armed && handle_of(kCreature) == g_swap.now);
        assert(tint_shown(g_swap.now) == kRedTint);
        KilnRenderModelColorsStatus st{};
        st.size = sizeof st;
        assert(kui::mcolor::status(&st) == KILN_OK && st.applied == 1);
    } else if (what == "together") {
        step(2);
        g_swap.armed = true;  // a chosen model and a colour, both set in one step
        red(kCreature);
        step();
        assert(!g_swap.armed && tint_shown(g_swap.now) == kRedTint);
    } else if (what == "prop") {
        creature.moves = creature.posed = false;  // no program here ever meets it
        red(kCreature);
        one_line("in no program that draws models");
    } else if (what == "nobody") {
        creature.handle = 0;
        red(kCreature);
        one_line("names no body");
    } else if (what == "unpacked") {
        g_upload_reaches = false;
        red(kCreature);
        one_line("hasn't packed");
    } else if (what == "blind") {
        g_on_thread = false;
        red(kCreature);
        one_line("off the world's thread");
    } else if (what == "no_tap") {
        g_tap_ready = false;
        red(kCreature);
        one_line("isn't in yet");
    } else if (what == "refused") {
        g_refused = kMove;
        creature.posed = false;
        g_entities[kOther].dynamic = true;
        red(kOther);
        red(kCreature);
        step(3);
        assert(tint_shown(handle_of(kOther)) == kRedTint);  // the drawing program's stage still works
        one_line("move_model");
    } else if (what == "drawing_refused") {  // the other two programs still reach a creature that moves
        g_refused = kDynamic;
        red(kCreature);
        step(8);
        assert(tint_shown(handle_of(kCreature)) == kRedTint);
        assert(kui::mcolor::clear(kMod, kCreature, 0) == KILN_OK);  // and it still follows after the last try
        step(2);
        assert(tint_shown(handle_of(kCreature)) == kWhiteTint);
    } else if (what == "none_in") {  // no program takes a stage: off, and it says so
        g_refused = kAll;
        red(kCreature);
        step(8);
        KilnRenderModelColorsStatus st{};
        st.size = sizeof st;
        assert(kui::mcolor::status(&st) == KILN_OK && !st.available && st.detail[0]);
    } else if (what == "corpse") {  // coloured, then its body goes (dissolved, hidden): the colour did show
        red(kCreature);
        step(100);
        assert(tint_shown(handle_of(kCreature)) == kRedTint);
        destroy(creature.handle);
        creature.handle = 0;
        step(800);
        assert(waiting_lines().empty());
        creature.handle = create();  // and it is coloured again with its next one
        step(2);
        assert(tint_shown(handle_of(kCreature)) == kRedTint);
    } else if (what == "gone_body") {  // the line says how it is now, not how it was
        g_upload_reaches = false;
        red(kCreature);
        step(150);
        creature.handle = 0;
        step(300);
        assert(waiting_lines().size() == 1 && has(waiting_lines()[0], "names no body"));
    } else if (what == "unreadable") {  // whether it is here can't be asked: only what a program met is
        g_reads_off = true;
        creature.here = false;
        red(kCreature);
        step(800);
        assert(waiting_lines().empty());
        creature.here = true;
        g_upload_reaches = false;
        one_line("hasn't packed");
    } else if (what == "crowd") {  // a slice too long to walk is left in time, and the line says so
        for (KilnEntity e = 1000; e < 1500; ++e) g_entities[e].posed = false;
        const KilnEntity last = 2000;
        g_entities[last] = {};
        g_entities[last].posed = false;
        g_entities[last].handle = create();
        g_slow_rows = true;
        red(last);
        step(3);
        assert(g_rows <= 65);
        step(400);
        assert(waiting_lines().size() == 1 && has(waiting_lines()[0], "out of time"));
    } else if (what == "absent") {
        creature.here = false;
        red(kCreature);
        step(800);
        assert(waiting_lines().empty());
        creature.here = true;
        step(3);
        assert(tint_shown(handle_of(kCreature)) == kRedTint);
        step(400);
        assert(waiting_lines().empty());
    } else {
        std::fprintf(stderr, "unknown scenario\n");
        return 2;
    }
    std::printf("model colour stage, %s: passed\n", argv[1]);
    return 0;
}
