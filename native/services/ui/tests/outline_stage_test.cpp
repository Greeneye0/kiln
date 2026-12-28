// SPDX-License-Identifier: MIT
// The outline service's stage (outline.cpp) against a stand-in game. It needs a program's RenderScene, and
// dynamic_render_model has no slice where no body has one of its five components: move_model and pose_model_2 give it
// then (docs/re/models.md section 10). 1.0: three colours at once with the palette entries of groups 6 and 7, another
// tool that takes a group or converts the colours of Kiln's first two itself, and a creature's living copy with its death and the world's end. One scenario per process
// (argv[1]).
#undef NDEBUG
#include <windows.h>  // stubs/windows.h

#include <cassert>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <map>
#include <string_view>
#include <vector>

#include "../outline.cpp"

namespace {

constexpr KilnEntity kCreature = 7;  // and the two after it
constexpr uint32_t kCreatures = 4;
constexpr uint32_t kModel = 0x0100000Au, kRendererAt = 8, kGroupAt = 0x10;  // kModel + i: creature i's
constexpr int64_t kResourceAt = 0x108, kPoseAt = 0x38, kBindingAt = 0x130, kGuidAt = 0x18, kModelAt = 0x38, kRadiusAt = 0x58;
constexpr int64_t kEntry3 = 0x60, kEntry4 = 0x64;
constexpr const char* kPrograms[] = {"dynamic_render_model", "move_model", "pose_model_2"};

uint64_t g_renderer_object[4];
uint8_t g_scene[64];
struct alignas(8) Bytes {
    uint8_t b[0x200] = {};
    uint8_t& operator[](size_t i) { return b[i]; }
};
std::map<uint32_t, Bytes>& g_instances = *new std::map<uint32_t, Bytes>;  // handle -> render instance
uint8_t* g_instance = nullptr;                                            // creature 0's
Bytes g_resource, g_render_model, g_palette;
std::map<uint32_t, std::array<float, 4>> g_linear;
std::array<float, 4> g_own[2][2];  // [palette function][group 4 or 5]: the converted colour the frame uses
uint32_t g_health[2] = {100, 100};
KilnGameFuncFn g_stage_fn = nullptr, g_set_fn = nullptr;  // Kiln's hooks on InstanceStage and SetGroups
void *g_stage_user = nullptr, *g_set_user = nullptr;
KilnHandle g_stage_sub = 0, g_set_sub = 0;
std::map<uint32_t, std::pair<KilnHandle, KilnGameTapFn>> g_entry_taps;  // palette function -> Kiln's tap on its entries
struct OwnTap {
    KilnHandle handle;
    uint32_t pass, tap;  // tap: 0 and 1 on the conversion calls of groups 4 and 5, 4 and 5 after them
    KilnGameTapFn fn;
};
std::vector<OwnTap>& g_own_taps = *new std::vector<OwnTap>;
int g_subscribed = 0;  // every hook Kiln has asked for
// Another tool that redirected the conversion calls of groups 4 and 5. While it lights anything it answers its own colours there.
bool g_tool_lights = false;
constexpr uint32_t kToolColours[2] = {0xff2626ffu, 0xff1ea8ffu};
KilnWorldEventFn g_world_fn = nullptr;
int g_created = 0, g_moved = 0, g_jumped = 0;
bool g_camera = true;
bool g_fail_transform = false, g_destroy_on_bind = false;
bool g_refuse_bind = false, g_refuse_remove = false, g_health_unavailable = false;
constexpr int kConvertAt = 56, kOwnCallsAt = 20;
uint8_t g_code[64];  // the two conversion calls of each group (6, 7, then 4, 5) and the conversion itself
void* instance_of(void*, uint32_t handle, bool) {
    const auto it = g_instances.find(handle);
    return it == g_instances.end() ? nullptr : it->second.b;
}
bool g_runs[3] = {false, false, false};  // which programs have a slice
struct Wrap {
    KilnHandle handle;
    int32_t program;
    KilnWrapStageFn fn;
    void* user;
};
std::vector<Wrap>& g_wraps = *new std::vector<Wrap>;
KilnHandle g_next = 1;
KilnTickFn g_pre_fn = nullptr;
uint64_t g_step_no = 0;
bool g_stopped = false;  // kiln.world has stopped the drawing program's stage

KilnWorldApi g_fake_world{};
KilnGateFunctionsApi g_gate{};
KilnApi g_core{};

const void* service(KilnStr key, uint32_t) {
    const std::string_view name(key.ptr, key.len);
    if (name == KILN_WORLD_SERVICE) return &g_fake_world;
    if (name == KILN_GATE_FUNCTIONS_SERVICE) return &g_gate;
    return nullptr;
}

void call_to(int call, int target) {  // E8 rel32
    const int32_t rel = target - (5 * call + 5);
    g_code[5 * call] = 0xE8;
    std::memcpy(g_code + 5 * call + 1, &rel, 4);
}
void redirect(bool on) {  // the tool loads or goes away
    for (int i = 4; i < 8; ++i) call_to(i, on ? kConvertAt + 6 : kConvertAt);
}
bool redirected_now(uint32_t pass, uint32_t slot) {
    int32_t rel = 0;
    const int call = 4 + static_cast<int>(slot) * 2 + static_cast<int>(pass);
    std::memcpy(&rel, g_code + 5 * call + 1, 4);
    return 5 * call + 5 + rel != kConvertAt;
}

void fakes() {
    auto& w = g_fake_world;
    w.header = {sizeof w, KILN_WORLD_VERSION};
    w.capabilities = []() -> uint32_t { return KILN_WORLD_CAP_ECS_READ; };
    w.component_hash = [](KilnStr name) -> uint32_t { return static_cast<uint32_t>(name.len); };  // NetworkHealth: 13
    w.game_world_session = [](uint32_t) { return uint64_t{5}; };
    w.entity_open = [](KilnOwner, uint64_t, uint32_t, uint64_t, KilnEntity e, KilnObjectRef* ref) -> KilnResult {
        ref->entity = e;
        return KILN_OK;
    };
    w.entity_validate = [](KilnOwner, const KilnObjectRef*, KilnObjectInfo*) -> KilnResult { return KILN_OK; };
    w.ecs_snapshot = [](KilnOwner, const KilnObjectRef* ref, uint32_t hash, void* out, uint32_t cap, uint32_t* need) -> KilnResult {
        assert(cap >= 4);
        if (hash == 13) {
            assert(cap == sizeof g_health);
            if (g_health_unavailable) return KILN_ERR_UNAVAILABLE;
            std::memcpy(out, g_health, sizeof g_health);
            *need = sizeof g_health;
            return KILN_OK;
        }
        const uint32_t model = kModel + static_cast<uint32_t>(ref->entity - kCreature);
        std::memcpy(out, &model, 4);
        *need = 4;
        return KILN_OK;
    };
    w.game_program_find = [](uint32_t, KilnStr name) -> int32_t {
        for (int32_t i = 0; i < 3; ++i)
            if (std::string_view(name.ptr, name.len) == kPrograms[i]) return i;
        return -1;
    };
    w.game_program_list = [](uint32_t, int32_t, int32_t list, KilnStr* names, uint32_t) -> int32_t {
        const char* name = list == KILN_GAME_LIST_SYS_WRITE ? "RenderScene" : "ModelComponent";
        names[0] = KilnStr{name, std::strlen(name)};
        return 1;
    };
    w.game_program_wrap = [](KilnOwner, uint32_t, int32_t program, int32_t, int32_t, KilnWrapStageFn fn, void* user,
                             KilnHandle* out) -> KilnResult {
        g_wraps.push_back({g_next, program, fn, user});
        *out = g_next++;
        return KILN_OK;
    };
    w.game_program_unwrap = [](KilnHandle h) -> KilnResult {
        return std::erase_if(g_wraps, [&](const Wrap& x) { return x.handle == h; }) ? KILN_OK : KILN_ERR_NOT_FOUND;
    };
    w.game_wrap_info = [](KilnHandle h, KilnGameWrapInfo* out) -> KilnResult {
        out->state = KILN_WRAP_ACTIVE;
        out->disabled = KILN_WRAP_OK;
        for (const Wrap& x : g_wraps)
            if (x.handle == h && x.program == 0 && g_stopped) out->disabled = KILN_WRAP_BUDGET;
        return KILN_OK;
    };
    w.game_slice_iterate = [](KilnGameSlice*, KilnSliceEntityFn each, void* user) -> KilnResult {
        uint64_t iter = 0;
        each(&iter, 0, kCreature, user);
        return KILN_OK;
    };
    w.game_slice_slot = [](KilnGameSlice*, const uint64_t*, int32_t list, int32_t, uint32_t* size, uint8_t*) -> void* {
        assert(list == KILN_GAME_LIST_SYS_WRITE);
        *size = sizeof g_scene;
        return g_scene;
    };

    g_gate.header = {sizeof g_gate, KILN_GATE_FUNCTIONS_VERSION};
    g_gate.state = [](uint32_t) -> uint32_t { return KILN_GF_STATE_RESOLVED; };
    g_gate.tap_state = [](uint32_t, uint32_t) -> uint32_t { return KILN_GF_STATE_RESOLVED; };
    g_gate.subscribe_tap = [](KilnOwner, const KilnGameFuncTapDesc* d, KilnGameTapFn fn, void*, KilnHandle* out) -> KilnResult {
        *out = g_next++;
        ++g_subscribed;
        if (d->tap_index == 2 || d->tap_index == 3) g_entry_taps[2 * d->func_id + d->tap_index - 2] = {*out, fn};
        else g_own_taps.push_back({*out, d->func_id == kiln::gate::functions::render::outlinePalette1::kStableId, d->tap_index, fn});
        return KILN_OK;
    };
    g_gate.subscribe = [](KilnOwner, const KilnGameFuncSubDesc* d, KilnGameFuncFn fn, void* user, KilnHandle* out) -> KilnResult {
        namespace gf = kiln::gate::functions::render;
        *out = g_next++;
        ++g_subscribed;
        if (d->func_id == gf::instanceStage::kStableId) g_stage_fn = fn, g_stage_user = user, g_stage_sub = *out;
        else if (d->func_id == gf::outlineSetGroups::kStableId) g_set_fn = fn, g_set_user = user, g_set_sub = *out;
        else assert(false);
        return KILN_OK;
    };
    g_gate.unsubscribe = [](KilnHandle h) -> KilnResult {
        if (h == g_stage_sub) g_stage_fn = nullptr, g_stage_sub = 0;
        if (h == g_set_sub) g_set_fn = nullptr, g_set_sub = 0;
        std::erase_if(g_entry_taps, [&](const auto& kv) { return kv.second.first == h; });
        std::erase_if(g_own_taps, [&](const OwnTap& t) { return t.handle == h; });
        return KILN_OK;
    };
    g_gate.address = [](uint32_t id) -> uintptr_t {
        assert(id == kiln::gate::functions::render::outlineInstance::kStableId);
        return reinterpret_cast<uintptr_t>(&instance_of);
    };
    g_gate.call = [](KilnOwner, uint32_t id, KilnCallFrame* frame) -> KilnResult {
        namespace gf = kiln::gate::functions::render;
        assert(frame->gpr[0] == reinterpret_cast<uintptr_t>(g_renderer_object));
        const auto* models = reinterpret_cast<const Span*>(static_cast<uintptr_t>(frame->gpr[1]));
        const auto handle = [&](uint64_t i) {
            const uint32_t h = static_cast<const uint32_t*>(models->data)[i];
            assert(g_instances.count(h));  // a stale handle must never reach the renderer
            return h;
        };
        if (id == gf::outlineInstance::kStableId) {
            frame->rax = reinterpret_cast<uintptr_t>(instance_of(nullptr, static_cast<uint32_t>(frame->gpr[1]), true));
        } else if (id == gf::outlineSetGroups::kStableId) {
            const auto* groups = reinterpret_cast<const Span*>(static_cast<uintptr_t>(frame->gpr[2]));
            assert(models->count == groups->count);
            if (g_set_fn) {  // the hook on the setter sees Kiln's own calls too
                KilnGameFuncCall c{};
                c.size = sizeof c;
                c.func_id = id;
                c.frame = frame;
                g_set_fn(&c, g_set_user);
            }
            for (uint64_t i = 0; i < models->count; ++i) g_instances[handle(i)][kGroupAt] = static_cast<const uint8_t*>(groups->data)[i];
        } else if (id == gf::createInstance::kStableId) {
            assert(std::memcmp(reinterpret_cast<const void*>(static_cast<uintptr_t>(frame->gpr[1])), &g_resource[kGuidAt], 16) == 0);
            const uint32_t h = 0x02000000u + static_cast<uint32_t>(++g_created);
            std::memcpy(&g_instances[h][kPoseAt], reinterpret_cast<const void*>(static_cast<uintptr_t>(frame->gpr[2])), kout::kPoseBytes);
            frame->rax = h;
        } else if (id == gf::removeInstances::kStableId) {
            if (g_refuse_remove) return g_refuse_remove = false, KILN_ERR_UNAVAILABLE;
            for (uint64_t i = 0; i < models->count; ++i) g_instances.erase(handle(i));
        } else if (id == gf::instanceBind::kStableId) {
            if (g_refuse_bind) return KILN_ERR_UNAVAILABLE;
            const uint32_t binding = static_cast<uint32_t>(frame->gpr[2]);
            for (uint64_t i = 0; i < models->count; ++i) std::memcpy(&g_instances[handle(i)][kBindingAt], &binding, 4);
            if (g_destroy_on_bind) g_instances.erase(handle(0));
        } else {
            assert(id == gf::instanceTransform::kStableId);
            if (g_fail_transform) return KILN_ERR_UNAVAILABLE;
            const auto* poses = reinterpret_cast<const Span*>(static_cast<uintptr_t>(frame->gpr[2]));
            assert(poses->count == models->count);
            for (uint64_t i = 0; i < models->count; ++i)
                std::memcpy(&g_instances[handle(i)][kPoseAt], static_cast<const uint8_t*>(poses->data) + i * kout::kPoseBytes, kout::kPoseBytes);
            ((frame->gpr[3] & 0xFF) ? g_jumped : g_moved) += static_cast<int>(models->count);
        }
        return KILN_OK;
    };

    g_core.abi_version = KILN_ABI_VERSION;
    g_core.size = sizeof g_core;
    g_core.service = &service;
    g_core.side = [] { return static_cast<uint32_t>(KILN_SIDE_CLIENT); };
    g_core.log = [](KilnOwner, int32_t, KilnStr) {};
    g_core.feature = [](KilnStr name) { return std::string_view(name.ptr, name.len).starts_with("ui.world_outline") || std::string_view(name.ptr, name.len) == "world.lifecycle"; };
    g_core.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        const std::string_view n(name.ptr, name.len);
        if (n == "outline/scene.renderer") *out = kRendererAt;
        else if (n == "outline/inst.group") *out = kGroupAt;
        else if (n == "outline/inst.resource") *out = kResourceAt;
        else if (n == "outline/res.model") *out = kModelAt;
        else if (n == "outline/inst.pose") *out = kPoseAt;
        else if (n == "outline/inst.binding") *out = kBindingAt;
        else if (n == "visuals/model.guid") *out = kGuidAt;
        else if (n == "outline/pal.group3") *out = kEntry3;
        else if (n == "outline/pal.group4") *out = kEntry4;
        else return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    };
    g_core.path = [](int32_t, char*, size_t, size_t*) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    g_core.post_world = [](KilnOwner, uint32_t, KilnTaskFn, void*) -> KilnResult { return KILN_OK; };
    g_core.subscribe_world_tick = [](KilnOwner, uint32_t, int32_t, KilnTickFn fn, void*, KilnHandle* h) -> KilnResult {
        *h = g_next++;
        g_pre_fn = fn;
        return KILN_OK;
    };
    g_core.unsubscribe = [](KilnHandle) -> KilnResult { g_pre_fn = nullptr; return KILN_OK; };
    g_core.symbol = [](KilnStr name, uintptr_t* out) -> KilnResult {
        const std::string_view n(name.ptr, name.len);
        const bool even = n.find("Group4ColourCall") != n.npos || n.find("Group2ColourCall") != n.npos;
        const bool own = n.find("Group1ColourCall") != n.npos || n.find("Group2ColourCall") != n.npos;
        if (n == "outline/ColorConvert") *out = reinterpret_cast<uintptr_t>(g_code + kConvertAt);
        else if (n.find("ColourCall") != n.npos)
            *out = reinterpret_cast<uintptr_t>(g_code + (n.find("Palette1") != n.npos ? 5 : 0) + (even ? 10 : 0) + (own ? kOwnCallsAt : 0));
        else return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    };
    g_core.subscribe_world = [](KilnOwner, KilnWorldEventFn fn, void*, KilnHandle*) -> KilnResult { return g_world_fn = fn, KILN_OK; };
    for (int i = 0; i < 8; ++i) call_to(i, kConvertAt);
    g_code[kConvertAt] = 0x48;
    // the creatures of one model 30 m ahead of the camera at (1000, 50, 1000)
    const uintptr_t resource = reinterpret_cast<uintptr_t>(&g_resource), model = reinterpret_cast<uintptr_t>(&g_render_model);
    const uint32_t binding = 0x03000001u;
    const float radius = 2, one = 1;
    std::memset(&g_resource[kGuidAt], 0x5A, 16);
    std::memcpy(&g_resource[kModelAt], &model, 8);
    std::memcpy(&g_render_model[kRadiusAt], &radius, 4);
    for (uint32_t i = 0; i < kCreatures; ++i) {
        Bytes& b = g_instances[kModel + i];
        const int64_t at[3] = {int64_t{1000} << 32, int64_t{50} << 32, int64_t{1032} << 32};
        std::memcpy(&b[kResourceAt], &resource, 8);
        std::memcpy(&b[kBindingAt], &binding, 4);
        std::memcpy(&b[kPoseAt], at, sizeof at);
        std::memcpy(&b[kPoseAt + 36], &one, 4);
        for (int k = 0; k < 3; ++k) std::memcpy(&b[kPoseAt + 40 + 4 * k], &one, 4);
    }
    g_instance = g_instances[kModel].b;
    kui::g_api = &g_core;
    kiln::gate::functions::bind_from(&g_core);
    const uintptr_t renderer = reinterpret_cast<uintptr_t>(g_renderer_object);
    std::memcpy(g_scene + kRendererAt, &renderer, sizeof renderer);
}

void step(int times = 1) {
    while (times--) {
        KilnTickInfo tick{};
        tick.size = sizeof tick;
        tick.step = ++g_step_no;
        if (g_pre_fn) g_pre_fn(&tick, nullptr);
        for (int32_t p = 0; p < 3; ++p) {
            if (!g_runs[p]) continue;
            uint32_t id[4 * kCreatures] = {};
            for (uint32_t i = 0; i < kCreatures; ++i) id[4 * i] = static_cast<uint32_t>(kCreature + i);
            KilnGameSlice s{};
            s.size = sizeof s;
            s.world_kind = KILN_WORLD_CLIENT;
            s.count = kCreatures;
            s.thread_is_world = 1;
            s.entity_ids = id;
            s.entity_stride = 16;
            s.program_index = p;
            s.step = g_step_no;
            for (const Wrap& w : std::vector<Wrap>(g_wraps))
                if (w.program == p) w.fn(&s, w.user);
        }
        for (uint32_t pass = 0; pass < 2; ++pass)
            for (uint32_t slot = 0; slot < 2; ++slot) {  // groups 4 and 5: Kiln's tap on the call, the conversion, its tap after it
                KilnRegisters r{};
                for (const OwnTap& t : g_own_taps)
                    if (t.pass == pass && t.tap == slot) t.fn(&r, 0, nullptr);
                uint32_t colour = static_cast<uint32_t>(r.rdx);
                if (g_tool_lights && redirected_now(pass, slot)) colour = kToolColours[slot];
                const auto linear = kout::palette_linear(colour);
                std::memcpy(&r.xmm3, linear.data(), sizeof r.xmm3);
                for (const OwnTap& t : g_own_taps)
                    if (t.pass == pass && t.tap == slot + 4) t.fn(&r, 0, nullptr);
                std::memcpy(g_own[pass][slot].data(), &r.xmm3, sizeof r.xmm3);
            }
        for (const auto& [f, tap] : std::map(g_entry_taps)) {  // the frame's render: the two palette functions, then the packing
            KilnRegisters r{};
            r.rbx = reinterpret_cast<uintptr_t>(&g_palette);
            tap.second(&r, 0, nullptr);
            std::memcpy(g_linear[f].data(), &r.xmm3, sizeof r.xmm3);
        }
        if (g_stage_fn) {
            KilnCallFrame f{};
            f.gpr[0] = reinterpret_cast<uintptr_t>(g_renderer_object);
            KilnGameFuncCall c{};
            c.size = sizeof c;
            c.func_id = kiln::gate::functions::render::instanceStage::kStableId;
            c.frame = &f;
            g_stage_fn(&c, g_stage_user);
        }
    }
}

uint8_t group_of(uint32_t creature) { return g_instances[kModel + creature][kGroupAt]; }
uint32_t entry(int64_t at) {
    uint32_t v = 0;
    std::memcpy(&v, &g_palette[at], 4);
    return v;
}
KilnHandle outline(uint32_t creature, uint32_t rgba, uint32_t flags = 0) {
    KilnRenderOutline o{};
    o.size = sizeof o;
    o.rgba = rgba;
    o.flags = flags;
    o.priority = 10 - static_cast<int32_t>(creature);  // the first ones keep their colours while there are only two
    KilnHandle h = 0;
    assert(kui::outline_add(100, kCreature + creature, &o, &h) == KILN_OK);
    return h;
}
// The game or a tool calls the renderer's setter itself
void tool_sets(uint32_t creature, uint8_t group) {
    const uint32_t model = kModel + creature;
    const Span h{&model, 1}, g{&group, 1};
    KilnCallFrame f{};
    f.gpr[0] = reinterpret_cast<uintptr_t>(g_renderer_object);
    f.gpr[1] = reinterpret_cast<uintptr_t>(&h);
    f.gpr[2] = reinterpret_cast<uintptr_t>(&g);
    assert(g_gate.call(0, kiln::gate::functions::render::outlineSetGroups::kStableId, &f) == KILN_OK);
}
KilnRenderOutlineCopy copy_of(KilnHandle h) {
    KilnRenderOutlineCopy c{};
    c.size = sizeof c;
    assert(kui::outline_copy(h, &c) == KILN_OK);
    return c;
}
KilnRenderOutlineColors colors() {
    KilnRenderOutlineColors c{};
    c.size = sizeof c;
    assert(kui::outline_colors(&c) == KILN_OK);
    return c;
}

bool converted(int index, uint32_t colour) {
    int passes = 0;
    for (const auto& [key, value] : g_linear) {
        if (static_cast<int>(key % 2) != index) continue;
        if (value != kout::palette_linear(colour)) return false;
        ++passes;
    }
    return passes == 2;
}

// What a group shows on screen this frame, in both palette functions
bool shows(uint8_t group, uint32_t game_colour) {
    if (group >= 6) return converted(group - 6, game_colour);
    return g_own[0][group - 4] == kout::palette_linear(game_colour) && g_own[1][group - 4] == g_own[0][group - 4];
}
KilnRenderOutlineInfo info_of(KilnHandle h) {
    KilnRenderOutlineInfo i{};
    i.size = sizeof i;
    assert(kui::outline_info(h, &i) == KILN_OK);
    return i;
}
uint32_t shown_colour(KilnHandle h) {
    KilnRenderOutlineColor c{};
    c.size = sizeof c;
    assert(kui::outline_color(h, &c) == KILN_OK);
    return c.shown_rgba;
}
// The tool's own copy of a creature: an instance no entity has
void tool_copy(uint32_t n, uint8_t group) {
    g_instances[kModel + 16 + n];
    tool_sets(16 + n, group);
    g_tool_lights = true;
}

// Another tool converts groups 4 and 5 itself (docs/re/client-render.md "Other tools on this build")
constexpr uint32_t kGold = 0xFFC000FFu, kGreen = 0x00FF00FFu, kGoldInGame = 0xFF00C0FFu, kGreenInGame = 0xFF00FF00u;
int shared(std::string_view what) {
    if (what == "shared_none") {  // no such tool: four hooks, no watch, whatever happens to the outlines
        const KilnHandle h = outline(0, kGold);
        outline(1, kGreen);
        step(200);
        assert(g_subscribed == 4 && g_own_taps.size() == 4 && g_entry_taps.empty() && !g_set_fn);
        assert(shows(group_of(0), kGoldInGame) && shows(group_of(1), kGreenInGame));
        assert(colors().room == 4 && colors().taken == 0);
        kui::outline_remove(h);
        step(200);
        assert(g_subscribed == 4 && !g_set_fn);
        return 0;
    }
    if (what == "shared_four") {  // four Kiln colours beside a tool that lights both groups
        redirect(true);
        tool_copy(0, 4);
        tool_copy(1, 5);
        const uint32_t rgba[4] = {kGold, kGreen, 0xFF0000FFu, 0x0000FFFFu};
        KilnHandle h[4];
        for (uint32_t i = 0; i < 4; ++i) h[i] = outline(i, rgba[i]);
        for (int i = 0; i < 20; ++i) {  // the tool sets its groups at every step, as it does in the game
            tool_copy(0, 4);
            tool_copy(1, 5);
            step();
            for (uint32_t c = 0; c < 4; ++c) assert(group_of(c) != 4 && group_of(c) != 5);
        }
        assert(shows(4, kToolColours[0]) && shows(5, kToolColours[1]));
        assert(colors().room == 2 && colors().used == 2 && colors().wanted == 4 && colors().taken == 2);
        for (uint32_t i = 0; i < 4; ++i) {
            assert(group_of(i) >= 6 && info_of(h[i]).state == KILN_RENDER_OUTLINE_SHOWN);
            assert(shows(group_of(i), kout::to_game_color(shown_colour(h[i]))));
        }
        assert(shown_colour(h[0]) == kGold && shown_colour(h[1]) == kGreen);
        tool_sets(16, 0), tool_sets(17, 0);  // its creatures are out of sight
        g_tool_lights = false;
        step(static_cast<int>(kout::OtherTools::kCooldown) + 4);
        for (uint32_t i = 0; i < 4; ++i) assert(shown_colour(h[i]) == rgba[i] && shows(group_of(i), kout::to_game_color(rgba[i])));
        assert(colors().room == 4 && colors().used == 4 && colors().taken == 0);
        return 0;
    }
    const bool late = what == "shared_late";
    if (!late) redirect(true);
    const KilnHandle h = outline(0, kGold);
    if (!late) {  // nothing shows before Kiln has watched the tool for a moment
        g_tool_lights = true;
        step(12);
    } else {
        step(12);
        assert(!g_set_fn);
        redirect(true);  // the tool loads while Kiln's outline shows
        g_tool_lights = true;
        for (const OwnTap& t : g_own_taps) assert(t.tap >= 4);  // Kiln left the calls free, so the tool could redirect them
        step(40);
    }
    assert(g_set_fn && group_of(0) == 4 && shows(4, kGoldInGame));  // Kiln's colour, though the tool answers its own at the call
    assert(shows(5, kToolColours[1]));                              // the tool's in the group Kiln doesn't use
    tool_copy(0, 4);  // it lights a creature in Kiln's group: Kiln goes to the other one
    step(2);
    assert(group_of(0) == 5 && shows(5, kGoldInGame) && shows(4, kToolColours[0]));
    assert(colors().taken == 1 && colors().room == 3 && shown_colour(h) == kGold);
    tool_copy(1, 5);  // in both: Kiln goes to a third
    step(12);
    assert(group_of(0) >= 6 && shows(group_of(0), kGoldInGame) && shows(4, kToolColours[0]) && shows(5, kToolColours[1]));
    assert(colors().taken == 2 && colors().room == 2);
    tool_copy(2, 6);
    tool_copy(3, 7);  // no group is left
    step(3);
    assert(group_of(0) == 0 && info_of(h).state == KILN_RENDER_OUTLINE_GAME && shown_colour(h) == 0);
    assert(colors().room == 0 && colors().taken == 4 && colors().used == 0);
    for (uint32_t i = 0; i < 4; ++i) tool_sets(16 + i, 0);  // it stops lighting them
    g_tool_lights = false;
    step(static_cast<int>(kout::OtherTools::kCooldown) + 4);
    assert(info_of(h).state == KILN_RENDER_OUTLINE_SHOWN && shows(group_of(0), kGoldInGame) && colors().room == 4 && colors().taken == 0);
    redirect(false);  // and goes away
    step(kWideIdleSteps + 100);
    assert(!g_set_fn && g_entry_taps.empty() && group_of(0) != 0 && shows(group_of(0), kGoldInGame));
    kui::outline_clear(100);
    step(2);
    assert(g_own_taps.empty() && g_wraps.empty() && !g_pre_fn && group_of(0) == 0);
    return 0;
}

int colours(bool other_tool, bool prelit = false, bool idle = false) {
    const uint32_t original = 0x11223344u;
    std::memcpy(&g_palette[kEntry3], &original, 4);
    std::memcpy(&g_palette[kEntry4], &original, 4);
    KilnHandle h[3] = {outline(0, 0xFFC000FFu), outline(1, 0x00FF00FFu), 0};
    step(12);
    assert(!g_set_fn && g_entry_taps.empty());  // two colours: nothing more is hooked than before 1.0
    assert(entry(kEntry3) == original && entry(kEntry4) == original);
    if (prelit) tool_sets(2, 6);
    h[2] = outline(2, 0xFF0000FFu);
    step(12);
    if (prelit) {
        kui::outline_clear(100);
        step(2);
        assert(group_of(2) == 6);
        return 0;
    }
    if (idle) {
        assert(entry(kEntry3) == original && entry(kEntry4) == original);  // no game resource left changed
        kui::outline_clear(100);
        step(2);
        assert(!g_set_fn && g_entry_taps.empty() && !g_hooks_in && g_wraps.empty() && !g_pre_fn);
        outline(0, 0xFFC000FFu);
        step(8);
        assert(g_pre_fn && group_of(0) == 4);
        return 0;
    }
    assert(g_set_fn && g_entry_taps.size() == 4);
    assert(group_of(0) != group_of(1) && group_of(2) == 6 && converted(0, 0xFF0000FFu) && converted(1, 0));
    assert(colors().room == 4 && colors().used == 3 && colors().wanted == 3 && !colors().detail[0]);
    assert(kui::outline_set_color(h[2], 0x0000FFFFu, 0) == KILN_OK);
    step();
    assert(group_of(2) == 6 && converted(0, 0xFFFF0000u));  // the same group in the new colour, in the same frame
    if (other_tool) {
        tool_sets(1, 6);  // a tool lights the second creature in group 6
        step(2);
        assert(group_of(1) == 6 && group_of(2) == 7 && converted(0, 0) && converted(1, 0xFFFF0000u));
        assert(colors().taken == 1 && colors().room == 3);
        g_code[10] = 0xE9;  // and another redirects the conversion of the last group
        step(2);
        assert(group_of(2) == 4 || group_of(2) == 5);
        assert(converted(1, 0) && entry(kEntry4) == original && colors().room == 2);
        assert(group_of(1) == 6);
        return 0;
    }
    assert(kui::outline_remove(h[2]) == KILN_OK);
    step(kWideIdleSteps + 20);
    assert(!g_set_fn && g_entry_taps.empty() && entry(kEntry3) == original && entry(kEntry4) == original);
    return 0;
}

int copy(std::string_view what) {
    // kiln.types is not here: the layouts it would give (a struct of the same build, docs/re/models.md)
    auto& l = g_shape_layout;
    l.pose_size = kout::kPoseBytes;
    for (int k = 0; k < 3; ++k) l.pos[k] = 8 * k, l.scl[k] = 40 + 4 * k;
    for (int k = 0; k < 4; ++k) l.rot[k] = 24 + 4 * k;
    g_model_radius = kRadiusAt;
    g_shape_phase.store(2);
    g_copy_phase.store(1);
    KilnRenderOutline alone{};
    alone.size = sizeof alone;
    alone.rgba = 0xFFC000FFu;
    alone.flags = KILN_RENDER_OUTLINE_COPY;
    KilnHandle none = 0;
    assert(kui::outline_add(100, kCreature, &alone, &none) == KILN_ERR_INVALID_ARGUMENT);  // needs THROUGH_WALLS
    const KilnHandle h = outline(0, 0xFFC000FFu, KILN_RENDER_OUTLINE_THROUGH_WALLS | KILN_RENDER_OUTLINE_COPY);
    if (what == "copy_bind_fault") {
        g_refuse_bind = true;
        step(10);
        assert(g_created == 1 && g_instances.size() == kCreatures && !copy_of(0).copies);
        return 0;
    }
    if (what == "copy_reentry") {
        g_destroy_on_bind = true;
        step(8);
        assert(g_instances.size() == kCreatures);
        return 0;
    }
    step(10);
    assert(g_created == 1 && g_stage_fn && g_jumped == 1 && copy_of(h).state == KILN_RENDER_COPY_SHOWN && copy_of(0).copies == 1);
    Bytes& c = g_instances[0x02000001u];
    assert(c[kGroupAt] == group_of(0) && std::memcmp(&c[kBindingAt], &g_instances[kModel][kBindingAt], 4) == 0);
    int64_t z = 0;
    std::memcpy(&z, &c[kPoseAt + 16], 8);
    assert(z > int64_t{1000} << 32 && z < int64_t{1010} << 32);  // on the eye's side of a wall 10 m away
    const int64_t walked = int64_t{1040} << 32;
    std::memcpy(&g_instance[kPoseAt + 16], &walked, 8);
    step();
    assert(g_moved == 1 && g_created == 1);
    if (what == "copy_remove_fault") {
        g_refuse_remove = true;
        assert(kui::outline_remove(h) == KILN_OK);
        step(5);
        assert(g_instances.size() == kCreatures && !copy_of(0).copies && !g_pre_fn);
        return 0;
    } else if (what == "copy_health_fault") {
        g_health_unavailable = true;
        step();
        assert(g_instances.size() == kCreatures && !copy_of(0).copies);
    } else if (what == "copy_fault") {
        g_fail_transform = true;
        g_camera = false;
        step(2);
        assert(!g_instances.count(0x02000001u) && copy_of(0).copies == 0);
    } else if (what == "copy_dies") {
        step();  // immediately after the previous health poll
        g_health[0] = 0;
        step();
        assert(!g_instances.count(0x02000001u) && copy_of(h).state == KILN_RENDER_COPY_DEAD && group_of(0));
    } else if (what == "copy_world_end") {
        KilnWorldEvent e{};
        e.size = sizeof e;
        e.event = KILN_WORLD_STOPPING;
        e.kind = KILN_WORLD_CLIENT;
        e.session = 5;
        g_world_fn(&e, nullptr);
        assert(!g_instances.count(0x02000001u) && copy_of(0).copies == 0);
        assert(!group_of(0) && !g_stage_fn);
        assert(!colors().used && !colors().wanted);
        step(2);
        assert(g_created == 1 && !g_book.live());
        return 0;
    } else {
        g_camera = false;  // no camera: parked out of sight, back with the next one
        step();
        assert(g_jumped == 2);
        g_camera = true;
        step(2);
        assert(g_jumped == 3 && copy_of(h).state == KILN_RENDER_COPY_SHOWN);
    }
    assert(kui::outline_remove(h) == KILN_OK);
    step(kWideIdleSteps + 10);
    assert(g_instances.size() == kCreatures && !g_stage_fn && g_wraps.empty());  // nothing stays, no hook either
    return 0;
}

}  // namespace

namespace kui {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 9;
KilnHandle next_handle() { return g_next++; }
bool render_frame_camera(double eye[3], double forward[3], double* distance) {
    eye[0] = 1000, eye[1] = 50, eye[2] = 1000;
    forward[0] = forward[1] = 0, forward[2] = 1;
    *distance = 4;
    return g_camera;
}
void logf(int, const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    std::vfprintf(stderr, fmt, ap);
    va_end(ap);
    std::fputc('\n', stderr);
}
}  // namespace kui

int main(int argc, char** argv) {
    const std::string_view what = argc > 1 ? argv[1] : "";
    fakes();
    if (what == "off") {
        g_core.path = [](int32_t, char* b, size_t, size_t* n) -> KilnResult {
            *b = '.'; *n = 1; return KILN_OK;
        };
        assert(kui::outline_init());
        KilnRenderOutlineStatus s{};
        s.size = sizeof s;
        assert(kui::outline_status(&s) == KILN_OK && s.setting == kout::kOff);
        assert(colors().room == 0 && !g_pre_fn);
        outline(0, 0x010101FF);
        step(12);
        assert(!g_hooks_in && g_wraps.empty());
        return 0;
    }
    assert(kui::outline_init());
    if (what == "drawn") g_runs[0] = g_runs[1] = g_runs[2] = true;
    else if (what == "moved_only") g_runs[1] = true;
    else if (what == "posed_only") g_runs[2] = true;
    else if (what == "stopped") g_runs[0] = g_runs[1] = true;
    else if (what == "colours" || what == "prelit" || what == "idle" || what == "other_tool" || what.starts_with("copy")) {
        g_runs[0] = true;
        const int rc = what.starts_with("copy") ? copy(what) : colours(what == "other_tool", what == "prelit", what == "idle");
        std::printf("outline stage, %s: passed\n", argv[1]);
        return rc;
    } else if (what.starts_with("shared_")) {
        g_runs[0] = true;
        const int rc = shared(what);
        std::printf("outline stage, %s: passed\n", argv[1]);
        return rc;
    } else return 2;
    KilnRenderOutline o{};
    o.size = sizeof o;
    o.rgba = 0xFF0000FFu;
    KilnHandle h = 0;
    assert(kui::outline_add(100, kCreature, &o, &h) == KILN_OK);
    step(8);  // the palette hooks go in one a step, then the stage
    assert(g_instance[kGroupAt] != 0);
    if (what == "stopped") {
        g_stopped = true;
        step(40);
        for (const Wrap& w : g_wraps) assert(w.program == 0);  // off: nothing of it is left in the other two programs
        std::printf("outline stage, %s: passed\n", argv[1]);
        return 0;
    }
    assert(kui::outline_remove(h) == KILN_OK);
    step(3);
    assert(g_instance[kGroupAt] == 0);  // given back
    assert(g_wraps.empty());            // and nothing stays in the game's programs
    std::printf("outline stage, %s: passed\n", argv[1]);
    return 0;
}
